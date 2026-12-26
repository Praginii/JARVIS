using System.Text.Json.Nodes;
using Jarvis.Core;
using Jarvis.Service;

namespace Jarvis.Tests;

/// <summary>End-to-end tests for PcOperator (Vision-Plan-Act-Verify loop, self-correction, loop guard, approval pause, verified recipe learning).</summary>
[Collection("GlobalModels")]
public sealed class PcOperatorTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-pcop-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public PcOperatorTests() => k = new Kernel(_dir, minds: _ => [new Scripted("local")]);
    public void Dispose() { k.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void ParseStep_handles_fenced_and_plain_json()
    {
        var s = PcOperator.ParseStep("```json\n{\"thought\":\"I see Paint\",\"verify_prev\":\"first\",\"action\":\"drag_at\",\"button\":\"left\",\"x1\":300,\"y1\":350,\"x2\":650,\"y2\":550}\n```");
        Assert.Equal("drag_at", s.Action);
        Assert.Equal(300, s.X1);
        Assert.Equal(550, s.Y2);
        Assert.Equal("first", s.VerifyPrev);
        var wrong = s with { VerifyPrev = "wrong" };
        Assert.Equal("wrong", PcOperator.ParseStep(Json.Write(wrong)).VerifyPrev);
        Assert.Empty(PcOperator.ParseStep("""{"action":"done"}""").VerifyPrev);

        var dbl = PcOperator.ParseStep("{\"thought\":\"Open folder icon\",\"verify_prev\":\"first\",\"action\":\"double_click_at\",\"button\":\"double\",\"x\":38,\"y\":25,\"x1\":0,\"y1\":0,\"x2\":0,\"y2\":0}");
        Assert.Equal("double_click_at", dbl.Action);
        Assert.Equal("double", dbl.Button);
        Assert.Equal(38, dbl.X);
    }

    [Fact]
    public async Task Operator_self_corrects_and_saves_verified_recipe()
    {
        var steps = new Queue<PcStep>([
            new("Open Text tool", "first", "press_uia", Label: "Text"),
            new("Missed color, press Black", "wrong", "press_uia", Label: "Black"),
            new("Drag text box", "ok", "drag_at", X1: 320, Y1: 400, X2: 620, Y2: 480),
            new("Visibly verified black name in box", "ok", "done", Summary: "Rectangle filled and name written clearly.")
        ]);
        var executed = new List<string>();
        var res = await k.Operator.RunAsync(
            "Export quarterly invoice ledger from LibreOffice Calc",
            capture: (_, _) => Task.FromResult<(byte[]?, string, string, nint)>(([1, 2, 3], "[1] button: File", "soffice", 0)),
            decide: (_, msgs, _) =>
            {
                // Verify real multimodal image_url is attached to the thinking request
                Assert.Contains("image_url", msgs.ToJsonString());
                return Task.FromResult(Json.Write(steps.Dequeue()));
            },
            execute: (step, _, _, _, _) =>
            {
                executed.Add(step.Action + ":" + (step.Label ?? $"{step.X1},{step.Y1}"));
                return Task.FromResult("Done.");
            });

        Assert.True(res.Ok);
        Assert.Equal("done", res.Status);
        Assert.Equal(3, executed.Count);
        var recipe = Assert.Single(k.Skills.List(), s => s.Source == "verified-recipe");
        Assert.DoesNotContain("Text", recipe.Body);
        Assert.Contains("Black", recipe.Body);
        Assert.Contains("Drag", recipe.Body);
    }

    [Theory]
    [InlineData("wrong", "Done.", false)]
    [InlineData("first", "Done.", false)]
    [InlineData("ok", "NOT DONE. Window missing.", false)]
    [InlineData("ok", "NOT DONE. Window missing.", true)]
    [InlineData("wrong", "Done.", true)]
    [InlineData("ok", "", false)]
    public async Task Operator_rejects_unverified_completion(string verdict, string result, bool wait)
    {
        var steps = new Queue<PcStep>();
        steps.Enqueue(new("Attempt", "first", "click_at", X: 30, Y: 30));
        if (wait) steps.Enqueue(new("Settle", verdict, "wait", Ms: 150));
        steps.Enqueue(new("Finished", wait ? "ok" : verdict, "done"));
        var res = await k.Operator.RunAsync(
            "Open report viewer",
            capture: (_, _) => Task.FromResult<(byte[]?, string, string, nint)>(([1], "", "app", 0)),
            decide: (_, _, _) => Task.FromResult(Json.Write(steps.Dequeue())),
            execute: (_, _, _, _, _) => Task.FromResult(result));

        Assert.False(res.Ok);
        Assert.Equal("failed", res.Status);
        Assert.DoesNotContain(k.Skills.List(), s => s.Source == "verified-recipe");
    }

    [Theory]
    [InlineData(true, "", true)]
    [InlineData(false, "Report viewer", true)]
    [InlineData(false, "", false)]
    public async Task Already_complete_needs_screen_evidence(bool image, string controls, bool expected)
    {
        var res = await k.Operator.RunAsync(
            "Open report viewer",
            capture: (_, _) => Task.FromResult<(byte[]?, string, string, nint)>((image ? new byte[] { 1 } : null, controls, "app", 0)),
            decide: (_, _, _) => Task.FromResult(Json.Write(new PcStep("Already open", "first", "done"))),
            execute: (_, _, _, _, _) => throw new InvalidOperationException("Unexpected action"));
        Assert.Equal(expected, res.Ok);
    }

    [Fact]
    public async Task Operator_pauses_cleanly_on_guardian_approval()
    {
        var res = await k.Operator.RunAsync(
            "Run admin cleanup command",
            capture: (_, _) => Task.FromResult<(byte[]?, string, string, nint)>(([1, 2], "", "desktop", 0)),
            decide: (_, _, _) => Task.FromResult(Json.Write(new PcStep("Need elevated command", "first", "terminal_run", Command: "echo test", Elevated: true))),
            execute: (_, _, _, onAsk, _) =>
            {
                onAsk("apr_test", new("notice", [new Jarvis.Core.Mind.Ask("apr_test", "Run?")]));
                return Task.FromResult("Waiting for the owner's approval on screen.");
            });

        Assert.False(res.Ok);
        Assert.Equal("approval", res.Status);
        Assert.Equal("apr_test", res.ApprovalId);
    }

    [Fact]
    public async Task Operator_breaks_repeated_identical_action_loops()
    {
        var seenCorrection = false;
        int n = 0;
        var res = await k.Operator.RunAsync(
            "Click stuck button",
            capture: (_, _) => Task.FromResult<(byte[]?, string, string, nint)>(([1], "", "app", 0)),
            decide: (_, msgs, _) =>
            {
                if (msgs.ToJsonString().Contains("CORRECTION HINT")) seenCorrection = true;
                return Task.FromResult(Json.Write(++n <= 3
                    ? new PcStep("Try click", "wrong", "click_at", X: 100, Y: 100)
                    : new PcStep("Switching approach failed honestly", "wrong", "fail", Summary: "Button unresponsive")));
            },
            execute: (_, _, _, _, _) => Task.FromResult("Clicked, nothing changed."));

        Assert.True(seenCorrection);
        Assert.Equal("failed", res.Status);
    }

    [Fact]
    public void Pc_task_tool_is_registered_for_voice_and_typed_modes()
    {
        var tools = Tools.For(k, k.Assistant, "test", "en", new Run(), (_, _) => { }, _ => { });
        Assert.Contains(tools, t => t.Name == "pc_task");
    }
}
