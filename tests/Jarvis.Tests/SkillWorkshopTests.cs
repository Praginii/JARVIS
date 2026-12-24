using Jarvis.Core;
using Jarvis.Service;

namespace Jarvis.Tests;

/// <summary>Tests for SkillWorkshop: default skills including superhuman-pc-operator, CRUD, secret blocking, and relevant skill matching.</summary>
[Collection("GlobalModels")]
public sealed class SkillWorkshopTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-skills-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public SkillWorkshopTests() => k = new Kernel(_dir, minds: _ => [new Scripted("local")]);
    public void Dispose() { k.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Default_skills_include_superhuman_pc_operator_and_core_playbooks()
    {
        var list = k.Skills.List();
        Assert.True(list.Count >= 4);
        Assert.Contains(list, s => s.Slug == "superhuman-pc-operator");
        Assert.Contains(list, s => s.Slug == "youtube-single-tab-play");
        Assert.Contains(list, s => s.Slug == "safe-file-delete");
        Assert.Contains(list, s => s.Slug == "precision-screen-paint-control");
    }

    [Fact]
    public void Save_read_match_and_delete_skill_round_trip()
    {
        var doc = k.Skills.Save(
            "PDF Summary Workflow",
            "Quickly summarize PDF documents.",
            ["pdf", "summary", "document"],
            "1. Locate the PDF with file_find.\n2. Extract text and write a crisp bullet summary.");

        Assert.Equal("pdf-summary-workflow", doc.Slug);
        Assert.NotNull(k.Skills.Read("pdf-summary-workflow"));

        var block = k.Skills.RelevantBlock("please make a summary of this pdf", 2);
        Assert.Contains("PDF Summary Workflow", block);

        Assert.True(k.Skills.Delete(doc.Slug));
        Assert.Null(k.Skills.Read(doc.Slug));
    }

    [Fact]
    public void Skill_workshop_rejects_secrets_and_registers_tools()
    {
        Assert.Throws<InvalidOperationException>(() =>
            k.Skills.Save("Bad Skill", "Contains secret", ["bad"], "Use api_key AIzaFakeSecret1234567890 here."));

        var run = new Run();
        var tools = Tools.For(k, k.Assistant, "test", "en", run, (_, _) => { }, _ => { }).ToDictionary(t => t.Name);
        foreach (var name in new[] { "skill_list", "skill_read", "skill_create", "skill_learn_web", "skill_delete", "self_improve", "file_write", "file_read" })
            Assert.Contains(name, tools.Keys);
    }

    [Fact]
    public async Task File_write_and_file_read_create_and_verify_code_inside_projects()
    {
        var run = new Run();
        var tools = Tools.For(k, k.Assistant, "test", "en", run, (_, _) => { }, _ => { }).ToDictionary(t => t.Name);
        var path = Path.Combine(k.DataDir, "projects", "calc.html");
        var res = await tools["file_write"].Run(Json.Element(new { path, content = "<h1>Calculator</h1>" }), default);
        Assert.Contains("Created", res);
        var content = await tools["file_read"].Run(Json.Element(new { path }), default);
        Assert.Equal("<h1>Calculator</h1>", content);
    }
}
