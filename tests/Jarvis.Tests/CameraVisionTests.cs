using Jarvis.Service;

namespace Jarvis.Tests;

/// <summary>Unit tests for CameraVision tool wiring and local-only face profile management.</summary>
[Collection("GlobalModels")]
public sealed class CameraVisionTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "jarvis-cam-" + Guid.NewGuid().ToString("n"));
    readonly Kernel k;

    public CameraVisionTests() => k = new Kernel(_dir, minds: _ => [new Scripted("local")]);
    public void Dispose() { k.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Camera_and_face_tools_are_registered()
    {
        var tools = Tools.For(k, k.Assistant, "test", "en", new Run(), (_, _) => { }, _ => { }).Select(t => t.Name).ToHashSet();
        foreach (var name in new[] { "camera_start", "camera_watch", "camera_stop", "camera_look", "face_register", "face_list", "face_forget" })
            Assert.Contains(name, tools);
    }

    [Fact]
    public void Camera_watch_detects_new_person_unknown_named_and_motion_with_cooldown()
    {
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        void SetWatch(string mode, string target = "", int cooldown = 15)
        {
            typeof(CameraVision).GetField("_watching", F)!.SetValue(k.Camera, true);
            typeof(CameraVision).GetField("_watchMode", F)!.SetValue(k.Camera, mode);
            typeof(CameraVision).GetField("_watchTarget", F)!.SetValue(k.Camera, target);
            typeof(CameraVision).GetField("_watchCooldownSec", F)!.SetValue(k.Camera, cooldown);
            typeof(CameraVision).GetField("_baselineFaces", F)!.SetValue(k.Camera, -1);
            typeof(CameraVision).GetField("_emptyStreak", F)!.SetValue(k.Camera, 0);
            typeof(CameraVision).GetField("_lastAlertAt", F)!.SetValue(k.Camera, null);
        }

        var t0 = DateTimeOffset.Now;
        // 1. any_face: owner already in frame (baseline=1) does NOT self-trigger; 2nd person DOES trigger!
        SetWatch("any_face");
        Assert.Null(k.Camera.CheckWatchFrame([new FaceHit("Praveen", 0.8)], 0.01, t0));
        Assert.Null(k.Camera.CheckWatchFrame([new FaceHit("Praveen", 0.8)], 0.01, t0.AddSeconds(2)));
        var alert1 = k.Camera.CheckWatchFrame([new FaceHit("Praveen", 0.8), new FaceHit("Unknown", 0.0)], 0.01, t0.AddSeconds(4));
        Assert.NotNull(alert1);
        Assert.Contains("2", alert1!);
        // Cooldown blocks repeat alerts.
        Assert.Null(k.Camera.CheckWatchFrame([new FaceHit("A", 0.8), new FaceHit("B", 0.8), new FaceHit("C", 0.8)], 0.01, t0.AddSeconds(6)));
        // Leaving for 2 frames resets baseline to 0 so re-entry alerts again after cooldown.
        Assert.Null(k.Camera.CheckWatchFrame([], 0.0, t0.AddSeconds(16)));
        Assert.Null(k.Camera.CheckWatchFrame([], 0.0, t0.AddSeconds(18)));
        Assert.NotNull(k.Camera.CheckWatchFrame([new FaceHit("Unknown", 0.0)], 0.0, t0.AddSeconds(20)));

        // 2. unknown mode ignores known face and triggers on Unknown.
        SetWatch("unknown");
        Assert.Null(k.Camera.CheckWatchFrame([new FaceHit("Praveen", 0.8)], 0.0, t0));
        Assert.Null(k.Camera.CheckWatchFrame([new FaceHit("Praveen", 0.8)], 0.0, t0.AddSeconds(2)));
        Assert.NotNull(k.Camera.CheckWatchFrame([new FaceHit("Unknown", 0.0)], 0.0, t0.AddSeconds(4)));

        // 3. person mode triggers only for target_name.
        SetWatch("person", "Jivansh");
        Assert.Null(k.Camera.CheckWatchFrame([], 0.0, t0));
        Assert.Null(k.Camera.CheckWatchFrame([new FaceHit("Praveen", 0.8)], 0.0, t0.AddSeconds(2)));
        Assert.Contains("Jivansh", k.Camera.CheckWatchFrame([new FaceHit("Jivansh", 0.9)], 0.0, t0.AddSeconds(4))!);

        // 4. motion mode respects threshold and emergency stop.
        SetWatch("motion");
        Assert.Null(k.Camera.CheckWatchFrame([], 0.0, t0));
        Assert.Null(k.Camera.CheckWatchFrame([], 0.01, t0.AddSeconds(2)));
        Assert.Null(k.Camera.CheckWatchFrame([], 0.09, t0.AddSeconds(3), halted: true));
        Assert.NotNull(k.Camera.CheckWatchFrame([], 0.09, t0.AddSeconds(4)));

        k.Camera.StopWatch();
        Assert.False(k.Camera.Watching);
    }

    [Fact]
    public void Face_profiles_list_and_forget_locally()
    {
        Assert.Empty(k.Camera.ListFaces());
        var p = Path.Combine(k.Camera.FacesDir, "pravin.npz");
        File.WriteAllBytes(p, [1, 2, 3]);
        Assert.Contains("pravin", k.Camera.ListFaces());
        Assert.True(k.Camera.ForgetFace("Pravin"));
        Assert.Empty(k.Camera.ListFaces());
    }
}
