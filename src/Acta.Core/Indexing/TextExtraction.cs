using System.Text;
using System.Text.RegularExpressions;
using Acta.Core.Data;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Acta.Core.Indexing;

public sealed record ExtractedDocument(FileMeta Meta, List<Chunk> Chunks, string? Warning = null);

/// <summary>
/// Extrae texto con su ubicación (sección, líneas o página) de Markdown, texto plano y PDF con texto.
/// Los archivos se abren solo para lectura y compartidos, sin bloquear a quien los esté editando.
/// </summary>
public static partial class TextExtraction
{
    public static readonly string[] SupportedExtensions = [".md", ".markdown", ".txt", ".pdf"];
    private const int MaxChunk = 1200;

    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static ExtractedDocument Extract(string fullPath)
    {
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => ExtractPdf(fullPath),
            ".txt" => ExtractPlain(ReadShared(fullPath)),
            _ => ExtractMarkdown(ReadShared(fullPath)),
        };
    }

    public static string ReadShared(string fullPath)
    {
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    // ---------- Markdown ----------

    [GeneratedRegex(@"^(#{1,6})\s+(.*?)\s*#*\s*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*\**\s*([\p{L}_ \-]{2,40}?)\s*\**\s*[:=]\s*\**\s*(.+?)\s*\**\s*$")]
    private static partial Regex KeyValueRegex();

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex UuidRegex();

    public static ExtractedDocument ExtractMarkdown(string content)
    {
        var meta = new FileMeta();
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var start = 0;

        // Encabezado tipo YAML entre líneas "---".
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            var end = Array.FindIndex(lines, 1, l => l.Trim() is "---" or "...");
            if (end > 0)
            {
                for (var i = 1; i < end; i++) ApplyKeyValue(meta, lines[i]);
                start = end + 1;
            }
        }

        var chunks = new List<Chunk>();
        var headings = new string?[7];
        var body = new StringBuilder();
        string? currentHeading = null;
        var inFence = false;

        void Flush()
        {
            var text = body.ToString().Trim();
            body.Clear();
            if (text.Length == 0) return;
            var path = string.Join(" › ", headings.Where(h => !string.IsNullOrEmpty(h)));
            var locator = currentHeading is null ? "inicio del archivo" : $"sección «{currentHeading}»";
            foreach (var piece in SplitLong(text))
                chunks.Add(new Chunk
                {
                    Locator = locator,
                    Heading = path.Length > 0 ? path : null,
                    Class = ClassifyHeading(currentHeading),
                    Text = piece,
                });
        }

        for (var i = start; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.TrimStart().StartsWith("```")) inFence = !inFence;
            var m = inFence ? Match.Empty : HeadingRegex().Match(line);
            if (m.Success)
            {
                Flush();
                var level = m.Groups[1].Length;
                var title = m.Groups[2].Value.Trim();
                headings[level] = title;
                for (var l = level + 1; l < headings.Length; l++) headings[l] = null;
                currentHeading = title;
                meta.Title ??= level == 1 ? title : null;
                continue;
            }
            // Metadatos en línea antes del primer apartado: "**Tarea:** T-002", "Sesión: <uuid>".
            if (i - start < 25 && (currentHeading is null || headings[2] is null)) ApplyKeyValue(meta, line);
            body.AppendLine(line);
        }
        Flush();

        // Último recurso: un UUID junto a la palabra "sesión" en cualquier parte del archivo.
        if (meta.SessionId is null)
        {
            foreach (var line in lines)
            {
                var norm = SpanishText.Normalize(line);
                if (!norm.Contains("sesion") && !norm.Contains("session")) continue;
                var u = UuidRegex().Match(line);
                if (u.Success) { meta.SessionId = u.Value.ToLowerInvariant(); break; }
            }
        }
        meta.Title ??= chunks.FirstOrDefault()?.Heading;
        return new ExtractedDocument(meta, chunks);
    }

    private static void ApplyKeyValue(FileMeta meta, string line)
    {
        var m = KeyValueRegex().Match(line);
        if (!m.Success) return;
        var key = SpanishText.Normalize(m.Groups[1].Value).Replace(' ', '_').Replace('-', '_').Trim('_');
        var value = m.Groups[2].Value.Trim().Trim('"', '\'', '`').Trim();
        if (value.Length == 0 || value.Length > 200) return;
        switch (key)
        {
            case "tarea" or "task" or "id_tarea" or "tarea_id" or "clave_tarea" or "clave":
                meta.TaskKey ??= value; break;
            case "titulo_tarea" or "nombre_tarea" or "task_title":
                meta.TaskTitle ??= value; break;
            case "titulo" or "title":
                meta.Title ??= value; break;
            case "cliente" or "client":
                meta.Client ??= value; break;
            case "proyecto" or "project":
                meta.Project ??= value; break;
            case "incidente" or "incident" or "incidencia":
                meta.Incident ??= value; break;
            case "fecha" or "date":
                meta.Date ??= value; break;
            case "sesion" or "sesion_claude" or "sesion_claude_code" or "sesion_de_claude" or "sesion_de_claude_code"
                or "session" or "session_id" or "claude_session" or "claude_session_id" or "id_sesion" or "id_de_sesion":
                var u = UuidRegex().Match(value);
                if (u.Success) meta.SessionId ??= u.Value.ToLowerInvariant();
                break;
        }
    }

    /// <summary>Clasifica un apartado de la bitácora: lo que se pidió, lo que se hizo o la razón documentada.</summary>
    public static string ClassifyHeading(string? heading)
    {
        var h = SpanishText.Normalize(heading);
        if (h.Length == 0) return ChunkClass.Other;
        if (Regex.IsMatch(h, @"por que|porque|razon|motivo|justific|criterio|decision"))
            return ChunkClass.Reason;
        if (Regex.IsMatch(h, @"pidio|pedido|pide|solicit|requer|encargo|peticion|objetivo|se necesita"))
            return ChunkClass.Requested;
        if (Regex.IsMatch(h, @"se hizo|hecho|hice|cambi|realiz|implement|trabajo|resultado|solucion|entreg"))
            return ChunkClass.Done;
        return ChunkClass.Other;
    }

    // ---------- Texto plano ----------

    public static ExtractedDocument ExtractPlain(string content)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var chunks = new List<Chunk>();
        var sb = new StringBuilder();
        var first = 1;
        void Flush(int last)
        {
            var text = sb.ToString().Trim();
            sb.Clear();
            if (text.Length > 0)
                chunks.Add(new Chunk { Locator = first == last ? $"línea {first}" : $"líneas {first}–{last}", Text = text });
        }
        for (var i = 0; i < lines.Length; i++)
        {
            if (sb.Length == 0) first = i + 1;
            sb.AppendLine(lines[i]);
            var paragraphEnd = string.IsNullOrWhiteSpace(lines[i]);
            if ((paragraphEnd && sb.Length > MaxChunk / 2) || sb.Length > MaxChunk) Flush(i + 1);
        }
        Flush(lines.Length);
        return new ExtractedDocument(new FileMeta { Title = lines.FirstOrDefault(l => l.Trim().Length > 0)?.Trim() }, chunks);
    }

    // ---------- PDF ----------

    public static ExtractedDocument ExtractPdf(string fullPath)
    {
        var chunks = new List<Chunk>();
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var pdf = PdfDocument.Open(fs);
        string? title = null;
        foreach (var page in pdf.GetPages())
        {
            string text;
            try { text = ContentOrderTextExtractor.GetText(page); }
            catch { text = page.Text; }
            text = text.Trim();
            if (text.Length == 0) continue;
            title ??= text.Split('\n')[0].Trim();
            foreach (var piece in SplitLong(text))
                chunks.Add(new Chunk { Locator = $"p. {page.Number}", Page = page.Number, Text = piece });
        }
        var warning = chunks.Count == 0 ? "El PDF no tiene texto extraíble (parece escaneado); no se puede buscar en él." : null;
        return new ExtractedDocument(new FileMeta { Title = title }, chunks, warning);
    }

    /// <summary>Parte un texto largo por párrafos para que cada fragmento sea citable y manejable.</summary>
    private static IEnumerable<string> SplitLong(string text)
    {
        if (text.Length <= MaxChunk) { yield return text; yield break; }
        var sb = new StringBuilder();
        foreach (var para in Regex.Split(text, @"\n\s*\n"))
        {
            if (sb.Length > 0 && sb.Length + para.Length > MaxChunk)
            {
                yield return sb.ToString().Trim();
                sb.Clear();
            }
            if (para.Length > MaxChunk * 2)
            {
                // Párrafo enorme (p. ej. una página de PDF sin saltos): se corta por longitud.
                for (var i = 0; i < para.Length; i += MaxChunk)
                    yield return para.Substring(i, Math.Min(MaxChunk, para.Length - i)).Trim();
                continue;
            }
            sb.AppendLine(para).AppendLine();
        }
        if (sb.ToString().Trim().Length > 0) yield return sb.ToString().Trim();
    }
}
