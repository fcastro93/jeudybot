using Acta.Core.Capture;
using Acta.Core.Data;
using Acta.Core.Indexing;

namespace Acta.Core.Meetings;

/// <summary>Resultado de comprobar si una reunión puede grabarse (ahora o a la hora programada).</summary>
public sealed class ReadinessReport
{
    /// <summary>Cosas que impiden grabar y hay que configurar.</summary>
    public List<string> Missing { get; } = [];
    /// <summary>Avisos que no impiden grabar (p. ej. «solo audio general del sistema»).</summary>
    public List<string> Notices { get; } = [];
    public string? VideoDescription { get; set; }
    public string? MicDescription { get; set; }
    public string? CallDescription { get; set; }
    public bool Ready => Missing.Count == 0;
}

/// <summary>Pendientes y documentos relacionados con una reunión, para prepararla.</summary>
public sealed class MeetingContext
{
    public List<TaskItem> PendingTasks { get; } = [];
    public List<IndexedFile> Documents { get; } = [];
    public List<Meeting> PreviousMeetings { get; } = [];
    public List<SummaryItem> OpenItems { get; } = [];
}

/// <summary>Preparación y programación de reuniones. La grabación en sí la controla la app.</summary>
public sealed class MeetingService(SettingsStore settings, MeetingRepository meetings, TaskRepository tasks, WorkFolderIndexer indexer, MediaTools media)
{
    /// <summary>
    /// Verifica las fuentes de video y audio y los componentes necesarios. Se usa antes de programar,
    /// antes de grabar y desde el comando local.
    /// </summary>
    public ReadinessReport CheckReadiness(bool requireSourcesAvailableNow)
    {
        var s = settings.Current;
        var report = new ReadinessReport();

        if (!media.IsAvailable) report.Missing.Add("Falta FFmpeg, el componente que codifica la grabación (Ajustes › Diagnóstico).");

        if (s.VideoSource is null)
            report.Missing.Add("No has elegido qué pantalla o ventana grabar (Ajustes › Dispositivos).");
        else
        {
            var resolved = CaptureSources.Resolve(s.VideoSource, out var problem);
            report.VideoDescription = resolved?.Display ?? s.VideoSource.DisplayName;
            if (resolved is null)
            {
                if (requireSourcesAvailableNow) report.Missing.Add(problem!);
                else report.Notices.Add(problem + " Si sigue así a la hora de empezar, la grabación no podrá iniciar.");
            }
            else if (problem is not null) report.Notices.Add(problem);
        }

        var mics = CaptureSources.Microphones();
        if (mics.Count == 0) report.Missing.Add("Windows no tiene ningún micrófono activo; tu voz no se grabaría.");
        else
        {
            var chosen = mics.FirstOrDefault(m => m.Id == s.MicDeviceId);
            report.MicDescription = (chosen ?? mics[0]).Name;
            if (s.MicDeviceId is not null && chosen is null)
                report.Notices.Add($"El micrófono elegido no está conectado; se usará «{mics[0].Name}».");
        }

        if (CaptureSources.Outputs().Count == 0) report.Missing.Add("Windows no tiene ninguna salida de audio activa; no se puede grabar el audio de la llamada.");
        else
        {
            var (_, description, notice) = MeetingRecorder.DescribeCallAudio(s.CallAudioMode, s.CallAudioProcess);
            report.CallDescription = description;
            if (notice is not null) report.Notices.Add(notice);
        }

        var folder = s.RecordingsFolder ?? AppPaths.DefaultRecordingsFolder();
        if (!Setup.SystemInfo.CanWrite(folder, out var error)) report.Missing.Add($"No se puede escribir en la carpeta de grabaciones ({folder}): {error}");
        else if (Setup.SystemInfo.FreeGb(folder) is < 1) report.Missing.Add("Queda menos de 1 GB libre en la unidad de grabaciones.");
        return report;
    }

    /// <summary>Guarda una reunión preparada (sin inicio automático).</summary>
    public Meeting Prepare(Meeting meeting)
    {
        meeting.AutoRecord = false;
        if (meeting.Status is MeetingStatus.Scheduled or MeetingStatus.Cancelled or MeetingStatus.Failed) meeting.Status = MeetingStatus.Prepared;
        meeting.StatusDetail = null;
        meetings.Save(meeting);
        return meeting;
    }

    /// <summary>
    /// Programa el inicio automático de la grabación (por defecto, un minuto antes). Devuelve el
    /// informe; si falta algo imprescindible, la reunión queda preparada pero no programada.
    /// </summary>
    public ReadinessReport Schedule(Meeting meeting, int leadSeconds = 60)
    {
        var report = CheckReadiness(requireSourcesAvailableNow: false);
        if (meeting.ScheduledAt is null) report.Missing.Add("La reunión no tiene fecha y hora.");
        else if (meeting.ScheduledAt.Value.AddSeconds(-leadSeconds) < DateTime.Now.AddSeconds(-30))
        {
            if (meeting.ScheduledAt.Value < DateTime.Now) report.Missing.Add($"La hora indicada ({meeting.ScheduledAt:dd/MM HH:mm}) ya pasó.");
            else report.Notices.Add("Falta menos de un minuto: la grabación empezará en cuanto la app lo detecte.");
        }
        meeting.LeadSeconds = leadSeconds;
        meeting.AutoRecord = report.Ready;
        meeting.Status = report.Ready ? MeetingStatus.Scheduled : MeetingStatus.Prepared;
        meeting.StatusDetail = report.Ready ? null : "Sin programar: " + string.Join(" ", report.Missing);
        meetings.Save(meeting);
        return report;
    }

    public void CancelSchedule(long meetingId)
    {
        if (meetings.Get(meetingId) is not { } m) return;
        m.AutoRecord = false;
        if (m.Status == MeetingStatus.Scheduled) m.Status = MeetingStatus.Prepared;
        m.StatusDetail = "Inicio automático cancelado por el usuario.";
        meetings.Save(m);
    }

    /// <summary>Carpeta donde se guardan los medios de la reunión.</summary>
    public string FolderFor(Meeting meeting)
    {
        if (!string.IsNullOrEmpty(meeting.Folder)) return meeting.Folder;
        var root = settings.Current.RecordingsFolder ?? AppPaths.DefaultRecordingsFolder();
        var slug = new string(SpanishText.Normalize(meeting.Title).Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        if (slug.Length > 40) slug = slug[..40].Trim('-');
        var name = $"{DateTime.Now:yyyy-MM-dd_HHmm}_{(slug.Length == 0 ? "reunion" : slug)}";
        var folder = Path.Combine(root, name);
        for (var i = 2; Directory.Exists(folder); i++) folder = Path.Combine(root, $"{name}-{i}");
        return folder;
    }

    /// <summary>Pendientes, documentos y reuniones anteriores del mismo cliente, proyecto, incidente o tarea.</summary>
    public MeetingContext ContextFor(Meeting meeting)
    {
        var ctx = new MeetingContext();
        var all = tasks.All();
        bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && SpanishText.Normalize(a) == SpanishText.Normalize(b);

        var related = all.Where(t =>
            t.Id == meeting.TaskId || t.ParentId == meeting.TaskId && meeting.TaskId is not null ||
            Same(meeting.Incident, t.Incident) || Same(meeting.Client, t.Client) || Same(meeting.Project, t.Project)).ToList();
        ctx.PendingTasks.AddRange(related.Where(t => t.Status != TaskState.Done)
            .OrderBy(t => t.DueDate ?? DateOnly.MaxValue).ThenBy(t => t.Id));

        var files = new Dictionary<long, IndexedFile>();
        foreach (var t in related)
            foreach (var f in indexer.FilesForTask(t, tasks.Files(t.Id))) files[f.Id] = f;
        foreach (var f in indexer.Files().Where(f => Same(meeting.Client, f.Meta.Client) || Same(meeting.Project, f.Meta.Project) || Same(meeting.Incident, f.Meta.Incident)))
            files[f.Id] = f;
        ctx.Documents.AddRange(files.Values.OrderBy(f => f.Kind).ThenByDescending(f => f.Mtime));

        var previous = meetings.All().Where(m => m.Id != meeting.Id && m.Status == MeetingStatus.Recorded &&
            (m.TaskId == meeting.TaskId && meeting.TaskId is not null || Same(meeting.Incident, m.Incident) ||
             Same(meeting.Client, m.Client) || Same(meeting.Project, m.Project))).Take(5).ToList();
        ctx.PreviousMeetings.AddRange(previous);
        foreach (var p in previous.Take(2))
            if (meetings.Analyses(p.Id).FirstOrDefault(a => a.Summary is not null) is { Summary: { } summary })
                ctx.OpenItems.AddRange(summary.Pending.Take(5));
        return ctx;
    }
}

/// <summary>
/// Vigila las reuniones programadas y avisa cuando toca iniciar la grabación. Vive dentro de la app:
/// si la app no está abierta a la hora programada, la reunión se marca como no iniciada con su motivo.
/// </summary>
public sealed class MeetingScheduler : IDisposable
{
    /// <summary>Margen tras la hora de la reunión en el que todavía se intenta iniciar.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);

    private readonly MeetingRepository _meetings;
    private readonly HashSet<long> _fired = [];
    private System.Threading.Timer? _timer;

    public MeetingScheduler(MeetingRepository meetings) => _meetings = meetings;

    /// <summary>Toca iniciar la grabación de esta reunión.</summary>
    public event Action<Meeting>? StartDue;

    public void Start(TimeSpan? interval = null) =>
        _timer = new System.Threading.Timer(_ => Tick(DateTime.Now), null, TimeSpan.FromSeconds(1), interval ?? TimeSpan.FromSeconds(5));

    /// <summary>Revisa las reuniones programadas; público para poder probarlo con una hora concreta.</summary>
    public void Tick(DateTime now)
    {
        List<Meeting> pending;
        try { pending = _meetings.PendingAutoStart(); }
        catch (Exception ex) { Log.Warn($"No se pudieron leer las reuniones programadas: {ex.Message}"); return; }

        foreach (var m in pending)
        {
            if (m.AutoStartAt is not { } startAt || now < startAt) continue;
            lock (_fired) if (!_fired.Add(m.Id)) continue;

            if (now > m.ScheduledAt!.Value + Grace)
            {
                m.Status = MeetingStatus.Failed;
                m.AutoRecord = false;
                m.StatusDetail = $"No se inició: la app no estaba abierta a las {startAt:HH:mm} del {startAt:dd/MM}. Puedes grabar manualmente.";
                _meetings.Save(m);
                continue;
            }
            StartDue?.Invoke(m);
        }
    }

    /// <summary>Permite reintentar (p. ej. tras un fallo corregido por el usuario).</summary>
    public void Forget(long meetingId) { lock (_fired) _fired.Remove(meetingId); }

    public Meeting? Next() => _meetings.PendingAutoStart().FirstOrDefault(m => m.AutoStartAt > DateTime.Now.AddMinutes(-10));

    public void Dispose() => _timer?.Dispose();
}
