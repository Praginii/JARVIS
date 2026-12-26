using System.Text;

namespace Jarvis.Service;

/// <summary>
/// Hermes-Agent-inspired deterministic trajectory compression &amp; memory nudges.
/// Keeps long agentic tool trails crisp without spending extra LLM calls:
/// preserves the initial step, collapses repeated identical middle errors/steps,
/// and retains the latest <c>keepTail</c> steps verbatim.
/// </summary>
public static class Trajectory
{
    public static string Compress(IReadOnlyList<string> steps, int keepTail = 4, int maxChars = 900)
    {
        if (steps.Count == 0) return "(none)";
        keepTail = Math.Clamp(keepTail, 1, 10);

        if (steps.Count <= keepTail + 1)
            return Clamp(string.Join('\n', steps.Select(s => "- " + OneLine(s))), maxChars);

        var sb = new StringBuilder();
        sb.AppendLine("- " + OneLine(steps[0]));

        int midStart = 1;
        int midEnd = steps.Count - keepTail;
        int ok = 0, failed = 0, blocked = 0;
        var collapsed = new List<string>();
        string? lastKey = null;
        int repeat = 0;

        void Flush()
        {
            if (lastKey == null) return;
            var tag = repeat > 1 ? $" (×{repeat})" : "";
            collapsed.Add(lastKey + tag);
            lastKey = null;
            repeat = 0;
        }

        for (int i = midStart; i < midEnd; i++)
        {
            var raw = OneLine(steps[i]);
            if (raw.Contains("NOT DONE", StringComparison.OrdinalIgnoreCase) || raw.Contains("failed", StringComparison.OrdinalIgnoreCase) || raw.Contains("error", StringComparison.OrdinalIgnoreCase))
                failed++;
            else if (raw.Contains("BLOCKED", StringComparison.OrdinalIgnoreCase) || raw.Contains("approval", StringComparison.OrdinalIgnoreCase))
                blocked++;
            else
                ok++;

            var key = raw.Length > 72 ? raw[..70] + "…" : raw;
            if (string.Equals(key, lastKey, StringComparison.OrdinalIgnoreCase))
                repeat++;
            else
            {
                Flush();
                lastKey = key;
                repeat = 1;
            }
        }
        Flush();

        sb.AppendLine($"- [compressed {midEnd - midStart} middle step(s): {ok} ok, {failed} failed, {blocked} blocked]");
        foreach (var item in collapsed.Take(3))
            sb.AppendLine($"  · {item}");
        if (collapsed.Count > 3)
            sb.AppendLine($"  · (+{collapsed.Count - 3} more collapsed)");

        for (int i = midEnd; i < steps.Count; i++)
            sb.AppendLine("- " + OneLine(steps[i]));

        return Clamp(sb.ToString().TrimEnd(), maxChars);
    }

    /// <summary>True when a long run should distill durable takeaways/lessons into memory.</summary>
    public static bool ShouldNudgeMemory(int stepCount, int lastNudgeStep, int interval = 5) =>
        interval > 0 && stepCount >= interval && stepCount - lastNudgeStep >= interval;

    static string OneLine(string s) =>
        string.Join(' ', (s ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();

    static string Clamp(string s, int max) =>
        s.Length <= max ? s : s[..Math.Max(0, max - 1)].TrimEnd() + "…";
}
