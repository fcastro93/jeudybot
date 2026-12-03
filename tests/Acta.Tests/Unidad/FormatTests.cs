using Acta.Core.Formatting;
using Acta.Core.Voice;

namespace Acta.Tests.Unidad;

/// <summary>El formato de las respuestas: se dibuja (negritas, listas, tablas) y se lee en voz alta como lo diría una persona.</summary>
[Trait(Categories.Trait, Categories.Unit)]
public class FormatTests
{
    // Lo que devolvió el modelo local al resumir una respuesta de Claude Code (datos ficticios con la misma forma).
    private const string Summary = """
        Lo último que respondió Claude (03/12/2026 13:04) [1]:

        Hay que cerrar las pruebas pendientes y actualizar el estatus de varios puntos.

        Puntos concretos:

        1. **10.1.2.a y 10.1.2.b:** Falta evidencia de aceptación formal de roles.
        2. **10.2.1:** Se requiere evidencia de cobertura del registro centralizado.
        3. **10.2.1.1:** Falta evidencia de registros de acceso a datos.
        4. **10.4.2.1.a:** El análisis de riesgo debe ser finalizado y aprobado.

        Es un resumen: pulsa la fuente para ver o escuchar la respuesta completa.
        """;

    [Fact]
    public void Los_numeros_de_control_no_se_leen_como_fechas()
    {
        var speech = SpeechService.CleanForSpeech(Summary);
        TestContext.Current.TestOutputHelper?.WriteLine(speech);
        Assert.Contains("Primero: 10 punto 1 punto 2 punto a y 10 punto 1 punto 2 punto b: Falta evidencia", speech);
        Assert.Contains("Segundo: 10 punto 2 punto 1: Se requiere", speech);
        Assert.Contains("Tercero: 10 punto 2 punto 1 punto 1: Falta", speech);
        Assert.Contains("Cuarto: 10 punto 4 punto 2 punto 1 punto a: El análisis", speech);
        Assert.Contains("(03/12/2026 13:04)", speech);                     // las fechas de verdad se dejan como están
        foreach (var mark in new[] { "**", "[1]", "10.2", "1. ", "#", "|" }) Assert.DoesNotContain(mark, speech);
    }

    [Theory]
    [InlineData("El control 10.3.3 ya está terminado.", "El control 10 punto 3 punto 3 ya está terminado.")]
    [InlineData("Revisa el requisito 10.6.", "Revisa el requisito 10 punto 6.")]
    [InlineData("Costó 1.500 colones el 02.12.2026.", "Costó 1.500 colones el 02.12.2026.")]
    [InlineData("Publicada la v0.1.5 hoy", "Publicada la versión 0 punto 1 punto 5 hoy.")]
    [InlineData("Quedó en `C:\\Datos\\proyecto\\.bitacora\\2026-12-02_analisis-pendientes.md` [2]", "Quedó en 2026-12-02 analisis-pendientes.md.")]
    [InlineData("Lee https://ejemplo.test/a/b y el archivo informe10.md del 03/12/2026", "Lee y el archivo informe10.md del 03/12/2026.")]
    [InlineData("- [x] Recoger evidencia\n- [ ] Enviar al auditor", "Hecho: Recoger evidencia. Pendiente: Enviar al auditor.")]
    [InlineData("El texto sigue\nen la línea de abajo. Y termina.", "El texto sigue en la línea de abajo. Y termina.")]
    public void El_texto_se_prepara_para_la_voz(string text, string expected) =>
        Assert.Equal(expected, SpeechService.CleanForSpeech(text));

    [Fact]
    public void Una_tabla_se_lee_fila_a_fila_con_el_nombre_de_cada_columna()
    {
        var table = """
            ## Pendientes

            | Control | Estado | Qué falta |
            |---------|:------:|-----------|
            | **10.2.1** | En proceso | Evidencia de cobertura |
            | 10.3.4 | Pendiente | |
            """;
        var blocks = Markdown.Parse(table);
        Assert.Equal([MdKind.Heading, MdKind.Table], blocks.Select(b => b.Kind));
        var t = blocks[1];
        Assert.Equal(["Control", "Estado", "Qué falta"], t.Header.Select(Markdown.Text));
        Assert.Equal(2, t.Rows.Count);
        Assert.True(t.Rows[0][0][0].Bold);
        Assert.Equal("Evidencia de cobertura", Markdown.Text(t.Rows[0][2]));

        Assert.Equal("Pendientes. Tabla de 2 filas. 10 punto 2 punto 1. Estado: En proceso. Qué falta: Evidencia de cobertura. 10 punto 3 punto 4. Estado: Pendiente.",
            SpeechService.CleanForSpeech(table));
        Assert.Equal("Pendientes\n\nControl | Estado | Qué falta\n10.2.1 | En proceso | Evidencia de cobertura\n10.3.4 | Pendiente |", Markdown.ToPlain(table));
    }

    [Fact]
    public void Se_reconocen_negritas_listas_con_sublistas_y_codigo()
    {
        var blocks = Markdown.Parse("""
            Texto con **negrita**, *cursiva*, `codigo_tal_cual` y el archivo 2026-12-02_notas_finales.md.

            1. Primer paso
               - detalle del paso
            2. Segundo paso

            3. Tercero, tras una línea en blanco

            ```
            dotnet test
            ```
            > Una cita
            """);
        Assert.Equal([MdKind.Paragraph, MdKind.List, MdKind.Code, MdKind.Quote], blocks.Select(b => b.Kind));
        var spans = blocks[0].Spans;
        Assert.Contains(spans, s => s is { Text: "negrita", Bold: true });
        Assert.Contains(spans, s => s is { Text: "cursiva", Italic: true });
        Assert.Contains(spans, s => s is { Text: "codigo_tal_cual", Code: true });
        Assert.Contains(spans, s => s.Text.Contains("2026-12-02_notas_finales.md") && !s.Italic);      // los guiones bajos de un nombre no son cursiva
        Assert.Equal([(0, (int?)1), (1, null), (0, 2), (0, 3)], blocks[1].Items.Select(i => (i.Level, i.Number)));
        Assert.Equal("dotnet test", blocks[2].Code);

        Assert.False(Markdown.HasFormatting("Una frase normal, con comas y un archivo notas_finales.md (sin formato)."));
        Assert.True(Markdown.HasFormatting("Falta **esto**"));
        Assert.True(Markdown.HasFormatting("Dos puntos:\n- uno\n- dos"));
        // Una negrita a medio escribir (el modelo sigue escribiendo) no deja asteriscos sueltos.
        Assert.Equal("Falta esto", Markdown.Text(Markdown.Inline("Falta **esto")));
    }

    [Fact]
    public void Un_texto_largo_se_lee_entero_por_partes()
    {
        var text = string.Join(" ", Enumerable.Range(1, 120).Select(i => $"Esta es la frase número {i} de una respuesta larga."));
        var parts = SpeechText.Parts(SpeechService.CleanForSpeech(text));
        Assert.True(parts.Count > 3);
        Assert.All(parts, p => Assert.InRange(p.Length, 1, 1200));
        Assert.All(parts, p => Assert.EndsWith(".", p));
        Assert.Equal(SpeechService.CleanForSpeech(text), string.Join(" ", parts));

        var head = Markdown.Head("Primer párrafo.\n\n| a | b |\n|---|---|\n| 1 | 2 |\n| 3 | 4 |\n\nÚltimo párrafo, que ya no cabe.", 60);
        Assert.Equal("Primer párrafo.\n\n| a | b |\n|---|---|\n| 1 | 2 |\n| 3 | 4 |", head);
    }
}
