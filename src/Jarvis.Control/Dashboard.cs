using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Jarvis.Core;
using static Jarvis.Control.Kit;

namespace Jarvis.Control;
sealed partial class Window_
{
    async Task Dashboard()
    {
        int current = _turn;
        var status = await Call("status");
        if (current != _turn) return;
        var paused = status.Bool("halted") == true;
        var live = Text(status.Str("operatorState") ?? "Idle", 20, Ice);
        Put(Text("J A R V I S    /    1 . 0", 15, Signal),
            Text(paused ? "Stopped   ·   काम रुका है" : "Control center   ·   नियंत्रण", 30, paused ? Amber : Ice),
            Row("PC operator", "Current activity  /  Emergency stop   Ctrl + Alt + End", live),
            Row("Desktop control", "Emergency stop cancels pending approvals. Resume allows new tasks.",
                Do(paused ? "Resume" : "Stop now", async () => { await Call(paused ? "resume" : "stop"); await Go("Dashboard"); }, paused ? Good : Amber)),
            Row("Private pause   ·   निजी काम", "Shut down JARVIS before banking. Reminders and voice also stop until you restart.",
                Do("Pause privately", async () =>
                {
                    if (MessageBox.Show(this,"Close JARVIS and pause automatic startup?", "Private pause", MessageBoxButton.YesNo, MessageBoxImage.Question,MessageBoxResult.No) != MessageBoxResult.Yes) return;
                    try { await Call("privacy.pause"); }
                    finally { if (Paths.PrivatePaused) PrivateScreen(); }
                }, Signal)),
            Head("Readiness   /   सिस्टम जाँच"));
        bool hasAudio = status.TryGetProperty("voice", out var audio) && audio.ValueKind == JsonValueKind.Object;
        string recogniser = hasAudio ? audio.Str("recogniser") ?? "Unavailable" : "Voice is off";
        string mic = hasAudio ? audio.Str("microphone") ?? "Off" : "Off";
        var local = status.GetProperty("localModel");
        Put(Row("Microphone", mic, Do("Voice", () => Go("Voice"))),
            Row("Offline speech", recogniser, Do("Models", () => Go("Offline"))),
            Row("Local AI", local.Bool("available")==true ? "Installed" : "Local model unavailable. Simple commands may still work.", Do("AI setup", () => Go("AI"))),
            Row("Global stop shortcut", status.Bool("keys")==true ? "Registered" : "Unavailable. Use Stop now above.", Do("Refresh", () => Go("Dashboard"))),
            Row("Approvals", $"{status.GetProperty("pending").GetArrayLength()} awaiting review", Do("Permissions", () => Go("Permissions"))),
            Head("Memory and recovery"),
            Row("Save new conversation turns", "Retain typed and spoken exchanges", Switch("Save new conversation turns", V("history.turns","true") == "true", Keep("history.turns"))),
            Row("Learn verified PC workflows", "Save steps after confirmation", Switch("Learn verified PC workflows", V("learn.recipes","true") == "true", Keep("learn.recipes"))),
            Text("These controls apply to new records. Action logs, existing memories and previous backups are separate.",15,Mist),
            Row("Remembered facts", "Review individual facts and correct or forget them.", Do("Review", () => Go("Memory"))),
            Row("Conversation history", "Clear the local turns table only. Memory and activity records remain.", Do("Clear turns", () =>
            {
                if (MessageBox.Show(this, "Remove all conversation turns from this local database?", "Clear history", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)==MessageBoxResult.Yes)
                {
                    using var db = new Jarvis.Core.Store.Db(Path.Combine(Paths.Data,"jarvis.db"));
                    db.Exec("DELETE FROM turns");
                    Say?.Invoke("Local turns removed.");
                }
                return Task.CompletedTask;
            },Amber)),
            Row("Local database backup", "Includes private records. Keep the copy on a trusted PC. Models and secret files are separate.", Do("Back up",async () =>
            {
                var result = await Call("snapshot");
                Say?.Invoke("Checked backup saved to " + result.Str("path"));
            })),
            Row("Hindi guide", "Setup, backup and recovery instructions.", Do("Open guide", () => { Guide("START-HI.txt"); return Task.CompletedTask; })));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += async (_,_) =>
        {
            timer.Stop();
            if (!IsLoaded || current != _turn) return;
            try
            {
                var s = await _core.Call("operator.state", new {}, 3000);
                if (current != _turn) return;
                if ((s.Bool("halted") == true) != paused) { await Go("Dashboard"); return; }
                live.Text = s.Str("activity") ?? "Idle";
                timer.Start();
            }
            catch (Exception) { live.Text = "Disconnected"; }
        };
        timer.Start();
    }

    void PrivateScreen()
    {
        _turn++;
        _nav.IsEnabled = false;
        _page.Children.Clear();
        _scroll.ScrollToTop();
        _say.Text = "";
        var state = Text("Checking shutdown…",18,Amber);
        var resume = Do("Resume JARVIS   /   फिर शुरू करें", () =>
        {
            var exe = Path.Combine(AppContext.BaseDirectory, "JarvisSpatial.exe");
            if (!File.Exists(exe)) throw new FileNotFoundException("Use the installed Settings app.");
            File.Delete(Paths.PrivateMarker);
            try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })?.Dispose(); }
            catch { File.WriteAllText(Paths.PrivateMarker, "Paused"); throw; }
            Close();
            return Task.CompletedTask;
        }, Signal, 19);
        resume.IsEnabled = false;
        Put(Text("J A R V I S    /    1 . 0", 15, Signal), Head("Private pause   ·   निजी काम"), state,
            Text("Automatic startup is paused. Close sensitive windows before resuming. If you close this panel, launch JARVIS again to return here.",17,Mist).Gap(t:12,b:20),resume);
        var restore = Do("Restore local backup", () =>
        {
            var folder = Path.Combine(Paths.Data, "backups");
            if (!Directory.Exists(folder)) throw new InvalidOperationException("Create a backup first.");
            var pick = new Microsoft.Win32.OpenFileDialog { InitialDirectory = folder, Filter = "JARVIS backup|jarvis-*.db" };
            if (pick.ShowDialog(this)!=true) return Task.CompletedTask;
            if (MessageBox.Show(this, "Restore " + Path.GetFileName(pick.FileName) +
                "? This replaces settings, permissions, tasks and history. A safety copy will be saved first. Review permissions before using automation.",
                "Restore database", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            {
                string old = Jarvis.Core.Store.Db.RestoreSnapshot(Paths.Data, pick.FileName);
                Say?.Invoke("Database restored. Previous copy saved to " + old);
            }
            return Task.CompletedTask;
        });
        restore.IsEnabled = false;
        Put(Head("Recovery"), Text("Only choose a trusted backup from your local backups folder.", 16, Mist), restore);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_,_) =>
        {
            if (!IsLoaded) { timer.Stop(); return; }
            var processes = Process.GetProcessesByName("JarvisCore").Concat(Process.GetProcessesByName("JarvisSpatial")).ToArray();
            foreach (var p in processes) p.Dispose();
            if (processes.Length != 0) { state.Text = "Waiting for JARVIS to exit. Do not open sensitive information yet."; return; }
            state.Text = "Core and overlay are closed.   /   जार्विस बंद है।";
            state.Foreground = Good;
            resume.IsEnabled = true;
            restore.IsEnabled = true;
            timer.Stop();
        };
        timer.Start();
    }
}
