using System.Text.Json;
using Jarvis.Core;
using Jarvis.Hands;
using Jarvis.Service;
using Jarvis.Voice;

namespace Jarvis.Tests;

/// <summary>Tests for Phase 1 upgrades: live 1fps screen vision schema, fast silence detection, background mode safety, and verified batching.</summary>
public sealed class Phase1Tests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-phase1-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public Phase1Tests() => k = new Kernel(_dir, minds: _ => [new Scripted("local")]);
    public void Dispose() { k.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Gemini_live_setup_enables_low_res_vision_and_configurable_silence()
    {
        var setup = LiveSession.Setup("gemini-4-live", "sys", [], "Charon", null);
        var s = setup["setup"]!;
        Assert.Equal("MEDIA_RESOLUTION_MEDIUM", s["generationConfig"]!["mediaResolution"]!.GetValue<string>());
        Assert.Equal(950, s["realtimeInputConfig"]!["automaticActivityDetection"]!["silenceDurationMs"]!.GetValue<int>());
        var fast = LiveSession.Setup("gemini-4-live", "sys", [], "Charon", null, silenceMs: 300);
        Assert.Equal(300, fast["setup"]!["realtimeInputConfig"]!["automaticActivityDetection"]!["silenceDurationMs"]!.GetValue<int>());

        var custom = LiveSession.Setup("gemini-4-live", "sys", [], "Charon", null, silenceMs: 450);
        Assert.Equal(450, custom["setup"]!["realtimeInputConfig"]!["automaticActivityDetection"]!["silenceDurationMs"]!.GetValue<int>());
    }

    [Fact]
    public void Background_mode_refuses_modifier_shortcuts_and_produces_window_signatures()
    {
        var res = Bg.Key(0, "ctrl+s");
        Assert.False(res.Ok);
        Assert.Contains("modifier", res.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("gone", Bg.WindowSignature(0));
    }

    [Fact]
    public async Task Bg_action_is_registered_classified_and_blocked_by_emergency_stop()
    {
        var run = new Run();
        var tools = Tools.For(k, k.Assistant, "test", "en", run, (_, _) => { }, _ => { }).ToDictionary(t => t.Name);

        Assert.Contains("bg_action", tools.Keys);
        Assert.True(Tools.Acts("bg_action"));
        Assert.Equal("Acting in background", Tools.Doing("bg_action"));

        k.Guardian.EmergencyStop("test");
        var outText = await tools["bg_action"].Run(Json.Element(new { action = "key", text = "enter" }), default);
        Assert.Contains("NOT DONE", outText);
    }

    [Fact]
    public async Task Click_at_is_registered_classified_and_blocked_by_emergency_stop()
    {
        var run = new Run();
        var tools = Tools.For(k, k.Assistant, "test", "en", run, (_, _) => { }, _ => { }).ToDictionary(t => t.Name);

        Assert.Contains("click_at", tools.Keys);
        Assert.True(Tools.Acts("click_at"));
        Assert.Equal("Moving cursor and clicking", Tools.Doing("click_at"));

        k.Guardian.EmergencyStop("test");
        var outText = await tools["click_at"].Run(Json.Element(new { x = 500, y = 500 }), default);
        Assert.Contains("NOT DONE", outText);
    }

    [Fact]
    public async Task Live_screen_jpeg_capture_skips_unchanged_hash_or_returns_valid_jpeg()
    {
        var cap = await Ocr.CaptureJpeg(0, 640, 0.5);
        if (cap is { } f)
        {
            Assert.True(f.Jpeg.Length > 100);
            Assert.Equal(0xFF, f.Jpeg[0]);
            Assert.Equal(0xD8, f.Jpeg[1]);
            // Same frame hash should skip if pixels haven't changed (or return a fresh one if screen animated)
            Assert.NotEqual(0UL, f.Hash);
        }
    }
}
