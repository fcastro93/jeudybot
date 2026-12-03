using System.Text;
using System.Text.RegularExpressions;

namespace Acta.Core.Formatting;

public enum MdKind { Paragraph, Heading, List, Table, Code, Quote, Rule }

/// <summary>Un trozo de texto con su formato.</summary>
public sealed record MdSpan(string Text, bool Bold = false, bool Italic = false, bool Code = false);

/// <summary>Un elemento de lista: su nivel de sangría, su número si la lista es numerada y si es una casilla.</summary>
public sealed record MdItem(IReadOnlyList<MdSpan> Spans, int Level, int? Number, bool? Checked);

public sealed class MdBlock
{
    public MdKind Kind { get; init; }
    public int Level { get; init; }                                         // títulos: 1 a 6
    public IReadOnlyList<MdSpan> Spans { get; init; } = [];                 // párrafo, título o cita
    public List<MdItem> Items { get; init; } = [];                          // lista
    public IReadOnlyList<IReadOnlyList<MdSpan>> Header { get; init; } = []; // tabla
    public List<IReadOnlyList<IReadOnlyList<MdSpan>>> Rows { get; init; } = [];
    public string Code { get; init; } = "";
}

/// <summary>
/// Lee el Markdown que escriben Claude y el modelo local (títulos, negritas, listas, tablas, código)
/// para mostrarlo con formato, copiarlo como texto limpio o leerlo en voz alta.
/// </summary>
public static partial class Markdown
{
    [GeneratedRegex(@"^\s{0,3}(#{1,6})\s+(.+?)\s*#*\s*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*([-*_])(?:\s*\1){2,}\s*$")]
    private static partial Regex RuleRegex();

    [GeneratedRegex(@"^(\s*)(?:([-*+•])|(\d{1,3})[.)])\s+(.*)$")]
    private static partial Regex ItemRegex();

    [GeneratedRegex(@"^\[([ xX])\]\s+(.*)$")]
    private static partial Regex CheckRegex();

    [GeneratedRegex(@"^\s*\|?\s*:?-{2,}:?\s*(?:\|\s*:?-{2,}:?\s*)*\|?\s*$")]
    private static partial Regex TableRuleRegex();

    [GeneratedRegex(@"^\s*(```|~~~)")]
    private static partial Regex FenceRegex();

    [GeneratedRegex(@"`([^`\n]+)`|\*\*(?=\S)(.+?)(?<=\S)\*\*|(?<!\w)__(?=\S)(.+?)(?<=\S)__(?!\w)|(?<![\w*])\*(?=[^\s*])([^*\n]+?)(?<=[^\s*])\*(?![\w*])|(?<![\w_])_(?=[^\s_])([^_\n]+?)(?<=[^\s_])_(?![\w_])|!?\[([^\]\n]+)\]\((?:[^)\s]+)\)|~~(?=\S)(.+?)(?<=\S)~~|<br\s*/?>", RegexOptions.Singleline)]
    private static partial Regex InlineRegex();

    [GeneratedRegex(@"\*\*|`|^\s{0,3}#{1,6}\s|^\s*(?:[-*+•]|\d{1,3}[.)])\s+\S|^\s*>\s|^\s*\|.*\|\s*$|^\s*(?:```|~~~)|(?<![\w_])_[^\s_][^_\n]*_(?![\w_])|\]\(", RegexOptions.Multiline)]
    private static partial Regex FormattingRegex();

    /// <summary>¿El texto trae formato que merezca dibujarse (y no un simple párrafo)?</summary>
    public static bool HasFormatting(string? text) => !string.IsNullOrEmpty(text) && FormattingRegex().IsMatch(text);

    // ---------- Bloques ----------

    public static List<MdBlock> Parse(string? markdown)
    {
        var blocks = new List<MdBlock>();
        var lines = (markdown ?? "").Replace("\r", "").Split('\n');
        var paragraph = new List<string>();
        void Flush()
        {
            if (paragraph.Count == 0) return;
            blocks.Add(new MdBlock { Kind = MdKind.Paragraph, Spans = Inline(string.Join("\n", paragraph)) });
            paragraph.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) { Flush(); continue; }

            if (FenceRegex().Match(line) is { Success: true } fence)
            {
                Flush();
                var code = new List<string>();
                for (i++; i < lines.Length && !lines[i].TrimStart().StartsWith(fence.Groups[1].Value, StringComparison.Ordinal); i++) code.Add(lines[i]);
                blocks.Add(new MdBlock { Kind = MdKind.Code, Code = string.Join("\n", code).TrimEnd() });
                continue;
            }
            if (HeadingRegex().Match(line) is { Success: true } heading)
            {
                Flush();
                blocks.Add(new MdBlock { Kind = MdKind.Heading, Level = heading.Groups[1].Length, Spans = Inline(heading.Groups[2].Value) });
                continue;
            }
            if (RuleRegex().IsMatch(line)) { Flush(); blocks.Add(new MdBlock { Kind = MdKind.Rule }); continue; }

            if (line.Contains('|') && i + 1 < lines.Length && lines[i + 1].Contains('-') && TableRuleRegex().IsMatch(lines[i + 1])
                && Cells(lines[i + 1]).Count == Cells(line).Count)
            {
                Flush();
                var table = new MdBlock { Kind = MdKind.Table, Header = Cells(line).Select(Inline).ToList() };
                for (i += 2; i < lines.Length && lines[i].Contains('|') && !string.IsNullOrWhiteSpace(lines[i]); i++)
                {
                    var cells = Cells(lines[i]).Select(Inline).ToList();
                    while (cells.Count < table.Header.Count) cells.Add([]);
                    table.Rows.Add(cells);
                }
                i--;
                blocks.Add(table);
                continue;
            }
            if (line.TrimStart().StartsWith('>'))
            {
                Flush();
                var quote = new List<string>();
                for (; i < lines.Length && lines[i].TrimStart().StartsWith('>'); i++) quote.Add(lines[i].TrimStart()[1..].Trim());
                i--;
                blocks.Add(new MdBlock { Kind = MdKind.Quote, Spans = Inline(string.Join("\n", quote)) });
                continue;
            }
            if (ItemRegex().Match(line) is { Success: true } item)
            {
                Flush();
                // Una lista sigue aunque haya una línea en blanco entre sus elementos.
                var list = blocks.Count > 0 && blocks[^1].Kind == MdKind.List && i > 0 && LastWasListGap(lines, i) ? blocks[^1] : null;
                if (list is null) blocks.Add(list = new MdBlock { Kind = MdKind.List });
                var baseIndent = list.Items.Count == 0 ? item.Groups[1].Length : -1;
                for (; i < lines.Length; i++)
                {
                    var m = ItemRegex().Match(lines[i]);
                    if (m.Success)
                    {
                        var text = m.Groups[4].Value;
                        bool? check = null;
                        if (CheckRegex().Match(text) is { Success: true } c) { check = c.Groups[1].Value != " "; text = c.Groups[2].Value; }
                        var indent = m.Groups[1].Value.Replace("\t", "    ").Length - Math.Max(baseIndent, 0);
                        list.Items.Add(new MdItem(Inline(text), Math.Clamp(indent / 2, 0, 3), m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : null, check));
                        continue;
                    }
                    // Una línea sangrada debajo de un elemento es su continuación.
                    if (!string.IsNullOrWhiteSpace(lines[i]) && char.IsWhiteSpace(lines[i][0]) && list.Items.Count > 0 && !lines[i].Contains('|'))
                    {
                        var last = list.Items[^1];
                        list.Items[^1] = last with { Spans = [.. last.Spans, new MdSpan(" "), .. Inline(lines[i].Trim())] };
                        continue;
                    }
                    break;
                }
                i--;
                continue;
            }
            paragraph.Add(line.Trim());
        }
        Flush();
        return blocks;
    }

    private static bool LastWasListGap(string[] lines, int i)
    {
        var j = i - 1;
        while (j >= 0 && string.IsNullOrWhiteSpace(lines[j])) j--;
        return j >= 0 && j < i - 1 && (ItemRegex().IsMatch(lines[j]) || (lines[j].Length > 0 && char.IsWhiteSpace(lines[j][0])));
    }

    private static List<string> Cells(string line)
    {
        var t = line.Trim();
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|') && !t.EndsWith(@"\|", StringComparison.Ordinal)) t = t[..^1];
        return Regex.Split(t, @"(?<!\\)\|").Select(c => c.Trim().Replace(@"\|", "|")).ToList();
    }

    // ---------- Formato dentro de una línea ----------

    public static List<MdSpan> Inline(string text) => Inline(text, false, false);

    private static List<MdSpan> Inline(string text, bool bold, bool italic)
    {
        var spans = new List<MdSpan>();
        void Plain(string s)
        {
            s = s.Replace("**", "").Replace(@"\*", "*").Replace(@"\_", "_");      // negritas a medio escribir o cortadas
            if (s.Length > 0) spans.Add(new MdSpan(s, bold, italic));
        }
        var at = 0;
        foreach (Match m in InlineRegex().Matches(text))
        {
            Plain(text[at..m.Index]);
            at = m.Index + m.Length;
            if (m.Groups[1].Success) spans.Add(new MdSpan(m.Groups[1].Value, bold, italic, Code: true));
            else if (m.Groups[2].Success) spans.AddRange(Inline(m.Groups[2].Value, true, italic));
            else if (m.Groups[3].Success) spans.AddRange(Inline(m.Groups[3].Value, true, italic));
            else if (m.Groups[4].Success) spans.AddRange(Inline(m.Groups[4].Value, bold, true));
            else if (m.Groups[5].Success) spans.AddRange(Inline(m.Groups[5].Value, bold, true));
            else if (m.Groups[6].Success) spans.AddRange(Inline(m.Groups[6].Value, bold, italic));
            else if (m.Groups[7].Success) spans.AddRange(Inline(m.Groups[7].Value, bold, italic));
            else spans.Add(new MdSpan("\n", bold, italic));
        }
        Plain(text[at..]);
        return spans;
    }

    public static string Text(IEnumerable<MdSpan> spans) => string.Concat(spans.Select(s => s.Text));

    // ---------- Texto limpio (para copiar y pegar en un correo o un chat) ----------

    public static string ToPlain(string? markdown)
    {
        var sb = new StringBuilder();
        foreach (var b in Parse(markdown))
        {
            switch (b.Kind)
            {
                case MdKind.Heading or MdKind.Paragraph or MdKind.Quote: sb.AppendLine(Text(b.Spans)); break;
                case MdKind.Code: sb.AppendLine(b.Code); break;
                case MdKind.Rule: sb.AppendLine("———"); break;
                case MdKind.List:
                    foreach (var item in b.Items)
                        sb.Append(new string(' ', item.Level * 3))
                          .Append(item.Checked switch { true => "[x] ", false => "[ ] ", _ => item.Number is { } n ? $"{n}. " : "• " })
                          .AppendLine(Text(item.Spans));
                    break;
                case MdKind.Table:
                    sb.AppendLine(string.Join(" | ", b.Header.Select(Text)));
                    foreach (var row in b.Rows) sb.AppendLine(string.Join(" | ", row.Select(Text)));
                    break;
            }
            sb.AppendLine();
        }
        return sb.ToString().Replace("\r", "").Trim();
    }

    /// <summary>El principio de un texto, cortado entre párrafos para no partir una tabla o una lista por la mitad.</summary>
    public static string Head(string markdown, int max)
    {
        var text = markdown.Replace("\r", "").Trim();
        if (text.Length <= max) return text;
        var cut = text.LastIndexOf("\n\n", max, StringComparison.Ordinal);
        if (cut < max / 3) cut = text.LastIndexOf('\n', max);
        if (cut < max / 3)
        {
            cut = text.LastIndexOf(' ', max);
            return text[..(cut > max / 2 ? cut : max)].TrimEnd(',', ';', ':', ' ') + "…";
        }
        return text[..cut].TrimEnd();
    }

    // ---------- Texto para leer en voz alta ----------

    private static readonly string[] Ordinals = ["Primero", "Segundo", "Tercero", "Cuarto", "Quinto", "Sexto", "Séptimo", "Octavo", "Noveno", "Décimo"];

    /// <summary>
    /// El texto como lo diría una persona: sin símbolos de formato, las listas numeradas con «primero, segundo…»,
    /// cada fila de una tabla con el nombre de sus columnas, y los números de control «10.2.1» como
    /// «10 punto 2 punto 1» (una voz sintética los lee como fechas).
    /// </summary>
    public static string ToSpeech(string? markdown)
    {
        var sb = new StringBuilder();
        void Say(string sentence)
        {
            sentence = Regex.Replace(sentence, @"\s+", " ").Trim().TrimEnd(':', ';', ',', '—', '-', ' ');
            if (sentence.Length == 0) return;
            sb.Append(sentence);
            sb.Append(".!?…".Contains(sentence[^1]) ? " " : ". ");
        }

        foreach (var b in Parse(markdown))
        {
            switch (b.Kind)
            {
                case MdKind.Heading or MdKind.Paragraph or MdKind.Quote:
                    // Un salto de línea a mitad de frase (texto sacado de un PDF) no es una pausa.
                    var lines = Text(b.Spans).Split('\n');
                    var open = "";
                    for (var l = 0; l < lines.Length; l++)
                    {
                        open = (open + " " + lines[l]).Trim();
                        var runsOn = l + 1 < lines.Length && open.Length > 0 && !".!?…:;".Contains(open[^1]) && lines[l + 1].TrimStart() is { Length: > 0 } next && char.IsLower(next[0]);
                        if (runsOn) continue;
                        Say(open);
                        open = "";
                    }
                    break;
                case MdKind.Code: Say("Aquí hay un bloque de código que no leo"); break;
                case MdKind.List:
                    var numbered = b.Items.Count(x => x is { Level: 0, Number: not null });
                    var position = 0;
                    foreach (var item in b.Items)
                    {
                        var text = Text(item.Spans);
                        if (item is { Level: 0, Number: not null } && numbered > 1)
                        {
                            Say((position < Ordinals.Length ? Ordinals[position] : $"Número {position + 1}") + ": " + text);
                            position++;
                        }
                        else Say(item.Checked switch { true => "Hecho: ", false => "Pendiente: ", _ => "" } + text);
                    }
                    break;
                case MdKind.Table:
                    var headers = b.Header.Select(Text).ToList();
                    Say($"Tabla de {b.Rows.Count} {(b.Rows.Count == 1 ? "fila" : "filas")}");
                    foreach (var row in b.Rows)
                    {
                        var cells = row.Select(Text).ToList();
                        if (cells.Count == 0) continue;
                        Say(cells[0]);
                        for (var c = 1; c < cells.Count; c++)
                            if (cells[c].Trim().Length > 0)
                                Say((c < headers.Count && headers[c].Trim().Length > 0 ? headers[c] + ": " : "") + cells[c]);
                    }
                    break;
            }
        }
        return SpeechText.Clean(sb.ToString());
    }
}

/// <summary>Ajustes para que una voz sintética lea bien lo que en pantalla se entiende de un vistazo.</summary>
public static partial class SpeechText
{
    [GeneratedRegex(@"\[\d+\]|https?://\S+")]
    private static partial Regex NoiseRegex();

    // Rutas de archivo: en voz alta basta el nombre del archivo.
    [GeneratedRegex(@"(?<![\w/\\])(?:[A-Za-z]:)?(?:[\\/][\w.\-~@+]+){2,}")]
    private static partial Regex PathRegex();

    // «10.2.1», «10.4.2.1.a», «v0.1.5», «192.168.1.10»
    [GeneratedRegex(@"(?<![\w.,])(v)?(\d+(?:\.(?:\d+|[A-Za-z](?![\w])))+)(?!\w)")]
    private static partial Regex DottedRegex();

    [GeneratedRegex(@"[*_`#>|~]+|^\s*[-•]\s+", RegexOptions.Multiline)]
    private static partial Regex MarksRegex();

    public static string Clean(string text)
    {
        var t = NoiseRegex().Replace(text, " ");
        t = PathRegex().Replace(t, m => " " + m.Value[(m.Value.LastIndexOfAny(['\\', '/']) + 1)..]);
        t = t.Replace("→", ", ").Replace("->", ", ").Replace("=>", ", ").Replace("✅", " sí ").Replace("✔", " sí ").Replace("☑", " sí ")
             .Replace("❌", " no ").Replace("✗", " no ").Replace("⚠️", " atención: ").Replace("⚠", " atención: ");
        t = MarksRegex().Replace(t, " ");
        t = DottedRegex().Replace(t, m => (m.Groups[1].Success ? "versión " : "") + Dotted(m.Groups[2].Value));
        t = Regex.Replace(t, @"\s+", " ");
        t = Regex.Replace(t, @"\s+([.,;:!?])", "$1");
        t = Regex.Replace(t, @"([.!?…:;,])\.(?=\s|$)", "$1");
        return t.Trim();
    }

    /// <summary>«10.2.1» → «10 punto 2 punto 1». Se dejan como están los miles («1.500») y las fechas («02.12.2026»).</summary>
    private static string Dotted(string value)
    {
        var parts = value.Split('.');
        if (parts.All(p => char.IsDigit(p[0])))
        {
            if (parts[0].Length <= 3 && parts.Skip(1).All(p => p.Length == 3)) return value;
            if (parts.Length == 3 && parts[2].Length == 4 && int.Parse(parts[0]) is >= 1 and <= 31 && int.Parse(parts[1]) is >= 1 and <= 12) return value;
        }
        return string.Join(" punto ", parts);
    }

    /// <summary>Parte un texto largo en trozos que la voz puede preparar uno a uno, sin cortar frases.</summary>
    public static List<string> Parts(string text, int max = 1200)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        foreach (var sentence in Regex.Split(text, @"(?<=[.!?…])\s+"))
        {
            var s = sentence.Trim();
            if (s.Length == 0) continue;
            if (sb.Length > 0 && sb.Length + s.Length + 1 > max) { parts.Add(sb.ToString()); sb.Clear(); }
            while (s.Length > max)
            {
                var cut = s.LastIndexOf(' ', max);
                if (cut < max / 2) cut = max;
                parts.Add(s[..cut]);
                s = s[cut..].Trim();
            }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(s);
        }
        if (sb.Length > 0) parts.Add(sb.ToString());
        return parts;
    }
}
