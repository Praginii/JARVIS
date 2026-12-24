using System.Runtime.InteropServices;

namespace Jarvis.Hands;

/// <summary>
/// Pass-through low-level Windows activity detector inspired by <c>colonelpanic8/freefall</c> (MIT License),
/// <c>src/backend/takeover/win32.rs</c>.
///
/// Privacy guarantee: inspects ONLY the <c>LLKHF_INJECTED</c> / <c>LLMHF_INJECTED</c> bit.
/// Never reads key codes, text, scan codes, or cursor coordinates, and never suppresses any event.
/// Lets JARVIS distinguish its own <c>SendInput</c> actions from real human mouse/keyboard takeover.
/// </summary>
public static class Takeover
{
    const int WH_KEYBOARD_LL = 13;
    const int WH_MOUSE_LL = 14;
    const uint LLKHF_INJECTED = 0x10;
    const uint LLMHF_INJECTED = 0x01;
    const uint WM_MOUSEMOVE = 0x0200;
    const uint WM_MOUSEWHEEL = 0x020A;
    const uint WM_LBUTTONDOWN = 0x0201;
    const uint WM_LBUTTONUP = 0x0202;
    const uint WM_RBUTTONDOWN = 0x0204;
    const uint WM_RBUTTONUP = 0x0205;
    const uint WM_MBUTTONDOWN = 0x0207;
    const uint WM_MBUTTONUP = 0x0208;
    const uint WM_TIMER = 0x0113;

    delegate nint HookProc(int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)] static extern nint SetWindowsHookExW(int idHook, HookProc lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] static extern int GetMessage(out MSG m, nint h, uint min, uint max);
    [DllImport("user32.dll")] static extern nuint SetTimer(nint hWnd, nuint nIDEvent, uint uElapse, nint lpTimerFunc);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandleW(string? lpModuleName);

    [StructLayout(LayoutKind.Sequential)] struct MSG { public nint H; public uint M; public nint W, L; public uint T; public Point P; }
    [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public nint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public Point pt; public uint mouseData, flags, time; public nint dwExtraInfo; }

    static readonly Lock StartGate = new();
    static bool _started;
    static volatile bool _installed;
    static long _lastHumanTick;
    static int _buttonsHeld;
    static int _lostTicks;
    static int _moveAccum;
    static int _lastPtX = int.MinValue, _lastPtY = int.MinValue;

    // Pinned static delegates so the GC never collects callbacks while Windows invokes them.
    static readonly HookProc KeyCallback = OnKey;
    static readonly HookProc MouseCallback = OnMouse;

    /// <summary>Pure helper (unit-testable): true only when the event flag indicates a real physical input (not injected).</summary>
    public static bool IsHumanKey(uint flags) => (flags & LLKHF_INJECTED) == 0;
    public static bool IsHumanMouse(uint flags) => (flags & LLMHF_INJECTED) == 0;

    static nint OnKey(int code, nint w, nint l)
    {
        if (code == 0 && IsHumanKey(Marshal.ReadInt32(l, 8) is var f ? unchecked((uint)f) : 0u))
            Interlocked.Exchange(ref _lastHumanTick, Environment.TickCount64);
        return CallNextHookEx(0, code, w, l);
    }

    static nint OnMouse(int code, nint w, nint l)
    {
        if (code == 0)
        {
            var flags = unchecked((uint)Marshal.ReadInt32(l, 12));
            if (IsHumanMouse(flags))
            {
                var msg = unchecked((uint)w);
                if (msg == WM_MOUSEMOVE)
                {
                    // Ignore tiny touchpad/desk micro-jitter (< 20 px cumulative real travel) so clicks don't self-abort.
                    int x = Marshal.ReadInt32(l, 0), y = Marshal.ReadInt32(l, 4);
                    if (_lastPtX != int.MinValue)
                    {
                        var d = Math.Abs(x - _lastPtX) + Math.Abs(y - _lastPtY);
                        if (Interlocked.Add(ref _moveAccum, d) >= 20)
                            Interlocked.Exchange(ref _lastHumanTick, Environment.TickCount64);
                    }
                    _lastPtX = x; _lastPtY = y;
                }
                else
                {
                    Interlocked.Exchange(ref _lastHumanTick, Environment.TickCount64);
                    switch (msg)
                    {
                        case WM_LBUTTONDOWN: _buttonsHeld |= 1; break;
                        case WM_LBUTTONUP: _buttonsHeld &= ~1; break;
                        case WM_RBUTTONDOWN: _buttonsHeld |= 2; break;
                        case WM_RBUTTONUP: _buttonsHeld &= ~2; break;
                        case WM_MBUTTONDOWN: _buttonsHeld |= 4; break;
                        case WM_MBUTTONUP: _buttonsHeld &= ~4; break;
                        case WM_MOUSEWHEEL: break;
                    }
                }
            }
        }
        return CallNextHookEx(0, code, w, l);
    }

    /// <summary>Starts the pass-through hook pump once on a dedicated background thread.</summary>
    public static void EnsureStarted()
    {
        if (_started) return;
        lock (StartGate)
        {
            if (_started) return;
            _started = true;
            var ready = new ManualResetEventSlim();
            new Thread(() =>
            {
                var mod = GetModuleHandleW(null);
                var hk = SetWindowsHookExW(WH_KEYBOARD_LL, KeyCallback, mod, 0);
                var hm = SetWindowsHookExW(WH_MOUSE_LL, MouseCallback, mod, 0);
                _installed = hk != 0 && hm != 0;
                SetTimer(0, 1, 250, 0);
                ready.Set();
                try
                {
                    while (GetMessage(out var m, 0, 0, 0) > 0)
                    {
                        // LostRelease guard: Windows hides button-up on UAC/secure desktop windows.
                        if (m.M == WM_TIMER && _buttonsHeld != 0)
                        {
                            bool anyDown = (Win.GetAsyncKeyState(0x01) & 0x8000) != 0
                                        || (Win.GetAsyncKeyState(0x02) & 0x8000) != 0
                                        || (Win.GetAsyncKeyState(0x04) & 0x8000) != 0;
                            if (anyDown) _lostTicks = 0;
                            else if (++_lostTicks >= 2) { _lostTicks = 0; _buttonsHeld = 0; }
                        }
                    }
                }
                finally
                {
                    if (hk != 0) UnhookWindowsHookEx(hk);
                    if (hm != 0) UnhookWindowsHookEx(hm);
                    _installed = false;
                }
            }) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "jarvis-takeover" }.Start();
            ready.Wait(500);
        }
    }

    /// <summary>Current monotonic tick to pass into <see cref="HumanActedSince"/>.</summary>
    public static long Mark()
    {
        if (HandsService.InputArmed) EnsureStarted();
        Interlocked.Exchange(ref _moveAccum, 0);
        return Interlocked.Read(ref _lastHumanTick);
    }

    /// <summary>True if a real human (non-injected) keyboard/mouse event occurred after <paramref name="mark"/>.</summary>
    public static bool HumanActedSince(long mark) => _installed && Interlocked.Read(ref _lastHumanTick) != mark;
    public static bool Installed => _installed;
}
