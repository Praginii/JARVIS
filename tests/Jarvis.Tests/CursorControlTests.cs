using Jarvis.Core.Guardian;
using Jarvis.Hands;
using Jarvis.Service;

namespace Jarvis.Tests;

public class CursorControlTests
{
    [Theory]
    [InlineData(0, 0, 1920, 1080)]       // standard Full HD
    [InlineData(0, 0, 2560, 1440)]       // QHD
    [InlineData(0, 0, 3840, 2160)]       // 4K
    [InlineData(-1920, 0, 3840, 1080)]   // secondary monitor to the LEFT
    [InlineData(-1920, -1080, 5760, 2160)] // negative X and Y multi-monitor grid
    public void VirtualDesktop_ToAbs_is_bijective_with_zero_pixel_error(int vx, int vy, int vw, int vh)
    {
        var xs = new[] { vx, vx + 1, vx + vw / 4, vx + vw / 2, vx + (vw * 3) / 4, vx + vw - 2, vx + vw - 1 };
        var ys = new[] { vy, vy + 1, vy + vh / 4, vy + vh / 2, vy + (vh * 3) / 4, vy + vh - 2, vy + vh - 1 };

        foreach (var x in xs)
            foreach (var y in ys)
            {
                var (ax, ay) = VirtualDesktop.ToAbs(x, y, vx, vy, vw, vh);
                Assert.InRange(ax, 0, 65535);
                Assert.InRange(ay, 0, 65535);
                var (rx, ry) = VirtualDesktop.FromAbs(ax, ay, vx, vy, vw, vh);
                Assert.Equal(x, rx);
                Assert.Equal(y, ry);
            }
    }

    [Fact]
    public void VirtualDesktop_Clamp_respects_negative_and_positive_bounds()
    {
        Assert.Equal((-1920, -1080), VirtualDesktop.Clamp(-5000, -3000, -1920, -1080, 5760, 2160));
        Assert.Equal((3839, 1079), VirtualDesktop.Clamp(9999, 9999, -1920, -1080, 5760, 2160));
        Assert.Equal((100, 200), VirtualDesktop.Clamp(100, 200, -1920, -1080, 5760, 2160));
    }

    [Fact]
    public void MinimumJerk_starts_and_ends_smoothly_at_exact_unit_bounds()
    {
        Assert.Equal(0.0, CursorMotion.MinimumJerk(0.0), 6);
        Assert.Equal(0.5, CursorMotion.MinimumJerk(0.5), 6);
        Assert.Equal(1.0, CursorMotion.MinimumJerk(1.0), 6);
        Assert.True(CursorMotion.MinimumJerk(0.1) < 0.02);   // gentle start
        Assert.True(CursorMotion.MinimumJerk(0.9) > 0.98);   // gentle stop
        Assert.True(CursorMotion.MinimumJerk(0.6) > CursorMotion.MinimumJerk(0.4));
    }

    [Fact]
    public void FittsDurationMs_scales_with_distance_and_mode()
    {
        int shortHuman = CursorMotion.FittsDurationMs(20, 280, mode: GlideMode.Human);
        int longHuman = CursorMotion.FittsDurationMs(900, 280, mode: GlideMode.Human);
        int longFast = CursorMotion.FittsDurationMs(900, 280, mode: GlideMode.Fast);

        Assert.Equal(0, CursorMotion.FittsDurationMs(0.5, 280));
        Assert.True(longHuman > shortHuman);
        Assert.True(longFast <= longHuman);
        Assert.InRange(longHuman, 55, 280);
    }

    [Fact]
    public void Human_path_arcs_naturally_and_lands_on_exact_target()
    {
        var pts = CursorMotion.PlanPath(100, 100, 900, 500, GlideMode.Human, maxMs: 280, seed: 42);
        Assert.True(pts.Count >= 6);
        Assert.Equal((900, 500), (pts[^1].X, pts[^1].Y));
        Assert.Equal(0, pts[^1].DelayMs);

        // Verify genuine perpendicular arc deviation from straight chord.
        double dx = 800, dy = 400, len = Math.Sqrt(dx * dx + dy * dy);
        double maxDev = pts.Max(p => Math.Abs((p.X - 100) * (-dy) + (p.Y - 100) * dx) / len);
        Assert.True(maxDev > 3.0, $"Expected natural arc curvature, got maxDev={maxDev:F2}px");
    }

    [Fact]
    public void Linear_path_stays_strictly_collinear_and_lands_on_exact_target()
    {
        var pts = CursorMotion.PlanPath(120, 200, 820, 600, GlideMode.Linear, maxMs: 360);
        Assert.True(pts.Count >= 8);
        Assert.Equal((820, 600), (pts[^1].X, pts[^1].Y));

        double dx = 700, dy = 400, len = Math.Sqrt(dx * dx + dy * dy);
        double maxDev = pts.Max(p => Math.Abs((p.X - 120) * (-dy) + (p.Y - 200) * dx) / len);
        Assert.True(maxDev <= 1.0, $"Linear drag drifted off chord by {maxDev:F2}px");
    }

    [Fact]
    public void MicroCorrection_triggers_only_beyond_tolerance()
    {
        Assert.False(CursorMotion.MicroCorrectionNeeded(500, 500, 500, 500));
        Assert.False(CursorMotion.MicroCorrectionNeeded(502, 498, 500, 500));
        Assert.True(CursorMotion.MicroCorrectionNeeded(503, 500, 500, 500));
        Assert.Equal(5.0, CursorMotion.PixelError(103, 204, 100, 200), 6);
    }

    [Fact]
    public void ParseMode_maps_aliases_cleanly()
    {
        Assert.Equal(GlideMode.Fast, CursorMotion.ParseMode("FAST"));
        Assert.Equal(GlideMode.Linear, CursorMotion.ParseMode("straight"));
        Assert.Equal(GlideMode.Linear, CursorMotion.ParseMode("linear"));
        Assert.Equal(GlideMode.Human, CursorMotion.ParseMode(null));
    }

    [Fact]
    public async Task Cursor_tools_are_registered_and_blocked_by_emergency_stop()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jarvis-cursor-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            using var k = new Kernel(dir);
            var tools = Tools.For(k, k.Assistant, "test", "en", new Run { Words = "move cursor" }, (_, _) => { }, _ => { });
            var move = tools.Single(t => t.Name == "move_cursor");
            var nudge = tools.Single(t => t.Name == "nudge_cursor");
            Assert.Contains("mode", System.Text.Json.JsonSerializer.Serialize(move.Parameters));
            Assert.Contains("dx", System.Text.Json.JsonSerializer.Serialize(nudge.Parameters));

            k.Guardian.EmergencyStop("test");
            var blocked = await nudge.Run(System.Text.Json.JsonSerializer.SerializeToElement(new { dx = 10, dy = -5 }), default);
            Assert.StartsWith("NOT DONE.", blocked);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
