using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Acta.Core.Ai;
using Acta.Core.Data;
using Acta.Core.Indexing;

namespace Acta.Core.Tasks;

/// <summary>Lo que la app entendió de un dictado; el usuario lo revisa y edita antes de guardar.</summary>
public sealed class TaskDraft
{
    /// <summary>"crear" o "actualizar".</summary>
    public string Action { get; set; } = "crear";
    /// <summary>Tarea existente que se actualiza.</summary>
    public long? TargetTaskId { get; set; }
    public long? ParentTaskId { get; set; }
    public string Title { get; set; } = "";
    public string? Client { get; set; }
    public string? Project { get; set; }
    public string? Incident { get; set; }
    public DateOnly? DueDate { get; set; }
    public string? Status { get; set; }
    public string? NextSteps { get; set; }
    /// <summary>Preguntas solo por datos imprescindibles que faltan.</summary>
    public List<string> Questions { get; } = [];
    /// <summary>Candidatas cuando no queda claro a qué tarea se refiere el dictado.</summary>
    public List<TaskItem> Candidates { get; } = [];
    public string Spoken { get; set; } = "";
    public bool UsedModel { get; set; }

    /// <summary>Resumen legible de lo entendido.</summary>
    public string Describe(DateOnly today, IReadOnlyList<TaskItem> tasks)
    {
        var parts = new List<string>();
        if (Action == "actualizar")
        {
            var target = tasks.FirstOrDefault(t => t.Id == TargetTaskId);
            parts.Add(target is null ? "Actualizar una tarea (falta saber cuál)" : $"Actualizar la tarea «{target.Title}»");
            if (Status is not null) parts.Add($"estado: {Status}");
            if (!string.IsNullOrEmpty(NextSteps)) parts.Add($"próximo paso: {NextSteps}");
        }
        else
        {
            var parent = tasks.FirstOrDefault(t => t.Id == ParentTaskId);
            parts.Add(parent is null ? $"Crear la tarea «{Title}»" : $"Crear la subtarea «{Title}» dentro de «{parent.Title}»");
        }
        if (Client is not null) parts.Add($"cliente: {Client}");
        if (Project is not null) parts.Add($"proyecto: {Project}");
        if (Incident is not null) parts.Add($"incidente: {Incident}");
        if (DueDate is { } d) parts.Add($"fecha: {SpanishDates.Friendly(d, today)}");
        return string.Join(" · ", parts);
    }
}

/// <summary>
/// Convierte un dictado («Crea una tarea para revisar el informe del cliente Ana el viernes») en un
/// borrador de tarea. Las fechas y los datos básicos se sacan con reglas (deterministas); el modelo
/// local solo ayuda cuando las reglas no bastan.
/// </summary>
public sealed partial class DictationParser(OllamaClient ollama, SettingsStore settings)
{
    [GeneratedRegex(@"^\s*(?:por favor[, ]+)?(?:oye[, ]+)?(?:(?:crea|crear|creame|agrega|agregar|agregame|anade|anadir|anademe|anota|anotar|apunta|apuntar|registra|pon|ponme|haz|hazme|necesito|quiero)\s+)?(?:(?:una|la|otra)\s+)?(?:nueva\s+)?(sub)?tarea(?:\s+nueva)?(?:\s+(?:de|en|dentro de|para)\s+(?:la\s+)?tarea\s+(?<parent>.+?))?\s*(?:[:,]\s*|\s+(?:para|de|que diga|que sea|llamada|titulada|sobre)\s+|\s+)(?<rest>.+)$")]
    private static partial Regex CreateRegex();

    [GeneratedRegex(@"^\s*(?:por favor[, ]+)?(?:recuerdame|acuerdame|tengo que|hay que|debo)\s+(?:que\s+)?(?<rest>.+)$")]
    private static partial Regex ReminderRegex();

    [GeneratedRegex(@"^\s*(?:por favor[, ]+)?(actualiza|actualizar|marca|marcar|cambia|cambiar|mueve|mover|pasa|pasar|pon|poner|termina|terminar|completa|completar|cierra|cerrar|reabre|reabrir|bloquea|bloquear)\b")]
    private static partial Regex UpdateRegex();

    [GeneratedRegex(@"\b(?:del|de la|para el|para la|con el|con la|al|a la|el|la)?\s*cliente\s+(?<name>\p{Lu}[\p{L}\.]+(?:\s+\p{Lu}[\p{L}\.]+){0,2})")]
    private static partial Regex ClientRegex();

    [GeneratedRegex(@"\b(?:del|en el|para el|el)?\s*proyecto\s+(?<name>(?:de\s+)?\p{Lu}[\p{L}\d]+(?:\s+(?:de\s+|del\s+)?\p{Lu}[\p{L}\d]+){0,3})")]
    private static partial Regex ProjectRegex();

    [GeneratedRegex(@"\b(?:del|por el|para el|el)?\s*incidente\s+(?<name>(?:de\s+|del\s+)?[\p{L}\d\-#]+(?:\s+(?:de\s+|del\s+|la\s+)?[\p{L}\d\-#]+){0,3})")]
    private static partial Regex IncidentRegex();

    [GeneratedRegex(@"(?:como\s+)?proximo paso[:,]?\s+(?<step>.+)$")]
    private static partial Regex NextStepRegex();

    public async Task<TaskDraft> ParseAsync(string spoken, IReadOnlyList<TaskItem> tasks, TaskItem? openTask, DateOnly today,
        bool allowModel = true, CancellationToken ct = default)
    {
        var draft = ParseWithRules(spoken, tasks, openTask, today);
        var unsure = (draft.Action == "crear" && draft.Title.Length < 3) ||
                     (draft.Action == "actualizar" && draft.TargetTaskId is null);
        if (unsure && allowModel) await RefineWithModelAsync(draft, tasks, openTask, ct);
        Validate(draft);
        return draft;
    }

    public static TaskDraft ParseWithRules(string spoken, IReadOnlyList<TaskItem> tasks, TaskItem? openTask, DateOnly today)
    {
        var text = spoken.Trim().TrimEnd('.', '!', ' ');
        var draft = new TaskDraft { Spoken = spoken };

        // 1. Fecha: se interpreta siempre con reglas y se retira del texto.
        var date = SpanishDates.Find(text, today);
        if (date is not null)
        {
            draft.DueDate = date.Date;
            text = SpanishDates.Remove(text, date);
        }

        // 2. Cliente, proyecto e incidente nombrados de forma explícita.
        if (ClientRegex().Match(text) is { Success: true } cm) draft.Client = cm.Groups["name"].Value.Trim();
        if (ProjectRegex().Match(text) is { Success: true } pm) draft.Project = pm.Groups["name"].Value.Trim();
        if (IncidentRegex().Match(text) is { Success: true } im) draft.Incident = Capitalize(im.Groups["name"].Value.Trim());
        // Se prefieren los nombres que ya existen en el tablero («Ana» → «Ana Morales»).
        draft.Client = MatchKnown(draft.Client, tasks.Select(t => t.Client)) ?? draft.Client ?? FindMentioned(text, tasks.Select(t => t.Client));
        draft.Project = MatchKnown(draft.Project, tasks.Select(t => t.Project)) ?? draft.Project ?? FindMentioned(text, tasks.Select(t => t.Project));
        draft.Incident = MatchKnown(draft.Incident, tasks.Select(t => t.Incident)) ?? draft.Incident;

        var norm = SpanishText.Normalize(text);

        // 3. ¿Crear?
        var create = CreateRegex().Match(norm);
        var reminder = create.Success ? Match.Empty : ReminderRegex().Match(norm);
        if (create.Success || reminder.Success)
        {
            var m = create.Success ? create : reminder;
            var rest = m.Groups["rest"];
            draft.Action = "crear";
            draft.Title = CleanTitle(SliceOriginal(text, norm, rest.Index, rest.Length));
            if (create.Success && create.Groups[1].Success)
            {
                var parentText = create.Groups["parent"].Success ? create.Groups["parent"].Value : null;
                var parent = parentText is not null ? BestMatch(parentText, tasks).FirstOrDefault() : openTask;
                draft.ParentTaskId = parent?.Id;
                if (parent is null) draft.Questions.Add("¿De qué tarea es subtarea?");
                else InheritContext(draft, parent);
            }
            return draft;
        }

        // 4. ¿Actualizar?
        var update = UpdateRegex().Match(norm);
        var status = DetectStatus(norm);
        var step = NextStepRegex().Match(norm);
        if (update.Success || status is not null && Regex.IsMatch(norm, @"\btarea\b") || step.Success)
        {
            draft.Action = "actualizar";
            draft.Status = status;
            if (step.Success) draft.NextSteps = Capitalize(SliceOriginal(text, norm, step.Groups["step"].Index, step.Groups["step"].Length).Trim());

            var reference = norm;
            if (step.Success) reference = reference[..step.Index];
            reference = Regex.Replace(reference, @"\b(actualiza|actualizar|marca|marcar|cambia|cambiar|mueve|mover|pasa|pasar|pon|poner|termina|terminar|completa|completar|cierra|cerrar|reabre|reabrir|bloquea|bloquear|tarea|como|a|al|estado|hecha|terminada|completada|lista|en curso|en progreso|bloqueada|pendiente|fecha|anade|agrega)\b", " ");
            var refersToOpen = Regex.IsMatch(norm, @"\b(esta|esa)\s+tarea\b|\bla tarea actual\b") || SpanishText.Keywords(reference).Count == 0;
            if (refersToOpen && openTask is not null) draft.TargetTaskId = openTask.Id;
            else
            {
                var matches = BestMatch(reference, tasks);
                if (matches.Count == 1 || (matches.Count > 1 && Score(reference, matches[0]) >= Score(reference, matches[1]) + 0.25))
                    draft.TargetTaskId = matches[0].Id;
                else
                {
                    draft.Candidates.AddRange(matches.Take(4));
                    if (matches.Count == 0 && openTask is not null) draft.TargetTaskId = openTask.Id;
                }
            }
            if (draft.TargetTaskId is { } id && tasks.FirstOrDefault(t => t.Id == id) is { } target)
            {
                draft.Title = target.Title;
                draft.Client ??= target.Client;
                draft.Project ??= target.Project;
                draft.Incident ??= target.Incident;
            }
            return draft;
        }

        // 5. Sin verbo reconocible: se toma el dictado como título de una tarea nueva.
        draft.Action = "crear";
        draft.Title = CleanTitle(text);
        return draft;
    }

    private static void Validate(TaskDraft draft)
    {
        draft.Questions.RemoveAll(q => q.StartsWith("¿Cómo") || q.StartsWith("¿Qué tarea"));
        if (draft.Action == "crear" && draft.Title.Trim().Length < 3) draft.Questions.Add("¿Cómo se llama la tarea?");
        if (draft.Action == "actualizar" && draft.TargetTaskId is null) draft.Questions.Add("¿Qué tarea quieres actualizar?");
    }

    private static void InheritContext(TaskDraft draft, TaskItem parent)
    {
        draft.Client ??= parent.Client;
        draft.Project ??= parent.Project;
        draft.Incident ??= parent.Incident;
    }

    private static string? DetectStatus(string norm)
    {
        if (Regex.IsMatch(norm, @"\b(hecha|terminada|completada|lista|finalizada|cerrada)\b|^\s*(termina|completa|cierra)\b")) return TaskState.Done;
        if (Regex.IsMatch(norm, @"\b(bloqueada|bloquea)\b")) return TaskState.Blocked;
        if (Regex.IsMatch(norm, @"\b(en curso|en progreso|en marcha|empezada|iniciada)\b")) return TaskState.InProgress;
        if (Regex.IsMatch(norm, @"\b(pendiente|reabre|reabrir)\b")) return TaskState.Pending;
        return null;
    }

    /// <summary>Recupera del texto original (con tildes y mayúsculas) el tramo hallado en el normalizado.</summary>
    private static string SliceOriginal(string original, string normalized, int index, int length)
    {
        var composed = original.Normalize(System.Text.NormalizationForm.FormC);
        return composed.Length == normalized.Length && index + length <= composed.Length ? composed.Substring(index, length) : normalized.Substring(index, length);
    }

    private static string CleanTitle(string title)
    {
        var t = Regex.Replace(title, @"^\s*(?:que\s+(?:hay que\s+)?|para\s+|de\s+)", "", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"\s+(?:para|antes de|el|a mas tardar|hasta)\s*$", "", RegexOptions.IgnoreCase);
        t = t.Trim().Trim(',', '.', ';', ':').Trim();
        return Capitalize(t);
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0], new System.Globalization.CultureInfo("es-ES")) + s[1..];

    private static string? MatchKnown(string? value, IEnumerable<string?> known)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var n = SpanishText.Normalize(value);
        var options = known.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k!).Distinct().ToList();
        return options.FirstOrDefault(k => SpanishText.Normalize(k) == n)
               ?? options.FirstOrDefault(k => SpanishText.Words(k).Contains(n) || SpanishText.Normalize(k).StartsWith(n + " "));
    }

    private static string? FindMentioned(string text, IEnumerable<string?> known)
    {
        var n = " " + SpanishText.Normalize(text) + " ";
        return known.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k!).Distinct()
            .Where(k => k.Length >= 3 && n.Contains(" " + SpanishText.Normalize(k) + " "))
            .OrderByDescending(k => k.Length).FirstOrDefault();
    }

    private static double Score(string reference, TaskItem task)
    {
        var words = SpanishText.Keywords(reference).Select(SpanishText.Stem).ToList();
        if (words.Count == 0) return 0;
        var title = SpanishText.Keywords(task.Title + " " + task.Key + " " + task.Client).Select(SpanishText.Stem).ToHashSet();
        return words.Count(title.Contains) / (double)words.Count;
    }

    /// <summary>Tareas cuyo título comparte palabras con la referencia, de mayor a menor parecido.</summary>
    public static List<TaskItem> BestMatch(string reference, IReadOnlyList<TaskItem> tasks) =>
        tasks.Select(t => (Task: t, Score: Score(reference, t))).Where(x => x.Score >= 0.4)
            .OrderByDescending(x => x.Score).ThenBy(x => x.Task.Status == TaskState.Done).Select(x => x.Task).ToList();

    // ---------- Ayuda del modelo local cuando las reglas no bastan ----------

    private sealed class ModelDraft
    {
        [JsonPropertyName("accion")] public string? Action { get; set; }
        [JsonPropertyName("titulo")] public string? Title { get; set; }
        [JsonPropertyName("tarea_existente")] public string? Target { get; set; }
        [JsonPropertyName("cliente")] public string? Client { get; set; }
        [JsonPropertyName("proyecto")] public string? Project { get; set; }
        [JsonPropertyName("estado")] public string? Status { get; set; }
    }

    private async Task RefineWithModelAsync(TaskDraft draft, IReadOnlyList<TaskItem> tasks, TaskItem? openTask, CancellationToken ct)
    {
        var model = settings.Current.ChatModel;
        if (string.IsNullOrEmpty(model) || !await ollama.IsRunningAsync(ct)) return;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(40));
            var list = string.Join("\n", tasks.Where(t => t.Status != TaskState.Done).Take(40).Select(t => $"- {t.Title}"));
            var result = await ollama.JsonAsync<ModelDraft>(model,
                "Interpretas dictados en español para un tablero de tareas. Responde solo JSON con las claves: " +
                "accion (\"crear\" o \"actualizar\"), titulo (título corto de la tarea, sin fechas), tarea_existente (título exacto de la lista si se refiere a una, o null), " +
                "cliente (o null), proyecto (o null), estado (\"pendiente\", \"en curso\", \"bloqueada\", \"hecha\" o null). No inventes datos que no se dijeron.",
                $"Tareas existentes:\n{list}\n\nTarea abierta ahora: {openTask?.Title ?? "ninguna"}\n\nDictado: «{draft.Spoken}»",
                300, cts.Token);
            if (result is null) return;
            draft.UsedModel = true;
            if (result.Action is "crear" or "actualizar") draft.Action = result.Action;
            if (draft.Action == "actualizar" && draft.TargetTaskId is null && !string.IsNullOrWhiteSpace(result.Target))
                draft.TargetTaskId = BestMatch(result.Target, tasks).FirstOrDefault()?.Id;
            if (draft.Action == "crear" && draft.Title.Length < 3 && !string.IsNullOrWhiteSpace(result.Title)) draft.Title = Capitalize(result.Title.Trim());
            // Solo se aceptan nombres que realmente aparecen en el dictado.
            if (draft.Client is null && SpanishText.ContainsNormalized(draft.Spoken, result.Client)) draft.Client = result.Client;
            if (draft.Project is null && SpanishText.ContainsNormalized(draft.Spoken, result.Project)) draft.Project = result.Project;
            if (draft.Status is null && TaskState.All.Contains(result.Status)) draft.Status = result.Status;
        }
        catch (Exception ex) { Log.Warn($"El modelo no pudo interpretar el dictado: {ex.Message}"); }
    }

    /// <summary>Aplica el borrador ya revisado por el usuario y devuelve el id de la tarea.</summary>
    public static long Apply(TaskDraft draft, TaskRepository repo)
    {
        if (draft.Action == "actualizar" && draft.TargetTaskId is { } id && repo.Get(id) is { } task)
        {
            if (draft.Status is not null) task.Status = draft.Status;
            if (draft.DueDate is not null) task.DueDate = draft.DueDate;
            if (!string.IsNullOrWhiteSpace(draft.NextSteps))
                task.NextSteps = string.IsNullOrWhiteSpace(task.NextSteps) ? draft.NextSteps : task.NextSteps.TrimEnd() + Environment.NewLine + draft.NextSteps;
            if (!string.IsNullOrWhiteSpace(draft.Title)) task.Title = draft.Title;
            task.Client = draft.Client ?? task.Client;
            task.Project = draft.Project ?? task.Project;
            task.Incident = draft.Incident ?? task.Incident;
            return repo.Save(task);
        }
        return repo.Save(new TaskItem
        {
            ParentId = draft.ParentTaskId, Title = draft.Title, Client = draft.Client, Project = draft.Project, Incident = draft.Incident,
            DueDate = draft.DueDate, Status = draft.Status ?? TaskState.Pending, NextSteps = draft.NextSteps,
        });
    }
}
