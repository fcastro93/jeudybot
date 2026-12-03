using System.Text.Json;
using System.Text.Json.Serialization;

namespace Acta.Core.Data;

public static class TaskState
{
    public const string Pending = "pendiente";
    public const string InProgress = "en curso";
    public const string Blocked = "bloqueada";
    public const string Done = "hecha";
    public static readonly string[] All = [Pending, InProgress, Blocked, Done];
}

public sealed class TaskItem
{
    public long Id { get; set; }
    public long? ParentId { get; set; }
    /// <summary>Clave externa opcional (p. ej. "T-002") con la que la bitácora se refiere a la tarea.</summary>
    public string? Key { get; set; }
    public string Title { get; set; } = "";
    public string Status { get; set; } = TaskState.Pending;
    public string? Client { get; set; }
    public string? Project { get; set; }
    public string? Incident { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? DueDate { get; set; }
    public string? NextSteps { get; set; }
    public string? Notes { get; set; }
    public int Sort { get; set; }
    public DateTime Created { get; set; }
    public DateTime Updated { get; set; }
}

public sealed record TaskFile(long TaskId, string Path, string Kind);

/// <summary>Tarea propuesta a partir de la carpeta de trabajo, con el archivo y el apartado de donde sale.</summary>
/// <param name="ParentKey">Clave de la tarea de la que es un paso, si la entrada de bitácora la anota («tarea: T-001»).</param>
/// <param name="ParentTitle">Título de esa tarea («titulo_tarea: …»).</param>
public sealed record TaskSuggestion(TaskItem Task, string Source, string? Section, string? ParentKey = null, string? ParentTitle = null);

public static class MeetingKind
{
    public const string Daily = "diaria";
    public const string Weekly = "semanal";
    public const string Client = "cliente";
    public const string Incident = "incidente";
    public const string Other = "otra";
    public static readonly string[] All = [Daily, Weekly, Client, Incident, Other];
}

public static class MeetingStatus
{
    public const string Prepared = "preparada";
    public const string Scheduled = "programada";
    public const string Recording = "grabando";
    public const string Processing = "procesando";
    public const string Recorded = "grabada";
    public const string Cancelled = "cancelada";
    public const string Failed = "fallida";
}

public sealed class Meeting
{
    public long Id { get; set; }
    public string Title { get; set; } = "";
    public string Kind { get; set; } = MeetingKind.Other;
    public string? Client { get; set; }
    public string? Project { get; set; }
    public string? Incident { get; set; }
    public long? TaskId { get; set; }
    public DateTime? ScheduledAt { get; set; }
    public bool AutoRecord { get; set; }
    public int LeadSeconds { get; set; } = 60;
    public string Status { get; set; } = MeetingStatus.Prepared;
    public string? StatusDetail { get; set; }
    public string? Folder { get; set; }
    public string? VideoPath { get; set; }
    public string? AudioPath { get; set; }
    public double? Duration { get; set; }
    public DateTime? StartedAt { get; set; }
    public string Origin { get; set; } = "app";
    public string? PrepNotes { get; set; }
    /// <summary>Cómo se grabó el audio de la llamada: "aplicacion:&lt;proceso&gt;", "sistema" o "ninguno".</summary>
    public string? CallAudio { get; set; }
    public DateTime Created { get; set; }

    /// <summary>Momento en que la app intentará iniciar la grabación programada.</summary>
    public DateTime? AutoStartAt => AutoRecord && ScheduledAt is { } s ? s.AddSeconds(-LeadSeconds) : null;
    public bool HasVideo => !string.IsNullOrEmpty(VideoPath) && File.Exists(VideoPath);
    public bool HasAudio => !string.IsNullOrEmpty(AudioPath) && File.Exists(AudioPath);
}

public sealed record MeetingMark(long Id, long MeetingId, double T, string? Note);

public sealed record TranscriptSegment(long Id, long MeetingId, double Start, double End, string Text);

public static class CaptureOrigin
{
    public const string Mark = "marca";
    public const string ScreenChange = "cambio de pantalla";
    public const string Passage = "pasaje relevante";
    public const string Manual = "manual";
}

public static class CaptureStatus
{
    public const string Suggested = "sugerida";
    public const string Accepted = "aceptada";
    public const string Discarded = "descartada";
}

public sealed class CaptureItem
{
    public long Id { get; set; }
    public long MeetingId { get; set; }
    public double T { get; set; }
    public string Path { get; set; } = "";
    public string Origin { get; set; } = CaptureOrigin.Manual;
    public string Status { get; set; } = CaptureStatus.Suggested;
    public string? Note { get; set; }
}

/// <summary>Un punto del resumen con la evidencia (minuto y cita) que lo respalda.</summary>
public sealed class SummaryItem
{
    [JsonPropertyName("texto")] public string Text { get; set; } = "";
    [JsonPropertyName("minuto")] public double? T { get; set; }
    [JsonPropertyName("cita")] public string? Quote { get; set; }
}

public sealed class ProposedTask
{
    [JsonPropertyName("titulo")] public string Title { get; set; } = "";
    [JsonPropertyName("responsable")] public string? Owner { get; set; }
    [JsonPropertyName("plazo")] public string? Due { get; set; }
    [JsonPropertyName("minuto")] public double? T { get; set; }
    [JsonPropertyName("cita")] public string? Quote { get; set; }
}

public sealed class MeetingSummary
{
    [JsonPropertyName("resumen")] public string Overview { get; set; } = "";
    [JsonPropertyName("acuerdos")] public List<SummaryItem> Agreements { get; set; } = [];
    [JsonPropertyName("decisiones")] public List<SummaryItem> Decisions { get; set; } = [];
    [JsonPropertyName("pendientes")] public List<SummaryItem> Pending { get; set; } = [];
    [JsonPropertyName("tareas")] public List<ProposedTask> Tasks { get; set; } = [];
}

public static class AnalysisOrigin
{
    public const string LocalModel = "local (Ollama)";
    public const string LocalRules = "local (reglas, sin modelo)";
    public const string Claude = "Claude (pegado por el usuario)";
}

public sealed class MeetingAnalysis
{
    public long Id { get; set; }
    public long MeetingId { get; set; }
    public string Origin { get; set; } = AnalysisOrigin.LocalRules;
    public string? Model { get; set; }
    public MeetingSummary? Summary { get; set; }
    /// <summary>Texto libre (p. ej. el análisis de Claude pegado tal cual).</summary>
    public string? RawText { get; set; }
    public DateTime Created { get; set; }
}

public static class ProposalStatus
{
    public const string Proposed = "propuesta";
    public const string Added = "agregada";
    public const string Rejected = "descartada";
}

public sealed class Proposal
{
    public long Id { get; set; }
    public long MeetingId { get; set; }
    public long? AnalysisId { get; set; }
    public string Title { get; set; } = "";
    public string? Owner { get; set; }
    public DateOnly? Due { get; set; }
    public double? EvidenceT { get; set; }
    public string? EvidenceText { get; set; }
    public string Status { get; set; } = ProposalStatus.Proposed;
    public long? TaskId { get; set; }
}

public static class Provenance
{
    public const string SessionCopy = "copia de la sesión de Claude Code que hizo la tarea";
    public const string NewSession = "sesión nueva de consulta (sin la memoria de la sesión original)";
}

public sealed class Clarification
{
    public long Id { get; set; }
    public long? TaskId { get; set; }
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
    public string Provenance { get; set; } = Data.Provenance.NewSession;
    public string? SessionId { get; set; }
    public string? RefsJson { get; set; }
    public DateTime Created { get; set; }
}

public sealed class ChatThread
{
    public long Id { get; set; }
    public long? TaskId { get; set; }
    public string? Title { get; set; }
    public DateTime Created { get; set; }
}

public static class MessageKind
{
    public const string Text = "texto";
    public const string Answer = "respuesta";
    public const string Draft = "borrador";
    public const string Excerpts = "extractos";
    public const string Clip = "clip";
    public const string Notice = "aviso";
    /// <summary>Un cambio hecho en el tablero desde el chat (se puede deshacer) o una pregunta sobre a qué tarea aplicarlo.</summary>
    public const string Action = "accion";
}

public static class MessageState
{
    public const string Working = "en curso";
    public const string Ready = "listo";
    public const string Error = "error";
}

public sealed class ChatMessage
{
    public long Id { get; set; }
    public long ThreadId { get; set; }
    /// <summary>"usuario" o "asistente".</summary>
    public string Role { get; set; } = "usuario";
    public string Text { get; set; } = "";
    /// <summary>"voz" o "texto".</summary>
    public string Via { get; set; } = "texto";
    public string Kind { get; set; } = MessageKind.Text;
    public string? DataJson { get; set; }
    public string State { get; set; } = MessageState.Ready;
    /// <summary>Mensaje del usuario que originó este resultado.</summary>
    public long? ReplyTo { get; set; }
    public DateTime Created { get; set; }

    public T? Data<T>() where T : class =>
        string.IsNullOrEmpty(DataJson) ? null : JsonSerializer.Deserialize<T>(DataJson, JsonDefaults.Options);
}

public static class FileKind
{
    public const string Context = "contexto";
    public const string Journal = "bitácora";
    public const string Document = "documento";
    public const string Deliverable = "entregable";
    /// <summary>Una conversación con Claude Code guardada en este equipo (fuera de la carpeta de trabajo).</summary>
    public const string Session = "conversación con Claude";
}

public sealed class IndexedFile
{
    public long Id { get; set; }
    /// <summary>Ruta relativa a la carpeta de trabajo, con "/".</summary>
    public string Path { get; set; } = "";
    public string Kind { get; set; } = FileKind.Document;
    public long Size { get; set; }
    public DateTime Mtime { get; set; }
    public FileMeta Meta { get; set; } = new();
    public string? Error { get; set; }
}

/// <summary>Metadatos leídos del encabezado de una entrada de bitácora.</summary>
public sealed class FileMeta
{
    public string? Title { get; set; }
    public string? TaskKey { get; set; }
    public string? TaskTitle { get; set; }
    public string? Client { get; set; }
    public string? Project { get; set; }
    public string? Incident { get; set; }
    public string? Date { get; set; }
    /// <summary>Identificador de la sesión de Claude Code que hizo el trabajo, si la entrada lo trae.</summary>
    public string? SessionId { get; set; }
}

public static class ChunkSource
{
    public const string File = "archivo";
    public const string Meeting = "reunion";
    public const string Clarification = "aclaracion";
    public const string Analysis = "analisis";
}

public static class ChunkClass
{
    public const string Requested = "pedido";
    public const string Done = "hecho";
    public const string Reason = "razon";
    public const string Other = "otro";
}

public sealed class Chunk
{
    public long Id { get; set; }
    public string SourceType { get; set; } = ChunkSource.File;
    public long SourceId { get; set; }
    /// <summary>Texto legible de la ubicación: "p. 3", "sección «Qué se hizo»", "min 12:34".</summary>
    public string Locator { get; set; } = "";
    public string Class { get; set; } = ChunkClass.Other;
    public string? Heading { get; set; }
    public string Text { get; set; } = "";
    public double? T { get; set; }
    public int? Page { get; set; }
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };
}

public static class TimeFormat
{
    /// <summary>Segundos a "mm:ss" (o "h:mm:ss").</summary>
    public static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    public static string Bytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0} KB",
        _ => $"{bytes} B",
    };
}
