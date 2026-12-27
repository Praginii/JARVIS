using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core;
using Jarvis.Core.Store;

namespace Jarvis.Service;

/// <summary>Live status of the zero-cost offline reserve model layer (Colibri + Ollama).</summary>
public sealed record ReserveStatus(
    bool Enabled,
    bool Ready,
    string? ActiveBackend,
    string? Endpoint,
    string? Model,
    bool ColibriInstalled,
    bool ColibriModelComplete,
    string? ColibriProgress,
    string[] OllamaLocalModels,
    string? LastError);

/// <summary>
/// Offline reserve thinking model backed by locally running Colibri (<c>http://127.0.0.1:8000</c>,
/// OpenAI-compatible server from JustVugg/colibri) and/or Ollama (<c>http://127.0.0.1:11434</c>,
/// strictly filtering out <c>:cloud</c>/remote models). Never wastes cloud quota; kicks in automatically
/// whenever primary cloud models are offline, rate-limited, cooling down, or explicitly set as reserve-first.
/// </summary>
public sealed class ReserveMind : IMind, IDisposable
{
    readonly Settings settings;
    readonly HttpClient _probeHttp;
    readonly HttpClient _chatHttp;
    readonly Lock _gate = new();

    DateTimeOffset _checkedAt = DateTimeOffset.MinValue;
    string? _activeBackend;
    string? _endpoint;
    string? _model;
    bool _colibriInstalled;
    bool _colibriComplete;
    string? _colibriProgress;
    string[] _ollamaModels = [];
    string? _lastError;

    public ReserveMind(Settings settings, HttpMessageHandler? handler = null)
    {
        this.settings = settings;
        _probeHttp = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        _probeHttp.Timeout = TimeSpan.FromMilliseconds(900);
        _chatHttp = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        _chatHttp.Timeout = TimeSpan.FromMinutes(3);
    }

    public string Id => "reserve";
    public bool Private => true;
    public bool Enabled => settings.Flag("reserve.enabled", true);

    string ColibriUrl => settings.Get("reserve.colibri_url", "http://127.0.0.1:8000").TrimEnd('/');
    string OllamaUrl => settings.Get("reserve.ollama_url", "http://127.0.0.1:11434").TrimEnd('/');

    public bool Available
    {
        get
        {
            if (!Enabled) return false;
            RefreshIfStale();
            lock (_gate) return _activeBackend != null && _endpoint != null && _model != null;
        }
    }

    public ReserveStatus GetStatus(bool forceRefresh = false)
    {
        RefreshIfStale(forceRefresh);
        lock (_gate)
        {
            return new ReserveStatus(
                Enabled: Enabled,
                Ready: Enabled && _activeBackend != null && _model != null,
                ActiveBackend: _activeBackend,
                Endpoint: _endpoint,
                Model: _model,
                ColibriInstalled: _colibriInstalled,
                ColibriModelComplete: _colibriComplete,
                ColibriProgress: _colibriProgress,
                OllamaLocalModels: _ollamaModels,
                LastError: _lastError);
        }
    }

    void RefreshIfStale(bool force = false)
    {
        lock (_gate)
        {
            if (!force && (DateTimeOffset.UtcNow - _checkedAt).TotalSeconds < 15) return;
            _checkedAt = DateTimeOffset.UtcNow;
        }

        // Inspect local Colibri disk install (non-blocking tiny JSON check).
        var (colInstalled, colComplete, colProgress) = InspectColibriOnDisk();

        string? backend = null;
        string? endpoint = null;
        string? model = null;
        List<string> ollamaLocal = [];
        string? err = null;

        // 1) Prefer Colibri OpenAI-compatible local server if running on loopback.
        try
        {
            var colUrl = ColibriUrl;
            if (IsLoopback(colUrl))
            {
                using var resp = _probeHttp.GetAsync($"{colUrl}/v1/models").GetAwaiter().GetResult();
                if (resp.IsSuccessStatusCode)
                {
                    var txt = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    var picked = PickOpenAiModel(txt, settings.Get("reserve.model"));
                    if (picked != null)
                    {
                        backend = "colibri";
                        endpoint = colUrl;
                        model = picked;
                    }
                }
            }
        }
        catch { }

        // 2) Check Ollama strictly for true offline local models (skip :cloud / remote_host entries).
        try
        {
            var olUrl = OllamaUrl;
            if (IsLoopback(olUrl))
            {
                using var resp = _probeHttp.GetAsync($"{olUrl}/api/tags").GetAwaiter().GetResult();
                if (resp.IsSuccessStatusCode)
                {
                    var txt = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    ollamaLocal = ParseOfflineOllamaModels(txt);
                    if (backend == null && ollamaLocal.Count > 0)
                    {
                        backend = "ollama";
                        endpoint = olUrl;
                        model = PickBestOllamaModel(ollamaLocal, settings.Get("reserve.model"));
                    }
                }
            }
        }
        catch { }

        if (backend == null)
        {
            err = colInstalled && !colComplete
                ? $"Colibri model download incomplete ({colProgress}). Start Ollama or finish `coli.cmd setup`."
                : "No local reserve server running (Colibri :8000 / Ollama :11434).";
        }

        lock (_gate)
        {
            _colibriInstalled = colInstalled;
            _colibriComplete = colComplete;
            _colibriProgress = colProgress;
            _ollamaModels = [.. ollamaLocal];
            _activeBackend = backend;
            _endpoint = endpoint;
            _model = model;
            _lastError = err;
        }
    }

    static bool IsLoopback(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsLoopback;

    public static List<string> ParseOfflineOllamaModels(string tagsJson)
    {
        var result = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(tagsJson);
            if (!doc.RootElement.TryGetProperty("models", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return result;
            foreach (var m in arr.EnumerateArray())
            {
                var name = m.Str("name") ?? m.Str("model") ?? "";
                if (name.Length == 0) continue;
                // Strictly skip remote cloud stubs (e.g. kimi-k2.5:cloud)
                if (name.Contains(":cloud", StringComparison.OrdinalIgnoreCase)) continue;
                if (m.TryGetProperty("remote_host", out var rh) && rh.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(rh.GetString()))
                    continue;
                result.Add(name);
            }
        }
        catch { }
        return result;
    }

    static string PickBestOllamaModel(List<string> models, string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred) && models.Contains(preferred, StringComparer.OrdinalIgnoreCase))
            return preferred!;
        string[] order = ["qwen3", "qwen2.5:3b", "qwen2.5:1.5b", "qwen2.5:0.5b", "glm", "llama"];
        foreach (var pat in order)
        {
            var hit = models.FirstOrDefault(m => m.Contains(pat, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }
        return models[0];
    }

    static string? PickOpenAiModel(string modelsJson, string? preferred)
    {
        try
        {
            using var doc = JsonDocument.Parse(modelsJson);
            if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;
            var ids = arr.EnumerateArray().Select(x => x.Str("id")).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList();
            if (ids.Count == 0) return null;
            if (!string.IsNullOrWhiteSpace(preferred) && ids.Contains(preferred, StringComparer.OrdinalIgnoreCase))
                return preferred!;
            return ids[0];
        }
        catch { return null; }
    }

    static (bool Installed, bool Complete, string? Progress) InspectColibriOnDisk()
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var runtimeExists = Directory.Exists(Path.Combine(local, "colibri", "runtime"));
            var modelsRoot = Path.Combine(home, "colibri-models");
            if (!Directory.Exists(modelsRoot)) return (runtimeExists, false, null);

            foreach (var dir in Directory.EnumerateDirectories(modelsRoot))
            {
                var meta = Path.Combine(dir, ".colibri-download.json");
                if (!File.Exists(meta)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(meta));
                var root = doc.RootElement;
                var complete = root.TryGetProperty("complete", out var cEl) && cEl.GetBoolean();
                long expected = 0, present = 0;
                if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in files.EnumerateArray())
                    {
                        var rel = f.Str("path") ?? "";
                        var sz = f.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var s) ? s : 0;
                        expected += sz;
                        var fp = Path.Combine(dir, rel);
                        if (File.Exists(fp)) present += Math.Min(sz, new FileInfo(fp).Length);
                    }
                }
                var label = expected > 0
                    ? $"{Path.GetFileName(dir)}: {present / 1e9:0.0}/{expected / 1e9:0.0} GB"
                    : Path.GetFileName(dir);
                return (true, complete, label);
            }
            return (runtimeExists, false, null);
        }
        catch { return (false, false, null); }
    }

    public Task<JsonElement> Chat(JsonArray messages, JsonArray? tools, bool deep, int maxTokens, JsonNode? schema, CancellationToken c) =>
        SendAsync(messages, tools, deep, maxTokens, schema, must: false, c);

    public Task<JsonElement> Must(JsonArray messages, JsonArray tools, bool deep, int maxTokens, CancellationToken c) =>
        SendAsync(messages, tools, deep, maxTokens, schema: null, must: true, c);

    async Task<JsonElement> SendAsync(JsonArray messages, JsonArray? tools, bool deep, int maxTokens, JsonNode? schema, bool must, CancellationToken c)
    {
        RefreshIfStale();
        string? backend, endpoint, model;
        lock (_gate) { backend = _activeBackend; endpoint = _endpoint; model = _model; }
        if (backend == null || endpoint == null || model == null)
            throw new InvalidOperationException("No offline reserve model server is running right now.");

        // Cap tokens sensibly for fast local inference.
        int cap = Math.Clamp(maxTokens, 128, deep ? 1500 : 700);
        bool includeTools = tools is { Count: > 0 };
        bool includeSchema = schema != null;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var body = new JsonObject
            {
                ["model"] = model,
                ["messages"] = messages.DeepClone(),
                ["max_tokens"] = cap,
                ["temperature"] = deep ? 0.5 : 0.3,
                ["stream"] = false,
            };
            if (includeTools && tools is { Count: > 0 })
            {
                body["tools"] = tools.DeepClone();
                if (must) body["tool_choice"] = "auto";
            }
            if (includeSchema && schema != null)
            {
                body["response_format"] = new JsonObject
                {
                    ["type"] = "json_object",
                };
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/v1/chat/completions")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            using var resp = await _chatHttp.SendAsync(req, c);
            var raw = await resp.Content.ReadAsStringAsync(c);
            if (resp.IsSuccessStatusCode)
            {
                var doc = Json.Read<JsonElement>(raw);
                Log.Info($"reserve ({backend}/{model}) answered offline (0 cloud quota used)");
                return doc;
            }
            if (attempt == 0 && (int)resp.StatusCode is 400 or 422 && (includeTools || includeSchema))
            {
                // Small local models occasionally reject OpenAI tool/schema fields; retry plain once.
                includeTools = false;
                includeSchema = false;
                continue;
            }
            throw new HttpRequestException($"Reserve ({backend}/{model}) HTTP {(int)resp.StatusCode}: {(raw.Length > 160 ? raw[..160] : raw)}");
        }
        throw new InvalidOperationException($"Reserve ({backend}/{model}) could not answer.");
    }

    public void Dispose()
    {
        _probeHttp.Dispose();
        _chatHttp.Dispose();
    }
}
