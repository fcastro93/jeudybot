using Acta.Core.Data;
using Acta.Core.Meetings;
using Acta.Core.Voice;

namespace Acta.Tests.Unidad;

/// <summary>La transcripción se reagrupa por oraciones aunque Whisper corte los segmentos a mitad de frase.</summary>
[Trait(Categories.Trait, Categories.Unit)]
public class TranscriptTests
{
    // Tal como salió de Whisper en una grabación real del guion ficticio (cortes por tiempo, no por frase).
    private static readonly SpokenSegment[] Raw =
    [
        new(0, 6, "Buenos días a todos, gracias por conectarse. Hoy revisamos el informe trimestral y el"),
        new(6, 12, "incidente de las facturas duplicadas. Empecemos por el punto A. La conciliación de facturas"),
        new(12, 20, "ya se genera de forma automática desde el Portal. Sobre el punto B, el calendario de"),
        new(20, 25, "migración, acordamos mover la fecha de corte al 15 de diciembre para no chocar con el"),
        new(25, 27, "cierre contable."),
        new(30, 35, "Ahora les comparto pantalla. Como pueden ver, aquí aparece el error de facturas"),
        new(35, 44, "duplicadas al importar el lote de noviembre. Decidimos bloquear la importación manual"),
        new(44, 52, "hasta que el arreglo esté desplegado. Marta se encarga de enviar el reporte de facturas"),
        new(52, 60, "afectadas el viernes. Queda pendiente confirmar con el banco el formato del archivo de conciliación."),
        new(66, 72, "El error de suma fue de 4.300 dólares, según el Sr. Rojas. ¿Lo revisamos la próxima semana?"),
    ];

    [Fact]
    public void Cada_segmento_queda_como_una_oracion_completa_con_su_minuto()
    {
        var aligned = SentenceAligner.Align(Raw);
        foreach (var s in aligned) TestContext.Current.TestOutputHelper?.WriteLine($"[{s.Start:00.0}–{s.End:00.0}] {s.Text}");

        Assert.Contains(aligned, s => s.Text == "Hoy revisamos el informe trimestral y el incidente de las facturas duplicadas.");
        var agreement = Assert.Single(aligned, s => s.Text.Contains("acordamos"));
        Assert.Equal("Sobre el punto B, el calendario de migración, acordamos mover la fecha de corte al 15 de diciembre para no chocar con el cierre contable.", agreement.Text);
        Assert.InRange(agreement.Start, 15, 19);
        Assert.InRange(agreement.End, 26, 27.1);

        var task = Assert.Single(aligned, s => s.Text.StartsWith("Marta"));
        Assert.Equal("Marta se encarga de enviar el reporte de facturas afectadas el viernes.", task.Text);
        Assert.InRange(task.Start, 46, 50);

        // No se parten las cifras ni las abreviaturas, y no se pierde ni se repite texto.
        Assert.Contains(aligned, s => s.Text == "El error de suma fue de 4.300 dólares, según el Sr. Rojas.");
        Assert.Contains(aligned, s => s.Text == "¿Lo revisamos la próxima semana?");
        Assert.Equal(string.Join(" ", Raw.Select(r => r.Text)), string.Join(" ", aligned.Select(a => a.Text)));
        Assert.All(aligned.Zip(aligned.Skip(1)), pair => Assert.True(pair.First.End <= pair.Second.Start + 0.001));
    }

    [Fact]
    public void Un_tramo_sin_puntuacion_no_crece_sin_limite()
    {
        var raw = Enumerable.Range(0, 20).Select(i => new SpokenSegment(i * 6, i * 6 + 6, "seguimos hablando sin hacer ninguna pausa ni terminar la frase")).ToList();
        var aligned = SentenceAligner.Align(raw);
        Assert.True(aligned.Count >= 4);
        Assert.All(aligned, s => Assert.True(s.End - s.Start <= 30));
    }

    [Fact]
    public void El_resumen_por_reglas_encuentra_responsable_y_plazo_aunque_la_frase_venga_partida()
    {
        var segments = SentenceAligner.Align(Raw).Select((s, i) => new TranscriptSegment(i + 1, 1, s.Start, s.End, s.Text)).ToList();
        var summary = MeetingAnalyzer.AnalyzeWithRules(segments, new DateOnly(2026, 11, 25)); // miércoles

        Assert.Contains(summary.Agreements, a => a.Text.Contains("15 de diciembre"));
        Assert.Contains(summary.Decisions, d => d.Text.Contains("importación manual"));
        Assert.Contains(summary.Pending, p => p.Text.Contains("banco"));
        var task = Assert.Single(summary.Tasks);
        Assert.Equal("Marta", task.Owner);
        Assert.Equal("2026-11-27", task.Due);
        Assert.Equal("Enviar el reporte de facturas afectadas", task.Title);
    }
}
