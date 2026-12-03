using Acta.Core.Assistant;
using Acta.Core.Data;
using Acta.Core.Tasks;

namespace Acta.Tests.Unidad;

/// <summary>Tareas propuestas desde una bitácora que no trae el campo «tarea:» en sus entradas.</summary>
[Trait(Categories.Trait, Categories.Unit)]
public class JournalTaskTests
{
    // Datos ficticios con la forma de una bitácora llevada a mano o por un asistente: sin metadatos de tarea.
    private const string Context = """
        # Contexto del proyecto: evidencias de auditoría

        ## 1. Objetivo

        Reunir las evidencias de los controles del sistema de registro.

        - Este punto es solo descripción, no una tarea.

        ## 4. Controles

        | Control | Descripción | Estado |
        | --- | --- | --- |
        | 10.2.1 | Registros de auditoría habilitados | Cumple |
        | 10.4.1 | Revisión diaria de **alertas** | Pendiente |
        | 10.5.1 | Retención de registros por 12 meses | En curso |
        | 10.7.2 | Detección de fallos del sistema de registro | No cumple |

        ## 5. Trabajo reciente relevante

        - Se configuró el reenvío de registros del cortafuegos.

        ## 6. Próximos pasos

        1. Documentar el procedimiento de revisión diaria.
        2. Pedir a Laura Campos la exportación de [alertas de noviembre](alertas.csv).
           - detalle sangrado que no es una tarea aparte
        """;

    private const string Entry = """
        # 2026-12-02 — Entrada inicial

        ## Qué se hizo

        - Se creó la carpeta de evidencias.

        ## Pendientes

        - [ ] EV-12: Capturar la pantalla de retención de registros
        - [x] Solicitar acceso de lectura al sistema de registro
        - Validar la hora de los servidores con NTP.

        ```
        - [ ] esto está dentro de un bloque de código y no cuenta
        ```
        """;

    [Fact]
    public void Encuentra_tablas_con_estado_listas_de_pendientes_y_casillas()
    {
        var context = JournalTaskFinder.Find(Context);
        foreach (var c in context) TestContext.Current.TestOutputHelper?.WriteLine($"{(c.Done ? "[x]" : "[ ]")} {c.Key} {c.Title}  ({c.Section})");

        Assert.Equal(6, context.Count);
        Assert.True(Assert.Single(context, c => c.Title == "10.2.1: Registros de auditoría habilitados").Done);
        Assert.False(Assert.Single(context, c => c.Title == "10.4.1: Revisión diaria de alertas").Done);
        Assert.False(Assert.Single(context, c => c.Title.StartsWith("10.5.1")).Done);
        Assert.False(Assert.Single(context, c => c.Title.StartsWith("10.7.2")).Done);            // «No cumple» no es «hecha»
        Assert.Contains(context, c => c.Title == "Documentar el procedimiento de revisión diaria" && c.Section == "6. Próximos pasos");
        Assert.Contains(context, c => c.Title == "Pedir a Laura Campos la exportación de alertas de noviembre");
        // Ni las listas descriptivas ni el trabajo ya contado se confunden con tareas.
        Assert.DoesNotContain(context, c => c.Title.Contains("descripción") || c.Title.Contains("cortafuegos") || c.Title.Contains("sangrado"));

        var entry = JournalTaskFinder.Find(Entry);
        Assert.Equal(3, entry.Count);
        var withKey = Assert.Single(entry, c => c.Key == "EV-12");
        Assert.Equal("Capturar la pantalla de retención de registros", withKey.Title);
        Assert.True(Assert.Single(entry, c => c.Title.StartsWith("Solicitar acceso")).Done);
        Assert.Contains(entry, c => c.Title == "Validar la hora de los servidores con NTP" && !c.Done);
    }

    [Fact]
    public async Task El_tablero_propone_las_tareas_de_una_bitacora_sin_metadatos_y_no_toca_la_carpeta()
    {
        using var app = new ExampleApp();
        // Carpeta de trabajo con solo el contexto y una entrada, como en un proyecto recién empezado.
        Directory.Delete(app.Env.WorkFolder, recursive: true);
        Directory.CreateDirectory(Path.Combine(app.Env.WorkFolder, ".bitacora"));
        var contextFile = Path.Combine(app.Env.WorkFolder, "contexto-proyecto.md");
        var entryFile = Path.Combine(app.Env.WorkFolder, ".bitacora", "2026-12-02_contexto-proyecto-y-bitacora.md");
        File.WriteAllText(contextFile, Context);
        File.WriteAllText(entryFile, Entry);
        var stamp = File.GetLastWriteTimeUtc(entryFile);
        await app.IndexAsync();
        var s = app.Services;

        // Antes no se proponía nada: ninguna entrada trae «tarea:».
        Assert.Empty(s.Indexer.SuggestTasksFromJournal(s.Tasks.All()));

        var suggested = s.Indexer.SuggestTasks(s.Tasks.All());
        Assert.Equal(9, suggested.Count);
        Assert.Equal(7, suggested.Count(x => x.Task.Status == TaskState.Pending));
        Assert.Equal(2, suggested.Count(x => x.Task.Status == TaskState.Done));
        Assert.Contains(suggested, x => x.Source == "contexto-proyecto.md" && x.Section == "4. Controles");
        Assert.Contains(suggested, x => x.Source == ".bitacora/2026-12-02_contexto-proyecto-y-bitacora.md" && x.Task.Key == "EV-12");

        // El chat responde por el tablero (vacío) y avisa de lo que hay para añadir, en vez de citar documentos.
        var thread = s.Chat.ThreadFor(null);
        var (_, reply) = s.Assistant.Send(thread.Id, "¿Tiene las tareas cargadas de la bitácora?", "voz");
        await s.Assistant.WhenIdleAsync();
        var answer = s.Chat.Get(reply.Id)!;
        TestContext.Current.TestOutputHelper?.WriteLine(answer.Text);
        Assert.Contains("El tablero está vacío", answer.Text);
        Assert.Contains("9 tareas que no están en el tablero", answer.Text);
        Assert.Empty(answer.Data<AnswerData>()!.Sources);

        // Al añadir unas y descartar otras, no se vuelven a proponer.
        foreach (var x in suggested.Where(x => x.Task.Status == TaskState.Pending).Take(5)) s.Tasks.Save(x.Task);
        var ignored = suggested.Where(x => x.Task.Status == TaskState.Done).Select(x => x.Task.Title).ToList();
        var rest = s.Indexer.SuggestTasks(s.Tasks.All(), ignored);
        Assert.Equal(2, rest.Count);
        Assert.All(rest, x => Assert.Equal(TaskState.Pending, x.Task.Status));

        (_, reply) = s.Assistant.Send(thread.Id, "¿Qué tareas tengo?");
        await s.Assistant.WhenIdleAsync();
        Assert.Contains("5 tareas abiertas", s.Chat.Get(reply.Id)!.Text);

        // La carpeta de trabajo sigue intacta.
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(entryFile));
        Assert.Equal(2, Directory.GetFiles(app.Env.WorkFolder, "*", SearchOption.AllDirectories).Length);
    }

    [Theory]
    [InlineData("¿Qué cambió en el punto A?")]
    [InlineData("¿Por qué se cambió el punto A?")]
    [InlineData("¿Qué tareas quedaron pendientes en el informe del punto B?")]
    public async Task Las_preguntas_sobre_el_trabajo_siguen_buscando_en_las_fuentes(string question)
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, _) = app.ImportTasks();
        var thread = app.Services.Chat.ThreadFor(report.Id);
        var (_, reply) = app.Services.Assistant.Send(thread.Id, question);
        await app.Services.Assistant.WhenIdleAsync();
        var answer = app.Services.Chat.Get(reply.Id)!;
        Assert.DoesNotContain("En el tablero hay", answer.Text);
        Assert.NotEmpty(answer.Data<AnswerData>()!.Sources);
    }
}
