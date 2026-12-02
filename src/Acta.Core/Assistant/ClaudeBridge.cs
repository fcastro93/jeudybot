using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Acta.Core.Data;
using Acta.Core.Indexing;
using Acta.Core.Meetings;
using Acta.Core.Setup;

namespace Acta.Core.Assistant;

/// <summary>Una consulta puntual preparada para Claude Code.</summary>
public sealed class Consultation
{
    public long? TaskId { get; set; }
    public string Question { get; set; } = "";
    /// <summary>true = copia (fork) de la sesión que hizo la tarea; false = sesión nueva con referencias.</summary>
    public bool SessionCopy { get; set; }
    public string? SessionId { get; set; }
    /// <summary>Texto que el usuario copia y pega en Claude Code.</summary>
    public string Prompt { get; set; } = "";
    /// <summary>Comando oficial que abre la sesión donde pegar la pregunta.</summary>
    public string Command { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    /// <summary>De dónde saldrá la aclaración, explicado para el usuario.</summary>
    public string Explanation { get; set; } = "";
    public string Provenance { get; set; } = Data.Provenance.NewSession;
    public List<string> References { get; set; } = [];
}

public sealed record ShareFile(string Name, string Path, long Bytes, string Description);

/// <summary>Lo que se compartirá con Claude para analizar una reunión; el usuario lo revisa antes.</summary>
public sealed class SharePackage
{
    public long MeetingId { get; set; }
    public string Folder { get; set; } = "";
    public List<ShareFile> Files { get; set; } = [];
    public string Prompt { get; set; } = "";
    public string Command { get; set; } = "";
    public long TotalBytes => Files.Sum(f => f.Bytes);
}

/// <summary>
/// Puente con Claude Code. En esta versión la app no llama a ninguna API: prepara la pregunta y el
/// comando oficial, el usuario la pega en su propia sesión (con su cuenta) y pega la respuesta aquí.
/// La consulta va siempre a una copia de la sesión o a una sesión nueva, nunca al hilo de trabajo
/// original, y el historial de voz de la app no se comparte.
/// </summary>
public sealed class ClaudeBridge(AppPaths paths, SettingsStore settings, WorkFolderIndexer indexer, MeetingRepository meetings, ClarificationRepository clarifications)
{
    /// <summary>Carpeta donde Claude Code guarda las sesiones (~/.claude/projects, o CLAUDE_CONFIG_DIR).</summary>
    public static string ProjectsDir()
    {
        var config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var root = string.IsNullOrWhiteSpace(config)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude")
            : config;
        return Path.Combine(root, "projects");
    }

    /// <summary>Busca la transcripción de la sesión en disco. Null si ya no está (se limpian a los 30 días por defecto).</summary>
    public static string? FindSession(string sessionId, string? projectsDir = null)
    {
        if (!Guid.TryParse(sessionId, out _)) return null;
        var dir = projectsDir ?? ProjectsDir();
        try
        {
            if (!Directory.Exists(dir)) return null;
            foreach (var project in Directory.EnumerateDirectories(dir))
            {
                var file = Path.Combine(project, sessionId + ".jsonl");
                if (File.Exists(file)) return file;
            }
        }
        catch (Exception ex) { Log.Warn($"No se pudo buscar la sesión de Claude Code: {ex.Message}"); }
        return null;
    }

    /// <summary>
    /// Prepara la pregunta puntual. Si la bitácora de la tarea trae el identificador de la sesión y
    /// esa sesión sigue en el equipo, se usa una copia de ella; si no, una sesión nueva con referencias.
    /// </summary>
    public Consultation Prepare(TaskItem? task, string question, AnswerData? context, string? projectsDir = null)
    {
        var work = settings.Current.WorkFolder ?? "";
        var c = new Consultation { TaskId = task?.Id, Question = question, WorkingDirectory = work };
        var session = task is null ? null : indexer.SessionForTask(task);
        var sessionFile = session is null ? null : FindSession(session.Value.SessionId, projectsDir);

        var verified = new StringBuilder();
        foreach (var s in context?.Sources ?? [])
        {
            verified.AppendLine($"- {s.Citation}: {SpanishText.Truncate(s.Excerpt, 240)}");
            c.References.Add(s.Citation);
        }

        var prompt = new StringBuilder();
        if (session is not null && sessionFile is not null)
        {
            c.SessionCopy = true;
            c.SessionId = session.Value.SessionId;
            c.Provenance = Provenance.SessionCopy;
            // Flujo oficial: --fork-session crea un id nuevo y deja intacta la sesión original.
            c.Command = $"claude --resume {c.SessionId} --fork-session";
            c.Explanation = $"La bitácora ({session.Value.Entry.Path}) anota la sesión {c.SessionId} y sigue guardada en este equipo. " +
                            "Se abrirá una copia de esa sesión: recuerda lo que hizo, y la sesión original no cambia.";
            prompt.AppendLine("Esta es una copia de la sesión, abierta solo para una consulta puntual. No modifiques archivos ni continúes el trabajo.");
            prompt.AppendLine();
            if (task is not null) prompt.AppendLine($"Tarea: {task.Title}{(task.Key is null ? "" : $" ({task.Key})")}").AppendLine();
            prompt.AppendLine($"Pregunta: {question}");
            if (context?.Missing is not null) prompt.AppendLine().AppendLine($"Lo que falta en la documentación: {context.Missing}");
            if (verified.Length > 0) prompt.AppendLine().AppendLine("Lo que ya comprobé en la bitácora y los documentos:").Append(verified);
            prompt.AppendLine().AppendLine("Responde breve: qué se hizo y por qué, citando el archivo o el punto de la conversación donde se decidió. Si no lo recuerdas con certeza, dilo.");
        }
        else
        {
            c.SessionCopy = false;
            c.SessionId = session?.SessionId;
            c.Provenance = Provenance.NewSession;
            c.Command = "claude";
            c.Explanation = session is null
                ? "La bitácora de esta tarea no anota el identificador de la sesión de Claude Code que la hizo. Se preparó una sesión nueva de consulta con las referencias disponibles; la aclaración saldrá de lo que Claude lea en esos archivos, no de la memoria de la sesión original."
                : $"La bitácora anota la sesión {session.Value.SessionId}, pero ya no está en este equipo (Claude Code borra las sesiones antiguas, por defecto a los 30 días). Se preparó una sesión nueva de consulta con las referencias disponibles; la aclaración saldrá de lo que Claude lea en esos archivos, no de la memoria de la sesión original.";
            prompt.AppendLine("Consulta puntual sobre trabajo ya hecho en esta carpeta. No tienes la conversación original: responde solo con lo que puedas comprobar en los archivos y di claramente qué parte es una inferencia. No modifiques archivos.");
            prompt.AppendLine();
            if (task is not null) prompt.AppendLine($"Tarea: {task.Title}{(task.Key is null ? "" : $" ({task.Key})")}").AppendLine();
            prompt.AppendLine($"Pregunta: {question}");
            if (context?.Missing is not null) prompt.AppendLine().AppendLine($"Lo que falta en la documentación: {context.Missing}");
            var files = task is null ? [] : indexer.FilesForTask(task).Select(f => f.Path).ToList();
            foreach (var f in files.Where(f => c.References.All(r => !r.StartsWith(f)))) c.References.Add(f);
            if (files.Count > 0) prompt.AppendLine().AppendLine("Archivos relacionados (rutas relativas a esta carpeta):").AppendLine(string.Join(Environment.NewLine, files.Select(f => "- " + f)));
            if (verified.Length > 0) prompt.AppendLine().AppendLine("Lo que ya comprobé:").Append(verified);
            prompt.AppendLine().AppendLine("Responde breve y cita el archivo y la sección de donde sale cada afirmación.");
        }
        c.Prompt = prompt.ToString().Trim();
        return c;
    }

    /// <summary>Guarda la respuesta pegada por el usuario como aclaración reutilizable, con fecha, tarea y procedencia.</summary>
    public Clarification SaveAnswer(Consultation c, string answer)
    {
        var item = new Clarification
        {
            TaskId = c.TaskId, Question = c.Question, Answer = answer.Trim(), Provenance = c.Provenance,
            SessionId = c.SessionCopy ? c.SessionId : null, RefsJson = JsonSerializer.Serialize(c.References, JsonDefaults.Options),
        };
        clarifications.Add(item);
        return item;
    }

    /// <summary>
    /// Abre una terminal con el comando en la carpeta indicada. La pregunta no se pasa por la línea
    /// de comandos: el usuario la pega. Devuelve false si Claude Code no está instalado.
    /// </summary>
    public static bool OpenTerminal(string command, string workingDirectory)
    {
        if (ClaudeCli.Find() is null) return false;
        try
        {
            var dir = Directory.Exists(workingDirectory) ? workingDirectory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = true, WorkingDirectory = dir };
            psi.ArgumentList.Add("-NoExit");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(command);
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"No se pudo abrir la terminal: {ex.Message}");
            return false;
        }
    }

    // ---------- Analizar una reunión con Claude ----------

    /// <summary>
    /// Copia a una carpeta aparte exactamente lo que el usuario eligió compartir (transcripción,
    /// resumen local y capturas seleccionadas) y prepara la petición para una sesión separada.
    /// </summary>
    public SharePackage PrepareMeetingShare(long meetingId, bool includeTranscript, bool includeLocalSummary, IEnumerable<long> captureIds, bool useOpus)
    {
        var meeting = meetings.Get(meetingId) ?? throw new ArgumentException("La reunión no existe.");
        var folder = Path.Combine(paths.Share, $"reunion-{meetingId}-{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(folder);
        var package = new SharePackage { MeetingId = meetingId, Folder = folder };

        if (includeTranscript)
        {
            var file = Path.Combine(folder, "transcripcion.md");
            File.WriteAllText(file, MeetingAnalyzer.TranscriptMarkdown(meeting, meetings.Segments(meetingId)), Encoding.UTF8);
            package.Files.Add(new ShareFile("transcripcion.md", file, new FileInfo(file).Length, "Transcripción completa con marcas de tiempo"));
        }
        if (includeLocalSummary && meetings.Analyses(meetingId).FirstOrDefault(a => a.Summary is not null) is { Summary: { } summary })
        {
            var file = Path.Combine(folder, "resumen-local.json");
            File.WriteAllText(file, JsonSerializer.Serialize(summary, JsonDefaults.Indented), Encoding.UTF8);
            package.Files.Add(new ShareFile("resumen-local.json", file, new FileInfo(file).Length, "Resumen generado en el equipo"));
        }
        var selected = captureIds.ToHashSet();
        foreach (var capture in meetings.Captures(meetingId).Where(c => selected.Contains(c.Id) && File.Exists(c.Path)))
        {
            var name = $"captura-{TimeFormat.Clock(capture.T).Replace(':', '.')}.png";
            var file = Path.Combine(folder, "capturas", name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.Copy(capture.Path, file, overwrite: true);
            package.Files.Add(new ShareFile("capturas/" + name, file, new FileInfo(file).Length, $"Captura del minuto {TimeFormat.Clock(capture.T)}"));
        }

        var prompt = new StringBuilder();
        prompt.AppendLine($"Analiza la reunión «{meeting.Title}». En esta carpeta está solo lo que decidí compartir:");
        foreach (var f in package.Files) prompt.AppendLine($"- {f.Name}: {f.Description}");
        prompt.AppendLine();
        prompt.AppendLine("Quiero: (1) acuerdos y decisiones, cada uno con su minuto [mm:ss]; (2) asuntos que quedaron pendientes; " +
                          "(3) tareas propuestas, indicando responsable y plazo solo si se dicen en la reunión; (4) riesgos o contradicciones que notes.");
        prompt.AppendLine("Cita siempre el minuto de la transcripción. No modifiques ni crees archivos.");
        package.Prompt = prompt.ToString().Trim();
        package.Command = useOpus ? "claude --model opus" : "claude";
        return package;
    }

    /// <summary>Guarda el análisis que el usuario pegó desde su sesión de Claude.</summary>
    public MeetingAnalysis SaveMeetingAnalysis(long meetingId, string text, bool opus)
    {
        var analysis = new MeetingAnalysis { MeetingId = meetingId, Origin = AnalysisOrigin.Claude, Model = opus ? "opus" : null, RawText = text.Trim() };
        meetings.AddAnalysis(analysis);
        return analysis;
    }

    /// <summary>Borra los paquetes preparados para compartir (copias temporales).</summary>
    public void CleanShareFolder()
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(paths.Share)) Directory.Delete(dir, true);
        }
        catch (Exception ex) { Log.Warn($"No se pudo limpiar la carpeta de compartir: {ex.Message}"); }
    }
}
