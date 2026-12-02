using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Acta.Core.Ai;
using Acta.Core.Data;
using Acta.Core.Indexing;
using Acta.Core.Tasks;

namespace Acta.Core.Meetings;

/// <summary>
/// Análisis local de una reunión: acuerdos, decisiones, pendientes y tareas propuestas. Usa el
/// modelo de Ollama si está disponible y, si no, reglas sencillas. En ambos casos cada punto se
/// ancla a un momento real de la transcripción, y responsables y plazos solo se conservan si la
/// transcripción los respalda.
/// </summary>
public sealed partial class MeetingAnalyzer(OllamaClient ollama, SettingsStore settings)
{
    // Lo que devuelve el modelo: todo texto, se valida después contra la transcripción.
    private sealed class RawItem
    {
        [JsonPropertyName("texto")] public string? Text { get; set; }
        [JsonPropertyName("minuto")] public JsonElement? Minute { get; set; }
        [JsonPropertyName("cita")] public string? Quote { get; set; }
    }

    private sealed class RawTask
    {
        [JsonPropertyName("titulo")] public string? Title { get; set; }
        [JsonPropertyName("responsable")] public string? Owner { get; set; }
        [JsonPropertyName("plazo")] public string? Due { get; set; }
        [JsonPropertyName("minuto")] public JsonElement? Minute { get; set; }
        [JsonPropertyName("cita")] public string? Quote { get; set; }
    }

    private sealed class RawSummary
    {
        [JsonPropertyName("resumen")] public string? Overview { get; set; }
        [JsonPropertyName("acuerdos")] public List<RawItem>? Agreements { get; set; }
        [JsonPropertyName("decisiones")] public List<RawItem>? Decisions { get; set; }
        [JsonPropertyName("pendientes")] public List<RawItem>? Pending { get; set; }
        [JsonPropertyName("tareas")] public List<RawTask>? Tasks { get; set; }
    }

    private const string SystemPrompt = """
        Eres un asistente que analiza transcripciones de reuniones de trabajo en español.
        Cada línea de la transcripción empieza con su minuto entre corchetes, por ejemplo [03:15].
        Responde SOLO con un objeto JSON con estas claves:
        - "resumen": 2 a 4 frases con lo esencial de la reunión.
        - "acuerdos": lista de {"texto", "minuto", "cita"} con lo que los participantes acordaron.
        - "decisiones": lista de {"texto", "minuto", "cita"} con decisiones tomadas.
        - "pendientes": lista de {"texto", "minuto", "cita"} con asuntos que quedaron abiertos.
        - "tareas": lista de {"titulo", "responsable", "plazo", "minuto", "cita"} con tareas que alguien debe hacer.
        Reglas:
        - "minuto" es el minuto [mm:ss] de la línea donde se dice. "cita" es una frase copiada literalmente de esa línea.
        - "responsable" y "plazo" solo se rellenan si en la reunión se dice explícitamente quién lo hará o para cuándo; si no, pon null.
        - No inventes nada que no esté en la transcripción. Si una lista no tiene elementos, déjala vacía.
        """;

    public async Task<MeetingAnalysis> AnalyzeAsync(Meeting meeting, IReadOnlyList<TranscriptSegment> segments, CancellationToken ct = default)
    {
        var model = settings.Current.ChatModel;
        var meetingDate = DateOnly.FromDateTime(meeting.StartedAt ?? meeting.ScheduledAt ?? meeting.Created);
        if (segments.Count > 0 && !string.IsNullOrEmpty(model) && await ollama.IsRunningAsync(ct))
        {
            try
            {
                var summary = await AnalyzeWithModelAsync(model, segments, meetingDate, ct);
                if (summary is not null)
                    return new MeetingAnalysis { MeetingId = meeting.Id, Origin = AnalysisOrigin.LocalModel, Model = model, Summary = summary };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { Log.Warn($"El análisis con el modelo falló; se usan reglas: {ex.Message}"); }
        }
        return new MeetingAnalysis { MeetingId = meeting.Id, Origin = AnalysisOrigin.LocalRules, Summary = AnalyzeWithRules(segments, meetingDate) };
    }

    private async Task<MeetingSummary?> AnalyzeWithModelAsync(string model, IReadOnlyList<TranscriptSegment> segments, DateOnly meetingDate, CancellationToken ct)
    {
        var summary = new MeetingSummary();
        var overviews = new List<string>();
        foreach (var block in Blocks(segments, 7000))
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(6));
            var raw = await ollama.JsonAsync<RawSummary>(model, SystemPrompt, "Transcripción:\n" + block, 1500, cts.Token);
            if (raw is null) continue;
            if (!string.IsNullOrWhiteSpace(raw.Overview)) overviews.Add(raw.Overview.Trim());
            summary.Agreements.AddRange(Anchor(raw.Agreements, segments));
            summary.Decisions.AddRange(Anchor(raw.Decisions, segments));
            summary.Pending.AddRange(Anchor(raw.Pending, segments));
            foreach (var t in raw.Tasks ?? [])
            {
                if (string.IsNullOrWhiteSpace(t.Title)) continue;
                var anchor = FindEvidence(t.Quote, t.Title, t.Minute, segments);
                summary.Tasks.Add(Backed(new ProposedTask { Title = t.Title.Trim(), Owner = t.Owner, Due = t.Due, T = anchor?.Start, Quote = anchor?.Text }, segments, meetingDate));
            }
        }
        if (overviews.Count == 0 && summary.Agreements.Count + summary.Decisions.Count + summary.Pending.Count + summary.Tasks.Count == 0) return null;
        summary.Overview = string.Join(" ", overviews);
        Deduplicate(summary);
        return summary;
    }

    private static IEnumerable<string> Blocks(IReadOnlyList<TranscriptSegment> segments, int maxChars)
    {
        var sb = new StringBuilder();
        foreach (var s in segments)
        {
            sb.Append('[').Append(TimeFormat.Clock(s.Start)).Append("] ").AppendLine(s.Text);
            if (sb.Length >= maxChars) { yield return sb.ToString(); sb.Clear(); }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    private static List<SummaryItem> Anchor(List<RawItem>? items, IReadOnlyList<TranscriptSegment> segments)
    {
        var result = new List<SummaryItem>();
        foreach (var i in items ?? [])
        {
            if (string.IsNullOrWhiteSpace(i.Text)) continue;
            var anchor = FindEvidence(i.Quote, i.Text, i.Minute, segments);
            result.Add(new SummaryItem { Text = i.Text.Trim(), T = anchor?.Start, Quote = anchor?.Text });
        }
        return result;
    }

    /// <summary>
    /// Localiza en la transcripción el segmento que respalda un punto: primero por la cita literal,
    /// después por el minuto indicado si el contenido coincide. Devuelve null si no hay respaldo.
    /// </summary>
    internal static TranscriptSegment? FindEvidence(string? quote, string? text, JsonElement? minute, IReadOnlyList<TranscriptSegment> segments)
    {
        if (segments.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(quote))
        {
            var best = segments.Select(s => (Segment: s, Score: SpanishText.WordOverlap(quote, s.Text)))
                .OrderByDescending(x => x.Score).First();
            if (best.Score >= 0.6) return best.Segment;
        }
        var seconds = ParseMinute(minute);
        if (seconds is not null && !string.IsNullOrWhiteSpace(text))
        {
            var near = segments.Where(s => Math.Abs(s.Start - seconds.Value) <= 40)
                .Select(s => (Segment: s, Score: SpanishText.WordOverlap(text, s.Text))).OrderByDescending(x => x.Score).FirstOrDefault();
            if (near.Segment is not null && near.Score >= 0.3) return near.Segment;
        }
        if (!string.IsNullOrWhiteSpace(text))
        {
            var best = segments.Select(s => (Segment: s, Score: SpanishText.WordOverlap(text, s.Text))).OrderByDescending(x => x.Score).First();
            if (best.Score >= 0.5) return best.Segment;
        }
        return null;
    }

    private static double? ParseMinute(JsonElement? minute)
    {
        if (minute is not { } m) return null;
        if (m.ValueKind == JsonValueKind.Number) return m.GetDouble() * 60;
        if (m.ValueKind != JsonValueKind.String) return null;
        var parts = m.GetString()!.Trim('[', ']', ' ').Split(':');
        double total = 0;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, System.Globalization.CultureInfo.InvariantCulture, out var v)) return null;
            total = total * 60 + v;
        }
        return total;
    }

    /// <summary>Deja responsable y plazo solo si la transcripción los respalda cerca de la evidencia.</summary>
    internal static ProposedTask Backed(ProposedTask task, IReadOnlyList<TranscriptSegment> segments, DateOnly meetingDate)
    {
        var context = task.T is { } t
            ? string.Join(" ", segments.Where(s => s.Start >= t - 30 && s.Start <= t + 30).Select(s => s.Text))
            : "";
        if (!string.IsNullOrWhiteSpace(task.Owner))
        {
            var owner = task.Owner.Trim();
            var generic = SpanishText.Normalize(owner) is "equipo" or "todos" or "nadie" or "null" or "n/a" or "sin asignar" or "por definir" or "";
            if (generic || !SpanishText.ContainsNormalized(context, owner.Split(' ')[0])) task.Owner = null;
            else task.Owner = owner;
        }
        else task.Owner = null;

        // El plazo se recalcula a partir de lo que se dijo, tomando como «hoy» el día de la reunión.
        var spoken = SpanishDates.Find(context, meetingDate);
        task.Due = string.IsNullOrWhiteSpace(task.Due) || spoken is null ? null : spoken.Date.ToString("yyyy-MM-dd");
        return task;
    }

    private static void Deduplicate(MeetingSummary s)
    {
        static List<SummaryItem> D(List<SummaryItem> l) => l.GroupBy(i => SpanishText.Normalize(i.Text)).Select(g => g.First()).ToList();
        s.Agreements = D(s.Agreements);
        s.Decisions = D(s.Decisions);
        s.Pending = D(s.Pending);
        s.Tasks = s.Tasks.GroupBy(t => SpanishText.Normalize(t.Title)).Select(g => g.First()).ToList();
    }

    // ---------- Reglas (sin modelo) ----------

    [GeneratedRegex(@"\b(acordamos|acordado|quedamos en|quedamos que|queda acordado|estamos de acuerdo|de acuerdo en|quedamos asi)\b")]
    private static partial Regex AgreementRegex();

    [GeneratedRegex(@"\b(decidimos|se decide|se decidio|hemos decidido|la decision es|vamos a ir con|optamos por|nos quedamos con)\b")]
    private static partial Regex DecisionRegex();

    [GeneratedRegex(@"\b(queda pendiente|quedan pendientes|esta pendiente|pendiente de|falta definir|falta confirmar|por definir|por confirmar|no sabemos|hay que averiguar|sin resolver|lo vemos despues)\b")]
    private static partial Regex PendingRegex();

    // El responsable debe ser un nombre propio: se descartan las palabras con mayúscula que solo abren la frase.
    [GeneratedRegex(@"\b(?:(?!(?:Luego|Entonces|Despu[eé]s|Adem[aá]s|Tambi[eé]n|Pero|Hoy|Ma[nñ]ana|Bueno|Ahora|Eso|Esto|Esta|Este|El|La|Los|Las|Se|Que|Cada|Todo|Alguien|Nadie|Hay|Y|O)\b)(?<owner>\p{Lu}\p{Ll}+)(?:\s+\p{Lu}\p{Ll}+)?\s+(?:se encarga de|se va a encargar de|va a|enviar[aá]|revisar[aá]|preparar[aá]|tiene que|debe|queda en)\s+(?<what>.+)|(?i:yo\s+)?(?<self>(?i:me encargo de|me comprometo a))\s+(?<what2>.+)|(?i:hay que|tenemos que|habr[ií]a que|toca)\s+(?<what3>.+))")]
    private static partial Regex TaskRegex();

    public static MeetingSummary AnalyzeWithRules(IReadOnlyList<TranscriptSegment> segments, DateOnly meetingDate)
    {
        var summary = new MeetingSummary();
        foreach (var s in segments)
        {
            foreach (var sentence in SpanishText.Sentences(s.Text))
            {
                var norm = SpanishText.Normalize(sentence);
                var item = new SummaryItem { Text = Tidy(sentence), T = s.Start, Quote = s.Text };
                if (AgreementRegex().IsMatch(norm)) summary.Agreements.Add(item);
                else if (DecisionRegex().IsMatch(norm)) summary.Decisions.Add(item);
                else if (PendingRegex().IsMatch(norm)) summary.Pending.Add(item);

                var m = TaskRegex().Match(sentence);
                if (!m.Success) continue;
                var what = m.Groups["what"].Success ? m.Groups["what"].Value : m.Groups["what2"].Success ? m.Groups["what2"].Value : m.Groups["what3"].Value;
                var date = SpanishDates.Find(what, meetingDate);
                var title = date is null ? what : SpanishDates.Remove(what, date);
                title = Tidy(Regex.Replace(title, @"\s+(para|antes de|hasta|el|al)\s*$", ""));
                if (title.Length < 6) continue;
                summary.Tasks.Add(new ProposedTask
                {
                    Title = SpanishText.Truncate(title, 110),
                    Owner = m.Groups["owner"].Success ? m.Groups["owner"].Value : null,
                    Due = date?.Date.ToString("yyyy-MM-dd"), T = s.Start, Quote = s.Text,
                });
            }
        }
        Deduplicate(summary);
        var minutes = segments.Count == 0 ? 0 : Math.Max(1, (int)Math.Round(segments[^1].End / 60));
        summary.Overview = segments.Count == 0
            ? "No se reconoció voz en la grabación."
            : $"Reunión de unos {minutes} min. Se detectaron: {Count(summary.Agreements.Count, "acuerdo", "acuerdos")}, {Count(summary.Decisions.Count, "decisión", "decisiones")}, " +
              $"{Count(summary.Pending.Count, "asunto pendiente", "asuntos pendientes")} y {Count(summary.Tasks.Count, "tarea", "tareas")}. " +
              "Este resumen se hizo con reglas simples porque el modelo local no estaba disponible; revísalo con la transcripción.";
        return summary;
    }

    private static string Count(int n, string one, string many) => n == 1 ? "1 " + one : $"{n} {many}";

    private static string Tidy(string s)
    {
        s = s.Trim().TrimEnd('.', ',', ';');
        return s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];
    }

    /// <summary>Convierte las tareas del resumen en propuestas que el usuario revisa antes de agregarlas al tablero.</summary>
    public static List<Proposal> ToProposals(MeetingSummary summary) =>
        summary.Tasks.Select(t => new Proposal
        {
            Title = t.Title, Owner = t.Owner, Due = DateOnly.TryParseExact(t.Due, "yyyy-MM-dd", out var d) ? d : null,
            EvidenceT = t.T, EvidenceText = t.Quote,
        }).ToList();

    /// <summary>Transcripción en Markdown con marcas de tiempo (para revisar o compartir).</summary>
    public static string TranscriptMarkdown(Meeting meeting, IReadOnlyList<TranscriptSegment> segments)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Transcripción: {meeting.Title}");
        sb.AppendLine();
        if (meeting.StartedAt is { } started) sb.AppendLine($"- Fecha: {started:dd/MM/yyyy HH:mm}");
        if (meeting.Client is not null) sb.AppendLine($"- Cliente: {meeting.Client}");
        if (meeting.Project is not null) sb.AppendLine($"- Proyecto: {meeting.Project}");
        if (meeting.Incident is not null) sb.AppendLine($"- Incidente: {meeting.Incident}");
        if (meeting.Duration is { } dur) sb.AppendLine($"- Duración: {TimeFormat.Clock(dur)}");
        sb.AppendLine();
        foreach (var s in segments) sb.AppendLine($"[{TimeFormat.Clock(s.Start)}] {s.Text}");
        return sb.ToString();
    }
}
