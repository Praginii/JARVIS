using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core;
using Jarvis.Core.Mind;
using Jarvis.Service;

namespace Jarvis.Tests;

public class ReserveAndApiOptTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-res-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public ReserveAndApiOptTests()
    {
        Directory.CreateDirectory(_dir);
        k = new Kernel(_dir);
    }

    public void Dispose()
    {
        k.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Router_does_not_treat_start_karo_or_button_click_as_app_open()
    {
        Assert.Null(Router.Read("Start karo"));
        Assert.Null(Router.Read("Start button click karo"));
        Assert.Null(Router.Read("open button click"));
        Assert.Equal("app.open", Router.Read("Open Notepad")?.Name);
        Assert.Equal("app.open", Router.Read("Chrome kholo")?.Name);
    }

    [Fact]
    public void SelectFor_prunes_tools_aggressively_while_keeping_domain_tools()
    {
        var all = Tools.For(k, k.Assistant, "test", "en", new Run(), (_, _) => { }, _ => { });
        Assert.True(all.Count >= 50, $"Expected >=50 tools, got {all.Count}");

        var simple = Tools.SelectFor(all, "aaj mausam kaisa hai", deep: false);
        Assert.True(simple.Count < 25, $"Expected <25 pruned tools, got {simple.Count}");
        Assert.Contains(simple, t => t.Name == "weather");

        var cam = Tools.SelectFor(all, "camera mein kaun hai snapshot lo", deep: false);
        Assert.Contains(cam, t => t.Name == "camera_watch");
        Assert.Contains(cam, t => t.Name == "camera_look");
        Assert.True(cam.Count < all.Count / 2);

        var sec = Tools.SelectFor(all, "project mein secret scan aur code audit karo", deep: false);
        Assert.Contains(sec, t => t.Name == "secret_scan");
        Assert.Contains(sec, t => t.Name == "code_audit");

        var ui = Tools.SelectFor(all, "Start button click karo", deep: false);
        Assert.Contains(ui, t => t.Name == "screen_look");
        Assert.Contains(ui, t => t.Name == "press");

        var see = Tools.SelectFor(all, "screen dekho aur batao kya dikh raha hai", deep: false);
        Assert.Contains(see, t => t.Name == "screen_see");
        Assert.Contains(see, t => t.Name == "vision_zoom");
        var seeHi = Tools.SelectFor(all, "स्क्रीनशॉट लेकर देखो", deep: false);
        Assert.Contains(seeHi, t => t.Name == "screen_see");
    }

    [Fact]
    public void ParseOfflineOllamaModels_strictly_skips_cloud_stubs()
    {
        const string json = """
        {
          "models": [
            { "name": "qwen3-vl:2b" },
            { "name": "kimi-k2.5:cloud", "remote_host": "https://ollama.com:443" },
            { "name": "foo:latest", "remote_host": "https://example.com" },
            { "name": "qwen2.5:0.5b" }
          ]
        }
        """;
        var models = ReserveMind.ParseOfflineOllamaModels(json);
        Assert.Equal(["qwen3-vl:2b", "qwen2.5:0.5b"], models);
    }

    sealed class FakeReserveHandler : HttpMessageHandler
    {
        public bool ColibriUp { get; set; }
        public bool OllamaUp { get; set; }
        public int ChatCalls { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var url = req.RequestUri!.ToString();
            if (url.StartsWith("http://127.0.0.1:8000/v1/models"))
                return Task.FromResult(ColibriUp
                    ? JsonResp(HttpStatusCode.OK, """{"data":[{"id":"qwen36-35b"}]}""")
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            if (url.StartsWith("http://127.0.0.1:11434/api/tags"))
                return Task.FromResult(OllamaUp
                    ? JsonResp(HttpStatusCode.OK, """{"models":[{"name":"kimi-k2.5:cloud"},{"name":"qwen2.5:0.5b"}]}""")
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            if (url.EndsWith("/v1/chat/completions"))
            {
                ChatCalls++;
                return Task.FromResult(JsonResp(HttpStatusCode.OK,
                    """{"choices":[{"message":{"role":"assistant","content":"reserve ok"}}],"usage":{"prompt_tokens":10,"completion_tokens":4}}"""));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        static HttpResponseMessage JsonResp(HttpStatusCode code, string json) =>
            new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    [Fact]
    public async Task ReserveMind_prefers_colibri_then_falls_back_to_ollama()
    {
        var handler = new FakeReserveHandler { ColibriUp = true, OllamaUp = true };
        using var r = new ReserveMind(k.Settings, handler);

        var st1 = r.GetStatus(forceRefresh: true);
        Assert.True(st1.Ready);
        Assert.Equal("colibri", st1.ActiveBackend);
        Assert.Equal("qwen36-35b", st1.Model);

        handler.ColibriUp = false;
        var st2 = r.GetStatus(forceRefresh: true);
        Assert.True(st2.Ready);
        Assert.Equal("ollama", st2.ActiveBackend);
        Assert.Equal("qwen2.5:0.5b", st2.Model);

        var msgs = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "hi" } };
        var res = await r.Chat(msgs, null, false, 200, null, default);
        Assert.Equal("reserve ok", res.GetProperty("choices")[0].GetProperty("message").Str("content"));
        Assert.Equal(1, handler.ChatCalls);
    }

    sealed class StubMind(string id, bool priv, bool fail, Action onCall) : IMind
    {
        public string Id => id;
        public bool Private => priv;
        public bool Available => true;
        public Task<JsonElement> Chat(JsonArray m, JsonArray? t, bool d, int x, JsonNode? s, CancellationToken c)
        {
            onCall();
            if (fail) throw new HttpRequestException("rate limited");
            return Task.FromResult(Json.Read<JsonElement>(
                $"{{\"choices\":[{{\"message\":{{\"role\":\"assistant\",\"content\":\"from {id}\"}}}}],\"usage\":{{\"prompt_tokens\":5,\"completion_tokens\":2}}}}"));
        }
    }

    [Fact]
    public async Task Cortex_uses_reserve_only_after_cloud_fails()
    {
        var called = new List<string>();
        var cloud = new StubMind("gemini", false, fail: true, () => called.Add("gemini"));
        var reserve = new StubMind("reserve", true, fail: false, () => called.Add("reserve"));
        var cortex = new Cortex([cloud, reserve], k.Settings, k.Usage);

        var res = await cortex.Think("sys", [("user", "hi")], [], false, false, null, default);
        Assert.Equal("reserve", res.Provider);
        Assert.Equal("from reserve", res.Text);
        Assert.Equal(["gemini", "reserve"], called);
    }
}
