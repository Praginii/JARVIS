using Jarvis.Core;
using Jarvis.Service;

namespace Jarvis.Tests;

/// <summary>Tests for OpenClaw-inspired persistent memory, daily Markdown logs, instant preference capture, and ContextBlock injection.</summary>
public sealed class SelfLearnerTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-learn-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public SelfLearnerTests() => k = new Kernel(_dir, minds: _ => [new Scripted("local")]);
    public void Dispose() { k.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Instant_preference_capture_persists_hindi_language_and_writes_memory_md()
    {
        var got = k.Learner.CapturePreference("और हिंदी में बात करना है, उसको हमेशा के लिए याद रखो।");
        Assert.Equal("language:hi", got);
        Assert.Equal("hi", k.Settings.Get("voice.language"));
        Assert.True(File.Exists(k.Learner.MemoryFile));

        var md = File.ReadAllText(k.Learner.MemoryFile);
        Assert.Contains("reply language", md);
        Assert.Contains("hi", md);

        var ctx = k.Learner.ContextBlock();
        Assert.Contains("MANDATORY LANGUAGE PREFERENCE", ctx);
        Assert.Contains("Hindi", ctx);
    }

    [Fact]
    public void Remember_phrase_saves_fact_and_blocks_secrets()
    {
        var ok = k.Learner.CapturePreference("yaad rakho ki mera favorite browser Edge hai");
        Assert.Equal("fact", ok);
        Assert.Contains("Edge", k.Learner.CompactFacts());

        var blocked = k.Learner.CapturePreference("remember that my password is supersecretvalue");
        Assert.Null(blocked);
        Assert.DoesNotContain("supersecretvalue", k.Learner.CompactFacts());
    }

    [Fact]
    public void Daily_markdown_log_records_turns_and_skips_secrets()
    {
        k.Learner.AppendTurn("owner", "मेरा नाम राहुल है", "voice");
        k.Learner.AppendTurn("owner", "my API key is AIzaFakeKey1234567890", "typed");

        var file = k.Learner.DailyFile(k.Clock.Now);
        Assert.True(File.Exists(file));
        var content = File.ReadAllText(file);
        Assert.Contains("मेरा नाम राहुल है", content);
        Assert.DoesNotContain("AIzaFakeKey", content);
    }
}
