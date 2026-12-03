using System.Text.RegularExpressions;
using Acta.Core.Indexing;

namespace Acta.Core.Tasks;

/// <summary>Una posible tarea encontrada en el contexto del proyecto o en la bitácora.</summary>
public sealed record TaskCandidate(string Title, bool Done, string? Key, string? Section);

/// <summary>
/// Busca tareas escritas en Markdown aunque la entrada no traiga metadatos: casillas «- [ ]»,
/// listas bajo apartados como «Pendientes» o «Próximos pasos», y tablas con una columna de estado.
/// Solo propone: el usuario revisa la lista antes de pasar nada al tablero.
/// </summary>
public static partial class JournalTaskFinder
{
    private const int MaxPerFile = 300;

    [GeneratedRegex(@"^(#{1,6})\s+(.*?)\s*#*\s*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^(\s*)(?:[-*+]|\d{1,3}[.)])\s+\[([ xX])\]\s+(.+)$")]
    private static partial Regex CheckboxRegex();

    [GeneratedRegex(@"^(\s*)(?:[-*+]|\d{1,3}[.)])\s+(.+)$")]
    private static partial Regex ListItemRegex();

    [GeneratedRegex(@"\b(pendientes?|tareas?|por hacer|to ?do|todos|backlog|proximos pasos|siguientes pasos|proximas acciones|acciones|falta|faltan|faltantes|en curso|en progreso)\b")]
    private static partial Regex TaskSectionRegex();

    [GeneratedRegex(@"\b(hech[oa]s?|completad[oa]s?|cerrad[oa]s?|terminad[oa]s?|realizad[oa]s?|resuelt[oa]s?|finalizad[oa]s?|listo|listos|done)\b")]
    private static partial Regex DoneWordRegex();

    [GeneratedRegex(@"^(estado|status|situacion|avance|progreso)$")]
    private static partial Regex StatusColumnRegex();

    [GeneratedRegex(@"^(tarea|tareas|pendiente|pendientes|descripcion|detalle|actividad|accion|que falta|titulo|nombre|asunto|entregable|evidencia)\b")]
    private static partial Regex TitleColumnRegex();

    [GeneratedRegex(@"^(id|n|no|num|numero|clave|codigo|ref|#|control|controles|requisito|requerimiento|item|seccion)\b")]
    private static partial Regex IdColumnRegex();

    [GeneratedRegex(@"^([A-Z][A-Z0-9]{0,7}-\d{1,6})\b\s*[:.)\-–—]*\s*")]
    private static partial Regex KeyRegex();

    public static List<TaskCandidate> Find(string markdown)
    {
        var result = new List<TaskCandidate>();
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var headings = new string?[7];
        var inFence = false;
        var start = 0;
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            var end = Array.FindIndex(lines, 1, l => l.Trim() is "---" or "...");
            if (end > 0) start = end + 1;
        }

        for (var i = start; i < lines.Length && result.Count < MaxPerFile; i++)
        {
            var line = lines[i];
            if (line.TrimStart().StartsWith("```")) { inFence = !inFence; continue; }
            if (inFence || string.IsNullOrWhiteSpace(line)) continue;

            var h = HeadingRegex().Match(line);
            if (h.Success)
            {
                var level = h.Groups[1].Length;
                headings[level] = h.Groups[2].Value.Trim();
                for (var l = level + 1; l < headings.Length; l++) headings[l] = null;
                continue;
            }

            var (isTaskSection, sectionDone, section) = SectionState(headings);

            // Tablas: se leen completas de una vez.
            if (IsTableRow(line) && i + 1 < lines.Length && IsTableSeparator(lines[i + 1]))
            {
                var rows = new List<string[]>();
                var header = Cells(line);
                var j = i + 2;
                for (; j < lines.Length && IsTableRow(lines[j]); j++) rows.Add(Cells(lines[j]));
                AddTable(result, header, rows, isTaskSection, sectionDone, section);
                i = j - 1;
                continue;
            }

            var box = CheckboxRegex().Match(line);
            if (box.Success)
            {
                Add(result, box.Groups[3].Value, box.Groups[2].Value != " " || sectionDone, section);
                continue;
            }

            if (!isTaskSection) continue;
            var item = ListItemRegex().Match(line);
            // Solo el primer nivel de la lista: lo sangrado suele ser detalle de la tarea de arriba.
            if (item.Success && item.Groups[1].Value.Replace("\t", "    ").Length < 2)
                Add(result, item.Groups[2].Value, sectionDone, section);
        }
        return result;
    }

    /// <summary>El apartado más cercano que hable de tareas o pendientes decide; uno de «hechas» las marca terminadas.</summary>
    private static (bool IsTaskSection, bool Done, string? Section) SectionState(string?[] headings)
    {
        for (var level = headings.Length - 1; level >= 1; level--)
        {
            if (headings[level] is not { } heading) continue;
            var n = SpanishText.Normalize(heading);
            var done = DoneWordRegex().IsMatch(n);
            if (TaskSectionRegex().IsMatch(n) || done) return (true, done && !Regex.IsMatch(n, @"\b(no|sin|por)\s+\w*\s*(hech|complet|cerr|termin|realiz|resuel|finaliz)"), heading);
        }
        var nearest = headings.LastOrDefault(x => x is not null);
        return (false, false, nearest);
    }

    private static bool IsTableRow(string line)
    {
        var t = line.Trim();
        return t.StartsWith('|') && t.Count(c => c == '|') >= 2;
    }

    private static bool IsTableSeparator(string line) => Regex.IsMatch(line.Trim(), @"^\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?$");

    private static string[] Cells(string line) => line.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();

    private static void AddTable(List<TaskCandidate> result, string[] header, List<string[]> rows, bool isTaskSection, bool sectionDone, string? section)
    {
        var names = header.Select(SpanishText.Normalize).ToArray();
        var statusColumn = Array.FindIndex(names, n => StatusColumnRegex().IsMatch(n));
        // Una tabla cuenta como lista de tareas si está en un apartado de tareas o si lleva una columna de estado.
        if (!isTaskSection && statusColumn < 0) return;

        // La columna del título es la que se llama «Descripción», «Tarea»…; si ninguna se llama así, la de textos más largos.
        double AverageLength(int column) => rows.Count == 0 ? 0 : rows.Average(r => column < r.Length ? Clean(r[column]).Count(char.IsLetter) : 0);
        // Una columna de rutas de archivo («Entregable» con «Carpeta\Control\informe.docx») es mal título: se prefiere una de texto.
        double PathShare(int column) => rows.Count == 0 ? 0 : rows.Count(r => column < r.Length && IsPath(r[column])) / (double)rows.Count;
        var columns = Enumerable.Range(0, names.Length).ToList();
        var named = columns.Where(c => TitleColumnRegex().IsMatch(names[c])).ToList();
        var titleColumn = named.Where(c => PathShare(c) < 0.5).DefaultIfEmpty(-1).First();
        if (titleColumn < 0)
        {
            var text = columns.Where(c => c != statusColumn && !IdColumnRegex().IsMatch(names[c]) && PathShare(c) < 0.5 && AverageLength(c) >= 8)
                .OrderByDescending(AverageLength).ToList();
            titleColumn = text.Count > 0 ? text[0]
                : named.Count > 0 ? named[0]
                : columns.Where(c => c != statusColumn).OrderByDescending(AverageLength).FirstOrDefault(0);
        }
        // La del identificador («Control», «ID»…) se antepone al título: «10.4.1: Revisión diaria de alertas».
        var idColumn = Array.FindIndex(names, n => IdColumnRegex().IsMatch(n));
        if (idColumn == titleColumn) idColumn = -1;
        if (idColumn < 0 && titleColumn > 0 && statusColumn != 0 && rows.Count > 0 && rows.Average(r => r.Length > 0 ? Clean(r[0]).Length : 0) <= 16) idColumn = 0;

        foreach (var row in rows)
        {
            if (titleColumn >= row.Length) continue;
            var title = row[titleColumn];
            // Si lo único que hay es la ruta del archivo, basta su nombre.
            if (IsPath(title)) title = Clean(title).TrimEnd('\\', '/').Split('\\', '/')[^1];
            var id =idColumn >= 0 && idColumn < row.Length && idColumn != titleColumn ? Clean(row[idColumn]) : "";
            if (id.Length is > 0 and <= 24 && !Clean(title).StartsWith(id, StringComparison.OrdinalIgnoreCase)) title = $"{id}: {title}";
            var done = sectionDone;
            if (statusColumn >= 0 && statusColumn < row.Length)
            {
                var status = SpanishText.Normalize(row[statusColumn]);
                done = (DoneWordRegex().IsMatch(status) || Regex.IsMatch(status, @"\b(ok|cumple|cumplido|cumplida|aprobad[oa]|entregad[oa])\b") || row[statusColumn].Contains('✅') || row[statusColumn].Contains('✔'))
                       && !Regex.IsMatch(status, @"\b(no|sin|parcial|pendiente)\b");
            }
            Add(result, title, done, section);
        }
    }

    /// <summary>¿La celda es la ruta o el nombre de un archivo y no una descripción?</summary>
    private static bool IsPath(string cell)
    {
        var c = Clean(cell);
        if (c.Length == 0 || c.Contains("://")) return false;
        var hasExtension = Regex.IsMatch(c, @"\.[A-Za-z][A-Za-z0-9]{1,4}$");
        var separators = Regex.Matches(c, @"(?<=\S)[\\/](?=\S)").Count;
        if (separators > 0) return hasExtension || separators >= 2;       // «Carpeta\Sub\archivo.docx», «a/b/c»; no «altas/bajas» ni «N/A»
        return hasExtension && Regex.IsMatch(c, @"^[\w\-. ()]+\.(docx?|xlsx?|pptx?|pdf|md|txt|csv|png|jpe?g|zip|json|ya?ml)$", RegexOptions.IgnoreCase);
    }

    /// <summary>El identificador con el que empieza un título («10.4.1: Revisión diaria» → «10.4.1»), si lleva alguno.</summary>
    public static string? LeadingId(string title)
    {
        var m = Regex.Match(title.TrimStart(), @"^([^\s:]{1,24}(?: / [^\s:]{1,24})?):\s");
        return m.Success && m.Groups[1].Value.Any(char.IsDigit) ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static void Add(List<TaskCandidate> result, string raw, bool done, string? section)
    {
        var title = Clean(raw);
        string? key = null;
        var k = KeyRegex().Match(title);
        if (k.Success && title.Length - k.Length >= 4) { key = k.Groups[1].Value; title = title[k.Length..].Trim(); }
        if (title.Length < 4 || !title.Any(char.IsLetter)) return;
        title = char.ToUpper(title[0]) + title[1..];
        var norm = SpanishText.Normalize(title);
        var existing = result.FindIndex(c => SpanishText.Normalize(c.Title) == norm);
        var candidate = new TaskCandidate(SpanishText.Truncate(title, 140), done, key, section);
        // Si la misma tarea aparece dos veces en el archivo, vale el estado de la última mención.
        if (existing >= 0) result[existing] = candidate; else result.Add(candidate);
    }

    /// <summary>Quita el formato de Markdown y deja el texto de la tarea.</summary>
    private static string Clean(string s)
    {
        s = Regex.Replace(s, @"!?\[([^\]]*)\]\([^)]*\)", "$1");       // enlaces e imágenes
        s = Regex.Replace(s, @"<[^>]+>", " ");                        // etiquetas HTML sueltas (<br>)
        s = Regex.Replace(s, @"(\*\*|__|~~|`)", "");
        s = Regex.Replace(s, @"(?<!\w)[*_](?=\S)|(?<=\S)[*_](?!\w)", "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.TrimEnd('.', ';', ',', ':').Trim();
    }
}
