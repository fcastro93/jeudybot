using Acta.Core.Assistant;
using Acta.Core.Data;
using Acta.Core.Tasks;

namespace Acta.Tests.Unidad;

/// <summary>Cambios de estado dichos en el chat: «el control 10.3.3 ya está terminado», «márcala como hecha», «hazlo».</summary>
[Trait(Categories.Trait, Categories.Unit)]
public class TaskStatusChatTests
{
    // Títulos ficticios con la forma de los que salen de una tabla de controles.
    private static readonly string[] Titles =
    [
        @"10.3.3: Sub-Requisito 10.3\Control 10.3.3\Entregables\Informe_10.3.3_V3.0.docx",
        @"10.6.1: Sub-Requisito 10.6\Control 10.6.1\Entregables\Informe_10.6.1_V2.2.docx",
        "10.2 — todo el bloque (10.2.1, 10.2.1.1–10.2.1.7, 10.2.2): ya hay entregable en cada uno, falta evidencia",
        "10.3.2 — ya hay documento; falta cerrar la parte del almacenamiento",
        "Informe trimestral para Ana Morales",
    ];

    private static List<TaskItem> Board(ExampleApp app)
    {
        foreach (var title in Titles) app.Services.Tasks.Save(new TaskItem { Title = title });
        return app.Services.Tasks.All();
    }

    private static async Task<ChatMessage> Say(ExampleApp app, long threadId, string text, string via = "texto")
    {
        var (_, reply) = app.Services.Assistant.Send(threadId, text, via);
        await app.Services.Assistant.WhenIdleAsync();
        var answer = app.Services.Chat.Get(reply.Id)!;
        TestContext.Current.TestOutputHelper?.WriteLine($"> {text}\n{answer.Text}\n");
        return answer;
    }

    [Theory]
    [InlineData("el control 10.3.3 ya está terminado", TaskState.Done)]
    [InlineData("El control 10.3.3 ya está terminado.", TaskState.Done)]
    [InlineData("ya terminé el 10.3.3", TaskState.Done)]
    [InlineData("Listo el 10.3.3", TaskState.Done)]
    [InlineData("marca el 10.3.3 como hecho", TaskState.Done)]
    [InlineData("el 10.3.3 está en curso", TaskState.InProgress)]
    [InlineData("el 10.3.3 quedó bloqueado por falta de acceso", TaskState.Blocked)]
    [InlineData("el 10.3.3 todavía no está terminado", TaskState.Pending)]
    [InlineData("Marque la 10.3.3 como terminada.", TaskState.Done)]
    [InlineData("Marqué la 10.3.3 como terminada", TaskState.Done)]
    [InlineData("Marcar la 10.3.3 como terminada", TaskState.Done)]
    [InlineData("¿Puedes marcar la 10.3.3 como terminada?", TaskState.Done)]
    [InlineData("quiero que marques la 10.3.3 como hecha", TaskState.Done)]
    [InlineData("10.3.3 terminada", TaskState.Done)]
    [InlineData("Cierre la 10.3.3", TaskState.Done)]
    [InlineData("dar por cerrada la 10.3.3", TaskState.Done)]
    [InlineData("Ponga el 10.3.3 en curso", TaskState.InProgress)]
    [InlineData("Deje la 10.3.3 como bloqueada", TaskState.Blocked)]
    public void Una_afirmacion_o_una_orden_con_el_numero_cambia_esa_tarea(string text, string status)
    {
        using var app = new ExampleApp();
        var tasks = Board(app);
        var request = TaskStatusCommand.Parse(text, tasks, openTask: null);
        Assert.NotNull(request);
        Assert.Equal(status, request.Status);
        Assert.StartsWith("10.3.3:", Assert.Single(request.Targets).Title);
        Assert.Empty(request.Candidates);
    }

    [Theory]
    [InlineData("¿El control 10.3.3 ya está terminado?")]
    [InlineData("el control 10.3.3 ya está terminado?")]
    [InlineData("no sé si el control 10.3.3 ya está terminado")]
    [InlineData("qué quedó pendiente del 10.3.3")]
    [InlineData("resúmeme lo que ya está hecho del 10.3.3")]
    [InlineData("¿Qué cambió en el punto A?")]
    [InlineData("¿Por qué se hizo así?")]
    [InlineData("Prepárame un mensaje para mi jefe sobre lo que ya está terminado")]
    [InlineData("crea una tarea para dejar lista la presentación")]
    [InlineData("qué tareas tengo pendientes")]
    [InlineData("Necesito el entregable del 10.3.3 terminado para el viernes")]
    [InlineData("explícame por qué el 10.3.3 está pendiente")]
    [InlineData("¿Cómo marco la 10.3.3 como terminada?")]
    public void Las_preguntas_y_los_demas_pedidos_no_cambian_nada(string text) =>
        Assert.False(TaskStatusCommand.LooksLikeStatusChange(text));

    [Fact]
    public async Task El_chat_de_la_tarea_la_marca_hecha_lo_dice_y_se_puede_deshacer()
    {
        using var app = new ExampleApp();
        var control = Board(app).First(t => t.Title.StartsWith("10.3.3:"));
        var s = app.Services;
        var thread = s.Chat.ThreadFor(control.Id);

        // Lo que se dictó en el hilo de la tarea.
        var answer = await Say(app, thread.Id, "el control 10.3.3 ya está terminado", "voz");
        Assert.Equal(MessageKind.Action, answer.Kind);
        Assert.Equal(TaskState.Done, s.Tasks.Get(control.Id)!.Status);
        Assert.StartsWith("Marqué «10.3.3:", answer.Text);
        Assert.Contains("como hecha (estaba pendiente)", answer.Text);
        var data = answer.Data<TaskActionData>()!;
        Assert.Equal(control.Id, Assert.Single(data.Changes).TaskId);
        Assert.Equal(TaskState.Pending, data.Changes[0].Previous);
        // Las demás tareas no se tocan.
        Assert.All(s.Tasks.All().Where(t => t.Id != control.Id), t => Assert.Equal(TaskState.Pending, t.Status));

        // «hazlo» ya no lanza una búsqueda en los documentos: no queda nada pendiente y lo dice.
        var bare = await Say(app, thread.Id, "hazlo");
        Assert.Equal(MessageKind.Notice, bare.Kind);
        Assert.StartsWith("¿Qué quieres que haga?", bare.Text);

        // Una pregunta no cambia el estado: responde, y dice cómo figura en el tablero.
        var asked = await Say(app, thread.Id, "¿El control 10.3.3 ya está en curso?");
        Assert.Equal(MessageKind.Answer, asked.Kind);
        Assert.StartsWith("En el tablero, «10.3.3:", asked.Text);
        Assert.Contains("figura como hecha", asked.Text);
        Assert.Equal(TaskState.Done, s.Tasks.Get(control.Id)!.Status);

        // Repetirlo no cambia nada.
        var again = await Say(app, thread.Id, "ya está terminado");
        Assert.Contains("ya estaba hecha", again.Text);
        Assert.Empty(again.Data<TaskActionData>()!.Changes);

        // Deshacer devuelve el estado anterior.
        s.Assistant.UndoTaskAction(answer.Id);
        Assert.Equal(TaskState.Pending, s.Tasks.Get(control.Id)!.Status);
        var undone = s.Chat.Get(answer.Id)!;
        Assert.True(undone.Data<TaskActionData>()!.Undone);
        Assert.Contains("Deshecho", undone.Text);

        // Con la tarea abierta basta el pronombre o nada, en cualquier forma del verbo.
        await Say(app, thread.Id, "Márquela como terminada.", "voz");
        Assert.Equal(TaskState.Done, s.Tasks.Get(control.Id)!.Status);
        await Say(app, thread.Id, "reábrala");
        Assert.Equal(TaskState.Pending, s.Tasks.Get(control.Id)!.Status);
        await Say(app, thread.Id, "márcala como en curso");
        Assert.Equal(TaskState.InProgress, s.Tasks.Get(control.Id)!.Status);
        await Say(app, thread.Id, "esto está bloqueado");
        Assert.Equal(TaskState.Blocked, s.Tasks.Get(control.Id)!.Status);

        // Desde el hilo de una tarea se puede cambiar otra nombrándola.
        var other = await Say(app, thread.Id, "el 10.6.1 ya quedó listo");
        Assert.Equal(TaskState.Done, s.Tasks.All().First(t => t.Title.StartsWith("10.6.1:")).Status);
        Assert.Equal(TaskState.Blocked, s.Tasks.Get(control.Id)!.Status);
        Assert.Contains("10.6.1", other.Text);
    }

    [Fact]
    public async Task En_el_chat_general_varias_a_la_vez_las_que_no_existen_y_las_dudosas()
    {
        using var app = new ExampleApp();
        var tasks = Board(app);
        var s = app.Services;
        var thread = s.Chat.ThreadFor(null);

        var both = await Say(app, thread.Id, "los controles 10.3.3 y 10.6.1 ya están terminados, y el 10.9.9 también");
        Assert.Equal(2, both.Data<TaskActionData>()!.Changes.Count);
        Assert.Contains("Marqué 2 tareas como hechas:", both.Text);
        Assert.Contains("ninguna tarea «10.9.9»", both.Text);
        Assert.Equal(2, s.Tasks.All().Count(t => t.Status == TaskState.Done));

        // Por las palabras del título.
        await Say(app, thread.Id, "ya terminé el informe trimestral de Ana");
        Assert.Equal(TaskState.Done, s.Tasks.All().First(t => t.Title.StartsWith("Informe trimestral")).Status);

        // Sin tarea abierta ni nada que la identifique, no se toca ninguna.
        var before = s.Tasks.All().Select(t => t.Status).ToList();
        var none = await Say(app, thread.Id, "ya está terminado");
        Assert.Contains("No encontré en el tablero la tarea", none.Text);
        Assert.Equal(before, s.Tasks.All().Select(t => t.Status).ToList());

        // Dos tareas con el mismo número: pregunta, y «la segunda» o el botón eligen.
        var twin = new TaskItem { Title = "10.3.2: Evidencia pendiente del almacenamiento" };
        s.Tasks.Save(twin);
        var asked = await Say(app, thread.Id, "el 10.3.2 está en curso");
        var choices = asked.Data<TaskActionData>()!.Choices;
        Assert.Equal(2, choices.Count);
        Assert.Contains("Hay varias tareas que coinciden", asked.Text);
        Assert.All(s.Tasks.All().Where(t => t.Title.StartsWith("10.3.2")), t => Assert.Equal(TaskState.Pending, t.Status));

        var chosen = await Say(app, thread.Id, "la segunda");
        Assert.Equal(MessageKind.Action, chosen.Kind);
        Assert.Equal(TaskState.InProgress, s.Tasks.Get(choices[1].TaskId)!.Status);
        Assert.Equal(TaskState.Pending, s.Tasks.Get(choices[0].TaskId)!.Status);
        Assert.Empty(s.Chat.Get(asked.Id)!.Data<TaskActionData>()!.Choices);

        // Con el botón.
        var askedAgain = await Say(app, thread.Id, "el 10.3.2 ya está hecho");
        var first = askedAgain.Data<TaskActionData>()!.Choices[0].TaskId;
        s.Assistant.ChooseTask(askedAgain.Id, first);
        Assert.Equal(TaskState.Done, s.Tasks.Get(first)!.Status);
        Assert.Single(s.Chat.Get(askedAgain.Id)!.Data<TaskActionData>()!.Changes);

        // Y «no» lo deja como estaba.
        var third = await Say(app, thread.Id, "el 10.2 está bloqueado");
        Assert.Single(third.Data<TaskActionData>()!.Changes);          // «10.2» es solo el bloque, no «10.2.1»
        Assert.StartsWith("10.2 —", third.Data<TaskActionData>()!.Changes[0].Title);
    }

    [Fact]
    public void Una_tabla_con_rutas_de_archivo_da_titulos_legibles_y_no_repite_lo_que_ya_esta_en_el_tablero()
    {
        const string context = """
            ## Controles

            | Control | Entregable | Estado |
            | --- | --- | --- |
            | 10.3.3 | Sub-Requisito 10.3\Control 10.3.3\Entregables\Informe_10.3.3_V3.0.docx | En proceso |
            | 10.6.1 | Sub-Requisito 10.6\Control 10.6.1\Entregables\Informe_10.6.1_V2.2.docx | Pendiente |

            ## Avance

            | Control | Entregable | Qué falta | Estado |
            | --- | --- | --- | --- |
            | 10.7.2 | Sub-Requisito 10.7\Control 10.7.2\Entregables\Informe_10.7.2.docx | Probar la alerta de caída del registro | Pendiente |
            | 10.4.1 | N/A | Revisar altas/bajas de usuarios | Hecho |
            """;
        var found = JournalTaskFinder.Find(context);
        foreach (var c in found) TestContext.Current.TestOutputHelper?.WriteLine($"{(c.Done ? "[x]" : "[ ]")} {c.Title}");
        Assert.Contains(found, c => c.Title == "10.3.3: Informe_10.3.3_V3.0.docx");
        Assert.Contains(found, c => c.Title == "10.6.1: Informe_10.6.1_V2.2.docx");
        Assert.Contains(found, c => c.Title == "10.7.2: Probar la alerta de caída del registro");
        Assert.Contains(found, c => c.Title == "10.4.1: Revisar altas/bajas de usuarios" && c.Done);
        Assert.DoesNotContain(found, c => c.Title.Contains('\\'));

        Assert.Equal("10.3.3", JournalTaskFinder.LeadingId(@"10.3.3: Sub-Requisito 10.3\Control 10.3.3\Entregables\Informe.docx"));
        Assert.Equal("10.4.1.a / 10.4.1.b", JournalTaskFinder.LeadingId("10.4.1.a / 10.4.1.b: Sub-Requisito 10.4"));
        Assert.Null(JournalTaskFinder.LeadingId("Nota: llamar a Laura"));
    }

    [Fact]
    public async Task Las_tareas_ya_anadidas_con_el_titulo_antiguo_no_se_proponen_otra_vez()
    {
        using var app = new ExampleApp();
        Directory.Delete(app.Env.WorkFolder, recursive: true);
        Directory.CreateDirectory(app.Env.WorkFolder);
        File.WriteAllText(Path.Combine(app.Env.WorkFolder, "contexto-proyecto.md"), """
            ## Controles

            | Control | Entregable | Estado |
            | --- | --- | --- |
            | 10.3.3 | Sub-Requisito 10.3\Control 10.3.3\Entregables\Informe_10.3.3_V3.0.docx | En proceso |
            | 10.6.1 | Sub-Requisito 10.6\Control 10.6.1\Entregables\Informe_10.6.1_V2.2.docx | Pendiente |
            """);
        await app.IndexAsync();
        var s = app.Services;
        // Así quedó en el tablero con la versión anterior.
        s.Tasks.Save(new TaskItem { Title = @"10.3.3: Sub-Requisito 10.3\Control 10.3.3\Entregables\Informe_10.3.3_V3.0.docx" });

        var suggested = s.Indexer.SuggestTasks(s.Tasks.All());
        Assert.Equal("10.6.1: Informe_10.6.1_V2.2.docx", Assert.Single(suggested).Task.Title);

        // «Revisar y añadir…» como pasos de una sola tarea recoge también la que ya estaba suelta y le arregla el título.
        s.Tasks.Save(new TaskItem { Title = "Llamar a Laura Campos" });                 // no viene de la carpeta: no se toca
        var already = s.Indexer.TasksFromWorkFolder(s.Tasks.All());
        Assert.StartsWith("10.3.3:", Assert.Single(already).Task.Title);
        TaskGrouping.Import(s.Tasks, suggested, "Requisito 10");
        var parent = s.Tasks.All().Single(t => t.Title == "Requisito 10");
        Assert.Equal(1, TaskGrouping.Adopt(s.Tasks, parent, already));
        var steps = s.Tasks.Children(parent.Id);
        Assert.Equal(2, steps.Count);
        Assert.Contains(steps, t => t.Title == "10.3.3: Informe_10.3.3_V3.0.docx");
        Assert.Null(s.Tasks.All().Single(t => t.Title.StartsWith("Llamar")).ParentId);
        Assert.Empty(s.Indexer.SuggestTasks(s.Tasks.All()));
    }

    [Fact]
    public async Task Las_tareas_encontradas_pueden_entrar_como_pasos_de_una_sola_y_las_sueltas_unirse_despues()
    {
        using var app = new ExampleApp();
        Directory.Delete(app.Env.WorkFolder, recursive: true);
        Directory.CreateDirectory(Path.Combine(app.Env.WorkFolder, ".bitacora"));
        File.WriteAllText(Path.Combine(app.Env.WorkFolder, "contexto-proyecto.md"), """
            ## Controles

            | Control | Descripción | Estado |
            | --- | --- | --- |
            | 10.2.1 | Registros de auditoría habilitados | Cumple |
            | 10.4.1 | Revisión diaria de alertas | Pendiente |
            | 10.5.1 | Retención de registros por 12 meses | En curso |
            """);
        // Una entrada escrita como pide la guía: una tarea y sus pasos.
        File.WriteAllText(Path.Combine(app.Env.WorkFolder, ".bitacora", "2026-12-03-evidencias.md"), """
            ---
            fecha: 2026-12-03
            tarea: AUD-10
            titulo_tarea: Evidencias del requisito 10
            ---
            # Evidencias del requisito 10

            ## Qué se hizo

            - Se revisó el control 10.2.1.

            ## Pasos

            - [x] 10.2.1: Registros de auditoría habilitados
            - [ ] 10.6.1: Sincronización de hora
            - [ ] 10.7.2: Detección de fallos del registro
            """);
        await app.IndexAsync();
        var s = app.Services;

        // La entrada con «tarea:» propone su tarea y, dentro de ella, sus pasos.
        var suggested = s.Indexer.SuggestTasks(s.Tasks.All());
        foreach (var x in suggested) TestContext.Current.TestOutputHelper?.WriteLine($"{x.Task.Key} {x.Task.Title}  <- {x.ParentKey} ({x.Source})");
        Assert.Contains(suggested, x => x.Task.Key == "AUD-10" && x.ParentKey is null);
        var steps = suggested.Where(x => x.ParentKey == "AUD-10").ToList();
        Assert.Equal(3, steps.Count);                                   // 10.2.1 también está en el contexto: vale la mención más reciente
        Assert.All(steps, x => Assert.Equal("Evidencias del requisito 10", x.ParentTitle));

        // Sin agrupar: los de la tabla entran sueltos y los pasos, dentro de su tarea.
        TaskGrouping.Import(s.Tasks, suggested);
        var parent = s.Tasks.GetByKey("AUD-10")!;
        Assert.Equal(3, s.Tasks.Children(parent.Id).Count);
        var loose = s.Tasks.All().Where(t => t.ParentId is null && t.Id != parent.Id).ToList();
        Assert.Equal(2, loose.Count);
        Assert.Empty(s.Indexer.SuggestTasks(s.Tasks.All()));

        // «Unir tareas…»: las sueltas pasan a ser pasos de la misma tarea, con su estado.
        var target = TaskGrouping.FindOrCreateParent(s.Tasks, "evidencias del requisito 10", null, loose);
        Assert.Equal(parent.Id, target.Id);
        Assert.Equal(2, TaskGrouping.MoveUnder(s.Tasks, target, loose));
        var children = s.Tasks.Children(parent.Id);
        Assert.Equal(5, children.Count);
        Assert.Contains(children, t => t.Title.StartsWith("10.2.1") && t.Status == TaskState.Done);
        Assert.Single(s.Tasks.All(), t => t.ParentId is null);

        // Desde el chat de la tarea principal se cierran sus pasos por número.
        var thread = s.Chat.ThreadFor(parent.Id);
        await Say(app, thread.Id, "el control 10.4.1 ya está terminado");
        Assert.Equal(TaskState.Done, s.Tasks.All().First(t => t.Title.StartsWith("10.4.1")).Status);
        Assert.NotEqual(TaskState.Done, s.Tasks.Get(parent.Id)!.Status);
    }

    [Fact]
    public void Al_anadir_agrupadas_se_crea_una_sola_tarea_con_todos_los_pasos()
    {
        using var app = new ExampleApp();
        var s = app.Services;
        TaskSuggestion Suggest(string title, string status) => new(new TaskItem { Title = title, Status = status, Project = "Auditoría" }, "contexto-proyecto.md", "Controles");
        var chosen = new[] { Suggest("10.2.1: Registros habilitados", TaskState.Done), Suggest("10.4.1: Revisión diaria", TaskState.Pending), Suggest("10.5.1: Retención", TaskState.Pending) };

        Assert.Equal(3, TaskGrouping.Import(s.Tasks, chosen, "Requisito 10"));
        var parent = Assert.Single(s.Tasks.All(), t => t.ParentId is null);
        Assert.Equal("Requisito 10", parent.Title);
        Assert.Equal("Auditoría", parent.Project);
        Assert.Equal(TaskState.InProgress, parent.Status);              // hay pasos hechos y pasos pendientes
        Assert.Equal(3, s.Tasks.Children(parent.Id).Count);

        // Añadir más con el mismo nombre no crea otra tarea.
        TaskGrouping.Import(s.Tasks, [Suggest("10.6.1: Sincronización de hora", TaskState.Pending)], "requisito 10");
        Assert.Single(s.Tasks.All(), t => t.ParentId is null);
        Assert.Equal(4, s.Tasks.Children(parent.Id).Count);
    }
}
