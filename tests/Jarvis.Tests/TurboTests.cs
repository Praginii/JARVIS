using System.Text.Json;
using Jarvis.Core;
using Jarvis.Core.Guardian;
using Jarvis.Hands;
using Jarvis.Service;

namespace Jarvis.Tests;

/// <summary>Tests for the high-speed OS control tools: telemetry, tool registration, taint rules, and Guardian enforcement.</summary>
public sealed class TurboTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-turbo-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public TurboTests() => k = new Kernel(_dir, minds: _ => [new Scripted("local")]);
    public void Dispose() { k.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void New_autonomous_tools_are_registered_and_properly_classified()
    {
        var run = new Run();
        var names = Tools.For(k, k.Assistant, "test", "en", run, (_, _) => { }, _ => { }).Select(t => t.Name).ToHashSet();

        foreach (var required in new[] { "windows_list", "system_info", "hotkey", "mouse_action", "clipboard_read", "clipboard_write", "fast_paste", "pc_batch" })
            Assert.Contains(required, names);

        Assert.True(Tools.Outside("clipboard_read"));
        Assert.False(Tools.Outside("system_info"));
        Assert.True(Tools.Acts("hotkey"));
        Assert.True(Tools.Acts("fast_paste"));
        Assert.True(Tools.Acts("pc_batch"));
        Assert.True(Tools.Acts("mouse_action"));
        Assert.True(Capabilities.All.ContainsKey("system.read"));
        Assert.True(Capabilities.All.ContainsKey("clipboard.read"));
        Assert.True(Capabilities.All.ContainsKey("clipboard.write"));
    }

    [Fact]
    public void System_snapshot_returns_valid_machine_telemetry()
    {
        var snap = Sys.Snapshot(5);
        Assert.True(snap.RamTotalGb > 0);
        Assert.InRange(snap.RamPercent, 0, 100);
        Assert.NotEmpty(snap.Disks);
        Assert.InRange(snap.TopProcesses.Count, 1, 5);
    }

    [Fact]
    public async Task System_info_and_windows_list_tools_execute_fast()
    {
        var run = new Run();
        var tools = Tools.For(k, k.Assistant, "test", "en", run, (_, _) => { }, _ => { }).ToDictionary(t => t.Name);

        var sysJson = await tools["system_info"].Run(Json.Element(new { top = 3 }), default);
        var sys = Json.Read<JsonElement>(sysJson);
        Assert.True(sys.Num("ramTotalGb") > 0);

        var wins = await tools["windows_list"].Run(Json.Element(new { }), default);
        Assert.False(string.IsNullOrWhiteSpace(wins));
    }

    [Fact]
    public async Task Emergency_stop_blocks_clipboard_write_and_batch_actions()
    {
        var run = new Run();
        var tools = Tools.For(k, k.Assistant, "test", "en", run, (_, _) => { }, _ => { }).ToDictionary(t => t.Name);
        k.Guardian.EmergencyStop("test");

        var cw = await tools["clipboard_write"].Run(Json.Element(new { text = "hello" }), default);
        Assert.Contains("NOT DONE", cw);

        var batch = await tools["pc_batch"].Run(Json.Element(new { steps = new[] { new { op = "open", target = "Notepad" } } }), default);
        Assert.Contains("NOT DONE", batch);
    }
}
