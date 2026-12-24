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
            var input = Win.LastInput();
            if (pointer != null) { pointer.Mark("box", t, null); await Task.Delay(Math.Min(pointer.Move(t.Cx, t.Cy), 180) + 20, c); }
            if (Win.LastInput() != input) { pointer?.Clear(); return new(false, "You took over, so I stopped."); }
            if (!Still(t)) { pointer?.Clear(); return new(false, $"“{short_}” moved before I could act on it."); }

            var p = new Point { X = t.Cx, Y = t.Cy };
            if (Win.GetAncestor(Win.WindowFromPoint(p), 2) != t.Window) { pointer?.Clear(); return new(false, "Something is covering it."); }

            Win.GetCursorPos(out var home);
            int vx = Win.GetSystemMetrics(76), vy = Win.GetSystemMetrics(77), vw = Win.GetSystemMetrics(78), vh = Win.GetSystemMetrics(79);
            var m = new Win.MOUSEINPUT { X = (int)(((p.X - vx) * 65536L + vw / 2) / vw), Y = (int)(((p.Y - vy) * 65536L + vh / 2) / vh), Flags = 0xC001 };
            Win.INPUT I(uint f) => new() { Type = 0, M = m with { Flags = f } };

            Win.INPUT[] seq = act switch
            {
                "right_click" => [I(0xC001), I(0x0008), I(0x0010)],
                "middle_click" => [I(0xC001), I(0x0020), I(0x0040)],
                "double_click" => [I(0xC001), I(0x0002), I(0x0004), I(0x0002), I(0x0004)],
                _ => [I(0xC001)],
            };
            var before = Snapshot(t.Window); var title = Win.Title(t.Window);
            if (Win.SendInput((uint)seq.Length, seq, Marshal.SizeOf<Win.INPUT>()) != seq.Length) { pointer?.Clear(); return new(false, "Windows blocked the mouse."); }
            await Task.Delay(act == "hover" ? 200 : 60, c);
            if (act != "hover") Win.SetCursorPos(home.X, home.Y);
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

    /// <summary>Moves the real cursor and clicks at normalized 0..1000 screen coordinates (from live screen vision).</summary>
    public async Task<Outcome> ClickAt(int normX, int normY, string button = "left", int count = 1, CancellationToken c = default)
    {
        if (normX is < 0 or > 1000 || normY is < 0 or > 1000)
            throw new ArgumentException("Coordinates must be between 0 and 1000.");

        await One.WaitAsync(c);
        try
        {
            int vx = Win.GetSystemMetrics(76), vy = Win.GetSystemMetrics(77), vw = Win.GetSystemMetrics(78), vh = Win.GetSystemMetrics(79);
            var (sx, sy) = ScreenPoint(normX, normY, Win.GetSystemMetrics(0), Win.GetSystemMetrics(1));
            var hit = Win.GetAncestor(Win.WindowFromPoint(new Point { X = sx, Y = sy }), 2);
            if (hit == 0) return new(false, "Nothing is at that point on screen.");
            Guard(hit);
            if (!await Desk.Focus(hit, c)) return new(false, "I couldn't bring that window to the front.");

            if (pointer != null) { await Task.Delay(Math.Min(pointer.Move(sx, sy), 220) + 20, c); }

            var m = new Win.MOUSEINPUT { X = (int)(((sx - vx) * 65536L + vw / 2) / vw), Y = (int)(((sy - vy) * 65536L + vh / 2) / vh), Flags = 0xC001 };
            Win.INPUT I(uint f) => new() { Type = 0, M = m with { Flags = f } };
            var (down, up) = button.ToLowerInvariant() switch
            {
                "right" or "right_click" => (0x0008u, 0x0010u),
                "middle" or "middle_click" => (0x0020u, 0x0040u),
                _ => (0x0002u, 0x0004u),
            };
            Win.INPUT[] seq = count >= 2
                ? [I(0xC001), I(down), I(up), I(down), I(up)]
                : [I(0xC001), I(down), I(up)];
            var before = Snapshot(hit); var title = Win.Title(hit);
            Win.SetCursorPos(sx, sy);
            if (Win.SendInput((uint)seq.Length, seq, Marshal.SizeOf<Win.INPUT>()) != seq.Length) { pointer?.Clear(); return new(false, "Windows blocked the mouse."); }
            var seen = await Reacted(hit, title, before, 10, c);
            pointer?.Clear();
            _sight = null;
            return new(true, $"Clicked {button} at ({sx}, {sy}) in {Desk.Name(Desk.Of(hit))}" + (seen ? "." : ", but I can't see that anything changed."), seen, new { x = sx, y = sy, normX, normY, button, count });
        }
        finally { One.Release(); }
    }
}
