using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core;
using Jarvis.Service;

namespace Jarvis.Tests;

/// <summary>Tests for OpenClaw-inspired AgentHub: single agent execution, Markdown report, parallel team, stop, and SOUL.md loading.</summary>
[Collection("GlobalModels")]
public sealed class AgentHubTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-agents-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public AgentHubTests() => k = new Kernel(_dir, minds: _ => [new StubMind()]);
    public void Dispose() { k.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    sealed class StubMind : IMind
    {
        public string Id => "stub";
        public bool Available => true;
        public bool Private => true;
        public Task<JsonElement> Chat(JsonArray messages, JsonArray? tools, bool deep, int maxTokens, JsonNode? schema, CancellationToken c)
            => Task.FromResult(Json.Element(new
            {
                choices = new[] { new { message = new { role = "assistant", content = "Report complete for goal." } } },
                usage = new { prompt_tokens = 10, completion_tokens = 5 },
            }));
        public Task<JsonElement> Must(JsonArray messages, JsonArray tools, bool deep, int maxTokens, CancellationToken c) => Chat(messages, tools, deep, maxTokens, null, c);
    }

    [Fact]
    public async Task Spawned_agent_completes_writes_markdown_report_and_lists_status()
    {
        var job = k.Agents.Spawn("Compare top 3 laptops under 60k", role: "researcher", notify: false);
        Assert.Equal("researcher", job.Role);

        AgentJob? done = null;
        for (int i = 0; i < 160; i++)
        {
            await Task.Delay(50);
            var cur = k.Agents.Get(job.Id);
            if (cur?.Status is "done" or "failed" or "cancelled") { done = cur; break; }
        }

        Assert.NotNull(done);
        Assert.True(done!.Status == "done", $"Expected done, got {done.Status}: {done.Result}");
        Assert.Contains("Report complete", done.Result);
        Assert.True(File.Exists(done.ReportPath));
        Assert.Contains("Compare top 3 laptops under 60k", File.ReadAllText(done.ReportPath));
        Assert.Contains(k.Agents.List(), j => j.Id == job.Id);
    }

    [Fact]
    public async Task Agent_team_runs_parallel_workers_and_builds_combined_report()
    {
        var team = await k.Agents.SpawnTeamAsync("Audit project", [
            ("researcher", "Check latest dependencies"),
            ("analyst", "Review open risks"),
        ]);

        AgentJob? finished = null;
        for (int i = 0; i < 80; i++)
        {
            await Task.Delay(50);
            var cur = k.Agents.Get(team.Id);
            if (cur?.Status == "done") { finished = cur; break; }
        }

        Assert.NotNull(finished);
        Assert.Contains("2/2", finished!.Result);
        Assert.True(File.Exists(finished.ReportPath));
        var md = File.ReadAllText(finished.ReportPath);
        Assert.Contains("Check latest dependencies", md);
        Assert.Contains("Review open risks", md);
    }

    [Fact]
    public void Soul_md_is_loaded_into_context_block()
    {
        File.WriteAllText(k.Learner.SoulFile, "Be crisp, proactive, and speak calmly like JARVIS.");
        var ctx = k.Learner.ContextBlock();
        Assert.Contains("SOUL.md instructions", ctx);
        Assert.Contains("calmly like JARVIS", ctx);
    }

    [Fact]
    public async Task Alt_f4_redirects_to_window_close_and_youtube_search_is_registered()
    {
        var run = new Run();
        var tools = Tools.For(k, k.Assistant, "test", "en", run, (_, _) => { }, _ => { }).ToDictionary(t => t.Name);
        Assert.Contains("youtube_search", tools.Keys);
        var msg = await tools["hotkey"].Run(Json.Element(new { keys = "alt+f4" }), default);
        Assert.Contains("window(op='close'", msg);
    }

    [Fact]
    public async Task Coding_agent_tools_list_search_and_surgically_edit_files()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "jarvis-code-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "sample.py");
            File.WriteAllText(file, "def greet():\n    return 'hello world'\n");
            File.WriteAllText(Path.Combine(folder, "secret.env"), "API_KEY=do-not-read\n");
            k.Guardian.SetGrant("files.write", "*", "always", Origin.Owner);

            var tools = Tools.For(k, k.Assistant, "test", "en", new Run(), (_, _) => { }, _ => { }).ToDictionary(t => t.Name);
            Assert.Contains("file_edit", tools.Keys);
            Assert.Contains("file_list", tools.Keys);
            Assert.Contains("code_search", tools.Keys);

            var listed = await tools["file_list"].Run(Json.Element(new { path = folder }), default);
            Assert.Contains("sample.py", listed);

            var found = await tools["code_search"].Run(Json.Element(new { path = folder, pattern = "hello world" }), default);
            Assert.Contains("sample.py:2:", found);
            Assert.DoesNotContain("do-not-read", await tools["code_search"].Run(Json.Element(new { path = folder, pattern = "API_KEY" }), default));

            var editTainted = await tools["file_edit"].Run(Json.Element(new { path = file, old_text = "hello world", new_text = "hello jarvis" }), default);
            Assert.Contains("Waiting for the owner's approval", editTainted);

            var cleanTools = Tools.For(k, k.Assistant, "test", "en", new Run(), (_, _) => { }, _ => { }).ToDictionary(t => t.Name);
            var editRes = await cleanTools["file_edit"].Run(Json.Element(new { path = file, old_text = "hello world", new_text = "hello jarvis" }), default);
            Assert.Contains("Edited", editRes);
            Assert.Contains("hello jarvis", File.ReadAllText(file));

            // CLI status exposes all 5 coding-agent CLIs.
            var cliJson = await tools["ai_cli_status"].Run(Json.Element(new { }), default);
            Assert.Contains("opencode", cliJson);
            Assert.Contains("aider", cliJson);
            Assert.Contains("gemini", cliJson);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Windows_mcp_upgrades_expose_marks_use_dom_window_place_and_safe_mcp_tools()
    {
        k.Settings.Set("mcp", "true", Origin.Owner);
        var allTools = Tools.For(k, k.Assistant, "test", "en", new Run(), (_, _) => { }, _ => { }).ToDictionary(t => t.Name);
        Assert.Contains("screen_marks", allTools.Keys);
        Assert.Contains("use_dom", Json.Write(allTools["screen_look"].Parameters));
        Assert.Contains("use_dom", Json.Write(allTools["screen_marks"].Parameters));
        Assert.Contains("place", Json.Write(allTools["window"].Parameters));

        var mcpNames = Tools.Agents(k).Select(t => t.Name).ToHashSet();
        Assert.Contains("screen_look", mcpNames);
        Assert.Contains("screen_marks", mcpNames);
        Assert.Contains("windows_list", mcpNames);
        Assert.Contains("file_list", mcpNames);
        Assert.Contains("code_search", mcpNames);
        Assert.Contains("file_read", mcpNames);
        // Guardian safety: MCP never exposes raw shell, delete, or mouse/keyboard injection!
        Assert.DoesNotContain("terminal_run", mcpNames);
        Assert.DoesNotContain("file_trash", mcpNames);
        Assert.DoesNotContain("click_at", mcpNames);
    }
}
