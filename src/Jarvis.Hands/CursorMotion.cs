namespace Jarvis.Hands;

/// <summary>Trajectory profile for real cursor movement.</summary>
public enum GlideMode
{
    /// <summary>Cubic Bézier wrist-like arc with minimum-jerk velocity and Fitts's Law timing.</summary>
    Human,
    /// <summary>Minimal-arc snappy minimum-jerk motion for quick automation steps.</summary>
    Fast,
    /// <summary>Strictly collinear straight path (essential for Paint shapes, sliders, and selection drags).</summary>
    Linear,
}

/// <summary>One waypoint produced by <see cref="CursorMotion.PlanPath"/>.</summary>
public readonly record struct TrajectoryPoint(int X, int Y, int DelayMs);

/// <summary>Result of a closed-loop cursor glide with post-move OS read-back.</summary>
public readonly record struct GlideResult(bool Ok, int ActualX, int ActualY, double ErrorPx, double DistancePx, int DurationMs, bool Corrected);

/// <summary>
/// Bijective Win32 virtual-desktop coordinate math (supports negative left/top secondary monitors,
/// mixed DPI, ultrawide, and 4K displays with zero rounding drift).
/// </summary>
public static class VirtualDesktop
{
    /// <summary>
    /// Converts physical pixel <paramref name="sx"/>,<paramref name="sy"/> into Win32
    /// <c>SendInput</c> absolute virtual-desktop coordinates (<c>0..65535</c>).
    /// Uses the exact center-of-pixel formula matching Windows' internal <c>floor(abs * size / 65536)</c> decoder.
    /// </summary>
    public static (int Ax, int Ay) ToAbs(int sx, int sy, int vx, int vy, int vw, int vh)
    {
        int w = Math.Max(1, vw), h = Math.Max(1, vh);
        int ax = (int)Math.Clamp(Math.Floor(((sx - vx) + 0.5) * 65536.0 / w), 0, 65535);
        int ay = (int)Math.Clamp(Math.Floor(((sy - vy) + 0.5) * 65536.0 / h), 0, 65535);
        return (ax, ay);
    }

    /// <summary>Exact inverse of <see cref="ToAbs"/> mirroring Windows' kernel decoding.</summary>
    public static (int X, int Y) FromAbs(int ax, int ay, int vx, int vy, int vw, int vh)
    {
        int w = Math.Max(1, vw), h = Math.Max(1, vh);
        int x = vx + (int)Math.Floor(Math.Clamp(ax, 0, 65535) * (double)w / 65536.0);
        int y = vy + (int)Math.Floor(Math.Clamp(ay, 0, 65535) * (double)h / 65536.0);
        return (x, y);
    }

    /// <summary>Clamps pixel coordinates strictly inside the virtual desktop bounds.</summary>
    public static (int X, int Y) Clamp(int sx, int sy, int vx, int vy, int vw, int vh)
    {
        int maxX = vx + Math.Max(1, vw) - 1;
        int maxY = vy + Math.Max(1, vh) - 1;
        return (Math.Clamp(sx, vx, maxX), Math.Clamp(sy, vy, maxY));
    }
}

/// <summary>
/// Pure physics &amp; geometry cursor trajectory planner inspired by open-source
/// <c>WindMouse</c>, <c>ghost-cursor</c>, <c>human_mouse</c>, and <c>simulate_mouse</c> algorithms.
/// Guarantees exact target landing with zero overshoot miss, smooth minimum-jerk acceleration,
/// Fitts's Law duration scaling, and deterministic seeding for testing.
/// </summary>
public static class CursorMotion
{
    /// <summary>5th-order minimum-jerk easing (zero velocity and zero acceleration at both ends).</summary>
    public static double MinimumJerk(double u)
    {
        u = Math.Clamp(u, 0.0, 1.0);
        double u3 = u * u * u;
        return u3 * (10.0 + u * (-15.0 + 6.0 * u));
    }

    /// <summary>Fitts's Law duration estimate (ms) so tiny nudges feel instant and long sweeps stay readable.</summary>
    public static int FittsDurationMs(double distPx, int maxMs, double targetWidthPx = 28.0, GlideMode mode = GlideMode.Human)
    {
        if (distPx < 2.0) return 0;
        double id = Math.Log2(1.0 + distPx / Math.Max(8.0, targetWidthPx));
        double raw = mode switch
        {
            GlideMode.Fast => 30.0 + 28.0 * id,
            GlideMode.Linear => 45.0 + 36.0 * id,
            _ => 48.0 + 44.0 * id,
        };
        int ceil = Math.Max(60, maxMs);
        int floor = mode == GlideMode.Fast ? 35 : 55;
        return (int)Math.Clamp(Math.Round(raw), Math.Min(floor, ceil), ceil);
    }

    /// <summary>Plans a sequence of integer pixel waypoints ending strictly at <paramref name="toX"/>,<paramref name="toY"/>.</summary>
    public static List<TrajectoryPoint> PlanPath(
        int fromX,
        int fromY,
        int toX,
        int toY,
        GlideMode mode = GlideMode.Human,
        int maxMs = 280,
        double targetWidthPx = 28.0,
        int? seed = null)
    {
        double dx = toX - fromX, dy = toY - fromY;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 2.0) return [new(toX, toY, 0)];

        int duration = FittsDurationMs(dist, maxMs, targetWidthPx, mode);
        int steps = mode == GlideMode.Linear
            ? Math.Clamp((int)Math.Ceiling(dist / 14.0), 8, 48)
            : Math.Clamp(duration / 10, 6, 36);
        int stepDelay = Math.Max(4, (int)Math.Round(duration / (double)steps));

        // Unit perpendicular normal for gentle wrist arc.
        double nx = -dy / dist, ny = dx / dist;
        double arcSign = 1.0, arcMag = 0.0, wobble = 0.0;

        if (mode == GlideMode.Human)
        {
            var rng = seed.HasValue ? new Random(seed.Value) : Random.Shared;
            arcSign = rng.Next(2) == 0 ? 1.0 : -1.0;
            // Subtle, realistic arc proportional to distance (capped so it never wanders wildly).
            arcMag = Math.Clamp(dist * (0.045 + rng.NextDouble() * 0.055), 2.0, 58.0);
            wobble = (rng.NextDouble() - 0.5) * Math.Min(1.6, dist * 0.01);
        }
        else if (mode == GlideMode.Fast && dist > 60)
        {
            arcMag = Math.Clamp(dist * 0.015, 0.0, 12.0);
        }

        // Cubic Bézier control points for smooth departure & perpendicular-damped arrival.
        double c1x = fromX + dx * 0.28 + nx * arcSign * arcMag;
        double c1y = fromY + dy * 0.28 + ny * arcSign * arcMag;
        double c2x = fromX + dx * 0.72 + nx * arcSign * (arcMag * 0.42);
        double c2y = fromY + dy * 0.72 + ny * arcSign * (arcMag * 0.42);

        var pts = new List<TrajectoryPoint>(steps);
        for (int i = 1; i <= steps; i++)
        {
            if (i == steps)
            {
                pts.Add(new(toX, toY, 0));
                break;
            }

            double u = i / (double)steps;
            double t = MinimumJerk(u);
            double px, py;

            if (mode == GlideMode.Linear)
            {
                px = fromX + dx * t;
                py = fromY + dy * t;
            }
            else
            {
                double omt = 1.0 - t;
                px = omt * omt * omt * fromX
                   + 3.0 * omt * omt * t * c1x
                   + 3.0 * omt * t * t * c2x
                   + t * t * t * toX;
                py = omt * omt * omt * fromY
                   + 3.0 * omt * omt * t * c1y
                   + 3.0 * omt * t * t * c2y
                   + t * t * t * toY;

                // Tiny decaying mid-path organic tremor (vanishes cleanly by final 20%).
                if (mode == GlideMode.Human && wobble != 0.0 && u < 0.8)
                {
                    double env = Math.Sin(u * Math.PI) * (1.0 - u / 0.8);
                    double j = Math.Sin(u * 11.0) * wobble * env;
                    px += nx * j;
                    py += ny * j;
                }
            }

            // Slight variable dwell: slightly longer near start/end, brisk in the middle.
            double speedWeight = 1.0 + 0.35 * Math.Abs(u - 0.5) * 2.0;
            int delay = Math.Max(4, (int)Math.Round(stepDelay * speedWeight * 0.86));
            pts.Add(new((int)Math.Round(px), (int)Math.Round(py), delay));
        }
        return pts;
    }

    /// <summary>Euclidean landing error in pixels.</summary>
    public static double PixelError(int actualX, int actualY, int targetX, int targetY)
    {
        double dx = actualX - targetX, dy = actualY - targetY;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>True when a closed-loop micro-correction snap should fire after a glide.</summary>
    public static bool MicroCorrectionNeeded(int actualX, int actualY, int targetX, int targetY, int tolerancePx = 2)
        => Math.Abs(actualX - targetX) > tolerancePx || Math.Abs(actualY - targetY) > tolerancePx;

    /// <summary>Parses a tool string mode into <see cref="GlideMode"/> (defaults to <see cref="GlideMode.Human"/>).</summary>
    public static GlideMode ParseMode(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch
    {
        "fast" => GlideMode.Fast,
        "linear" or "straight" => GlideMode.Linear,
        _ => GlideMode.Human,
    };
}
