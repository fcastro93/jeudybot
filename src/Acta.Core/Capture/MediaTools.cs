using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Acta.Core.Capture;

public sealed record FfmpegResult(int ExitCode, string Log)
{
    public bool Ok => ExitCode == 0;
    public string Tail => string.Join(Environment.NewLine, Log.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).TakeLast(6));
}

/// <summary>
/// Envoltorio de FFmpeg: codificación de la grabación, mezcla de audio, capturas y clips.
/// FFmpeg es un componente que el asistente de primer inicio descarga o reutiliza.
/// </summary>
public sealed partial class MediaTools(AppPaths paths, SettingsStore settings)
{
    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Ruta de ffmpeg.exe: la configurada, la descargada por la app o la del PATH.</summary>
    public string? FindFfmpeg()
    {
        var configured = settings.Current.FfmpegPath;
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        try
        {
            if (Directory.Exists(paths.FfmpegDir))
            {
                var local = Directory.EnumerateFiles(paths.FfmpegDir, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (local is not null) return local;
            }
        }
        catch { /* carpeta inaccesible */ }
        return FindInPath("ffmpeg.exe");
    }

    public static string? FindInPath(string exe)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim().Trim('"'), exe);
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* entrada de PATH no válida */ }
        }
        return null;
    }

    public bool IsAvailable => FindFfmpeg() is not null;

    public async Task<FfmpegResult> RunAsync(IEnumerable<string> args, CancellationToken ct = default)
    {
        var exe = FindFfmpeg() ?? throw new InvalidOperationException("FFmpeg no está instalado. Instálalo desde Ajustes › Diagnóstico.");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-nostdin");
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)!;
        var log = new StringBuilder();
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (log) log.AppendLine(e.Data); };
        p.OutputDataReceived += (_, _) => { };
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        p.WaitForExit();
        return new FfmpegResult(p.ExitCode, log.ToString());
    }

    public async Task<string?> VersionAsync(CancellationToken ct = default)
    {
        try
        {
            var exe = FindFfmpeg();
            if (exe is null) return null;
            var psi = new ProcessStartInfo(exe, "-version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi)!;
            var first = await p.StandardOutput.ReadLineAsync(ct);
            await p.WaitForExitAsync(ct);
            var m = Regex.Match(first ?? "", @"ffmpeg version (\S+)");
            return m.Success ? m.Groups[1].Value : first;
        }
        catch { return null; }
    }

    [GeneratedRegex(@"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)")]
    private static partial Regex DurationRegex();

    /// <summary>Duración en segundos de un archivo de audio o video.</summary>
    public async Task<double?> DurationAsync(string file, CancellationToken ct = default)
    {
        var r = await RunAsync(["-i", file], ct);
        var m = DurationRegex().Match(r.Log);
        if (!m.Success) return null;
        return int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 +
               double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>¿El archivo tiene pista de video y de audio?</summary>
    public async Task<(bool Video, bool Audio)> StreamsAsync(string file, CancellationToken ct = default)
    {
        var r = await RunAsync(["-i", file], ct);
        return (Regex.IsMatch(r.Log, @"Stream #\d+:\d+.*: Video:"), Regex.IsMatch(r.Log, @"Stream #\d+:\d+.*: Audio:"));
    }

    /// <summary>Volumen medio y máximo en dB (−91 ≈ silencio digital).</summary>
    public async Task<(double Mean, double Max)?> VolumeAsync(string file, CancellationToken ct = default)
    {
        var r = await RunAsync(["-i", file, "-vn", "-af", "volumedetect", "-f", "null", "-"], ct);
        var mean = Regex.Match(r.Log, @"mean_volume:\s*(-?[\d\.]+|-inf) dB");
        var max = Regex.Match(r.Log, @"max_volume:\s*(-?[\d\.]+|-inf) dB");
        if (!mean.Success || !max.Success) return null;
        static double P(string s) => s == "-inf" ? -91 : double.Parse(s, CultureInfo.InvariantCulture);
        return (P(mean.Groups[1].Value), P(max.Groups[1].Value));
    }

    /// <summary>Extrae un fotograma del video en el segundo indicado.</summary>
    public async Task<bool> ExtractFrameAsync(string video, double seconds, string outputPng, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPng)!);
        var r = await RunAsync(["-ss", F(Math.Max(0, seconds)), "-i", video, "-frames:v", "1", "-y", outputPng], ct);
        if (r.Ok && File.Exists(outputPng) && new FileInfo(outputPng).Length > 0) return true;
        Log.Warn($"No se pudo extraer el fotograma {seconds:0.0}s: {r.Tail}");
        return false;
    }

    /// <summary>Exporta un clip [inicio, fin] recodificando para que el corte sea exacto.</summary>
    public async Task<FfmpegResult> ExportClipAsync(string source, double start, double end, string output, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var isAudioOnly = Path.GetExtension(output).Equals(".m4a", StringComparison.OrdinalIgnoreCase);
        var args = new List<string> { "-ss", F(Math.Max(0, start)), "-i", source, "-t", F(Math.Max(0.2, end - start)) };
        if (isAudioOnly) args.AddRange(["-vn", "-c:a", "aac", "-b:a", "128k"]);
        else args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart"]);
        args.AddRange(["-y", output]);
        return await RunAsync(args, ct);
    }

    /// <summary>Convierte cualquier audio a WAV mono de 16 kHz, el formato que espera Whisper.</summary>
    public async Task<FfmpegResult> ToWhisperWavAsync(string input, string outputWav, CancellationToken ct = default) =>
        await RunAsync(["-i", input, "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "-y", outputWav], ct);

    /// <summary>
    /// Une el video sin audio con las pistas de micrófono y de llamada. Genera video.mp4 (video +
    /// mezcla) y audio.m4a (solo la mezcla) para poder borrar uno conservando el otro.
    /// Cada pista lleva su ganancia: el audio capturado del sistema llega atenuado por el volumen
    /// de salida de Windows, así que se compensa para que ambas voces se oigan.
    /// </summary>
    public async Task<FfmpegResult> MuxAsync(string videoOnly, IReadOnlyList<(string Path, double Gain)> audioTracks, string outputMp4, string outputM4a, CancellationToken ct = default)
    {
        var args = new List<string> { "-i", videoOnly };
        foreach (var a in audioTracks) { args.Add("-i"); args.Add(a.Path); }
        if (audioTracks.Count == 0)
        {
            args.AddRange(["-map", "0:v", "-c:v", "copy", "-movflags", "+faststart", "-y", outputMp4]);
            return await RunAsync(args, ct);
        }
        var filter = new StringBuilder();
        for (var i = 0; i < audioTracks.Count; i++)
            filter.Append($"[{i + 1}:a]volume={F(audioTracks[i].Gain)}[g{i}];");
        if (audioTracks.Count == 1) filter.Append("[g0]");
        else
        {
            for (var i = 0; i < audioTracks.Count; i++) filter.Append($"[g{i}]");
            filter.Append($"amix=inputs={audioTracks.Count}:duration=longest:dropout_transition=0:normalize=0,");
        }
        if (audioTracks.Count == 1) filter.Append("alimiter=limit=0.95,aresample=48000,asplit=2[a1][a2]");
        else filter.Append("alimiter=limit=0.95,aresample=48000,asplit=2[a1][a2]");
        args.AddRange(["-filter_complex", filter.ToString(),
            "-map", "0:v", "-map", "[a1]", "-c:v", "copy", "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", "-y", outputMp4,
            "-map", "[a2]", "-vn", "-c:a", "aac", "-b:a", "96k", "-y", outputM4a]);
        return await RunAsync(args, ct);
    }

    /// <summary>Ganancia que lleva el pico de una pista a ~0,6; no amplifica pistas que solo tienen ruido de fondo.</summary>
    public static double GainForPeak(float peak) => peak < 0.005f ? 1 : Math.Clamp(0.6 / peak, 1, 30);
}

/// <summary>Proceso de FFmpeg que recibe fotogramas BGRA por la entrada estándar y escribe H.264.</summary>
public sealed class VideoEncoder : IDisposable
{
    private readonly Process _process;
    private readonly Stream _stdin;
    private readonly StringBuilder _log = new();

    public VideoEncoder(string ffmpegExe, int width, int height, int fps, string outputFile)
    {
        var psi = new ProcessStartInfo(ffmpegExe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true,
        };
        // Matroska como contenedor intermedio: si la app se cierra de golpe, lo grabado sigue siendo legible.
        string[] args =
        [
            "-hide_banner", "-loglevel", "warning",
            "-f", "rawvideo", "-pix_fmt", "bgr0", "-video_size", $"{width}x{height}", "-framerate", fps.ToString(), "-i", "pipe:0",
            "-vf", "scale='min(1920,iw)':-2:flags=bicubic,format=yuv420p",
            // Calidad constante con tope: una pantalla quieta ocupa muy poco y una con mucho movimiento no pasa de ~1 GB por hora.
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "26", "-maxrate", "2200k", "-bufsize", "4400k", "-g", (fps * 2).ToString(), "-y", outputFile,
        ];
        foreach (var a in args) psi.ArgumentList.Add(a);
        _process = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar FFmpeg.");
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_log) _log.AppendLine(e.Data); };
        _process.BeginErrorReadLine();
        _stdin = _process.StandardInput.BaseStream;
    }

    public bool HasExited => _process.HasExited;
    public string ErrorLog { get { lock (_log) return _log.ToString(); } }

    public void WriteFrame(byte[] bgra) => _stdin.Write(bgra, 0, bgra.Length);

    /// <summary>Cierra la entrada y espera a que FFmpeg termine de escribir el archivo.</summary>
    public async Task<int> FinishAsync()
    {
        try { _stdin.Flush(); _stdin.Close(); } catch { }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await _process.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { _process.Kill(true); } catch { } return -1; }
        return _process.ExitCode;
    }

    public void Dispose()
    {
        try { if (!_process.HasExited) _process.Kill(true); } catch { }
        _process.Dispose();
    }
}
