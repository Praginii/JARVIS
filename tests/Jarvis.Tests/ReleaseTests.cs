using Jarvis.Core;
using Jarvis.Core.Mind;
using Jarvis.Core.Store;
using Jarvis.Hands;
using Jarvis.Service;

namespace Jarvis.Tests;

[Collection("GlobalModels")]
public sealed class ReleaseTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "jarvis-v1-" + Guid.NewGuid().ToString("N"));
    public ReleaseTests() => Directory.CreateDirectory(dir);
    public void Dispose() => Directory.Delete(dir, true);

    [Fact]
    public async Task Owner_dashboard_commands_and_private_shutdown()
    {
        var k = new Kernel(dir, minds: _ => [new Scripted("local")]);
        using var host = new Host(k);
        var args = Json.Element(new {});
        var status = Json.Element(await k.Handle("status",args));
        Assert.True(status.Bool("historyIntact"));
        await k.Handle("stop",args);
        Assert.True(k.Guardian.Halted);
        await k.Handle("resume",args);
        Assert.False(k.Guardian.Halted);
        var saved = Json.Element(await k.Handle("snapshot",args));
        Assert.True(File.Exists(saved.Str("path")));
        await k.Handle("privacy.pause",args);
        Assert.True(File.Exists(Path.Combine(dir,"private.pause")));
        Assert.True(k.Guardian.Halted);
    }

    [Fact]
    public void Restore_makes_an_independent_rollback_copy()
    {
        string path = Path.Combine(dir, "jarvis.db");
        string folder = Path.Combine(dir, "backups");
        string old;
        using (var db = new Db(path))
        {
            db.Exec("CREATE TABLE sample(v INTEGER); INSERT INTO sample VALUES(1);");
            old = db.Snapshot(folder);
            db.Exec("UPDATE sample SET v=2;");
        }
        Assert.Throws<InvalidDataException>(() => Db.RestoreSnapshot(dir, path));
        var before = Db.RestoreSnapshot(dir, old);
        using var restored = new Db(path);
        using var rollback = new Db(before);
        Assert.Equal(1L, restored.Scalar("SELECT v FROM sample"));
        Assert.Equal(2L, rollback.Scalar("SELECT v FROM sample"));
    }

    [Fact]
    public async Task Failure_after_confirmed_step_is_partial()
    {
        using var k = new Kernel(dir, minds: _ => [new Scripted("local")]);
        int i = 0;
        var r = await k.Operator.RunAsync("Open report", maxSteps:3,
            capture: (_,_) => Task.FromResult<(byte[]?,string,string,nint)>(([1],"","app",0)),
            decide: (_,_,_) => Task.FromResult(Json.Write(++i switch {
                1 => new PcStep("Open", "first", "press_uia", Label:"Report"),
                2 => new PcStep("Save", "ok", "press_uia", Label:"Save"),
                _ => new PcStep("Finished", "wrong", "done") })),
            execute: (_,_,_,_,_) => Task.FromResult("Done."));
        Assert.False(r.Ok);
        Assert.Equal("partial",r.Status);
        Assert.DoesNotContain(k.Skills.List(), x=>x.Source == "verified-recipe");
    }

    [Fact]
    public void Database_backup_includes_committed_WAL_data()
    {
        using var live = new Db(Path.Combine(dir, "live.db"));
        live.Exec("CREATE TABLE snapshot_check(n INTEGER); INSERT INTO snapshot_check VALUES(123);");
        var file = live.Snapshot(dir);
        live.Exec("UPDATE snapshot_check SET n=456");
        using var copy = new Db(file);
        Assert.Equal(123L, copy.Scalar("SELECT n FROM snapshot_check"));
        Assert.Equal(456L, live.Scalar("SELECT n FROM snapshot_check"));
    }

    [Theory]
    [InlineData("रुक जाओ")]
    [InlineData("अभी रुको")]
    [InlineData("बस करो")]
    [InlineData("रोक दो")]
    [InlineData("stop now")]
    [InlineData("ruk jao abhi")]
    public void Stop_in_three_languages(string words) => Assert.Equal("stop", Router.Read(words)?.Name);

    [Theory]
    [InlineData("example.com/report",true)]
    [InlineData("https://example.com/report",true)]
    [InlineData("http://example.com/report",false)]
    [InlineData("https://example.com.other.org/report",false)]
    [InlineData("https://example.com/report2",false)]
    [InlineData("https://example.com/report?a=b",false)]
    [InlineData("https://example.com:8443/report",false)]
    [InlineData("https://example.com@other.org/report",false)]
    [InlineData("",false)]
    public void Check_address(string seen, bool expected) =>
        Assert.Equal(expected, HandsService.AddressMatches(new Uri("https://example.com/report"), seen));

    [Theory]
    [InlineData(1,1,0,true)]
    [InlineData(1,1,15,true)]
    [InlineData(1,1,16,false)]
    [InlineData(1,2,1,false)]
    [InlineData(1,0,1,false)]
    public void Frame_check(int original, int current, int seconds, bool expected) =>
        Assert.Equal(expected, Verification.SameTarget(original,current,TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Desktop_is_exclusive_and_released()
    {
        var gate = new InputOwner();
        var a = new Run();
        var b = new Run();
        using (var outer = gate.TryEnter(a))
        {
            Assert.NotNull(outer);
            using (var nested = gate.TryEnter(a)) Assert.NotNull(nested);
            Assert.Null(gate.TryEnter(b));
        }
        using var next = gate.TryEnter(b);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task Content_not_size_controls_verification()
    {
        var p = Path.Combine(dir, "result.txt");
        Assert.False(await Verification.Matches(p, "a", default));
        await File.WriteAllTextAsync(p, "नमस्ते");
        Assert.True(await Verification.Matches(p, "नमस्ते", default));
        Assert.False(await Verification.Matches(p, "नमस्ति", default));
    }

    [Theory]
    [InlineData("type_text")]
    [InlineData("file_write")]
    [InlineData("terminal_run")]
    [InlineData("file_trash")]
    public async Task No_duplicate_write_when_response_missing(string op)
    {
        using var k = new Kernel(dir, minds: _ => [new Scripted("local")]);
        int count = 0;
        var r = await k.Operator.RunAsync("Update report", maxSteps: 3,
            capture: (_,_) => Task.FromResult<(byte[]?,string,string,nint)>(([1],"","app",0)),
            decide: (_,_,_) => Task.FromResult(Json.Write(new PcStep("Attempt", "wrong", op, Text: "private input"))),
            execute: (_,_,_,_,_) => { count++; return Task.FromResult("NOT DONE. Unknown status."); });
        Assert.False(r.Ok);
        Assert.Equal(1, count);
        Assert.DoesNotContain("private input", string.Join(" ",r.Trail));
        Assert.Equal("Idle", k.Operator.Progress);
    }
}
