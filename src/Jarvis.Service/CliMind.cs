using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core;

namespace Jarvis.Service;

/// <summary>
/// Optional CLI-backed AI provider adapters (pattern adapted from Anil-matcha/open-skydive, MIT License).
/// Lets the user reuse an already signed-in Claude Code (<c>claude</c>) or Codex (<c>codex</c>) CLI subscription
/// without reading credentials or passing API keys. Runs with tools disabled via stdin/stdout.
/// </summary>
public static class CliAi
{
    public static string? FindExe(string name)
    {
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".ps1", "" } : new[] { "" };
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var full = Path.Combine(dir.Trim(), name + ext);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    public static object Status() => new
    {
        claude = FindExe("claude"),
        codex = FindExe("codex"),
    };

    public static async Task<string> Ask(string tool, string prompt, CancellationToken c = default)
    {
        var exe = FindExe(tool) ?? throw new InvalidOperationException($"“{tool}” CLI is not installed on this PC.");
        ProcessStartInfo psi;
        if (exe.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(exe);
        }
        else if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(exe);
        }
        else
        {
            psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        }

        if (tool == "claude")
        {
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add("--no-session-persistence");
        }
        else if (tool == "codex")
        {
            psi.ArgumentList.Add("exec");
            psi.ArgumentList.Add("-");
        }

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {tool} CLI.");
        Leash.Hold(p);
        var outTask = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
        await p.StandardInput.WriteAsync(prompt);
        await p.StandardInput.FlushAsync(c);
        p.StandardInput.Close();

        try { await p.WaitForExitAsync(c); }
        catch (OperationCanceledException) { p.Kill(true); throw; }

        var stdout = (await outTask).Trim();
        var stderr = (await errTask).Trim();
        if (p.ExitCode != 0 && stdout.Length == 0)
            throw new InvalidOperationException($"{tool} CLI failed (exit {p.ExitCode}): {(stderr.Length > 200 ? stderr[..200] : stderr)}");
        return stdout;
    }
}

/// <summary>IMind wrapper around a signed-in local CLI subscription (<c>claude</c> or <c>codex</c>).</summary>
public sealed class CliMind(string tool) : IMind
{
    public string Id => tool + "-cli";
    public bool Private => false;
    public bool Available => CliAi.FindExe(tool) != null;

    public async Task<JsonElement> Chat(JsonArray messages, JsonArray? tools, bool deep, int maxTokens, JsonNode? schema, CancellationToken c)
    {
        var sb = new StringBuilder();
        foreach (var m in messages)
        {
            var role = m?["role"]?.ToString() ?? "user";
            var content = m?["content"]?.ToString() ?? "";
            if (content.Length > 0) sb.AppendLine($"{role.ToUpperInvariant()}: {content}");
        }
        var reply = await CliAi.Ask(tool, sb.ToString(), c);
        return Json.Element(new
        {
            choices = new[] { new { message = new { role = "assistant", content = reply } } },
            usage = new { prompt_tokens = 0, completion_tokens = 0 },
        });
    }
}
