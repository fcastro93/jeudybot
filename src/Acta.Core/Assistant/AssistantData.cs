namespace Acta.Core.Assistant;

/// <summary>Una fuente citada en una respuesta o junto a un borrador.</summary>
public sealed class SourceRef
{
    public int N { get; set; }
    /// <summary>Cita completa: archivo y página o sección, o reunión y minuto.</summary>
    public string Citation { get; set; } = "";
    /// <summary>bitácora, documento, entregable, reunión, aclaración guardada…</summary>
    public string Kind { get; set; } = "";
    /// <summary>pedido, hecho, razon u otro.</summary>
    public string Class { get; set; } = "otro";
    public string Excerpt { get; set; } = "";
    public string? FilePath { get; set; }
    public int? Page { get; set; }
    public long? MeetingId { get; set; }
    public double? T { get; set; }
    public long ChunkId { get; set; }
    public string SourceType { get; set; } = "";
    public long SourceId { get; set; }
    /// <summary>Tema del mensaje al que respalda (en borradores).</summary>
    public string? Topic { get; set; }
}

public sealed class AnswerData
{
    public string Question { get; set; } = "";
    public List<SourceRef> Sources { get; set; } = [];
    /// <summary>Dato importante que no está en las fuentes locales (null si no falta nada).</summary>
    public string? Missing { get; set; }
    /// <summary>Qué sí se pudo comprobar cuando falta algo.</summary>
    public string? Verified { get; set; }
    public bool OfferClaude { get; set; }
    public bool UsedModel { get; set; }
}

public sealed class CaptureRef
{
    public long CaptureId { get; set; }
    public long MeetingId { get; set; }
    public string MeetingTitle { get; set; } = "";
    public double T { get; set; }
    public string Path { get; set; } = "";
    public string? Note { get; set; }
}

public sealed class ExcerptRef
{
    public long MeetingId { get; set; }
    public string MeetingTitle { get; set; } = "";
    public DateTime? MeetingDate { get; set; }
    public double T { get; set; }
    public double End { get; set; }
    public string Text { get; set; } = "";
    public bool HasMedia { get; set; }

    /// <summary>Cita lista para copiar, con su minuto exacto.</summary>
    public string Quote => $"«{Text}» — {MeetingTitle}{(MeetingDate is { } d ? $" ({d:dd/MM/yyyy})" : "")}, min {Data.TimeFormat.Clock(T)}";
}

public sealed class DraftData
{
    public string Request { get; set; } = "";
    public string? Recipient { get; set; }
    public List<string> Topics { get; set; } = [];
    /// <summary>El mensaje, sin referencias ni adornos: es lo único que copia «Copiar solo el mensaje».</summary>
    public string Body { get; set; } = "";
    public List<SourceRef> References { get; set; } = [];
    public ExcerptRef? Quote { get; set; }
    /// <summary>Capturas candidatas, de más a menos probable.</summary>
    public List<CaptureRef> Captures { get; set; } = [];
    /// <summary>Índice de la captura elegida, o −1 si el mensaje va sin imagen.</summary>
    public int SelectedCapture { get; set; } = -1;
    public bool UsedModel { get; set; }
    public List<string> Notes { get; set; } = [];

    public CaptureRef? Capture => SelectedCapture >= 0 && SelectedCapture < Captures.Count ? Captures[SelectedCapture] : null;
}

public sealed class ExcerptsData
{
    public List<ExcerptRef> Excerpts { get; set; } = [];
    public List<CaptureRef> Captures { get; set; } = [];
}

public sealed class ClipData
{
    public long MeetingId { get; set; }
    public string MeetingTitle { get; set; } = "";
    public double Start { get; set; }
    public double End { get; set; }
    public double Duration { get; set; }
    public string Text { get; set; } = "";
    /// <summary>Solo queda el audio de la reunión (el video se borró).</summary>
    public bool AudioOnly { get; set; }
    /// <summary>Ruta del clip exportado, cuando ya existe.</summary>
    public string? Path { get; set; }
    /// <summary>Por qué no se puede exportar (p. ej. el medio ya se borró).</summary>
    public string? Problem { get; set; }
}

/// <summary>Una tarea a la que el chat cambió el estado, con el estado anterior para poder deshacerlo.</summary>
public sealed class TaskChange
{
    public long TaskId { get; set; }
    public string Title { get; set; } = "";
    public string Previous { get; set; } = "";
}

/// <summary>Una tarea posible cuando no quedó claro a cuál se refería el mensaje.</summary>
public sealed class TaskChoice
{
    public long TaskId { get; set; }
    public string Title { get; set; } = "";
    public string Current { get; set; } = "";
}

public sealed class TaskActionData
{
    /// <summary>El estado pedido.</summary>
    public string Status { get; set; } = "";
    public List<TaskChange> Changes { get; set; } = [];
    /// <summary>Opciones pendientes de elegir (con un botón cada una, o respondiendo «sí» o «la segunda»).</summary>
    public List<TaskChoice> Choices { get; set; } = [];
    public bool Undone { get; set; }
}
