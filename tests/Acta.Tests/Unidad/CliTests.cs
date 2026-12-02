using System.Text.Json;
using Acta.Core.Capture;
using Acta.Core.Cli;
using Acta.Core.Data;

namespace Acta.Tests.Unidad;

/// <summary>El comando local con el que Claude Code prepara o programa una reunión.</summary>
public class CliTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0);

    private static (int Code, string Output) Run(ExampleApp app, bool appRunning, params string[] args)
    {
        var writer = new StringWriter();
        var code = LocalCommand.Run(args, writer, app.Services, () => appRunning, openApp: null, now: Now);
        return (code, writer.ToString());
    }

    [Theory]
    [Trait(Categories.Trait, Categories.Unit)]
    [InlineData("2026-12-03 15:00", 3, 15, 0)]
    [InlineData("03/12/2026 9:05", 3, 9, 5)]
    [InlineData("15:30", 2, 15, 30)]
    [InlineData("mañana 9:30", 3, 9, 30)]
    [InlineData("viernes a las 10:00", 4, 10, 0)]
    public void Entiende_la_hora_de_inicio(string text, int day, int hour, int minute)
    {
        Assert.Equal(new DateTime(2026, 12, day, hour, minute, 0), LocalCommand.ParseStart(text, Now));
    }

    [Fact]
    [Trait(Categories.Trait, Categories.Unit)]
    public void Una_fecha_con_segundos_no_se_confunde_con_dia_y_mes()
    {
        // «2026-12-02 15:10:55» se llegó a leer como «12 de febrero a las 10:55».
        Assert.Equal(new DateTime(2026, 12, 2, 15, 10, 55), LocalCommand.ParseStart("2026-12-02 15:10:55", Now));
        Assert.Equal(new DateTime(2026, 12, 2, 15, 10, 0), LocalCommand.ParseStart("2026-12-02 a las 15:10", Now));
        Assert.Null(LocalCommand.ParseStart("2026-13-45 15:10:55", Now));
        Assert.Null(LocalCommand.ParseStart("cuando puedas", Now));
    }

    [Fact]
    [Trait(Categories.Trait, Categories.Unit)]
    public async Task Prepara_una_reunion_e_informa_lo_relacionado()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (_, incident) = app.ImportTasks();
        app.Env.Settings.Update(s => s.SetupCompleted = true);
        app.Services.Settings.Reload();

        var (code, output) = Run(app, appRunning: true, "reunion", "preparar", "--titulo", "Revisión del incidente con Ana",
            "--tipo", "incidente", "--tarea", "T-002", "--inicio", "2026-12-03 15:00");

        Assert.Equal(LocalCommand.ExitOk, code);
        var meeting = Assert.Single(app.Services.Meetings.All());
        Assert.Equal(MeetingStatus.Prepared, meeting.Status);
        Assert.Equal("comando", meeting.Origin);
        Assert.Equal(incident.Id, meeting.TaskId);
        Assert.Equal("Ana Morales", meeting.Client);   // heredado de la tarea
        Assert.Equal("INC-204", meeting.Incident);
        Assert.Null(meeting.AutoStartAt);
        Assert.Contains("PREPARADO", output);
        Assert.Contains("mañana a las 15:00", output);
        Assert.Contains("Pendientes relacionados", output);
        Assert.Contains("entregables/resumen-incidente-inc-204.md", output);
        Assert.Contains("No se pidió programar la grabación", output);
        Assert.Contains("Nada.", output);
    }

    [Fact]
    [Trait(Categories.Trait, Categories.Unit)]
    public void Si_no_hay_fuentes_elegidas_dice_que_falta_y_no_programa()
    {
        using var app = new ExampleApp();

        var (code, output) = Run(app, appRunning: false, "reunion", "preparar", "--titulo", "Diaria", "--tipo", "diaria", "--en-minutos", "30", "--grabar", "--json");

        Assert.Equal(LocalCommand.ExitIncomplete, code);
        using var json = JsonDocument.Parse(output);
        var root = json.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("preparada", root.GetProperty("reunion").GetProperty("estado").GetString());
        Assert.True(root.GetProperty("grabacion").GetProperty("solicitada").GetBoolean());
        Assert.False(root.GetProperty("grabacion").GetProperty("programada").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("grabacion").GetProperty("intento_inicio").ValueKind);
        var missing = root.GetProperty("falta").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Contains(missing, m => m.Contains("pantalla o ventana"));
        Assert.Contains(missing, m => m.Contains("configuración inicial"));
    }

    [Fact]
    [Trait(Categories.Trait, Categories.Machine)]
    public void Programa_la_grabacion_un_minuto_antes_y_avisa_si_la_app_esta_cerrada()
    {
        using var app = new ExampleApp();
        app.Env.Settings.Update(s =>
        {
            s.SetupCompleted = true;
            s.VideoSource = CaptureSources.ToSetting(CaptureSources.Monitors()[0]);
        });
        app.Services.Settings.Reload();

        var (code, output) = Run(app, appRunning: false, "reunion", "preparar", "--titulo", "Cliente Ana", "--cliente", "Ana Morales",
            "--inicio", "2026-12-03 15:00", "--grabar", "--json");

        using var json = JsonDocument.Parse(output);
        var root = json.RootElement;
        Assert.True(root.GetProperty("grabacion").GetProperty("programada").GetBoolean());
        Assert.Equal("2026-12-03T14:59:00", root.GetProperty("grabacion").GetProperty("intento_inicio").GetString());
        Assert.NotNull(root.GetProperty("grabacion").GetProperty("microfono").GetString());
        Assert.Contains(root.GetProperty("falta").EnumerateArray(), e => e.GetString()!.Contains("Acta no está abierta"));
        Assert.Equal(LocalCommand.ExitIncomplete, code);

        // Con la app abierta no falta nada.
        var (okCode, text) = Run(app, appRunning: true, "reunion", "programar", "--titulo", "Semanal", "--inicio", "2026-12-04 9:00");
        Assert.Equal(LocalCommand.ExitOk, okCode);
        Assert.Contains("Acta intentará iniciar la grabación", text);
        Assert.Contains("a las 08:59 (un minuto antes del inicio)", text);

        // Listar y cancelar.
        var id = app.Services.Meetings.All().First(m => m.Title == "Semanal").Id;
        Assert.Contains("graba desde 08:59", Run(app, true, "reunion", "listar").Output);
        Assert.Equal(LocalCommand.ExitOk, Run(app, true, "reunion", "cancelar", id.ToString()).Code);
        Assert.Equal(MeetingStatus.Prepared, app.Services.Meetings.Get(id)!.Status);
        Assert.Null(app.Services.Meetings.Get(id)!.AutoStartAt);
    }

    [Fact]
    [Trait(Categories.Trait, Categories.Unit)]
    public void Los_errores_de_uso_se_explican()
    {
        using var app = new ExampleApp();
        Assert.Equal(LocalCommand.ExitUsage, Run(app, true, "reunion", "preparar").Code);
        Assert.Contains("Falta --titulo", Run(app, true, "reunion", "preparar", "--tipo", "diaria").Output);
        Assert.Contains("No entiendo la fecha", Run(app, true, "reunion", "preparar", "--titulo", "X", "--inicio", "pronto").Output);
        Assert.Contains("No hay ninguna tarea", Run(app, true, "reunion", "preparar", "--titulo", "X", "--tarea", "T-999").Output);
        Assert.Contains("acta-cli reunion preparar", Run(app, true, "ayuda").Output);
        Assert.Empty(app.Services.Meetings.All());
    }
}
