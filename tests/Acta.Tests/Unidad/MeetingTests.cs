using Acta.Core;
using Acta.Core.Assistant;
using Acta.Core.Data;
using Acta.Core.Meetings;
using Acta.Core.Tasks;

namespace Acta.Tests.Unidad;

/// <summary>Análisis de reuniones, borradores con evidencia, programación y borrado de medios (sin hardware).</summary>
[Trait(Categories.Trait, Categories.Unit)]
public class MeetingTests
{
    private static async Task<ChatMessage> SendAsync(ExampleApp app, long threadId, string text)
    {
        var (_, reply) = app.Services.Assistant.Send(threadId, text);
        await app.Services.Assistant.WhenIdleAsync();
        return app.Services.Chat.Get(reply.Id)!;
    }

    [Fact]
    public async Task El_analisis_local_respalda_cada_punto_con_su_minuto()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        // La reunión fue un miércoles 25 de noviembre: «el viernes» es el 27.
        var meeting = await app.SeedMeetingAsync(report.Id);

        var analysis = app.Services.Meetings.Analyses(meeting.Id)[0];
        Assert.Equal(AnalysisOrigin.LocalRules, analysis.Origin);
        var summary = analysis.Summary!;

        var agreement = Assert.Single(summary.Agreements);
        Assert.Contains("quince de diciembre", agreement.Text);
        Assert.Equal(18, agreement.T);

        var decision = Assert.Single(summary.Decisions);
        Assert.Contains("bloquear la importación manual", decision.Text);
        Assert.Equal(42, decision.T);

        var pending = Assert.Single(summary.Pending);
        Assert.Contains("confirmar con el banco", pending.Text);

        // Responsable y plazo solo porque la reunión los dice: «Marta se encarga de… el viernes».
        var proposal = Assert.Single(app.Services.Meetings.Proposals(meeting.Id));
        Assert.Equal("Enviar el reporte de facturas afectadas", proposal.Title);
        Assert.Equal("Marta", proposal.Owner);
        Assert.Equal(new DateOnly(2026, 11, 27), proposal.Due);
        Assert.Equal(50, proposal.EvidenceT);
    }

    [Fact]
    public void No_se_inventan_responsables_ni_plazos()
    {
        TranscriptSegment[] segments =
        [
            new(1, 1, 0, 5, "Hay que actualizar el manual de usuario del portal."),
            new(2, 1, 6, 12, "Y luego revisamos las cifras del tablero."),
        ];
        var summary = MeetingAnalyzer.AnalyzeWithRules(segments, new DateOnly(2026, 11, 25));
        var task = Assert.Single(summary.Tasks);
        Assert.Equal("Actualizar el manual de usuario del portal", task.Title);
        Assert.Null(task.Owner);
        Assert.Null(task.Due);

        // Si el modelo propusiera un responsable o un plazo que nadie dijo, se descartan.
        var invented = MeetingAnalyzer.Backed(new ProposedTask { Title = "Actualizar el manual", Owner = "Carlos", Due = "2026-12-01", T = 0 }, segments, new DateOnly(2026, 11, 25));
        Assert.Null(invented.Owner);
        Assert.Null(invented.Due);
    }

    [Fact]
    public async Task Las_tareas_propuestas_se_revisan_antes_de_ir_al_tablero()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var meeting = await app.SeedMeetingAsync(report.Id);
        var tasksBefore = app.Services.Tasks.All().Count;

        // Nada llega al tablero hasta que el usuario lo acepta.
        var proposal = app.Services.Meetings.Proposals(meeting.Id)[0];
        Assert.Equal(ProposalStatus.Proposed, proposal.Status);
        Assert.Equal(tasksBefore, app.Services.Tasks.All().Count);

        proposal.Title = "Enviar a Ana el reporte de facturas afectadas"; // edición del usuario
        var taskId = app.Services.Tasks.Save(new TaskItem
        {
            ParentId = report.Id, Title = proposal.Title, DueDate = proposal.Due, Client = meeting.Client, Project = meeting.Project,
            NextSteps = proposal.Owner is null ? null : $"Responsable: {proposal.Owner}",
        });
        proposal.Status = ProposalStatus.Added;
        proposal.TaskId = taskId;
        app.Services.Meetings.SaveProposal(proposal);

        Assert.Equal(ProposalStatus.Added, app.Services.Meetings.Proposals(meeting.Id)[0].Status);
        Assert.Contains(app.Services.Tasks.Children(report.Id), t => t.Title == "Enviar a Ana el reporte de facturas afectadas");
    }

    [Fact]
    public async Task Prepara_un_mensaje_con_una_cita_y_una_imagen()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var meeting = await app.SeedMeetingAsync(report.Id);
        var thread = app.Services.Chat.ThreadFor(report.Id);

        var reply = await SendAsync(app, thread.Id,
            "Prepárame un mensaje para mi jefe sobre A, B y C. Incluye lo que acordamos sobre B y la captura donde se mostró el error.");

        Assert.Equal(MessageKind.Draft, reply.Kind);
        var draft = reply.Data<DraftData>()!;
        Assert.Equal("mi jefe", draft.Recipient);
        Assert.Equal(["A", "B", "C"], draft.Topics);

        // Referencias junto al texto: una por tema, con su archivo y sección o página.
        foreach (var topic in new[] { "A", "B", "C" }) Assert.Contains(draft.References, r => r.Topic == topic);
        Assert.Contains(draft.References, r => r.Topic == "A" && r.Citation.StartsWith(".bitacora/2026-11-16-informe-punto-a.md"));
        Assert.Contains(draft.References, r => r.Topic == "B" && r.Citation.StartsWith(".bitacora/2026-11-20-informe-punto-b.md"));

        // La cita de lo acordado sobre B, con su minuto exacto.
        Assert.NotNull(draft.Quote);
        Assert.Equal(18, draft.Quote!.T);
        Assert.Contains("acordamos mover la fecha de corte al quince de diciembre", draft.Quote.Text);
        Assert.Contains("min 00:18", draft.Quote.Quote);

        // La captura donde se mostró el error: la que el usuario marcó en ese momento.
        Assert.True(draft.Captures.Count >= 2);
        Assert.Equal(32, draft.Capture!.T);
        Assert.True(File.Exists(draft.Capture.Path));

        // El cuerpo es solo el mensaje: sin números de referencia.
        Assert.Contains("quince de diciembre", draft.Body);
        Assert.Contains("Adjunto la captura del minuto 00:32", draft.Body);
        Assert.DoesNotMatch(@"\[\d+\]", draft.Body);
        Assert.Equal(meeting.Id, draft.Capture.MeetingId);
    }

    [Fact]
    public async Task Entiende_hazlo_mas_corto_y_usa_la_segunda_captura()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        await app.SeedMeetingAsync(report.Id);
        var thread = app.Services.Chat.ThreadFor(report.Id);
        var first = (await SendAsync(app, thread.Id,
            "Prepárame un mensaje para mi jefe sobre A, B y C. Incluye lo que acordamos sobre B y la captura donde se mostró el error.")).Data<DraftData>()!;

        var reply = await SendAsync(app, thread.Id, "Hazlo más corto y usa la segunda captura");

        Assert.Equal(MessageKind.Draft, reply.Kind);
        var revised = reply.Data<DraftData>()!;
        Assert.Equal(1, revised.SelectedCapture);
        Assert.Equal(first.Captures[1].CaptureId, revised.Capture!.CaptureId);
        Assert.True(revised.Body.Length < first.Body.Length, "El mensaje revisado debería ser más corto.");
        Assert.Contains($"Adjunto la captura del minuto {TimeFormat.Clock(revised.Capture.T)}", revised.Body);
        Assert.DoesNotContain("minuto 00:32", revised.Body);
        // El borrador anterior se conserva en el hilo; el nuevo responde a la corrección.
        Assert.Equal(2, app.Services.Chat.Messages(thread.Id).Count(m => m.Kind == MessageKind.Draft));
        Assert.Equal("Hazlo más corto y usa la segunda captura", app.Services.Chat.Get(reply.ReplyTo!.Value)!.Text);
    }

    [Fact]
    public async Task Muestra_extractos_con_minuto_exacto_capturas_y_propone_un_clip()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var meeting = await app.SeedMeetingAsync(report.Id, withMedia: true);
        var thread = app.Services.Chat.ThreadFor(report.Id);

        var excerpts = (await SendAsync(app, thread.Id, "¿Qué se dijo sobre el banco?")).Data<ExcerptsData>()!;
        var excerpt = Assert.Single(excerpts.Excerpts);
        Assert.Equal(58, excerpt.T);
        Assert.Contains("confirmar con el banco", excerpt.Text);
        Assert.EndsWith("min 00:58", excerpt.Quote);

        var captures = (await SendAsync(app, thread.Id, "Muéstrame la captura donde se mostró el error")).Data<ExcerptsData>()!;
        Assert.Equal(32, captures.Captures[0].T);

        var clipMessage = await SendAsync(app, thread.Id, "Dame el clip de cuando se mostró el error de facturas duplicadas");
        Assert.Equal(MessageKind.Clip, clipMessage.Kind);
        var clip = clipMessage.Data<ClipData>()!;
        Assert.Equal(meeting.Id, clip.MeetingId);
        Assert.InRange(clip.Start, 25, 30);   // unos segundos antes de la frase (00:30)
        Assert.True(clip.End - clip.Start >= 12);
        Assert.Null(clip.Problem);
    }

    [Fact]
    public async Task Varios_pedidos_corren_en_segundo_plano_y_cada_resultado_sabe_quien_lo_pidio()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        await app.SeedMeetingAsync(report.Id);
        var thread = app.Services.Chat.ThreadFor(report.Id);

        // Se envían seguidos, sin esperar al anterior.
        var a = app.Services.Assistant.Send(thread.Id, "¿Qué se dijo sobre el banco?");
        var b = app.Services.Assistant.Send(thread.Id, "Prepárame un mensaje para mi jefe sobre B. Incluye lo que acordamos sobre B.");
        var c = app.Services.Assistant.Send(thread.Id, "¿Qué cambió en el punto A?");
        await app.Services.Assistant.WhenIdleAsync();

        var chat = app.Services.Chat;
        Assert.Equal((MessageKind.Excerpts, a.User.Id), (chat.Get(a.Reply.Id)!.Kind, chat.Get(a.Reply.Id)!.ReplyTo));
        Assert.Equal((MessageKind.Draft, b.User.Id), (chat.Get(b.Reply.Id)!.Kind, chat.Get(b.Reply.Id)!.ReplyTo));
        Assert.Equal((MessageKind.Answer, c.User.Id), (chat.Get(c.Reply.Id)!.Kind, chat.Get(c.Reply.Id)!.ReplyTo));
        Assert.All(new[] { a, b, c }, x => Assert.Equal(MessageState.Ready, chat.Get(x.Reply.Id)!.State));
    }

    [Fact]
    public async Task Borra_el_video_y_conserva_transcripcion_resumen_y_capturas()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var meeting = await app.SeedMeetingAsync(report.Id, withMedia: true);
        var storage = app.Services.Storage;

        var before = storage.Usage(meeting);
        Assert.Equal(200_000, before.VideoBytes);
        Assert.Equal(40_000, before.AudioBytes);
        Assert.Equal(4, before.CaptureCount);

        var freed = storage.Delete(meeting.Id, new DeleteOptions { Video = true });

        Assert.Equal(200_000, freed);
        var after = app.Services.Meetings.Get(meeting.Id)!;
        Assert.False(after.HasVideo);
        Assert.True(after.HasAudio);
        Assert.Equal(MeetingStatus.Recorded, after.Status);
        // La ficha sigue siendo consultable.
        Assert.Equal(9, app.Services.Meetings.Segments(meeting.Id).Count);
        Assert.NotNull(app.Services.Meetings.Analyses(meeting.Id)[0].Summary);
        Assert.Equal(4, app.Services.Meetings.Captures(meeting.Id).Count(c => File.Exists(c.Path)));
        var thread = app.Services.Chat.ThreadFor(report.Id);
        Assert.NotEmpty((await SendAsync(app, thread.Id, "¿Qué se dijo sobre el banco?")).Data<ExcerptsData>()!.Excerpts);

        // Se indica qué acciones necesitan un medio que ya no está.
        Assert.Contains("hace falta el video", StorageManager.Unavailable(after, "captura"));
        Assert.Contains("solo se puede exportar el clip de audio", StorageManager.Unavailable(after, "clip-video"));
        Assert.Null(StorageManager.Unavailable(after, "transcribir")); // queda el audio

        storage.Delete(meeting.Id, new DeleteOptions { Audio = true });
        var none = app.Services.Meetings.Get(meeting.Id)!;
        Assert.Contains("ambos se borraron", StorageManager.Unavailable(none, "transcribir"));
        var clip = (await SendAsync(app, thread.Id, "Dame el clip de cuando se habló del banco")).Data<ClipData>()!;
        Assert.Contains("se borraron", clip.Problem);
    }

    [Fact]
    public async Task Prepara_la_reunion_con_sus_pendientes_y_documentos()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, incident) = app.ImportTasks();
        var previous = await app.SeedMeetingAsync(report.Id);

        var meeting = app.Services.MeetingService.Prepare(new Meeting
        {
            Title = "Revisión del incidente con Ana", Kind = MeetingKind.Incident, Client = "Ana Morales", Incident = "INC-204",
            TaskId = incident.Id, ScheduledAt = DateTime.Now.AddHours(3),
        });
        Assert.Equal(MeetingStatus.Prepared, meeting.Status);

        var context = app.Services.MeetingService.ContextFor(meeting);
        Assert.Contains(context.PendingTasks, t => t.Id == incident.Id);
        Assert.Contains(context.PendingTasks, t => t.Id == report.Id); // mismo cliente
        Assert.Contains(context.Documents, f => f.Path == "entregables/resumen-incidente-inc-204.md");
        Assert.Contains(context.Documents, f => f.Path == ".bitacora/2026-11-24-incidente-facturas-duplicadas.md");
        Assert.Contains(context.PreviousMeetings, m => m.Id == previous.Id);
        Assert.Contains(context.OpenItems, i => i.Text.Contains("confirmar con el banco"));
    }

    [Fact]
    public void No_programa_si_no_estan_elegidas_las_fuentes()
    {
        using var app = new ExampleApp();
        var meeting = new Meeting { Title = "Diaria", Kind = MeetingKind.Daily, ScheduledAt = DateTime.Now.AddHours(1) };

        var report = app.Services.MeetingService.Schedule(meeting);

        Assert.False(report.Ready);
        Assert.Contains(report.Missing, m => m.Contains("pantalla o ventana"));
        var saved = app.Services.Meetings.Get(meeting.Id)!;
        Assert.Equal(MeetingStatus.Prepared, saved.Status);
        Assert.False(saved.AutoRecord);
        Assert.StartsWith("Sin programar:", saved.StatusDetail);
        Assert.Null(saved.AutoStartAt);
    }

    [Fact]
    public void El_programador_avisa_un_minuto_antes_y_permite_cancelar()
    {
        using var app = new ExampleApp();
        var repo = app.Services.Meetings;
        var at = new DateTime(2026, 12, 3, 14, 0, 0);
        var meeting = new Meeting { Title = "Cliente Ana", ScheduledAt = at, AutoRecord = true, LeadSeconds = 60, Status = MeetingStatus.Scheduled };
        var cancelled = new Meeting { Title = "Semanal", ScheduledAt = at, AutoRecord = true, LeadSeconds = 60, Status = MeetingStatus.Scheduled };
        repo.Save(meeting);
        repo.Save(cancelled);
        Assert.Equal(at.AddMinutes(-1), meeting.AutoStartAt);

        using var scheduler = new MeetingScheduler(repo);
        var due = new List<long>();
        scheduler.StartDue += m => due.Add(m.Id);

        scheduler.Tick(at.AddSeconds(-61));
        Assert.Empty(due);

        app.Services.MeetingService.CancelSchedule(cancelled.Id);
        Assert.Equal(MeetingStatus.Prepared, repo.Get(cancelled.Id)!.Status);

        scheduler.Tick(at.AddSeconds(-60));
        scheduler.Tick(at.AddSeconds(-55)); // no se repite el aviso
        Assert.Equal([meeting.Id], due);
    }

    [Fact]
    public void Si_la_app_no_estaba_abierta_la_reunion_explica_por_que_no_se_grabo()
    {
        using var app = new ExampleApp();
        var repo = app.Services.Meetings;
        var at = new DateTime(2026, 12, 3, 9, 0, 0);
        var meeting = new Meeting { Title = "Diaria", ScheduledAt = at, AutoRecord = true, Status = MeetingStatus.Scheduled };
        repo.Save(meeting);

        using var scheduler = new MeetingScheduler(repo);
        var fired = false;
        scheduler.StartDue += _ => fired = true;
        scheduler.Tick(at.AddMinutes(45));

        Assert.False(fired);
        var saved = repo.Get(meeting.Id)!;
        Assert.Equal(MeetingStatus.Failed, saved.Status);
        Assert.Contains("la app no estaba abierta a las 08:59", saved.StatusDetail);
    }

    [Fact]
    public async Task Una_grabacion_programada_que_no_puede_iniciar_deja_el_motivo()
    {
        using var app = new ExampleApp();
        var meeting = new Meeting { Title = "Cliente Ana", ScheduledAt = DateTime.Now.AddSeconds(30), AutoRecord = true, Status = MeetingStatus.Scheduled };
        app.Services.Meetings.Save(meeting);
        string? explained = null;
        app.Services.Recording.StartFailed += (_, why) => explained = why;

        // No hay fuente de video elegida: la grabación no arranca y la reunión lo explica.
        var report = await app.Services.Recording.StartAsync(meeting.Id, scheduled: true);

        Assert.False(report.Ready);
        Assert.False(app.Services.Recording.IsRecording);
        var saved = app.Services.Meetings.Get(meeting.Id)!;
        Assert.Equal(MeetingStatus.Failed, saved.Status);
        Assert.Contains("No se pudo iniciar la grabación programada", saved.StatusDetail);
        Assert.Contains("pantalla o ventana", saved.StatusDetail);
        Assert.Equal(saved.StatusDetail, explained);
    }

    [Fact]
    public async Task Prepara_el_paquete_para_analizar_con_Claude_solo_con_lo_elegido()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var meeting = await app.SeedMeetingAsync(report.Id);
        var captures = app.Services.Meetings.Captures(meeting.Id);

        var package = app.Services.Claude.PrepareMeetingShare(meeting.Id, includeTranscript: true, includeLocalSummary: false,
            captureIds: [captures[1].Id], useOpus: true);

        Assert.Equal("claude --model opus", package.Command);
        Assert.Equal(["transcripcion.md", "capturas/captura-00.32.png"], package.Files.Select(f => f.Name));
        Assert.All(package.Files, f => Assert.True(File.Exists(f.Path)));
        // Solo existe lo elegido: ni el resumen ni las otras capturas.
        Assert.Equal(2, Directory.GetFiles(package.Folder, "*", SearchOption.AllDirectories).Length);
        Assert.StartsWith(app.Env.Paths.Share, package.Folder);
        Assert.Contains("[00:18] Sobre el punto B", File.ReadAllText(package.Files[0].Path));
        Assert.Contains("transcripcion.md", package.Prompt);

        // El análisis pegado se guarda como procedente de Claude, aparte del análisis local.
        app.Services.Claude.SaveMeetingAnalysis(meeting.Id, "Acuerdo principal: fecha de corte el 15 de diciembre [00:18].", opus: true);
        var analyses = app.Services.Meetings.Analyses(meeting.Id);
        Assert.Equal(AnalysisOrigin.Claude, analyses[0].Origin);
        Assert.Equal(AnalysisOrigin.LocalRules, analyses[1].Origin);
    }
}
