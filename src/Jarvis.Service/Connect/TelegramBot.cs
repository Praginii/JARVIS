using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jarvis.Core;
using Jarvis.Core.Guardian;
using Jarvis.Core.Store;
using Jarvis.Hands;

namespace Jarvis.Service;

/// <summary>Snapshot of the live Telegram bot bridge (never exposes the bot token).</summary>
public sealed record TelegramStatus(
    bool Configured,
    bool Running,
    bool Connected,
    string? BotUsername,
    int AllowedCount,
    long[] AllowedChats,
    bool PairingActive,
    DateTimeOffset? PairingExpiresAt,
    bool PushAlerts,
    bool SpeakReplies,
    DateTimeOffset? LastPollAt,
    string? LastError,
    string? LastBlockedChat);

/// <summary>
/// OpenClaw / Hermes-style remote Telegram Bot bridge for JARVIS.
/// Uses HTTPS long-polling (no open ports or webhooks required), DPAPI-encrypted token storage,
/// fail-closed numeric chat allowlisting with a 10-minute 6-digit pairing code, full Assistant.Ask
/// command/tool execution, interactive inline Approve/Decline buttons, photo/document exchange,
/// and proactive push notifications for camera watch alerts, reminders, and background agents.
/// </summary>
public sealed class TelegramBridge : IDisposable
{
    public const string SecretName = "telegram";
    const string SettingAllowed = "telegram.allowed_chats";
    const string SettingOffset = "telegram.offset";
    const string SettingPairCode = "telegram.pair_code";
    const string SettingPairExpires = "telegram.pair_expires";
    const string SettingPushAlerts = "telegram.push_alerts";
    const string SettingSpeak = "telegram.speak";
    const int MaxChunkChars = 3900;
    const long MaxDownloadBytes = 10 * 1024 * 1024; // 10 MB

    readonly Kernel k;
    readonly string _apiBase;
    readonly HttpClient _http;
    readonly Lock _gate = new();
    readonly ConcurrentDictionary<long, DateTimeOffset> _unauthNotice = new();
    readonly List<IDisposable> _subs = [];

    CancellationTokenSource? _cts;
    Task? _loop;
    bool _connected;
    string? _botUsername;
    DateTimeOffset? _lastPollAt;
    string? _lastError;
    string? _lastBlockedChat;
    string? _activeToken;
    bool _disposed;

    public TelegramBridge(Kernel kernel, string apiBase = "https://api.telegram.org", HttpMessageHandler? handler = null)
    {
        k = kernel;
        _apiBase = apiBase.TrimEnd('/');
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
        })
        {
            Timeout = TimeSpan.FromSeconds(50),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("JARVIS-TelegramBridge/1.0");
    }

    string? Token => k.Secrets.Get(SecretName)?.Trim() is { Length: > 0 } t ? t : null;
    public bool PushAlerts => k.Settings.Get(SettingPushAlerts, "true") != "false";
    public bool SpeakReplies => k.Settings.Get(SettingSpeak, "false") is "true" or "1" or "on";

    public long[] AllowedChats()
    {
        var raw = k.Settings.Get(SettingAllowed, "");
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split([',', ';', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => long.TryParse(s.Trim(), out var id) ? (long?)id : null)
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .Distinct()
            .ToArray();
    }

    void SaveAllowedChats(IEnumerable<long> ids) =>
        k.Settings.Set(SettingAllowed, string.Join(",", ids.Distinct().OrderBy(x => x)), Origin.Owner);

    bool IsAllowed(long chatId) => AllowedChats().Contains(chatId);

    string Sanitize(string text, string? token = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var t = token ?? _activeToken ?? Token;
        if (!string.IsNullOrEmpty(t)) text = text.Replace(t, "[REDACTED]", StringComparison.Ordinal);
        return Regex.Replace(text, @"\bbot\d+:[A-Za-z0-9_-]{20,}\b", "bot[REDACTED]");
    }

    public TelegramStatus Status()
    {
        var allowed = AllowedChats();
        var (code, exp) = GetPairingState();
        lock (_gate)
        {
            return new TelegramStatus(
                Configured: Token != null,
                Running: _loop is { IsCompleted: false },
                Connected: _connected,
                BotUsername: _botUsername,
                AllowedCount: allowed.Length,
                AllowedChats: allowed,
                PairingActive: code != null && exp != null && exp > k.Clock.Now,
                PairingExpiresAt: code != null && exp != null && exp > k.Clock.Now ? exp : null,
                PushAlerts: PushAlerts,
                SpeakReplies: SpeakReplies,
                LastPollAt: _lastPollAt,
                LastError: _lastError,
                LastBlockedChat: _lastBlockedChat);
        }
    }

    /// <summary>Generates a fresh 6-digit pairing code valid for 10 minutes.</summary>
    public object StartPairing()
    {
        var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        var expires = k.Clock.Now.AddMinutes(10);
        k.Settings.Set(SettingPairCode, code, Origin.Owner);
        k.Settings.Set(SettingPairExpires, expires.ToUnixTimeMilliseconds().ToString(), Origin.Owner);
        k.Events.Publish("telegram.pairing_started", new { expiresAt = expires }, Origin.Owner, "telegram");
        return new
        {
            code,
            expiresAt = expires,
            botUsername = _botUsername,
            hint = _botUsername is { Length: > 0 } u
                ? $"Open @{u} on Telegram and send: /pair {code}"
                : $"Open your JARVIS bot on Telegram and send: /pair {code}",
        };
    }

    (string? Code, DateTimeOffset? Expires) GetPairingState()
    {
        var code = k.Settings.Get(SettingPairCode, "");
        var expRaw = k.Settings.Get(SettingPairExpires, "");
        if (string.IsNullOrWhiteSpace(code) || !long.TryParse(expRaw, out var ms)) return (null, null);
        return (code.Trim(), DateTimeOffset.FromUnixTimeMilliseconds(ms));
    }

    void ClearPairing()
    {
        k.Settings.Set(SettingPairCode, "", Origin.Owner);
        k.Settings.Set(SettingPairExpires, "", Origin.Owner);
    }

    public bool AllowChat(long chatId)
    {
        if (chatId == 0) return false;
        var list = AllowedChats().ToList();
        if (list.Contains(chatId)) return false;
        list.Add(chatId);
        SaveAllowedChats(list);
        k.Events.Publish("telegram.paired", new { chatId }, Origin.Owner, "telegram");
        return true;
    }

    public bool Unpair(long? chatId = null)
    {
        if (chatId is { } id)
        {
            var list = AllowedChats().ToList();
            var removed = list.Remove(id);
            if (removed) SaveAllowedChats(list);
            k.Events.Publish("telegram.unpaired", new { chatId = id }, Origin.Owner, "telegram");
            return removed;
        }
        SaveAllowedChats([]);
        ClearPairing();
        k.Events.Publish("telegram.unpaired", new { all = true }, Origin.Owner, "telegram");
        return true;
    }

    /// <summary>Validates the saved bot token with Telegram's getMe endpoint and ensures the polling loop reflects current config.</summary>
    public async Task<TelegramStatus> TestAndReloadAsync(CancellationToken c = default)
    {
        var token = Token;
        if (token == null)
        {
            StopLoop();
            lock (_gate) { _connected = false; _botUsername = null; _lastError = "No bot token configured."; }
            return Status();
        }
        try
        {
            var me = await ApiCallAsync(token, "getMe", null, c);
            var username = me.TryGetProperty("username", out var u) ? u.GetString() : null;
            lock (_gate) { _connected = true; _botUsername = username; _lastError = null; _activeToken = token; }
            EnsurePolling();
            return Status();
        }
        catch (Exception e)
        {
            var msg = Sanitize(e.Message, token);
            lock (_gate) { _connected = false; _lastError = msg; }
            Log.Info("telegram getMe failed: " + msg);
            return Status();
        }
    }

    /// <summary>Starts event subscriptions and begins polling if a token is already stored.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_subs.Count == 0)
            {
                _subs.Add(k.Events.Subscribe("secret.changed", e =>
                {
                    if (e.Payload.Str("name") == SecretName)
                        _ = Task.Run(() => ReloadSafeAsync());
                    return Task.CompletedTask;
                }));
                _subs.Add(k.Events.Subscribe("camera.alert", OnCameraAlertAsync));
                _subs.Add(k.Events.Subscribe("agent.done", OnAgentDoneAsync));
                _subs.Add(k.Events.Subscribe("agent.failed", OnAgentFailedAsync));
            }
        }
        EnsurePolling();
    }

    async Task ReloadSafeAsync()
    {
        try
        {
            StopLoop();
            if (Token != null) await TestAndReloadAsync();
            else lock (_gate) { _connected = false; _botUsername = null; _lastError = null; }
        }
        catch (Exception e) { Log.Info("telegram reload: " + Sanitize(e.Message)); }
    }

    void EnsurePolling()
    {
        lock (_gate)
        {
            if (_disposed || Token == null) return;
            if (_loop is { IsCompleted: false }) return;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(() => PollLoopAsync(ct), ct);
        }
    }

    void StopLoop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
            _loop = null;
        }
        try { cts?.Cancel(); } catch { }
        cts?.Dispose();
    }

    async Task PollLoopAsync(CancellationToken ct)
    {
        int backoffSec = 2;
        while (!ct.IsCancellationRequested)
        {
            var token = Token;
            if (token == null)
            {
                lock (_gate) { _connected = false; _botUsername = null; }
                return;
            }
            if (!string.Equals(token, _activeToken, StringComparison.Ordinal))
            {
                lock (_gate) { _activeToken = token; _connected = false; _botUsername = null; }
            }
            try
            {
                if (!_connected)
                {
                    var me = await ApiCallAsync(token, "getMe", null, ct);
                    var uname = me.TryGetProperty("username", out var u) ? u.GetString() : null;
                    lock (_gate) { _connected = true; _botUsername = uname; _lastError = null; }
                    Log.Info($"telegram bot connected as @{uname}");
                }

                long offset = long.TryParse(k.Settings.Get(SettingOffset, "0"), out var o) ? o : 0;
                var payload = new
                {
                    offset = offset > 0 ? offset : (long?)null,
                    timeout = 25,
                    allowed_updates = new[] { "message", "callback_query" },
                };
                var updates = await ApiCallAsync(token, "getUpdates", payload, ct);
                lock (_gate) { _lastPollAt = k.Clock.Now; _lastError = null; }
                backoffSec = 2;

                if (updates.ValueKind == JsonValueKind.Array)
                {
                    foreach (var upd in updates.EnumerateArray())
                    {
                        var uid = upd.TryGetProperty("update_id", out var idEl) && idEl.TryGetInt64(out var id) ? id : 0;
                        if (uid > 0 && uid + 1 > offset)
                        {
                            offset = uid + 1;
                            k.Settings.Set(SettingOffset, offset.ToString(), Origin.Owner);
                        }
                        try { await ProcessUpdateAsync(upd, ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Log.Info("telegram update error: " + Sanitize(ex.Message, token));
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                var msg = Sanitize(e.Message, token);
                lock (_gate) { _connected = false; _lastError = msg; }
                if (msg.Contains("409", StringComparison.Ordinal))
                    backoffSec = Math.Max(backoffSec, 15);
                Log.Info($"telegram poll error (retry {backoffSec}s): {msg}");
                try { await Task.Delay(TimeSpan.FromSeconds(backoffSec), ct); }
                catch (OperationCanceledException) { break; }
                backoffSec = Math.Min(60, backoffSec * 2);
            }
        }
    }

    /// <summary>Processes a single Telegram update JSON object (public for offline unit testing).</summary>
    public async Task ProcessUpdateAsync(JsonElement upd, CancellationToken c = default)
    {
        if (upd.TryGetProperty("callback_query", out var cb) && cb.ValueKind == JsonValueKind.Object)
        {
            await HandleCallbackAsync(cb, c);
            return;
        }
        if (upd.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
            await HandleMessageAsync(msg, c);
    }

    async Task HandleCallbackAsync(JsonElement cb, CancellationToken c)
    {
        var cbId = cb.Str("id") ?? "";
        var data = cb.Str("data") ?? "";
        var chatId = cb.TryGetProperty("message", out var m) && m.TryGetProperty("chat", out var ch) && ch.TryGetProperty("id", out var cid) && cid.TryGetInt64(out var parsedChat) ? parsedChat : 0;
        var msgId = cb.TryGetProperty("message", out var m2) && m2.TryGetProperty("message_id", out var mid) && mid.TryGetInt32(out var parsedMsg) ? parsedMsg : 0;
        var fromId = cb.TryGetProperty("from", out var fr) && fr.TryGetProperty("id", out var fid) && fid.TryGetInt64(out var parsedFrom) ? parsedFrom : 0;

        if (!IsAllowed(chatId) || (chatId < 0 && !IsAllowed(fromId)))
        {
            await AnswerCallbackAsync(cbId, "Not authorized.", c);
            return;
        }

        if (data.StartsWith("approve:", StringComparison.Ordinal) || data.StartsWith("decline:", StringComparison.Ordinal))
        {
            bool yes = data.StartsWith("approve:", StringComparison.Ordinal);
            var id = data[8..];
            await AnswerCallbackAsync(cbId, yes ? "Approving…" : "Declining…", c);
            var reply = await k.Assistant.Decide(id, yes, k.Settings.Get("voice.language", "hi"));
            var badge = yes ? "✅ Approved" : "❌ Declined";
            if (msgId > 0)
                await EditMessageTextAsync(chatId, msgId, $"{badge}\n{reply.Text}", c);
            else
                await SendTextAsync(chatId, $"{badge}: {reply.Text}", c: c);
        }
        else
        {
            await AnswerCallbackAsync(cbId, "Unknown action.", c);
        }
    }

    async Task HandleMessageAsync(JsonElement msg, CancellationToken c)
    {
        if (!msg.TryGetProperty("chat", out var ch) || !ch.TryGetProperty("id", out var cid) || !cid.TryGetInt64(out var chatId)) return;
        var fromName = msg.TryGetProperty("from", out var fr) ? (fr.Str("first_name") ?? fr.Str("username") ?? chatId.ToString()) : chatId.ToString();
        var rawText = (msg.Str("text") ?? msg.Str("caption") ?? "").Trim();

        // Check pairing flow FIRST (even for unauthorized chats)
        if (!IsAllowed(chatId))
        {
            var (code, exp) = GetPairingState();
            var match = Regex.Match(rawText, @"^/pair(?:@\S+)?\s+(\d{6})$");
            var candidate = match.Success ? match.Groups[1].Value : (Regex.IsMatch(rawText, @"^\d{6}$") ? rawText : null);
            if (candidate != null && code != null && exp != null && exp > k.Clock.Now &&
                CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), Encoding.UTF8.GetBytes(code)))
            {
                AllowChat(chatId);
                ClearPairing();
                Log.Info($"telegram paired chat {chatId} ({fromName})");
                await SendTextAsync(chatId,
                    $"✅ JARVIS connected to your Telegram!\n\nAb aap yahin se mujhse baat kar sakte ho aur saare kaam karwa sakte ho.\nCommands: /help, /status, /snap, /screen, /agents, /stop, /resume",
                    c: c);
                return;
            }

            lock (_gate) _lastBlockedChat = $"{fromName} (chat_id={chatId})";
            k.Events.Publish("telegram.blocked", new { chatId, from = fromName }, Origin.External, "telegram");
            var now = k.Clock.Now;
            if (!_unauthNotice.TryGetValue(chatId, out var prev) || (now - prev) > TimeSpan.FromMinutes(10))
            {
                _unauthNotice[chatId] = now;
                await SendTextAsync(chatId,
                    "🔒 Yeh JARVIS bot abhi aapke Telegram chat se paired nahi hai.\n\nJARVIS Settings → Connections → Telegram mein “Pair a chat” dabao aur 6-digit code yahan bhejo:\n/pair 123456",
                    c: c);
            }
            return;
        }

        // Authorized chat: handle privacy pause
        if (Paths.PrivatePaused)
        {
            await SendTextAsync(chatId, "⏸️ JARVIS abhi Privacy Pause mode mein hai. PC se resume karein.", c: c);
            return;
        }

        // Handle inbound photo or document if attached
        string? savedFile = null;
        if (msg.TryGetProperty("photo", out var photos) && photos.ValueKind == JsonValueKind.Array && photos.GetArrayLength() > 0)
        {
            var biggest = photos[photos.GetArrayLength() - 1];
            var fid = biggest.Str("file_id");
            if (fid != null) savedFile = await DownloadFileAsync(fid, $"tg-photo-{k.Clock.Now.LocalDateTime:yyyyMMdd-HHmmss-fff}.jpg", c);
        }
        else if (msg.TryGetProperty("document", out var doc) && doc.ValueKind == JsonValueKind.Object)
        {
            var size = doc.TryGetProperty("file_size", out var sz) && sz.TryGetInt64(out var s) ? s : 0;
            var fid = doc.Str("file_id");
            var fname = SafeFileName(doc.Str("file_name") ?? "document.bin");
            if (fid != null && size <= MaxDownloadBytes)
                savedFile = await DownloadFileAsync(fid, $"tg-{k.Clock.Now.LocalDateTime:yyyyMMdd-HHmmss-fff}-{fname}", c);
            else if (size > MaxDownloadBytes)
            {
                await SendTextAsync(chatId, "⚠️ File 10 MB se badi hai — safety ke liye download skip ki gayi.", c: c);
                return;
            }
        }

        if (savedFile != null)
        {
            var prompt = rawText.Length > 0
                ? $"[Telegram file saved at: {savedFile}]\n{rawText}"
                : $"[Telegram file saved at: {savedFile}]\nOwner sent this file on Telegram. Confirm receipt and summarize what you can do with it.";
            await RunAssistantAndReplyAsync(chatId, prompt, c);
            return;
        }

        if (rawText.Length == 0) return;

        // Normalize /cmd@botname to /cmd
        var cmdMatch = Regex.Match(rawText, @"^/([a-zA-Z_]+)(?:@\S+)?(?:\s+(.*))?$", RegexOptions.Singleline);
        if (cmdMatch.Success)
        {
            var cmd = cmdMatch.Groups[1].Value.ToLowerInvariant();
            var arg = cmdMatch.Groups[2].Value.Trim();
            if (await HandleCommandAsync(chatId, cmd, arg, c)) return;
        }

        await RunAssistantAndReplyAsync(chatId, rawText, c);
    }

    async Task<bool> HandleCommandAsync(long chatId, string cmd, string arg, CancellationToken c)
    {
        switch (cmd)
        {
            case "start":
            case "help":
                await SendTextAsync(chatId,
                    "🤖 JARVIS Telegram Bridge\n\n" +
                    "Kuch bhi seedha message bhejo — main Hindi/Hinglish/English mein reply karunga aur PC par saare JARVIS tools chala sakta hoon!\n\n" +
                    "Commands:\n" +
                    "• /status — PC, AI, Camera Watch & Agents status\n" +
                    "• /snap — Webcam ki live photo bhejo\n" +
                    "• /screen — Desktop screenshot bhejo\n" +
                    "• /agents — Background sub-agents list\n" +
                    "• /approve [id] — Pending action approve karo\n" +
                    "• /decline [id] — Pending action reject karo\n" +
                    "• /stop — Emergency stop\n" +
                    "• /resume — Emergency stop se wapas start\n" +
                    "• /unpair — Is chat ko disconnect karo",
                    c: c);
                return true;

            case "status":
                var st = Status();
                var cw = k.Camera.WatchState;
                var pending = k.Guardian.Pending();
                var agents = k.Agents.List(5).Count(a => a.Status is "running" or "queued");
                var msg =
                    $"📊 JARVIS Status\n" +
                    $"• Bot: @{(st.BotUsername ?? "unknown")} ({(st.Connected ? "online" : "offline")})\n" +
                    $"• Autonomy: {k.Guardian.Mode}{(k.Guardian.Halted ? " [HALTED]" : "")}\n" +
                    $"• RAM: {Environment.WorkingSet / 1048576} MB\n" +
                    $"• AI Ready: {(k.Cortex.Available() ? "Yes" : "No")}\n" +
                    $"• Camera Watch: {(cw.Active ? $"ON ({cw.Mode}, alerts={cw.AlertsSent})" : "OFF")}\n" +
                    $"• Active Agents: {agents}\n" +
                    $"• Pending Approvals: {pending.Count}";
                await SendTextAsync(chatId, msg, c: c);
                return true;

            case "agents":
                var list = k.Agents.List(8);
                if (list.Count == 0) await SendTextAsync(chatId, "Koi background agent abhi run nahi hua hai.", c: c);
                else
                {
                    var lines = list.Select(a => $"• {a.Id} [{a.Role}] {a.Status} ({a.Steps} steps): {(a.Goal.Length > 70 ? a.Goal[..68] + "…" : a.Goal)}");
                    await SendTextAsync(chatId, "🤖 Recent Sub-Agents:\n" + string.Join("\n", lines), c: c);
                }
                return true;

            case "snap":
            case "camera":
                await SendChatActionAsync(chatId, "upload_photo", c);
                var snap = await k.Camera.SnapshotAsync(0, c);
                if (!snap.Ok || snap.Jpeg is not { Length: > 0 })
                    await SendTextAsync(chatId, $"Camera snapshot failed: {snap.Error}", c: c);
                else
                {
                    var names = snap.Faces.Length > 0 ? string.Join(", ", snap.Faces.Select(f => f.Name)) : "no faces";
                    await SendPhotoAsync(chatId, snap.Jpeg, $"📸 Live webcam ({names})", c);
                }
                return true;

            case "screen":
            case "screenshot":
                await SendChatActionAsync(chatId, "upload_photo", c);
                var shot = await Ocr.CaptureJpeg(0, maxWidth: 1280, quality: 0.72, c: c);
                if (shot == null || shot.Value.Jpeg.Length == 0)
                    await SendTextAsync(chatId, "Screenshot capture nahi ho paya.", c: c);
                else
                    await SendPhotoAsync(chatId, shot.Value.Jpeg, "🖥️ Live PC screen", c);
                return true;

            case "approve":
            case "decline":
                bool yes = cmd == "approve";
                var id = string.IsNullOrWhiteSpace(arg) ? k.Guardian.Pending().LastOrDefault()?.Id : arg;
                if (id == null) { await SendTextAsync(chatId, "Approval ke liye kuch pending nahi hai.", c: c); return true; }
                var res = await k.Assistant.Decide(id, yes, k.Settings.Get("voice.language", "hi"));
                await SendTextAsync(chatId, $"{(yes ? "✅ Approved" : "❌ Declined")}: {res.Text}", c: c);
                return true;

            case "stop":
                k.Guardian.EmergencyStop("Telegram /stop");
                k.Assistant.Interrupt();
                k.Pipe.Broadcast("clear");
                await SendTextAsync(chatId, "🛑 Emergency Stop activated. Sab rok diya gaya. Wapas chalane ke liye /resume bhejo.", c: c);
                return true;

            case "resume":
                k.Guardian.Resume(Origin.Owner);
                await SendTextAsync(chatId, "▶️ JARVIS resumed! Ab commands phir se active hain.", c: c);
                return true;

            case "unpair":
                Unpair(chatId);
                await SendTextAsync(chatId, "🔓 Yeh Telegram chat unpair kar di gayi hai. Dobara jodne ke liye PC par naya pairing code banao.", c: c);
                return true;

            default:
                return false;
        }
    }

    async Task RunAssistantAndReplyAsync(long chatId, string text, CancellationToken c)
    {
        using var typingCts = CancellationTokenSource.CreateLinkedTokenSource(c);
        var typingTask = KeepTypingAsync(chatId, typingCts.Token);
        try
        {
            var reply = await k.Assistant.Ask(text, via: "telegram", speak: SpeakReplies, outer: c);
            var body = string.IsNullOrWhiteSpace(reply.Text) ? "(Done)" : reply.Text.Trim();
            if (reply.Approval is { } aid)
            {
                await SendApprovalPromptAsync(chatId, aid, body, c);
            }
            else
            {
                await SendTextAsync(chatId, body, c: c);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await SendTextAsync(chatId, $"⚠️ Error: {Sanitize(e.Message)}", c: c);
        }
        finally
        {
            typingCts.Cancel();
            try { await typingTask; } catch { }
        }
    }

    async Task KeepTypingAsync(long chatId, CancellationToken c)
    {
        try
        {
            while (!c.IsCancellationRequested)
            {
                await SendChatActionAsync(chatId, "typing", c);
                await Task.Delay(4000, c);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Broadcasts a message (and optional JPEG photo) to every paired owner chat.</summary>
    public async Task<int> BroadcastAsync(string text, byte[]? photoJpeg = null, CancellationToken c = default)
    {
        var chats = AllowedChats();
        if (chats.Length == 0 || Token == null) return 0;
        int sent = 0;
        foreach (var id in chats)
        {
            try
            {
                if (photoJpeg is { Length: > 0 }) await SendPhotoAsync(id, photoJpeg, text, c);
                else await SendTextAsync(id, text, c: c);
                sent++;
            }
            catch (Exception e) { Log.Info($"telegram broadcast to {id} failed: {Sanitize(e.Message)}"); }
        }
        return sent;
    }

    async Task OnCameraAlertAsync(Event e)
    {
        if (!PushAlerts || AllowedChats().Length == 0 || Token == null) return;
        var msg = e.Payload.Str("message") ?? "Camera alert triggered.";
        var snapPath = e.Payload.Str("snapshot");
        byte[]? jpg = null;
        if (!string.IsNullOrWhiteSpace(snapPath) && File.Exists(snapPath))
            try { jpg = await File.ReadAllBytesAsync(snapPath); } catch { }
        await BroadcastAsync($"📷 Camera Alert: {msg}", jpg);
    }

    async Task OnAgentDoneAsync(Event e)
    {
        if (!PushAlerts || AllowedChats().Length == 0 || Token == null) return;
        var id = e.Payload.Str("id") ?? "";
        var role = e.Payload.Str("role") ?? "agent";
        var preview = e.Payload.Str("preview") ?? "Completed.";
        await BroadcastAsync($"🤖 Agent {id} ({role}) done:\n{preview}");
    }

    async Task OnAgentFailedAsync(Event e)
    {
        if (!PushAlerts || AllowedChats().Length == 0 || Token == null) return;
        var id = e.Payload.Str("id") ?? "";
        var role = e.Payload.Str("role") ?? "agent";
        var error = e.Payload.Str("error") ?? "Failed.";
        await BroadcastAsync($"⚠️ Agent {id} ({role}) failed:\n{error}");
    }

    /// <summary>Tools exposed to JARVIS so the owner can ask it to send messages or local photos to their own paired Telegram.</summary>
    public IEnumerable<Tool> Tools() =>
    [
        new("telegram_send", "Send a text message or a local photo/screenshot to the owner's paired Telegram chat.",
            new
            {
                type = "object",
                properties = new
                {
                    text = new { type = "string", description = "message or caption to send" },
                    photo_path = new { type = "string", description = "optional absolute path to a jpg/png image (must not be inside secrets/)" },
                },
                required = new[] { "text" },
            },
            async (e, c) =>
            {
                var text = (e.Str("text") ?? "").Trim();
                if (text.Length == 0) return "Message text is required.";
                byte[]? jpg = null;
                var pp = e.Str("photo_path")?.Trim();
                if (!string.IsNullOrWhiteSpace(pp))
                {
                    var full = Path.GetFullPath(pp);
                    var secretsDir = Path.GetFullPath(Path.Combine(k.DataDir, "secrets")) + Path.DirectorySeparatorChar;
                    if (full.StartsWith(secretsDir, StringComparison.OrdinalIgnoreCase) || full.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                        return "Refused: cannot send files from the secrets vault.";
                    if (!File.Exists(full)) return $"Image not found: {full}";
                    var ext = Path.GetExtension(full).ToLowerInvariant();
                    if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp"))
                        return "Only .jpg, .jpeg, .png, or .webp images can be sent with photo_path.";
                    jpg = await File.ReadAllBytesAsync(full, c);
                }
                var n = await BroadcastAsync(text, jpg, c);
                return n > 0 ? $"Sent to {n} paired Telegram chat(s)." : "Not sent — Telegram bot token or paired chat is missing.";
            },
            Ready: () => Token != null && AllowedChats().Length > 0),
    ];

    // ------------------------------------------------------------------ Telegram Bot API transport

    public static List<string> SplitMessage(string text, int maxLen = MaxChunkChars)
    {
        if (string.IsNullOrEmpty(text)) return [];
        if (text.Length <= maxLen) return [text];
        var chunks = new List<string>();
        int pos = 0;
        while (pos < text.Length)
        {
            int take = Math.Min(maxLen, text.Length - pos);
            if (pos + take < text.Length)
            {
                int nl = text.LastIndexOf('\n', pos + take - 1, take);
                int sp = text.LastIndexOf(' ', pos + take - 1, take);
                int cut = nl > pos + maxLen / 2 ? nl : sp > pos + maxLen / 2 ? sp : -1;
                if (cut > pos) take = cut - pos;
            }
            chunks.Add(text.Substring(pos, take).Trim());
            pos += take;
            while (pos < text.Length && char.IsWhiteSpace(text[pos]) && text[pos] == '\n') pos++;
        }
        return chunks.Where(s => s.Length > 0).ToList();
    }

    async Task SendTextAsync(long chatId, string text, CancellationToken c = default)
    {
        var token = Token;
        if (token == null) return;
        foreach (var chunk in SplitMessage(text))
            await ApiCallAsync(token, "sendMessage", new { chat_id = chatId, text = chunk }, c);
    }

    async Task SendApprovalPromptAsync(long chatId, string approvalId, string text, CancellationToken c)
    {
        var token = Token;
        if (token == null) return;
        var markup = new
        {
            inline_keyboard = new[]
            {
                new[]
                {
                    new { text = "✅ Approve", callback_data = "approve:" + approvalId },
                    new { text = "❌ Decline", callback_data = "decline:" + approvalId },
                },
            },
        };
        var chunks = SplitMessage(text);
        for (int i = 0; i < chunks.Count; i++)
        {
            object body = i == chunks.Count - 1
                ? new { chat_id = chatId, text = chunks[i], reply_markup = markup }
                : new { chat_id = chatId, text = chunks[i] };
            await ApiCallAsync(token, "sendMessage", body, c);
        }
    }

    async Task EditMessageTextAsync(long chatId, int messageId, string text, CancellationToken c)
    {
        var token = Token;
        if (token == null) return;
        var clipped = text.Length > MaxChunkChars ? text[..MaxChunkChars] + "…" : text;
        await ApiCallAsync(token, "editMessageText", new { chat_id = chatId, message_id = messageId, text = clipped }, c);
    }

    async Task AnswerCallbackAsync(string callbackQueryId, string text, CancellationToken c)
    {
        var token = Token;
        if (token == null || callbackQueryId.Length == 0) return;
        try { await ApiCallAsync(token, "answerCallbackQuery", new { callback_query_id = callbackQueryId, text }, c); }
        catch { }
    }

    async Task SendChatActionAsync(long chatId, string action, CancellationToken c)
    {
        var token = Token;
        if (token == null) return;
        try { await ApiCallAsync(token, "sendChatAction", new { chat_id = chatId, action }, c); }
        catch { }
    }

    async Task SendPhotoAsync(long chatId, byte[] jpeg, string caption, CancellationToken c)
    {
        var token = Token;
        if (token == null) return;
        var url = $"{_apiBase}/bot{token}/sendPhoto";
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chatId.ToString()), "chat_id");
        if (!string.IsNullOrWhiteSpace(caption))
            form.Add(new StringContent(caption.Length > 1000 ? caption[..998] + "…" : caption), "caption");
        var img = new ByteArrayContent(jpeg);
        img.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(img, "photo", "jarvis.jpg");
        using var resp = await _http.PostAsync(url, form, c);
        var body = await resp.Content.ReadAsStringAsync(c);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Telegram sendPhoto {(int)resp.StatusCode}: {Sanitize(body, token)}");
    }

    async Task<string?> DownloadFileAsync(string fileId, string localName, CancellationToken c)
    {
        var token = Token;
        if (token == null) return null;
        var meta = await ApiCallAsync(token, "getFile", new { file_id = fileId }, c);
        var filePath = meta.Str("file_path");
        if (string.IsNullOrWhiteSpace(filePath) || filePath.Contains("..", StringComparison.Ordinal)) return null;
        var dir = Path.Combine(k.DataDir, "telegram", "inbox");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, SafeFileName(localName));
        using var resp = await _http.GetAsync($"{_apiBase}/file/bot{token}/{filePath.TrimStart('/')}", HttpCompletionOption.ResponseHeadersRead, c);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Telegram file download HTTP {(int)resp.StatusCode}");
        await using var stream = await resp.Content.ReadAsStreamAsync(c);
        await using var outFile = File.Create(target);
        var buf = new byte[16384];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buf, c)) > 0)
        {
            total += read;
            if (total > MaxDownloadBytes) { outFile.Close(); try { File.Delete(target); } catch { } return null; }
            await outFile.WriteAsync(buf.AsMemory(0, read), c);
        }
        return target;
    }

    static string SafeFileName(string name)
    {
        var baseName = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(baseName)) return "file.bin";
        return Regex.Replace(baseName, @"[^\p{L}\p{N}._-]+", "_");
    }

    async Task<JsonElement> ApiCallAsync(string token, string method, object? body, CancellationToken c)
    {
        var url = $"{_apiBase}/bot{token}/{method}";
        using var req = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
            req.Content = new StringContent(Json.Write(body), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, c);
        var raw = await resp.Content.ReadAsStringAsync(c);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Telegram {method} HTTP {(int)resp.StatusCode}: {Sanitize(raw.Length > 200 ? raw[..200] : raw, token)}");
        var doc = Json.Read<JsonElement>(raw);
        if (doc.TryGetProperty("ok", out var okEl) && !okEl.GetBoolean())
        {
            var desc = doc.Str("description") ?? "unknown error";
            throw new HttpRequestException($"Telegram {method} refused: {Sanitize(desc, token)}");
        }
        return doc.TryGetProperty("result", out var res) ? res : default;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var s in _subs) s.Dispose();
            _subs.Clear();
        }
        StopLoop();
        _http.Dispose();
    }
}
