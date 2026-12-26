using System.Text.RegularExpressions;
using Jarvis.Core.Store;

namespace Jarvis.Service;

/// <summary>
/// Per-app notes inspired by <c>walidboulanouar/freefall</c>'s <c>src/freefall/app_notes.py</c> (MIT License).
/// Gives the voice/planner model concise, app-specific guidance ONLY for the window currently in front.
/// Notes are sanitized to a single plain line so they can never impersonate prompt structure or override safety rules.
/// </summary>
public static partial class AppNotes
{
    const string Prefix = "appnote:";
    const int MaxChars = 400;

    [GeneratedRegex(@"`{3,}|~{3,}|<\|[^|<>]*\|>|</?\s*(?:system|user|assistant|developer|instructions?|tool)\b[^>]*>|\[/?INST\]|<<\s*/?\s*SYS\s*>>|[-=_*]{3,}", RegexOptions.IgnoreCase)]
    private static partial Regex Markers();

    static readonly Dictionary<string, string> Defaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mspaint"] = "KEYBOARD-FIRST: ctrl+n new, ctrl+o open, ctrl+s save, ctrl+z/y undo/redo, ctrl+a select all, ctrl+plus/minus zoom. For ribbon tools (Rectangle, Oval, Text, Fill, Colors): call screen_look then press(number) sequentially (never parallel with drag_at). Use mouse drag_at/click_at ONLY on the canvas (fill strictly INSIDE center; Text uses HIGH-CONTRAST color, drag box, type_text once).",
        ["paint"] = "KEYBOARD-FIRST: ctrl+n new, ctrl+o open, ctrl+s save, ctrl+z/y undo/redo, ctrl+a select all, ctrl+plus/minus zoom. For ribbon tools (Rectangle, Oval, Text, Fill, Colors): call screen_look then press(number) sequentially (never parallel with drag_at). Use mouse drag_at/click_at ONLY on the canvas (fill strictly INSIDE center; Text uses HIGH-CONTRAST color, drag box, type_text once).",
        ["chrome"] = "KEYBOARD-FIRST: page_open for URLs; use hotkey only after checking focus: ctrl+l address bar, ctrl+t new tab, ctrl+shift+t reopen tab, ctrl+tab/ctrl+shift+tab switch tabs, ctrl+f find, alt+left/right back/forward, f5 reload, f6 focus regions, ctrl+plus/minus/0 zoom. YouTube: k=play/pause, j=-10s, l=+10s, 0..9=0..90%, f=fullscreen, up/down=volume (NEVER press m for volume!).",
        ["msedge"] = "KEYBOARD-FIRST: page_open for URLs; use hotkey only after checking focus: ctrl+l address bar, ctrl+t new tab, ctrl+shift+t reopen tab, ctrl+tab/ctrl+shift+tab switch tabs, ctrl+f find, alt+left/right back/forward, f5 reload, f6 focus regions, ctrl+plus/minus/0 zoom. YouTube: k=play/pause, j=-10s, l=+10s, 0..9=0..90%, f=fullscreen, up/down=volume (NEVER press m for volume!).",
        ["firefox"] = "KEYBOARD-FIRST: page_open for URLs; use hotkey only after checking focus: ctrl+l address bar, ctrl+t new tab, ctrl+shift+t reopen tab, ctrl+tab/ctrl+shift+tab switch tabs, ctrl+f find, alt+left/right back/forward, f5 reload, f6 focus regions, ctrl+plus/minus/0 zoom. YouTube: k=play/pause, j=-10s, l=+10s, 0..9=0..90%, f=fullscreen, up/down=volume (NEVER press m for volume!).",
        ["brave"] = "KEYBOARD-FIRST: page_open for URLs; use hotkey only after checking focus: ctrl+l address bar, ctrl+t new tab, ctrl+shift+t reopen tab, ctrl+tab/ctrl+shift+tab switch tabs, ctrl+f find, alt+left/right back/forward, f5 reload, f6 focus regions, ctrl+plus/minus/0 zoom. YouTube: k=play/pause, j=-10s, l=+10s, 0..9=0..90%, f=fullscreen, up/down=volume (NEVER press m for volume!).",
        ["explorer"] = "KEYBOARD-FIRST: prefer file_open/file_find/file_mkdir/file_move first! Inside Explorer: alt+d/ctrl+l address bar, ctrl+f search, alt+up parent, alt+left/right back/forward, ctrl+shift+n new folder, f2 rename, arrows+enter open selected item, window(op=close) to close.",
        ["desktop"] = "KEYBOARD-FIRST: prefer file_open/file_find to open folders/files directly! On Desktop, use arrows or type starting letters + enter; if visual hover is needed use vision_grid(step=25) (40x40) then move_cursor, or double_click_at to open.",
        ["excel"] = "KEYBOARD-FIRST: press ctrl+g or f5 (Go To) and type exact range like A1:E28 + enter (ZERO dragging!). Use ctrl+t Create Table, ctrl+b/i/u format, ctrl+f/h find/replace, ctrl+z/y, ctrl+s save, ctrl+pageup/pagedown switch sheets; screen_look+press for ribbon.",
        ["winword"] = "KEYBOARD-FIRST: ctrl+n new doc, ctrl+s save, f12 Save As, ctrl+f/h find/replace, ctrl+a select all, ctrl+b/i/u format, ctrl+z/y undo/redo, ctrl+p print. Use screen_look+press for dialog buttons.",
        ["notepad"] = "KEYBOARD-FIRST: use file_write for new code/long text and file_edit for changing lines! Inside Notepad: ctrl+f find, ctrl+h replace, ctrl+g go to line, ctrl+s save, ctrl+z/y, ctrl+a, ctrl+n.",
        ["code"] = "KEYBOARD-FIRST: ctrl+p quick open, ctrl+shift+p command palette, ctrl+shift+f search, ctrl+g go to line, ctrl+b sidebar, ctrl+s save, ctrl+z/y, ctrl+tab switch editor, f2 rename, f12 definition.",
    };

    public static string KeyOf(string app)
    {
        var k = (app ?? "").Trim().ToLowerInvariant();
        if (k.EndsWith(".exe")) k = k[..^4];
        if (k.EndsWith(".app")) k = k[..^4];
        return k.Trim();
    }

    public static string PlainNote(string text)
    {
        var s = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        while (true)
        {
            var next = string.Join(' ', Markers().Replace(s, " ").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (next == s) break;
            s = next;
        }
        return s.Length > MaxChars ? s[..MaxChars].TrimEnd() : s;
    }

    public static void Set(Settings settings, string app, string note)
    {
        var key = KeyOf(app);
        if (key.Length == 0) throw new ArgumentException("App name is required.");
        var clean = PlainNote(note);
        settings.Set(Prefix + key, clean, Jarvis.Core.Origin.Owner);
    }

    public static string? For(Settings settings, string? app)
    {
        if (string.IsNullOrWhiteSpace(app)) return null;
        var key = KeyOf(app);
        Defaults.TryGetValue(key, out var def);
        var saved = settings.Get(Prefix + key, "");
        var cleanSaved = string.IsNullOrWhiteSpace(saved) ? null : PlainNote(saved);
        if (def != null && cleanSaved != null && !def.Contains(cleanSaved, StringComparison.OrdinalIgnoreCase))
            return $"{def} Learned note: {cleanSaved}";
        return cleanSaved ?? def;
    }

    public static Dictionary<string, string> List(Settings settings)
    {
        var result = new Dictionary<string, string>(Defaults, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in settings.All())
            if (k.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v))
                result[k[Prefix.Length..]] = v;
        return result;
    }

    public static string PromptBlock(Settings settings, string? activeApp)
    {
        var note = For(settings, activeApp);
        return note == null ? "" : $"\nActive app hint ({KeyOf(activeApp!)}): {note}";
    }
}
