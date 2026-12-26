using System.Text.Json;
using Jarvis.Core;
using Jarvis.Core.Guardian;
using Jarvis.Service;

namespace Jarvis.Tests;

public class HermesFeaturesTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-hermes-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public HermesFeaturesTests()
    {
        Directory.CreateDirectory(_dir);
        k = new Kernel(_dir);
    }

    public void Dispose()
    {
        k.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Skill_quality_gate_patch_merge_and_prune_work_cleanly()
    {
        Assert.False(SkillWorkshop.QualityGate("in ms paint add a", "one-off", new string('x', 80), "verified-recipe").Ok);
        Assert.False(SkillWorkshop.QualityGate("open blank workbook in excel", "one-off", new string('x', 80), "verified-recipe").Ok);
        Assert.False(SkillWorkshop.QualityGate("Good Title", "short", "too short", "verified-recipe").Ok);
        Assert.True(SkillWorkshop.QualityGate("Excel Pivot Summary", "Reusable workflow", "1. Open PivotTable.\n2. Select range and insert summary sheet.", "verified-recipe").Ok);

        // Save, patch in place, merge, and prune noisy junk.
        var a = k.Skills.Save("Git Hygiene", "Clean commits and branching", ["git", "commit", "branch"], "1. Run git status.\n2. Review diff before commit.", "self-created");
        var patched = k.Skills.Patch(a.Slug, "Review diff", "Inspect git diff --stat", appendNote: "Never commit local databases or credential files.");
        Assert.Contains("Inspect git diff --stat", patched.Body);
        Assert.Contains("credential files", patched.Body);

        var b = k.Skills.Save("Git Extra Tips", "Extra git tips", ["rebase", "stash"], "1. Use git stash before switching branch.\n2. Keep commits focused.", "self-created");
        var merged = k.Skills.Merge(a.Slug, b.Slug);
        Assert.Contains("git stash", merged.Body);
        Assert.Null(k.Skills.Read(b.Slug));

        // Seed a noisy non-builtin skill file directly to verify audit/prune detects and removes it.
        var noise = k.Skills.Save("create a chart from the", "Noisy one-off", ["excel", "chart", "data"], "1. Click Insert chart.\n2. Pick column chart for the current sheet.", "self-created");
        var (flagged, removedDry) = k.Skills.PruneDuplicatesAndNoise(dryRun: true);
        Assert.Contains(flagged, f => f.StartsWith(noise.Slug));
        Assert.Empty(removedDry);

        var (_, removedReal) = k.Skills.PruneDuplicatesAndNoise(dryRun: false);
        Assert.Contains(noise.Slug, removedReal);
        Assert.Null(k.Skills.Read(noise.Slug));
    }

    [Fact]
    public void Progressive_disclosure_index_stays_compact_and_loads_only_matched_body()
    {
        var idx = k.Skills.ProgressiveIndex(10);
        Assert.Contains("Skills index", idx);
        Assert.Contains("youtube-single-tab-play", idx);
        Assert.DoesNotContain("NEVER press `m`", idx); // index is metadata only!

        var matched = k.Skills.RelevantBlock("play youtube video song", maxSkills: 1);
        Assert.Contains("youtube-single-tab-play", matched);
        Assert.Contains("youtube_search", matched);
        Assert.Contains("Other skills (call skill_read)", matched);
    }

    [Fact]
    public void SessionSearch_indexes_turns_with_zero_llm_fts5_and_handles_triggers()
    {
        var now = k.Clock.Now.ToUnixTimeMilliseconds();
        k.Db.Exec("INSERT INTO turns(at,who,text,lang) VALUES($a,'owner','Please remind me about the Jaipur video render deadline','en')", new { a = now - 60000 });
        k.Db.Exec("INSERT INTO turns(at,who,text,lang) VALUES($a,'jarvis','Saved your Jaipur render reminder for Friday','en')", new { a = now - 50000 });

        // First call builds turns_fts and backfills pre-existing rows.
        var hits = k.SessionSearch.Search("Jaipur render", limit: 5);
        Assert.Equal(2, hits.Count);
        var ownerOnly = k.SessionSearch.Search("Jaipur", limit: 5, who: "owner");
        Assert.Single(ownerOnly);
        Assert.Contains("deadline", ownerOnly[0].Text);

        // Live INSERT trigger keeps FTS5 synced immediately.
        k.Db.Exec("INSERT INTO turns(at,who,text,lang) VALUES($a,'owner','मेरा नया प्रोजेक्ट कैलकुलेटर है','hi')", new { a = now });
        Assert.Single(k.SessionSearch.Search("कैलकुलेटर", limit: 5));

        // Safe quoting handles punctuation without FTS5 syntax errors.
        Assert.NotEmpty(SessionSearch.ToFtsQuery("hello: (world) *test*"));
        _ = k.SessionSearch.Search("hello: (world) *test*");

        // DELETE trigger removes deleted turns from FTS5.
        k.Db.Exec("DELETE FROM turns");
        Assert.Empty(k.SessionSearch.Search("Jaipur", limit: 5));
    }

    [Fact]
    public void Trajectory_compression_collapses_middle_repeats_and_nudges_periodically()
    {
        var steps = new List<string>
        {
            "app_open(paint) => Paint is open.",
            "click_at(100,100) => NOT DONE. Failed to click",
            "click_at(100,100) => NOT DONE. Failed to click",
            "click_at(100,100) => NOT DONE. Failed to click",
            "screen_look => Found Rectangle button",
            "press(Rectangle) => Selected",
            "drag_at(200,200,400,400) => Dragged",
            "done => Verified rectangle on canvas",
        };
        var compressed = Trajectory.Compress(steps, keepTail: 3, maxChars: 900);
        Assert.Contains("app_open(paint)", compressed);
        Assert.Contains("compressed 4 middle step(s): 1 ok, 3 failed", compressed);
        Assert.Contains("(×3)", compressed);
        Assert.Contains("Verified rectangle on canvas", compressed);

        Assert.False(Trajectory.ShouldNudgeMemory(3, 0, interval: 5));
        Assert.True(Trajectory.ShouldNudgeMemory(5, 0, interval: 5));
        Assert.False(Trajectory.ShouldNudgeMemory(7, 5, interval: 5));
        Assert.True(Trajectory.ShouldNudgeMemory(10, 5, interval: 5));
    }

    [Fact]
    public async Task CronScheduler_adds_computes_next_runs_executes_backup_and_respects_stop()
    {
        var morning = new DateTimeOffset(2026, 12, 26, 8, 30, 0, TimeSpan.FromHours(5.5));
        var sameDay = DateTimeOffset.FromUnixTimeMilliseconds(CronScheduler.ComputeNextRunMs(morning, "daily", 0, "09:00")).ToLocalTime();
        Assert.Equal(26, sameDay.Day);
        var nextDay = DateTimeOffset.FromUnixTimeMilliseconds(CronScheduler.ComputeNextRunMs(morning, "daily", 0, "08:00")).ToLocalTime();
        Assert.Equal(27, nextDay.Day);

        var job = k.Cron.Add("Nightly Backup", "backup", everyMinutes: 60);
        Assert.Single(k.Cron.List());
        // Force due now and execute.
        k.Db.Exec("UPDATE cron_jobs SET next_run_ms=$now WHERE id=$id", new { now = k.Clock.Now.ToUnixTimeMilliseconds() - 1000, id = job.Id });

        k.Guardian.EmergencyStop("test");
        Assert.Equal(0, await k.Cron.TickDue());

        k.Guardian.Resume(Origin.Owner);
        Assert.Equal(1, await k.Cron.TickDue());
        var after = k.Cron.List().Single();
        Assert.Equal(1, after.Runs);
        Assert.StartsWith("backup ok:", after.LastResult);
        Assert.True(k.Cron.Remove(job.Id));
        Assert.Empty(k.Cron.List());
    }

    [Fact]
    public async Task Tools_register_all_new_hermes_tools_and_agent_spawn_isolates_workspace()
    {
        var tools = Tools.For(k, k.Assistant, "test", "en", new Run { Words = "test" }, (_, _) => { }, _ => { });
        foreach (var name in new[] { "skill_manage", "session_search", "cron_add", "cron_list", "cron_remove" })
            Assert.Contains(tools, t => t.Name == name);

        var spawnDef = tools.Single(t => t.Name == "agent_spawn");
        Assert.Contains("isolated", JsonSerializer.Serialize(spawnDef.Parameters));

        // Direct isolated vs non-isolated workspace check.
        var coder = k.Agents.Spawn("Inspect code", role: "coder", maxSteps: 1);
        Assert.NotNull(coder.WorkspaceDir);
        Assert.True(Directory.Exists(coder.WorkspaceDir!));
        k.Agents.Stop(coder.Id);

        var researcher = k.Agents.Spawn("Check topic", role: "researcher", maxSteps: 1, isolated: false);
        Assert.Null(researcher.WorkspaceDir);
        k.Agents.Stop(researcher.Id);

        // Foreign/tainted run cannot mutate skills via skill_manage or add cron jobs.
        var taintedTools = Tools.For(k, k.Assistant, "test", "en", new Run { Words = "test", Foreign = true }, (_, _) => { }, _ => { });
        var blockedSkill = await taintedTools.Single(t => t.Name == "skill_manage").Run(JsonSerializer.SerializeToElement(new { action = "prune" }), default);
        Assert.StartsWith("NOT DONE.", blockedSkill);
        var blockedCron = await taintedTools.Single(t => t.Name == "cron_add").Run(JsonSerializer.SerializeToElement(new { name = "x", action = "notify", payload = "hi", every_minutes = 10 }), default);
        Assert.StartsWith("NOT DONE.", blockedCron);
    }

    [Fact]
    public void CloudMind_default_day_limit_is_1000_and_reports_exact_unavailable_reason()
    {
        Assert.Equal(1000, k.Cloud.DayLimit);
        k.Settings.Set("mind.cloud", "false", Origin.Owner);
        Assert.Contains("switched off", k.Cloud.UnavailableReason() ?? "");
        k.Settings.Set("mind.cloud", "true", Origin.Owner);
        k.Secrets.Set("gemini", "test-key");
        k.Settings.Set("cloud.model.gemini", "gemini-3.1-flash-lite", Origin.Owner);
        k.Settings.Set("cloud.day", "1", Origin.Owner);
        k.Usage.Add("gemini", 10, 5);
        Assert.False(k.Cloud.Available);
        Assert.Contains("Daily request limit reached", k.Cloud.UnavailableReason() ?? "");
    }
}
