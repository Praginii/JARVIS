using System.Text.RegularExpressions;
using Jarvis.Core;
using Jarvis.Core.Mind;
using Jarvis.Core.Planning;
using Jarvis.Hands;

namespace Jarvis.Service;

public sealed record MacroStep(string Op, string? Target = null, int? Ms = null);
public sealed record MacroInfo(string Name, MacroStep[] Steps, int Runs, int Failures);

/// <summary>
/// Reusable multi-step desktop macros (0 LLM latency) stored inside the existing SQLite <c>workflows</c> table
/// using a <c>macro:</c> key prefix so no schema migration is needed.
/// </summary>
public sealed class Macros(Kernel k)
{
    const string Prefix = "macro:";
    static string Key(string name) => Prefix + Norm(name);
    static string Norm(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), @"\s+", " ");

    public void Save(string name, MacroStep[] steps)
    {
        var clean = Norm(name);
        if (clean.Length is < 2 or > 48) throw new ArgumentException("Macro name must be 2 to 48 characters.");
        if (steps.Length is 0 or > 12) throw new ArgumentException("Give between 1 and 12 steps.");
        k.Db.Exec(
            "INSERT INTO workflows(id,name,body,updated) VALUES($id,$n,$b,$now) ON CONFLICT(name) DO UPDATE SET body=$b, updated=$now",
            new { id = Ids.New("mac"), n = Key(clean), b = Json.Write(steps), now = k.Clock.Now });
    }

    public MacroInfo? Get(string name)
    {
        return k.Db.Query(
            "SELECT name,body,runs,failures FROM workflows WHERE name=$n",
            new { n = Key(name) },
            r => new MacroInfo(r.Str("name")[Prefix.Length..], Json.Read<MacroStep[]>(r.Str("body")), (int)r.Int("runs"), (int)r.Int("failures"))
        ).FirstOrDefault();
    }

    public List<MacroInfo> List()
    {
        return k.Db.Query(
            "SELECT name,body,runs,failures FROM workflows WHERE name LIKE $p ORDER BY name",
            new { p = Prefix + "%" },
            r => new MacroInfo(r.Str("name")[Prefix.Length..], Json.Read<MacroStep[]>(r.Str("body")), (int)r.Int("runs"), (int)r.Int("failures")));
    }

    public bool Forget(string name) => k.Db.Exec("DELETE FROM workflows WHERE name=$n", new { n = Key(name) }) > 0;
    public void Ran(string name, bool ok) => k.Db.Exec("UPDATE workflows SET runs=runs+1, failures=failures+$f WHERE name=$n", new { n = Key(name), f = ok ? 0 : 1 });
}

public sealed record AutomationRule(string Id, string Label, bool Enabled, string Detail);

/// <summary>
/// Gentle proactive rules running every 30 s inside the core service. Respects quiet/recording/gaming modes
/// and Guardian emergency stop. Never opens, deletes or modifies owner files unattended.
/// </summary>
public sealed class Automations(Kernel k)
{
    bool _lowBatteryWarned;
    string _briefingDay = "";
    readonly HashSet<string> _seenPdfs = new(StringComparer.OrdinalIgnoreCase);
    bool _pdfsSeeded;

    public List<AutomationRule> List() =>
    [
        new("low_battery", "Low battery warning", Enabled("low_battery", true), $"Warns once when battery drops to <= {Threshold("low_battery.level", 20)}% and is not charging."),
        new("downloads_pdf", "New PDF notice", Enabled("downloads_pdf", true), "Notices newly saved PDFs in Downloads without opening them."),
        new("morning_briefing", "Daily morning briefing", Enabled("morning_briefing", false), $"Offers today's plan around {k.Settings.Get("automation.morning_briefing.time", "09:00")}."),
    ];

    public void Set(string id, bool enabled, string? value = null)
    {
        if (id is not ("low_battery" or "downloads_pdf" or "morning_briefing"))
            throw new ArgumentException($"Unknown automation “{id}”. Use low_battery, downloads_pdf or morning_briefing.");
        k.Settings.Set($"automation.{id}", enabled ? "true" : "false", Origin.Owner);
        if (id == "morning_briefing" && !string.IsNullOrWhiteSpace(value))
            k.Settings.Set("automation.morning_briefing.time", value.Trim(), Origin.Owner);
    }

    bool Enabled(string id, bool fallback) => k.Settings.Get($"automation.{id}") is { } v ? v.Equals("true", StringComparison.OrdinalIgnoreCase) : fallback;
    int Threshold(string key, int fallback) => int.TryParse(k.Settings.Get("automation." + key), out var n) ? Math.Clamp(n, 5, 50) : fallback;

    public async Task Tick()
    {
        if (k.Guardian.Halted) return;
        var mode = k.Attention.Mode(k.Presence).Mode;
        if (mode is Quiet.Gaming or Quiet.Recording or Quiet.Privacy) return;

        // 1. Low battery warning
        if (Enabled("low_battery", true))
        {
            var snap = Sys.Snapshot(1);
            var level = Threshold("low_battery.level", 20);
            if (snap.BatteryPercent is { } pct && snap.Charging == false)
            {
                if (pct <= level && !_lowBatteryWarned)
                {
                    _lowBatteryWarned = true;
                    await k.Offer($"battery.{pct}", Severity.Attention, $"Battery is at {pct}% and not charging. Consider plugging in.", null, again: TimeSpan.FromMinutes(30));
                }
            }
            else if (snap.BatteryPercent is > 30 || snap.Charging == true)
            {
                _lowBatteryWarned = false;
            }
        }

        // 2. Downloads new PDF watcher (passive notification only)
        if (Enabled("downloads_pdf", true))
        {
            var dl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(dl))
            {
                try
                {
                    var pdfs = Directory.EnumerateFiles(dl, "*.pdf").ToList();
                    if (!_pdfsSeeded)
                    {
                        foreach (var p in pdfs) _seenPdfs.Add(p);
                        _pdfsSeeded = true;
                    }
                    else
                    {
                        foreach (var p in pdfs)
                        {
                            if (!_seenPdfs.Add(p)) continue;
                            var name = Path.GetFileName(p);
                            await k.Offer("pdf." + Ids.Hash(p)[..8], Severity.Info, $"New PDF downloaded: {name}. Ask me to open or inspect it anytime.", null, again: TimeSpan.FromHours(12));
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Info("downloads_pdf watch skipped: " + e.Message); }
            }
        }

        // 3. Morning briefing scheduler
        if (Enabled("morning_briefing", false))
        {
            var now = k.Clock.Now.LocalDateTime;
            var day = now.ToString("yyyy-MM-dd");
            var want = TimeOnly.TryParse(k.Settings.Get("automation.morning_briefing.time", "09:00"), out var t) ? t : new TimeOnly(9, 0);
            var cur = TimeOnly.FromDateTime(now);
            if (_briefingDay != day && cur >= want && cur <= want.AddMinutes(20))
            {
                _briefingDay = day;
                var plan = k.Plan();
                var issues = k.Issues(plan);
                var b = k.Briefer.Start(plan, issues, null, null);
                await k.Offer("auto.brief." + day, Severity.Attention, b.Spoken, b.Scene, routine: true);
            }
        }

        // 4. Dynamic user-created cron jobs (notify, briefing, checked backup, safe analyst agent)
        try { await k.Cron.TickDue(); }
        catch (Exception e) { Log.Info("cron tick skipped: " + e.Message); }
    }
}
