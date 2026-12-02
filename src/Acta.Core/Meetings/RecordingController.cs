using System.Text.RegularExpressions;
using Acta.Core.Capture;
using Acta.Core.Data;
using Acta.Core.Indexing;
using Acta.Core.Voice;

namespace Acta.Core.Meetings;

public sealed record PipelineProgress(string Stage, double? Fraction);

/// <summary>
/// Controla la grabación de una reunión de principio a fin: inicia, pausa, marca, detiene y lanza
/// el procesamiento posterior (transcripción, capturas sugeridas y análisis local).
/// </summary>
public sealed partial class RecordingController(
    SettingsStore settings, MeetingRepository meetings, MeetingService service, MediaTools media,
    Transcriber transcriber, MeetingAnalyzer analyzer, SearchService search)
{
    private MeetingRecorder? _recorder;

    public Meeting? Current { get; private set; }
    public MeetingRecorder? Recorder => _recorder;
    public bool IsRecording => _recorder is { State: RecorderState.Recording or RecorderState.Paused };
    public bool IsPaused => _recorder?.State == RecorderState.Paused;
    public TimeSpan Elapsed => _recorder?.Elapsed ?? TimeSpan.Zero;

    /// <summary>Cambió el estado de la grabación (inicio, pausa, fin).</summary>
    public event Action? StateChanged;
    /// <summary>Avance del procesamiento posterior: (id de reunión, etapa).</summary>
    public event Action<long, PipelineProgress>? Processing;
    /// <summary>Terminó el procesamiento de una reunión (con error o sin él).</summary>
    public event Action<long, string?>? Processed;
    /// <summary>Una grabación programada no pudo iniciar; el texto explica por qué.</summary>
    public event Action<Meeting, string>? StartFailed;

    /// <summary>
    /// Inicia la grabación. Devuelve el informe de preparación: si falta algo imprescindible no
    /// se graba y el informe dice qué. Las grabaciones programadas dejan el motivo en la reunión.
    /// </summary>
    public async Task<ReadinessReport> StartAsync(long meetingId, bool scheduled = false)
    {
        var meeting = meetings.Get(meetingId) ?? throw new ArgumentException("La reunión no existe.");
        var report = service.CheckReadiness(requireSourcesAvailableNow: true);
        if (IsRecording) report.Missing.Insert(0, $"Ya se está grabando «{Current?.Title}». Detén esa grabación primero.");
        if (!report.Ready) return Fail(meeting, scheduled, report);

        var s = settings.Current;
        var source = CaptureSources.Resolve(s.VideoSource, out _)!;
        var folder = service.FolderFor(meeting);
        var recorder = new MeetingRecorder(media);
        try
        {
            await recorder.StartAsync(new RecordingOptions
            {
                Video = source, OutputFolder = folder, MicDeviceId = s.MicDeviceId, CallOutputDeviceId = s.CallOutputDeviceId,
                CallAudioMode = s.CallAudioMode, CallAudioProcess = s.CallAudioProcess, Fps = s.Fps,
            });
        }
        catch (Exception ex)
        {
            await recorder.DisposeAsync();
            report.Missing.Add("Windows no permitió iniciar la captura: " + ex.Message);
            Log.Error("No se pudo iniciar la grabación", ex);
            return Fail(meeting, scheduled, report);
        }

        _recorder = recorder;
        recorder.StateChanged += () => StateChanged?.Invoke();
        recorder.Interrupted += reason => _ = StopAsync(reason);
        report.Notices.AddRange(recorder.Warnings);
        report.VideoDescription = recorder.VideoDescription;
        report.MicDescription = recorder.MicDescription ?? "sin micrófono";
        report.CallDescription = recorder.CallDescription ?? "sin audio de llamada";

        meeting.Folder = folder;
        meeting.Status = MeetingStatus.Recording;
        meeting.StatusDetail = scheduled ? "Grabación iniciada automáticamente." : null;
        meeting.StartedAt = DateTime.Now;
        meeting.AutoRecord = false;
        meetings.Save(meeting);
        Current = meeting;
        StateChanged?.Invoke();
        return report;
    }

    private ReadinessReport Fail(Meeting meeting, bool scheduled, ReadinessReport report)
    {
        if (scheduled)
        {
            meeting.Status = MeetingStatus.Failed;
            meeting.AutoRecord = false;
            meeting.StatusDetail = "No se pudo iniciar la grabación programada: " + string.Join(" ", report.Missing);
            meetings.Save(meeting);
            StartFailed?.Invoke(meeting, meeting.StatusDetail);
        }
        return report;
    }

    public void Pause() { _recorder?.Pause(); }
    public void Resume() { _recorder?.Resume(); }

    /// <summary>Marca un momento importante; guarda la imagen de ese instante.</summary>
    public double? Mark(string? note = null)
    {
        if (_recorder is null || Current is null) return null;
        var t = _recorder.Mark(note);
        meetings.AddMark(Current.Id, t, note);
        return t;
    }

    /// <summary>Detiene la grabación, guarda los medios y procesa la reunión en segundo plano.</summary>
    public async Task<RecordingResult?> StopAsync(string? interruption = null)
    {
        var recorder = _recorder;
        var meeting = Current;
        if (recorder is null || meeting is null) return null;
        _recorder = null;
        Current = null;

        RecordingResult result;
        try { result = await recorder.StopAsync(); }
        catch (Exception ex)
        {
            Log.Error("Fallo al detener la grabación", ex);
            meeting.Status = MeetingStatus.Failed;
            meeting.StatusDetail = "La grabación no se pudo cerrar bien: " + ex.Message;
            meetings.Save(meeting);
            StateChanged?.Invoke();
            return null;
        }
        finally { await recorder.DisposeAsync(); }

        meeting.VideoPath = result.VideoPath;
        meeting.AudioPath = result.AudioPath;
        meeting.Duration = result.Duration;
        meeting.CallAudio = result.CallAudio;
        meeting.Status = MeetingStatus.Processing;
        var notes = new List<string>();
        if (interruption is not null) notes.Add("La grabación se detuvo sola: " + interruption);
        notes.AddRange(result.Warnings);
        meeting.StatusDetail = notes.Count > 0 ? string.Join(" ", notes) : null;
        meetings.Save(meeting);

        foreach (var c in result.Captures)
            meetings.AddCapture(new CaptureItem
            {
                MeetingId = meeting.Id, T = c.T, Path = c.Path, Origin = c.Origin, Note = c.Note,
                // Lo que el usuario marcó se da por bueno; lo detectado automáticamente queda como sugerencia.
                Status = c.Origin == CaptureOrigin.Mark ? CaptureStatus.Accepted : CaptureStatus.Suggested,
            });

        StateChanged?.Invoke();
        _ = Task.Run(() => ProcessAsync(meeting.Id));
        return result;
    }

    // ---------- Procesamiento posterior ----------

    [GeneratedRegex(@"\b(error|falla|fallo|no funciona|se cae|excepcion|como (pueden|puedes|podeis) ver|aqui (se ve|vemos|esta|tienen)|miren|mira esto|en pantalla|esta pantalla|esta grafica|este grafico|este cuadro|esta tabla|les muestro|te muestro|les comparto|comparto pantalla)\b")]
    private static partial Regex RelevantPassageRegex();

    /// <summary>Transcribe, sugiere capturas y analiza. Se puede volver a ejecutar sobre una reunión ya grabada.</summary>
    public async Task ProcessAsync(long meetingId, CancellationToken ct = default)
    {
        var meeting = meetings.Get(meetingId);
        if (meeting is null) return;
        string? error = null;
        try
        {
            var source = meeting.HasAudio ? meeting.AudioPath : meeting.HasVideo ? meeting.VideoPath : null;
            if (source is null) throw new InvalidOperationException("No hay audio ni video de esta reunión (¿se borraron?), así que no se puede transcribir.");
            if (!transcriber.IsReady) throw new InvalidOperationException("Falta el modelo de transcripción (Ajustes › Diagnóstico). La grabación está guardada; podrás transcribirla después.");

            Report(meetingId, "Preparando el audio", null);
            var wav = Path.Combine(meeting.Folder ?? Path.GetDirectoryName(source)!, "~transcribir.wav");
            try
            {
                var converted = await media.ToWhisperWavAsync(source, wav, ct);
                if (!converted.Ok) throw new InvalidOperationException("No se pudo preparar el audio: " + converted.Tail);

                var hint = string.Join(", ", new[] { meeting.Client, meeting.Project, meeting.Incident }.Where(v => !string.IsNullOrWhiteSpace(v)));
                var spoken = await transcriber.TranscribeWavAsync(wav, p => Report(meetingId, "Transcribiendo", p),
                    hint.Length > 0 ? $"Reunión de trabajo. {hint}." : null, ct);
                meetings.ReplaceSegments(meetingId, spoken.Select(s => (s.Start, s.End, s.Text)));
            }
            finally { try { File.Delete(wav); } catch { } }

            var segments = meetings.Segments(meetingId);
            search.IndexTranscript(meetingId, segments);

            Report(meetingId, "Buscando capturas relevantes", null);
            await SuggestCapturesFromPassagesAsync(meeting, segments, ct);

            Report(meetingId, "Resumiendo acuerdos y tareas", null);
            await AnalyzeAsync(meetingId, ct);
        }
        catch (OperationCanceledException) { error = "Procesamiento cancelado."; }
        catch (Exception ex)
        {
            Log.Error($"Fallo al procesar la reunión {meetingId}", ex);
            error = ex.Message;
        }

        meeting = meetings.Get(meetingId);
        if (meeting is not null)
        {
            meeting.Status = MeetingStatus.Recorded;
            if (error is not null) meeting.StatusDetail = string.Join(" ", new[] { meeting.StatusDetail, "Procesamiento incompleto: " + error }.Where(x => !string.IsNullOrEmpty(x)));
            meetings.Save(meeting);
        }
        Processed?.Invoke(meetingId, error);
    }

    private void Report(long meetingId, string stage, double? fraction) => Processing?.Invoke(meetingId, new PipelineProgress(stage, fraction));

    /// <summary>Vuelve a generar el análisis local (p. ej. después de instalar Ollama).</summary>
    public async Task<MeetingAnalysis?> AnalyzeAsync(long meetingId, CancellationToken ct = default)
    {
        var meeting = meetings.Get(meetingId);
        if (meeting is null) return null;
        var segments = meetings.Segments(meetingId);
        var analysis = await analyzer.AnalyzeAsync(meeting, segments, ct);
        meetings.AddAnalysis(analysis);
        if (analysis.Summary is not null)
        {
            meetings.ReplaceProposals(meetingId, analysis.Id, MeetingAnalyzer.ToProposals(analysis.Summary));
            search.IndexAnalysis(meetingId, analysis.Summary);
        }
        return analysis;
    }

    /// <summary>Sugiere capturas en los pasajes donde se habla de lo que hay en pantalla o de un error.</summary>
    private async Task SuggestCapturesFromPassagesAsync(Meeting meeting, IReadOnlyList<TranscriptSegment> segments, CancellationToken ct)
    {
        if (!meeting.HasVideo) return;
        var existing = meetings.Captures(meeting.Id, includeDiscarded: true).Select(c => c.T).ToList();
        // Frases seguidas sobre lo mismo («Ahora les comparto pantalla. Como pueden ver, aquí aparece el error…»)
        // dan una sola sugerencia, tomada mientras se dice la última: es cuando ya se ve en pantalla.
        var groups = new List<List<TranscriptSegment>>();
        foreach (var s in segments)
        {
            if (!RelevantPassageRegex().IsMatch(SpanishText.Normalize(s.Text))) continue;
            if (groups.Count > 0 && s.Start - groups[^1][^1].End < 6) groups[^1].Add(s);
            else groups.Add([s]);
        }
        var added = 0;
        foreach (var group in groups)
        {
            if (added >= 12) break;
            var last = group[^1];
            var t = Math.Min(last.Start + 1.5, Math.Max(0, (meeting.Duration ?? last.End) - 0.3));
            if (existing.Any(e => Math.Abs(e - t) < 6)) continue;
            var path = Path.Combine(meeting.Folder!, "capturas", $"pasaje-{(int)t:00000}.png");
            if (!await media.ExtractFrameAsync(meeting.VideoPath!, t, path, ct)) continue;
            meetings.AddCapture(new CaptureItem
            {
                MeetingId = meeting.Id, T = t, Path = path, Origin = CaptureOrigin.Passage, Status = CaptureStatus.Suggested,
                Note = SpanishText.Truncate(string.Join(" ", group.Select(s => s.Text.Trim())), 160),
            });
            existing.Add(t);
            added++;
        }
    }

    /// <summary>Añade una captura del segundo indicado (requiere que el video siga guardado).</summary>
    public async Task<CaptureItem?> AddCaptureAtAsync(long meetingId, double t, string? note = null, CancellationToken ct = default)
    {
        var meeting = meetings.Get(meetingId);
        if (meeting is null || !meeting.HasVideo) return null;
        var path = Path.Combine(meeting.Folder ?? Path.GetDirectoryName(meeting.VideoPath!)!, "capturas", $"manual-{(int)t:00000}-{DateTime.Now:HHmmss}.png");
        if (!await media.ExtractFrameAsync(meeting.VideoPath!, t, path, ct)) return null;
        var capture = new CaptureItem { MeetingId = meetingId, T = t, Path = path, Origin = CaptureOrigin.Manual, Status = CaptureStatus.Accepted, Note = note };
        meetings.AddCapture(capture);
        return capture;
    }
}

/// <summary>Qué borrar de una reunión; lo no marcado se conserva.</summary>
public sealed class DeleteOptions
{
    public bool Video { get; set; }
    public bool Audio { get; set; }
    public bool Captures { get; set; }
    public bool Clips { get; set; }
    public bool Transcript { get; set; }
    public bool Summary { get; set; }
}

public sealed record MeetingStorage(long VideoBytes, long AudioBytes, long CaptureBytes, int CaptureCount, long ClipBytes, int ClipCount)
{
    public long Total => VideoBytes + AudioBytes + CaptureBytes + ClipBytes;
}

/// <summary>Espacio ocupado por las reuniones y borrado selectivo de medios.</summary>
public sealed class StorageManager(Database db, MeetingRepository meetings)
{
    private static long Size(string? file)
    {
        try { return !string.IsNullOrEmpty(file) && File.Exists(file) ? new FileInfo(file).Length : 0; }
        catch { return 0; }
    }

    public static string ClipsFolder(Meeting m) => Path.Combine(m.Folder ?? "", "clips");

    public MeetingStorage Usage(Meeting m)
    {
        var captures = meetings.Captures(m.Id, includeDiscarded: true);
        var clips = !string.IsNullOrEmpty(m.Folder) && Directory.Exists(ClipsFolder(m)) ? Directory.GetFiles(ClipsFolder(m)) : [];
        return new MeetingStorage(Size(m.VideoPath), Size(m.AudioPath), captures.Sum(c => Size(c.Path)),
            captures.Count(c => File.Exists(c.Path)), clips.Sum(Size), clips.Length);
    }

    public long TotalUsage() => meetings.All().Sum(m => Usage(m).Total);

    /// <summary>
    /// Borra los elementos elegidos. La ficha de la reunión se conserva siempre y sigue siendo
    /// consultable con lo que quede (transcripción, resumen, capturas).
    /// </summary>
    public long Delete(long meetingId, DeleteOptions options)
    {
        var m = meetings.Get(meetingId);
        if (m is null) return 0;
        long freed = 0;
        void Remove(string? file)
        {
            if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;
            var size = Size(file);
            try { File.Delete(file); freed += size; }
            catch (Exception ex) { Log.Warn($"No se pudo borrar {file}: {ex.Message}"); }
        }

        if (options.Video) { Remove(m.VideoPath); if (!File.Exists(m.VideoPath)) m.VideoPath = null; }
        if (options.Audio) { Remove(m.AudioPath); if (!File.Exists(m.AudioPath)) m.AudioPath = null; }
        if (options.Captures)
        {
            foreach (var c in meetings.Captures(meetingId, includeDiscarded: true)) Remove(c.Path);
            db.Exec("DELETE FROM captures WHERE meeting_id=@m", ("@m", meetingId));
        }
        if (options.Clips && !string.IsNullOrEmpty(m.Folder) && Directory.Exists(ClipsFolder(m)))
            foreach (var f in Directory.GetFiles(ClipsFolder(m))) Remove(f);
        if (options.Transcript)
        {
            db.Exec("DELETE FROM meeting_segments WHERE meeting_id=@m", ("@m", meetingId));
            db.Exec("DELETE FROM chunks WHERE source_type=@s AND source_id=@m", ("@s", ChunkSource.Meeting), ("@m", meetingId));
        }
        if (options.Summary)
        {
            db.Exec("DELETE FROM meeting_analyses WHERE meeting_id=@m", ("@m", meetingId));
            db.Exec("DELETE FROM proposals WHERE meeting_id=@m AND status=@p", ("@m", meetingId), ("@p", ProposalStatus.Proposed));
            db.Exec("DELETE FROM chunks WHERE source_type=@s AND source_id=@m", ("@s", ChunkSource.Analysis), ("@m", meetingId));
        }
        meetings.Save(m);
        return freed;
    }

    /// <summary>
    /// Explica si una acción ya no es posible porque el medio se borró. Devuelve null si se puede.
    /// Acciones: "reproducir", "clip", "captura", "transcribir".
    /// </summary>
    public static string? Unavailable(Meeting m, string action) => action switch
    {
        "reproducir" when !m.HasVideo && !m.HasAudio => "El video y el audio de esta reunión se borraron; quedan la transcripción, el resumen y las capturas.",
        "reproducir" when !m.HasVideo => null, // se puede oír el audio
        "clip" when !m.HasVideo && !m.HasAudio => "No se puede exportar un clip: el video y el audio de esta reunión se borraron.",
        "clip-video" when !m.HasVideo => "El video se borró; solo se puede exportar el clip de audio.",
        "captura" when !m.HasVideo => "Para sacar una captura nueva hace falta el video, que ya se borró. Las capturas guardadas siguen disponibles.",
        "transcribir" when !m.HasVideo && !m.HasAudio => "Para volver a transcribir hace falta el audio o el video, y ambos se borraron.",
        _ => null,
    };
}
