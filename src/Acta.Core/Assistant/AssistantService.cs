using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Acta.Core.Ai;
using Acta.Core.Capture;
using Acta.Core.Data;
using Acta.Core.Indexing;
using Acta.Core.Meetings;
using Acta.Core.Tasks;

namespace Acta.Core.Assistant;

/// <summary>
/// El asistente del chat. Cada mensaje del usuario lanza un trabajo en segundo plano (respuesta,
/// borrador, extractos o clip) vinculado a ese mensaje, de modo que se puede seguir escribiendo o
/// hablando mientras termina. Busca primero en la bitácora, los documentos, los entregables, las
/// reuniones vinculadas y las aclaraciones guardadas, y siempre cita de dónde sale cada dato.
/// </summary>
public sealed partial class AssistantService(
    ChatRepository chat, TaskRepository tasks, MeetingRepository meetings, WorkFolderIndexer indexer,
    SearchService search, OllamaClient ollama, SettingsStore settings, MediaTools media)
{
    private readonly ConcurrentDictionary<long, Task> _jobs = new();

    /// <summary>Un mensaje se añadió o cambió (incluye el texto que va llegando del modelo).</summary>
    public event Action<ChatMessage>? MessageChanged;

    /// <summary>Espera a que terminen los trabajos en curso (lo usan las pruebas).</summary>
    public Task WhenIdleAsync() => Task.WhenAll(_jobs.Values.ToArray());

    public bool IsBusy => !_jobs.IsEmpty;

    // =====================================================================
    //  Entrada
    // =====================================================================

    /// <summary>
    /// Registra el mensaje del usuario y arranca el trabajo correspondiente. Devuelve enseguida
    /// (mensaje del usuario, marcador del resultado en curso).
    /// </summary>
    public (ChatMessage User, ChatMessage Reply) Send(long threadId, string text, string via = "texto")
    {
        var user = chat.Add(new ChatMessage { ThreadId = threadId, Role = "usuario", Text = text.Trim(), Via = via });
        MessageChanged?.Invoke(user);

        var intent = Classify(threadId, user);
        var reply = chat.Add(new ChatMessage
        {
            ThreadId = threadId, Role = "asistente", Text = "", ReplyTo = user.Id, State = MessageState.Working,
            Kind = intent switch { Intent.Draft or Intent.Revision => MessageKind.Draft, Intent.Excerpts or Intent.Captures => MessageKind.Excerpts, Intent.Clip => MessageKind.Clip,
                Intent.TaskStatus or Intent.Choice => MessageKind.Action, Intent.Unclear => MessageKind.Notice, _ => MessageKind.Answer },
        });
        MessageChanged?.Invoke(reply);

        var job = Task.Run(async () =>
        {
            try
            {
                switch (intent)
                {
                    case Intent.Draft: await DraftAsync(threadId, user, reply); break;
                    case Intent.Revision: await ReviseDraftAsync(threadId, user, reply); break;
                    case Intent.Excerpts: await ExcerptsAsync(threadId, user, reply, wantCaptures: false); break;
                    case Intent.Captures: await ExcerptsAsync(threadId, user, reply, wantCaptures: true); break;
                    case Intent.Clip: await ClipAsync(threadId, user, reply); break;
                    case Intent.Board: BoardAnswer(user, reply); break;
                    case Intent.TaskStatus: TaskStatusAnswer(threadId, user, reply); break;
                    case Intent.Choice: ChoiceAnswer(threadId, user, reply); break;
                    case Intent.Unclear: reply.Text = UnclearText; break;
                    case Intent.ClaudeLast: await ClaudeLastAsync(user, reply); break;
                    default:
                        await AnswerAsync(threadId, user, reply);
                        if (BoardStateLine(threadId, user.Text) is { } line) reply.Text = line + "\n\n" + reply.Text;
                        break;
                }
                if (reply.State == MessageState.Working) reply.State = MessageState.Ready;
            }
            catch (Exception ex)
            {
                Log.Error("Fallo en un trabajo del asistente", ex);
                reply.State = MessageState.Error;
                reply.Kind = MessageKind.Notice;
                reply.Text = "No pude completar esto: " + ex.Message;
            }
            Publish(reply);
        });
        _jobs[reply.Id] = job;
        _ = job.ContinueWith(_ => _jobs.TryRemove(reply.Id, out var _));
        return (user, reply);
    }

    private void Publish(ChatMessage m)
    {
        chat.Update(m);
        MessageChanged?.Invoke(m);
    }

    private static void SetData(ChatMessage m, object data) => m.DataJson = JsonSerializer.Serialize(data, JsonDefaults.Options);

    // =====================================================================
    //  Intención
    // =====================================================================

    private enum Intent { Answer, Draft, Revision, Excerpts, Captures, Clip, Board, TaskStatus, Choice, Unclear, ClaudeLast }

    [GeneratedRegex(@"\b(prepara|preparame|redacta|redactame|escribe|escribeme|haz|hazme|arma|armame|genera|generame)\b.*\b(mensaje|correo|email|mail|nota|comunicado|respuesta para)\b")]
    private static partial Regex DraftRegex();

    [GeneratedRegex(@"\b(hazlo|hacelo|ponlo|dejalo|mas corto|mas breve|mas largo|mas formal|mas informal|mas directo|acorta|acortalo|resumelo|usa la|usa el|utiliza la|cambia|quita|sin la captura|otra captura|primera captura|segunda captura|tercera captura|agrega|anade|menciona)\b")]
    private static partial Regex RevisionRegex();

    [GeneratedRegex(@"\b(clip|recorte|recorta|recortame|fragmento de (video|la grabacion)|trozo de (video|la grabacion)|video de cuando|video donde|pedazo de video)\b")]
    private static partial Regex ClipRegex();

    [GeneratedRegex(@"\b(captura|capturas|pantallazo|pantallazos|imagen|screenshot)\b")]
    private static partial Regex CaptureWordRegex();

    [GeneratedRegex(@"\b(que se dijo|que dijeron|que dijo|que dijimos|donde se dijo|cuando se dijo|la cita|una cita|cita textual|extracto|extractos|textual|literal|transcripcion|en que minuto|en que momento|minuto exacto)\b")]
    private static partial Regex ExcerptRegex();

    /// <summary>Preguntas sobre el propio tablero («¿qué tareas tengo?», «¿están cargadas las tareas de la bitácora?»).</summary>
    [GeneratedRegex(@"\b(en|del|al) tablero\b|\btareas? (ya )?(estan )?(cargad|importad)|\b(que|cuales|cuantas) tareas (tengo|me quedan|tengo pendientes|hay pendientes|pendientes tengo|tengo abiertas)\b|\bmis tareas\b")]
    private static partial Regex BoardRegex();

    private Intent Classify(long threadId, ChatMessage user)
    {
        var n = SpanishText.Normalize(user.Text);
        if (DraftRegex().IsMatch(n)) return Intent.Draft;
        var lastAssistant = chat.Messages(threadId).LastOrDefault(m => m.Role == "asistente" && m.Id < user.Id && m.State == MessageState.Ready);
        if (PendingChoice(lastAssistant) is not null && n.Length < 60 && ChoiceReplyRegex().IsMatch(n.Trim())) return Intent.Choice;
        if (lastAssistant?.Kind == MessageKind.Draft && RevisionRegex().IsMatch(n) && n.Length < 160) return Intent.Revision;
        if (ClaudeLastRegex().IsMatch(n.Replace("¿", "").Trim())) return Intent.ClaudeLast;
        if (TaskStatusCommand.LooksLikeStatusChange(user.Text)) return Intent.TaskStatus;
        if (BoardRegex().IsMatch(n)) return Intent.Board;
        if (BareCommandRegex().IsMatch(n.Trim())) return Intent.Unclear;
        if (ClipRegex().IsMatch(n)) return Intent.Clip;
        if (CaptureWordRegex().IsMatch(n) && Regex.IsMatch(n, @"\b(muestra|muestrame|ensena|ensename|dame|busca|buscame|ver|donde|cuando|pasame|trae)\b")) return Intent.Captures;
        if (ExcerptRegex().IsMatch(n)) return Intent.Excerpts;
        return Intent.Answer;
    }

    // =====================================================================
    //  El tablero
    // =====================================================================

    /// <summary>Responde con lo que hay en el tablero y con lo que la bitácora todavía propone añadir.</summary>
    private void BoardAnswer(ChatMessage user, ChatMessage reply)
    {
        var all = tasks.All();
        var open = all.Where(t => t.Status != TaskState.Done).ToList();
        List<TaskSuggestion> suggested;
        try { suggested = indexer.SuggestTasks(all, settings.Current.IgnoredTaskSuggestions); }
        catch { suggested = []; }
        var pending = suggested.Count(x => x.Task.Status != TaskState.Done);

        var sb = new StringBuilder();
        if (all.Count == 0) sb.AppendLine("El tablero está vacío: todavía no se ha añadido ninguna tarea.");
        else
        {
            sb.AppendLine($"En el tablero hay {Plural(open.Count, "tarea abierta", "tareas abiertas")}" + (all.Count > open.Count ? $" y {Plural(all.Count - open.Count, "hecha", "hechas")}." : "."));
            foreach (var t in open.Take(8)) sb.AppendLine($"• {(t.Key is null ? "" : t.Key + " · ")}{t.Title} ({t.Status})");
            if (open.Count > 8) sb.AppendLine($"… y {open.Count - 8} más.");
        }
        sb.AppendLine();
        if (suggested.Count > 0)
            sb.Append($"En tu bitácora y en el contexto del proyecto encontré {Plural(suggested.Count, "tarea que no está", "tareas que no están")} en el tablero" +
                      (pending < suggested.Count ? $" ({pending} sin terminar)" : "") + ". No se cargan solas: revísalas en el Tablero con «Revisar y añadir…».");
        else if (indexer.Files().Any(f => f.Kind == FileKind.Journal))
            sb.Append("No encontré más tareas en tu bitácora para proponer. Las reconozco cuando están como casillas «- [ ]», en una lista bajo «Pendientes» o «Próximos pasos», en una tabla con columna «Estado» o con el campo «tarea:» en el encabezado de la entrada.");
        else
            sb.Append("Tu carpeta de trabajo no tiene entradas en «.bitacora», así que no hay tareas que proponer desde ahí.");
        reply.Text = sb.ToString().Trim();
        SetData(reply, new AnswerData { Question = user.Text });
    }

    // ---------- Lo último que respondió Claude Code ----------

    /// <summary>«Léeme lo último que respondió Claude», «resúmeme la última respuesta de Claude», «¿qué acaba de decir Claude?».</summary>
    // El dictado escribe «Claude» de muchas maneras: cloude, claud, cloud, clod, clode, klaude…
    private const string ClaudeName = @"\b[ck]l(?:au|ou|aw|o)de?\b";

    [GeneratedRegex(ClaudeName + @".*\b(ultim[oa]s?|recien|acaba de|ahora mismo)\b|\b(ultim[oa]s?|recien|acaba de)\b.*" + ClaudeName + @"|^(por favor,? )?(lee|leeme|leer|resume|resumeme|resumir)\b(?!.*\b(sobre|acerca)\b).*" + ClaudeName)]
    private static partial Regex ClaudeLastRegex();

    /// <summary>Quita el formato de Markdown para que el texto se lea bien en pantalla y en voz alta.</summary>
    public static string PlainText(string markdown)
    {
        var t = markdown.Replace("\r", "");
        t = Regex.Replace(t, @"```[\s\S]*?```", " (bloque de código omitido) ");
        t = Regex.Replace(t, @"^\s*\|?[\s:\-|]+\|?\s*$", "", RegexOptions.Multiline);          // separadores de tabla
        t = Regex.Replace(t, @"^\s*\|(.+?)\|?\s*$", m => string.Join(", ", m.Groups[1].Value.Split('|').Select(c => c.Trim()).Where(c => c.Length > 0)) + ".", RegexOptions.Multiline);
        t = Regex.Replace(t, @"^\s{0,3}#{1,6}\s*(.+)$", "$1.", RegexOptions.Multiline);
        t = Regex.Replace(t, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
        t = Regex.Replace(t, @"(\*\*|__|~~|`)", "");
        t = Regex.Replace(t, @"^\s*[-*+]\s+", "• ", RegexOptions.Multiline);
        t = Regex.Replace(t, @"\.\.(?=\s|$)", ".");
        return Regex.Replace(t, @"\n{3,}", "\n\n").Trim();
    }

    private async Task ClaudeLastAsync(ChatMessage user, ChatMessage reply)
    {
        try { await indexer.ScanAsync(); } catch (Exception ex) { Log.Warn("Conversaciones de Claude Code: " + ex.Message); }
        if (indexer.LatestSessionAnswer() is not { } last)
        {
            reply.Kind = MessageKind.Notice;
            reply.Text = settings.Current.ReadClaudeSessions
                ? "No encontré conversaciones de Claude Code de tu carpeta de trabajo en este equipo."
                : "La lectura de las conversaciones de Claude Code está desactivada. Se activa en Ajustes › Carpetas.";
            return;
        }
        var n = SpanishText.Normalize(user.Text);
        var when = last.Locator.Replace("respuesta del ", "");
        var plain = PlainText(last.Text);
        var wantsSummary = Regex.IsMatch(n, @"\b(resum|en corto|breve|en pocas palabras|lo importante|lo principal)");
        var wantsAll = !wantsSummary && Regex.IsMatch(n, @"\b(complet[oa]|enter[oa]|tod[oa]|literal|tal cual|palabra por palabra)\b|^(por favor,? )?(lee|leeme|leer)\b");
        var data = new AnswerData { Question = user.Text };
        data.Sources.Add(new SourceRef
        {
            N = 1, Kind = FileKind.Session, Class = ChunkClass.Other, FilePath = last.File.Path, SourceType = ChunkSource.File, SourceId = last.File.Id,
            Citation = $"Conversación con Claude Code{(string.IsNullOrWhiteSpace(last.File.Meta.Title) ? "" : $" «{SpanishText.Truncate(last.File.Meta.Title!, 60)}»")}, {last.Locator}",
            Excerpt = SpanishText.Truncate(plain, 320),
        });

        string body;
        var model = settings.Current.ChatModel;
        if (!wantsAll && plain.Length > 900 && !string.IsNullOrEmpty(model) && await ollama.IsRunningAsync())
        {
            // Una respuesta larga se cuenta en corto con el modelo local; la completa sigue a un clic en la fuente.
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var source = plain.Length > 12000 ? plain[..12000] : plain;
            var summary = OllamaClient.StripThinking(await ollama.ChatAsync(model,
                [new("system", "Resumes en español, con fidelidad y sin inventar nada, la respuesta que dio un asistente de programación. Di primero la conclusión y luego los puntos concretos (números, nombres, qué falta). Máximo 8 frases, en texto corrido, sin Markdown."),
                 new("user", source)], maxTokens: 500, temperature: 0.2, ct: cts.Token)).Trim();
            if (summary.Length > 0) { body = "En resumen: " + summary + " [1]\n\nEs un resumen; pulsa la fuente para ver o escuchar la respuesta completa, o pídeme «léemela completa»."; data.UsedModel = true; }
            else body = SpanishText.Truncate(plain, 1500) + " [1]";
        }
        else if (wantsAll || plain.Length <= 1500) body = plain + " [1]";
        else body = SpanishText.Truncate(plain, 1500) + " [1]\n\nLa respuesta sigue. Pulsa la fuente para verla o escucharla entera, o pídeme «léemela completa».";

        reply.Text = $"Lo último que respondió Claude ({when}):\n\n{body}";
        SetData(reply, data);
    }

    // ---------- Cambios de estado dichos en el chat ----------

    [GeneratedRegex(@"^(si|claro|hazlo|hacelo|dale|ok|okay|vale|de acuerdo|adelante|correcto|confirmo|confirmado|procede|exacto|es[ae]|eso|no|cancela|cancelar|ningun[ao]|dejalo|(?:(?:la|el) )?(?:primer[ao]?|segund[ao]|tercer[ao]?|cuart[ao]|ultim[ao])|[1-4])\b")]
    private static partial Regex ChoiceReplyRegex();

    [GeneratedRegex(@"^(hazlo|hacelo|hazlo ya|dale|procede|adelante|ejecutalo|si|ok|okay|vale)[\s.,!]*(por favor)?[\s.,!]*$")]
    private static partial Regex BareCommandRegex();

    private const string UnclearText =
        "¿Qué quieres que haga? Dime la tarea y el cambio, por ejemplo «el control 10.3.3 ya está terminado» o, con la tarea abierta, «márcala como en curso». " +
        "También puedo crear tareas, preparar un mensaje o buscar en tus documentos y reuniones.";

    private static TaskActionData? PendingChoice(ChatMessage? m) =>
        m is { Kind: MessageKind.Action } && m.Data<TaskActionData>() is { Choices.Count: > 0 } data ? data : null;

    private static string StatePhrase(string status) => status switch
    {
        TaskState.Done => "como hecha", TaskState.Blocked => "como bloqueada", TaskState.Pending => "como pendiente", _ => "en curso",
    };

    private static string Quote(string title) => "«" + SpanishText.Truncate(title, 80) + "»";

    /// <summary>
    /// «¿El control 10.3.3 ya está terminado?»: además de lo que digan los documentos, se dice cómo figura
    /// en el tablero. Una pregunta nunca cambia el estado.
    /// </summary>
    private string? BoardStateLine(long threadId, string question)
    {
        if (!question.Contains('?')) return null;
        var request = TaskStatusCommand.Parse(question.Replace("?", "").Replace("¿", ""), tasks.All(), TaskOf(threadId));
        if (request is not { Targets.Count: 1 }) return null;
        var task = request.Targets[0];
        return $"En el tablero, {Quote(task.Title)} figura como {task.Status}." +
               (task.Status == request.Status ? "" : " Si ya cambió, dímelo como afirmación (por ejemplo «ya está terminado») y lo actualizo.");
    }

    /// <summary>«El control 10.3.3 ya está terminado», «márcala como hecha»: cambia el estado en el tablero y lo dice.</summary>
    private void TaskStatusAnswer(long threadId, ChatMessage user, ChatMessage reply)
    {
        var request = TaskStatusCommand.Parse(user.Text, tasks.All(), TaskOf(threadId));
        if (request is null) { reply.Kind = MessageKind.Notice; reply.Text = UnclearText; return; }
        FillAction(reply, request.Status, request.Targets, request.Candidates, request.Missing);
    }

    /// <summary>Respuesta («sí», «la segunda», «no») a la pregunta de a qué tarea aplicar el cambio.</summary>
    private void ChoiceAnswer(long threadId, ChatMessage user, ChatMessage reply)
    {
        var asked = chat.Messages(threadId).LastOrDefault(m => m.Role == "asistente" && m.Id < user.Id && m.State == MessageState.Ready);
        var data = PendingChoice(asked);
        var n = SpanishText.Normalize(user.Text).Trim();
        reply.Kind = MessageKind.Notice;
        if (asked is null || data is null) { reply.Text = UnclearText; return; }
        if (Regex.IsMatch(n, @"^(no|cancela|cancelar|ningun[ao]|dejalo)\b"))
        {
            data.Choices.Clear();
            SetData(asked, data);
            Publish(asked);
            reply.Text = "De acuerdo, queda todo como estaba.";
            return;
        }
        int? index = Regex.Match(n, @"\b(primer|segund|tercer|cuart|ultim)|^([1-4])\b") switch
        {
            { Success: true } m when m.Groups[2].Success => int.Parse(m.Groups[2].Value) - 1,
            { Success: true } m => m.Groups[1].Value switch { "primer" => 0, "segund" => 1, "tercer" => 2, "cuart" => 3, _ => data.Choices.Count - 1 },
            _ => data.Choices.Count == 1 ? 0 : null,
        };
        if (index is not { } i || i >= data.Choices.Count || tasks.Get(data.Choices[i].TaskId) is not { } task)
        {
            reply.Text = "Dime cuál: «la primera», «la segunda»… o pulsa su botón.";
            return;
        }
        data.Choices.Clear();
        SetData(asked, data);
        Publish(asked);
        reply.Kind = MessageKind.Action;
        FillAction(reply, data.Status, [task], [], []);
    }

    /// <summary>Aplica el estado a las tareas identificadas y redacta lo ocurrido; lo dudoso queda como opciones.</summary>
    private void FillAction(ChatMessage message, string status, IReadOnlyList<TaskItem> targets, IReadOnlyList<TaskItem> candidates, IReadOnlyList<string> missing)
    {
        var data = new TaskActionData { Status = status };
        var same = new List<TaskItem>();
        foreach (var target in targets)
        {
            if (tasks.Get(target.Id) is not { } task) continue;
            if (task.Status == status) { same.Add(task); continue; }
            data.Changes.Add(new TaskChange { TaskId = task.Id, Title = task.Title, Previous = task.Status });
            task.Status = status;
            tasks.Save(task);
        }

        var verb = status == TaskState.Done ? "Marqué" : "Dejé";
        var sb = new StringBuilder();
        if (data.Changes.Count == 1)
            sb.AppendLine($"{verb} {Quote(data.Changes[0].Title)} {StatePhrase(status)} (estaba {data.Changes[0].Previous}).");
        else if (data.Changes.Count > 1)
        {
            sb.AppendLine($"{verb} {data.Changes.Count} tareas {StatePhrase(status)}{(status == TaskState.InProgress ? "" : "s")}:");
            foreach (var c in data.Changes) sb.AppendLine($"• {Quote(c.Title)} (estaba {c.Previous})");
        }
        foreach (var t in same) sb.AppendLine($"{Quote(t.Title)} ya estaba {status}; no cambié nada.");
        foreach (var id in missing) sb.AppendLine($"No encontré en el tablero ninguna tarea «{id}».");
        if (candidates.Count > 0)
        {
            data.Choices.AddRange(candidates.Select(t => new TaskChoice { TaskId = t.Id, Title = t.Title, Current = t.Status }));
            sb.AppendLine(candidates.Count == 1
                ? $"No estoy seguro de a qué tarea te refieres. ¿Es {Quote(candidates[0].Title)}? Responde «sí» o pulsa el botón y la dejo {StatePhrase(status)}."
                : $"Hay varias tareas que coinciden. ¿Cuál dejo {StatePhrase(status)}? Pulsa una o responde «la primera», «la segunda»…");
        }
        if (sb.Length == 0)
            sb.AppendLine("No encontré en el tablero la tarea a la que te refieres. Nómbrala por su título o su número, o ábrela y dímelo en su chat.");
        if (status == TaskState.Done && data.Changes.Count > 0)
            sb.AppendLine("Las tareas hechas se ocultan del tablero; se ven con «Mostrar hechas».");
        message.Text = sb.ToString().Trim();
        SetData(message, data);
    }

    /// <summary>El usuario eligió con un botón a qué tarea aplicar el cambio que había quedado en duda.</summary>
    public void ChooseTask(long messageId, long taskId)
    {
        if (chat.Get(messageId) is not { } message || PendingChoice(message) is not { } data) return;
        if (data.Choices.All(c => c.TaskId != taskId) || tasks.Get(taskId) is not { } task) return;
        FillAction(message, data.Status, [task], [], []);
        Publish(message);
    }

    /// <summary>Devuelve las tareas al estado que tenían antes del cambio hecho desde el chat.</summary>
    public void UndoTaskAction(long messageId)
    {
        if (chat.Get(messageId) is not { } message || message.Data<TaskActionData>() is not { Undone: false, Changes.Count: > 0 } data) return;
        foreach (var change in data.Changes)
        {
            if (tasks.Get(change.TaskId) is not { } task) continue;
            task.Status = change.Previous;
            tasks.Save(task);
        }
        data.Undone = true;
        message.Text = message.Text.Replace("\nLas tareas hechas se ocultan del tablero; se ven con «Mostrar hechas».", "").Replace("\r", "") + "\n" +
                       (data.Changes.Count == 1 ? $"Deshecho: vuelve a estar {data.Changes[0].Previous}." : "Deshecho: las tareas vuelven a su estado anterior.");
        SetData(message, data);
        Publish(message);
    }

    private static string Plural(int n, string one, string many) => n == 1 ? "1 " + one : $"{n} {many}";

    // =====================================================================
    //  Alcance de la búsqueda
    // =====================================================================

    /// <summary>La tarea del hilo (cada tarea tiene su propio hilo; el hilo general no tiene tarea).</summary>
    private TaskItem? TaskOf(long threadId) => chat.GetThread(threadId)?.TaskId is { } id ? tasks.Get(id) : null;

    private static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && SpanishText.Normalize(a) == SpanishText.Normalize(b);

    /// <summary>Reuniones vinculadas a la tarea: por la propia tarea o por su cliente, proyecto o incidente.</summary>
    private List<Meeting> MeetingsFor(TaskItem? task)
    {
        var all = meetings.All();
        if (task is null) return all;
        var linked = all.Where(m => m.TaskId == task.Id || (task.ParentId is not null && m.TaskId == task.ParentId) ||
                                    Same(task.Incident, m.Incident) || Same(task.Client, m.Client) || Same(task.Project, m.Project)).ToList();
        return linked;
    }

    private SearchScope? ScopeFor(TaskItem? task)
    {
        if (task is null) return null;
        var scope = new SearchScope { TaskId = task.Id };
        foreach (var f in indexer.FilesForTask(task, tasks.Files(task.Id))) scope.FileIds.Add(f.Id);
        foreach (var child in tasks.Children(task.Id))
            foreach (var f in indexer.FilesForTask(child, tasks.Files(child.Id))) scope.FileIds.Add(f.Id);
        foreach (var m in MeetingsFor(task)) scope.MeetingIds.Add(m.Id);
        return scope;
    }

    // =====================================================================
    //  Respuestas con citas
    // =====================================================================

    private static string? PreferredClass(string normalized)
    {
        if (Regex.IsMatch(normalized, @"\b(por que|porque se|para que se|razon|motivo|justificacion|a que se debe|con que criterio)\b")) return ChunkClass.Reason;
        if (Regex.IsMatch(normalized, @"\b(que se pidio|que pidio|que pidieron|que solicito|que nos pidieron|cual era el encargo|que se solicito|que queria)\b")) return ChunkClass.Requested;
        if (Regex.IsMatch(normalized, @"\b(que cambio|que se cambio|que se hizo|que hicimos|que hiciste|que hicieron|como quedo|que se modifico|que se entrego)\b")) return ChunkClass.Done;
        return null;
    }

    /// <summary>Una repregunta («¿Por qué se hizo así?») apenas tiene contenido propio: depende de la anterior.</summary>
    private static bool IsFollowUp(string text)
    {
        var n = SpanishText.Normalize(text);
        var content = SpanishText.Keywords(n).Where(k => k is not ("asi" or "eso" or "esto" or "esa" or "ese" or "ello" or "razon" or "motivo" or "cambio" or "cambios" or "decidio" or "decision")).ToList();
        return content.Count <= 1 || (content.Count <= 2 && Regex.IsMatch(n, @"\b(asi|eso|esto|ese|esa|aquello|lo mismo)\b"));
    }

    private static string ClassLabel(string c) => c switch
    {
        ChunkClass.Requested => "lo que se pidió",
        ChunkClass.Done => "lo que se hizo",
        ChunkClass.Reason => "la razón documentada",
        _ => "contexto",
    };

    private static SourceRef ToRef(SearchHit h, int n, string query) => new()
    {
        N = n, Citation = h.Citation, Kind = h.SourceKind, Excerpt = BestExcerpt(h.Chunk.Text, query, 320, onlyRelated: h.Chunk.SourceType == ChunkSource.Meeting),
        Class = h.Chunk.SourceType == ChunkSource.Clarification ? ChunkClass.Reason : h.Chunk.Class,
        FilePath = h.FilePath, Page = h.Chunk.Page, MeetingId = h.MeetingId, T = h.Chunk.T,
        ChunkId = h.Chunk.Id, SourceType = h.Chunk.SourceType, SourceId = h.Chunk.SourceId,
    };

    /// <summary>Las frases del fragmento que mejor responden a la consulta.</summary>
    /// <param name="onlyRelated">
    /// En una transcripción la frase siguiente puede ser de otro tema (o la despedida): solo se añaden
    /// las que también tratan de lo que se busca. En un documento, el párrafo sigue siendo el contexto.
    /// </param>
    internal static string BestExcerpt(string text, string query, int max, bool onlyRelated = false)
    {
        var stems = SpanishText.Keywords(query).Select(SpanishText.Stem).ToList();
        var sentences = SpanishText.Sentences(text);
        if (sentences.Count == 0) return SpanishText.Truncate(text, max);
        // La frase que nombra justo lo preguntado («10.1.2.a», «punto B») manda sobre las que solo comparten palabras.
        var labels = SearchService.Labels(query);
        var scored = sentences.Select((s, i) => (Text: s, Index: i,
            Score: stems.Count(st => SpanishText.Normalize(s).Contains(st)) + (labels.Any(l => SpanishText.Normalize(s).Contains(l)) ? 10 : 0))).ToList();
        var best = scored.OrderByDescending(x => x.Score).ThenBy(x => x.Index).First();
        var sb = new StringBuilder(best.Text);
        for (var i = best.Index + 1; i < sentences.Count && sb.Length + sentences[i].Length < max; i++)
        {
            if (onlyRelated && scored[i].Score == 0) break;
            sb.Append(' ').Append(sentences[i]);
        }
        return SpanishText.Truncate(sb.ToString(), max);
    }

    private async Task AnswerAsync(long threadId, ChatMessage user, ChatMessage reply)
    {
        var task = TaskOf(threadId);
        var history = chat.Messages(threadId).Where(m => m.Id < user.Id).ToList();
        var previousAnswer = history.LastOrDefault(m => m is { Role: "asistente", Kind: MessageKind.Answer, State: MessageState.Ready });
        var previousQuestion = previousAnswer is null ? null : history.LastOrDefault(m => m.Id == previousAnswer.ReplyTo);
        var previousData = previousAnswer?.Data<AnswerData>();

        var normalized = SpanishText.Normalize(user.Text);
        var prefer = PreferredClass(normalized);
        var followUp = previousQuestion is not null && IsFollowUp(user.Text);
        var query = followUp ? previousQuestion!.Text + " " + user.Text : user.Text;

        var scope = ScopeFor(task) ?? new SearchScope();
        scope.PreferClass = prefer;
        var hits = search.Search(query, scope, 8);

        // Repregunta: se miran primero los mismos documentos de la respuesta anterior.
        if (followUp && previousData is not null)
        {
            var extra = new List<SearchHit>();
            foreach (var src in previousData.Sources.GroupBy(s => (s.SourceType, s.SourceId)).Take(3))
                extra.AddRange(search.ChunksOf(src.Key.SourceType, src.Key.SourceId, prefer));
            // Las aclaraciones guardadas de esta tarea también cuentan como razón documentada.
            hits = extra.Concat(hits).GroupBy(h => h.Chunk.Id).Select(g => g.First()).Take(8).ToList();
        }

        var sources = hits.Take(6).Select((h, i) => ToRef(h, i + 1, query)).ToList();
        var data = new AnswerData { Question = user.Text, Sources = sources };

        var hasReason = sources.Any(s => s.Class == ChunkClass.Reason);
        var reasonMissing = prefer == ChunkClass.Reason && !hasReason;
        if (sources.Count == 0)
        {
            data.Missing = "No hay nada sobre esto en la bitácora, los documentos, los entregables, las reuniones ni las aclaraciones guardadas.";
            data.OfferClaude = task is not null;
            reply.Text = "No encontré información sobre esto en las fuentes locales" + (task is null ? "." : $" de la tarea «{task.Title}».");
            SetData(reply, data);
            return;
        }
        if (reasonMissing)
        {
            data.Missing = "La razón no está documentada en la bitácora, los documentos ni las reuniones.";
            var known = sources.Where(s => s.Class is ChunkClass.Done or ChunkClass.Requested).Select(s => ClassLabel(s.Class)).Distinct().ToList();
            data.Verified = known.Count > 0 ? "Sí pude comprobar " + string.Join(" y ", known) + "." : "Encontré fuentes relacionadas, pero ninguna explica el motivo.";
            data.OfferClaude = true;
        }

        var model = settings.Current.ChatModel;
        if (!string.IsNullOrEmpty(model) && await ollama.IsRunningAsync())
        {
            try
            {
                await AnswerWithModelAsync(model, task, user, reply, data, history, reasonMissing);
                data.UsedModel = true;
            }
            catch (Exception ex)
            {
                Log.Warn($"El modelo no respondió; se muestran los extractos: {ex.Message}");
                reply.Text = ExtractiveAnswer(data, reasonMissing, prefer);
            }
        }
        else reply.Text = ExtractiveAnswer(data, reasonMissing, prefer);

        SetData(reply, data);
    }

    private async Task AnswerWithModelAsync(string model, TaskItem? task, ChatMessage user, ChatMessage reply, AnswerData data,
        List<ChatMessage> history, bool reasonMissing)
    {
        var system = new StringBuilder("""
            Eres el asistente local de un tablero de trabajo. Respondes en español, de forma breve y directa (máximo 6 frases).
            Usa SOLO las fuentes numeradas que se te dan. Cita cada dato con el número de su fuente entre corchetes, por ejemplo [2].
            Cuando aplique, distingue con claridad: lo que se pidió, lo que se hizo y la razón documentada (cada fuente indica su tipo).
            Si la pregunta pide un dato que ninguna fuente contiene, di qué sí pudiste comprobar y termina con una línea aparte que empiece por «FALTA:» describiendo ese dato. Si las fuentes responden la pregunta, no escribas esa línea.
            No inventes motivos, fechas ni detalles que no estén en las fuentes.
            """);
        if (reasonMissing)
            system.Append("\nIMPORTANTE: ninguna fuente documenta el motivo o la razón. No lo deduzcas ni lo supongas: explica qué se hizo según las fuentes y di que la razón no está documentada.");

        var prompt = new StringBuilder();
        if (task is not null) prompt.AppendLine($"Tarea abierta: {task.Title}{(task.Client is null ? "" : $" (cliente: {task.Client})")}").AppendLine();
        prompt.AppendLine("Fuentes:");
        foreach (var s in data.Sources)
            prompt.AppendLine($"[{s.N}] ({s.Kind} · {ClassLabel(s.Class)}) {s.Citation}: {s.Excerpt}");
        var recent = history.Where(m => m.Kind is MessageKind.Text or MessageKind.Answer && m.State == MessageState.Ready).TakeLast(4).ToList();
        if (recent.Count > 0)
        {
            prompt.AppendLine().AppendLine("Conversación previa:");
            foreach (var m in recent) prompt.AppendLine($"{(m.Role == "usuario" ? "Usuario" : "Asistente")}: {SpanishText.Truncate(m.Text, 300)}");
        }
        prompt.AppendLine().Append("Pregunta: ").Append(user.Text);

        var sb = new StringBuilder();
        var lastPublish = Environment.TickCount64;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var full = await ollama.ChatAsync(model, [new("system", system.ToString()), new("user", prompt.ToString())], piece =>
        {
            sb.Append(piece);
            if (Environment.TickCount64 - lastPublish < 120) return;
            lastPublish = Environment.TickCount64;
            reply.Text = OllamaClient.StripThinking(sb.ToString());
            MessageChanged?.Invoke(reply);
        }, maxTokens: 500, ct: cts.Token);

        // El modelo a veces deja «FALTA:» al final del párrafo en vez de en una línea aparte.
        var missingLine = Regex.Match(full, @"\s*\**\bFALTA\b\**\s*:\s*([^\n]+)");
        if (missingLine.Success)
        {
            full = full.Remove(missingLine.Index, missingLine.Length).Trim();
            data.Missing ??= missingLine.Groups[1].Value.Trim().TrimEnd('.') + ".";
            data.OfferClaude = true;
        }
        if (reasonMissing && !SpanishText.Normalize(full).Contains("no esta documentad"))
            full = full.TrimEnd() + "\n\nLa razón no está documentada en las fuentes locales.";
        reply.Text = full.Trim();

        // Se conservan las fuentes citadas; si el modelo no citó ninguna, las tres primeras.
        var cited = Regex.Matches(full, @"\[(\d+)\]").Select(m => int.Parse(m.Groups[1].Value)).ToHashSet();
        data.Sources = cited.Count > 0 ? data.Sources.Where(s => cited.Contains(s.N)).ToList() : data.Sources.Take(3).ToList();
    }

    /// <summary>Respuesta sin modelo: los extractos encontrados, ordenados por lo pedido, lo hecho y la razón.</summary>
    internal static string ExtractiveAnswer(AnswerData data, bool reasonMissing, string? prefer = null)
    {
        var sb = new StringBuilder();
        var classified = data.Sources.Where(s => s.Class != ChunkClass.Other).ToList();
        if (classified.Count > 0)
        {
            // Si se pregunta por el motivo, la razón documentada va primero.
            string[] order = prefer == ChunkClass.Reason
                ? [ChunkClass.Reason, ChunkClass.Requested, ChunkClass.Done]
                : [ChunkClass.Requested, ChunkClass.Done, ChunkClass.Reason];
            foreach (var cls in order)
            {
                var first = classified.FirstOrDefault(s => s.Class == cls);
                if (first is null) continue;
                var label = ClassLabel(cls);
                sb.AppendLine($"{char.ToUpper(label[0])}{label[1..]}: {first.Excerpt} [{first.N}]");
            }
            if (reasonMissing) sb.AppendLine("La razón no está documentada en las fuentes locales.");
        }
        else
        {
            sb.AppendLine("Esto es lo que encontré:");
            foreach (var s in data.Sources.Take(3)) sb.AppendLine($"• {s.Excerpt} [{s.N}]");
            if (reasonMissing) sb.AppendLine("Ninguna de estas fuentes explica el motivo.");
        }
        var shown = Regex.Matches(sb.ToString(), @"\[(\d+)\]").Select(m => int.Parse(m.Groups[1].Value)).ToHashSet();
        data.Sources = data.Sources.Where(s => shown.Contains(s.N)).ToList();
        return sb.ToString().Trim();
    }

    // =====================================================================
    //  Extractos, capturas y clips de reuniones
    // =====================================================================

    /// <summary>Quita de la petición las palabras de mando para quedarse con lo que hay que buscar.</summary>
    private static string Subject(string text)
    {
        var n = SpanishText.Normalize(text);
        n = Regex.Replace(n, @"\b(muestrame|muestra|ensename|ensena|dame|buscame|busca|pasame|trae|quiero|ver|necesito|exporta|exportame|recorta|recortame|saca|sacame|el|la|los|las|un|una|clip|video|fragmento|trozo|captura|capturas|pantallazo|imagen|extracto|extractos|cita|textual|transcripcion|grabacion|reunion|de cuando|donde|cuando|en que minuto|en que momento|minuto exacto|que se dijo|se dijo|que dijeron|que dijimos|se mostro|se muestra|se vio|se ve|mostro|sobre|acerca de|del|de)\b", " ");
        n = Regex.Replace(n, @"[¿?¡!«»"".,;:]", " ");
        return Regex.Replace(n, @"\s+", " ").Trim();
    }

    private List<ExcerptRef> FindExcerpts(string query, TaskItem? task, int limit)
    {
        var scopeMeetings = MeetingsFor(task);
        var scope = new SearchScope { SourceTypes = [ChunkSource.Meeting] };
        foreach (var m in scopeMeetings) scope.MeetingIds.Add(m.Id);
        var hits = search.Search(query, scope, limit * 2);
        var stems = SpanishText.Keywords(query).Select(SpanishText.Stem).ToList();
        var result = new List<ExcerptRef>();
        foreach (var h in hits)
        {
            var meeting = meetings.Get(h.Chunk.SourceId);
            if (meeting is null) continue;
            var start = h.Chunk.T ?? 0;
            // Dentro de la ventana indexada se localiza el segmento concreto, para dar el minuto exacto.
            var window = meetings.Segments(meeting.Id).Where(s => s.Start >= start - 0.5 && s.Start < start + 60).ToList();
            var best = window.Select(s => (Segment: s, Score: stems.Count(st => SpanishText.Normalize(s.Text).Contains(st))))
                .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenBy(x => x.Segment.Start).Select(x => x.Segment).FirstOrDefault();
            if (best is null) continue;
            if (result.Any(r => r.MeetingId == meeting.Id && Math.Abs(r.T - best.Start) < 1)) continue;
            result.Add(new ExcerptRef
            {
                MeetingId = meeting.Id, MeetingTitle = meeting.Title, MeetingDate = meeting.StartedAt, T = best.Start, End = best.End,
                Text = best.Text.Trim(), HasMedia = meeting.HasVideo || meeting.HasAudio,
            });
            if (result.Count >= limit) break;
        }
        return result;
    }

    /// <summary>Capturas cuyo momento o nota coincide con lo que se busca («donde se mostró el error»).</summary>
    private List<CaptureRef> FindCaptures(string query, TaskItem? task, int limit)
    {
        var stems = SpanishText.Keywords(query).Select(SpanishText.Stem).ToList();
        var scored = new List<(CaptureRef Ref, double Score)>();
        foreach (var meeting in MeetingsFor(task))
        {
            var captures = meetings.Captures(meeting.Id).Where(c => File.Exists(c.Path)).ToList();
            if (captures.Count == 0) continue;
            var segments = meetings.Segments(meeting.Id);
            foreach (var c in captures)
            {
                // Cuenta lo que se decía alrededor de la captura, y sobre todo lo cerca que está de la frase
                // que habla de lo que se busca: «donde se mostró el error» es la del momento en que se nombra.
                var window = segments.Where(s => s.End >= c.T - 25 && s.Start <= c.T + 15).ToList();
                var note = SpanishText.Normalize(c.Note);
                var around = SpanishText.Normalize(string.Join(" ", window.Select(s => s.Text)));
                double score = 0;
                if (stems.Count > 0)
                {
                    double nearest = 0;
                    foreach (var s in window)
                    {
                        var norm = SpanishText.Normalize(s.Text);
                        var match = stems.Count(norm.Contains) / (double)stems.Count;
                        if (match == 0) continue;
                        var distance = c.T < s.Start ? s.Start - c.T : c.T > s.End ? c.T - s.End : 0;
                        nearest = Math.Max(nearest, match * (1 - Math.Min(distance, 20) / 20));
                    }
                    score = 0.4 * stems.Count(st => around.Contains(st) || note.Contains(st)) / stems.Count + 0.6 * nearest;
                    if (stems.Any(note.Contains)) score += 0.5;
                }
                if (c.Origin == CaptureOrigin.Mark) score += 0.05;
                if (c.Status == CaptureStatus.Accepted) score += 0.03;
                scored.Add((new CaptureRef { CaptureId = c.Id, MeetingId = meeting.Id, MeetingTitle = meeting.Title, T = c.T, Path = c.Path, Note = c.Note }, score));
            }
        }
        var matching = scored.Where(x => x.Score >= 0.4).OrderByDescending(x => x.Score).ThenBy(x => x.Ref.T).Select(x => x.Ref).ToList();
        return matching.Take(limit).ToList();
    }

    private Task ExcerptsAsync(long threadId, ChatMessage user, ChatMessage reply, bool wantCaptures)
    {
        var task = TaskOf(threadId);
        var subject = Subject(user.Text);
        var data = new ExcerptsData();
        if (wantCaptures) data.Captures = FindCaptures(subject, task, 4);
        data.Excerpts = FindExcerpts(subject.Length > 0 ? subject : user.Text, task, wantCaptures ? 2 : 5);

        var parts = new List<string>();
        if (data.Captures.Count > 0) parts.Add(data.Captures.Count == 1 ? "1 captura" : $"{data.Captures.Count} capturas");
        if (data.Excerpts.Count > 0) parts.Add(data.Excerpts.Count == 1 ? "1 extracto de la transcripción" : $"{data.Excerpts.Count} extractos de la transcripción");
        reply.Text = parts.Count > 0
            ? $"Encontré {string.Join(" y ", parts)} sobre «{subject}»."
            : wantCaptures ? $"No encontré ninguna captura relacionada con «{subject}» en las reuniones de este contexto."
                           : $"No encontré ese pasaje en las reuniones transcritas de este contexto.";
        SetData(reply, data);
        return Task.CompletedTask;
    }

    private Task ClipAsync(long threadId, ChatMessage user, ChatMessage reply)
    {
        var task = TaskOf(threadId);
        var subject = Subject(user.Text);
        var excerpt = FindExcerpts(subject.Length > 0 ? subject : user.Text, task, 1).FirstOrDefault();
        if (excerpt is null)
        {
            reply.Kind = MessageKind.Notice;
            reply.Text = $"No encontré en las transcripciones el momento de «{subject}», así que no puedo proponer un clip.";
            return Task.CompletedTask;
        }
        var meeting = meetings.Get(excerpt.MeetingId)!;
        var duration = meeting.Duration ?? excerpt.End + 10;
        var start = Math.Max(0, excerpt.T - 4);
        var end = Math.Min(duration, Math.Max(excerpt.End + 6, start + 12));
        var data = new ClipData
        {
            MeetingId = meeting.Id, MeetingTitle = meeting.Title, Start = Math.Round(start, 1), End = Math.Round(end, 1), Duration = duration,
            Text = excerpt.Text, AudioOnly = !meeting.HasVideo && meeting.HasAudio, Problem = StorageManager.Unavailable(meeting, "clip"),
        };
        reply.Text = data.Problem ?? $"Propongo este clip de «{meeting.Title}» (min {TimeFormat.Clock(data.Start)}–{TimeFormat.Clock(data.End)}). Ajusta el inicio y el fin y expórtalo." +
                     (data.AudioOnly ? " El video se borró: se exportará solo el audio." : "");
        SetData(reply, data);
        return Task.CompletedTask;
    }

    /// <summary>Exporta el clip con el inicio y el fin ajustados por el usuario. Corre en segundo plano.</summary>
    public async Task<string?> ExportClipAsync(long messageId, double start, double end, CancellationToken ct = default)
    {
        var message = chat.Get(messageId);
        var data = message?.Data<ClipData>();
        if (message is null || data is null) return null;
        var meeting = meetings.Get(data.MeetingId);
        if (meeting is null) return null;
        var problem = StorageManager.Unavailable(meeting, "clip");
        if (problem is not null)
        {
            data.Problem = problem;
            SetData(message, data);
            Publish(message);
            return null;
        }

        message.State = MessageState.Working;
        Publish(message);
        var audioOnly = !meeting.HasVideo;
        var source = audioOnly ? meeting.AudioPath! : meeting.VideoPath!;
        var output = Path.Combine(StorageManager.ClipsFolder(meeting),
            $"clip-{TimeFormat.Clock(start).Replace(':', '.')}-{TimeFormat.Clock(end).Replace(':', '.')}{(audioOnly ? ".m4a" : ".mp4")}");
        var result = await media.ExportClipAsync(source, start, end, output, ct);
        data.Start = start;
        data.End = end;
        data.AudioOnly = audioOnly;
        if (result.Ok) { data.Path = output; data.Problem = null; }
        else data.Problem = "FFmpeg no pudo exportar el clip: " + result.Tail;
        message.State = result.Ok ? MessageState.Ready : MessageState.Error;
        SetData(message, data);
        Publish(message);
        return result.Ok ? output : null;
    }

    // =====================================================================
    //  Borradores de mensajes con evidencia
    // =====================================================================

    [GeneratedRegex(@"\bpara\s+(?<r>(?:mi|mis|el|la|los|las)\s+[\p{L}]+(?:\s+de\s+[\p{L}]+)?|[\p{Lu}][\p{L}]+(?:\s+[\p{Lu}][\p{L}]+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex RecipientRegex();

    [GeneratedRegex(@"\b(?:sobre|acerca de|respecto a)\s+(?<t>.+?)(?=\.\s|\.$|$|;|\s+e?\s*incluye|\s+y\s+(?:adjunta|agrega|anade|pon)|\s+con\s+la\s+captura)", RegexOptions.IgnoreCase)]
    private static partial Regex TopicsRegex();

    [GeneratedRegex(@"lo que\s+(?:acordamos|se acordo|quedamos|decidimos|se decidio|hablamos|se hablo)\s+(?:sobre|de|del|en|con|respecto a|acerca de)\s+(?<x>.+?)(?=\s+y\s+(?:la|una|el|un)\s+(?:captura|imagen|clip|pantallazo)|,|\.|;|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AgreementRequestRegex();

    [GeneratedRegex(@"(?:la|una|el)\s+(?:captura|imagen|pantallazo)\s+(?:donde|de cuando|en la que|en que|del|de la|que muestra|con)\s+(?<q>.+?)(?=\.|,|;|$)", RegexOptions.IgnoreCase)]
    private static partial Regex CaptureRequestRegex();

    internal sealed record DraftRequest(string? Recipient, List<string> Topics, string? AgreementTopic, string? CaptureQuery);

    internal static DraftRequest ParseDraftRequest(string text)
    {
        var t = text.Trim();
        var plain = SpanishText.Normalize(t);
        // Las expresiones se aplican al texto sin tildes pero conservando mayúsculas del original cuando se puede.
        var composed = t.Normalize(NormalizationForm.FormC);
        var aligned = composed.Length == plain.Length;
        string Slice(Group g) => aligned ? composed.Substring(g.Index, g.Length) : g.Value;

        string? recipient = null;
        var rm = RecipientRegex().Match(aligned ? StripAccentsKeepCase(composed) : plain);
        if (rm.Success) recipient = Slice(rm.Groups["r"]).Trim();

        var topics = new List<string>();
        var tm = TopicsRegex().Match(plain);
        if (tm.Success)
            topics = Regex.Split(Slice(tm.Groups["t"]), @"\s*,\s*|\s+y\s+|\s+e\s+").Select(x => x.Trim().TrimEnd('.')).Where(x => x.Length > 0).ToList();

        string? agreement = null;
        var am = AgreementRequestRegex().Match(plain);
        if (am.Success) agreement = Slice(am.Groups["x"]).Trim();

        string? capture = null;
        var cm = CaptureRequestRegex().Match(plain);
        if (cm.Success) capture = Slice(cm.Groups["q"]).Trim();

        return new DraftRequest(recipient, topics, agreement, capture);
    }

    private static string StripAccentsKeepCase(string s)
    {
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>Un tema de una o dos letras («A», «B2») se busca como «punto A» además de por sí mismo.</summary>
    private static string TopicQuery(string topic) => topic.Trim().Length <= 3 ? $"punto {topic}" : topic;

    private async Task DraftAsync(long threadId, ChatMessage user, ChatMessage reply)
    {
        var task = TaskOf(threadId);
        var request = ParseDraftRequest(user.Text);
        var data = new DraftData { Request = user.Text, Recipient = request.Recipient, Topics = request.Topics };
        reply.Text = "Buscando las fuentes…";
        MessageChanged?.Invoke(reply);

        // 1. Fuentes por tema.
        var n = 1;
        var topics = request.Topics.Count > 0 ? request.Topics : [user.Text];
        foreach (var topic in topics)
        {
            var q = TopicQuery(topic);
            var fileScope = ScopeFor(task) ?? new SearchScope();
            fileScope.PreferClass = ChunkClass.Done;
            foreach (var hit in search.Search(q, fileScope, 2))
            {
                var r = ToRef(hit, n++, q);
                r.Topic = topic;
                data.References.Add(r);
            }
        }
        if (request.Topics.Count == 0) data.Notes.Add("No identifiqué los temas del mensaje; usé toda la petición como búsqueda.");
        foreach (var topic in request.Topics.Where(t => data.References.All(r => r.Topic != t)))
            data.Notes.Add($"No encontré fuentes sobre «{topic}».");

        // 2. Lo acordado en reuniones sobre el tema indicado.
        if (request.AgreementTopic is { } agreementTopic)
        {
            data.Quote = FindAgreement(agreementTopic, task);
            if (data.Quote is null) data.Notes.Add($"No encontré en las reuniones un acuerdo sobre «{agreementTopic}».");
        }

        // 3. La captura pedida.
        if (request.CaptureQuery is { } captureQuery)
        {
            data.Captures = FindCaptures(captureQuery, task, 4);
            data.SelectedCapture = data.Captures.Count > 0 ? 0 : -1;
            if (data.Captures.Count == 0) data.Notes.Add($"No encontré ninguna captura donde {captureQuery}.");
        }

        // 4. Redacción.
        data.Body = FallbackDraft(data);
        var model = settings.Current.ChatModel;
        if (!string.IsNullOrEmpty(model) && data.References.Count + (data.Quote is null ? 0 : 1) > 0 && await ollama.IsRunningAsync())
        {
            try
            {
                var written = await WriteDraftWithModelAsync(model, data, null);
                if (written.Length > 40) { data.Body = written; data.UsedModel = true; }
            }
            catch (Exception ex) { Log.Warn($"El modelo no redactó el borrador; se usa la plantilla: {ex.Message}"); }
        }
        reply.Text = "Borrador listo. Revísalo y edítalo antes de copiarlo; el envío lo haces tú.";
        SetData(reply, data);
    }

    [GeneratedRegex(@"\b(acordamos|acordado|quedamos en|quedamos que|queda acordado|de acuerdo en|decidimos|se decidio)\b")]
    private static partial Regex AgreementWords();

    /// <summary>La frase de la reunión donde se acordó algo sobre el tema, con su minuto exacto.</summary>
    private ExcerptRef? FindAgreement(string topic, TaskItem? task)
    {
        var scopeMeetings = MeetingsFor(task);
        var q = TopicQuery(topic);
        var stems = SpanishText.Keywords(q).Select(SpanishText.Stem).Concat(SearchService.Labels(q)).ToList();
        ExcerptRef? best = null;
        double bestScore = 0;
        foreach (var meeting in scopeMeetings)
        {
            var segments = meetings.Segments(meeting.Id);
            for (var i = 0; i < segments.Count; i++)
            {
                var s = segments[i];
                var norm = SpanishText.Normalize(s.Text);
                if (!AgreementWords().IsMatch(norm)) continue;
                // El tema puede nombrarse en la misma frase o en las inmediatamente anteriores.
                var context = SpanishText.Normalize(string.Join(" ", segments.Skip(Math.Max(0, i - 2)).Take(3).Select(x => x.Text)));
                double score = stems.Count(norm.Contains) * 2 + stems.Count(context.Contains);
                if (score <= bestScore) continue;
                bestScore = score;
                best = new ExcerptRef
                {
                    MeetingId = meeting.Id, MeetingTitle = meeting.Title, MeetingDate = meeting.StartedAt, T = s.Start, End = s.End,
                    Text = s.Text.Trim(), HasMedia = meeting.HasVideo || meeting.HasAudio,
                };
            }
        }
        return best;
    }

    internal static string FallbackDraft(DraftData data)
    {
        var sb = new StringBuilder();
        var who = data.Recipient is null ? "" : Regex.Replace(data.Recipient, @"^(mi|mis|el|la|los|las)\s+", "", RegexOptions.IgnoreCase);
        sb.AppendLine(string.IsNullOrEmpty(who) || data.Recipient!.StartsWith("mi", StringComparison.OrdinalIgnoreCase) ? "Hola:" : $"Hola, {who}:");
        sb.AppendLine();
        if (data.Topics.Count > 0) sb.AppendLine($"Te resumo el estado de {JoinSpanish(data.Topics)}.").AppendLine();
        foreach (var topic in data.Topics.Count > 0 ? data.Topics : data.References.Select(r => r.Topic ?? "").Distinct().ToList())
        {
            var reference = data.References.FirstOrDefault(r => r.Topic == topic);
            if (reference is null) continue;
            sb.AppendLine($"• {topic}: {SpanishText.Truncate(reference.Excerpt, 220)}");
        }
        if (data.Quote is { } q)
            sb.AppendLine().AppendLine($"En la reunión «{q.MeetingTitle}» quedó acordado lo siguiente (min {TimeFormat.Clock(q.T)}): «{q.Text}»");
        if (data.Capture is { } c) sb.AppendLine().AppendLine(CaptureSentence(c));
        sb.AppendLine().Append("Saludos.");
        return sb.ToString().Trim();
    }

    private static string CaptureSentence(CaptureRef c) =>
        $"Adjunto la captura del minuto {TimeFormat.Clock(c.T)} de la reunión «{c.MeetingTitle}»{(string.IsNullOrWhiteSpace(c.Note) ? "" : $" ({SpanishText.Truncate(c.Note, 90)})")}.";

    private static string JoinSpanish(IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " y " + items[^1],
    };

    private async Task<string> WriteDraftWithModelAsync(string model, DraftData data, string? instruction)
    {
        const string system = """
            Redactas mensajes de trabajo en español: claros, breves y en primera persona, listos para enviar.
            Usa solo los datos de las notas. No inventes cifras, fechas ni motivos.
            No incluyas números de referencia, corchetes, títulos ni comentarios sobre el mensaje.
            Si las notas traen un acuerdo de una reunión, inclúyelo de forma fiel. Si hay una captura adjunta, menciónala en una frase.
            Devuelve únicamente el texto del mensaje.
            """;
        var prompt = new StringBuilder();
        if (instruction is not null)
        {
            prompt.AppendLine("Mensaje actual:").AppendLine(data.Body).AppendLine();
            prompt.AppendLine($"Cambio pedido: {instruction}");
            prompt.AppendLine("Reescribe el mensaje aplicando ese cambio y conservando los datos.");
        }
        else
        {
            prompt.AppendLine($"Destinatario: {data.Recipient ?? "no indicado"}");
            prompt.AppendLine($"Temas: {JoinSpanish(data.Topics)}").AppendLine().AppendLine("Notas:");
            foreach (var r in data.References) prompt.AppendLine($"- {r.Topic}: {r.Excerpt}");
            if (data.Quote is { } q) prompt.AppendLine($"- Acuerdo en la reunión «{q.MeetingTitle}» (min {TimeFormat.Clock(q.T)}): «{q.Text}»");
            if (data.Capture is { } c) prompt.AppendLine($"- Se adjunta una captura del minuto {TimeFormat.Clock(c.T)} de la reunión «{c.MeetingTitle}»{(c.Note is null ? "" : $": {c.Note}")}");
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var text = await ollama.ChatAsync(model, [new("system", system), new("user", prompt.ToString())], maxTokens: 500, temperature: 0.3, ct: cts.Token);
        return Regex.Replace(text, @"\[\d+\]", "").Trim().Trim('"', '«', '»').Trim();
    }

    /// <summary>Correcciones sobre el último borrador: «hazlo más corto y usa la segunda captura».</summary>
    private async Task ReviseDraftAsync(long threadId, ChatMessage user, ChatMessage reply)
    {
        var previous = chat.Messages(threadId).Last(m => m.Role == "asistente" && m.Id < user.Id && m.Kind == MessageKind.Draft && m.State == MessageState.Ready);
        var data = previous.Data<DraftData>() ?? new DraftData();
        data.Notes.Clear();
        var n = SpanishText.Normalize(user.Text);
        var changes = new List<string>();

        // Captura.
        var oldCapture = data.Capture;
        if (Regex.IsMatch(n, @"\b(sin (la |una )?(captura|imagen)|quita la (captura|imagen))\b")) { data.SelectedCapture = -1; changes.Add("sin captura"); }
        else if (CaptureWordRegex().IsMatch(n) || Regex.IsMatch(n, @"\b(la primera|la segunda|la tercera|la otra)\b"))
        {
            var index = Regex.IsMatch(n, @"\b(primera|1)\b") ? 0 : Regex.IsMatch(n, @"\b(segunda|2)\b") ? 1 : Regex.IsMatch(n, @"\b(tercera|3)\b") ? 2
                : Regex.IsMatch(n, @"\b(cuarta|4)\b") ? 3 : Regex.IsMatch(n, @"\b(otra|siguiente)\b") ? data.SelectedCapture + 1 : -2;
            if (index >= 0 && index < data.Captures.Count) { data.SelectedCapture = index; changes.Add($"captura {index + 1} de {data.Captures.Count}"); }
            else if (index >= 0) data.Notes.Add(data.Captures.Count == 0 ? "No hay capturas candidatas para este mensaje." : $"Solo hay {data.Captures.Count} captura(s) candidata(s); dejé la que estaba.");
        }
        if (!ReferenceEquals(oldCapture, data.Capture))
        {
            var withoutOld = Regex.Replace(data.Body, @"\n*Adjunto la captura[^\n]*", "").TrimEnd();
            data.Body = data.Capture is null ? withoutOld : InsertBeforeClosing(withoutOld, CaptureSentence(data.Capture));
        }

        // Texto.
        var textInstruction = Regex.Replace(n, @"\b(y\s+)?(usa|utiliza|pon|cambia a)\s+(la|el)\s+(primera|segunda|tercera|cuarta|otra|siguiente)\s*(captura|imagen)?\b|\b(sin|quita)\s+(la\s+)?(captura|imagen)\b", " ").Trim(' ', ',', '.', 'y');
        if (SpanishText.Keywords(textInstruction).Count > 0 || Regex.IsMatch(textInstruction, @"\bmas (corto|breve|largo|formal)\b"))
        {
            var model = settings.Current.ChatModel;
            var done = false;
            if (!string.IsNullOrEmpty(model) && await ollama.IsRunningAsync())
            {
                try
                {
                    var rewritten = await WriteDraftWithModelAsync(model, data, textInstruction);
                    if (rewritten.Length > 20)
                    {
                        // La frase de la captura se conserva aunque el modelo la haya quitado.
                        if (data.Capture is { } c && !SpanishText.Normalize(rewritten).Contains("captura")) rewritten = InsertBeforeClosing(rewritten, CaptureSentence(c));
                        data.Body = rewritten;
                        data.UsedModel = true;
                        done = true;
                    }
                }
                catch (Exception ex) { Log.Warn($"El modelo no aplicó la corrección: {ex.Message}"); }
            }
            if (!done && Regex.IsMatch(textInstruction, @"\b(mas corto|mas breve|acorta|acortalo|resumelo|resume)\b")) { data.Body = Shorten(data.Body); done = true; }
            if (done) changes.Add(textInstruction);
            else data.Notes.Add($"Para «{textInstruction}» hace falta el modelo local (Ollama). Puedes editar el borrador a mano.");
        }

        reply.Text = changes.Count > 0 ? $"Borrador actualizado ({string.Join("; ", changes)})." : "No pude aplicar el cambio al borrador.";
        SetData(reply, data);
    }

    private static string InsertBeforeClosing(string body, string sentence)
    {
        var m = Regex.Match(body, @"\n\s*(Saludos|Un saludo|Gracias|Quedo atent[oa])[^\n]*\s*$", RegexOptions.IgnoreCase);
        return m.Success ? body[..m.Index].TrimEnd() + "\n\n" + sentence + "\n" + body[m.Index..].TrimEnd() : body.TrimEnd() + "\n\n" + sentence;
    }

    /// <summary>Acorta sin modelo: deja la primera frase de cada párrafo o viñeta.</summary>
    internal static string Shorten(string body)
    {
        var lines = body.Replace("\r", "").Split('\n');
        var result = new List<string>();
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) { if (result.Count > 0 && result[^1].Length > 0) result.Add(""); continue; }
            if (trimmed.StartsWith("Te resumo", StringComparison.OrdinalIgnoreCase)) continue;
            if (trimmed.Length < 60 || trimmed.StartsWith("Adjunto la captura")) { result.Add(trimmed); continue; }
            var first = SpanishText.Sentences(trimmed).FirstOrDefault() ?? trimmed;
            result.Add(SpanishText.Truncate(first, 140));
        }
        return string.Join("\n", result).Trim();
    }
}
