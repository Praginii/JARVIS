namespace Jarvis.Service;

// A single tool chain can nest pc_task → press. Another run must never interleave input.
internal sealed class InputOwner
{
    readonly object gate = new();
    Run? owner;
    int depth;
    internal IDisposable? TryEnter(Run run)
    {
        lock (gate)
        {
            if (owner != null && !ReferenceEquals(owner, run)) return null;
            owner = run;
            depth++;
            return new Lease(() => { lock (gate) if (--depth == 0) owner = null; });
        }
    }
    sealed class Lease(Action release) : IDisposable
    {
        Action? exit = release;
        public void Dispose() => Interlocked.Exchange(ref exit, null)?.Invoke();
    }
}

internal static class Verification
{
    internal static async Task<bool> Matches(string path, string expected, CancellationToken c)
    {
        if (!File.Exists(path)) return false;
        return await File.ReadAllTextAsync(path, System.Text.Encoding.UTF8, c) == expected;
    }

    internal static bool SameTarget(nint captured, nint current, TimeSpan age) =>
        captured == current && age >= TimeSpan.Zero && age <= TimeSpan.FromSeconds(15);

    internal static bool NeedsFocus(string op) => op is "click_at" or "double_click_at" or "drag_at"
        or "press_uia" or "scroll_at" or "hotkey" or "type_text";
}
