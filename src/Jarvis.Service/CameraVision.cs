using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jarvis.Core;

namespace Jarvis.Service;

public sealed record FaceHit(string Name, double Confidence, int BoxW = 0, int BoxH = 0);
public sealed record CameraSnap(bool Ok, byte[]? Jpeg, FaceHit[] Faces, string Error = "");
public sealed record CameraWatchState(
    bool Active,
    string Mode,
    string TargetName,
    int CooldownSec,
    int ConfirmFrames,
    bool SaveSnapshot,
    bool SaveKnown,
    string SaveDir,
    double Threshold,
    int BaselineFaces,
    int AlertsSent,
    string? LastAlert,
    string? LastSnapshotPath,
    DateTimeOffset? LastAlertAt);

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
    // Active local watch state (runs 100% locally — keeps alerting even if Gemini Live closes on idle!)
    bool _watching;
    string _watchMode = "any_face"; // any_face | unknown | person | motion
    string _watchTarget = "";
    int _watchCooldownSec = 15;
    int _watchConfirmFrames = 3; // Require 3 consecutive matching frames to eliminate single-frame blur false positives!
    int _matchStreak;
    bool _watchSaveSnapshot = true;
    bool _watchSaveKnown = true;
    int _knownCooldownSec = 60;
    readonly Dictionary<string, DateTimeOffset> _lastKnownSaved = new(StringComparer.OrdinalIgnoreCase);
    string _watchSaveDir = "";
    double _watchMotionThreshold = 0.045;
    int _baselineFaces = -1;
    int _emptyStreak;
    int _watchAlerts;
    string? _lastAlert;
    string? _lastSnapshotPath;
    DateTimeOffset? _lastAlertAt;
    bool _awakeHeld;

    const uint ES_CONTINUOUS = 0x80000000;
    const uint ES_SYSTEM_REQUIRED = 0x00000001;
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint esFlags);

    double ConfiguredThreshold => Math.Clamp(k.Settings.Number("camera.sface_threshold", 0.32), 0.22, 0.55);

    static string ResolveSaveDir(string? dir)
    {
        var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(dir)) return Path.Combine(desk, "JARVIS-Alerts");
        var t = dir.Trim();
        if (string.Equals(t, "desktop", StringComparison.OrdinalIgnoreCase)) return desk;
        if (t.StartsWith("desktop/", StringComparison.OrdinalIgnoreCase) || t.StartsWith("desktop\\", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(desk, t[8..]);
        if (Path.IsPathRooted(t)) return Path.GetFullPath(t);
        return Path.Combine(desk, t);
    }

    void SetKeepAwake(bool on)
    {
        if (on == _awakeHeld) return;
        _awakeHeld = on;
        try { _ = SetThreadExecutionState(on ? (ES_CONTINUOUS | ES_SYSTEM_REQUIRED) : ES_CONTINUOUS); }
        catch { }
    }

    [GeneratedRegex(@"[^\p{L}\p{N}-]+")]
    private static partial Regex NonSlug();

    public string FacesDir => Path.Combine(k.DataDir, "faces");
    public bool Running { get { lock (_gate) return _live is { HasExited: false }; } }
    public bool StreamingToVoice { get { lock (_gate) return _live is { HasExited: false } && _streamToVoice; } }
    public bool Watching { get { lock (_gate) return _watching; } }
    public CameraWatchState WatchState { get { lock (_gate) return new(_watching, _watchMode, _watchTarget, _watchCooldownSec, _watchConfirmFrames, _watchSaveSnapshot, _watchSaveKnown, _watchSaveDir, ConfiguredThreshold, Math.Max(0, _baselineFaces), _watchAlerts, _lastAlert, _lastSnapshotPath, _lastAlertAt); } }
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

        StopCameraProcessOnly();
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
        psi.ArgumentList.Add("--threshold");
        psi.ArgumentList.Add(ConfiguredThreshold.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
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

                    string? alert = CheckWatchFrame(faces, motion, k.Clock.Now, k.Guardian.Halted);
                    if (alert != null)
                        _ = EmitWatchAlertAsync(alert, jpg, faces);
                    else if (jpg != null)
                        MaybeSaveKnownFaces(faces, jpg, k.Clock.Now, k.Guardian.Halted);
                }
                catch (JsonException) { }
            }
        }
        catch (OperationCanceledException) { exitWhy = "stopped by request"; }
        catch (Exception e) { exitWhy = e.Message; Log.Info("camera loop ended: " + e.Message); }
        finally
        {
            bool stoppedWatch = false;
            lock (_gate)
            {
                if (_live == proc)
                {
                    _live = null;
                    _streamToVoice = false;
                    if (_watching && exitWhy != "stopped by request")
                    {
                        _watching = false;
                        stoppedWatch = true;
                    }
                }
            }
            if (stoppedWatch) SetKeepAwake(false);
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
            proc.Dispose();
            Log.Info($"camera live stopped ({exitWhy})");
        }
    }

    /// <summary>Starts persistent local camera watching &amp; alerts (keeps working even after Gemini Live goes idle, pauses Windows idle sleep, and optionally auto-saves alert snapshots to Desktop).</summary>
    public string StartWatch(string mode = "any_face", string targetName = "", int cooldownSec = 15, bool showWindow = true, int camera = 0, int? confirmFrames = null, bool? saveSnapshot = null, string? saveDir = null, double? threshold = null, bool? saveKnown = null)
    {
        mode = (mode ?? "any_face").Trim().ToLowerInvariant() switch
        {
            "unknown" or "stranger" => "unknown",
            "person" or "face" => "person",
            "motion" or "movement" => "motion",
            _ => "any_face",
        };
        targetName = (targetName ?? "").Trim();
        if (mode == "person" && targetName.Length < 2)
            return "NOT DONE. target_name is required for mode='person'.";
        cooldownSec = Math.Clamp(cooldownSec, 5, 300);
        int confirm = Math.Clamp(confirmFrames ?? (int)k.Settings.Number("camera.watch.confirm_frames", 3), 1, 8);
        bool doSave = saveSnapshot ?? k.Settings.Get("camera.watch.save_snapshot", "true") != "false";
        bool doSaveKnown = saveKnown ?? k.Settings.Get("camera.watch.save_known", "true") != "false";
        string dir = ResolveSaveDir(saveDir ?? k.Settings.Get("camera.watch.save_dir", "Desktop/JARVIS-Alerts"));
        if (threshold is { } thr)
            k.Settings.Set("camera.sface_threshold", Math.Clamp(thr, 0.22, 0.55).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), Origin.Owner);

        if (!Running || threshold != null)
        {
            if (Running && threshold != null) StopCameraProcessOnly();
            var startMsg = StartLive(showWindow: showWindow, streamToVoice: true, camera: camera);
            if (startMsg.StartsWith("NOT DONE.", StringComparison.Ordinal)) return startMsg;
        }

        lock (_gate)
        {
            _watching = true;
            _watchMode = mode;
            _watchTarget = targetName;
            _watchCooldownSec = cooldownSec;
            _watchConfirmFrames = confirm;
            _matchStreak = 0;
            _watchSaveSnapshot = doSave;
            _watchSaveKnown = doSaveKnown;
            _lastKnownSaved.Clear();
            _watchSaveDir = dir;
            _baselineFaces = -1;
            _emptyStreak = 0;
            _lastAlertAt = null;
            _lastAlert = null;
        }
        k.Settings.Set("camera.watch.save_snapshot", doSave ? "true" : "false", Origin.Owner);
        k.Settings.Set("camera.watch.save_known", doSaveKnown ? "true" : "false", Origin.Owner);
        k.Settings.Set("camera.watch.save_dir", saveDir ?? k.Settings.Get("camera.watch.save_dir", "Desktop/JARVIS-Alerts"), Origin.Owner);
        k.Settings.Set("camera.watch.confirm_frames", confirm.ToString(), Origin.Owner);
        SetKeepAwake(true);
        Log.Info($"camera watch started (mode={mode}, target='{targetName}', cooldown={cooldownSec}s, confirm={confirm}, saveSnapshot={doSave}, dir='{dir}', thr={ConfiguredThreshold:0.###})");
        var desc = mode switch
        {
            "unknown" => "any unknown/unrecognized person",
            "person" => $"“{targetName}”",
            "motion" => "significant movement",
            _ => "anyone entering the camera frame (beyond the current person count)",
        };
        var snapNote = doSave ? $" Auto-snapshots (including known faces with name: {doSaveKnown}) save to {dir}." : "";
        return $"Camera watch ACTIVE for {desc} (cooldown {cooldownSec}s, confirm {confirm} frames, threshold {ConfiguredThreshold:0.###}).{snapNote} Local HUD + sound + voice alerts stay active even if Live Voice goes to standby, and Windows idle-sleep is paused while watching.";
    }

    /// <summary>Updates active camera watch protocol dynamically (without manual restarts or edits).</summary>
    public string UpdateWatch(string? mode = null, string? targetName = null, int? cooldownSec = null, int? confirmFrames = null, bool? saveSnapshot = null, string? saveDir = null, double? threshold = null, bool? saveKnown = null)
    {
        bool restartNeeded = false;
        lock (_gate)
        {
            if (mode != null)
            {
                _watchMode = mode.Trim().ToLowerInvariant() switch
                {
                    "unknown" or "stranger" => "unknown",
                    "person" or "face" => "person",
                    "motion" or "movement" => "motion",
                    _ => "any_face",
                };
                _matchStreak = 0;
            }
            if (targetName != null) _watchTarget = targetName.Trim();
            if (cooldownSec is { } cd) _watchCooldownSec = Math.Clamp(cd, 5, 300);
            if (confirmFrames is { } cf) { _watchConfirmFrames = Math.Clamp(cf, 1, 8); _matchStreak = 0; }
            if (saveSnapshot is { } ss) _watchSaveSnapshot = ss;
            if (saveKnown is { } sk) _watchSaveKnown = sk;
            if (saveDir != null) _watchSaveDir = ResolveSaveDir(saveDir);
        }
        if (confirmFrames is { } cfw) k.Settings.Set("camera.watch.confirm_frames", Math.Clamp(cfw, 1, 8).ToString(), Origin.Owner);
        if (saveSnapshot is { } ssw) k.Settings.Set("camera.watch.save_snapshot", ssw ? "true" : "false", Origin.Owner);
        if (saveKnown is { } skw) k.Settings.Set("camera.watch.save_known", skw ? "true" : "false", Origin.Owner);
        if (saveDir != null) k.Settings.Set("camera.watch.save_dir", saveDir, Origin.Owner);
        if (threshold is { } thr)
        {
            k.Settings.Set("camera.sface_threshold", Math.Clamp(thr, 0.22, 0.55).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), Origin.Owner);
            restartNeeded = Running;
        }
        if (restartNeeded)
        {
            StopCameraProcessOnly();
            StartLive(showWindow: true, streamToVoice: true);
        }
        var st = WatchState;
        return $"Updated camera watch protocol: mode={st.Mode}, cooldown={st.CooldownSec}s, confirm={st.ConfirmFrames} frames, saveSnapshot={st.SaveSnapshot}, saveKnown={st.SaveKnown}, saveDir={st.SaveDir}, threshold={st.Threshold:0.###}.";
    }

    public string StopWatch()
    {
        lock (_gate) { _watching = false; _baselineFaces = -1; _emptyStreak = 0; _matchStreak = 0; }
        SetKeepAwake(false);
        Log.Info("camera watch stopped (keepAwake=false)");
        return "Camera watch alerts stopped. Windows sleep behavior restored.";
    }

    /// <summary>Pure state-machine evaluation for each camera frame with multi-frame debounce (unit-testable).</summary>
    public string? CheckWatchFrame(FaceHit[] faces, double motion, DateTimeOffset now, bool halted = false)
    {
        if (halted || Paths.PrivatePaused) return null;
        string mode, target;
        int cooldown, baseline, confirmNeeded;
        DateTimeOffset? lastAt;

        lock (_gate)
        {
            if (!_watching) return null;
            mode = _watchMode;
            target = _watchTarget;
            cooldown = _watchCooldownSec;
            confirmNeeded = Math.Max(1, _watchConfirmFrames);
            lastAt = _lastAlertAt;

            if (_baselineFaces < 0)
            {
                _baselineFaces = faces.Length;
                _emptyStreak = 0;
                _matchStreak = 0;
                return null;
            }
            if (faces.Length == 0)
            {
                if (++_emptyStreak >= 2) _baselineFaces = 0;
            }
            else
            {
                _emptyStreak = 0;
                if (faces.Length < _baselineFaces) _baselineFaces = faces.Length;
            }
            baseline = _baselineFaces;
        }

        if (lastAt is { } prev && (now - prev).TotalSeconds < cooldown) return null;

        string? candidate = null;
        var lang = k.Settings.Get("voice.language", "hi");
        bool hi = lang.StartsWith("hi", StringComparison.OrdinalIgnoreCase);

        if (mode == "any_face" && faces.Length > baseline)
        {
            var names = string.Join(", ", faces.Select(f => f.Name));
            candidate = hi
                ? $"अलर्ट! कैमरे में {faces.Length} लोग दिख रहे हैं ({names})।"
                : $"Alert! New person entered camera frame ({faces.Length} detected: {names}).";
        }
        else if (mode == "unknown")
        {
            // Ignore tiny background artifacts (<60 px when box size is provided) to prevent false unknown alerts.
            int unk = faces.Count(f =>
                string.Equals(f.Name, "Unknown", StringComparison.OrdinalIgnoreCase)
                && (f.BoxW == 0 || (f.BoxW >= 60 && f.BoxH >= 60)));
            if (unk > 0)
                candidate = hi
                    ? $"अलर्ट! कैमरे में कोई अनजान व्यक्ति दिखा ({unk})।"
                    : $"Alert! Unrecognized person detected in camera frame ({unk}).";
        }
        else if (mode == "person" && target.Length >= 2)
        {
            var hit = faces.FirstOrDefault(f => f.Name.Contains(target, StringComparison.OrdinalIgnoreCase));
            if (hit != null)
                candidate = hi
                    ? $"अलर्ट! कैमरे में {hit.Name} दिख गए हैं।"
                    : $"Alert! {hit.Name} appeared in the camera frame.";
        }
        else if (mode == "motion" && motion >= _watchMotionThreshold)
        {
            candidate = hi
                ? $"अलर्ट! कैमरे में मूवमेंट हुआ है ({motion:0.00})।"
                : $"Alert! Movement detected in camera frame ({motion:0.00}).";
        }

        lock (_gate)
        {
            if (candidate == null)
            {
                _matchStreak = 0;
                return null;
            }
            if (++_matchStreak < confirmNeeded)
                return null; // wait for consecutive frames (eliminates blur/tilt false positives!)
            _matchStreak = 0;
            _lastAlertAt = now;
            _lastAlert = candidate;
            _watchAlerts++;
            if (mode == "any_face") _baselineFaces = Math.Max(_baselineFaces, faces.Length);
        }
        return candidate;
    }

    static string SafeFileTag(string name)
    {
        var s = Regex.Replace((name ?? "Unknown").Trim(), @"[^\p{L}\p{N}_-]+", "-").Trim('-');
        return s.Length == 0 ? "Unknown" : s.Length > 40 ? s[..40] : s;
    }

    public string? SaveAlertSnapshot(byte[]? jpeg, string? faceLabel = null)
    {
        if (jpeg is not { Length: > 0 }) return null;
        bool save; string dir; string mode;
        lock (_gate) { save = _watchSaveSnapshot; dir = _watchSaveDir; mode = _watchMode; }
        if (!save) return null;
        if (string.IsNullOrWhiteSpace(dir)) dir = ResolveSaveDir(null);
        Directory.CreateDirectory(dir);
        var label = !string.IsNullOrWhiteSpace(faceLabel) ? SafeFileTag(faceLabel) : mode;
        var path = Path.Combine(dir, $"{label}-{k.Clock.Now.LocalDateTime:yyyyMMdd-HHmmss}.jpg");
        File.WriteAllBytes(path, jpeg);
        lock (_gate) _lastSnapshotPath = path;
        return path;
    }

    /// <summary>Saves a named snapshot whenever a registered face matches (per-person cooldown prevents disk spam).</summary>
    public string? MaybeSaveKnownFaces(FaceHit[] faces, byte[] jpeg, DateTimeOffset now, bool halted = false)
    {
        if (halted || Paths.PrivatePaused || jpeg.Length == 0) return null;
        var known = faces.Where(f => !string.Equals(f.Name, "Unknown", StringComparison.OrdinalIgnoreCase) && (f.BoxW == 0 || (f.BoxW >= 60 && f.BoxH >= 60))).ToList();
        if (known.Count == 0) return null;
        string? toSave = null;
        lock (_gate)
        {
            if (!_watching || !_watchSaveSnapshot || !_watchSaveKnown) return null;
            foreach (var f in known)
            {
                if (_lastKnownSaved.TryGetValue(f.Name, out var prev) && (now - prev).TotalSeconds < _knownCooldownSec)
                    continue;
                _lastKnownSaved[f.Name] = now;
                toSave = f.Name;
                break;
            }
        }
        if (toSave == null) return null;
        try
        {
            var path = SaveAlertSnapshot(jpeg, toSave);
            if (path != null)
            {
                Log.Info($"camera saved matched face snapshot: {Path.GetFileName(path)}");
                k.Events.Publish("camera.snapshot", new { name = toSave, path });
            }
            return path;
        }
        catch (Exception e) { Log.Info("camera known snapshot failed: " + e.Message); return null; }
    }

    async Task EmitWatchAlertAsync(string message, byte[]? jpeg, FaceHit[]? faces = null)
    {
        try
        {
            var faceLabel = faces is { Length: > 0 }
                ? (faces.FirstOrDefault(f => string.Equals(f.Name, "Unknown", StringComparison.OrdinalIgnoreCase))?.Name
                    ?? faces[0].Name)
                : null;
            string? savedPath = null;
            try { savedPath = SaveAlertSnapshot(jpeg, faceLabel); }
            catch (Exception se) { Log.Info("camera alert snapshot save failed: " + se.Message); }

            var display = savedPath != null ? $"{message} (Photo saved: {Path.GetFileName(savedPath)})" : message;
            Log.Info("camera watch alert: " + display);
            k.Events.Publish("camera.alert", new { message, mode = _watchMode, snapshot = savedPath });
            k.Sound("warning");
            k.Show(new("notice", [new Core.Mind.Notice(display, "warn")], null, 12));
            k.Learner.AppendTurn("jarvis", "[Camera Alert] " + display, "camera");
            if (k.Voice != null)
                await k.Voice.Say(message, k.Settings.Get("voice.language", "hi"));
        }
        catch (Exception e) { Log.Info("camera alert delivery error: " + e.Message); }
    }

    void StopCameraProcessOnly()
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
    }

    public string Stop()
    {
        bool wasWatching;
        lock (_gate) { wasWatching = _watching; _watching = false; _baselineFaces = -1; _emptyStreak = 0; }
        if (wasWatching) SetKeepAwake(false);
        StopCameraProcessOnly();
        return wasWatching ? "Camera watch stopped and webcam released." : "Camera stopped and released.";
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
            .Select(f =>
            {
                int bw = 0, bh = 0;
                if (f.TryGetProperty("box", out var b) && b.ValueKind == JsonValueKind.Array && b.GetArrayLength() >= 4)
                { bw = b[2].GetInt32(); bh = b[3].GetInt32(); }
                return new FaceHit(f.Str("name") ?? "Unknown", f.Num("confidence") ?? 0, bw, bh);
            })
            .ToArray();
    }

    public void Dispose() => Stop();
}
