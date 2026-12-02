using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acta.Core.Data;
using Acta.Core.Tasks;

namespace Acta.Core.Cli;

/// <summary>
/// Comando local (acta-cli) para que Claude Code u otra herramienta prepare o programe una reunión.
/// Solo escribe en la base local de Acta; la grabación la controla siempre la app.
/// </summary>
public static class LocalCommand
{
    public const int ExitOk = 0;
    public const int ExitUsage = 1;
    /// <summary>La reunión quedó preparada, pero falta algo para lo que se pidió.</summary>
    public const int ExitIncomplete = 2;

    public const string Help = """
        acta-cli: prepara o programa reuniones en Acta desde la terminal.

        USO
          acta-cli reunion preparar --titulo "Texto" [opciones]
          acta-cli reunion listar [--json]
          acta-cli reunion cancelar <id> [--json]
          acta-cli estado [--json]

        OPCIONES DE «reunion preparar»
          --titulo "Texto"        Título de la reunión (obligatorio).
          --tipo <tipo>           diaria | semanal | cliente | incidente | otra (por defecto: otra).
          --cliente "Nombre"      Cliente relacionado.
          --proyecto "Nombre"     Proyecto relacionado.
          --incidente "Clave"     Incidente relacionado (p. ej. INC-204).
          --tarea <clave|id>      Tarea del tablero relacionada (p. ej. T-001).
          --inicio "<fecha hora>" Inicio: "2026-12-03 15:00", "15:00" (hoy), "mañana 9:30".
          --en-minutos <n>        Alternativa a --inicio: empieza dentro de n minutos.
          --grabar                Programa el inicio de la grabación un minuto antes.
          --anticipacion <seg>    Segundos de anticipación de la grabación (por defecto: 60).
          --notas "Texto"         Notas de preparación.
          --abrir-app             Abre Acta si no está abierta (hace falta para que grabe).
          --json                  Respuesta en JSON.

        La respuesta indica qué se preparó, a qué hora se intentará iniciar la grabación y qué falta.
        Códigos de salida: 0 = listo; 1 = uso incorrecto; 2 = preparada, pero falta algo.
        """;

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <param name="appRunning">¿Está abierta la ventana de Acta? (inyectable para pruebas).</param>
    /// <param name="openApp">Abre la app; devuelve false si no la encontró.</param>
    public static int Run(string[] args, TextWriter output, ActaServices services, Func<bool>? appRunning = null, Func<bool>? openApp = null, DateTime? now = null)
    {
        appRunning ??= ActaServices.IsAppRunning;
        var clock = now ?? DateTime.Now;
        var (positional, options, error) = Parse(args);
        var json = options.ContainsKey("json");

        int Fail(string message)
        {
            if (json) output.WriteLine(new JsonObject { ["ok"] = false, ["error"] = message }.ToJsonString(JsonOut));
            else { output.WriteLine("Error: " + message); output.WriteLine("Usa «acta-cli ayuda» para ver las opciones."); }
            return ExitUsage;
        }

        if (error is not null) return Fail(error);
        if (positional.Count == 0 || positional[0] is "ayuda" or "help" || options.ContainsKey("ayuda") || options.ContainsKey("help"))
        {
            output.WriteLine(Help);
            return ExitOk;
        }

        try
        {
            return (positional[0], positional.ElementAtOrDefault(1)) switch
            {
                ("reunion" or "reunión", "preparar" or "programar") => Prepare(options, positional[1] == "programar", output, services, appRunning, openApp, clock, json, Fail),
                ("reunion" or "reunión", "listar") => List(output, services, json),
                ("reunion" or "reunión", "cancelar") => Cancel(positional.ElementAtOrDefault(2), output, services, json, Fail),
                ("estado", _) => Status(output, services, appRunning, json),
                _ => Fail($"No reconozco «{string.Join(' ', positional)}»."),
            };
        }
        catch (Exception ex)
        {
            Log.Error("acta-cli", ex);
            return Fail(ex.Message);
        }
    }

    // ---------- reunion preparar ----------

    private static int Prepare(Dictionary<string, string> o, bool forceRecord, TextWriter output, ActaServices services,
        Func<bool> appRunning, Func<bool>? openApp, DateTime now, bool json, Func<string, int> fail)
    {
        if (!o.TryGetValue("titulo", out var title) || string.IsNullOrWhiteSpace(title)) return fail("Falta --titulo.");
        var kind = o.GetValueOrDefault("tipo", MeetingKind.Other).ToLowerInvariant();
        if (!MeetingKind.All.Contains(kind)) return fail($"El tipo «{kind}» no existe. Usa: {string.Join(", ", MeetingKind.All)}.");

        DateTime? start = null;
        if (o.TryGetValue("en-minutos", out var inMinutes))
        {
            if (!double.TryParse(inMinutes, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) || minutes < 0)
                return fail("--en-minutos debe ser un número (p. ej. 15).");
            start = now.AddMinutes(minutes);
        }
        else if (o.TryGetValue("inicio", out var when))
        {
            start = ParseStart(when, now);
            if (start is null) return fail($"No entiendo la fecha «{when}». Ejemplos: \"2026-12-03 15:00\", \"15:00\", \"mañana 9:30\".");
        }

        var lead = 60;
        if (o.TryGetValue("anticipacion", out var leadText) && (!int.TryParse(leadText, out lead) || lead is < 0 or > 3600))
            return fail("--anticipacion debe estar entre 0 y 3600 segundos.");

        TaskItem? task = null;
        if (o.TryGetValue("tarea", out var taskRef))
        {
            task = services.Tasks.GetByKey(taskRef) ?? (long.TryParse(taskRef, out var id) ? services.Tasks.Get(id) : null);
            if (task is null) return fail($"No hay ninguna tarea «{taskRef}» en el tablero.");
        }

        var meeting = new Meeting
        {
            Title = title.Trim(), Kind = kind, ScheduledAt = start, Origin = "comando", PrepNotes = o.GetValueOrDefault("notas"),
            Client = o.GetValueOrDefault("cliente") ?? task?.Client,
            Project = o.GetValueOrDefault("proyecto") ?? task?.Project,
            Incident = o.GetValueOrDefault("incidente") ?? task?.Incident,
            TaskId = task?.Id,
        };

        var record = forceRecord || o.ContainsKey("grabar");
        var prepared = new List<string>();
        var missing = new List<string>();
        var notices = new List<string>();
        Meetings.ReadinessReport? readiness = null;

        if (record)
        {
            readiness = services.MeetingService.Schedule(meeting, lead);
            missing.AddRange(readiness.Missing);
            notices.AddRange(readiness.Notices);
        }
        else services.MeetingService.Prepare(meeting);

        prepared.Add($"Reunión «{meeting.Title}» ({meeting.Kind}) guardada en Acta con el número {meeting.Id}.");
        if (start is { } s) prepared.Add($"Inicio previsto: {Friendly(s, now)}.");
        var links = new[] { meeting.Client is null ? null : $"cliente {meeting.Client}", meeting.Project is null ? null : $"proyecto {meeting.Project}",
            meeting.Incident is null ? null : $"incidente {meeting.Incident}", task is null ? null : $"tarea «{task.Title}»" }.Where(x => x is not null).ToList();
        if (links.Count > 0) prepared.Add("Vinculada a: " + string.Join(", ", links) + ".");

        var context = services.MeetingService.ContextFor(meeting);
        if (context.PendingTasks.Count > 0)
            prepared.Add($"Pendientes relacionados ({context.PendingTasks.Count}): " + string.Join("; ", context.PendingTasks.Take(5).Select(t => t.Title)) + (context.PendingTasks.Count > 5 ? "…" : "") + ".");
        if (context.Documents.Count > 0)
            prepared.Add($"Documentos relacionados ({context.Documents.Count}): " + string.Join(", ", context.Documents.Take(8).Select(d => d.Path)) + (context.Documents.Count > 8 ? "…" : "") + ".");

        var settings = services.Settings.Current;
        if (!settings.SetupCompleted) missing.Add("La configuración inicial de Acta no está terminada: abre Acta y completa el asistente.");

        var scheduled = meeting is { Status: MeetingStatus.Scheduled, AutoStartAt: not null };
        var running = appRunning();
        var opened = false;
        if (scheduled && !running && o.ContainsKey("abrir-app") && openApp is not null)
        {
            opened = openApp();
            if (opened) { running = true; notices.Add("Se abrió Acta para que pueda iniciar la grabación."); }
            else notices.Add("No se encontró Acta.exe junto a acta-cli.exe; ábrela a mano.");
        }
        if (scheduled && !running)
            missing.Add($"Acta no está abierta: la grabación solo empieza si la app está abierta a las {meeting.AutoStartAt:HH:mm}. Ábrela (o repite el comando con --abrir-app).");
        if (!record && start is not null)
            notices.Add("No se programó la grabación (no se pidió --grabar): habrá que iniciarla desde Acta.");
        if (record && start is null && !missing.Any(m => m.Contains("fecha y hora")))
            missing.Add("La reunión no tiene fecha y hora.");

        string attempt = scheduled
            ? $"Acta intentará iniciar la grabación {Friendly(meeting.AutoStartAt!.Value, now)} ({(meeting.LeadSeconds == 60 ? "un minuto" : meeting.LeadSeconds + " s")} antes del inicio)."
            : record ? "La grabación NO quedó programada." : "No se pidió programar la grabación.";

        if (json)
        {
            var node = new JsonObject
            {
                ["ok"] = true,
                ["reunion"] = MeetingJson(meeting),
                ["preparado"] = new JsonArray(prepared.Select(p => (JsonNode)p).ToArray()),
                ["grabacion"] = new JsonObject
                {
                    ["solicitada"] = record, ["programada"] = scheduled,
                    ["intento_inicio"] = scheduled ? meeting.AutoStartAt!.Value.ToString("yyyy-MM-ddTHH:mm:ss") : null,
                    ["video"] = readiness?.VideoDescription, ["microfono"] = readiness?.MicDescription, ["audio_llamada"] = readiness?.CallDescription,
                },
                ["falta"] = new JsonArray(missing.Select(p => (JsonNode)p).ToArray()),
                ["avisos"] = new JsonArray(notices.Select(p => (JsonNode)p).ToArray()),
                ["app_abierta"] = running,
            };
            output.WriteLine(node.ToJsonString(JsonOut));
        }
        else
        {
            output.WriteLine("PREPARADO");
            foreach (var p in prepared) output.WriteLine("  - " + p);
            output.WriteLine();
            output.WriteLine("GRABACIÓN");
            output.WriteLine("  - " + attempt);
            if (readiness is not null)
            {
                if (readiness.VideoDescription is not null) output.WriteLine("  - Video: " + readiness.VideoDescription);
                if (readiness.MicDescription is not null) output.WriteLine("  - Micrófono (tu voz): " + readiness.MicDescription);
                if (readiness.CallDescription is not null) output.WriteLine("  - Audio de la llamada: " + readiness.CallDescription);
            }
            output.WriteLine();
            output.WriteLine("FALTA");
            if (missing.Count == 0) output.WriteLine("  - Nada.");
            foreach (var m in missing) output.WriteLine("  - " + m);
            if (notices.Count > 0)
            {
                output.WriteLine();
                output.WriteLine("AVISOS");
                foreach (var n in notices) output.WriteLine("  - " + n);
            }
        }
        return missing.Count == 0 ? ExitOk : ExitIncomplete;
    }

    // ---------- listar / cancelar / estado ----------

    private static int List(TextWriter output, ActaServices services, bool json)
    {
        var upcoming = services.Meetings.All()
            .Where(m => m.Status is MeetingStatus.Prepared or MeetingStatus.Scheduled or MeetingStatus.Recording)
            .OrderBy(m => m.ScheduledAt ?? DateTime.MaxValue).ToList();
        if (json)
        {
            output.WriteLine(new JsonObject { ["ok"] = true, ["reuniones"] = new JsonArray(upcoming.Select(m => (JsonNode)MeetingJson(m)).ToArray()) }.ToJsonString(JsonOut));
            return ExitOk;
        }
        if (upcoming.Count == 0) output.WriteLine("No hay reuniones preparadas ni programadas.");
        foreach (var m in upcoming)
            output.WriteLine($"{m.Id,4}  {(m.ScheduledAt is { } s ? s.ToString("dd/MM HH:mm") : "sin hora  "),-11}  {m.Status,-10}  {m.Title}" +
                             (m.AutoStartAt is { } a ? $"  (graba desde {a:HH:mm})" : ""));
        return ExitOk;
    }

    private static int Cancel(string? idText, TextWriter output, ActaServices services, bool json, Func<string, int> fail)
    {
        if (!long.TryParse(idText, out var id) || services.Meetings.Get(id) is not { } meeting) return fail("Indica el número de una reunión existente: acta-cli reunion cancelar <id>.");
        if (meeting.Status == MeetingStatus.Recording) return fail("Esa reunión se está grabando; detén la grabación desde Acta.");
        services.MeetingService.CancelSchedule(id);
        meeting = services.Meetings.Get(id)!;
        if (json) output.WriteLine(new JsonObject { ["ok"] = true, ["reunion"] = MeetingJson(meeting) }.ToJsonString(JsonOut));
        else output.WriteLine($"Se canceló el inicio automático de «{meeting.Title}». La reunión sigue preparada en Acta.");
        return ExitOk;
    }

    private static int Status(TextWriter output, ActaServices services, Func<bool> appRunning, bool json)
    {
        var settings = services.Settings.Current;
        var readiness = services.MeetingService.CheckReadiness(requireSourcesAvailableNow: false);
        var running = appRunning();
        var next = services.Scheduler.Next();
        if (json)
        {
            output.WriteLine(new JsonObject
            {
                ["ok"] = true, ["app_abierta"] = running, ["configuracion_terminada"] = settings.SetupCompleted,
                ["lista_para_grabar"] = readiness.Ready,
                ["video"] = readiness.VideoDescription, ["microfono"] = readiness.MicDescription, ["audio_llamada"] = readiness.CallDescription,
                ["falta"] = new JsonArray(readiness.Missing.Select(p => (JsonNode)p).ToArray()),
                ["avisos"] = new JsonArray(readiness.Notices.Select(p => (JsonNode)p).ToArray()),
                ["proxima_grabacion"] = next is null ? null : MeetingJson(next),
            }.ToJsonString(JsonOut));
            return ExitOk;
        }
        output.WriteLine($"Acta {(running ? "está abierta" : "NO está abierta")}. Configuración inicial {(settings.SetupCompleted ? "terminada" : "sin terminar")}.");
        output.WriteLine(readiness.Ready ? "Lista para grabar." : "No puede grabar todavía:");
        foreach (var m in readiness.Missing) output.WriteLine("  - " + m);
        if (readiness.VideoDescription is not null) output.WriteLine("Video: " + readiness.VideoDescription);
        if (readiness.MicDescription is not null) output.WriteLine("Micrófono: " + readiness.MicDescription);
        if (readiness.CallDescription is not null) output.WriteLine("Audio de la llamada: " + readiness.CallDescription);
        foreach (var n in readiness.Notices) output.WriteLine("Aviso: " + n);
        output.WriteLine(next is null ? "No hay grabaciones programadas." : $"Próxima grabación: «{next.Title}», se intentará iniciar el {next.AutoStartAt:dd/MM} a las {next.AutoStartAt:HH:mm}.");
        return ExitOk;
    }

    // ---------- utilidades ----------

    private static JsonObject MeetingJson(Meeting m) => new()
    {
        ["id"] = m.Id, ["titulo"] = m.Title, ["tipo"] = m.Kind, ["cliente"] = m.Client, ["proyecto"] = m.Project, ["incidente"] = m.Incident,
        ["tarea_id"] = m.TaskId, ["inicio"] = m.ScheduledAt?.ToString("yyyy-MM-ddTHH:mm:ss"), ["estado"] = m.Status, ["detalle"] = m.StatusDetail,
        ["intento_inicio_grabacion"] = m.AutoStartAt?.ToString("yyyy-MM-ddTHH:mm:ss"),
    };

    private static string Friendly(DateTime when, DateTime now)
    {
        var day = when.Date == now.Date ? "hoy" : when.Date == now.Date.AddDays(1) ? "mañana" : "el " + when.ToString("dddd d 'de' MMMM", CultureInfo.GetCultureInfo("es-ES"));
        return $"{day} a las {when:HH:mm}";
    }

    /// <summary>"2026-12-03 15:00", "03/12/2026 15:00", "15:00" (hoy), "mañana 9:30", "viernes 10:00".</summary>
    public static DateTime? ParseStart(string text, DateTime now)
    {
        text = text.Trim();
        string[] formats =
        [
            "yyyy-MM-dd HH:mm", "yyyy-MM-dd H:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss",
            "dd/MM/yyyy HH:mm", "dd/MM/yyyy H:mm", "d/M/yyyy H:mm", "dd/MM/yyyy HH:mm:ss",
        ];
        if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact)) return exact;

        var timeMatch = System.Text.RegularExpressions.Regex.Match(text, @"(\d{1,2})[:.h](\d{2})(?::(\d{2}))?\s*$");
        if (!timeMatch.Success) return null;
        var hour = int.Parse(timeMatch.Groups[1].Value);
        var minute = int.Parse(timeMatch.Groups[2].Value);
        var second = timeMatch.Groups[3].Success ? int.Parse(timeMatch.Groups[3].Value) : 0;
        if (hour > 23 || minute > 59 || second > 59) return null;
        var dayText = text[..timeMatch.Index].Trim().TrimEnd(',').Replace(" a las", "").Trim();
        var today = DateOnly.FromDateTime(now);
        DateOnly day;
        if (dayText.Length == 0 || Indexing.SpanishText.Normalize(dayText) == "hoy") day = today;
        // Una fecha con año por delante nunca se interpreta como día-mes («2026-12-02» no es el 12 de febrero).
        else if (System.Text.RegularExpressions.Regex.IsMatch(dayText, @"^\d{4}[-/]"))
        {
            if (!DateOnly.TryParseExact(dayText, ["yyyy-MM-dd", "yyyy/MM/dd", "yyyy-M-d"], CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) return null;
        }
        else if (SpanishDates.Find(dayText, today) is { } found) day = found.Date;
        else return null;
        return day.ToDateTime(new TimeOnly(hour, minute, second));
    }

    private static readonly HashSet<string> Flags = ["grabar", "json", "abrir-app", "ayuda", "help"];

    private static (List<string> Positional, Dictionary<string, string> Options, string? Error) Parse(string[] args)
    {
        var positional = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--")) { positional.Add(positional.Count < 2 ? a.ToLowerInvariant() : a); continue; }
            var name = a[2..];
            string? value = null;
            var eq = name.IndexOf('=');
            if (eq > 0) { value = name[(eq + 1)..]; name = name[..eq]; }
            name = Indexing.SpanishText.Normalize(name).Replace(' ', '-');
            if (Flags.Contains(name)) { options[name] = "si"; continue; }
            if (value is null)
            {
                if (i + 1 >= args.Length) return (positional, options, $"A la opción --{name} le falta un valor.");
                value = args[++i];
            }
            options[name] = value;
        }
        return (positional, options, null);
    }
}
