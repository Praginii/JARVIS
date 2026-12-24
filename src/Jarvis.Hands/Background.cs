using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Jarvis.Core.Guardian;

namespace Jarvis.Hands;

/// <summary>
/// Background window control: posts Win32 WM_* messages directly to the target HWND so the user's real mouse cursor
/// and active foreground focus are never disturbed. Pattern adapted from Anil-matcha/open-skydive (MIT License),
/// clients/windows/src/background.rs. Modifier shortcuts (ctrl/alt/shift/win) are refused because posted messages
/// do not update async keyboard state; use foreground hotkey for those.
/// </summary>
public static class Bg
{
    const uint WM_KEYDOWN = 0x0100;
    const uint WM_KEYUP = 0x0101;
    const uint WM_CHAR = 0x0102;
    const uint WM_LBUTTONDOWN = 0x0201;
    const uint WM_LBUTTONUP = 0x0202;
    const uint WM_RBUTTONDOWN = 0x0204;
    const uint WM_RBUTTONUP = 0x0205;
    const uint WM_MBUTTONDOWN = 0x0207;
    const uint WM_MBUTTONUP = 0x0208;
    const uint WM_MOUSEWHEEL = 0x020A;

    const nuint MK_LBUTTON = 0x0001;
    const nuint MK_RBUTTON = 0x0002;
    const nuint MK_MBUTTON = 0x0010;

    [DllImport("user32.dll")] static extern bool ScreenToClient(nint hWnd, ref Point lpPoint);
    [DllImport("user32.dll")] static extern nint ChildWindowFromPointEx(nint hwndParent, Point pt, uint flags);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [StructLayout(LayoutKind.Sequential)]
    struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public nint hwndActive;
        public nint hwndFocus;
        public nint hwndCapture;
        public nint hwndMenuOwner;
        public nint hwndMoveSize;
        public nint hwndCaret;
        public Box rcCaret;
    }

    static nint Pack(int x, int y) => ((nint)(short)y << 16) | (nint)(ushort)(short)x;

    /// <summary>The same refusals as control in front: JARVIS's own windows, higher privileges and protected apps.</summary>
    static void GuardTarget(nint root) => HandsService.Guard(root);

    /// <summary>
    /// Windows says which field has the focus only for the window in front, so a background window that shows a
    /// password box gets no keys at all. If that can't be checked, it gets none either.
    /// </summary>
    static bool HasPassword(nint root)
    {
        try
        {
            var shown = Uia.Auto.CreateAndCondition(Uia.Auto.CreatePropertyCondition(UIA_PropertyIds.UIA_IsPasswordPropertyId, true), Uia.Auto.CreatePropertyCondition(UIA_PropertyIds.UIA_IsOffscreenPropertyId, false));
            return Uia.Auto.ElementFromHandle(root).FindFirst(TreeScope.TreeScope_Descendants, shown) != null;
        }
        catch (COMException) { return true; }
    }
    static readonly Outcome Secret = new(false, "I can't rule out a password field in that window, so I won't send keys to it in the background.");
    const string Unsure = " Some apps ignore background input, so I can't confirm it worked.";

    static bool BelongsTo(nint child, nint root) => child != 0 && (child == root || Win.GetAncestor(child, 2) == root);

    static (nint Target, Point Client) ResolvePoint(nint root, int screenX, int screenY)
    {
        var hit = Win.WindowFromPoint(new Point { X = screenX, Y = screenY });
        var target = BelongsTo(hit, root) ? hit : root;

        var client = new Point { X = screenX, Y = screenY };
        ScreenToClient(target, ref client);
        var deeper = ChildWindowFromPointEx(target, client, 0x0001 | 0x0002); // skip invisible & disabled
        if (deeper != 0 && deeper != target && BelongsTo(deeper, root))
        {
            target = deeper;
            client = new Point { X = screenX, Y = screenY };
            ScreenToClient(target, ref client);
        }
        return (target, client);
    }

    static nint ResolveFocus(nint root)
    {
        var tid = Win.GetWindowThreadProcessId(root, out _);
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (tid != 0 && GetGUIThreadInfo(tid, ref info) && info.hwndFocus != 0 && BelongsTo(info.hwndFocus, root))
            return info.hwndFocus;
        return root;
    }

    static ushort? ParseKey(string name) => name.Trim().ToLowerInvariant() switch
    {
        "enter" or "return" => 0x0D,
        "tab" => 0x09,
        "esc" or "escape" => 0x1B,
        "space" => 0x20,
        "backspace" => 0x08,
        "delete" => 0x2E,
        "home" => 0x24,
        "end" => 0x23,
        "pageup" => 0x21,
        "pagedown" => 0x22,
        "left" => 0x25,
        "up" => 0x26,
        "right" => 0x27,
        "down" => 0x28,
        [>= 'a' and <= 'z' or >= '0' and <= '9'] => char.ToUpperInvariant(name.Trim()[0]),
        "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73,
        "f5" => 0x74, "f6" => 0x75, "f7" => 0x76, "f8" => 0x77,
        "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
        _ => null,
    };

    /// <summary>Clicks inside a background window without moving the real pointer or stealing foreground focus.</summary>
    public static Outcome Click(nint root, int screenX, int screenY, string button = "left", int count = 1)
    {
        GuardTarget(root);
        var (down, up, mk) = button.ToLowerInvariant() switch
        {
            "right" or "right_click" => (WM_RBUTTONDOWN, WM_RBUTTONUP, MK_RBUTTON),
            "middle" or "middle_click" => (WM_MBUTTONDOWN, WM_MBUTTONUP, MK_MBUTTON),
            _ => (WM_LBUTTONDOWN, WM_LBUTTONUP, MK_LBUTTON),
        };
        var (target, pt) = ResolvePoint(root, screenX, screenY);
        var lParam = Pack(pt.X, pt.Y);
        for (int i = 0; i < Math.Clamp(count, 1, 2); i++)
        {
            Win.PostMessage(target, down, (nint)mk, lParam);
            Thread.Sleep(15);
            Win.PostMessage(target, up, 0, lParam);
            if (i == 0 && count > 1) Thread.Sleep(40);
        }
        return new(true, $"Background {button} click sent to {Desk.Name(Desk.Of(root))}." + Unsure, false, new { hwnd = target, pt.X, pt.Y, button, count });
    }

    /// <summary>Scrolls a background window without stealing focus or moving the cursor.</summary>
    public static Outcome Scroll(nint root, int screenX, int screenY, bool down, int notches = 3)
    {
        GuardTarget(root);
        var (target, _) = ResolvePoint(root, screenX, screenY);
        var delta = (short)((down ? -120 : 120) * Math.Clamp(notches, 1, 10));
        var wParam = (nint)((uint)(ushort)delta << 16);
        Win.PostMessage(target, WM_MOUSEWHEEL, wParam, Pack(screenX, screenY));
        return new(true, $"Sent a background scroll {(down ? "down" : "up")} to {Desk.Name(Desk.Of(root))}." + Unsure);
    }

    /// <summary>Types UTF-16 text directly into a background window's focused control without stealing focus.</summary>
    public static Outcome Type(nint root, string text)
    {
        GuardTarget(root);
        if (HasPassword(root)) return Secret;
        var target = ResolveFocus(root);
        foreach (var ch in text)
        {
            if (ch == '\n') { Win.PostMessage(target, WM_KEYDOWN, 0x0D, 0); Win.PostMessage(target, WM_KEYUP, 0x0D, 0); }
            else if (ch == '\t' || ch >= ' ') Win.PostMessage(target, WM_CHAR, ch, 0);
        }
        return new(true, $"Sent {text.Length} characters to {Desk.Name(Desk.Of(root))} in the background." + Unsure, false, new { characters = text.Length });
    }

    /// <summary>Posts a single non-modifier key to a background window. Refuses modifier combos (ctrl/alt/shift/win).</summary>
    public static Outcome Key(nint root, string keyName)
    {
        if (keyName.Contains('+'))
            return new(false, "Background mode cannot send modifier shortcuts (like ctrl+s). Use hotkey instead.");
        var vk = ParseKey(keyName) ?? throw new ArgumentException($"Unknown key “{keyName}”.");
        if (root != 0) GuardTarget(root);
        var target = root == 0 ? 0 : ResolveFocus(root);
        if (target == 0) return new(false, "No target window.");
        if (HasPassword(root)) return Secret;
        Win.PostMessage(target, WM_KEYDOWN, vk, 0);
        Thread.Sleep(10);
        Win.PostMessage(target, WM_KEYUP, vk, 0);
        return new(true, $"Sent {keyName} in the background." + Unsure, false, new { key = keyName });
    }

    /// <summary>Ultra-fast (&lt;1 ms) window signature for step verification and focus-jump detection.</summary>
    public static string WindowSignature(nint hwnd)
    {
        if (hwnd == 0 || !Win.IsWindow(hwnd)) return "gone";
        Win.GetWindowRect(hwnd, out var r);
        var fg = Win.GetForegroundWindow();
        var title = Win.Title(hwnd);
        return $"{hwnd}|{fg}|{r.Left},{r.Top},{r.W}x{r.H}|{title}";
    }

    /// <summary>Screen-space center of a window, or null if invalid.</summary>
    public static (int X, int Y)? Center(nint hwnd) => hwnd != 0 && Win.GetWindowRect(hwnd, out var r) ? (r.Left + r.W / 2, r.Top + r.H / 2) : null;

    /// <summary>Returns the title of another app's window if focus jumped unexpectedly away from <paramref name="expected"/>.</summary>
    public static string? UnexpectedFocus(nint expected)
    {
        var fg = Win.GetForegroundWindow();
        if (fg == 0 || fg == expected || Desk.Own.Contains(Desk.Of(fg).Pid)) return null;
        return Win.Title(fg);
    }
}
