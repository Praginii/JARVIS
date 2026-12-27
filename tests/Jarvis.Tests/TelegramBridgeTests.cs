using System.Net;
using System.Text;
using System.Text.Json;
using Jarvis.Core;
using Jarvis.Service;

namespace Jarvis.Tests;

public class TelegramBridgeTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-tg-" + Guid.NewGuid().ToString("n"));
    readonly FakeTelegramHandler _api = new();
    readonly Kernel k;
    readonly TelegramBridge _tg;

    sealed class FakeTelegramHandler : HttpMessageHandler
    {
        public List<(string Path, string Body)> Calls { get; } = [];
        public Func<string, string, (HttpStatusCode Code, string Json)>? Responder { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(ct) : "";
            lock (Calls) Calls.Add((path, body));
            var (code, json) = Responder?.Invoke(path, body) ?? (HttpStatusCode.OK, """{"ok":true,"result":{"message_id":42,"username":"jarvis_test_bot"}}""");
            return new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    public TelegramBridgeTests()
    {
        Directory.CreateDirectory(_dir);
        k = new Kernel(_dir);
        k.Secrets.Set(TelegramBridge.SecretName, "123456789:FAKE_TOKEN_FOR_OFFLINE_TESTS_ONLY_XYZ");
        _tg = new TelegramBridge(k, "https://tg.test.local", _api);
    }

    public void Dispose()
    {
        _tg.Dispose();
        k.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    static JsonElement UpdateMsg(long chatId, string text, long fromId = 0, string first = "Owner") =>
        Json.Read<JsonElement>(Json.Write(new
        {
            update_id = 1,
            message = new
            {
                message_id = 10,
                chat = new { id = chatId, type = "private" },
                from = new { id = fromId == 0 ? chatId : fromId, first_name = first },
                text,
            },
        }));

    [Fact]
    public async Task Unauthorized_chat_is_blocked_until_valid_pairing_code_is_sent()
    {
        // Unknown user gets blocked notice & never paired.
        await _tg.ProcessUpdateAsync(UpdateMsg(99901, "hello jarvis", first: "Stranger"));
        Assert.Empty(_tg.AllowedChats());
        Assert.Contains(_api.Calls, c => c.Path.EndsWith("/sendMessage") && c.Body.Contains("paired nahi hai"));

        // Generate pairing code.
        var pair = Json.Element(_tg.StartPairing());
        var code = pair.Str("code")!;
        Assert.Equal(6, code.Length);

        // Wrong code fails.
        await _tg.ProcessUpdateAsync(UpdateMsg(99901, "/pair 000000"));
        Assert.Empty(_tg.AllowedChats());

        // Right code pairs & clears code.
        await _tg.ProcessUpdateAsync(UpdateMsg(99902, $"/pair {code}", first: "Praveen"));
        Assert.Single(_tg.AllowedChats());
        Assert.Equal(99902, _tg.AllowedChats()[0]);
        Assert.False(_tg.Status().PairingActive);
    }

    [Fact]
    public async Task Paired_chat_can_run_commands_stop_resume_and_unpair()
    {
        _tg.AllowChat(77701);

        await _tg.ProcessUpdateAsync(UpdateMsg(77701, "/status"));
        Assert.Contains(_api.Calls, c => c.Path.EndsWith("/sendMessage") && c.Body.Contains("JARVIS Status"));

        await _tg.ProcessUpdateAsync(UpdateMsg(77701, "/stop"));
        Assert.True(k.Guardian.Halted);

        await _tg.ProcessUpdateAsync(UpdateMsg(77701, "/resume"));
        Assert.False(k.Guardian.Halted);

        await _tg.ProcessUpdateAsync(UpdateMsg(77701, "what time is it"));
        Assert.Contains(_api.Calls, c => c.Path.EndsWith("/sendMessage") && (c.Body.Contains("AM") || c.Body.Contains("PM")));

        await _tg.ProcessUpdateAsync(UpdateMsg(77701, "/unpair"));
        Assert.Empty(_tg.AllowedChats());
    }

    [Fact]
    public async Task Token_is_redacted_when_api_error_echoes_it()
    {
        const string secret = "123456789:FAKE_TOKEN_FOR_OFFLINE_TESTS_ONLY_XYZ";
        _api.Responder = (_, _) => (HttpStatusCode.Unauthorized, $"{{\"ok\":false,\"description\":\"bad {secret}\"}}");

        var st = await _tg.TestAndReloadAsync();
        Assert.False(st.Connected);
        Assert.NotNull(st.LastError);
        Assert.DoesNotContain(secret, st.LastError);
        Assert.Contains("REDACTED", st.LastError);
    }

    [Fact]
    public void SplitMessage_chunks_long_replies_cleanly()
    {
        var text = string.Join("\n", Enumerable.Range(1, 300).Select(i => $"Line {i}: jarvis telegram reply chunk test"));
        var chunks = TelegramBridge.SplitMessage(text, 1000);
        Assert.True(chunks.Count >= 5);
        Assert.All(chunks, c => Assert.True(c.Length <= 1000));
    }

    [Fact]
    public async Task Telegram_send_tool_refuses_secrets_vault_photos()
    {
        _tg.AllowChat(55501);
        var secretsDir = Path.Combine(_dir, "secrets");
        Directory.CreateDirectory(secretsDir);
        var secretFile = Path.Combine(secretsDir, "gemini.bin");
        File.WriteAllText(secretFile, "secret");

        var tool = _tg.Tools().First(t => t.Name == "telegram_send");
        var res = await tool.Run(Json.Element(new { text = "test", photo_path = secretFile }), default);
        Assert.Contains("Refused", res);
    }

    [Fact]
    public async Task Unauthorized_callback_query_is_rejected()
    {
        _tg.AllowChat(11111);
        var upd = Json.Read<JsonElement>(Json.Write(new
        {
            update_id = 9,
            callback_query = new
            {
                id = "cb-1",
                from = new { id = 22222 },
                message = new { message_id = 55, chat = new { id = 22222 } },
                data = "approve:fake-id",
            },
        }));
        await _tg.ProcessUpdateAsync(upd);
        Assert.Contains(_api.Calls, c => c.Path.EndsWith("/answerCallbackQuery") && c.Body.Contains("Not authorized"));
    }
}
