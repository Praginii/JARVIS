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
        foreach (var name in new[] { "skill_list", "skill_read", "skill_create", "skill_learn_web", "skill_delete", "self_improve", "file_write", "file_read", "file_mkdir", "file_move", "file_trash", "terminal_run" })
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
        Assert.Contains("<h1>Calculator</h1>", content);
    }

    [Fact]
    public void Deduplication_approvals_playback_and_claims_regressions()
    {
        // Duplicate skill detection (prevents file-deletion-approval-handling spam)
        var dup = k.Skills.FindSimilar(
            "efficient-file-deletion-handling",
            "Avoid repetitive UI clicks; use file_trash directly to move files to recycle bin.",
            ["move to recycle bin", "delete file", "file_trash"]);
        Assert.NotNull(dup);
        Assert.Equal("safe-file-delete", dup!.Slug);

        // Bare Hindi/Hinglish/English approvals
        Assert.True(Assistant.IsBareApproval("ठीक।"));
        Assert.True(Assistant.IsBareApproval("ओके"));
        Assert.True(Assistant.IsBareApproval("हाँ कर दो"));
        Assert.True(Assistant.IsBareApproval("ok"));
        Assert.True(Assistant.IsBareDecline("मत करो"));
        Assert.False(Assistant.IsBareApproval("ठीक नहीं है"));

        // Hindi idiomatic "इधर-उधर मत", "अप्रूवल मत मांगना", and advertisement/skip words
        Assert.True(Jarvis.Core.Mind.Onscreen.Wanted("जो काम किया है, उसको पूरा करो, इधर-उधर मत—"));
        Assert.True(Jarvis.Core.Mind.Onscreen.Wanted("लोरी में तो एडवर्टाइजमेंट चल रहा है"));
        Assert.True(Jarvis.Core.Mind.Onscreen.Wanted("और अप्रूवल मत मांगना। अप्रूवल पहले से दे रहा हूँ।"));
        Assert.True(Jarvis.Core.Mind.Onscreen.Wanted("रेक्टेंगल के अंदर भरना है। बॉर्डर में नहीं।"));
        Assert.True(Assistant.IsBareApproval("हां, ठीक है, स्वीकार है।"));
        Assert.True(Assistant.IsBareApproval("स्वीकार है"));
        Assert.Contains("HIGH-CONTRAST", AppNotes.For(k.Settings, "mspaint") ?? "");
        Assert.False(Jarvis.Core.Mind.Onscreen.Risky("Format as Table", "menu item"));
        Assert.False(Jarvis.Core.Mind.Onscreen.Grave("Format as Table", "menu item"));
        Assert.False(Jarvis.Core.Mind.Onscreen.Grave("Format Cells", "menu item"));
        Assert.True(Jarvis.Core.Mind.Onscreen.Grave("Format C:", "button"));

        // Reassurance phrases should not trigger false-positive "voice claimed without acting"
        Assert.False(Assistant.Claims("मैं अपने सिस्टम को और बेहतर बना रहा हूँ ताकि हर परिणाम की पुष्टि हो सके।"));
        Assert.False(Assistant.Claims("मैं अपनी पॉइंटर कंट्रोल की सटीकता को बेहतर बनाने के लिए काम कर रहा हूँ।"));
        Assert.False(Assistant.Claims("मैं अपनी सटीकता और बारीक कर रहा हूँ।"));
        Assert.True(Assistant.Claims("मैंने फाइल खोल दिया है।"));
        var gTools = Tools.For(k, k.Assistant, "test", "en", new Run(), (_, _) => { }, _ => { }).ToDictionary(t => t.Name);
        Assert.Contains("25", Json.Write(gTools["vision_grid"].Parameters));
        Assert.Contains("40x40", gTools["vision_grid"].What);
        Assert.Contains("KEYBOARD-FIRST", AppNotes.For(k.Settings, "excel") ?? "");
        Assert.Contains("KEYBOARD-FIRST", AppNotes.For(k.Settings, "chrome") ?? "");
        Assert.Contains("ctrl+g", gTools["hotkey"].What);
        Assert.Contains("alt+d", gTools["hotkey"].What);
    }

    [Fact]
    public async Task Terminal_run_blocks_foreign_content_and_requires_guardian_approval()
    {
        var run = new Run { Foreign = true };
        var tools = Tools.For(k, k.Assistant, "test", "en", run, (_, _) => { }, _ => { }).ToDictionary(t => t.Name);
        var blocked = await tools["terminal_run"].Run(Json.Element(new { command = "echo hi" }), default);
        Assert.Contains("NOT DONE", blocked);

        run.Foreign = false;
        string? approvalId = null;
        tools = Tools.For(k, k.Assistant, "test", "en", run, (id, _) => approvalId = id, _ => { }).ToDictionary(t => t.Name);
        var asked = await tools["terminal_run"].Run(Json.Element(new { command = "echo hi", shell = "powershell", elevated = false }), default);
        Assert.Contains("Waiting", asked);
        Assert.NotNull(approvalId);
    }
}
