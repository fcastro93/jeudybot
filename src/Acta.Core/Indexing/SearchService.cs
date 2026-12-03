using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Acta.Core.Data;

namespace Acta.Core.Indexing;

/// <summary>Un fragmento encontrado, con lo necesario para citarlo.</summary>
public sealed class SearchHit
{
    public required Chunk Chunk { get; init; }
    public double Score { get; set; }
    /// <summary>Ruta relativa del archivo, si la fuente es un archivo de la carpeta de trabajo.</summary>
    public string? FilePath { get; init; }
    public string? FileKind { get; init; }
    public FileMeta? Meta { get; init; }
    public long? MeetingId { get; init; }
    public string? MeetingTitle { get; init; }
    public DateTime? MeetingDate { get; init; }
    public Clarification? Clarification { get; init; }

    /// <summary>Tipo de fuente legible: bitácora, documento, entregable, reunión, aclaración…</summary>
    public string SourceKind => Chunk.SourceType switch
    {
        ChunkSource.Meeting => "reunión",
        ChunkSource.Analysis => "resumen de reunión",
        ChunkSource.Clarification => "aclaración guardada",
        _ => FileKind ?? Data.FileKind.Document,
    };

    /// <summary>Cita completa: archivo y página o sección, o reunión y minuto.</summary>
    public string Citation => Chunk.SourceType switch
    {
        ChunkSource.Meeting => $"Reunión «{MeetingTitle}»{DateSuffix}, {Chunk.Locator}",
        ChunkSource.Analysis => $"Resumen de la reunión «{MeetingTitle}»{DateSuffix}, {Chunk.Locator}",
        ChunkSource.Clarification => $"Aclaración guardada el {Clarification?.Created:dd/MM/yyyy} ({Clarification?.Provenance})",
        _ when FileKind == Data.FileKind.Session => $"Conversación con Claude Code{(string.IsNullOrWhiteSpace(Meta?.Title) ? "" : $" «{SpanishText.Truncate(Meta!.Title!, 60)}»")}, {Chunk.Locator}",
        _ => $"{FilePath}, {Chunk.Locator}",
    };

    private string DateSuffix => MeetingDate is { } d ? $" ({d:dd/MM/yyyy})" : "";
}

public sealed class SearchScope
{
    /// <summary>Archivos de la tarea abierta: se priorizan.</summary>
    public HashSet<long> FileIds { get; } = [];
    public HashSet<long> MeetingIds { get; } = [];
    public long? TaskId { get; set; }
    /// <summary>Clase preferida según la pregunta (p. ej. "razon" si se pregunta «¿por qué?»).</summary>
    public string? PreferClass { get; set; }
    /// <summary>Si es true, solo se devuelven resultados dentro del alcance.</summary>
    public bool Strict { get; set; }
    /// <summary>Limita a ciertos tipos de fuente (ChunkSource.*).</summary>
    public HashSet<string>? SourceTypes { get; set; }
}

public sealed partial class SearchService(Database db)
{
    [GeneratedRegex(@"\b(punto|apartado|seccion|opcion|tema|fase|anexo|item|paso|caso|version|hito)\s+([a-z0-9]{1,4})\b")]
    private static partial Regex LabelRegex();

    /// <summary>Referencias como «punto A» o «fase 2»: se buscan como frase exacta.</summary>
    public static List<string> Labels(string query) =>
        LabelRegex().Matches(SpanishText.Normalize(query)).Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}")
            // Los números de control o de apartado («10.3.3», «10.4.1.a») identifican tanto como «punto A».
            .Concat(Regex.Matches(SpanishText.Normalize(query), @"(?<![\w.])\d+(?:\.\d+)+(?:\.?[a-z])?(?!\w)").Select(m => m.Value))
            .Distinct().ToList();

    public List<SearchHit> Search(string query, SearchScope? scope = null, int limit = 8)
    {
        var keywords = SpanishText.Keywords(query);
        var labels = Labels(query);
        var fts = SpanishText.ToFtsQuery(keywords);
        if (labels.Count > 0)
            fts = string.Join(" OR ", labels.Select(l => $"\"{l}\"").Concat(fts is null ? [] : [fts]));
        if (fts is null) return [];

        List<(Chunk Chunk, double Rank)> rows;
        try
        {
            rows = db.Query("""
                SELECT c.*, bm25(chunks_fts, 1.0, 0.7) AS rank
                FROM chunks_fts JOIN chunks c ON c.id = chunks_fts.rowid
                WHERE chunks_fts MATCH @q ORDER BY rank LIMIT 80
                """, r => (MapChunk(r), r.GetDouble(r.GetOrdinal("rank"))), ("@q", fts));
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            Log.Warn($"Consulta FTS no válida «{fts}»: {ex.Message}");
            return [];
        }

        var stems = keywords.Select(SpanishText.Stem).Distinct().ToList();
        // «10.3» no debe darse por nombrado donde pone «10.3.3».
        var labelPatterns = labels.Select(l => new Regex(@"(?<![\w.])" + Regex.Escape(l) + @"(?!\w|\.\w)")).ToList();
        var hits = new List<SearchHit>();
        foreach (var (chunk, rank) in rows)
        {
            if (scope?.SourceTypes is { } types && !types.Contains(chunk.SourceType)) continue;
            var hit = Hydrate(chunk);
            if (hit is null) continue;

            var text = SpanishText.Normalize(chunk.Text + " " + chunk.Heading);
            var score = -rank;
            var matched = stems.Count == 0 ? 1 : stems.Count(text.Contains) / (double)stems.Count;
            score *= 0.4 + matched;
            // «punto A» es muy específico: lo que lo nombra pesa mucho más que lo que solo habla de «punto» o de otro punto.
            if (labelPatterns.Count > 0)
            {
                var title = SpanishText.Normalize(hit.Meta?.Title);
                score *= labelPatterns.Any(p => p.IsMatch(text)) ? 2.4 : labelPatterns.Any(p => p.IsMatch(title)) ? 1.5 : 0.4;
            }

            var inScope = scope is not null && InScope(hit, scope);
            if (scope is { Strict: true } && !inScope) continue;
            if (inScope) score *= 1.7;
            if (scope?.PreferClass is { } pc && chunk.Class == pc) score *= 1.6;
            if (hit.FileKind == FileKind.Context) score *= 0.85;
            // Lo que quedó escrito en la bitácora y los documentos pesa algo más que lo dicho en una conversación.
            if (hit.FileKind == FileKind.Session) score *= 0.8;
            hit.Score = score;
            hits.Add(hit);
        }
        return hits.OrderByDescending(h => h.Score).Take(limit).ToList();
    }

    private static bool InScope(SearchHit hit, SearchScope scope) => hit.Chunk.SourceType switch
    {
        ChunkSource.File => scope.FileIds.Contains(hit.Chunk.SourceId),
        ChunkSource.Meeting or ChunkSource.Analysis => scope.MeetingIds.Contains(hit.Chunk.SourceId),
        ChunkSource.Clarification => scope.TaskId is not null && hit.Clarification?.TaskId == scope.TaskId,
        _ => false,
    };

    internal static Chunk MapChunk(Microsoft.Data.Sqlite.SqliteDataReader r) => new()
    {
        Id = r.Long("id"), SourceType = r.Str("source_type") ?? ChunkSource.File, SourceId = r.Long("source_id"),
        Locator = r.Str("locator") ?? "", Class = r.Str("class") ?? ChunkClass.Other, Heading = r.Str("heading"),
        Text = r.Str("text") ?? "", T = r.DoubleN("t"), Page = (int?)r.LongN("page"),
    };

    private SearchHit? Hydrate(Chunk chunk)
    {
        switch (chunk.SourceType)
        {
            case ChunkSource.File:
                var f = db.QueryOne("SELECT path, kind, meta_json FROM files WHERE id=@id",
                    r => new { Path = r.GetString(0), Kind = r.GetString(1), Meta = r.IsDBNull(2) ? null : r.GetString(2) },
                    ("@id", chunk.SourceId));
                if (f is null) return null;
                return new SearchHit
                {
                    Chunk = chunk, FilePath = f.Path, FileKind = f.Kind,
                    Meta = f.Meta is null ? null : JsonSerializer.Deserialize<FileMeta>(f.Meta, JsonDefaults.Options),
                };
            case ChunkSource.Meeting or ChunkSource.Analysis:
                var m = db.QueryOne("SELECT title, COALESCE(started_at, scheduled_at, created) FROM meetings WHERE id=@id",
                    r => new { Title = r.GetString(0), Date = r.IsDBNull(1) ? null : r.GetString(1) }, ("@id", chunk.SourceId));
                if (m is null) return null;
                return new SearchHit
                {
                    Chunk = chunk, MeetingId = chunk.SourceId, MeetingTitle = m.Title,
                    MeetingDate = DateTime.TryParse(m.Date, out var d) ? d : null,
                };
            case ChunkSource.Clarification:
                var c = new ClarificationRepository(db).Get(chunk.SourceId);
                return c is null ? null : new SearchHit { Chunk = chunk, Clarification = c };
            default:
                return null;
        }
    }

    /// <summary>Fragmentos de una fuente concreta (para repreguntas sobre los mismos documentos).</summary>
    public List<SearchHit> ChunksOf(string sourceType, long sourceId, string? chunkClass = null)
    {
        var rows = db.Query(
            "SELECT * FROM chunks WHERE source_type=@st AND source_id=@id" + (chunkClass is null ? "" : " AND class=@c") + " ORDER BY id",
            MapChunk, ("@st", sourceType), ("@id", sourceId), ("@c", chunkClass));
        return rows.Select(Hydrate).Where(h => h is not null).Select(h => h!).ToList();
    }

    public SearchHit? HitForChunk(long chunkId)
    {
        var c = db.QueryOne("SELECT * FROM chunks WHERE id=@id", MapChunk, ("@id", chunkId));
        return c is null ? null : Hydrate(c);
    }

    // ---------- Índice de reuniones ----------

    /// <summary>Indexa la transcripción en ventanas de ~45 s para poder citar el minuto exacto.</summary>
    public void IndexTranscript(long meetingId, IReadOnlyList<TranscriptSegment> segments)
    {
        db.Transaction(tx =>
        {
            tx.Exec("DELETE FROM chunks WHERE source_type=@st AND source_id=@id", ("@st", ChunkSource.Meeting), ("@id", meetingId));
            var sb = new StringBuilder();
            double start = 0;
            void Flush()
            {
                if (sb.Length == 0) return;
                tx.Exec("INSERT INTO chunks(source_type,source_id,locator,class,heading,text,t) VALUES(@st,@id,@loc,'otro',NULL,@tx,@t)",
                    ("@st", ChunkSource.Meeting), ("@id", meetingId), ("@loc", "min " + TimeFormat.Clock(start)),
                    ("@tx", sb.ToString().Trim()), ("@t", start));
                sb.Clear();
            }
            foreach (var s in segments)
            {
                if (sb.Length == 0) start = s.Start;
                sb.Append(s.Text.Trim()).Append(' ');
                if (s.End - start >= 45 || sb.Length > 700) Flush();
            }
            Flush();
        });
    }

    /// <summary>Indexa acuerdos, decisiones y pendientes del resumen para encontrarlos desde el chat.</summary>
    public void IndexAnalysis(long meetingId, MeetingSummary summary)
    {
        db.Transaction(tx =>
        {
            tx.Exec("DELETE FROM chunks WHERE source_type=@st AND source_id=@id", ("@st", ChunkSource.Analysis), ("@id", meetingId));
            void Add(string section, string text, double? t) =>
                tx.Exec("INSERT INTO chunks(source_type,source_id,locator,class,heading,text,t) VALUES(@st,@id,@loc,'otro',@h,@tx,@t)",
                    ("@st", ChunkSource.Analysis), ("@id", meetingId),
                    ("@loc", t is null ? section : $"{section}, min {TimeFormat.Clock(t.Value)}"),
                    ("@h", section), ("@tx", text), ("@t", t));
            foreach (var a in summary.Agreements) Add("acuerdo", a.Text, a.T);
            foreach (var d in summary.Decisions) Add("decisión", d.Text, d.T);
            foreach (var p in summary.Pending) Add("asunto pendiente", p.Text, p.T);
        });
    }
}
