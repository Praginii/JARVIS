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
        foreach (var name in new[] { "camera_start", "camera_stop", "camera_look", "face_register", "face_list", "face_forget" })
            Assert.Contains(name, tools);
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
