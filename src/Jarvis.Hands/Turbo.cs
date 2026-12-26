using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Jarvis.Core.Guardian;

namespace Jarvis.Hands;

/// <summary>Fast Win32 Unicode clipboard access (&lt;1 ms, no WPF/WinForms dependency).</summary>
public static class Clip
{
    const uint CfUnicodeText = 13;
    const uint GmemMoveable = 0x0002;

    [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(nint hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern nint GetClipboardData(uint uFormat);
    [DllImport("user32.dll", SetLastError = true)] static extern nint SetClipboardData(uint uFormat, nint hMem);
    [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint GlobalLock(nint hMem);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalUnlock(nint hMem);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint GlobalFree(nint hMem);

    static bool TryOpen()
    {
        for (int i = 0; i < 6; i++)
        {
            if (OpenClipboard(0)) return true;
            Thread.Sleep(10);
        }
        return false;
    }

    public static string? Read()
    {
        if (!TryOpen()) return null;
        try
        {
            if (!IsClipboardFormatAvailable(CfUnicodeText)) return "";
            var h = GetClipboardData(CfUnicodeText);
            if (h == 0) return "";
            var p = GlobalLock(h);
            if (p == 0) return "";
            try { return Marshal.PtrToStringUni(p) ?? ""; }
            finally { GlobalUnlock(h); }
        }
        finally { CloseClipboard(); }
    }

    public static bool Write(string text)
    {
        if (!TryOpen()) return false;
        nint h = 0;
        try
        {
            if (!EmptyClipboard()) return false;
            var chars = text + "\0";
            var bytes = (nuint)(chars.Length * 2);
            h = GlobalAlloc(GmemMoveable, bytes);
            if (h == 0) return false;
            var p = GlobalLock(h);
            if (p == 0) return false;
            try { Marshal.Copy(chars.ToCharArray(), 0, p, chars.Length); }
            finally { GlobalUnlock(h); }
            if (SetClipboardData(CfUnicodeText, h) == 0) return false;
            h = 0; // owned by Windows once SetClipboardData succeeds
            return true;
        }
        finally
        {
            if (h != 0) GlobalFree(h);
            CloseClipboard();
        }
    }
}

public sealed record ProcInfo(string Name, int Pid, double MemoryMb);
public sealed record DiskInfo(string Drive, double FreeGb, double TotalGb);
public sealed record SysSnapshot(
    double RamUsedGb,
    double RamTotalGb,
    int RamPercent,
    int? BatteryPercent,
    bool? Charging,
    double UptimeHours,
    int ScreenWidth,
    int ScreenHeight,
    string? ActiveWindow,
    List<DiskInfo> Disks,
    List<ProcInfo> TopProcesses);

/// <summary>Instant OS telemetry and window inventory (&lt;15 ms).</summary>
public static class Sys
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    public static SysSnapshot Snapshot(int topProcesses = 8)
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        double totalGb = 0, usedGb = 0; int load = 0;
        if (GlobalMemoryStatusEx(ref mem))
        {
            totalGb = Math.Round(mem.ullTotalPhys / 1073741824.0, 1);
            usedGb = Math.Round((mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0, 1);
            load = (int)mem.dwMemoryLoad;
        }

        int? bat = null; bool? charging = null;
        if (GetSystemPowerStatus(out var pwr) && pwr.BatteryLifePercent <= 100 && pwr.BatteryFlag != 128)
        {
            bat = pwr.BatteryLifePercent;
            charging = pwr.ACLineStatus == 1;
        }

        var disks = DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
            .Select(d => new DiskInfo(d.Name.TrimEnd('\\'), Math.Round(d.AvailableFreeSpace / 1073741824.0, 1), Math.Round(d.TotalSize / 1073741824.0, 1)))
            .ToList();

        var procs = Process.GetProcesses()
            .Select(p =>
            {
                try { return new ProcInfo(p.ProcessName, p.Id, Math.Round(p.WorkingSet64 / 1048576.0, 1)); }
                catch { return null; }
                finally { p.Dispose(); }
            })
            .Where(p => p != null)
            .Select(p => p!)
            .OrderByDescending(p => p.MemoryMb)
            .Take(Math.Clamp(topProcesses, 1, 20))
            .ToList();

        var active = Desk.Working() is { } w ? $"{Desk.Name(w)} — {w.Title}" : null;
        return new(
            usedGb, totalGb, load, bat, charging,
            Math.Round(Environment.TickCount64 / 3600000.0, 1),
            Win.GetSystemMetrics(78), Win.GetSystemMetrics(79),
            active, disks, procs);
    }
}

public sealed partial class HandsService
{
    /// <summary>Pastes text instantaneously via the clipboard + Ctrl+V, then restores the previous clipboard contents.</summary>
    public async Task<Outcome> FastPaste(string text, nint window = 0, CancellationToken c = default)
    {
        if (string.IsNullOrEmpty(text)) return new(false, "Nothing to paste.");
        await One.WaitAsync(c);
        try
        {
            var h = window != 0 ? window : Win.GetForegroundWindow();
            Guard(h);
            if (window != 0 && !await Desk.Focus(h, c)) return new(false, "I couldn't bring that window to the front.");

            IUIAutomationElement? el = null;
            try { el = Uia.Auto.GetFocusedElement(); } catch (COMException) { }
            if (el != null)
            {
                if (el.CurrentIsPassword != 0) return new(false, "That's a password field. Please type it yourself.");
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern { CurrentIsReadOnly: not 0 })
                    return new(false, "That field is read-only.");
            }

            if (!await Released(c)) return new(false, StillHeld);
            var was = el == null ? null : Value(el); var landed = false;
            var prior = Clip.Read();
            var wrote = Clip.Write(text);
            if (!wrote) return new(false, "Windows clipboard is busy; couldn't paste.");

            try
            {
                if (Win.GetForegroundWindow() != h) return new(false, "The window changed before I could paste.");
                Win.INPUT[] seq = [Vk(0x11, false), Vk(0x56, false), Vk(0x56, true), Vk(0x11, true)];
                if (Win.SendInput((uint)seq.Length, seq, Marshal.SizeOf<Win.INPUT>()) != seq.Length)
                    return new(false, "Windows blocked the paste shortcut.");
                await Task.Delay(90, c);
                var now = el == null ? null : Value(el); landed = now != null && now != was && Match.Norm(now).Contains(Match.Norm(text.Length > 200 ? text[..200] : text));
            }
            finally
            {
                if (prior != null) { await Task.Delay(60, CancellationToken.None); Clip.Write(prior); }
            }

            return new(true, landed ? $"Pasted {text.Length} characters." : "Pasted, but I couldn't read the field back to check.", landed, new { characters = text.Length, method = "fast_paste" });
        }
        finally { One.Release(); }
    }

    /// <summary>Performs right_click, double_click, middle_click or hover on a verified target.</summary>
    public async Task<Outcome> MouseAct(Target t, string action, CancellationToken c = default)
    {
        var act = action.ToLowerInvariant();
        if (act is not ("right_click" or "double_click" or "middle_click" or "hover"))
            throw new ArgumentException($"Unknown mouse action “{action}”. Use right_click, double_click, middle_click or hover.");

        await One.WaitAsync(c);
        try
        {
            Guard(t.Window);
            if (!await Desk.Focus(t.Window, c)) return new(false, "I couldn't bring that window to the front.");
            var short_ = t.Name.Length > 70 ? t.Name[..68].TrimEnd() + "…" : t.Name;
            var mark = Takeover.Mark();
            if (pointer != null) { pointer.Mark("box", t, null); await Task.Delay(Math.Min(pointer.Move(t.Cx, t.Cy), 180) + 20, c); }
            if (Takeover.HumanActedSince(mark)) { pointer?.Clear(); return new(false, "You took over, so I stopped."); }
            if (!Still(t)) { pointer?.Clear(); return new(false, $"“{short_}” moved before I could act on it."); }

            var p = new Point { X = t.Cx, Y = t.Cy };
            if (!Win.PointBelongsTo(p, t.Window)) { pointer?.Clear(); return new(false, "Something is covering it."); }
            if (!await Released(c)) { pointer?.Clear(); return new(false, StillHeld); }

            Win.GetCursorPos(out var home);
            if (!await Glide(p.X, p.Y, 220, c)) { pointer?.Clear(); return new(false, "You took over, so I stopped."); }
            Win.INPUT I(uint f) => new() { Type = 0, M = Win.AbsMouse(p.X, p.Y, f) };

            Win.INPUT[] seq = act switch
            {
                "right_click" => [I(0x0001), I(0x0008), I(0x0010)],
                "middle_click" => [I(0x0001), I(0x0020), I(0x0040)],
                "double_click" => [I(0x0001), I(0x0002), I(0x0004), I(0x0002), I(0x0004)],
                _ => [I(0x0001)],
            };
            var before = Snapshot(t.Window); var title = Win.Title(t.Window);
            if (!Win.SendMouse(seq)) { pointer?.Clear(); return new(false, "Windows blocked the mouse."); }
            await Task.Delay(act == "hover" ? 200 : 60, c);
            if (act != "hover") Win.MoveAbs(home.X, home.Y);
            var seen = await Reacted(t.Window, title, before, 10, c);
            pointer?.Clear();
            _sight = null;
            return new(true, seen ? $"{act.Replace('_', ' ')} on {short_}." : $"I did a {act.Replace('_', ' ')} on {short_}, but I can't see that anything changed.", seen, new { t.Name, action = act, at = new { x = t.Cx, y = t.Cy } });
        }
        finally { One.Release(); }
    }

    /// <summary>Where a 0..1000 point lies on the primary screen, which is the one the picture for the model is taken from.</summary>
    public static (int X, int Y) ScreenPoint(int normX, int normY, int width, int height) =>
        ((int)Math.Round(normX / 1000.0 * Math.Max(1, width - 1)), (int)Math.Round(normY / 1000.0 * Math.Max(1, height - 1)));

    /// <summary>Smoothly moves the real cursor (no click, no drag) to normalized 0..1000 primary-screen coordinates with closed-loop landing check.</summary>
    public async Task<Outcome> MoveCursor(int normX, int normY, CancellationToken c = default, GlideMode mode = GlideMode.Human)
    {
        if (normX is < 0 or > 1000 || normY is < 0 or > 1000)
            throw new ArgumentException("Coordinates must be between 0 and 1000.");

        await One.WaitAsync(c);
        try
        {
            var (sx, sy) = ScreenPoint(normX, normY, Win.GetSystemMetrics(0), Win.GetSystemMetrics(1));
            pointer?.Move(sx, sy);
            var g = await GlideVerified(sx, sy, 280, c, mode);
            if (!g.Ok) { pointer?.Clear(); return new(false, "You took over, so I stopped moving the cursor."); }
            await Task.Delay(50, c);
            var note = g.Corrected ? " (micro-corrected)" : "";
            return new(true, $"Moved cursor to ({g.ActualX}, {g.ActualY}) [err={g.ErrorPx:0.#}px, {g.DurationMs}ms, {mode.ToString().ToLowerInvariant()}]{note}.", g.ErrorPx <= 2.0, new { x = g.ActualX, y = g.ActualY, targetX = sx, targetY = sy, normX, normY, errorPx = g.ErrorPx, distancePx = g.DistancePx, durationMs = g.DurationMs, mode = mode.ToString().ToLowerInvariant(), corrected = g.Corrected });
        }
        finally { One.Release(); }
    }

    /// <summary>Nudges the real cursor relative by (dx, dy) physical pixels (clamped safely to virtual desktop) with closed-loop verification.</summary>
    public async Task<Outcome> NudgeCursor(int dx, int dy, CancellationToken c = default)
    {
        dx = Math.Clamp(dx, -300, 300);
        dy = Math.Clamp(dy, -300, 300);
        if (dx == 0 && dy == 0) return new(false, "Both dx and dy are 0; nothing to nudge.");

        await One.WaitAsync(c);
        try
        {
            Win.GetCursorPos(out var cur);
            var (tx, ty) = Win.ClampVirtual(cur.X + dx, cur.Y + dy);
            pointer?.Move(tx, ty);
            var g = await GlideVerified(tx, ty, 160, c, GlideMode.Fast, targetWidthPx: 14.0);
            if (!g.Ok) { pointer?.Clear(); return new(false, "You took over, so I stopped nudging the cursor."); }
            int sw = Math.Max(1, Win.GetSystemMetrics(0) - 1), sh = Math.Max(1, Win.GetSystemMetrics(1) - 1);
            int nx = (int)Math.Clamp(Math.Round(g.ActualX * 1000.0 / sw), 0, 1000);
            int ny = (int)Math.Clamp(Math.Round(g.ActualY * 1000.0 / sh), 0, 1000);
            return new(true, $"Nudged cursor by ({dx:+0;-0;0}, {dy:+0;-0;0}) to ({g.ActualX}, {g.ActualY}) [norm=({nx},{ny}), err={g.ErrorPx:0.#}px].", g.ErrorPx <= 2.0, new { x = g.ActualX, y = g.ActualY, dx, dy, normX = nx, normY = ny, errorPx = g.ErrorPx, corrected = g.Corrected });
        }
        finally { One.Release(); }
    }

    /// <summary>Moves the real cursor smoothly and clicks at normalized 0..1000 primary-screen coordinates (from live screen vision) with closed-loop verification.</summary>
    public async Task<Outcome> ClickAt(int normX, int normY, string button = "left", int count = 1, CancellationToken c = default)
    {
        if (normX is < 0 or > 1000 || normY is < 0 or > 1000)
            throw new ArgumentException("Coordinates must be between 0 and 1000.");

        await One.WaitAsync(c);
        try
        {
            var (sx, sy) = ScreenPoint(normX, normY, Win.GetSystemMetrics(0), Win.GetSystemMetrics(1));
            var pt = new Point { X = sx, Y = sy };
            var rawHit = Win.WindowFromPoint(pt);
            var hit = rawHit != 0 && Win.GetAncestor(rawHit, 2) is var anc && anc != 0 ? anc : rawHit;
            if (hit == 0) return new(false, "Nothing is at that point on screen.");
            Guard(hit);
            // If Windows blocks SetForegroundWindow (common on Edge alert/print dialogs), still click when the target pixel is visibly unobstructed.
            if (!await Desk.Focus(hit, c) && !Win.PointBelongsTo(pt, hit)) return new(false, "I couldn't bring that window to the front.");
            if (!await Released(c)) return new(false, StillHeld);

            if (pointer != null)
            {
                pointer.Mark("box", new Target("", "point", sx - 10, sy - 10, 20, 20, 1, "vision") { Window = hit }, null);
                pointer.Move(sx, sy);
            }
            var g = await GlideVerified(sx, sy, 260, c, GlideMode.Human, targetWidthPx: 20.0);
            if (!g.Ok) { pointer?.Clear(); return new(false, "You took over, so I stopped."); }

            Win.INPUT I(uint f) => new() { Type = 0, M = Win.AbsMouse(sx, sy, f) };
            var (down, up) = button.ToLowerInvariant() switch
            {
                "right" or "right_click" => (0x0008u, 0x0010u),
                "middle" or "middle_click" => (0x0020u, 0x0040u),
                _ => (0x0002u, 0x0004u),
            };
            Win.INPUT[] seq = count >= 2
                ? [I(0x0001), I(down), I(up), I(down), I(up)]
                : [I(0x0001), I(down), I(up)];
            var before = Snapshot(hit); var title = Win.Title(hit);
            pointer?.Press();
            if (!Win.SendMouse(seq)) { pointer?.Clear(); return new(false, "Windows blocked the mouse."); }
            var seen = await Reacted(hit, title, before, 8, c);
            pointer?.Clear();
            _sight = null;
            return new(true, $"Clicked {button} at ({g.ActualX}, {g.ActualY}) [err={g.ErrorPx:0.#}px] in {Desk.Name(Desk.Of(hit))}" + (seen ? "." : ", but I can't see that anything changed."), seen, new { x = g.ActualX, y = g.ActualY, targetX = sx, targetY = sy, errorPx = g.ErrorPx, corrected = g.Corrected, normX, normY, button, count });
        }
        finally { One.Release(); }
    }

    /// <summary>
    /// Smoothly drags the real mouse cursor from (x1, y1) to (x2, y2) in 0..1000 primary-screen coordinates
    /// (inspired by <c>walidboulanouar/freefall</c>'s <c>drag</c>, MIT License).
    /// Useful for drawing shapes/lines in Paint, dragging sliders, resizing panels, or moving files.
    /// Always releases the button inside <c>finally</c> and yields immediately on real human input.
    /// </summary>
    /// <summary>Turns the wheel over one spot, for a part of a window that scrolls on its own. Positive notches go down.</summary>
    public async Task<Outcome> WheelAt(int normX, int normY, int notches, CancellationToken c = default)
    {
        if (normX is < 0 or > 1000 || normY is < 0 or > 1000) throw new ArgumentException("Coordinates must be between 0 and 1000.");
        notches = Math.Clamp(notches, -15, 15);
        if (notches == 0) return new(false, "Nothing to scroll.");
        await One.WaitAsync(c);
        try
        {
            var (sx, sy) = ScreenPoint(normX, normY, Win.GetSystemMetrics(0), Win.GetSystemMetrics(1));
            var hit = Win.GetAncestor(Win.WindowFromPoint(new Point { X = sx, Y = sy }), 2);
            if (hit == 0) return new(false, "Nothing is at that point on screen.");
            Guard(hit);
            if (!await Released(c)) return new(false, StillHeld);
            Win.GetCursorPos(out var home);
            if (!await Glide(sx, sy, 200, c)) return new(false, "You took over, so I stopped.");
            var before = Snapshot(hit); var title = Win.Title(hit); var mark = Takeover.Mark();
            var wheel = Win.AbsMouse(sx, sy, 0x0800); wheel.Data = unchecked((uint)(notches > 0 ? -120 : 120));
            for (var i = 0; i < Math.Abs(notches); i++)
            {
                if (Takeover.HumanActedSince(mark)) return new(false, "You took over, so I stopped scrolling.");
                if (!Win.SendMouse(new Win.INPUT { Type = 0, M = wheel })) return new(false, "Windows blocked the mouse.");
                await Task.Delay(30, c);
            }
            var seen = await Reacted(hit, title, before, 6, c);
            Win.MoveAbs(home.X, home.Y);
            _sight = null;
            return new(true, seen ? "Scrolled." : "I turned the wheel there, but I can't see that anything moved.", seen, new { x = sx, y = sy, notches });
        }
        finally { One.Release(); }
    }

    public async Task<Outcome> DragAt(int x1, int y1, int x2, int y2, string button = "left", CancellationToken c = default)
    {
        if (x1 is < 0 or > 1000 || y1 is < 0 or > 1000 || x2 is < 0 or > 1000 || y2 is < 0 or > 1000)
            throw new ArgumentException("Coordinates must be between 0 and 1000.");

        await One.WaitAsync(c);
        try
        {
            int sw = Win.GetSystemMetrics(0), sh = Win.GetSystemMetrics(1);
            var (sx1, sy1) = ScreenPoint(x1, y1, sw, sh);
            var (sx2, sy2) = ScreenPoint(x2, y2, sw, sh);
            var pt1 = new Point { X = sx1, Y = sy1 };
            var rawHit = Win.WindowFromPoint(pt1);
            var hit = rawHit != 0 && Win.GetAncestor(rawHit, 2) is var anc && anc != 0 ? anc : rawHit;
            if (hit == 0) return new(false, "Nothing is at the start point on screen.");
            Guard(hit);
            if (!await Desk.Focus(hit, c) && !Win.PointBelongsTo(pt1, hit)) return new(false, "I couldn't bring that window to the front.");
            if (!await Released(c)) return new(false, StillHeld);

            var (down, up) = button.ToLowerInvariant() switch
            {
                "right" => (0x0008u, 0x0010u),
                "middle" => (0x0020u, 0x0040u),
                _ => (0x0002u, 0x0004u),
            };
            Win.INPUT I(int x, int y, uint f) => new() { Type = 0, M = Win.AbsMouse(x, y, f) };

            pointer?.Move(sx1, sy1);
            var gStart = await GlideVerified(sx1, sy1, 220, c, GlideMode.Fast);
            if (!gStart.Ok) { pointer?.Clear(); return new(false, "You took over, so I stopped."); }

            var mark = Takeover.Mark();
            bool pressed = false;
            int releaseX = gStart.ActualX, releaseY = gStart.ActualY;
            try
            {
                pointer?.Press();
                if (!Win.SendMouse(I(sx1, sy1, 0x0001), I(sx1, sy1, down))) { pointer?.Clear(); return new(false, "Windows blocked the mouse."); }
                pressed = true;
                await Task.Delay(35, c);
                pointer?.Move(sx2, sy2);

                // Strictly collinear Linear minimum-jerk path so Paint shapes, lines, and sliders stay razor-straight.
                var dragPath = CursorMotion.PlanPath(sx1, sy1, sx2, sy2, GlideMode.Linear, maxMs: 420);
                foreach (var pt in dragPath)
                {
                    c.ThrowIfCancellationRequested();
                    if (Takeover.HumanActedSince(mark)) return new(false, "You took over, so I stopped dragging.");
                    if (!Win.MoveAbs(pt.X, pt.Y)) return new(false, "Windows blocked the mouse during drag.");
                    releaseX = pt.X; releaseY = pt.Y;
                    if (pt.DelayMs > 0) await Task.Delay(Math.Min(pt.DelayMs, 14), c);
                }
                await Task.Delay(25, c);
            }
            finally
            {
                if (pressed) Win.SendMouse(I(releaseX, releaseY, up));
                pointer?.Clear();
                _sight = null;
            }
            Win.GetCursorPos(out var endActual);
            double endErr = Math.Round(CursorMotion.PixelError(endActual.X, endActual.Y, sx2, sy2), 1);
            return new(true, $"Dragged {button} from ({gStart.ActualX}, {gStart.ActualY}) to ({endActual.X}, {endActual.Y}) [err={endErr:0.#}px] in {Desk.Name(Desk.Of(hit))}.", true, new { x1 = gStart.ActualX, y1 = gStart.ActualY, x2 = endActual.X, y2 = endActual.Y, targetX2 = sx2, targetY2 = sy2, errorPx = endErr, button });
        }
        finally { One.Release(); }
    }
}
