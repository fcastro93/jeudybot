using System.Text.Json;
using Acta.Core.Assistant;
using Acta.Core.Data;
using Acta.Core.Indexing;

namespace Acta.Tests.Unidad;

/// <summary>Las conversaciones de Claude Code de la carpeta de trabajo se leen (solo lectura) y el chat las cita.</summary>
[Trait(Categories.Trait, Categories.Unit)]
public class ClaudeSessionTests
{
    private const string SessionId = "2b9f6a10-3c4d-4e5f-9a6b-7c8d9e0f1a2b";      // la que anota la bitácora ficticia del punto B

    private static string Line(object value) => JsonSerializer.Serialize(value);

    private static object User(string cwd, string time, object content, bool meta = false, bool compact = false) => new
    {
        type = "user", cwd, sessionId = SessionId, timestamp = time, isSidechain = false, isMeta = meta, isCompactSummary = compact,
        message = new { role = "user", content },
    };

    private static object Assistant(string cwd, string time, bool sidechain, params object[] blocks) => new
    {
        type = "assistant", cwd, sessionId = SessionId, timestamp = time, isSidechain = sidechain,
        message = new { role = "assistant", content = blocks },
    };

    private static object Text(string text) => new { type = "text", text };

    /// <summary>Una conversación ficticia con la forma de las que guarda Claude Code.</summary>
    private static string[] Session(string cwd)
    {
        var analysis = """
            Terminé el análisis de los controles pendientes. Aquí está, organizado por sub-requisito.

            ## Sub-Requisito 10.1 — Procesos y mecanismos

            **10.1.2.a** — Entregable: Sí | Estatus: En proceso

            1. Objetivo: que los roles y responsabilidades del registro estén documentados y asignados.
            2. Falta: evidencia de que cada responsable aceptó el rol.
            3. Evidencia: un acuse de recibo firmado por cada responsable.

            **10.1.2.b** — Entregable: Sí | En proceso

            1. Objetivo: verificar por entrevista que los roles se entienden.
            2. Falta: el mecanismo formal de aceptación.

            ## Sub-Requisito 10.6 — Sincronización de hora


            """ + string.Join("\n\n", Enumerable.Range(1, 30).Select(i => $"**10.6.{i}** — Falta: capturar la configuración del reloj del servidor número {i} y guardarla como evidencia fechada."));
        return
        [
            Line(new { type = "session-owner", sessionId = SessionId }),
            Line(new { type = "ai-title", aiTitle = "Evidencias de registro en el sistema de auditoría", sessionId = SessionId }),
            Line(User(cwd, "2026-12-03T19:01:00.000Z",
                "<system-reminder>texto interno RECORDATORIO-INTERNO</system-reminder>De todos los pendientes dame el objetivo, qué falta y cómo evidenciarlo, consultando el documento de brechas.")),
            Line(Assistant(cwd, "2026-12-03T19:01:05.000Z", false, new { type = "thinking", thinking = "RAZONAMIENTO-INTERNO" }, Text("Voy a leer el documento de brechas."),
                new { type = "tool_use", id = "t1", name = "Read", input = new { file_path = "brechas.xlsx" } })),
            Line(User(cwd, "2026-12-03T19:01:06.000Z", new object[] { new { type = "tool_result", tool_use_id = "t1", content = "SALIDA-DE-HERRAMIENTA fila 1" } })),
            Line(new { type = "api-request-blob", message = new { content = new object[] { new { type = "text", text = "COPIA-DE-PETICION" } } }, note = "\"type\":\"user\"" }),
            Line(Assistant(cwd, "2026-12-03T19:02:00.000Z", true, Text("Informe de un subagente que no debe leerse: TEXTO-DE-SUBAGENTE con bastante contenido para superar el mínimo."))),
            Line(Assistant(cwd, "2026-12-03T19:04:00.000Z", false, Text(analysis))),
            Line(User(cwd, "2026-12-03T19:30:00.000Z", "This session is being continued… RESUMEN-DE-COMPACTACION", compact: true)),
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"línea a medio escri",
        ];
    }

    [Fact]
    public async Task El_chat_cita_lo_que_respondio_Claude_Code_y_no_lee_lo_interno()
    {
        using var app = new ExampleApp();
        var s = app.Services;
        var projects = Path.Combine(app.Env.Root, "claude-projects");
        var work = Path.GetFullPath(app.Env.WorkFolder);

        // La carpeta del proyecto, una subcarpeta suya y una carpeta vecina de nombre parecido (que no es de aquí).
        var own = Directory.CreateDirectory(Path.Combine(projects, ClaudeSessions.Encode(work))).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(projects, ClaudeSessions.Encode(Path.Combine(work, "entregables")))).FullName;
        var neighbour = Directory.CreateDirectory(Path.Combine(projects, ClaudeSessions.Encode(work + "-copia"))).FullName;
        var file = Path.Combine(own, SessionId + ".jsonl");
        File.WriteAllLines(file, Session(work));
        File.WriteAllLines(Path.Combine(sub, "11111111-aaaa-bbbb-cccc-000000000001.jsonl"),
            [Line(User(Path.Combine(work, "entregables"), "2026-12-02T10:00:00.000Z", "Revisa el informe trimestral y dime si falta la tabla de fases del anexo.")),
             Line(Assistant(Path.Combine(work, "entregables"), "2026-12-02T10:01:00.000Z", false, Text("La tabla de fases del anexo está completa; solo falta numerar las páginas del anexo técnico.")))]);
        File.WriteAllLines(Path.Combine(neighbour, "22222222-aaaa-bbbb-cccc-000000000002.jsonl"),
            [Line(User(work + "-copia", "2026-12-02T10:00:00.000Z", "Conversación de OTRA-CARPETA que no debe aparecer en esta.")),
             Line(Assistant(work + "-copia", "2026-12-02T10:01:00.000Z", false, Text("Respuesta de OTRA-CARPETA con suficiente texto para que se indexara si se leyera.")))]);
        // Claude Code abierto en la carpeta de arriba: una conversación que trabaja con esta carpeta (se lee) y otra que no.
        var parentFolder = Path.GetDirectoryName(work)!;
        var above = Directory.CreateDirectory(Path.Combine(projects, ClaudeSessions.Encode(parentFolder))).FullName;
        File.WriteAllLines(Path.Combine(above, "33333333-aaaa-bbbb-cccc-000000000003.jsonl"),
            [Line(User(parentFolder, "2026-12-01T09:00:00.000Z", "Vuelve a darme lo que te pedí de los pendientes.")),
             Line(Assistant(parentFolder, "2026-12-01T09:00:05.000Z", false, new { type = "tool_use", id = "t9", name = "Read", input = new { file_path = Path.Combine(work, "contexto-proyecto.md") } })),
             Line(Assistant(parentFolder, "2026-12-01T09:01:00.000Z", false, Text($"El control de sincronización horaria ya está evidenciado; este contenido quedó registrado en {Path.Combine(work, ".bitacora")} y falta actualizar el estatus.")))]);
        File.WriteAllLines(Path.Combine(above, "44444444-aaaa-bbbb-cccc-000000000004.jsonl"),
            [Line(User(parentFolder, "2026-12-01T09:00:00.000Z", "Ordena mis fotos de vacaciones por fecha, por favor.")),
             Line(Assistant(parentFolder, "2026-12-01T09:01:00.000Z", false, Text("Conversación de OTRO-ASUNTO en la carpeta de arriba, que no trabaja con la carpeta del proyecto y no debe leerse.")))]);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));      // la conversación más reciente
        var stamp = File.GetLastWriteTimeUtc(file);
        var length = new FileInfo(file).Length;

        s.Indexer.ClaudeProjectsDir = projects;
        await app.IndexAsync();
        var workFiles = s.Indexer.WorkFileCount();
        Assert.Equal(3, s.Indexer.SessionCount());
        Assert.Equal(workFiles + 3, s.Indexer.Files().Count);
        Assert.Contains(s.Indexer.Files(), f => f.Kind == FileKind.Session && s.Indexer.FileText(f.Id).Contains("sincronización horaria ya está evidenciado"));
        Assert.DoesNotContain(s.Indexer.Files(), f => s.Indexer.FileText(f.Id).Contains("OTRO-ASUNTO"));

        var session = s.Indexer.Files().Single(f => f.Kind == FileKind.Session && f.Meta.SessionId == SessionId);
        Assert.Equal("Evidencias de registro en el sistema de auditoría", session.Meta.Title);
        var text = s.Indexer.FileText(session.Id);
        Assert.Contains("acuse de recibo firmado", text);
        Assert.Contains("servidor número 30", text);                                   // la respuesta larga entra entera, en varios fragmentos
        foreach (var hidden in new[] { "RECORDATORIO-INTERNO", "RAZONAMIENTO-INTERNO", "SALIDA-DE-HERRAMIENTA", "COPIA-DE-PETICION", "TEXTO-DE-SUBAGENTE", "RESUMEN-DE-COMPACTACION", "Voy a leer el documento", "medio escri" })
            Assert.DoesNotContain(hidden, text);
        Assert.DoesNotContain(s.Indexer.Files(), f => s.Indexer.FileText(f.Id).Contains("OTRA-CARPETA"));

        // El chat responde con eso y lo cita como conversación con Claude Code.
        var thread = s.Chat.ThreadFor(null);
        var (_, reply) = s.Assistant.Send(thread.Id, "¿Qué evidencia falta del control 10.1.2.a?");
        await s.Assistant.WhenIdleAsync();
        var answer = s.Chat.Get(reply.Id)!;
        TestContext.Current.TestOutputHelper?.WriteLine(answer.Text);
        // La primera fuente es el fragmento de la respuesta de Claude que nombra ese control.
        var source = answer.Data<AnswerData>()!.Sources[0];
        Assert.Equal(FileKind.Session, source.Kind);
        Assert.Contains("10.1.2.a", source.Excerpt);
        TestContext.Current.TestOutputHelper?.WriteLine(source.Citation);
        Assert.StartsWith("Conversación con Claude Code «Evidencias de registro en el sistema de auditoría», respuesta del 03/12/2026", source.Citation);
        Assert.Contains("acuse de recibo", answer.Text);
        // Al pulsar la cita se muestra la respuesta completa de Claude.
        var locator = source.Citation[(source.Citation.LastIndexOf(", ", StringComparison.Ordinal) + 2)..];
        var passage = s.Indexer.SessionPassage(source.SourceId, locator);
        Assert.StartsWith("Terminé el análisis", passage);
        Assert.Contains("servidor número 30", passage);

        // «Lo último que respondió Claude»: sin modelo local da el principio y avisa de que sigue; «léemela» la da entera y sin Markdown.
        (_, reply) = s.Assistant.Send(thread.Id, "qué fue lo último que respondió cloude", "voz");       // así lo escribió el dictado
        await s.Assistant.WhenIdleAsync();
        var last = s.Chat.Get(reply.Id)!;
        Assert.Equal(MessageKind.Answer, last.Kind);
        Assert.StartsWith("Lo último que respondió Claude (03/12/2026", last.Text);
        Assert.Contains("Terminé el análisis de los controles pendientes", last.Text);
        Assert.Contains("La respuesta sigue", last.Text);
        Assert.Equal(FileKind.Session, Assert.Single(last.Data<AnswerData>()!.Sources).Kind);

        (_, reply) = s.Assistant.Send(thread.Id, "Léeme la última respuesta de Claude");
        await s.Assistant.WhenIdleAsync();
        var whole = s.Chat.Get(reply.Id)!.Text;
        Assert.Contains("servidor número 30", whole);
        // En pantalla se dibuja con su formato; en voz alta va sin marcas y con los números de control deletreados.
        Assert.Contains("## Sub-Requisito 10.1 — Procesos y mecanismos", whole);
        var spoken = Acta.Core.Voice.SpeechService.CleanForSpeech(whole);
        Assert.Contains("Sub-Requisito 10 punto 1 — Procesos y mecanismos.", spoken);
        Assert.Contains("10 punto 6 punto 30 — Falta", spoken);
        Assert.DoesNotContain("**", spoken);
        Assert.DoesNotContain("#", spoken);

        // Preguntar por un tema sigue siendo una búsqueda normal.
        (_, reply) = s.Assistant.Send(thread.Id, "¿Qué dijo Claude sobre el control 10.1.2.b?");
        await s.Assistant.WhenIdleAsync();
        Assert.DoesNotContain("Lo último que respondió Claude", s.Chat.Get(reply.Id)!.Text);

        // La conversación que la bitácora anota en una tarea queda entre las fuentes de esa tarea.
        var (report, _) = app.ImportTasks();
        Assert.Contains(s.Indexer.FilesForTask(report), f => f.Kind == FileKind.Session && f.Meta.SessionId == SessionId);
        // Las tareas no se sacan de las conversaciones.
        Assert.DoesNotContain(s.Indexer.SuggestTasks(s.Tasks.All()), x => x.Source.StartsWith(ClaudeSessions.Prefix));

        // Solo lectura, y al desactivarlo desaparecen del índice.
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
        Assert.Equal(length, new FileInfo(file).Length);
        s.Indexer.IncludeClaudeSessions = false;
        await s.Indexer.ScanAsync();
        Assert.Equal(0, s.Indexer.SessionCount());
        Assert.Equal(workFiles, s.Indexer.WorkFileCount());
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void La_carpeta_de_conversaciones_se_nombra_como_lo_hace_Claude_Code() =>
        Assert.Equal("C--Users-ana-pci-siem-evidencias", ClaudeSessions.Encode(@"C:\Users\ana\pci-siem-evidencias\"));
}
