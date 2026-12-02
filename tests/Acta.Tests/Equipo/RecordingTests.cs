using System.Diagnostics;
using Acta.Core.Capture;

namespace Acta.Tests.Equipo;

/// <summary>
/// Grabación real en este equipo: pantalla, micrófono y audio de la llamada. Durante unos segundos
/// suena un tono de prueba a bajo volumen que hace de «voz de la reunión».
/// </summary>
[Trait(Categories.Trait, Categories.Machine)]
[Collection("Equipo")]
public class RecordingTests(ITestOutputHelper output)
{
    /// <summary>Reproduce un tono en un proceso aparte (como haría la app de reunión).</summary>
    internal static async Task<Process> PlayToneAsync(MediaTools media, string folder, int seconds)
    {
        var tone = Path.Combine(folder, "tono.wav");
        var r = await media.RunAsync(["-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}", "-af", "volume=2.0", "-ar", "48000", "-ac", "2", "-y", tone]);
        Assert.True(r.Ok, r.Tail);
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add($"(New-Object System.Media.SoundPlayer '{tone}').PlaySync()");
        return Process.Start(psi)!;
    }

    [Theory]
    [InlineData("sistema")]
    [InlineData("aplicacion")]
    public async Task Graba_pantalla_microfono_y_audio_de_llamada(string callMode)
    {
        using var env = new TestEnvironment();
        Assert.SkipUnless(env.Media.IsAvailable, "FFmpeg no está instalado en este equipo.");
        Assert.SkipUnless(CaptureSources.IsCaptureSupported(), "Este Windows no admite Windows.Graphics.Capture.");
        var monitor = CaptureSources.Monitors().FirstOrDefault();
        Assert.SkipWhen(monitor is null, "No hay pantalla (sesión sin escritorio).");

        var folder = Path.Combine(env.Recordings, "prueba-" + callMode);
        Directory.CreateDirectory(folder);
        using var player = await PlayToneAsync(env.Media, env.Root, 6);
        // Se espera a que el reproductor esté sonando de verdad: puede haber otros procesos «powershell»
        // abiertos, y la app elige el que tiene una sesión de audio activa.
        for (var i = 0; i < 40 && !CaptureSources.AudioApps().Any(a => a.Playing && a.ProcessId == (uint)player.Id); i++)
            await Task.Delay(150);

        await using var recorder = new MeetingRecorder(env.Media);
        await recorder.StartAsync(new RecordingOptions
        {
            Video = new ResolvedVideoSource("monitor", monitor!.Handle, monitor.Display),
            OutputFolder = folder,
            CallAudioMode = callMode,
            CallAudioProcess = "powershell",
            Fps = 10,
        });
        using (var en = new NAudio.CoreAudioApi.MMDeviceEnumerator())
        using (var dev = en.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia))
            output.WriteLine($"Volumen maestro de salida: {dev.AudioEndpointVolume.MasterVolumeLevelScalar:0.00}, silenciado: {dev.AudioEndpointVolume.Mute}");
        output.WriteLine($"Video: {recorder.VideoDescription}");
        output.WriteLine($"Micrófono: {recorder.MicDescription ?? "(ninguno)"}");
        output.WriteLine($"Llamada: {recorder.CallDescription ?? "(ninguna)"}");

        await Task.Delay(1500);
        var markAt = recorder.Mark("momento de prueba");
        await Task.Delay(1000);
        recorder.Pause();
        await Task.Delay(1000); // la pausa no debe contar en la duración
        recorder.Resume();
        await Task.Delay(1500);
        var result = await recorder.StopAsync();
        try { if (!player.HasExited) player.Kill(); } catch { }

        foreach (var w in result.Warnings) output.WriteLine("Aviso: " + w);
        output.WriteLine($"Duración {result.Duration:0.00}s, {result.VideoFrames} fotogramas, pico mic {result.MicPeak:0.000}, pico llamada {result.CallPeak:0.000}, llamada: {result.CallAudio}");

        Assert.NotNull(result.VideoPath);
        Assert.True(File.Exists(result.VideoPath));
        Assert.InRange(result.Duration, 3.5, 4.8);
        Assert.InRange(result.VideoFrames, 35, 48);

        var (hasVideo, hasAudio) = await env.Media.StreamsAsync(result.VideoPath!);
        Assert.True(hasVideo, "El MP4 no tiene pista de video.");
        var duration = await env.Media.DurationAsync(result.VideoPath!);
        Assert.NotNull(duration);
        Assert.InRange(duration!.Value, result.Duration - 0.5, result.Duration + 0.5);

        // Audio de la llamada: el tono debe haberse grabado.
        Assert.True(result.CallRecorded, "No se grabó la pista de la llamada.");
        Assert.True(result.CallPeak > 0.01, $"La pista de la llamada está en silencio (pico {result.CallPeak}).");
        Assert.StartsWith(callMode == "aplicacion" ? "aplicacion:" : "sistema", result.CallAudio);
        Assert.True(hasAudio, "El MP4 no tiene pista de audio.");
        Assert.NotNull(result.AudioPath);
        var volume = await env.Media.VolumeAsync(result.AudioPath!);
        Assert.NotNull(volume);
        output.WriteLine($"Mezcla final: media {volume!.Value.Mean:0.0} dB, máximo {volume.Value.Max:0.0} dB");
        Assert.True(volume.Value.Max > -40, "La mezcla final está en silencio.");

        // Micrófono: si el equipo tiene uno, su pista tiene que existir (el nivel depende del ambiente).
        if (CaptureSources.Microphones().Count > 0) Assert.True(result.MicRecorded, "Hay micrófono pero no se grabó su pista.");

        // La marca genera su captura.
        var mark = Assert.Single(result.Captures, c => c.Origin == Acta.Core.Data.CaptureOrigin.Mark);
        Assert.InRange(mark.T, markAt - 0.01, markAt + 0.01);
        Assert.True(new FileInfo(mark.Path).Length > 1000);

        // Los intermedios se limpian.
        Assert.Empty(Directory.GetFiles(folder, "~*"));
    }
}
