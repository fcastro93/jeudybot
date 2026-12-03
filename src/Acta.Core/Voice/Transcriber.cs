using NAudio.CoreAudioApi;
using NAudio.Wave;
using Whisper.net;

namespace Acta.Core.Voice;

public sealed record WhisperModelInfo(string File, long Bytes, string Sha256, string Label, string Description, int MinRamGb, int MinCores)
{
    public string Url => $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/{File}";
}

public sealed record SpokenSegment(double Start, double End, string Text);

/// <summary>
/// Transcripción local en español con whisper.cpp (a través de Whisper.net, incluido en la app).
/// Solo hace falta descargar el archivo del modelo; después funciona sin Internet.
/// </summary>
public sealed class Transcriber : IDisposable
{
    /// <summary>Modelos oficiales de whisper.cpp (Hugging Face, ggerganov/whisper.cpp), de más ligero a más preciso.</summary>
    public static readonly WhisperModelInfo[] Catalog =
    [
        new("ggml-base-q5_1.bin", 59_707_625, "422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898",
            "Ligero", "Rápido en casi cualquier equipo; se equivoca más con nombres y audio con ruido.", 4, 2),
        new("ggml-small-q5_1.bin", 190_085_487, "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb",
            "Equilibrado", "Buena precisión en español con un consumo moderado.", 8, 4),
        new("ggml-large-v3-turbo-q5_0.bin", 574_041_195, "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2",
            "Preciso", "La mejor precisión en español; conviene un procesador de 8 núcleos o más.", 16, 8),
    ];

    private readonly AppPaths _paths;
    private readonly SettingsStore _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WhisperFactory? _factory;
    private string? _loadedModel;

    public Transcriber(AppPaths paths, SettingsStore settings)
    {
        _paths = paths;
        _settings = settings;
    }

    /// <summary>Modelo recomendado para la memoria y los núcleos de este equipo.</summary>
    public static WhisperModelInfo Recommend(double ramGb, int cores) =>
        Catalog.Reverse().FirstOrDefault(m => ramGb >= m.MinRamGb - 0.5 && cores >= m.MinCores) ?? Catalog[0];

    public string ModelPath(string file) => Path.Combine(_paths.WhisperDir, file);

    /// <summary>Modelos ya presentes en el equipo (descargados por la app o copiados a mano).</summary>
    public List<string> InstalledModels()
    {
        if (!Directory.Exists(_paths.WhisperDir)) return [];
        return Directory.GetFiles(_paths.WhisperDir, "ggml-*.bin").Select(Path.GetFileName).Select(f => f!).OrderBy(f => f).ToList();
    }

    /// <summary>Ruta del modelo en uso: el configurado o, si falta, el mejor de los instalados.</summary>
    public string? ActiveModelPath()
    {
        var configured = _settings.Current.WhisperModel;
        if (!string.IsNullOrEmpty(configured) && File.Exists(ModelPath(configured))) return ModelPath(configured);
        var installed = InstalledModels();
        var best = Catalog.Reverse().Select(m => m.File).FirstOrDefault(installed.Contains) ?? installed.FirstOrDefault();
        return best is null ? null : ModelPath(best);
    }

    public bool IsReady => ActiveModelPath() is not null;

    /// <summary>Comprueba que la biblioteca nativa de whisper.cpp carga en este equipo.</summary>
    public static (bool Ok, string Detail) CheckEngine()
    {
        try
        {
            var info = WhisperFactory.GetRuntimeInfo();
            return (true, string.IsNullOrWhiteSpace(info) ? "whisper.cpp cargado" : "whisper.cpp cargado");
        }
        catch (Exception ex)
        {
            var hint = ex is DllNotFoundException or FileNotFoundException
                ? " Suele faltar «Microsoft Visual C++ Redistributable 2015-2022 (x64)»."
                : "";
            return (false, ex.Message + hint);
        }
    }

    private WhisperFactory Factory()
    {
        var model = ActiveModelPath() ?? throw new InvalidOperationException(
            "Falta el modelo de transcripción. Descárgalo desde Ajustes › Diagnóstico.");
        if (_factory is not null && _loadedModel == model) return _factory;
        _factory?.Dispose();
        _factory = WhisperFactory.FromPath(model);
        _loadedModel = model;
        return _factory;
    }

    /// <summary>Transcribe un WAV (mono, 16 kHz) y devuelve los segmentos con sus marcas de tiempo.</summary>
    public async Task<List<SpokenSegment>> TranscribeWavAsync(string wavPath, Action<double>? progress = null,
        string? vocabularyHint = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await Task.Run(async () =>
            {
                var builder = Factory().CreateBuilder().WithLanguage("es")
                    .WithThreads(Math.Clamp(Environment.ProcessorCount - 2, 2, 12));
                // Whisper analiza siempre una ventana de 30 s aunque el audio dure 4. En un dictado corto se le
                // dice cuánto audio hay de verdad (50 pasos por segundo, con margen amplio): tarda la mitad. Con menos
                // margen aún es más rápido, pero empieza a cambiar palabras y a perder los signos de pregunta.
                if (ShortAudioContext(wavPath) is { } context) builder = builder.WithAudioContextSize(context);
                if (progress is not null) builder = builder.WithProgressHandler(p => progress(p / 100.0));
                // Nombres propios del proyecto: ayudan a Whisper a escribirlos bien.
                if (!string.IsNullOrWhiteSpace(vocabularyHint)) builder = builder.WithPrompt(vocabularyHint);
                using var processor = builder.Build();
                await using var stream = File.OpenRead(wavPath);
                var segments = new List<SpokenSegment>();
                await foreach (var s in processor.ProcessAsync(stream, ct))
                {
                    var text = s.Text.Trim();
                    if (text.Length == 0 || IsNoise(text)) continue;
                    segments.Add(new SpokenSegment(s.Start.TotalSeconds, s.End.TotalSeconds, text));
                }
                return SentenceAligner.Align(segments);
            }, ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Tamaño de contexto para un audio corto (WAV mono de 16 kHz y 16 bits), o null si hay que usar la ventana completa.</summary>
    internal static int? ShortAudioContext(string wavPath)
    {
        double seconds;
        try { seconds = Math.Max(0, new FileInfo(wavPath).Length - 44) / 32000.0; }
        catch { return null; }
        if (seconds <= 0 || seconds > 24) return null;      // lo largo (reuniones) necesita la ventana entera
        return Math.Clamp((int)Math.Ceiling(seconds * 50) + 300, 768, 1500);
    }

    /// <summary>Carga el modelo en memoria por adelantado (al abrir el micrófono) para que no se espere al terminar de hablar.</summary>
    public Task WarmUpAsync() => Task.Run(async () =>
    {
        if (!IsReady || !await _gate.WaitAsync(0)) return;
        try { Factory(); }
        catch (Exception ex) { Log.Warn("No se pudo precargar el modelo de transcripción: " + ex.Message); }
        finally { _gate.Release(); }
    });

    /// <summary>Whisper a veces «oye» frases de relleno en el silencio; se descartan.</summary>
    private static bool IsNoise(string text)
    {
        var t = text.Trim().Trim('.', ' ', '¡', '!', '[', ']', '(', ')', '*', '♪').ToLowerInvariant();
        return t.Length == 0 || t is "música" or "musica" or "silencio" or "blank_audio" or "aplausos" or "risas"
            || t.StartsWith("subtítulos") || t.StartsWith("subtitulos") || t.Contains("amara.org");
    }

    public void Unload()
    {
        _factory?.Dispose();
        _factory = null;
        _loadedModel = null;
    }

    public void Dispose() => Unload();
}

/// <summary>Graba del micrófono un dictado corto en el formato que espera Whisper (16 kHz mono).</summary>
public sealed class MicRecorder : IDisposable
{
    private static readonly WaveFormat Format = new(16000, 16, 1);
    private readonly object _gate = new();
    private WasapiRecorder? _recorder;
    private MemoryStream? _pcm;
    private float _recentPeak;

    public bool IsRecording => _recorder is not null;
    public string? DeviceName { get; private set; }
    public float Peak { get; private set; }
    public TimeSpan Duration => _pcm is null ? TimeSpan.Zero : TimeSpan.FromSeconds(_pcm.Length / (double)Format.AverageBytesPerSecond);

    public float TakeLevel()
    {
        lock (_gate) { var p = _recentPeak; _recentPeak = 0; return p; }
    }

    public void Start(string? deviceId)
    {
        if (_recorder is not null) return;
        using var en = new MMDeviceEnumerator();
        MMDevice device;
        try { device = string.IsNullOrEmpty(deviceId) ? en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications) : en.GetDevice(deviceId); }
        catch (Exception) when (!string.IsNullOrEmpty(deviceId)) { device = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications); }
        DeviceName = device.FriendlyName;
        _pcm = new MemoryStream();
        Peak = 0;
        _recorder = new WasapiRecorderBuilder().WithDevice(device).WithFormat(Format).Build();
        _recorder.DataAvailable += (buffer, flags, _, _) =>
        {
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(buffer);
            float peak = 0;
            foreach (var s in samples) { var v = Math.Abs(s / 32768f); if (v > peak) peak = v; }
            lock (_gate)
            {
                if (peak > _recentPeak) _recentPeak = peak;
                if (peak > Peak) Peak = peak;
                _pcm?.Write(buffer);
            }
        };
        _recorder.StartRecording();
    }

    /// <summary>Detiene el dictado y guarda el WAV. Devuelve null si no se grabó nada.</summary>
    public string? Stop(string wavPath)
    {
        var recorder = _recorder;
        if (recorder is null) return null;
        _recorder = null;
        try { recorder.StopRecording(); } catch { }
        Thread.Sleep(120);
        recorder.Dispose();
        byte[] data;
        lock (_gate) { data = _pcm?.ToArray() ?? []; _pcm = null; }
        if (data.Length < Format.AverageBytesPerSecond / 4) return null;
        using var writer = new WaveFileWriter(wavPath, Format);
        writer.Write(data, 0, data.Length);
        return wavPath;
    }

    public void Dispose()
    {
        try { _recorder?.Dispose(); } catch { }
        _recorder = null;
    }
}
