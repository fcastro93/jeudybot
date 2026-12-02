using System.Text.RegularExpressions;
using Acta.Core.Indexing;

namespace Acta.Core.Tasks;

public sealed record DateMatch(DateOnly Date, int Index, int Length, string Text);

/// <summary>Reconoce fechas dichas en español («el viernes», «mañana», «el 5 de diciembre», «en dos semanas»).</summary>
public static partial class SpanishDates
{
    private static readonly string[] Weekdays = ["lunes", "martes", "miercoles", "jueves", "viernes", "sabado", "domingo"];
    private static readonly string[] Months =
        ["enero", "febrero", "marzo", "abril", "mayo", "junio", "julio", "agosto", "septiembre", "octubre", "noviembre", "diciembre"];
    private static readonly Dictionary<string, int> Numbers = new()
    {
        ["un"] = 1, ["una"] = 1, ["uno"] = 1, ["dos"] = 2, ["tres"] = 3, ["cuatro"] = 4, ["cinco"] = 5, ["seis"] = 6, ["siete"] = 7,
        ["ocho"] = 8, ["nueve"] = 9, ["diez"] = 10, ["once"] = 11, ["doce"] = 12, ["quince"] = 15, ["veinte"] = 20, ["treinta"] = 30,
        ["primero"] = 1,
    };

    private const string Lead = @"(?:(?:para|antes de|a mas tardar|hasta|desde)\s+)?";

    [GeneratedRegex(Lead + @"(?:el\s+|al\s+|este\s+|el\s+proximo\s+|proximo\s+)?\b(lunes|martes|miercoles|jueves|viernes|sabado|domingo)\b(\s+(?:que viene|proximo|de la (?:proxima semana|semana que viene)))?")]
    private static partial Regex WeekdayRegex();

    [GeneratedRegex(Lead + @"(?:el\s+(?:dia\s+)?)?\b(\d{1,2}|primero|uno|dos|tres|cuatro|cinco|seis|siete|ocho|nueve|diez|once|doce|quince|veinte|treinta)\s+de\s+(enero|febrero|marzo|abril|mayo|junio|julio|agosto|septiembre|setiembre|octubre|noviembre|diciembre)(?:\s+(?:de|del)\s+(\d{4}))?")]
    private static partial Regex DayMonthRegex();

    [GeneratedRegex(Lead + @"(?:el\s+)?\b(\d{1,2})[/\-](\d{1,2})(?:[/\-](\d{2,4}))?\b")]
    private static partial Regex NumericRegex();

    [GeneratedRegex(Lead + @"\b(pasado manana|manana|hoy)\b(?!\s+(?:por|en)\s+la\s+manana\s+de)")]
    private static partial Regex RelativeDayRegex();

    [GeneratedRegex(@"\b(?:en|dentro de)\s+(\d{1,2}|un|una|dos|tres|cuatro|cinco|seis|siete|ocho|nueve|diez|quince)\s+(dia|dias|semana|semanas|mes|meses)\b")]
    private static partial Regex InRegex();

    [GeneratedRegex(Lead + @"\b(?:la\s+)?(?:proxima semana|semana que viene|semana proxima)\b")]
    private static partial Regex NextWeekRegex();

    [GeneratedRegex(Lead + @"\b(?:a\s+)?(?:fin|final|finales)\s+de\s+mes\b")]
    private static partial Regex EndOfMonthRegex();

    /// <summary>
    /// Primera fecha mencionada en el texto. Los índices se refieren al texto normalizado
    /// (<see cref="SpanishText.Normalize"/>), que conserva la longitud del original salvo tildes combinadas.
    /// </summary>
    public static DateMatch? Find(string text, DateOnly today)
    {
        var n = SpanishText.Normalize(text);
        var candidates = new List<DateMatch>();

        foreach (Match m in DayMonthRegex().Matches(n))
        {
            var day = int.TryParse(m.Groups[1].Value, out var d) ? d : Numbers.GetValueOrDefault(m.Groups[1].Value);
            var monthName = m.Groups[2].Value == "setiembre" ? "septiembre" : m.Groups[2].Value;
            var month = Array.IndexOf(Months, monthName) + 1;
            var year = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : today.Year;
            if (!TryDate(year, month, day, out var date)) continue;
            if (!m.Groups[3].Success && date < today.AddDays(-7)) date = date.AddYears(1);
            candidates.Add(new DateMatch(date, m.Index, m.Length, m.Value));
        }
        foreach (Match m in NumericRegex().Matches(n))
        {
            var day = int.Parse(m.Groups[1].Value);
            var month = int.Parse(m.Groups[2].Value);
            var year = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : today.Year;
            if (year < 100) year += 2000;
            if (!TryDate(year, month, day, out var date)) continue;
            if (!m.Groups[3].Success && date < today.AddDays(-7)) date = date.AddYears(1);
            candidates.Add(new DateMatch(date, m.Index, m.Length, m.Value));
        }
        foreach (Match m in RelativeDayRegex().Matches(n))
        {
            var offset = m.Groups[1].Value switch { "hoy" => 0, "manana" => 1, _ => 2 };
            // «por la mañana» no es «mañana».
            if (m.Groups[1].Value == "manana" && Regex.IsMatch(n[..m.Groups[1].Index], @"(por|en|de|esta)\s+la\s*$")) continue;
            candidates.Add(new DateMatch(today.AddDays(offset), m.Index, m.Length, m.Value));
        }
        foreach (Match m in WeekdayRegex().Matches(n))
        {
            var target = Array.IndexOf(Weekdays, m.Groups[1].Value);
            var current = ((int)today.DayOfWeek + 6) % 7;
            var delta = (target - current + 7) % 7;
            if (delta == 0) delta = 7;
            // «el viernes de la próxima semana»: se salta a la semana siguiente si cae en esta.
            if (m.Groups[2].Success && m.Groups[2].Value.Contains("semana") && current + delta < 7) delta += 7;
            candidates.Add(new DateMatch(today.AddDays(delta), m.Index, m.Length, m.Value));
        }
        foreach (Match m in InRegex().Matches(n))
        {
            var count = int.TryParse(m.Groups[1].Value, out var c) ? c : Numbers.GetValueOrDefault(m.Groups[1].Value, 1);
            var unit = m.Groups[2].Value;
            var date = unit.StartsWith("dia") ? today.AddDays(count) : unit.StartsWith("semana") ? today.AddDays(7 * count) : today.AddMonths(count);
            candidates.Add(new DateMatch(date, m.Index, m.Length, m.Value));
        }
        foreach (Match m in NextWeekRegex().Matches(n))
        {
            // Si ya hay un día de la semana que incluye esta expresión, gana aquel.
            if (candidates.Any(c => m.Index >= c.Index && m.Index < c.Index + c.Length)) continue;
            var current = ((int)today.DayOfWeek + 6) % 7;
            candidates.Add(new DateMatch(today.AddDays(7 - current), m.Index, m.Length, m.Value));
        }
        foreach (Match m in EndOfMonthRegex().Matches(n))
            candidates.Add(new DateMatch(new DateOnly(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month)), m.Index, m.Length, m.Value));

        return candidates.OrderBy(c => c.Index).ThenByDescending(c => c.Length).FirstOrDefault();
    }

    private static bool TryDate(int year, int month, int day, out DateOnly date)
    {
        date = default;
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
        date = new DateOnly(year, month, day);
        return true;
    }

    /// <summary>Quita del texto original el tramo de la fecha encontrada.</summary>
    public static string Remove(string original, DateMatch match)
    {
        // La normalización conserva las posiciones cuando el texto está en forma compuesta (lo habitual).
        var composed = original.Normalize(System.Text.NormalizationForm.FormC);
        if (SpanishText.Normalize(composed).Length != composed.Length || match.Index + match.Length > composed.Length) return original;
        var result = composed.Remove(match.Index, match.Length);
        return Regex.Replace(result, @"\s{2,}", " ").Replace(" ,", ",").Replace(" .", ".").Trim();
    }

    public static string Friendly(DateOnly date, DateOnly today)
    {
        var culture = new System.Globalization.CultureInfo("es-ES");
        var diff = date.DayNumber - today.DayNumber;
        var label = date.ToString("dddd d 'de' MMMM", culture);
        if (date.Year != today.Year) label += " de " + date.Year;
        return diff switch { 0 => $"hoy, {label}", 1 => $"mañana, {label}", _ => label };
    }
}
