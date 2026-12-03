using System.Diagnostics;
using Acta.Core.Ai;
using Acta.Core.Assistant;
using Acta.Core.Capture;
using Acta.Core.Data;
using Acta.Core.Indexing;
using Acta.Core.Meetings;
using Acta.Core.Setup;
using Acta.Core.Voice;

namespace Acta.Tests.Equipo;

/// <summary>Utilidades de las pruebas que usan el hardware y los modelos de este equipo.</summary>
internal static class Machine
{
    public const string WhisperModel = "ggml-small-q5_1.bin";
    private static readonly string Cache = Path.Combine(Path.GetTempPath(), "acta-pruebas-cache", "whisper");

    /// <summary>
    /// Deja listo el modelo de transcripción en la carpeta de datos de la prueba. La primera vez lo
    /// descarga con el instalador de la app (190 MB) y lo guarda en una caché temporal del equipo.
    /// </summary>
    public static async Task UseWhisperAsync(ExampleApp app, ITestOutputHelper output)
    {
        var cached = Path.Combine(Cache, WhisperModel);
        var target = app.Services.Transcriber.ModelPath(WhisperModel);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(cached)) File.Copy(cached, target, overwrite: true);
        else
        {
            output.WriteLine($"Descargando {WhisperModel} con el instalador de la app…");
            var sw = Stopwatch.StartNew();
            await app.Services.Setup.InstallWhisperModelAsync(WhisperModel, null);
            output.WriteLine($"Descargado y verificado en {sw.Elapsed.TotalSeconds:0} s.");
            Directory.CreateDirectory(Cache);
            File.Copy(target, cached, overwrite: true);
        }
        app.Services.Settings.Update(s => s.WhisperModel = WhisperModel);
        Assert.True(app.Services.Transcriber.IsReady);
    }

    /// <summary>Dice una frase con la voz local y devuelve lo que entiende el modelo de transcripción.</summary>
    public static async Task<string> SpeakAndTranscribeAsync(ExampleApp app, string phrase)
    {
        var spoken = app.Env.Paths.NewTempFile(".wav");
        var wav16 = app.Env.Paths.NewTempFile(".wav");
        await app.Services.Speech.SynthesizeAsync(phrase, spoken);
        AudioConvert.ToWhisperWav(spoken, wav16);
        var segments = await app.Services.Transcriber.TranscribeWavAsync(wav16, null, "Trabajo con: Ana Morales, Portal de facturación.");
        return string.Join(" ", segments.Select(s => s.Text.Trim())).Trim();
    }
}

/// <summary>Recorridos completos con los componentes reales de este equipo (sin Ollama: resultados deterministas).</summary>
[Trait(Categories.Trait, Categories.Machine)]
[Collection("Equipo")]
public class JourneyTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Dictado_y_consulta_de_una_tarea_por_voz()
    {
        using var app = await new ExampleApp().IndexAsync();
        Assert.SkipUnless(app.Services.Speech.IsReady, "Este equipo no tiene una voz local en español.");
        await Machine.UseWhisperAsync(app, output);
        var (report, _) = app.ImportTasks();

        // Prueba funcional del asistente de instalación: frase conocida → transcripción.
        var check = await app.Services.Setup.TestTranscriptionAsync();
        output.WriteLine($"Prueba de transcripción: {check.Summary} «{check.Detail}»");
        Assert.True(check.Ok, check.Summary);

        // Dictado: «Crea una tarea para revisar el informe del cliente Ana el viernes».
        var heard = await Machine.SpeakAndTranscribeAsync(app, "Crea una tarea para revisar el informe del cliente Ana el viernes.");
        output.WriteLine("Dictado entendido: " + heard);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var draft = await app.Services.Dictation.ParseAsync(heard, app.Services.Tasks.All(), null, today);
        output.WriteLine("Borrador: " + draft.Describe(today, app.Services.Tasks.All()));
        Assert.Equal("crear", draft.Action);
        Assert.Contains("revisar el informe", SpanishText.Normalize(draft.Title));
        Assert.Equal("Ana Morales", draft.Client);
        Assert.Equal(DayOfWeek.Friday, draft.DueDate!.Value.DayOfWeek);
        Assert.Empty(draft.Questions);
        var id = Acta.Core.Tasks.DictationParser.Apply(draft, app.Services.Tasks);
        Assert.NotNull(app.Services.Tasks.Get(id));

        // Consulta por voz sobre la tarea y repregunta.
        var thread = app.Services.Chat.ThreadFor(report.Id);
        var question = await Machine.SpeakAndTranscribeAsync(app, "¿Qué cambió en el punto A?");
        output.WriteLine("Pregunta entendida: " + question);
        var (_, reply) = app.Services.Assistant.Send(thread.Id, question, "voz");
        await app.Services.Assistant.WhenIdleAsync();
        var answer = app.Services.Chat.Get(reply.Id)!;
        output.WriteLine("Respuesta: " + answer.Text);
        Assert.Contains(answer.Data<AnswerData>()!.Sources, s => s.Citation.StartsWith(".bitacora/2026-11-16-informe-punto-a.md"));

        var followUp = await Machine.SpeakAndTranscribeAsync(app, "¿Por qué se hizo así?");
        output.WriteLine("Repregunta entendida: " + followUp);
        (_, reply) = app.Services.Assistant.Send(thread.Id, followUp, "voz");
        await app.Services.Assistant.WhenIdleAsync();
        var why = app.Services.Chat.Get(reply.Id)!;
        output.WriteLine("Respuesta: " + why.Text);
        Assert.Contains(why.Data<AnswerData>()!.Sources, s => s.Class == ChunkClass.Reason);

        // La respuesta se puede decir con la voz local (se genera el audio sin reproducirlo).
        var wav = app.Env.Paths.NewTempFile(".wav");
        await app.Services.Speech.SynthesizeAsync(SpeechService.CleanForSpeech(why.Text), wav);
        Assert.True(new FileInfo(wav).Length > 20_000);
        output.WriteLine($"Voz local: {app.Services.Speech.ActiveVoice()?.Display}");
    }

    [Fact]
    public async Task La_voz_local_suena_por_la_salida_elegida_y_se_puede_pausar_y_detener()
    {
        using var app = new ExampleApp();
        var speech = app.Services.Speech;
        Assert.SkipUnless(speech.IsReady, "Este equipo no tiene una voz local en español.");
        Assert.SkipWhen(CaptureSources.Outputs().Count == 0, "No hay salida de audio.");

        async Task WaitForAsync(SpeechState state)
        {
            for (var i = 0; i < 100 && speech.State != state; i++) await Task.Delay(50);
            Assert.Equal(state, speech.State);
        }

        // Lee, se pausa (no avanza), continúa y termina sola.
        var sw = Stopwatch.StartNew();
        var speaking = speech.SpeakAsync("Hola, soy la voz de Acta. Esta es una prueba corta.");
        await WaitForAsync(SpeechState.Speaking);
        speech.Pause();
        Assert.Equal(SpeechState.Paused, speech.State);
        await Task.Delay(500);
        Assert.False(speaking.IsCompleted, "En pausa la lectura no debe terminar.");
        speech.Resume();
        Assert.Equal(SpeechState.Speaking, speech.State);
        await speaking.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.Equal(SpeechState.Idle, speech.State);
        output.WriteLine($"Frase completa con {speech.ActiveVoice()!.Display} en {sw.Elapsed.TotalSeconds:0.0} s (incluye 0,5 s de pausa)");
        Assert.True(sw.Elapsed.TotalSeconds > 2.5, "La frase terminó demasiado pronto para haberse reproducido entera.");

        // Detener corta la lectura en el acto.
        sw.Restart();
        var interrupted = speech.SpeakAsync("Esta otra frase es bastante más larga, pero se interrumpe mucho antes de terminar porque el usuario pulsa detener.");
        await WaitForAsync(SpeechState.Speaking);
        speech.Stop();
        await interrupted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(SpeechState.Idle, speech.State);
        Assert.True(sw.Elapsed.TotalSeconds < 3, "Detener no cortó la lectura.");

        // Una lectura larga se prepara por partes y suena seguida: no pasa por «parada» entre una y otra.
        speech.PartLength = 30;
        var idles = 0;
        speech.StateChanged += () => { if (speech.State == SpeechState.Idle) idles++; };
        var wavsBefore = Directory.GetFiles(app.Env.Paths.Temp, "*.wav").Length;
        sw.Restart();
        await speech.SpeakAsync("El control **10.2.1** sigue abierto. Falta la evidencia. Y nada más.").WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        output.WriteLine($"Lectura en tres partes: {sw.Elapsed.TotalSeconds:0.0} s, paradas: {idles}");
        Assert.Equal(1, idles);
        Assert.Equal(SpeechState.Idle, speech.State);
        Assert.True(sw.Elapsed.TotalSeconds > 3, "Las tres partes terminaron demasiado pronto para haberse reproducido.");
        Assert.Equal(wavsBefore, Directory.GetFiles(app.Env.Paths.Temp, "*.wav").Length);
    }

    [Fact]
    public void El_microfono_elegido_se_abre_y_graba()
    {
        using var env = new TestEnvironment();
        Assert.SkipWhen(CaptureSources.Microphones().Count == 0, "No hay micrófono.");
        using var mic = new MicRecorder();
        mic.Start(null);
        Thread.Sleep(1200);
        var file = mic.Stop(env.Paths.NewTempFile(".wav"));
        output.WriteLine($"Micrófono: {mic.DeviceName}, pico {mic.Peak:0.000}");
        Assert.NotNull(file);
        Assert.True(new FileInfo(file!).Length > 20_000, "El micrófono no entregó audio.");
    }

    [Fact]
    public async Task Grabacion_manual_desde_la_app_con_marca_y_pausa()
    {
        using var app = new ExampleApp();
        var s = app.Services;
        Assert.SkipUnless(s.Media.IsAvailable, "FFmpeg no está instalado.");
        var monitor = CaptureSources.Monitors().FirstOrDefault();
        Assert.SkipWhen(monitor is null, "No hay pantalla.");
        s.Settings.Update(x => x.VideoSource = CaptureSources.ToSetting(monitor!));

        var meeting = s.MeetingService.Prepare(new Meeting { Title = "Revisión del incidente", Kind = MeetingKind.Incident, Incident = "INC-204" });
        var readiness = await s.Recording.StartAsync(meeting.Id);
        Assert.True(readiness.Ready, string.Join(" ", readiness.Missing));
        output.WriteLine($"Video: {readiness.VideoDescription} | Voz propia: {readiness.MicDescription} | Voz de la reunión: {readiness.CallDescription}");
        foreach (var n in readiness.Notices) output.WriteLine("Aviso antes de grabar: " + n);
        Assert.Equal(MeetingStatus.Recording, s.Meetings.Get(meeting.Id)!.Status);

        await Task.Delay(2500);
        var markedAt = s.Recording.Mark("error en pantalla");
        Assert.NotNull(markedAt);
        s.Recording.Pause();
        Assert.True(s.Recording.IsPaused);
        await Task.Delay(1000);
        s.Recording.Resume();
        await Task.Delay(2000);
        var done = new TaskCompletionSource();
        s.Recording.Processed += (_, _) => done.TrySetResult();
        var result = await s.Recording.StopAsync();

        Assert.NotNull(result);
        output.WriteLine($"Grabado: {result!.Duration:0.0} s, {result.VideoFrames} fotogramas, micrófono grabado: {result.MicRecorded}, llamada grabada: {result.CallRecorded} ({result.CallAudio})");
        Assert.InRange(result.Duration, 3.8, 5.5);                    // la pausa no cuenta
        Assert.Equal((true, true), await s.Media.StreamsAsync(result.VideoPath!));
        Assert.True(File.Exists(result.AudioPath));
        Assert.True(result.CallRecorded, "No se grabó la pista de la voz de la reunión.");
        if (CaptureSources.Microphones().Count > 0) Assert.True(result.MicRecorded, "No se grabó la pista del micrófono.");

        await Task.WhenAny(done.Task, Task.Delay(8000, TestContext.Current.CancellationToken));
        var saved = s.Meetings.Get(meeting.Id)!;
        Assert.Equal(MeetingStatus.Recorded, saved.Status);
        var mark = Assert.Single(s.Meetings.Captures(meeting.Id), c => c.Origin == CaptureOrigin.Mark);
        Assert.Equal(CaptureStatus.Accepted, mark.Status);
        Assert.Equal("error en pantalla", mark.Note);
        Assert.InRange(mark.T, markedAt!.Value - 0.05, markedAt.Value + 0.05);
        Assert.True(new FileInfo(mark.Path).Length > 5_000);
    }

    /// <summary>
    /// Todo lo que pasa después de grabar, con los componentes reales (FFmpeg, Whisper, voz local) sobre una
    /// grabación generada: el guion ficticio dicho con la voz local, cada intervención en su segundo. No usa
    /// el micrófono ni reproduce sonido, así que el resultado no depende de lo que suene en el equipo.
    /// </summary>
    [Fact]
    public async Task Reunion_grabada_transcripcion_capturas_resumen_mensaje_clip_y_borrado()
    {
        using var app = await new ExampleApp().IndexAsync();
        var s = app.Services;
        Assert.SkipUnless(s.Media.IsAvailable, "FFmpeg no está instalado.");
        Assert.SkipUnless(s.Speech.IsReady, "No hay voz local en español.");
        await Machine.UseWhisperAsync(app, output);
        var (report, _) = app.ImportTasks();

        // ----- La grabación: voces del guion + un video cuyas imágenes cambian con el tiempo -----
        var folder = Path.Combine(app.Env.Recordings, "reunion-generada");
        Directory.CreateDirectory(Path.Combine(folder, "capturas"));
        var lines = ExampleApp.ScriptLines();
        var args = new List<string>();
        var filter = new List<string>();
        for (var i = 0; i < lines.Count; i++)
        {
            var wav = Path.Combine(app.Env.Root, $"linea-{i}.wav");
            await s.Speech.SynthesizeAsync(lines[i].Text, wav);
            args.AddRange(["-i", wav]);
            var ms = (int)(lines[i].Start * 1000);
            filter.Add($"[{i}]aresample=48000,adelay={ms}|{ms}[a{i}]");
        }
        var call = Path.Combine(app.Env.Root, "llamada.wav");
        args.AddRange(["-filter_complex", string.Join(";", filter) + ";" + string.Concat(Enumerable.Range(0, lines.Count).Select(i => $"[a{i}]")) + $"amix=inputs={lines.Count}:normalize=0[out]",
            "-map", "[out]", "-ac", "2", "-ar", "48000", "-c:a", "pcm_s16le", "-y", call]);
        var mixed = await s.Media.RunAsync(args);
        Assert.True(mixed.Ok, mixed.Tail);
        var seconds = (await s.Media.DurationAsync(call))!.Value;

        var video = Path.Combine(folder, "video.mp4");
        var audio = Path.Combine(folder, "audio.m4a");
        var encoded = await s.Media.RunAsync(["-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=10", "-i", call, "-map", "0:v", "-map", "1:a",
            "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "128k", "-shortest", "-y", video]);
        Assert.True(encoded.Ok, encoded.Tail);
        encoded = await s.Media.RunAsync(["-i", call, "-c:a", "aac", "-b:a", "128k", "-y", audio]);
        Assert.True(encoded.Ok, encoded.Tail);

        var meeting = new Meeting
        {
            Title = "Seguimiento semanal con Ana Morales", Kind = MeetingKind.Client, Client = "Ana Morales", Project = "Portal de facturación", Incident = "INC-204",
            TaskId = report.Id, Status = MeetingStatus.Processing, Folder = folder, VideoPath = video, AudioPath = audio, Duration = seconds, StartedAt = DateTime.Now.AddMinutes(-2),
        };
        s.Meetings.Save(meeting);
        output.WriteLine($"Grabación generada: {seconds:0.0} s");

        // El usuario marcó un momento mientras se anunciaba la decisión (segundo 46).
        var markPath = Path.Combine(folder, "capturas", "marca-00046.png");
        Assert.True(await s.Media.ExtractFrameAsync(video, 46, markPath));
        s.Meetings.AddMark(meeting.Id, 46, "decisión de bloquear la importación");
        s.Meetings.AddCapture(new CaptureItem { MeetingId = meeting.Id, T = 46, Path = markPath, Origin = CaptureOrigin.Mark, Status = CaptureStatus.Accepted, Note = "decisión de bloquear la importación" });

        // ----- Transcripción, capturas sugeridas y resumen -----
        s.Recording.Processing += (_, p) => { if (p.Fraction is null) output.WriteLine("  · " + p.Stage); };
        await s.Recording.ProcessAsync(meeting.Id, TestContext.Current.CancellationToken);
        meeting = s.Meetings.Get(meeting.Id)!;
        Assert.Equal(MeetingStatus.Recorded, meeting.Status);
        Assert.Null(meeting.StatusDetail);
        var segments = s.Meetings.Segments(meeting.Id);
        foreach (var seg in segments) output.WriteLine($"[{TimeFormat.Clock(seg.Start)}] {seg.Text}");
        var transcript = SpanishText.Normalize(string.Join(" ", segments.Select(x => x.Text)));
        Assert.Contains("punto b", transcript);
        Assert.Contains("diciembre", transcript);
        Assert.Contains("facturas duplicadas", transcript);
        Assert.Contains("banco", transcript);
        // Las marcas de tiempo corresponden al audio: el acuerdo sobre B se dice en el segundo 18.
        var agreementSegment = segments.First(x => SpanishText.Normalize(x.Text).Contains("acordamos"));
        Assert.InRange(agreementSegment.Start, 15, 22);

        var captures = s.Meetings.Captures(meeting.Id);
        foreach (var c in captures) output.WriteLine($"Captura {TimeFormat.Clock(c.T)} · {c.Origin} · {c.Status} · {c.Note}");
        // Sugerencia automática por el pasaje «Como pueden ver, aquí aparece el error…» (segundo 30).
        var passage = Assert.Single(captures, c => c.Origin == CaptureOrigin.Passage && c.T is > 27 and < 38);
        Assert.Equal(CaptureStatus.Suggested, passage.Status);
        Assert.Contains("error", passage.Note);
        Assert.True(new FileInfo(passage.Path).Length > 5_000);

        var analysis = s.Meetings.Analyses(meeting.Id)[0];
        var summary = analysis.Summary!;
        output.WriteLine($"Resumen ({analysis.Origin}): {summary.Overview}");
        Assert.Contains(summary.Agreements, a => a.Text.Contains("diciembre"));
        Assert.Contains(summary.Decisions, d => SpanishText.Normalize(d.Text).Contains("importacion manual"));
        Assert.Contains(summary.Pending, p => p.Text.Contains("banco"));
        // (El texto exacto depende de lo que entienda Whisper; el responsable y el plazo deben salir de la reunión.)
        var proposal = Assert.Single(s.Meetings.Proposals(meeting.Id), p => p.Owner == "Marta");
        output.WriteLine($"Tarea propuesta: {proposal.Title} · responsable {proposal.Owner} · plazo {proposal.Due}");
        Assert.Equal(DayOfWeek.Friday, proposal.Due!.Value.DayOfWeek);

        // ----- Mensaje con una cita y una imagen -----
        var thread = s.Chat.ThreadFor(report.Id);
        var (_, draftReply) = s.Assistant.Send(thread.Id, "Prepárame un mensaje para mi jefe sobre A, B y C. Incluye lo que acordamos sobre B y la captura donde se mostró el error.");
        await s.Assistant.WhenIdleAsync();
        var draft = s.Chat.Get(draftReply.Id)!.Data<DraftData>()!;
        output.WriteLine("----- Borrador -----\n" + draft.Body);
        Assert.NotNull(draft.Quote);
        Assert.Contains("acordamos", SpanishText.Normalize(draft.Quote!.Text));
        Assert.InRange(draft.Quote.T, 15, 22);
        Assert.NotNull(draft.Capture);
        Assert.Equal(passage.Id, draft.Capture!.CaptureId);   // la del momento en que se nombra el error, no la marca de la decisión
        Assert.True(File.Exists(draft.Capture.Path));
        Assert.Contains("diciembre", draft.Body);
        Assert.DoesNotContain("gracias a todos", draft.Body);  // el extracto de la reunión no arrastra la despedida

        // ----- Clip local con inicio y fin ajustados -----
        var (_, clipReply) = s.Assistant.Send(thread.Id, "Dame el clip de cuando se mostró el error de facturas duplicadas");
        await s.Assistant.WhenIdleAsync();
        var clip = s.Chat.Get(clipReply.Id)!.Data<ClipData>()!;
        Assert.Null(clip.Problem);
        Assert.InRange(clip.Start, 24, 34);
        var clipPath = await s.Assistant.ExportClipAsync(clipReply.Id, clip.Start + 1, clip.Start + 9, TestContext.Current.CancellationToken);
        Assert.NotNull(clipPath);
        var clipDuration = await s.Media.DurationAsync(clipPath!);
        output.WriteLine($"Clip: {Path.GetFileName(clipPath)} · de {TimeFormat.Clock(clip.Start + 1)} a {TimeFormat.Clock(clip.Start + 9)} · {clipDuration:0.0} s");
        Assert.InRange(clipDuration!.Value, 7, 9.5);
        Assert.Equal((true, true), await s.Media.StreamsAsync(clipPath!));

        // ----- Borrar el video conservando la transcripción -----
        var before = s.Storage.Usage(meeting);
        var freed = s.Storage.Delete(meeting.Id, new DeleteOptions { Video = true });
        output.WriteLine($"Espacio: video {TimeFormat.Bytes(before.VideoBytes)}, audio {TimeFormat.Bytes(before.AudioBytes)}; liberado {TimeFormat.Bytes(freed)}");
        meeting = s.Meetings.Get(meeting.Id)!;
        Assert.False(File.Exists(video));
        Assert.False(meeting.HasVideo);
        Assert.True(meeting.HasAudio);
        Assert.Equal(segments.Count, s.Meetings.Segments(meeting.Id).Count);
        Assert.NotNull(s.Meetings.Analyses(meeting.Id)[0].Summary);
        Assert.True(File.Exists(markPath));
        Assert.NotNull(StorageManager.Unavailable(meeting, "captura"));
        (_, var after) = s.Assistant.Send(thread.Id, "¿Qué se dijo sobre el banco?");
        await s.Assistant.WhenIdleAsync();
        Assert.NotEmpty(s.Chat.Get(after.Id)!.Data<ExcerptsData>()!.Excerpts);
    }

    [Fact]
    public async Task La_grabacion_programada_empieza_sola_un_minuto_antes()
    {
        using var app = new ExampleApp();
        var s = app.Services;
        Assert.SkipUnless(s.Media.IsAvailable, "FFmpeg no está instalado.");
        var monitor = CaptureSources.Monitors().FirstOrDefault();
        Assert.SkipWhen(monitor is null, "No hay pantalla.");
        s.Settings.Update(x => x.VideoSource = CaptureSources.ToSetting(monitor!));

        // Reunión dentro de 63 s: con un minuto de anticipación, la grabación debe empezar en ~3 s.
        var meeting = new Meeting { Title = "Diaria del equipo", Kind = MeetingKind.Daily, ScheduledAt = DateTime.Now.AddSeconds(63) };
        var report = s.MeetingService.Schedule(meeting);
        Assert.True(report.Ready, string.Join(" ", report.Missing));
        Assert.Equal(MeetingStatus.Scheduled, meeting.Status);
        output.WriteLine($"Reunión a las {meeting.ScheduledAt:HH:mm:ss}; inicio de grabación previsto a las {meeting.AutoStartAt:HH:mm:ss}");

        // Lo mismo que hace la ventana principal: el programador avisa y la app inicia la grabación.
        var started = new TaskCompletionSource<DateTime>();
        s.Scheduler.StartDue += m => _ = Task.Run(async () =>
        {
            var r = await s.Recording.StartAsync(m.Id, scheduled: true);
            if (r.Ready) started.TrySetResult(DateTime.Now); else started.TrySetException(new InvalidOperationException(string.Join(" ", r.Missing)));
        });
        s.Scheduler.Start(TimeSpan.FromSeconds(1));

        var at = await started.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        output.WriteLine($"La grabación empezó a las {at:HH:mm:ss}");
        Assert.InRange((at - meeting.AutoStartAt!.Value).TotalSeconds, -1, 6);
        Assert.True(s.Recording.IsRecording);
        var recording = s.Meetings.Get(meeting.Id)!;
        Assert.Equal(MeetingStatus.Recording, recording.Status);
        Assert.Equal("Grabación iniciada automáticamente.", recording.StatusDetail);

        await Task.Delay(3000);
        var result = await s.Recording.StopAsync();
        Assert.NotNull(result);
        Assert.True(File.Exists(result!.VideoPath));
        Assert.InRange(result.Duration, 2.5, 5);
        // No hay modelo de transcripción en esta prueba: la grabación queda guardada y lo explica.
        var done = new TaskCompletionSource();
        s.Recording.Processed += (_, _) => done.TrySetResult();
        await Task.WhenAny(done.Task, Task.Delay(8000, TestContext.Current.CancellationToken));
        var saved = s.Meetings.Get(meeting.Id)!;
        Assert.Equal(MeetingStatus.Recorded, saved.Status);
        Assert.Contains("Falta el modelo de transcripción", saved.StatusDetail);
    }
}

/// <summary>Primera ejecución y asistente con Ollama realmente disponible en este equipo.</summary>
[Trait(Categories.Trait, Categories.Machine)]
[Collection("Ollama")]
public class OllamaTests(ITestOutputHelper output)
{
    private async Task<ExampleApp> StartAsync()
    {
        Assert.SkipWhen(OllamaClient.FindExe() is null, "Ollama no está instalado en este equipo.");
        var app = await new ExampleApp(ollamaOff: false).IndexAsync();
        if (!await app.Services.Ollama.IsRunningAsync())
        {
            output.WriteLine("Ollama está instalado pero apagado: se inicia como haría el botón «Iniciar Ollama».");
            Assert.True(await app.Services.Ollama.TryStartAsync(), "Ollama no arrancó.");
        }
        return app;
    }

    [Fact]
    public async Task Primera_ejecucion_con_Ollama_disponible()
    {
        using var app = await StartAsync();
        var items = await app.Services.Setup.RunAsync();
        foreach (var i in items) output.WriteLine($"{(i.Required ? "[indispensable]" : "[opcional]     ")} {i.Title}: {i.State} · {i.Detail}");

        var ollama = items.Single(i => i.Id == "ollama");
        Assert.Equal(CheckState.Ok, ollama.State);
        Assert.Empty(ollama.Actions); // ya funciona: no se ofrece instalar nada
        var model = items.Single(i => i.Id == "modelo-chat");
        Assert.SkipUnless(model.State == CheckState.Ok, "Ollama no tiene un modelo adecuado: " + model.Detail);
        Assert.Contains("ya descargado", model.Detail); // se reutiliza el que ya está
        Assert.NotNull(app.Services.Settings.Current.ChatModel);
        Assert.True(SetupService.CanFinish(items));

        var test = await app.Services.Setup.TestOllamaAsync();
        output.WriteLine($"Prueba funcional: {test.Summary} → «{test.Detail}»");
        Assert.True(test.Ok, test.Summary);
    }

    [Fact]
    public async Task Con_el_modelo_local_responde_citando_resume_y_redacta()
    {
        using var app = await StartAsync();
        var s = app.Services;
        var items = await s.Setup.RunAsync();
        Assert.SkipUnless(items.Single(i => i.Id == "modelo-chat").State == CheckState.Ok, "Sin modelo de chat adecuado.");
        output.WriteLine("Modelo: " + s.Settings.Current.ChatModel);
        var (report, _) = app.ImportTasks();
        var thread = s.Chat.ThreadFor(report.Id);

        async Task<ChatMessage> AskAsync(string text)
        {
            var sw = Stopwatch.StartNew();
            var (_, reply) = s.Assistant.Send(thread.Id, text);
            await s.Assistant.WhenIdleAsync();
            var done = s.Chat.Get(reply.Id)!;
            output.WriteLine($"\n> {text}  ({sw.Elapsed.TotalSeconds:0} s)\n{done.Text}");
            Assert.Equal(MessageState.Ready, done.State);
            return done;
        }

        // Respuesta redactada, con sus fuentes.
        var answer = await AskAsync("¿Qué cambió en el punto A?");
        var data = answer.Data<AnswerData>()!;
        Assert.True(data.UsedModel);
        Assert.Contains(data.Sources, x => x.Citation.StartsWith(".bitacora/2026-11-16-informe-punto-a.md"));
        Assert.Contains("portal", SpanishText.Normalize(answer.Text));

        // Con el modelo tampoco se inventa el motivo que falta: se ofrece consultar a Claude.
        await AskAsync("¿Qué cambió en el punto B?");
        var why = (await AskAsync("¿Por qué se hizo así?")).Data<AnswerData>()!;
        Assert.NotNull(why.Missing);
        Assert.True(why.OfferClaude);

        // Dictado interpretado.
        var today = new DateOnly(2026, 12, 2);
        var draft = await s.Dictation.ParseAsync("Crea una tarea para revisar el informe del cliente Ana el viernes", s.Tasks.All(), null, today);
        output.WriteLine("\nDictado: " + draft.Describe(today, s.Tasks.All()));
        Assert.Equal(new DateOnly(2026, 12, 4), draft.DueDate);
        Assert.Equal("Ana Morales", draft.Client);

        // Resumen de la reunión con el modelo: cada punto anclado a la transcripción.
        var meeting = await app.SeedMeetingAsync(report.Id);
        var analysis = s.Meetings.Analyses(meeting.Id)[0];
        var summary = analysis.Summary!;
        output.WriteLine($"\nResumen ({analysis.Origin} · {analysis.Model}): {summary.Overview}");
        foreach (var a in summary.Agreements) output.WriteLine($"  acuerdo [{a.T}] {a.Text}");
        foreach (var d in summary.Decisions) output.WriteLine($"  decisión [{d.T}] {d.Text}");
        foreach (var p in summary.Pending) output.WriteLine($"  pendiente [{p.T}] {p.Text}");
        foreach (var t in summary.Tasks) output.WriteLine($"  tarea [{t.T}] {t.Title} · {t.Owner} · {t.Due}");
        Assert.Equal(AnalysisOrigin.LocalModel, analysis.Origin);
        Assert.Contains(summary.Agreements.Concat(summary.Decisions), x => x.Text.Contains("diciembre"));
        // Responsables y plazos solo si la reunión los dice.
        Assert.All(summary.Tasks.Where(t => t.Owner is not null), t => Assert.Contains(SpanishText.Normalize(t.Owner!), SpanishText.Normalize(string.Join(" ", ExampleApp.ScriptLines().Select(l => l.Text)))));

        // Borrador con cita e imagen.
        var message = await AskAsync("Prepárame un mensaje para mi jefe sobre A, B y C. Incluye lo que acordamos sobre B y la captura donde se mostró el error.");
        var draftData = message.Data<DraftData>()!;
        Assert.True(draftData.UsedModel);
        Assert.Equal(18, draftData.Quote!.T);
        Assert.Equal(32, draftData.Capture!.T);
        Assert.DoesNotMatch(@"\[\d+\]", draftData.Body);

        var shorter = (await AskAsync("Hazlo más corto y usa la segunda captura")).Data<DraftData>()!;
        Assert.Equal(1, shorter.SelectedCapture);
        Assert.True(shorter.Body.Length < draftData.Body.Length, "El mensaje revisado debería ser más corto.");
    }
}
