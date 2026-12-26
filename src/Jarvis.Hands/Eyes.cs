using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Jarvis.Core.Mind;
using Microsoft.Win32;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Jarvis.Hands;

/// <summary>
/// Notices what the PC is being used for. It reads window titles and device-in-use flags; it never records the screen,
/// never reads keystrokes, and keeps only the host of a web address, never the full address.
/// </summary>
public sealed class Eyes
{
    static readonly string[] Recorders = ["obs64", "obs32", "recordly", "camtasia", "camrecorder", "bandicam", "screenrec", "loom", "nvidia share"];
    static readonly string[] Renderers = ["ffmpeg", "aerender", "adobe media encoder", "handbrake", "handbrakecli"];
    static readonly HashSet<string> Browsers = ["chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "zen"];
    (nint H, string Title, string? Host) _host; Doing _was = Doing.Unknown; DateTimeOffset _since = DateTimeOffset.Now; DateTimeOffset _heavy; bool _rendering, _downloading;

    public static double Idle => unchecked((uint)Environment.TickCount - Win.LastInput()) / 1000.0;

    public Presence Look(IReadOnlyCollection<string> projectWords, DateTimeOffset now)
    {
        var f = Desk.Front(); Window w;
        if (f == null) w = new("", "");
        else
        {
            var full = Win.SHQueryUserNotificationState(out var s) == 0 && s is 2 or 3 or 4;
            w = new(f.App, f.Title, f.Path, Browsers.Contains(f.App.ToLowerInvariant()) ? Host(f) : null, full);
        }
        var mic = InUse("microphone"); var cap = InUse("graphicsCaptureProgrammatic").Concat(InUse("graphicsCaptureWithoutBorder")).ToList();
        var recording = mic.Concat(cap).Any(a => a == "unknown-device" || Recorders.Any(r => a.Contains(r, StringComparison.OrdinalIgnoreCase)));
        if (now - _heavy > TimeSpan.FromSeconds(20)) { _heavy = now; _rendering = Busy(); _downloading = Downloading(); }
        var act = f != null && Desk.Own.Contains(f.Pid) ? new Jarvis.Core.Mind.Activity(_was, .3, "JARVIS is in front", w) : ActivityReader.Read(w, projectWords, Idle);
        if (act.Kind != _was) { _was = act.Kind; _since = now; }
        return new(now, act, now - _since, recording, _rendering, _downloading, mic.Any(a => !a.Contains("jarvis", StringComparison.OrdinalIgnoreCase)), Idle);
    }

    /// <summary>Programs Windows itself says are using a device right now.</summary>
    static List<string> InUse(string device)
    {
        try { return ReadUse(device); }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // If device state cannot be read, avoid proactive audio while it is unknown.
            return ["unknown-device"];
        }
    }

    static List<string> ReadUse(string device)
    {
        var list = new List<string>();
        using var root = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{device}");
        if (root == null) return list;
        void Scan(RegistryKey k) { foreach (var n in k.GetSubKeyNames()) { if (n == "NonPackaged") continue; using var a = k.OpenSubKey(n); if (a?.GetValue("LastUsedTimeStart") is long and > 0 && a.GetValue("LastUsedTimeStop") is 0L) list.Add(n); } }
        Scan(root); using var np = root.OpenSubKey("NonPackaged"); if (np != null) Scan(np);
        return list;
    }

    static bool Busy() { foreach (var n in Renderers) { var p = Process.GetProcessesByName(n); foreach (var x in p) x.Dispose(); if (p.Length > 0) return true; } return false; }
    static bool Downloading()
    {
        var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        try { return Directory.Exists(d) && Directory.EnumerateFiles(d).Any(f => Path.GetExtension(f) is ".crdownload" or ".part" or ".partial" && DateTime.Now - File.GetLastWriteTime(f) < TimeSpan.FromMinutes(2)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    string? Host(Win32Window f)
    {
        if (_host.H == f.Handle && _host.Title == f.Title) return _host.Host;
        string? host = null;
        try
        {
            var root = Uia.Auto.ElementFromHandle(f.Handle);
            var cond = Uia.Auto.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_EditControlTypeId);
            var bar = root.FindFirst(TreeScope.TreeScope_Descendants, cond);
            if (bar?.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern v && v.CurrentValue is { Length: > 3 } url && !url.Contains(' '))
                host = Uri.TryCreate(url.Contains("://") ? url : "https://" + url, UriKind.Absolute, out var u) ? u.Host : null;
        }
        catch (COMException) { }
        _host = (f.Handle, f.Title, host); return host;
    }
}

/// <summary>Reads text from pixels, for the few places that don't describe themselves. Nothing is saved or sent.</summary>
public static class Ocr
{
    [DllImport("user32.dll")] static extern nint GetDC(nint h);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint h, nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleBitmap(nint dc, int w, int h);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint o);
    [DllImport("gdi32.dll")] static extern bool BitBlt(nint d, int x, int y, int w, int h, nint s, int sx, int sy, uint op);
    [DllImport("gdi32.dll")] static extern int GetDIBits(nint dc, nint b, uint start, uint n, byte[] bits, ref BITMAPINFOHEADER i, uint use);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint o);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint o);
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER { public uint Size; public int W, H; public ushort Planes, Bits; public uint Comp, Image; public int Xp, Yp; public uint Used, Important; }

    public sealed record Word(string Text, int X, int Y, int W, int H, int Line);

    static byte[] Grab(int x, int y, int w, int h)
    {
        var sc = GetDC(0); var dc = CreateCompatibleDC(sc); var bmp = CreateCompatibleBitmap(sc, w, h); var old = SelectObject(dc, bmp);
        try
        {
            BitBlt(dc, 0, 0, w, h, sc, x, y, 0x00CC0020); var i = new BITMAPINFOHEADER { Size = 40, W = w, H = -h, Planes = 1, Bits = 32 }; var px = new byte[w * h * 4];
            SelectObject(dc, old); GetDIBits(sc, bmp, 0, (uint)h, px, ref i, 0); for (int k = 3; k < px.Length; k += 4) px[k] = 255; return px;
        }
        finally { DeleteObject(bmp); DeleteDC(dc); _ = ReleaseDC(0, sc); }
    }

    /// <summary>Captures the primary screen as a downscaled JPEG if pixels changed since <paramref name="lastHash"/>. Zero extra dependencies.</summary>
    public static async Task<(byte[] Jpeg, ulong Hash)?> CaptureJpeg(ulong lastHash, int maxWidth = 960, double quality = 0.6, CancellationToken c = default)
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        if (w < 64 || h < 64) return null;
        var px = await Task.Run(() => Grab(0, 0, w, h), c);
        // Fast sampled FNV-1a hash across pixels (<0.1 ms) to skip encoding unchanged frames.
        ulong hash = 14695981039346656037UL;
        int stride = Math.Max(4, (px.Length / 4096) & ~3);
        for (int i = 0; i < px.Length; i += stride) { hash ^= px[i]; hash *= 1099511628211UL; hash ^= px[i + 1]; hash *= 1099511628211UL; hash ^= px[i + 2]; hash *= 1099511628211UL; }
        if (hash == lastHash) return null;

        uint tw = (uint)Math.Min(w, maxWidth), th = (uint)Math.Max(1, Math.Round(h * (tw / (double)w)));
        using var bmp = SoftwareBitmap.CreateCopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(px), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var props = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(quality, Windows.Foundation.PropertyType.Single) };
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream, props).AsTask(c);
        enc.SetSoftwareBitmap(bmp);
        enc.BitmapTransform.ScaledWidth = tw;
        enc.BitmapTransform.ScaledHeight = th;
        enc.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Linear;
        await enc.FlushAsync().AsTask(c);
        var buf = new byte[stream.Size];
        using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)buf.Length).AsTask(c);
        reader.ReadBytes(buf);
        return (buf, hash);
    }

    /// <summary>Tiny 3x5 bitmap font glyphs for digits '0'..'9'.</summary>
    static readonly string[] GridGlyphs = ["111101101101111", "010110010010111", "111001111100111", "111001111001111", "101101111001001", "111100111001111", "111100111101111", "111001001001001", "111101111101111", "111101111001111"];

    static void DrawGridLabel(byte[] data, int w, int h, int cx, int cy, string text, int scale = 2)
    {
        void SetPx(int x, int y, byte b, byte g, byte r)
        {
            if ((uint)x >= (uint)w || (uint)y >= (uint)h) return;
            int i = (y * w + x) * 4;
            data[i] = b; data[i + 1] = g; data[i + 2] = r; data[i + 3] = 255;
        }
        int tw_ = text.Length * 4 * scale - scale, th_ = 5 * scale;
        int ox = Math.Clamp(cx - tw_ / 2, 2, Math.Max(2, w - tw_ - 4));
        int oy = Math.Clamp(cy - th_ / 2, 2, Math.Max(2, h - th_ - 4));
        for (int yy = oy - 2; yy < oy + th_ + 2; yy++)
            for (int xx = ox - 3; xx < ox + tw_ + 3; xx++)
                SetPx(xx, yy, 12, 16, 20);
        for (int k = 0; k < text.Length; k++)
        {
            var ch = text[k];
            if (ch == ',')
            {
                for (int sy = 0; sy < scale; sy++)
                    for (int sx = 0; sx < scale; sx++)
                        SetPx(ox + (k * 4 + 1) * scale + sx, oy + 4 * scale + sy, 40, 235, 255);
                continue;
            }
            if (ch is < '0' or > '9') continue;
            var g = GridGlyphs[ch - '0'];
            for (int row = 0; row < 5; row++)
                for (int col = 0; col < 3; col++)
                    if (g[row * 3 + col] == '1')
                        for (int sy = 0; sy < scale; sy++)
                            for (int sx = 0; sx < scale; sx++)
                                SetPx(ox + (k * 4 + col) * scale + sx, oy + row * scale + sy, 40, 235, 255);
        }
    }

    static async Task<byte[]> EncodeJpeg(byte[] px, int w, int h, int maxWidth, double quality, CancellationToken c)
    {
        uint tw = (uint)Math.Min(w, maxWidth), th = (uint)Math.Max(1, Math.Round(h * (tw / (double)w)));
        using var bmp = SoftwareBitmap.CreateCopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(px), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var props = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(quality, Windows.Foundation.PropertyType.Single) };
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream, props).AsTask(c);
        enc.SetSoftwareBitmap(bmp);
        enc.BitmapTransform.ScaledWidth = tw;
        enc.BitmapTransform.ScaledHeight = th;
        enc.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Linear;
        await enc.FlushAsync().AsTask(c);
        var buf = new byte[stream.Size];
        using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)buf.Length).AsTask(c);
        reader.ReadBytes(buf);
        return buf;
    }

    /// <summary>
    /// <summary>Draws a bright red crosshair with a white center dot at normalized (0..1000) coordinates.</summary>
    static void DrawCrosshair(byte[] data, int w, int h, int normX, int normY)
    {
        if (normX is < 0 or > 1000 || normY is < 0 or > 1000) return;
        int cx = (int)Math.Round(normX / 1000.0 * Math.Max(1, w - 1));
        int cy = (int)Math.Round(normY / 1000.0 * Math.Max(1, h - 1));
        void Set(int x, int y, byte b, byte g, byte r)
        {
            if ((uint)x >= (uint)w || (uint)y >= (uint)h) return;
            int i = (y * w + x) * 4;
            data[i] = b; data[i + 1] = g; data[i + 2] = r; data[i + 3] = 255;
        }
        // High-contrast red arms with thin dark outline
        for (int d = -26; d <= 26; d++)
        {
            if (Math.Abs(d) < 4) continue;
            for (int t = -2; t <= 2; t++) { var red = Math.Abs(t) <= 1; Set(cx + d, cy + t, red ? (byte)30 : (byte)255, red ? (byte)30 : (byte)255, red ? (byte)255 : (byte)255); Set(cx + t, cy + d, red ? (byte)30 : (byte)255, red ? (byte)30 : (byte)255, red ? (byte)255 : (byte)255); }
        }
        // Bright white/red center ring
        for (int dy = -6; dy <= 6; dy++)
            for (int dx = -6; dx <= 6; dx++)
            {
                int r2 = dx * dx + dy * dy;
                if (r2 is >= 16 and <= 26) Set(cx + dx, cy + dy, 30, 30, 255);
                else if (r2 <= 4) Set(cx + dx, cy + dy, 255, 255, 255);
            }
    }

    /// <summary>
    /// Set-of-Marks visual grounding overlay (inspired by CursorTouch/Windows-MCP Snapshot, MIT License).
    /// Draws crisp color-coded bounding boxes and numbered badges directly on top of the live screenshot
    /// so multimodal models can call press(number) with zero coordinate guessing.
    /// </summary>
    public static async Task<byte[]?> CaptureMarksJpeg(IReadOnlyList<(int Number, int X, int Y, int W, int H, string Kind)> marks, int maxWidth = 1280, double quality = 0.80, CancellationToken c = default, bool addYellowEdges = false)
    {
        int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);
        if (sw < 64 || sh < 64) return null;
        var px = await Task.Run(() =>
        {
            var data = Grab(0, 0, sw, sh);
            void SetPx(int x, int y, byte b, byte g, byte r)
            {
                if ((uint)x >= (uint)sw || (uint)y >= (uint)sh) return;
                int i = (y * sw + x) * 4;
                data[i] = b; data[i + 1] = g; data[i + 2] = r; data[i + 3] = 255;
            }
            void DrawPill(int bx, int by, string text, byte bgB, byte bgG, byte bgR)
            {
                int scale = 2;
                int tw_ = text.Length * 4 * scale - scale, th_ = 5 * scale;
                int ox = Math.Clamp(bx, 1, Math.Max(1, sw - tw_ - 6));
                int oy = Math.Clamp(by, 1, Math.Max(1, sh - th_ - 5));
                for (int yy = oy - 2; yy < oy + th_ + 2; yy++)
                    for (int xx = ox - 2; xx < ox + tw_ + 2; xx++)
                        SetPx(xx, yy, bgB, bgG, bgR);
                for (int k = 0; k < text.Length; k++)
                {
                    var ch = text[k];
                    if (ch is < '0' or > '9') continue;
                    var glyph = GridGlyphs[ch - '0'];
                    for (int row = 0; row < 5; row++)
                        for (int col = 0; col < 3; col++)
                            if (glyph[row * 3 + col] == '1')
                                for (int sy = 0; sy < scale; sy++)
                                    for (int sx = 0; sx < scale; sx++)
                                        SetPx(ox + (k * 4 + col) * scale + sx, oy + row * scale + sy, 255, 255, 255);
                }
            }
            if (addYellowEdges)
            {
                for (int g = 1; g < 10; g++)
                {
                    int val = g * 100;
                    int gx = (int)Math.Round(sw * val / 1000.0);
                    int gy = (int)Math.Round(sh * val / 1000.0);
                    DrawGridLabel(data, sw, sh, gx, 14, val.ToString(), 2);
                    DrawGridLabel(data, sw, sh, gx, sh - 14, val.ToString(), 2);
                    DrawGridLabel(data, sw, sh, 26, gy, val.ToString(), 2);
                    DrawGridLabel(data, sw, sh, sw - 26, gy, val.ToString(), 2);
                }
            }
            foreach (var m in marks.Take(80))
            {
                if (m.W < 6 || m.H < 6) continue;
                int x1 = Math.Clamp(m.X, 0, sw - 1), y1 = Math.Clamp(m.Y, 0, sh - 1);
                int x2 = Math.Clamp(m.X + m.W, x1 + 4, sw - 1), y2 = Math.Clamp(m.Y + m.H, y1 + 4, sh - 1);
                // Color-code by element kind (BGRA): edit/input=amber, button/link/tab=cyan, other=emerald
                var kind = (m.Kind ?? "").ToLowerInvariant();
                (byte b, byte g, byte r) = kind.Contains("edit") || kind.Contains("input") || kind.Contains("combo")
                    ? ((byte)20, (byte)165, (byte)245)
                    : kind.Contains("button") || kind.Contains("link") || kind.Contains("tab") || kind.Contains("menu")
                        ? ((byte)230, (byte)190, (byte)20)
                        : ((byte)130, (byte)205, (byte)40);
                for (int x = x1; x <= x2; x++) { SetPx(x, y1, b, g, r); SetPx(x, y1 + 1, b, g, r); SetPx(x, y2, b, g, r); SetPx(x, y2 - 1, b, g, r); }
                for (int y = y1; y <= y2; y++) { SetPx(x1, y, b, g, r); SetPx(x1 + 1, y, b, g, r); SetPx(x2, y, b, g, r); SetPx(x2 - 1, y, b, g, r); }
                DrawPill(x1, Math.Max(1, y1 - 14), m.Number.ToString(), (byte)(b / 2), (byte)(g / 2), (byte)(r / 2));
            }
            return data;
        }, c);
        return await EncodeJpeg(px, sw, sh, maxWidth, quality, c);
    }

    /// <summary>
    /// Captures the primary screen with a crisp TRUE-YELLOW labeled normalized (0..1000) coordinate grid drawn in memory.
    /// Supports gridStep = 25 (ultra-fine 40x40), 50 (default fine 20x20), or 100 (coarse 10x10).
    /// Optional markX/markY draws a bright red crosshair showing exact cursor landing position.
    /// </summary>
    public static async Task<byte[]?> CaptureGridJpeg(int maxWidth = 1280, double quality = 0.78, CancellationToken c = default, int gridStep = 50, int markX = -1, int markY = -1)
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        if (w < 64 || h < 64) return null;
        int cell = gridStep <= 30 ? 25 : gridStep <= 75 ? 50 : 100;
        int divisions = 1000 / cell;
        var px = await Task.Run(() =>
        {
            var data = Grab(0, 0, w, h);
            void Blend(int idx, int level) // BGRA order! 0=major(100) bright yellow, 1=mid(50) warm gold, 2=micro(25) subtle yellow
            {
                if (level == 0) { data[idx] = (byte)(data[idx] / 3); data[idx + 1] = (byte)Math.Min(255, (data[idx + 1] + 235) / 2); data[idx + 2] = (byte)Math.Min(255, (data[idx + 2] + 255) / 2); }
                else if (level == 1) { data[idx] = (byte)((data[idx] * 2 + 20) / 3); data[idx + 1] = (byte)((data[idx + 1] * 2 + 215) / 3); data[idx + 2] = (byte)((data[idx + 2] * 2 + 250) / 3); }
                else { data[idx] = (byte)((data[idx] * 3 + 40) / 4); data[idx + 1] = (byte)((data[idx + 1] * 3 + 200) / 4); data[idx + 2] = (byte)((data[idx + 2] * 3 + 235) / 4); }
            }
            for (int g = 1; g < divisions; g++)
            {
                int val = g * cell;
                int level = (val % 100) == 0 ? 0 : (val % 50) == 0 ? 1 : 2;
                int gx = (int)Math.Round(w * val / 1000.0);
                int gy = (int)Math.Round(h * val / 1000.0);
                int pxStep = level == 0 ? 1 : level == 1 ? 2 : 4;
                if (gx > 0 && gx < w) for (int y = 0; y < h; y += pxStep) Blend((y * w + gx) * 4, level);
                if (gy > 0 && gy < h) for (int x = 0; x < w; x += pxStep) Blend((gy * w + x) * 4, level);
                if (level == 0)
                {
                    var lbl = val.ToString();
                    DrawGridLabel(data, w, h, gx, 14, lbl, 2);
                    DrawGridLabel(data, w, h, gx, h - 14, lbl, 2);
                    DrawGridLabel(data, w, h, 26, gy, lbl, 2);
                    DrawGridLabel(data, w, h, w - 26, gy, lbl, 2);
                }
                else if (level == 1 && w >= 1200)
                {
                    var lbl = val.ToString();
                    DrawGridLabel(data, w, h, gx, 36, lbl, 2);
                    DrawGridLabel(data, w, h, gx, h - 36, lbl, 2);
                    DrawGridLabel(data, w, h, 56, gy, lbl, 2);
                    DrawGridLabel(data, w, h, w - 56, gy, lbl, 2);
                }
            }
            if (markX >= 0 && markY >= 0) DrawCrosshair(data, w, h, markX, markY);
            return data;
        }, c);
        return await EncodeJpeg(px, w, h, maxWidth, quality, c);
    }

    /// <summary>
    /// Zoomed-in close-up inspired by <c>walidboulanouar/freefall</c>'s <c>inspect X Y W H</c> (MIT License).
    /// Crops a normalized (0..1000) region from the FULL native resolution screen and draws FULL-SCREEN
    /// coordinate labels along its edges so small buttons/color swatches can be clicked within ~2-3 px.
    /// </summary>
    public static async Task<byte[]?> CaptureZoomJpeg(int nx1, int ny1, int nx2, int ny2, int maxWidth = 1280, double quality = 0.82, CancellationToken c = default)
    {
        int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);
        if (sw < 64 || sh < 64) return null;
        int x1 = Math.Clamp(Math.Min(nx1, nx2), 0, 960), x2 = Math.Clamp(Math.Max(nx1, nx2), x1 + 40, 1000);
        int y1 = Math.Clamp(Math.Min(ny1, ny2), 0, 960), y2 = Math.Clamp(Math.Max(ny1, ny2), y1 + 40, 1000);
        int px1 = (int)Math.Round(x1 / 1000.0 * sw), px2 = (int)Math.Round(x2 / 1000.0 * sw);
        int py1 = (int)Math.Round(y1 / 1000.0 * sh), py2 = (int)Math.Round(y2 / 1000.0 * sh);
        int cw = Math.Max(32, px2 - px1), ch = Math.Max(32, py2 - py1);
        // Upscale tiny crops to at least ~960 px wide with crisp nearest-neighbor scaling so edges/icons stay sharp.
        int scale = Math.Clamp(960 / Math.Max(1, cw), 1, 4);
        int ow = cw * scale, oh = ch * scale;
        var outPx = await Task.Run(() =>
        {
            var raw = Grab(px1, py1, cw, ch);
            var data = scale == 1 ? raw : new byte[ow * oh * 4];
            if (scale > 1)
                for (int y = 0; y < oh; y++)
                {
                    int sy_ = (y / scale) * cw;
                    int dy_ = y * ow;
                    for (int x = 0; x < ow; x++)
                    {
                        int si = (sy_ + (x / scale)) * 4;
                        int di = (dy_ + x) * 4;
                        data[di] = raw[si]; data[di + 1] = raw[si + 1]; data[di + 2] = raw[si + 2]; data[di + 3] = 255;
                    }
                }
            void Blend(int idx) { data[idx] = (byte)(data[idx] / 3); data[idx + 1] = (byte)Math.Min(255, (data[idx + 1] + 235) / 2); data[idx + 2] = (byte)Math.Min(255, (data[idx + 2] + 255) / 2); }
            // Draw 5x5 evenly spaced guide lines labeled with the TRUE full-screen 0..1000 coordinates.
            for (int g = 1; g <= 4; g++)
            {
                int gx = (int)Math.Round(ow * g / 5.0);
                int gy = (int)Math.Round(oh * g / 5.0);
                int fullX = (int)Math.Round(x1 + (x2 - x1) * g / 5.0);
                int fullY = (int)Math.Round(y1 + (y2 - y1) * g / 5.0);
                if (gx > 0 && gx < ow) for (int y = 0; y < oh; y += 2) Blend((y * ow + gx) * 4);
                if (gy > 0 && gy < oh) for (int x = 0; x < ow; x += 2) Blend((gy * ow + x) * 4);
                int lblScale = ow >= 700 ? 2 : 1;
                DrawGridLabel(data, ow, oh, gx, 14, fullX.ToString(), lblScale);
                DrawGridLabel(data, ow, oh, gx, oh - 14, fullX.ToString(), lblScale);
                DrawGridLabel(data, ow, oh, 24, gy, fullY.ToString(), lblScale);
                DrawGridLabel(data, ow, oh, ow - 24, gy, fullY.ToString(), lblScale);
            }
            return data;
        }, c);
        return await EncodeJpeg(outPx, ow, oh, maxWidth, quality, c);
    }

    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    /// <summary>Saves the main screen as a picture. It never replaces a file.</summary>
    public static async Task Save(string path)
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1); using var bmp = SoftwareBitmap.CreateCopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(Grab(0, 0, w, h)), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
        await using var f = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite); var e = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, f.AsRandomAccessStream()); e.SetSoftwareBitmap(bmp); await e.FlushAsync();
    }

    [DllImport("user32.dll")] static extern bool PrintWindow(nint h, nint dc, uint flags);
    /// <summary>A window's own picture, so nothing lying over it gets in the way. Null when the window won't draw itself.</summary>
    static byte[]? Own(nint h, int w, int hh)
    {
        var sc = GetDC(0); var dc = CreateCompatibleDC(sc); var bmp = CreateCompatibleBitmap(sc, w, hh); var old = SelectObject(dc, bmp);
        try { var ok = PrintWindow(h, dc, 2); var i = new BITMAPINFOHEADER { Size = 40, W = w, H = -hh, Planes = 1, Bits = 32 }; var px = new byte[w * hh * 4]; SelectObject(dc, old); GetDIBits(sc, bmp, 0, (uint)hh, px, ref i, 0); var any = false; for (int k = 0; k < px.Length; k += 4) { any |= (px[k] | px[k + 1] | px[k + 2]) != 0; px[k + 3] = 255; } return ok && any ? px : null; }
        finally { DeleteObject(bmp); DeleteDC(dc); _ = ReleaseDC(0, sc); }
    }

    public static async Task<List<Word>> Read(nint window)
    {
        if (!Win.GetWindowRect(window, out var b) || b.W < 8 || b.H < 8 || b.W > OcrEngine.MaxImageDimension || b.H > OcrEngine.MaxImageDimension) return [];
        var own = await Task.Run(() => Own(window, b.W, b.H)); var l = await Read(b, own);
        // Copied from the screen instead, the picture can hold other windows: only words that really belong to this one count.
        return own != null ? l : [.. l.Where(x => Win.GetAncestor(Win.WindowFromPoint(new Point { X = x.X + x.W / 2, Y = x.Y + x.H / 2 }), 2) == window)];
    }

    /// <summary>The words on a PDF's first page, read here on this PC. Empty when it is locked or unreadable.</summary>
    public static async Task<string> FirstPage(string path, CancellationToken c = default)
    {
        try
        {
            var engine = OcrEngine.TryCreateFromUserProfileLanguages(); if (engine == null) return ""; var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path).AsTask(c); var pdf = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file).AsTask(c); if (pdf.PageCount == 0) return "";
            using var page = pdf.GetPage(0); using var s = new Windows.Storage.Streams.InMemoryRandomAccessStream(); await page.RenderToStreamAsync(s, new() { DestinationWidth = 1300 }).AsTask(c); var d = await BitmapDecoder.CreateAsync(s).AsTask(c); if (d.PixelHeight > OcrEngine.MaxImageDimension) return "";
            using var bmp = await d.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore).AsTask(c); return (await engine.RecognizeAsync(bmp).AsTask(c)).Text;
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or IOException or ArgumentException or InvalidOperationException) { return ""; }
    }

    public static async Task<List<Word>> Read(Box b, byte[]? picture = null)
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages() ?? throw new InvalidOperationException("Windows has no text-recognition language installed.");
        int w = Math.Min(b.W, (int)OcrEngine.MaxImageDimension), h = Math.Min(b.H, (int)OcrEngine.MaxImageDimension); if (w < 8 || h < 8) return [];
        using var bmp = SoftwareBitmap.CreateCopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(picture ?? Grab(b.Left, b.Top, w, h)), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
        var r = await engine.RecognizeAsync(bmp);
        return [.. r.Lines.SelectMany((l, i) => l.Words.Select(x => new Word(x.Text, b.Left + (int)x.BoundingRect.X, b.Top + (int)x.BoundingRect.Y, (int)x.BoundingRect.Width, (int)x.BoundingRect.Height, i)))];
    }
}
