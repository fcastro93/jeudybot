using Acta.Core.Data;
using Acta.Core.Tasks;

namespace Acta.Tests.Unidad;

[Trait(Categories.Trait, Categories.Unit)]
public class DictationTests
{
    // Miércoles 2 de diciembre de 2026.
    private static readonly DateOnly Today = new(2026, 12, 2);

    private static readonly List<TaskItem> Board =
    [
        new() { Id = 1, Key = "T-001", Title = "Informe trimestral para Ana Morales", Client = "Ana Morales", Project = "Portal de facturación", Status = TaskState.InProgress },
        new() { Id = 2, Key = "T-002", Title = "Corregir facturas duplicadas al importar lotes", Client = "Ana Morales", Incident = "INC-204", Status = TaskState.InProgress },
        new() { Id = 3, Title = "Renovar el certificado del portal", Project = "Portal de facturación" },
    ];

    [Theory]
    [InlineData("hoy", 2026, 12, 2)]
    [InlineData("mañana", 2026, 12, 3)]
    [InlineData("pasado mañana", 2026, 12, 4)]
    [InlineData("el viernes", 2026, 12, 4)]
    [InlineData("para el lunes", 2026, 12, 7)]
    [InlineData("el miércoles", 2026, 12, 9)] // hoy es miércoles: se entiende el siguiente
    [InlineData("el viernes de la próxima semana", 2026, 12, 11)]
    [InlineData("el 15 de diciembre", 2026, 12, 15)]
    [InlineData("el quince de diciembre", 2026, 12, 15)]
    [InlineData("el 5 de enero", 2027, 1, 5)]
    [InlineData("el 3/2/2027", 2027, 2, 3)]
    [InlineData("en tres días", 2026, 12, 5)]
    [InlineData("dentro de dos semanas", 2026, 12, 16)]
    [InlineData("la próxima semana", 2026, 12, 7)]
    [InlineData("a fin de mes", 2026, 12, 31)]
    public void Entiende_fechas_dichas(string text, int y, int m, int d)
    {
        var match = SpanishDates.Find("Entregar el reporte " + text, Today);
        Assert.NotNull(match);
        Assert.Equal(new DateOnly(y, m, d), match!.Date);
    }

    [Fact]
    public void Por_la_manana_no_es_una_fecha()
    {
        Assert.Null(SpanishDates.Find("Llamar al banco por la mañana", Today));
    }

    [Fact]
    public void Crea_la_tarea_del_ejemplo()
    {
        var draft = DictationParser.ParseWithRules("Crea una tarea para revisar el informe del cliente Ana el viernes", Board, null, Today);

        Assert.Equal("crear", draft.Action);
        Assert.Equal("Revisar el informe del cliente Ana", draft.Title);
        Assert.Equal("Ana Morales", draft.Client); // «Ana» coincide con un cliente que ya existe en el tablero
        Assert.Equal(new DateOnly(2026, 12, 4), draft.DueDate);
        Assert.Empty(draft.Questions);
        Assert.Contains("viernes 4 de diciembre", draft.Describe(Today, Board));
    }

    [Fact]
    public void Un_cliente_nuevo_se_toma_tal_como_se_dijo()
    {
        var draft = DictationParser.ParseWithRules("Añade una tarea: llamar al cliente Bruno Castillo mañana", Board, null, Today);
        Assert.Equal("Llamar al cliente Bruno Castillo", draft.Title);
        Assert.Equal("Bruno Castillo", draft.Client);
        Assert.Equal(new DateOnly(2026, 12, 3), draft.DueDate);
    }

    [Fact]
    public void Recuerdame_tambien_crea_una_tarea()
    {
        var draft = DictationParser.ParseWithRules("Recuérdame enviar la factura de noviembre el lunes", Board, null, Today);
        Assert.Equal("crear", draft.Action);
        Assert.Equal("Enviar la factura de noviembre", draft.Title);
        Assert.Equal(new DateOnly(2026, 12, 7), draft.DueDate);
    }

    [Fact]
    public void Crea_una_subtarea_de_la_tarea_abierta()
    {
        var draft = DictationParser.ParseWithRules("Crea una subtarea para validar las cifras del punto C", Board, Board[0], Today);
        Assert.Equal("crear", draft.Action);
        Assert.Equal(1, draft.ParentTaskId);
        Assert.Equal("Validar las cifras del punto C", draft.Title);
        Assert.Equal("Ana Morales", draft.Client); // hereda el contexto de la tarea principal
    }

    [Fact]
    public void Actualiza_una_tarea_existente_por_su_nombre()
    {
        var draft = DictationParser.ParseWithRules("Marca la tarea del informe trimestral como hecha", Board, null, Today);
        Assert.Equal("actualizar", draft.Action);
        Assert.Equal(1, draft.TargetTaskId);
        Assert.Equal(TaskState.Done, draft.Status);
        Assert.Empty(draft.Questions);
    }

    [Fact]
    public void Actualiza_la_tarea_abierta_y_anade_un_proximo_paso()
    {
        var draft = DictationParser.ParseWithRules("Pon esta tarea en curso y añade como próximo paso llamar a Marta", Board, Board[2], Today);
        Assert.Equal("actualizar", draft.Action);
        Assert.Equal(3, draft.TargetTaskId);
        Assert.Equal(TaskState.InProgress, draft.Status);
        Assert.Equal("Llamar a Marta", draft.NextSteps);
    }

    [Fact]
    public async Task Pregunta_solo_por_lo_imprescindible()
    {
        using var app = new ExampleApp();

        // Falta saber qué tarea: es lo único que se pregunta (no se pregunta por cliente ni fecha).
        var update = await app.Services.Dictation.ParseAsync("Marca la tarea como bloqueada", Board, null, Today);
        Assert.Equal("actualizar", update.Action);
        Assert.Equal(["¿Qué tarea quieres actualizar?"], update.Questions);

        // Con título basta para crear; cliente, proyecto y fecha son opcionales.
        var create = await app.Services.Dictation.ParseAsync("Crea una tarea para ordenar el archivo", Board, null, Today);
        Assert.Empty(create.Questions);
        Assert.Null(create.DueDate);
        Assert.Null(create.Client);
    }

    [Fact]
    public void Guarda_el_borrador_revisado_en_el_tablero()
    {
        using var app = new ExampleApp();
        var repo = app.Services.Tasks;
        var draft = DictationParser.ParseWithRules("Crea una tarea para revisar el informe del cliente Ana el viernes", [], null, Today);
        draft.Title = "Revisar el informe de Ana (editado)"; // el usuario edita antes de guardar
        var id = DictationParser.Apply(draft, repo);

        var saved = repo.Get(id)!;
        Assert.Equal("Revisar el informe de Ana (editado)", saved.Title);
        Assert.Equal("Ana", saved.Client);
        Assert.Equal(new DateOnly(2026, 12, 4), saved.DueDate);
        Assert.Equal(TaskState.Pending, saved.Status);

        var update = DictationParser.ParseWithRules("Marca esta tarea como hecha", repo.All(), saved, Today);
        DictationParser.Apply(update, repo);
        Assert.Equal(TaskState.Done, repo.Get(id)!.Status);
    }
}
