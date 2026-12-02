using Acta.Core.Assistant;
using Acta.Core.Data;

namespace Acta.Tests.Unidad;

/// <summary>
/// Consultas sobre una tarea con evidencia local, repreguntas y «Consultar a Claude» cuando falta
/// un motivo. Sin Ollama: el asistente responde con los extractos encontrados y sus citas.
/// </summary>
[Trait(Categories.Trait, Categories.Unit)]
public class AssistantTests
{
    private static async Task<(ChatMessage Reply, AnswerData Data)> AskAsync(ExampleApp app, long threadId, string question)
    {
        var (_, reply) = app.Services.Assistant.Send(threadId, question);
        await app.Services.Assistant.WhenIdleAsync();
        var done = app.Services.Chat.Get(reply.Id)!;
        Assert.Equal(MessageState.Ready, done.State);
        return (done, done.Data<AnswerData>()!);
    }

    [Fact]
    public async Task Responde_que_cambio_en_el_punto_A_citando_la_bitacora()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var thread = app.Services.Chat.ThreadFor(report.Id);

        var (reply, data) = await AskAsync(app, thread.Id, "¿Qué cambió en el punto A?");

        var source = Assert.Single(data.Sources, s => s.Class == ChunkClass.Done);
        Assert.Equal(".bitacora/2026-11-16-informe-punto-a.md, sección «Qué se hizo»", source.Citation);
        Assert.Contains("Lo que se hizo:", reply.Text);
        Assert.Contains("tabla generada desde el portal", reply.Text);
        Assert.Contains($"[{source.N}]", reply.Text);
        Assert.Null(data.Missing);
        Assert.False(data.OfferClaude);
        // El resultado queda vinculado al mensaje que lo pidió.
        Assert.Equal("¿Qué cambió en el punto A?", app.Services.Chat.Get(reply.ReplyTo!.Value)!.Text);
    }

    [Fact]
    public async Task La_repregunta_por_que_usa_la_razon_documentada()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var thread = app.Services.Chat.ThreadFor(report.Id);

        await AskAsync(app, thread.Id, "¿Qué cambió en el punto A?");
        var (reply, data) = await AskAsync(app, thread.Id, "¿Por qué se hizo así?");

        var reason = Assert.Single(data.Sources, s => s.Class == ChunkClass.Reason);
        Assert.Equal(".bitacora/2026-11-16-informe-punto-a.md, sección «Por qué»", reason.Citation);
        Assert.Contains("La razón documentada:", reply.Text);
        Assert.Contains("error de suma", reply.Text);
        Assert.Null(data.Missing);
        Assert.False(data.OfferClaude);
    }

    [Fact]
    public async Task Distingue_lo_pedido_lo_hecho_y_la_razon()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (_, incident) = app.ImportTasks();
        var thread = app.Services.Chat.ThreadFor(incident.Id);

        var (reply, data) = await AskAsync(app, thread.Id, "¿Qué pasó con las facturas duplicadas del lote de noviembre?");

        Assert.Contains("Lo que se pidió:", reply.Text);
        Assert.Contains("Lo que se hizo:", reply.Text);
        Assert.Contains("La razón documentada:", reply.Text);
        Assert.All(data.Sources, s => Assert.StartsWith(".bitacora/2026-11-24-incidente-facturas-duplicadas.md", s.Citation));
    }

    [Fact]
    public async Task Si_falta_el_motivo_dice_que_comprobo_y_ofrece_consultar_a_Claude()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var thread = app.Services.Chat.ThreadFor(report.Id);

        await AskAsync(app, thread.Id, "¿Qué cambió en el punto B?");
        var (reply, data) = await AskAsync(app, thread.Id, "¿Por qué se hizo así?");

        Assert.NotNull(data.Missing);
        Assert.True(data.OfferClaude);
        Assert.Contains("lo que se hizo", data.Verified);
        Assert.Contains("La razón no está documentada", reply.Text);
        Assert.DoesNotContain(data.Sources, s => s.Class == ChunkClass.Reason);
        Assert.Contains(data.Sources, s => s.Citation.StartsWith(".bitacora/2026-11-20-informe-punto-b.md"));
    }

    [Fact]
    public async Task Consulta_a_Claude_con_copia_de_la_sesion_y_reutiliza_la_aclaracion()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var thread = app.Services.Chat.ThreadFor(report.Id);
        await AskAsync(app, thread.Id, "¿Qué cambió en el punto B?");
        var (_, data) = await AskAsync(app, thread.Id, "¿Por qué se hizo así?");

        // La sesión anotada en la bitácora sigue en el equipo (carpeta de sesiones simulada).
        var projects = Path.Combine(app.Env.Root, "claude", "projects");
        Directory.CreateDirectory(Path.Combine(projects, "C--trabajo-ficticio"));
        File.WriteAllText(Path.Combine(projects, "C--trabajo-ficticio", "2b9f6a10-3c4d-4e5f-9a6b-7c8d9e0f1a2b.jsonl"), "{}");

        var consultation = app.Services.Claude.Prepare(report, "¿Por qué se movieron los mayoristas a la fase 3 en el punto B?", data, projects);

        Assert.True(consultation.SessionCopy);
        Assert.Equal("claude --resume 2b9f6a10-3c4d-4e5f-9a6b-7c8d9e0f1a2b --fork-session", consultation.Command);
        Assert.Equal(Provenance.SessionCopy, consultation.Provenance);
        Assert.Contains("¿Por qué se movieron los mayoristas", consultation.Prompt);
        Assert.Contains(".bitacora/2026-11-20-informe-punto-b.md", consultation.Prompt);
        Assert.Contains("No modifiques archivos", consultation.Prompt);

        // El usuario pega la respuesta: se guarda aparte, con fecha, tarea y procedencia.
        var saved = app.Services.Claude.SaveAnswer(consultation,
            "Los mayoristas pasaron a la fase 3 porque su integración con el banco no estará lista hasta diciembre.");
        var stored = Assert.Single(app.Services.Clarifications.ForTask(report.Id));
        Assert.Equal(saved.Id, stored.Id);
        Assert.Equal(Provenance.SessionCopy, stored.Provenance);
        Assert.Equal("2b9f6a10-3c4d-4e5f-9a6b-7c8d9e0f1a2b", stored.SessionId);
        Assert.Equal(DateTime.Today, stored.Created.Date);
        // No se mezcla con el historial del chat.
        Assert.DoesNotContain(app.Services.Chat.Messages(thread.Id), m => m.Text.Contains("integración con el banco"));

        // La misma duda, más adelante, ya se responde con la aclaración guardada.
        var (reply, again) = await AskAsync(app, thread.Id, "¿Por qué se movieron los mayoristas a la fase 3?");
        var clarification = Assert.Single(again.Sources, s => s.Kind == "aclaración guardada");
        Assert.Contains(Provenance.SessionCopy, clarification.Citation);
        Assert.Contains("integración con el banco", reply.Text);
        Assert.False(again.OfferClaude);
    }

    [Fact]
    public async Task Si_la_sesion_no_esta_prepara_una_sesion_nueva_e_indica_la_procedencia()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, incident) = app.ImportTasks();
        var emptyProjects = Path.Combine(app.Env.Root, "claude-vacio", "projects");
        Directory.CreateDirectory(emptyProjects);

        // La bitácora trae el identificador, pero la sesión ya no existe en el equipo.
        var gone = app.Services.Claude.Prepare(report, "¿Por qué se quitó el diagrama de Gantt?", null, emptyProjects);
        Assert.False(gone.SessionCopy);
        Assert.Equal("claude", gone.Command);
        Assert.Equal(Provenance.NewSession, gone.Provenance);
        Assert.Contains("ya no está en este equipo", gone.Explanation);
        Assert.Contains("No tienes la conversación original", gone.Prompt);
        Assert.Contains("- .bitacora/2026-11-20-informe-punto-b.md", gone.Prompt);
        Assert.Contains("- entregables/informe-trimestral-v2.pdf", gone.Prompt);

        // La bitácora de la tarea no trae identificador de sesión.
        var none = app.Services.Claude.Prepare(incident, "¿Quién aprobó desactivar la importación manual?", null, emptyProjects);
        Assert.False(none.SessionCopy);
        Assert.Contains("no anota el identificador", none.Explanation);

        var saved = app.Services.Claude.SaveAnswer(none, "No consta en los archivos quién lo aprobó.");
        Assert.Equal(Provenance.NewSession, saved.Provenance);
        Assert.Null(saved.SessionId);
    }

    [Fact]
    public async Task Sin_resultados_lo_dice_y_no_inventa()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var thread = app.Services.Chat.ThreadFor(report.Id);

        var (reply, data) = await AskAsync(app, thread.Id, "¿Cuánto costó la licencia del servidor Zafiro?");
        Assert.Empty(data.Sources);
        Assert.NotNull(data.Missing);
        Assert.Contains("No encontré información", reply.Text);
    }

    [Fact]
    public async Task El_historial_del_chat_queda_solo_en_la_base_de_la_app()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var thread = app.Services.Chat.ThreadFor(report.Id);
        var before = Directory.GetFiles(app.Env.WorkFolder, "*", SearchOption.AllDirectories).Length;

        app.Services.Assistant.Send(thread.Id, "¿Qué cambió en el punto A?", via: "voz");
        await app.Services.Assistant.WhenIdleAsync();

        Assert.Equal("voz", app.Services.Chat.Messages(thread.Id)[0].Via);
        // Nada del chat se escribe en la carpeta de trabajo ni en su bitácora.
        Assert.Equal(before, Directory.GetFiles(app.Env.WorkFolder, "*", SearchOption.AllDirectories).Length);
        // Cada tarea tiene su propio hilo; el general queda vacío.
        Assert.Empty(app.Services.Chat.Messages(app.Services.Chat.ThreadFor(null).Id));
    }
}
