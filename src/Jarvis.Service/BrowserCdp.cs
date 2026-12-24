using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core;

namespace Jarvis.Service;

/// <summary>
/// Lightweight Chrome/Edge DevTools Protocol (CDP) client bound strictly to loopback <c>127.0.0.1</c>.
/// Lets JARVIS inspect DOM, navigate, fill fields, and click selectors 10x faster than UIA when the browser
/// is started with <c>--remote-debugging-port=9222</c>.
/// </summary>
public static class BrowserCdp
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    public static async Task<string> Run(string op, int port = 9222, string? url = null, string? selector = null, string? text = null, string? tabId = null, CancellationToken c = default)
    {
        port = Math.Clamp(port, 1024, 65535);
        List<JsonElement> tabs;
        try
        {
            var raw = await Http.GetStringAsync($"http://127.0.0.1:{port}/json/list", c);
            tabs = [.. Json.Read<JsonElement>(raw).EnumerateArray().Where(t => t.Str("type") == "page")];
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return $"CDP browser port 127.0.0.1:{port} is not open. Start Chrome/Edge with --remote-debugging-port={port} to enable direct DOM control, or use screen_look/press/click_at instead.";
        }

        if (op == "tabs")
        {
            return tabs.Count == 0
                ? "No browser tabs open."
                : Json.Write(tabs.Select(t => new { id = t.Str("id"), title = t.Str("title"), url = t.Str("url") }));
        }

        var tab = tabId != null ? tabs.FirstOrDefault(t => t.Str("id") == tabId) : tabs.FirstOrDefault();
        var wsUrl = tab.ValueKind != JsonValueKind.Undefined ? tab.Str("webSocketDebuggerUrl") : null;
        if (string.IsNullOrEmpty(wsUrl)) return "No controllable browser tab found.";

        switch (op)
        {
            case "navigate":
                if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
                    return "Provide a valid http/https URL.";
                await Eval(wsUrl, "Page.navigate", new { url = u.AbsoluteUri }, c);
                return $"Navigated to {u.AbsoluteUri}.";

            case "read_dom":
                var dom = await Eval(wsUrl, "Runtime.evaluate", new { expression = "document.body ? document.body.innerText.slice(0, 6000) : ''", returnByValue = true }, c);
                return ExtractValue(dom) ?? "";

            case "click_css":
                if (string.IsNullOrWhiteSpace(selector)) return "selector is required.";
                var selClick = JsonSerializer.Serialize(selector);
                var clicked = await Eval(wsUrl, "Runtime.evaluate", new { expression = $"(() => {{ const el = document.querySelector({selClick}); if (!el) return 'NOT_FOUND'; el.click(); return 'CLICKED:' + (el.innerText || el.value || el.tagName).slice(0, 60); }})()", returnByValue = true }, c);
                return ExtractValue(clicked) ?? "NOT_FOUND";

            case "fill_css":
                if (string.IsNullOrWhiteSpace(selector)) return "selector is required.";
                var selFill = JsonSerializer.Serialize(selector);
                var valFill = JsonSerializer.Serialize(text ?? "");
                var filled = await Eval(wsUrl, "Runtime.evaluate", new { expression = $"(() => {{ const el = document.querySelector({selFill}); if (!el) return 'NOT_FOUND'; el.focus(); el.value = {valFill}; el.dispatchEvent(new Event('input', {{ bubbles: true }})); el.dispatchEvent(new Event('change', {{ bubbles: true }})); return 'FILLED'; }})()", returnByValue = true }, c);
                return ExtractValue(filled) ?? "NOT_FOUND";

            default:
                throw new ArgumentException($"Unknown CDP op “{op}”. Use tabs, navigate, read_dom, click_css or fill_css.");
        }
    }

    static string? ExtractValue(JsonElement r) =>
        r.TryGetProperty("result", out var r1) && r1.TryGetProperty("result", out var r2) ? r2.Str("value") : null;

    static async Task<JsonElement> Eval(string wsUrl, string method, object @params, CancellationToken c)
    {
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(wsUrl), c);
        var payload = Json.Write(new { id = 1, method, @params });
        await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, c);

        var buf = new byte[32768];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buf, c);
                if (res.MessageType == WebSocketMessageType.Close) throw new IOException("CDP closed.");
                ms.Write(buf, 0, res.Count);
            } while (!res.EndOfMessage);

            var msg = Json.Read<JsonElement>(Encoding.UTF8.GetString(ms.ToArray()));
            if (msg.Num("id") == 1) return msg;
        }
    }
}
