using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jarvis.Core;

namespace Jarvis.Service;

public sealed record FaceHit(string Name, double Confidence);
public sealed record CameraSnap(bool Ok, byte[]? Jpeg, FaceHit[] Faces, string Error = "");

/// <summary>
/// Real local webcam vision, live video feed, and offline face recognition backed by <c>scripts/camera_vision.py</c>
/// (OpenCV + NumPy). Privacy invariant: camera activates ONLY on explicit owner request, turns off completely on
/// stop/exit, and face embeddings stay strictly local inside <c>data/faces/</c>.
/// </summary>
public sealed partial class CameraVision : IDisposable
{
    readonly Kernel k;
    readonly Lock _gate = new();
    Process? _live;
    CancellationTokenSource? _liveCts;
    byte[]? _latestJpeg;
    FaceHit[] _latestFaces = [];
    double _latestMotion;
    bool _streamToVoice;

    [GeneratedRegex(@"[^\p{L}\p{N}-]+")]
    private static partial Regex NonSlug();

    public string FacesDir => Path.Combine(k.DataDir, "faces");
    public bool Running { get { lock (_gate) return _live is { HasExited: false }; } }
    public bool StreamingToVoice { get { lock (_gate) return _live is { HasExited: false } && _streamToVoice; } }
    public FaceHit[] LatestFaces { get { lock (_gate) return _latestFaces; } }
    public double LatestMotion { get { lock (_gate) return _latestMotion; } }

    public CameraVision(Kernel kernel)
    {
        k = kernel;
        Directory.CreateDirectory(FacesDir);
    }

    static string SlugOf(string name)
    {
        var s = NonSlug().Replace((name ?? "").Trim().ToLowerInvariant(), "-").Trim('-');
        return s.Length == 0 ? "person" : s.Length > 48 ? s[..48].Trim('-') : s;
    }

    static string? FindScript()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "scripts", "camera_vision.py"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "scripts", "camera_vision.py")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "scripts", "camera_vision.py")),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    static string PythonExe() => "python";

    public string StartLive(bool showWindow = true, bool streamToVoice = true, int camera = 0)
    {
        lock (_gate)
        {
            if (_live is { HasExited: false } && _streamToVoice == streamToVoice)
                return "Live camera vision is already running.";
        }
        var script = FindScript();
        if (script == null) return "NOT DONE. scripts/camera_vision.py was not found next to JARVIS.";

        Stop();
        Directory.CreateDirectory(FacesDir);
        var cts = new CancellationTokenSource();
        var psi = new ProcessStartInfo(PythonExe())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("live");
        psi.ArgumentList.Add("--faces-dir");
        psi.ArgumentList.Add(FacesDir);
        psi.ArgumentList.Add("--camera");
        psi.ArgumentList.Add(camera.ToString());
        psi.ArgumentList.Add("--interval");
        psi.ArgumentList.Add("1.2");
        if (showWindow) psi.ArgumentList.Add("--window");

        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start camera helper.");
        }
        catch (Exception e)
        {
            cts.Dispose();
            return $"NOT DONE. Could not start Python/OpenCV camera vision: {e.Message}";
        }

        lock (_gate) { _live = proc; _liveCts = cts; _streamToVoice = streamToVoice; }
        _ = Task.Run(() => ReadLiveLoopAsync(proc, cts.Token));
        Log.Info($"camera live started (window={showWindow}, streamToVoice={streamToVoice})");
        return $"Live camera vision started{(showWindow ? " with preview window" : "")}{(streamToVoice ? " and streaming into voice vision" : "")}. Say 'stop camera' or call camera_stop to turn it off.";
    }

    async Task ReadLiveLoopAsync(Process proc, CancellationToken c)
    {
        var exitWhy = "stream ended";
        try
        {
            while (!c.IsCancellationRequested && !proc.HasExited)
            {
                var line = await proc.StandardOutput.ReadLineAsync(c);
                if (line == null) break;
                if (!line.TrimStart().StartsWith('{')) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var type = root.Str("type") ?? "";
                    if (type == "closed") { exitWhy = "preview window closed by user"; break; }
                    if (type == "error") { exitWhy = root.Str("error") ?? "camera error"; Log.Info("camera live error: " + exitWhy); break; }
                    if (type != "frame") continue;

                    var faces = ParseFaces(root);
                    var motion = root.Num("motion") ?? 0;
                    var b64 = root.Str("jpeg");
                    byte[]? jpg = !string.IsNullOrEmpty(b64) ? Convert.FromBase64String(b64) : null;
                    bool shouldPush;
                    lock (_gate)
                    {
                        _latestFaces = faces;
                        _latestMotion = motion;
                        if (jpg != null) _latestJpeg = jpg;
                        shouldPush = _streamToVoice && jpg != null;
                    }
                    if (shouldPush && k.Voice is Jarvis.Voice.Conversation conv)
                        _ = conv.PushFrame(jpg!, 2000);
                    if (faces.Length > 0)
                        k.Events.Publish("camera.faces", new { faces, motion });
                }
                catch (JsonException) { }
            }
        }
        catch (OperationCanceledException) { exitWhy = "stopped by request"; }
        catch (Exception e) { exitWhy = e.Message; Log.Info("camera loop ended: " + e.Message); }
        finally
        {
            lock (_gate)
            {
                if (_live == proc) { _live = null; _streamToVoice = false; }
            }
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
            proc.Dispose();
            Log.Info($"camera live stopped ({exitWhy})");
        }
    }

    public string Stop()
    {
        Process? p; CancellationTokenSource? cts;
        lock (_gate)
        {
            p = _live; cts = _liveCts;
            _live = null; _liveCts = null; _streamToVoice = false;
        }
        try { cts?.Cancel(); } catch { }
        try { if (p is { HasExited: false }) { p.Kill(true); p.WaitForExit(1500); } } catch { }
        p?.Dispose();
        cts?.Dispose();
        return "Camera stopped and released.";
    }

    public async Task<CameraSnap> SnapshotAsync(int camera = 0, CancellationToken c = default)
    {
        // Reuse fresh frame if live stream is already running!
        lock (_gate)
        {
            if (_live is { HasExited: false } && _latestJpeg is { Length: > 0 } cached)
                return new(true, cached, _latestFaces);
        }

        var script = FindScript();
        if (script == null) return new(false, null, [], "scripts/camera_vision.py not found.");

        Directory.CreateDirectory(FacesDir);
        var psi = new ProcessStartInfo(PythonExe())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("snapshot");
        psi.ArgumentList.Add("--faces-dir");
        psi.ArgumentList.Add(FacesDir);
        psi.ArgumentList.Add("--camera");
        psi.ArgumentList.Add(camera.ToString());

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start camera snapshot.");
        var stdout = await proc.StandardOutput.ReadToEndAsync(c);
        var stderr = await proc.StandardError.ReadToEndAsync(c);
        await proc.WaitForExitAsync(c);
        if (string.IsNullOrWhiteSpace(stdout))
            return new(false, null, [], string.IsNullOrWhiteSpace(stderr) ? "Camera returned no output." : stderr.Trim());

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        if (root.Bool("ok") != true)
            return new(false, null, [], root.Str("error") ?? "Camera snapshot failed.");
        var b64 = root.Str("jpeg") ?? "";
        return new(true, b64.Length > 0 ? Convert.FromBase64String(b64) : null, ParseFaces(root));
    }

    public async Task<string> LookAndDescribeAsync(string question, int camera = 0, CancellationToken c = default)
    {
        var snap = await SnapshotAsync(camera, c);
        if (!snap.Ok || snap.Jpeg == null) return $"NOT DONE. Camera error: {snap.Error}";
        var faceText = snap.Faces.Length == 0
            ? "No registered or detected faces in frame."
            : "Detected faces (local offline recognition): " + string.Join(", ", snap.Faces.Select(f => $"{f.Name} ({f.Confidence:0.00})"));

        if (!k.Cloud.Available) return $"Captured webcam frame. {faceText}";

        var langRule = k.Learner.LanguageRule();
        var sys = $"You are JARVIS looking through the owner's real webcam. Describe honestly and concisely ONLY what you visibly see. Never invent actions or dangers. {langRule}";
        var content = new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = $"{(string.IsNullOrWhiteSpace(question) ? "Describe what is visible in the camera right now." : question)}\n{faceText}" },
            new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(snap.Jpeg) } });
        var msgs = new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = sys },
            new JsonObject { ["role"] = "user", ["content"] = content });
        var resp = await k.Cloud.Chat(msgs, null, deep: false, maxTokens: 350, schema: null, c: c);
        var desc = resp.GetProperty("choices")[0].GetProperty("message").Str("content")?.Trim() ?? "";
        return $"{faceText}\nVisual analysis: {desc}";
    }

    public async Task<string> RegisterFaceAsync(string name, int camera = 0, CancellationToken c = default)
    {
        name = (name ?? "").Trim();
        if (name.Length < 2) return "NOT DONE. Please provide a person's name (at least 2 characters).";
        var script = FindScript();
        if (script == null) return "NOT DONE. scripts/camera_vision.py not found.";

        bool wasLive = Running;
        if (wasLive) Stop();
        Directory.CreateDirectory(FacesDir);

        var psi = new ProcessStartInfo(PythonExe())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("register");
        psi.ArgumentList.Add("--faces-dir");
        psi.ArgumentList.Add(FacesDir);
        psi.ArgumentList.Add("--name");
        psi.ArgumentList.Add(name);
        psi.ArgumentList.Add("--camera");
        psi.ArgumentList.Add(camera.ToString());

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start face enrollment.");
        var stdout = await proc.StandardOutput.ReadToEndAsync(c);
        await proc.WaitForExitAsync(c);
        if (string.IsNullOrWhiteSpace(stdout)) return "NOT DONE. Face enrollment produced no output.";
        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        if (root.Bool("ok") != true) return "NOT DONE. " + (root.Str("error") ?? "Could not enroll face.");
        return $"Enrolled face for “{root.Str("name")}” locally ({root.Num("samples")} samples). Stored only on this PC in {FacesDir}.";
    }

    public string[] ListFaces()
    {
        if (!Directory.Exists(FacesDir)) return [];
        return Directory.EnumerateFiles(FacesDir, "*.npz")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .OrderBy(x => x)
            .ToArray();
    }

    public bool ForgetFace(string name)
    {
        var path = Path.Combine(FacesDir, SlugOf(name) + ".npz");
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    static FaceHit[] ParseFaces(JsonElement root)
    {
        if (!root.TryGetProperty("faces", out var arr) || arr.ValueKind != JsonValueKind.Array) return [];
        return arr.EnumerateArray()
            .Select(f => new FaceHit(f.Str("name") ?? "Unknown", f.Num("confidence") ?? 0))
            .ToArray();
    }

    public void Dispose() => Stop();
}
