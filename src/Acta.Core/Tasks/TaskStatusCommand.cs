using System.Text.RegularExpressions;
using Acta.Core.Data;
using Acta.Core.Indexing;

namespace Acta.Core.Tasks;

/// <summary>Lo que se entendió de una frase que cambia el estado de tareas del tablero.</summary>
/// <param name="Status">El estado pedido.</param>
/// <param name="Targets">Tareas identificadas sin duda.</param>
/// <param name="Candidates">Tareas posibles cuando no queda claro a cuál se refiere.</param>
/// <param name="Missing">Identificadores nombrados que no están en el tablero.</param>
public sealed record TaskStatusRequest(string Status, IReadOnlyList<TaskItem> Targets, IReadOnlyList<TaskItem> Candidates, IReadOnlyList<string> Missing);

/// <summary>
/// Reconoce en el chat las frases que cambian el estado de una tarea sin nombrar la palabra «tarea»:
/// «el control 10.3.3 ya está terminado», «ya terminé el informe de Ana», «márcala como hecha»,
/// «esto está bloqueado». Las preguntas («¿ya está terminado?») no cuentan: esas se responden.
/// </summary>
public static partial class TaskStatusCommand
{
    private const string Done = @"hech[oa]s?|terminad[oa]s?|completad[oa]s?|complet[oa]s?|list[oa]s?|finalizad[oa]s?|cerrad[oa]s?|acabad[oa]s?|resuelt[oa]s?|entregad[oa]s?|concluid[oa]s?";
    private const string Blocked = @"bloquead[oa]s?|atascad[oa]s?|detenid[oa]s?|paralizad[oa]s?";
    private const string InProgress = @"en curso|en progreso|en marcha|en proceso|empezad[oa]s?|iniciad[oa]s?|comenzad[oa]s?";
    private const string Pending = @"pendientes?|por hacer|sin empezar|sin terminar";
    private const string AnyState = Done + "|" + Blocked + "|" + InProgress + "|" + Pending;
    private const string DoneVerbs = @"termine|complete|acabe|cerre|finalice|entregue|conclui|resolvi|terminamos|completamos|cerramos|acabamos|entregamos|finalizamos";
    private const string StartVerbs = @"empece|inicie|comence|empezamos|iniciamos|comenzamos";
    private const string Imperatives = @"marca|marcar|marcala|marcalo|marcalas|marcalos|pon|ponla|ponlo|ponlas|ponlos|cambia|cambiala|cambialo|pasa|pasala|pasalo|mueve|muevela|muevelo|" +
                                       @"cierra|cierrala|cierralo|termina|terminala|terminalo|completa|completala|completalo|finaliza|finalizala|finalizalo|" +
                                       @"reabre|reabrela|reabrelo|bloquea|bloqueala|bloquealo|da|dala|dalo|deja|dejala|dejalo|actualiza|actualizala|actualizalo";

    // Raíces de los verbos de la orden, en cualquier forma: «marca», «marque», «márcala», «marcar», «ponga», «cierre»…
    private const string VerbStems = @"(?:marc|marqu|pon|pong|cambi|pas[ae]|muev|cierr|cerr|termin|complet|finali[zc]|reabr|bloque|dej|actuali[zc])\w*";
    private const string Polite = @"(?:(?:me\s+)?(?:puedes|podrias|puede|podria|podemos)\s+|quiero\s+(?:que\s+)?|necesito\s+(?:que\s+)?|hay que\s+|favor de\s+)";
    private const string IdToken = @"(?:\d+(?:\.\d+)+(?:\.?[a-z])?|[a-z][a-z0-9]{0,7}-\d{1,6})";

    [GeneratedRegex(@"^(que|cual|cuales|cuando|como|por que|quien|quienes|donde|cuanto|cuantos|cuantas|hay|sabes|dime|resume|resumeme|muestra|muestrame|busca|buscame|explica|explicame|cuentame|necesito saber|quiero saber|prepara|preparame|redacta|redactame|escribe|escribeme)\b")]
    private static partial Regex NotACommandRegex();

    // «lo que ya está hecho», «las tareas que quedaron pendientes»: describen, no ordenan.
    [GeneratedRegex(@"\bque\s+(?:ya\s+|aun\s+|todavia\s+|no\s+|se\s+)*(?:esta|estan|quedo|quedaron|queda|quedan|sigue|siguen|fue|fueron|falta|faltan|ha|han)\b")]
    private static partial Regex RelativeClauseRegex();

    [GeneratedRegex(@"^(?:por favor,?\s+)?" + Polite + @"?(?:" + VerbStems + @"|da|dala|dalo|dar|doy|demos)\b")]
    private static partial Regex ImperativeRegex();

    // El verbo en medio de la frase y el estado detrás: «quiero que marques la 10.3.3 como hecha».
    [GeneratedRegex(@"\b" + VerbStems + @"\b.*\b(?:como|a|por)\s+(?:" + AnyState + @")\b")]
    private static partial Regex VerbThenStateRegex();

    // Un número de tarea pegado a un estado, sin verbo: «10.3.3 terminada», «listo el 10.3.3».
    [GeneratedRegex(@"(?<![\w.])" + IdToken + @"(?:\s+\w+){0,3}\s+(?:" + AnyState + @")\b|\b(?:" + AnyState + @")\s+(?:\w+\s+){0,3}" + IdToken + @"(?!\w)")]
    private static partial Regex IdWithStateRegex();

    // «Necesito el 10.3.3 terminado para el viernes» pide algo; no dice que ya esté.
    [GeneratedRegex(@"\b(necesito|necesitamos|ocupo|quiero|queremos|quisiera|debe|deben|deberia|deberian|tiene que|tienen que|hay que|falta|faltan|espero|esperamos)\b")]
    private static partial Regex WishRegex();

    // «¿Puedes marcarla como hecha?» es una orden dicha con cortesía, no una pregunta sobre el estado.
    [GeneratedRegex(@"^(?:por favor,?\s+)?(?:me\s+)?(?:puedes|podrias|puede|podria|podemos)\s+" + VerbStems + @"\b")]
    private static partial Regex PoliteRequestRegex();

    [GeneratedRegex(@"\b(?:esta|estan|quedo|quedaron|queda|quedan|sigue|siguen|ya|fue|fueron|ha sido|han sido|doy por|damos por|dalo por|dala por)\s+(?:ya\s+|como\s+|totalmente\s+|completamente\s+|por fin\s+|al fin\s+|todo\s+|toda\s+)*(?:" + AnyState + @")\b" +
                    @"|^(?:ya\s+)?(?:" + Done + "|" + Blocked + @")\b")]
    private static partial Regex AssertionRegex();

    [GeneratedRegex(@"\b(?:" + DoneVerbs + "|" + StartVerbs + @")\b|\bacab(?:o|amos) de (?:terminar|completar|cerrar|entregar|finalizar)\b")]
    private static partial Regex FirstPersonRegex();

    [GeneratedRegex(@"\b(?:no|sin|falta|faltan)\s+(?:\w+\s+){0,2}(?:" + Done + @"|terminar|completar|cerrar|acabar|finalizar)\b")]
    private static partial Regex NotDoneRegex();

    // Identificadores como «10.3.3», «10.4.1.a» o «EV-12».
    [GeneratedRegex(@"(?<![\w.])(\d+(?:\.\d+)+(?:\.?[a-z])?(?![\w])|[a-z][a-z0-9]{0,7}-\d{1,6}(?!\w))")]
    private static partial Regex IdRegex();

    // «esta tarea», «eso», «márcala»: se habla de la tarea abierta. («esta» a secas es «está» sin tilde.)
    [GeneratedRegex(@"\b(?:est[ae]|es[ae])\s+(?:tarea|subtarea|control|punto|requisito|entregable)\b|\b(?:esto|eso|aquello)\b|^(?:por favor,?\s+)?(?:(?:me\s+)?(?:puedes|podrias|puede|podria)\s+)?(?:marc|marqu|pon|pong|cambi|pas|muev|cierr|cerr|termin|complet|finali[zc]|reabr|bloque|dej|actuali[zc]|da)\w*(?:la|lo)\b")]
    private static partial Regex RefersToOpenRegex();

    // Palabras de la orden y nombres genéricos que no identifican una tarea concreta.
    [GeneratedRegex(@"\b(?:" + Imperatives + "|" + VerbStems + "|" + AnyState + "|" + DoneVerbs + "|" + StartVerbs +
                    @"|puedes|podrias|puede|podria|podemos|quiero|necesito|hay que|favor de|dar|doy|demos|que|me|por favor|acabo de|acabamos de|terminar|completar|cerrar|entregar|finalizar|esta|estan|quedo|quedaron|queda|quedan|sigue|siguen|fue|fueron|sido|doy|damos|por|como|a|al|estado|ya|fin|" +
                    @"tareas?|subtareas?|controles|control|puntos?|requisitos?|sub-requisitos?|subrequisitos?|entregables?|items?|temas?|asuntos?|trabajos?|pendientes?|numero|totalmente|completamente|todo|toda)\b")]
    private static partial Regex FillerRegex();

    private static string Prepare(string text) => SpanishText.Normalize(text).Replace("¿", "").Replace("?", "").Replace("¡", "").Trim().TrimEnd('.', '!', ' ');

    /// <summary>El estado que nombra la frase (ya normalizada), o null.</summary>
    internal static string? DetectStatus(string n)
    {
        if (Regex.IsMatch(n, $@"\b(?:{Blocked}|bloque[a-z]*)\b")) return TaskState.Blocked;
        if (NotDoneRegex().IsMatch(n) || Regex.IsMatch(n, $@"\b(?:{Pending}|reabr[a-z]*)\b")) return TaskState.Pending;
        if (Regex.IsMatch(n, $@"\b(?:{InProgress}|{StartVerbs}|trabajando en)\b")) return TaskState.InProgress;
        if (Regex.IsMatch(n, $@"\b(?:{Done}|{DoneVerbs})\b|^(?:por favor,?\s+)?{Polite}?(?:termin|complet|cierr|cerr|finali[zc])\w*\b|\bacab(?:o|amos) de (?:terminar|completar|cerrar|entregar|finalizar)\b")) return TaskState.Done;
        return null;
    }

    /// <summary>¿La frase afirma u ordena un cambio de estado (y no lo pregunta)?</summary>
    public static bool LooksLikeStatusChange(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200) return false;
        if ((text.Contains('?') || text.Contains('¿')) && !PoliteRequestRegex().IsMatch(Prepare(text))) return false;
        // «no sé si…», «avísame si…»: condición o duda. Con tilde («sí, ya está») es una afirmación.
        if (Regex.IsMatch(text.ToLowerInvariant(), @"(?<!\p{L})si(?!\p{L})")) return false;
        var n = Prepare(text);
        if (NotACommandRegex().IsMatch(n) || RelativeClauseRegex().IsMatch(n)) return false;
        if (DetectStatus(n) is null) return false;
        return ImperativeRegex().IsMatch(n) || AssertionRegex().IsMatch(n) || FirstPersonRegex().IsMatch(n) || VerbThenStateRegex().IsMatch(n)
               || (IdWithStateRegex().IsMatch(n) && !WishRegex().IsMatch(n));
    }

    /// <summary>
    /// Solo cambia el estado: sin fecha ni próximo paso. Esas frases las resuelve el chat directamente;
    /// las demás órdenes sobre tareas pasan por «Esto es lo que entendí».
    /// </summary>
    public static bool IsStatusOnly(string text, DateOnly today) =>
        LooksLikeStatusChange(text) && SpanishDates.Find(text, today) is null && !Regex.IsMatch(Prepare(text), @"\bproximo paso\b|\b(crea|crear|creame|anade|agrega|apunta|anota|registra)\b");

    public static TaskStatusRequest? Parse(string text, IReadOnlyList<TaskItem> tasks, TaskItem? openTask)
    {
        if (!LooksLikeStatusChange(text)) return null;
        var n = Prepare(text);
        var status = DetectStatus(n)!;
        var targets = new List<TaskItem>();
        var candidates = new List<TaskItem>();
        var missing = new List<string>();

        void Target(TaskItem t) { if (targets.All(x => x.Id != t.Id)) targets.Add(t); }

        // 1. Por identificador: lo más fiable.
        var ids = IdRegex().Matches(text.ToLowerInvariant()).Select(m => m.Groups[1].Value).Distinct().ToList();
        foreach (var id in ids)
        {
            var matches = ById(id, tasks);
            if (matches.Count == 1) Target(matches[0]);
            else if (matches.Count == 0) missing.Add(id);
            else if (openTask is not null && matches.Any(t => t.Id == openTask.Id)) Target(openTask);
            else candidates.AddRange(matches.Where(t => candidates.All(c => c.Id != t.Id)).Take(4));
        }
        if (ids.Count > 0) return new TaskStatusRequest(status, targets, candidates, missing);

        // 2. Por la tarea abierta o por las palabras del título.
        var reference = FillerRegex().Replace(n, " ");
        var keywords = SpanishText.Keywords(reference);
        if (keywords.Count == 0)
        {
            if (openTask is not null) Target(openTask);
            return new TaskStatusRequest(status, targets, candidates, missing);
        }
        var best = DictationParser.BestMatch(reference, tasks);
        if (openTask is not null && (RefersToOpenRegex().IsMatch(n) || best.Take(3).Any(t => t.Id == openTask.Id) || best.Count == 0))
        {
            // En el hilo de una tarea, lo normal es que se hable de ella; si las palabras no la nombran, se pregunta.
            if (best.Count == 0 && !RefersToOpenRegex().IsMatch(n)) candidates.Add(openTask); else Target(openTask);
        }
        else if (best.Count == 1 || (best.Count > 1 && Score(reference, best[0]) >= Score(reference, best[1]) + 0.25)) Target(best[0]);
        else candidates.AddRange(best.Take(4));
        return new TaskStatusRequest(status, targets, candidates, missing);
    }

    /// <summary>Tareas con ese identificador: primero las que lo llevan como clave o al principio del título.</summary>
    internal static List<TaskItem> ById(string id, IReadOnlyList<TaskItem> tasks)
    {
        var token = new Regex(@"(?<![\w.])" + Regex.Escape(id) + @"(?![\w]|\.\w)", RegexOptions.IgnoreCase);
        var exact = tasks.Where(t => string.Equals(t.Key?.Trim(), id, StringComparison.OrdinalIgnoreCase) || token.Match(t.Title.TrimStart()) is { Success: true, Index: 0 }).ToList();
        if (exact.Count > 0) return Prefer(exact);
        return Prefer(tasks.Where(t => token.IsMatch(t.Title)).ToList());

        // Si solo una sigue abierta, es esa.
        static List<TaskItem> Prefer(List<TaskItem> found)
        {
            var open = found.Where(t => t.Status != TaskState.Done).ToList();
            return open.Count == 1 ? open : found;
        }
    }

    private static double Score(string reference, TaskItem task)
    {
        var words = SpanishText.Keywords(reference).Select(SpanishText.Stem).ToList();
        if (words.Count == 0) return 0;
        var title = SpanishText.Keywords(task.Title + " " + task.Key + " " + task.Client).Select(SpanishText.Stem).ToHashSet();
        return words.Count(title.Contains) / (double)words.Count;
    }
}
