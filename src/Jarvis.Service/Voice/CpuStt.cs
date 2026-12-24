using System.Diagnostics;
using Jarvis.Core;
using Jarvis.Core.Store;
using Jarvis.Service;
using SherpaOnnx;

namespace Jarvis.Voice;

/// <summary>
/// CPU-only offline speech-to-text using Sherpa-ONNX Whisper models.
/// Works on any PC (including Intel/AMD laptops without an NVIDIA GPU).
/// Looks for encoder/decoder ONNX files + tokens.txt inside <c>models/asr/whisper-cpu</c>.
/// </summary>
public sealed class CpuStt(Settings settings) : IDisposable
{
    readonly SemaphoreSlim _gate = new(1);
    OfflineRecognizer? _rec;
    long _used;

    public static string Dir => Path.Combine(Paths.Models, "asr", "whisper-cpu");

    static (string Encoder, string Decoder, string Tokens)? FindFiles()
    {
        if (!Directory.Exists(Dir)) return null;
        var files = Directory.GetFiles(Dir);
        var enc = files.FirstOrDefault(f => f.EndsWith("encoder.int8.onnx", StringComparison.OrdinalIgnoreCase))
                  ?? files.FirstOrDefault(f => f.EndsWith("encoder.onnx", StringComparison.OrdinalIgnoreCase));
        var dec = files.FirstOrDefault(f => f.EndsWith("decoder.int8.onnx", StringComparison.OrdinalIgnoreCase))
                  ?? files.FirstOrDefault(f => f.EndsWith("decoder.onnx", StringComparison.OrdinalIgnoreCase));
        var tok = files.FirstOrDefault(f => f.EndsWith("tokens.txt", StringComparison.OrdinalIgnoreCase));
        return enc != null && dec != null && tok != null ? (enc, dec, tok) : null;
    }

    public static bool Installed => FindFiles() != null;
    public bool Running => _rec != null;

    async Task EnsureReadyLocked(CancellationToken c)
    {
        _used = Environment.TickCount64;
        if (_rec != null) return;
        var found = FindFiles() ?? throw new InvalidOperationException("No CPU Whisper model found in models/asr/whisper-cpu.");
        await Task.Run(() =>
        {
            var cfg = new OfflineRecognizerConfig();
            cfg.FeatConfig.SampleRate = Mic.Rate;
            cfg.FeatConfig.FeatureDim = 80;
            cfg.ModelConfig.Whisper.Encoder = found.Encoder;
            cfg.ModelConfig.Whisper.Decoder = found.Decoder;
            cfg.ModelConfig.Whisper.Language = settings.Get("voice.cpu.lang", "");
            cfg.ModelConfig.Whisper.Task = "transcribe";
            cfg.ModelConfig.Tokens = found.Tokens;
            cfg.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
            cfg.ModelConfig.Provider = "cpu";
            _rec = new OfflineRecognizer(cfg);
        }, c);
        Log.Info("CPU offline speech recogniser ready (sherpa-onnx Whisper)");
    }

    public async Task Ready(CancellationToken c = default)
    {
        await _gate.WaitAsync(c);
        try { await EnsureReadyLocked(c); }
        finally { _gate.Release(); }
    }

    public async Task<Heard> Read(float[] samples, CancellationToken c = default)
    {
        var sw = Stopwatch.StartNew();
        await _gate.WaitAsync(c);
        try
        {
            await EnsureReadyLocked(c);
            _used = Environment.TickCount64;
            var rec = _rec!;
            var text = await Task.Run(() =>
            {
                using var stream = rec.CreateStream();
                stream.AcceptWaveform(Mic.Rate, samples);
                rec.Decode(stream);
                return stream.Result?.Text ?? "";
            }, c);
            var tidy = Whisper.Tidy(text);
            var lang = tidy.Any(ch => ch is >= 'ऀ' and <= 'ॿ') ? "hi" : "en";
            return new Heard(tidy, lang, sw.Elapsed.TotalMilliseconds);
        }
        finally { _gate.Release(); }
    }

    public void Trim(TimeSpan idle)
    {
        if (_rec == null || Environment.TickCount64 - _used <= idle.TotalMilliseconds) return;
        if (_gate.Wait(0))
        {
            try { _rec?.Dispose(); _rec = null; }
            finally { _gate.Release(); }
        }
    }

    public void Dispose() { _rec?.Dispose(); _rec = null; _gate.Dispose(); }
}
