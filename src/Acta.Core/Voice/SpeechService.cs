using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Windows.Media.SpeechSynthesis;

namespace Acta.Core.Voice;

public sealed record VoiceInfo(string Id, string Name, string Language, string Engine)
{
    public string Display => Engine == "piper" ? $"{Name} (Piper)" : $"{Name} · {Language} (Windows)";
}

public sealed record PiperVoiceInfo(string File, long Bytes, string Sha256, string Label, string Folder)
{
    public string Url => $"https://huggingface.co/rhasspy/piper-voices/resolve/main/{Folder}/{File}";
    public string ConfigUrl => Url + ".json";
}

public enum SpeechState { Idle, Speaking, Paused }

/// <summary>
/// Lectura en voz alta en español sin conexión: una voz de Windows (OneCore) o Piper.
/// Permite pausar, continuar y detener, y sale por el dispositivo elegido en Configuración.
/// </summary>
public sealed partial class SpeechService : IDisposable
{
    public const string PiperZipUrl = "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip";
    public const long PiperZipBytes = 22_477_236;

    public static readonly PiperVoiceInfo[] PiperVoices =
    [
        new("es_MX-ald-medium.onnx", 63_221_984, "6ca4b9bc22b3fa19792c212822186fa0f34cb73c1bdced6be83e4038aa946e10", "Español de México (ald)", "es/es_MX/ald/medium"),
        new("es_ES-davefx-medium.onnx", 63_221_984, "d2c9224e122321aac3c33343957fff4d0f465226cb74c66b0f520ca3f8c0dd07", "Español de España (davefx)", "es/es_ES/davefx/medium"),
    ];

    private readonly AppPaths _paths;
    private readonly SettingsStore _settings;
    private readonly object _gate = new();
    private WasapiOut? _out;
    private WaveFileReader? _reader;
    private CancellationTokenSource? _current;

    public SpeechService(AppPaths paths, SettingsStore settings)
    {
        _paths = paths;
        _settings = settings;
    }

    public SpeechState State { get; private set; } = SpeechState.Idle;

    /// <summary>Tamaño (en caracteres) de cada parte en que se prepara una lectura larga.</summary>
    public int PartLength { get; set; } = 1200;
    public event Action? StateChanged;

    // ---------- Voces disponibles ----------

    /// <summary>Voces en español instaladas en Windows (funcionan sin conexión).</summary>
    public static List<VoiceInfo> SystemVoices()
    {
        try
        {
            return SpeechSynthesizer.AllVoices
                .Where(v => v.Language.StartsWith("es", StringComparison.OrdinalIgnoreCase))
                .Select(v => new VoiceInfo(v.Id, v.DisplayName, v.Language, "sistema")).ToList();
        }
        catch (Exception ex)
        {
            Log.Warn($"No se pudieron enumerar las voces de Windows: {ex.Message}");
            return [];
        }
    }

    public string? FindPiperExe()
    {
        var configured = _settings.Current.PiperPath;
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        try
        {
            if (Directory.Exists(_paths.PiperDir))
            {
                var local = Directory.EnumerateFiles(_paths.PiperDir, "piper.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (local is not null) return local;
            }
        }
        catch { }
        return Capture.MediaTools.FindInPath("piper.exe");
    }

    public string PiperVoicesDir => Path.Combine(_paths.PiperDir, "voces");

    public List<VoiceInfo> InstalledPiperVoices()
    {
        var list = new List<VoiceInfo>();
        var configured = _settings.Current.PiperVoicePath;
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            list.Add(new VoiceInfo(configured, Path.GetFileNameWithoutExtension(configured), "es", "piper"));
        if (Directory.Exists(PiperVoicesDir))
            foreach (var f in Directory.GetFiles(PiperVoicesDir, "es_*.onnx"))
                if (File.Exists(f + ".json") && list.All(v => v.Id != f))
                    list.Add(new VoiceInfo(f, Path.GetFileNameWithoutExtension(f), "es", "piper"));
        return list;
    }

    /// <summary>Todas las voces utilizables ahora mismo.</summary>
    public List<VoiceInfo> AvailableVoices()
    {
        var voices = SystemVoices();
        if (FindPiperExe() is not null) voices.AddRange(InstalledPiperVoices());
        return voices;
    }

    /// <summary>Voz en uso: la configurada si sigue disponible; si no, la primera en español.</summary>
    public VoiceInfo? ActiveVoice()
    {
        var all = AvailableVoices();
        var s = _settings.Current;
        return all.FirstOrDefault(v => v.Engine == s.TtsEngine && v.Id == s.TtsVoice)
               ?? all.FirstOrDefault(v => v.Engine == s.TtsEngine)
               ?? all.FirstOrDefault();
    }

    public bool IsReady => ActiveVoice() is not null;

    // ---------- Síntesis ----------

    /// <summary>Genera un WAV con el texto leído por la voz activa.</summary>
    public async Task SynthesizeAsync(string text, string wavPath, CancellationToken ct = default)
    {
        var voice = ActiveVoice() ?? throw new InvalidOperationException(
            "No hay ninguna voz en español. Instala una desde Ajustes › Diagnóstico.");
        if (voice.Engine == "piper") await SynthesizePiperAsync(voice, text, wavPath, ct);
        else await SynthesizeSystemAsync(voice, text, wavPath, ct);
    }

    private static async Task SynthesizeSystemAsync(VoiceInfo voice, string text, string wavPath, CancellationToken ct)
    {
        using var synth = new SpeechSynthesizer();
        var match = SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Id == voice.Id);
        if (match is not null) synth.Voice = match;
        using var stream = await synth.SynthesizeTextToStreamAsync(text).AsTask(ct);
        await using var file = File.Create(wavPath);
        await stream.AsStreamForRead().CopyToAsync(file, ct);
    }

    private async Task SynthesizePiperAsync(VoiceInfo voice, string text, string wavPath, CancellationToken ct)
    {
        var exe = FindPiperExe() ?? throw new InvalidOperationException("Piper no está instalado.");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true,
            RedirectStandardOutput = true, StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        psi.ArgumentList.Add("-m"); psi.ArgumentList.Add(voice.Id);
        psi.ArgumentList.Add("-f"); psi.ArgumentList.Add(wavPath);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync(ct);
        _ = p.StandardOutput.ReadToEndAsync(ct);
        await p.StandardInput.WriteLineAsync(text.Replace('\n', ' '));
        p.StandardInput.Close();
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        if (p.ExitCode != 0 || !File.Exists(wavPath))
            throw new InvalidOperationException("Piper no pudo generar el audio: " + SpanishTail(await err));
    }

    private static string SpanishTail(string log) =>
        string.Join(" ", log.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(2));

    // ---------- Reproducción ----------

    /// <summary>Lee el texto en voz alta. Devuelve cuando termina o cuando se detiene.</summary>
    public async Task SpeakAsync(string text, CancellationToken ct = default)
    {
        // Un texto largo se prepara por partes: mientras suena una, se sintetiza la siguiente.
        var parts = Formatting.SpeechText.Parts(CleanForSpeech(text), PartLength);
        if (parts.Count == 0) return;
        Stop();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate) _current = cts;
        var files = parts.Select(_ => _paths.NewTempFile(".wav")).ToList();
        async Task<string> Prepare(int i)
        {
            await SynthesizeAsync(parts[i], files[i], cts.Token);
            return files[i];
        }
        Task<string>? next = null;
        try
        {
            next = Prepare(0);
            for (var i = 0; i < parts.Count; i++)
            {
                var wav = await next;
                next = i + 1 < parts.Count ? Prepare(i + 1) : null;
                await PlayFileAsync(wav, cts.Token, keepState: true);
                cts.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            bool mine;
            lock (_gate) { mine = _current == cts; if (mine) _current = null; }
            if (mine) SetState(SpeechState.Idle);      // si no, ya empezó otra lectura y el estado es suyo
            if (next is not null) { try { await next; } catch { } }
            foreach (var f in files) { try { File.Delete(f); } catch { } }
        }
    }

    /// <summary>Reproduce un WAV por la salida elegida para la app.</summary>
    public async Task PlayFileAsync(string wavPath, CancellationToken ct = default, bool keepState = false)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WasapiOut output;
        WaveFileReader reader;
        using (var en = new MMDeviceEnumerator())
        {
            MMDevice device;
            var id = _settings.Current.OutputDeviceId;
            try { device = string.IsNullOrEmpty(id) ? en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : en.GetDevice(id); }
            catch (Exception) when (!string.IsNullOrEmpty(id)) { device = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); }
            reader = new WaveFileReader(wavPath);
            output = new WasapiOut(device, AudioClientShareMode.Shared, true, 150);
        }
        output.PlaybackStopped += (_, _) => done.TrySetResult();
        output.Init(reader);
        lock (_gate) { _out = output; _reader = reader; }
        output.Play();
        SetState(SpeechState.Speaking);
        try
        {
            await using var reg = ct.Register(() => { try { output.Stop(); } catch { } done.TrySetResult(); });
            await done.Task;
        }
        finally
        {
            lock (_gate) { if (_out == output) { _out = null; _reader = null; } }
            try { output.Dispose(); } catch { }
            reader.Dispose();
            if (!keepState) SetState(SpeechState.Idle);
        }
    }

    public void Pause()
    {
        lock (_gate) { if (_out is null || State != SpeechState.Speaking) return; _out.Pause(); }
        SetState(SpeechState.Paused);
    }

    public void Resume()
    {
        lock (_gate) { if (_out is null || State != SpeechState.Paused) return; _out.Play(); }
        SetState(SpeechState.Speaking);
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_gate) cts = _current;
        try { cts?.Cancel(); } catch { }
        lock (_gate) { try { _out?.Stop(); } catch { } }
    }

    private void SetState(SpeechState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke();
    }

    /// <summary>El texto como se dice en voz alta: sin formato ni citas, y con los números de control deletreados.</summary>
    public static string CleanForSpeech(string text) => Formatting.Markdown.ToSpeech(text);

    public void Dispose() => Stop();
}
