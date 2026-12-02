using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Acta.Core.Capture;

/// <summary>Reloj de la grabación: avanza solo mientras se graba (se detiene en las pausas).</summary>
public sealed class RecordingClock
{
    private readonly Stopwatch _sw = new();
    public void Start() => _sw.Start();
    public void Pause() => _sw.Stop();
    public void Resume() => _sw.Start();
    public bool IsRunning => _sw.IsRunning;
    public TimeSpan Elapsed => _sw.Elapsed;
}

/// <summary>
/// Una pista de audio (micrófono o llamada) escrita en WAV y alineada con el reloj de la grabación:
/// WASAPI no entrega datos cuando nada suena, así que los huecos se rellenan con silencio para que
/// el audio no se adelante respecto al video.
/// </summary>
public sealed class AudioTrack : IDisposable
{
    public static readonly WaveFormat TargetFormat = new(48000, 16, 2);

    private readonly WasapiRecorder _recorder;
    private readonly WaveFileWriter _writer;
    private readonly RecordingClock _clock;
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _stopped = new(false);
    private readonly int _bytesPerSecond;
    private readonly int _blockAlign;
    private readonly bool _isFloat;
    private long _written;
    private bool _finished;
    private float _recentPeak;

    public AudioTrack(string name, string description, WasapiRecorder recorder, string wavPath, RecordingClock clock)
    {
        Name = name;
        Description = description;
        WavPath = wavPath;
        _recorder = recorder;
        _clock = clock;
        var format = recorder.WaveFormat;
        _bytesPerSecond = format.AverageBytesPerSecond;
        _blockAlign = format.BlockAlign;
        _isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
                   (format is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));
        BitsPerSample = format.BitsPerSample;
        _writer = new WaveFileWriter(wavPath, format);
        _recorder.DataAvailable += OnData;
        _recorder.RecordingStopped += (_, e) =>
        {
            if (e.Exception is not null) Error = e.Exception.Message;
            _stopped.Set();
        };
    }

    public string Name { get; }
    /// <summary>Qué se graba, en palabras del usuario ("Micrófono (USB)", "Audio de ms-teams", "Todo el audio del sistema").</summary>
    public string Description { get; }
    public string WavPath { get; }
    public int BitsPerSample { get; }
    /// <summary>Nivel máximo registrado en toda la grabación (0–1).</summary>
    public float Peak { get; private set; }
    /// <summary>Bytes de audio real recibidos del dispositivo (sin contar el silencio de relleno).</summary>
    public long CapturedBytes { get; private set; }
    public string? Error { get; private set; }

    /// <summary>Nivel reciente (0–1) para el medidor; se reinicia al leerlo.</summary>
    public float TakeLevel()
    {
        lock (_gate) { var p = _recentPeak; _recentPeak = 0; return p; }
    }

    public void Start() => _recorder.StartRecording();

    private void OnData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        if (buffer.Length == 0) return;
        var peak = (flags & AudioClientBufferFlags.Silent) != 0 ? 0f : PeakOf(buffer);
        lock (_gate)
        {
            if (peak > _recentPeak) _recentPeak = peak;
            if (_finished || !_clock.IsRunning) return;
            if (peak > Peak) Peak = peak;
            CapturedBytes += buffer.Length;

            var expectedEnd = Align((long)(_clock.Elapsed.TotalSeconds * _bytesPerSecond));
            var expectedStart = expectedEnd - buffer.Length;
            var tolerance = _bytesPerSecond / 5;
            if (_written < expectedStart - tolerance) WriteSilence(expectedStart - _written);
            else if (_written > expectedEnd + _bytesPerSecond) return; // muy adelantado: se descarta
            _writer.Write(buffer);
            _written += buffer.Length;
        }
    }

    private long Align(long bytes) => bytes - bytes % _blockAlign;

    private void WriteSilence(long bytes)
    {
        bytes = Align(bytes);
        if (bytes <= 0) return;
        Span<byte> zeros = stackalloc byte[4096];
        zeros.Clear();
        var remaining = bytes;
        while (remaining > 0)
        {
            var n = (int)Math.Min(zeros.Length, remaining);
            _writer.Write(zeros[..n]);
            remaining -= n;
        }
        _written += bytes;
    }

    private float PeakOf(ReadOnlySpan<byte> buffer)
    {
        float peak = 0;
        if (_isFloat && BitsPerSample == 32)
        {
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(buffer);
            for (var i = 0; i < samples.Length; i += 2) { var v = Math.Abs(samples[i]); if (v > peak) peak = v; }
        }
        else if (BitsPerSample == 16)
        {
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(buffer);
            for (var i = 0; i < samples.Length; i += 2) { var v = Math.Abs(samples[i] / 32768f); if (v > peak) peak = v; }
        }
        return Math.Min(1f, peak);
    }

    /// <summary>Detiene la captura y completa la pista con silencio hasta la duración total.</summary>
    public void Finish(TimeSpan duration)
    {
        try { _recorder.StopRecording(); } catch { }
        _stopped.Wait(TimeSpan.FromSeconds(3));
        lock (_gate)
        {
            if (_finished) return;
            _finished = true;
            var target = Align((long)(duration.TotalSeconds * _bytesPerSecond));
            if (_written < target) WriteSilence(target - _written);
            _writer.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_finished) { _finished = true; try { _writer.Dispose(); } catch { } }
        }
        try { _recorder.Dispose(); } catch { }
        _stopped.Dispose();
    }
}
