using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Acta.Core.Data;

namespace Acta.Core.Indexing;

/// <summary>
/// Lee, en solo lectura, las conversaciones que Claude Code guarda en este equipo para la carpeta de
/// trabajo (<c>%USERPROFILE%\.claude\projects\…\*.jsonl</c>): lo que se le pidió y lo que respondió.
/// Así el chat puede buscar y citar respuestas largas que no llegaron a la bitácora. No se leen los
/// resultados de herramientas, el razonamiento interno ni los subagentes, y nada sale del equipo.
/// </summary>
public static partial class ClaudeSessions
{
    /// <summary>Prefijo de la ruta con que estas conversaciones figuran en el índice (no es una carpeta real).</summary>
    public const string Prefix = "@claude/";

    private const int MaxChunk = 1500;
    private const int MaxChunksPerSession = 4000;
    private const int MaxSessions = 300;
    private const long MaxSessionBytes = 400L * 1024 * 1024;

    public static bool IsSessionPath(string relativePath) => relativePath.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public static string DefaultProjectsDir()
    {
        var config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(config)) config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return Path.Combine(config, "projects");
    }

    /// <summary>Nombre de carpeta que Claude Code da a un proyecto: la ruta con «-» en lugar de todo lo que no sea letra o número.</summary>
    public static string Encode(string folder) => Regex.Replace(Path.GetFullPath(folder).TrimEnd('\\', '/'), "[^A-Za-z0-9]", "-");

    /// <summary>Carpetas de conversaciones de la carpeta de trabajo y de sus subcarpetas.</summary>
    public static List<string> SessionDirs(string projectsDir, string workFolder)
    {
        var result = new List<string>();
        if (!Directory.Exists(projectsDir)) return result;
        var encoded = Encode(workFolder);
        IEnumerable<string> dirs;
        try { dirs = Directory.EnumerateDirectories(projectsDir).ToList(); }
        catch { return result; }
        foreach (var dir in dirs)
        {
            var name = Regex.Replace(Path.GetFileName(dir), "[^A-Za-z0-9]", "-");
            if (name.Equals(encoded, StringComparison.OrdinalIgnoreCase)) result.Add(dir);
            // «…-carpeta-sub» puede ser una subcarpeta o una carpeta vecina con nombre parecido: decide la ruta que anota la conversación.
            else if (name.StartsWith(encoded + "-", StringComparison.OrdinalIgnoreCase) && PeekCwd(dir) is { } cwd && IsInside(cwd, workFolder)) result.Add(dir);
        }
        return result;
    }

    /// <summary>
    /// Carpetas de conversaciones de las carpetas que contienen a la de trabajo. Si Claude Code se abrió
    /// en una de ellas (por ejemplo, en la carpeta de usuario) y trabajó desde ahí, la conversación está aquí.
    /// </summary>
    public static List<string> AncestorDirs(string projectsDir, string workFolder)
    {
        var result = new List<string>();
        if (!Directory.Exists(projectsDir)) return result;
        List<string> dirs;
        try { dirs = Directory.EnumerateDirectories(projectsDir).ToList(); }
        catch { return result; }
        var full = Path.GetFullPath(workFolder).TrimEnd('\\', '/');
        for (var parent = Path.GetDirectoryName(full); !string.IsNullOrEmpty(parent) && Path.GetPathRoot(parent) != parent; parent = Path.GetDirectoryName(parent))
        {
            var encoded = Encode(parent);
            result.AddRange(dirs.Where(d => Regex.Replace(Path.GetFileName(d), "[^A-Za-z0-9]", "-").Equals(encoded, StringComparison.OrdinalIgnoreCase)));
        }
        return result;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Size, DateTime Mtime, bool Mentions)> MentionCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>¿La conversación trabaja con la carpeta (nombra su ruta en varias líneas)? Una mención suelta, como un listado, no cuenta.</summary>
    private static bool Mentions(FileInfo file, string workFolder)
    {
        if (MentionCache.TryGetValue(file.FullName, out var known) && known.Size == file.Length && known.Mtime == file.LastWriteTimeUtc) return known.Mentions;
        var full = Path.GetFullPath(workFolder).TrimEnd('\\', '/');
        string[] needles = [full.Replace("\\", "\\\\"), full.Replace('\\', '/')];      // como se escribe dentro del JSON y con barras normales
        var hits = 0;
        try
        {
            foreach (var line in ReadLines(file.FullName))
            {
                if (!needles.Any(n => line.Contains(n, StringComparison.OrdinalIgnoreCase))) continue;
                if (++hits >= 2) break;
            }
        }
        catch { hits = 0; }
        MentionCache[file.FullName] = (file.Length, file.LastWriteTimeUtc, hits >= 2);
        return hits >= 2;
    }

    /// <summary>Archivos de conversación de la carpeta de trabajo, de la más reciente a la más antigua.</summary>
    public static List<FileInfo> SessionFiles(string projectsDir, string workFolder)
    {
        var files = new List<FileInfo>();
        foreach (var dir in SessionDirs(projectsDir, workFolder))
        {
            try { files.AddRange(new DirectoryInfo(dir).EnumerateFiles("*.jsonl", SearchOption.TopDirectoryOnly)); }
            catch { /* carpeta sin acceso: se omite */ }
        }
        // De las carpetas de arriba, solo las conversaciones que trabajan con esta carpeta (las 80 más recientes de cada una).
        foreach (var dir in AncestorDirs(projectsDir, workFolder))
        {
            try
            {
                files.AddRange(new DirectoryInfo(dir).EnumerateFiles("*.jsonl", SearchOption.TopDirectoryOnly)
                    .Where(f => f.Length is > 0 and <= MaxSessionBytes).OrderByDescending(f => f.LastWriteTimeUtc).Take(80)
                    .Where(f => Mentions(f, workFolder)));
            }
            catch { /* carpeta sin acceso: se omite */ }
        }
        return files.Where(f => f.Length is > 0 and <= MaxSessionBytes).OrderByDescending(f => f.LastWriteTimeUtc).Take(MaxSessions).ToList();
    }

    private static bool IsInside(string path, string parent)
    {
        try
        {
            var p = Path.GetFullPath(path).TrimEnd('\\', '/') + "\\";
            var q = Path.GetFullPath(parent).TrimEnd('\\', '/') + "\\";
            return p.StartsWith(q, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string? PeekCwd(string dir)
    {
        try
        {
            var newest = new DirectoryInfo(dir).EnumerateFiles("*.jsonl").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (newest is null) return null;
            var read = 0;
            foreach (var line in ReadLines(newest.FullName))
            {
                if (++read > 400) break;
                var m = Regex.Match(line.Length > 4000 ? line[..4000] : line, "\"cwd\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                if (m.Success) return JsonSerializer.Deserialize<string>("\"" + m.Groups[1].Value + "\"");
            }
        }
        catch { /* no se pudo leer: no se cuenta */ }
        return null;
    }

    /// <summary>Lee el archivo aunque Claude Code lo tenga abierto y esté escribiendo en él.</summary>
    private static IEnumerable<string> ReadLines(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line) yield return line;
    }

    [GeneratedRegex(@"<(system-reminder|ide_selection|ide_opened_file|ide_diagnostics|command-name|command-message|command-args|local-command-stdout|local-command-stderr|local-command-caveat|task-notification|user-prompt-submit-hook)\b[^>]*>.*?</\1>", RegexOptions.Singleline)]
    private static partial Regex HarnessTagRegex();

    private static string CleanPrompt(string text)
    {
        text = HarnessTagRegex().Replace(text, " ");
        text = Regex.Replace(text, @"</?pasted_content[^>]*>", " ");
        return Regex.Replace(text, @"[ \t]+", " ").Trim();
    }

    /// <summary>Texto de los bloques «text» de un mensaje (o el mensaje entero si es una cadena).</summary>
    private static string MessageText(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return "";
        if (!message.TryGetProperty("content", out var content)) return "";
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind != JsonValueKind.Array) return "";
        var sb = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object || !block.TryGetProperty("type", out var type) || type.GetString() != "text") continue;
            if (block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String) sb.AppendLine(text.GetString());
        }
        return sb.ToString().Trim();
    }

    private static bool Flag(JsonElement root, string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// Convierte una conversación en fragmentos: cada respuesta de Claude con su fecha. El pedido del usuario va
    /// como encabezado de la respuesta (también se busca en él), no como fragmento aparte que compita con ella.
    /// </summary>
    public static ExtractedDocument Extract(string file)
    {
        var chunks = new List<Chunk>();
        string? title = null, customTitle = null, firstPrompt = null;
        DateTime? started = null;
        var prompt = "";
        var turn = new List<(string Text, DateTime? When)>();

        void AddPieces(string text, string locator, string cls, string? heading)
        {
            foreach (var piece in Split(text))
            {
                if (chunks.Count >= MaxChunksPerSession) return;
                chunks.Add(new Chunk { Locator = locator, Class = cls, Heading = heading, Text = piece });
            }
        }

        // De cada turno se guardan las respuestas con contenido y siempre la última (la conclusión); se omite el «voy a mirar…».
        void Flush()
        {
            for (var i = 0; i < turn.Count; i++)
            {
                var (text, when) = turn[i];
                if (i < turn.Count - 1 && text.Length < 200) continue;
                if (text.Length < 40) continue;
                AddPieces(text, $"respuesta del {when:dd/MM/yyyy HH:mm}", ChunkClass.Other, prompt.Length == 0 ? null : SpanishText.Truncate(prompt.ReplaceLineEndings(" "), 160));
            }
            turn.Clear();
        }

        foreach (var line in ReadLines(file))
        {
            if (line.Length < 20 || line.Length > 30_000_000) continue;
            // Las líneas de otro tipo (copias de peticiones, instantáneas de archivos…) pueden pesar megas: no se analizan.
            if (!line.Contains("\"type\":\"user\"") && !line.Contains("\"type\":\"assistant\"") && !line.Contains("Title\"") && !line.Contains("\"type\":\"summary\"")) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }        // última línea a medio escribir
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var type = Str(root, "type");
                switch (type)
                {
                    case "ai-title": title = Str(root, "aiTitle") ?? title; continue;
                    case "summary": title ??= Str(root, "summary"); continue;
                    case "custom-title": customTitle = Str(root, "customTitle") ?? customTitle; continue;
                }
                if (type is not ("user" or "assistant") || Flag(root, "isSidechain")) continue;
                DateTime? when = DateTime.TryParse(Str(root, "timestamp"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToLocalTime() : null;
                started ??= when;

                if (type == "assistant")
                {
                    var text = MessageText(root);
                    if (text.Length > 0) turn.Add((text, when));
                    continue;
                }
                if (Flag(root, "isMeta") || Flag(root, "isCompactSummary") || Flag(root, "isVisibleInTranscriptOnly")) continue;
                var asked = CleanPrompt(MessageText(root));
                if (asked.Length == 0) continue;          // resultados de herramientas
                Flush();
                prompt = asked;
                firstPrompt ??= asked;
            }
        }
        Flush();

        var meta = new FileMeta
        {
            Title = customTitle ?? title ?? (firstPrompt is null ? null : SpanishText.Truncate(firstPrompt.ReplaceLineEndings(" "), 80)),
            SessionId = Path.GetFileNameWithoutExtension(file),
            Date = started?.ToString("yyyy-MM-dd"),
        };
        return new ExtractedDocument(meta, chunks);
    }

    /// <summary>Parte una respuesta larga por párrafos, repitiendo el último título de Markdown para no perder de qué habla.</summary>
    private static IEnumerable<string> Split(string text)
    {
        text = text.Replace("\r\n", "\n").Trim();
        if (text.Length <= MaxChunk) { yield return text; yield break; }
        var sb = new StringBuilder();
        string? heading = null;
        foreach (var paragraph in Regex.Split(text, @"\n\s*\n"))
        {
            var p = paragraph.Trim();
            if (p.Length == 0) continue;
            if (sb.Length > 0 && sb.Length + p.Length > MaxChunk)
            {
                yield return sb.ToString().Trim();
                sb.Clear();
                if (heading is not null && !p.StartsWith('#')) sb.AppendLine(heading).AppendLine();
            }
            if (Regex.Match(p, @"^#{1,6}\s+.+") is { Success: true } h) heading = h.Value.Split('\n')[0];
            // Un párrafo enorme (una tabla, un bloque de código) se corta por líneas.
            if (p.Length > MaxChunk * 2)
            {
                foreach (var l in p.Split('\n'))
                {
                    if (sb.Length + l.Length > MaxChunk && sb.Length > 0) { yield return sb.ToString().Trim(); sb.Clear(); }
                    sb.AppendLine(l.Length > MaxChunk * 2 ? l[..(MaxChunk * 2)] : l);
                }
                sb.AppendLine();
                continue;
            }
            sb.AppendLine(p).AppendLine();
        }
        if (sb.Length > 0) yield return sb.ToString().Trim();
    }
}
