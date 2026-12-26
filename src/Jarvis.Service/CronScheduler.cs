using Jarvis.Core;
using Jarvis.Core.Mind;
using Jarvis.Core.Planning;
using Jarvis.Core.Store;

namespace Jarvis.Service;

public sealed record CronJob(
    string Id,
    string Name,
    string ScheduleKind,   // interval | daily
    int IntervalMin,
    string DailyTime,      // HH:mm
    string ActionKind,     // notify | briefing | backup | agent
    string Payload,
    bool Enabled,
    long? LastRunMs,
    long NextRunMs,
    int Runs,
    string LastResult,
    string CreatedAt);

/// <summary>
/// Hermes-Agent-inspired dynamic recurring cron scheduler stored in SQLite (<c>cron_jobs</c>).
/// Created lazily with <c>CREATE TABLE IF NOT EXISTS</c> so <c>PRAGMA user_version</c> stays unchanged.
/// Safe by design: respects <c>Guardian.Halted</c>, <c>Paths.PrivatePaused</c>, and quiet modes,
/// and supports only safe unattended actions (<c>notify</c>, <c>briefing</c>, <c>backup</c>, read-only <c>agent</c>).
/// </summary>
public sealed class CronScheduler
{
    static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase)
        { "notify", "briefing", "backup", "agent" };

    readonly Kernel k;

    public CronScheduler(Kernel kernel)
    {
        k = kernel;
        k.Db.Exec("""
            CREATE TABLE IF NOT EXISTS cron_jobs(
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                schedule_kind TEXT NOT NULL,
                interval_min INTEGER NOT NULL DEFAULT 60,
                daily_time TEXT NOT NULL DEFAULT '',
                action_kind TEXT NOT NULL,
                payload TEXT NOT NULL DEFAULT '',
                enabled INTEGER NOT NULL DEFAULT 1,
                last_run_ms INTEGER,
                next_run_ms INTEGER NOT NULL,
                runs INTEGER NOT NULL DEFAULT 0,
                last_result TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL
            )
            """);
    }

    public static long ComputeNextRunMs(DateTimeOffset now, string scheduleKind, int intervalMin, string dailyTime)
    {
        if (string.Equals(scheduleKind, "daily", StringComparison.OrdinalIgnoreCase))
        {
            if (!TimeOnly.TryParse(dailyTime, out var t))
                throw new ArgumentException("daily_time must be in HH:mm format (e.g. 09:00).");
            var local = now.LocalDateTime;
            var candidate = new DateTime(local.Year, local.Month, local.Day, t.Hour, t.Minute, 0, DateTimeKind.Local);
            if (candidate <= local) candidate = candidate.AddDays(1);
            return new DateTimeOffset(candidate).ToUnixTimeMilliseconds();
        }
        int mins = Math.Clamp(intervalMin, 5, 10080); // 5 min .. 7 days
        return now.AddMinutes(mins).ToUnixTimeMilliseconds();
    }

    public CronJob Add(string name, string actionKind, string payload = "", int everyMinutes = 0, string dailyTime = "")
    {
        name = (name ?? "").Trim();
        actionKind = (actionKind ?? "").Trim().ToLowerInvariant();
        if (name.Length < 2) throw new ArgumentException("Cron job name is required.");
        if (!AllowedActions.Contains(actionKind))
            throw new ArgumentException("action must be one of: notify, briefing, backup, agent.");
        if (actionKind == "notify" && string.IsNullOrWhiteSpace(payload))
            throw new ArgumentException("payload message is required for notify jobs.");
        if (actionKind == "agent" && string.IsNullOrWhiteSpace(payload))
            throw new ArgumentException("payload goal is required for agent jobs.");

        string schedKind;
        int interval = 0;
        string dTime = "";
        if (!string.IsNullOrWhiteSpace(dailyTime))
        {
            schedKind = "daily";
            dTime = dailyTime.Trim();
        }
        else if (everyMinutes > 0)
        {
            schedKind = "interval";
            interval = Math.Clamp(everyMinutes, 5, 10080);
        }
        else
        {
            throw new ArgumentException("Provide either every_minutes (>= 5) or daily_time (HH:mm).");
        }

        var now = k.Clock.Now;
        var nextMs = ComputeNextRunMs(now, schedKind, interval, dTime);
        var id = Ids.New("cr");
        var created = now.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        var job = new CronJob(id, name, schedKind, interval, dTime, actionKind, (payload ?? "").Trim(), true, null, nextMs, 0, "", created);

        k.Db.Exec("""
            INSERT INTO cron_jobs(id,name,schedule_kind,interval_min,daily_time,action_kind,payload,enabled,last_run_ms,next_run_ms,runs,last_result,created_at)
            VALUES($Id,$Name,$ScheduleKind,$IntervalMin,$DailyTime,$ActionKind,$Payload,1,NULL,$NextRunMs,0,'',$CreatedAt)
            """, job);
        k.Events.Publish("cron.added", new { id, name, schedKind, actionKind });
        return job;
    }

    public List<CronJob> List() =>
        k.Db.Query("SELECT * FROM cron_jobs ORDER BY enabled DESC, next_run_ms ASC", null, Map);

    public bool Remove(string idOrName)
    {
        var q = (idOrName ?? "").Trim();
        if (q.Length == 0) return false;
        var removed = k.Db.Exec("DELETE FROM cron_jobs WHERE id=$q OR lower(name)=lower($q)", new { q });
        return removed > 0;
    }

    public bool SetEnabled(string idOrName, bool enabled)
    {
        var q = (idOrName ?? "").Trim();
        if (q.Length == 0) return false;
        var updated = k.Db.Exec("UPDATE cron_jobs SET enabled=$e WHERE id=$q OR lower(name)=lower($q)", new { q, e = enabled ? 1 : 0 });
        return updated > 0;
    }

    /// <summary>Executes any due cron jobs safely. Called periodically from <see cref="Automations.Tick"/>.</summary>
    public async Task<int> TickDue()
    {
        if (k.Guardian.Halted || Paths.PrivatePaused) return 0;
        var now = k.Clock.Now;
        var nowMs = now.ToUnixTimeMilliseconds();
        var due = k.Db.Query(
            "SELECT * FROM cron_jobs WHERE enabled=1 AND next_run_ms <= $now ORDER BY next_run_ms ASC LIMIT 5",
            new { now = nowMs },
            Map);
        int ran = 0;
        foreach (var job in due)
        {
            var nextMs = ComputeNextRunMs(now, job.ScheduleKind, job.IntervalMin, job.DailyTime);
            string result;
            try
            {
                result = await ExecuteAsync(job);
                ran++;
            }
            catch (Exception e)
            {
                result = "error: " + e.Message;
                Log.Info($"cron '{job.Name}' failed: {e.Message}");
            }
            k.Db.Exec(
                "UPDATE cron_jobs SET last_run_ms=$now, next_run_ms=$next, runs=runs+1, last_result=$res WHERE id=$id",
                new { now = nowMs, next = nextMs, res = result.Length > 220 ? result[..220] : result, id = job.Id });
        }
        return ran;
    }

    async Task<string> ExecuteAsync(CronJob job)
    {
        switch (job.ActionKind)
        {
            case "notify":
                await k.Offer("cron." + job.Id, Severity.Attention, $"{job.Name}: {job.Payload}", null, again: TimeSpan.FromMinutes(1), routine: true);
                return "notified";

            case "briefing":
                var plan = k.Plan();
                var issues = k.Issues(plan);
                var b = k.Briefer.Start(plan, issues, null, null);
                await k.Offer("cron.brief." + job.Id, Severity.Attention, b.Spoken, b.Scene, routine: true);
                return "briefing offered";

            case "backup":
                var path = await Task.Run(() => k.Db.Snapshot(Path.Combine(k.DataDir, "backups")));
                return "backup ok: " + Path.GetFileName(path);

            case "agent":
                var ag = k.Agents.Spawn(job.Payload, role: "analyst", notify: true);
                return "spawned agent " + ag.Id;

            default:
                return "unsupported action";
        }
    }

    static CronJob Map(Row r) => new(
        r.Str("id"),
        r.Str("name"),
        r.Str("schedule_kind"),
        (int)r.Int("interval_min"),
        r.Str("daily_time"),
        r.Str("action_kind"),
        r.Str("payload"),
        r.Bool("enabled"),
        r.TimeN("last_run_ms")?.ToUnixTimeMilliseconds(),
        r.Int("next_run_ms"),
        (int)r.Int("runs"),
        r.Str("last_result"),
        r.Str("created_at"));
}
