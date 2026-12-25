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
        ["mspaint"] = "Ribbon tools (Rectangle, Oval, Text, Fill with color, Brushes, Colors): ALWAYS call screen_look then press(number) — wait for each tool call to finish, NEVER emit press(color) and drag_at in parallel! To fill a shape: press Fill with color, pick color, click strictly INSIDE center (never border). To write text: press Text, pick a HIGH-CONTRAST color (e.g. Black on yellow/white), ONE drag_at inside the shape to open the text box, then type_text ONCE and check the screen.",
        ["paint"] = "Ribbon tools (Rectangle, Oval, Text, Fill with color, Brushes, Colors): ALWAYS call screen_look then press(number) — wait for each tool call to finish, NEVER emit press(color) and drag_at in parallel! To fill a shape: press Fill with color, pick color, click strictly INSIDE center (never border). To write text: press Text, pick a HIGH-CONTRAST color (e.g. Black on yellow/white), ONE drag_at inside the shape to open the text box, then type_text ONCE and check the screen.",
        ["chrome"] = "Open websites with page_open. On YouTube/video players use hotkey instead of clicking the thin progress bar: k=play/pause, j=-10s, l=+10s, 0..9=0%..90% (5=50%), f=fullscreen. IMPORTANT: m toggles MUTE — NEVER press m to lower volume! For YouTube player volume, focus the video and press down/up arrows.",
        ["msedge"] = "Open websites with page_open. On YouTube/video players use hotkey instead of clicking the thin progress bar: k=play/pause, j=-10s, l=+10s, 0..9=0%..90% (5=50%), f=fullscreen. IMPORTANT: m toggles MUTE — NEVER press m to lower volume! For YouTube player volume, focus the video and press down/up arrows.",
        ["firefox"] = "Open websites with page_open. On YouTube/video players use hotkey instead of clicking the thin progress bar: k=play/pause, j=-10s, l=+10s, 0..9=0%..90% (5=50%), f=fullscreen. IMPORTANT: m toggles MUTE — NEVER press m to lower volume! For YouTube player volume, focus the video and press down/up arrows.",
        ["brave"] = "Open websites with page_open. On YouTube/video players use hotkey instead of clicking the thin progress bar: k=play/pause, j=-10s, l=+10s, 0..9=0%..90% (5=50%), f=fullscreen. IMPORTANT: m toggles MUTE — NEVER press m to lower volume! For YouTube player volume, focus the video and press down/up arrows.",
        ["code"] = "Prefer hotkey shortcuts (ctrl+p quick open, ctrl+shift+p command palette, ctrl+s save) or screen_look + press.",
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
