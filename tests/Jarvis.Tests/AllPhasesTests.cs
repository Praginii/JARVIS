using System.Text.Json;
using Jarvis.Core;
using Jarvis.Hands;
using Jarvis.Service;
using Jarvis.Voice;

namespace Jarvis.Tests;

/// <summary>Tests for Phase 2 &amp; 3 upgrades: CPU offline STT, coordinate grid vision, self-learning macros, proactive automations, CDP browser client, and CLI AI adapters.</summary>
public sealed class AllPhasesTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-allphases-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public AllPhasesTests() => k = new Kernel(_dir, minds: _ => [new Scripted("local")]);
    public void Dispose() { k.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void All_phase_2_and_3_tools_are_registered_and_classified()
    {
        var run = new Run();
        var names = Tools.For(k, k.Assistant, "test", "en", run, (_, _) => { }, _ => { }).Select(t => t.Name).ToHashSet();

        foreach (var req in new[] { "vision_grid", "macro_save", "macro_run", "macro_list", "macro_forget", "automation_list", "automation_set", "browser_cdp", "ai_cli_status" })
            Assert.Contains(req, names);

        Assert.True(Tools.Outside("browser_cdp"));
        Assert.True(Tools.Acts("macro_run"));
    }

    [Fact]
    public void Macros_round_trip_in_sqlite_without_schema_migration()
    {
        k.Macros.Save("Morning Setup", [new MacroStep("open", "Notepad"), new MacroStep("wait", Ms: 100), new MacroStep("hotkey", "ctrl+n")]);

        var list = k.Macros.List();
        Assert.Single(list);
        Assert.Equal("morning setup", list[0].Name);
        Assert.Equal(3, list[0].Steps.Length);

        k.Macros.Ran("morning setup", true);
        var updated = k.Macros.Get("Morning Setup");
        Assert.NotNull(updated);
        Assert.Equal(1, updated!.Runs);

        Assert.True(k.Macros.Forget("morning setup"));
        Assert.Empty(k.Macros.List());
    }

    [Fact]
    public void Automations_list_and_toggle_cleanly()
    {
        var rules = k.Automations.List();
        Assert.Equal(3, rules.Count);

        k.Automations.Set("morning_briefing", true, "08:30");
        Assert.True(k.Automations.List().First(r => r.Id == "morning_briefing").Enabled);
        Assert.Equal("08:30", k.Settings.Get("automation.morning_briefing.time"));

        Assert.Throws<ArgumentException>(() => k.Automations.Set("nonexistent", true));
    }

    [Fact]
    public async Task Grid_vision_returns_valid_jpeg()
    {
        var jpg = await Ocr.CaptureGridJpeg(640, 0.6);
        if (jpg != null)
        {
            Assert.True(jpg.Length > 200);
            Assert.Equal(0xFF, jpg[0]);
            Assert.Equal(0xD8, jpg[1]);
        }
    }

    [Fact]
    public async Task Browser_cdp_reports_clear_message_when_port_is_closed()
    {
        var msg = await BrowserCdp.Run("tabs", port: 59997);
        Assert.Contains("remote-debugging-port", msg);
    }

    [Fact]
    public void Cpu_stt_and_cli_ai_status_report_cleanly()
    {
        Assert.False(string.IsNullOrWhiteSpace(CpuStt.Dir));
        var st = Json.Element(CliAi.Status());
        Assert.Equal(JsonValueKind.Object, st.ValueKind);
    }
}
