using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Acta.Core.Capture;

public sealed class RecordingOptions
{
    public required ResolvedVideoSource Video { get; init; }
    public required string OutputFolder { get; init; }
    /// <summary>Id del micrófono; null = el predeterminado de Windows.</summary>
    public string? MicDeviceId { get; init; }
    /// <summary>Dispositivo de salida cuyo audio se graba en modo «sistema»; null = el predeterminado.</summary>
    public string? CallOutputDeviceId { get; init; }
    /// <summary>"aplicacion" o "sistema".</summary>
    public string CallAudioMode { get; init; } = "sistema";
    /// <summary>Nombre del proceso de la app de reunión (modo «aplicacion»).</summary>
    public string? CallAudioProcess { get; init; }
    public int Fps { get; init; } = 10;
    /// <summary>Guardar capturas automáticas cuando la pantalla cambia y se estabiliza.</summary>
    public bool SuggestCaptures { get; init; } = true;
}

public sealed record RecordedCapture(double T, string Path, string Origin, string? Note);

public sealed class RecordingResult
{
    public string Folder { get; init; } = "";
    public string? VideoPath { get; init; }
    public string? AudioPath { get; init; }
    public double Duration { get; init; }
    public List<RecordedCapture> Captures { get; init; } = [];
    public List<(double T, string? Note)> Marks { get; init; } = [];
    /// <summary>Cómo se grabó el audio de la llamada: "aplicacion:&lt;proceso&gt;", "sistema" o "ninguno".</summary>
    public string CallAudio { get; init; } = "ninguno";
    public bool MicRecorded { get; init; }
    public bool CallRecorded { get; init; }
    /// <summary>Nivel máximo de cada pista (0–1): sirve para saber si de verdad se oyó algo.</summary>
    public float MicPeak { get; init; }
    public float CallPeak { get; init; }
    public long VideoFrames { get; init; }
    public List<string> Warnings { get; init; } = [];
}

public enum RecorderState { Idle, Recording, Paused, Finishing }

/// <summary>
/// Graba una reunión: la ventana o pantalla elegida, el micrófono (la voz del usuario) y el audio
/// de la llamada (la voz de los demás). Permite pausar, marcar momentos y detener.
/// </summary>
public sealed class MeetingRecorder : IAsyncDisposable
{
    private readonly MediaTools _media;
    private readonly RecordingClock _clock = new();
    private readonly List<RecordedCapture> _captures = [];
    private readonly List<(double, string?)> _marks = [];
    private readonly List<string> _warnings = [];
    private readonly object _gate = new();
    private RecordingOptions? _options;
    private ScreenCapturer? _capturer;
    private VideoEncoder? _encoder;
    private AudioTrack? _mic, _call;
    private Thread? _writerThread;
    private volatile bool _stopRequested;
    private byte[] _frame = [];
    private long _framesWritten;
    private string _callAudio = "ninguno";
    private string? _fatal;

    public MeetingRecorder(MediaTools media) => _media = media;

    public RecorderState State { get; private set; } = RecorderState.Idle;
    public TimeSpan Elapsed => _clock.Elapsed;
    public IReadOnlyList<string> Warnings => _warnings;
    /// <summary>Descripción legible de lo que se está grabando en cada pista.</summary>
    public string? MicDescription => _mic?.Description;
    public string? CallDescription => _call?.Description;
    public string? VideoDescription => _options?.Video.Display;

    public event Action? StateChanged;
    /// <summary>La grabación se detuvo sola por un problema (p. ej. se cerró la ventana grabada).</summary>
    public event Action<string>? Interrupted;

    /// <summary>Niveles recientes (0–1) de micrófono y llamada para los medidores.</summary>
    public (float Mic, float Call) TakeLevels() => (_mic?.TakeLevel() ?? 0, _call?.TakeLevel() ?? 0);

    /// <summary>
    /// Explica, antes de empezar, cómo se grabará el audio de la llamada con la configuración dada:
    /// (modo efectivo, descripción, aviso si solo se puede grabar el audio general del sistema).
    /// </summary>
    public static (string Mode, string Description, string? Notice) DescribeCallAudio(string mode, string? processName)
    {
        if (mode == "aplicacion")
        {
            if (!CaptureSources.SupportsProcessLoopback)
                return ("sistema", "Todo el audio del sistema",
                    "Este Windows no permite grabar el audio de una sola aplicación; se grabará todo lo que suene en el equipo.");
            if (string.IsNullOrWhiteSpace(processName))
                return ("sistema", "Todo el audio del sistema",
                    "No hay una aplicación de reunión elegida; se grabará todo lo que suene en el equipo.");
            if (CaptureSources.FindProcessId(processName) is null)
                return ("sistema", "Todo el audio del sistema",
                    $"«{processName}» no está abierta; se grabará todo lo que suene en el equipo.");
            return ("aplicacion", $"Solo el audio de «{processName}»", null);
        }
        return ("sistema", "Todo el audio del sistema",
            "Se grabará todo lo que suene en el equipo (notificaciones y otras aplicaciones incluidas).");
    }

    public async Task StartAsync(RecordingOptions options)
    {
        if (State != RecorderState.Idle) throw new InvalidOperationException("Ya hay una grabación en curso.");
        var ffmpeg = _media.FindFfmpeg() ?? throw new InvalidOperationException(
            "Falta FFmpeg, el componente que codifica la grabación. Instálalo desde Ajustes › Diagnóstico.");
        _options = options;
        Directory.CreateDirectory(options.OutputFolder);

        try
        {
            _capturer = new ScreenCapturer(options.Video, Math.Max(options.Fps, 5));
            _capturer.Closed += () => _fatal ??= "La ventana que se estaba grabando se cerró.";
            _capturer.Start();
            _frame = new byte[_capturer.Width * _capturer.Height * 4];

            SetupMic(options);
            await SetupCallAsync(options);

            _encoder = new VideoEncoder(ffmpeg, _capturer.Width, _capturer.Height, options.Fps, TempPath("video.mkv"));
        }
        catch
        {
            await CleanupAsync();
            throw;
        }

        _stopRequested = false;
        _clock.Start();
        _mic?.Start();
        _call?.Start();
        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "Acta.Video", Priority = ThreadPriority.AboveNormal };
        _writerThread.Start();
        SetState(RecorderState.Recording);
        Log.Info($"Grabación iniciada: {options.Video.Display}; mic: {_mic?.Description ?? "sin micrófono"}; llamada: {_call?.Description ?? "sin audio"}");
    }

    private string TempPath(string name) => Path.Combine(_options!.OutputFolder, "~" + name);

    private void SetupMic(RecordingOptions options)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            MMDevice device;
            if (!string.IsNullOrEmpty(options.MicDeviceId))
            {
                try { device = en.GetDevice(options.MicDeviceId); }
                catch
                {
                    _warnings.Add("El micrófono elegido no está conectado; se usa el predeterminado de Windows.");
                    device = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                }
            }
            else device = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);

            var recorder = new WasapiRecorderBuilder().WithDevice(device).WithFormat(AudioTrack.TargetFormat).Build();
            _mic = new AudioTrack("mic", device.FriendlyName, recorder, TempPath("mic.wav"), _clock);
        }
        catch (Exception ex)
        {
            _warnings.Add($"No se pudo abrir el micrófono, así que tu voz no quedará grabada: {ex.Message}");
            Log.Warn($"Micrófono no disponible: {ex}");
        }
    }

    private async Task SetupCallAsync(RecordingOptions options)
    {
        var (mode, description, notice) = DescribeCallAudio(options.CallAudioMode, options.CallAudioProcess);
        if (notice is not null && options.CallAudioMode == "aplicacion") _warnings.Add(notice);

        if (mode == "aplicacion")
        {
            try
            {
                var pid = CaptureSources.FindProcessId(options.CallAudioProcess)!.Value;
                var recorder = await new WasapiRecorderBuilder()
                    .WithProcessLoopback(pid, ProcessLoopbackMode.IncludeTargetProcessTree)
                    .WithFormat(AudioTrack.TargetFormat).BuildAsync();
                _call = new AudioTrack("llamada", description, recorder, TempPath("llamada.wav"), _clock);
                _callAudio = "aplicacion:" + options.CallAudioProcess;
                return;
            }
            catch (Exception ex)
            {
                _warnings.Add($"No se pudo grabar solo el audio de «{options.CallAudioProcess}» ({ex.Message}); se graba todo el audio del sistema.");
                Log.Warn($"Loopback por proceso no disponible: {ex}");
            }
        }

        try
        {
            using var en = new MMDeviceEnumerator();
            MMDevice device;
            if (!string.IsNullOrEmpty(options.CallOutputDeviceId))
            {
                try { device = en.GetDevice(options.CallOutputDeviceId); }
                catch
                {
                    _warnings.Add("El dispositivo de salida elegido para la llamada no está conectado; se usa el predeterminado.");
                    device = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                }
            }
            else device = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            var recorder = new WasapiRecorderBuilder().WithDevice(device).WithLoopbackCapture().WithFormat(AudioTrack.TargetFormat).Build();
            _call = new AudioTrack("llamada", $"Todo el audio del sistema ({device.FriendlyName})", recorder, TempPath("llamada.wav"), _clock);
            _callAudio = "sistema";
        }
        catch (Exception ex)
        {
            _warnings.Add($"No se pudo grabar el audio de la llamada: {ex.Message}");
            Log.Warn($"Loopback del sistema no disponible: {ex}");
        }
    }

    // ---------- Bucle de video ----------

    private void WriterLoop()
    {
        var fps = _options!.Fps;
        byte[]? keySignature = null, previousSignature = null;
        double lastSignatureAt = -1, lastAutoCaptureAt = -100;
        var autoCount = 0;
        var waitedForFirstFrame = System.Diagnostics.Stopwatch.StartNew();

        while (!_stopRequested)
        {
            if (_fatal is not null) break;
            if (_encoder!.HasExited) { _fatal = "FFmpeg se detuvo inesperadamente: " + _encoder.ErrorLog; break; }

            var elapsed = _clock.Elapsed.TotalSeconds;
            var expected = (long)(elapsed * fps);
            if (_clock.IsRunning && _framesWritten < expected)
            {
                // Si aún no llegó ninguna imagen (ventana minimizada), se escribe negro tras una breve espera.
                var have = _capturer!.CopyLatest(_frame);
                if (!have && waitedForFirstFrame.ElapsedMilliseconds < 1500) { Thread.Sleep(10); continue; }
                try { _encoder.WriteFrame(_frame); }
                catch (IOException) { _fatal = "FFmpeg dejó de aceptar fotogramas: " + _encoder.ErrorLog; break; }
                _framesWritten++;

                if (_options.SuggestCaptures && have && elapsed - lastSignatureAt >= 1.0)
                {
                    lastSignatureAt = elapsed;
                    var signature = ScreenCapturer.Signature(_frame, _capturer.Width, _capturer.Height);
                    if (keySignature is null) keySignature = signature;
                    else if (previousSignature is not null && autoCount < 60 && elapsed - lastAutoCaptureAt >= 8 &&
                             ScreenCapturer.SignatureDistance(signature, keySignature) > 0.22 &&
                             ScreenCapturer.SignatureDistance(signature, previousSignature) < 0.02)
                    {
                        // La pantalla cambió respecto a la última captura y lleva un segundo estable.
                        keySignature = signature;
                        lastAutoCaptureAt = elapsed;
                        autoCount++;
                        SaveCapture(elapsed, CaptureOriginNames.ScreenChange, null, (byte[])_frame.Clone());
                    }
                    previousSignature = signature;
                }
                continue;
            }
            Thread.Sleep(4);
        }

        if (_fatal is not null && !_stopRequested)
        {
            var reason = _fatal;
            Log.Warn("Grabación interrumpida: " + reason);
            _ = Task.Run(() => Interrupted?.Invoke(reason));
        }
    }

    private static class CaptureOriginNames
    {
        public const string Mark = Data.CaptureOrigin.Mark;
        public const string ScreenChange = Data.CaptureOrigin.ScreenChange;
    }

    private void SaveCapture(double t, string origin, string? note, byte[] frame)
    {
        var prefix = origin == CaptureOriginNames.Mark ? "marca" : "auto";
        var path = Path.Combine(_options!.OutputFolder, "capturas", $"{prefix}-{(int)t:00000}-{(int)(t * 10 % 10)}.png");
        lock (_gate) _captures.Add(new RecordedCapture(t, path, origin, note));
        var (w, h) = (_capturer!.Width, _capturer.Height);
        _pendingSaves.Add(Task.Run(async () =>
        {
            try { await ScreenCapturer.SavePngAsync(frame, w, h, path); }
            catch (Exception ex) { Log.Warn($"No se pudo guardar la captura {path}: {ex.Message}"); }
        }));
    }

    private readonly System.Collections.Concurrent.ConcurrentBag<Task> _pendingSaves = [];

    // ---------- Controles ----------

    public void Pause()
    {
        if (State != RecorderState.Recording) return;
        _clock.Pause();
        SetState(RecorderState.Paused);
    }

    public void Resume()
    {
        if (State != RecorderState.Paused) return;
        _clock.Resume();
        SetState(RecorderState.Recording);
    }

    /// <summary>Marca el momento actual como importante y guarda la imagen de ese instante.</summary>
    public double Mark(string? note = null)
    {
        if (State is not (RecorderState.Recording or RecorderState.Paused)) return 0;
        var t = _clock.Elapsed.TotalSeconds;
        lock (_gate) _marks.Add((t, note));
        var frame = new byte[_frame.Length];
        if (_capturer!.CopyLatest(frame)) SaveCapture(t, CaptureOriginNames.Mark, note, frame);
        return t;
    }

    /// <summary>Detiene la grabación y genera video.mp4 y audio.m4a en la carpeta de la reunión.</summary>
    public async Task<RecordingResult> StopAsync()
    {
        if (State is RecorderState.Idle or RecorderState.Finishing) throw new InvalidOperationException("No hay una grabación en curso.");
        SetState(RecorderState.Finishing);
        _clock.Pause();
        var duration = _clock.Elapsed;
        _stopRequested = true;
        _writerThread?.Join(TimeSpan.FromSeconds(10));

        var options = _options!;
        var encoderExit = _encoder is null ? -1 : await _encoder.FinishAsync();
        if (encoderExit != 0) _warnings.Add("FFmpeg terminó con errores al cerrar el video: " + _encoder?.ErrorLog.Trim());

        _mic?.Finish(duration);
        _call?.Finish(duration);
        _capturer?.Dispose();
        await Task.WhenAll(_pendingSaves);

        var tracks = new List<(string Path, double Gain)>();
        if (_mic is { Error: null }) tracks.Add((_mic.WavPath, MediaTools.GainForPeak(_mic.Peak)));
        else if (_mic?.Error is { } micError) _warnings.Add("El micrófono dejó de grabar: " + micError);
        if (_call is { Error: null }) tracks.Add((_call.WavPath, MediaTools.GainForPeak(_call.Peak)));
        else if (_call?.Error is { } callError) _warnings.Add("El audio de la llamada dejó de grabarse: " + callError);

        var video = Path.Combine(options.OutputFolder, "video.mp4");
        var audio = Path.Combine(options.OutputFolder, "audio.m4a");
        var rawVideo = TempPath("video.mkv");
        string? videoOut = null, audioOut = null;
        if (File.Exists(rawVideo) && new FileInfo(rawVideo).Length > 0)
        {
            var mux = await _media.MuxAsync(rawVideo, tracks, video, audio);
            if (mux.Ok)
            {
                videoOut = video;
                audioOut = tracks.Count > 0 && File.Exists(audio) ? audio : null;
            }
            else _warnings.Add("No se pudo unir el video con el audio: " + mux.Tail);
        }
        else _warnings.Add("No se generó video: FFmpeg no escribió ningún fotograma.");

        var result = new RecordingResult
        {
            Folder = options.OutputFolder, VideoPath = videoOut, AudioPath = audioOut, Duration = duration.TotalSeconds,
            Captures = _captures.Where(c => File.Exists(c.Path)).OrderBy(c => c.T).ToList(), Marks = [.. _marks],
            CallAudio = _call is null ? "ninguno" : _callAudio,
            MicRecorded = _mic is { Error: null }, CallRecorded = _call is { Error: null },
            MicPeak = _mic?.Peak ?? 0, CallPeak = _call?.Peak ?? 0,
            VideoFrames = _framesWritten, Warnings = [.. _warnings],
        };

        // Los intermedios solo se borran si el resultado final existe; si algo falló, se conservan.
        if (videoOut is not null)
            foreach (var tmp in new[] { rawVideo, _mic?.WavPath, _call?.WavPath })
                if (tmp is not null) try { File.Delete(tmp); } catch { }

        await CleanupAsync();
        Log.Info($"Grabación terminada: {result.Duration:0.0}s, {result.VideoFrames} fotogramas, mic {result.MicPeak:0.00}, llamada {result.CallPeak:0.00}");
        return result;
    }

    private void SetState(RecorderState state)
    {
        State = state;
        StateChanged?.Invoke();
    }

    private Task CleanupAsync()
    {
        try { _capturer?.Dispose(); } catch { }
        try { _encoder?.Dispose(); } catch { }
        try { _mic?.Dispose(); } catch { }
        try { _call?.Dispose(); } catch { }
        _capturer = null; _encoder = null; _mic = null; _call = null;
        SetState(RecorderState.Idle);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _stopRequested = true;
        _writerThread?.Join(TimeSpan.FromSeconds(3));
        await CleanupAsync();
    }
}
