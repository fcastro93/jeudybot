using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Acta.Core.Indexing;

/// <summary>Utilidades de texto en español: normalización, palabras vacías y raíces para la búsqueda.</summary>
public static partial class SpanishText
{
    private static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "a", "al", "algo", "ante", "antes", "aqui", "asi", "aun", "bien", "cada", "como", "con", "cual", "cuales", "cuando",
        "cuanto", "de", "del", "desde", "donde", "dos", "el", "ella", "ellas", "ellos", "en", "entre", "era", "es", "esa",
        "esas", "ese", "eso", "esos", "esta", "estaba", "estan", "estas", "este", "esto", "estos", "fue", "fueron", "ha",
        "han", "hasta", "hay", "hace", "hacer", "hizo", "hecho", "la", "las", "le", "les", "lo", "los", "mas", "me", "mi",
        "mis", "mucho", "muy", "ni", "no", "nos", "o", "otra", "otro", "para", "pero", "poco", "por", "porque", "que",
        "quien", "se", "sea", "ser", "si", "sin", "sobre", "son", "su", "sus", "tambien", "te", "tiene", "tienen", "todo",
        "todos", "tu", "un", "una", "uno", "unos", "unas", "y", "ya", "yo", "e", "u", "the", "of", "and",
        "dime", "quiero", "puedes", "podrias", "favor", "saber", "cuentame", "explicame", "muestrame", "dame",
        "paso", "pasa", "hubo", "habia", "tenemos", "tengo", "hicimos", "hicieron",
    };

    /// <summary>Minúsculas y sin tildes ni diéresis ("Bitácora" → "bitacora").</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var d = text.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}\-_]*")]
    private static partial Regex WordRegex();

    /// <summary>Palabras normalizadas del texto, en orden.</summary>
    public static List<string> Words(string? text) =>
        WordRegex().Matches(Normalize(text)).Select(m => m.Value.Trim('-', '_')).Where(w => w.Length > 0).ToList();

    public static bool IsStopword(string normalizedWord) => Stopwords.Contains(normalizedWord);

    /// <summary>Palabras con significado (sin palabras vacías), sin repetir.</summary>
    public static List<string> Keywords(string? text) =>
        Words(text).Where(w => !Stopwords.Contains(w) && (w.Length > 1 || char.IsLetterOrDigit(w[0]))).Distinct().ToList();

    private static readonly string[] Suffixes =
    [
        "aciones", "amiento", "imiento", "amente", "acion", "adora", "ador", "ieron", "aron", "ando", "iendo",
        "ados", "adas", "idos", "idas", "ado", "ada", "ido", "ida", "ara", "era", "ira", "aba", "ia",
        "es", "os", "as", "ar", "er", "ir", "o", "a", "e", "s",
    ];

    /// <summary>Raíz aproximada para buscar por prefijo ("cambió", "cambios", "cambiaron" → "cambi").</summary>
    public static string Stem(string normalizedWord)
    {
        if (normalizedWord.Length <= 4 || normalizedWord.Any(char.IsDigit)) return normalizedWord;
        foreach (var s in Suffixes)
            if (normalizedWord.EndsWith(s, StringComparison.Ordinal) && normalizedWord.Length - s.Length >= 4)
                return normalizedWord[..^s.Length];
        return normalizedWord;
    }

    /// <summary>Convierte una pregunta en una consulta FTS5 (términos unidos con OR, por prefijo).</summary>
    public static string? ToFtsQuery(IEnumerable<string> keywords)
    {
        var parts = new List<string>();
        foreach (var k in keywords.Distinct())
        {
            var clean = new string(k.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
            if (clean.Length == 0) continue;
            var stem = Stem(clean);
            // Las palabras cortas y las claves ("a", "t-002") se buscan exactas; el resto por prefijo.
            parts.Add(stem.Length >= 4 && stem.All(char.IsLetter) ? $"\"{stem}\"*" : $"\"{clean}\"");
        }
        return parts.Count == 0 ? null : string.Join(" OR ", parts);
    }

    /// <summary>Proporción de palabras de <paramref name="expected"/> presentes en <paramref name="actual"/>.</summary>
    public static double WordOverlap(string expected, string actual)
    {
        var e = Words(expected).Select(Stem).ToList();
        if (e.Count == 0) return 0;
        var a = Words(actual).Select(Stem).ToHashSet();
        return e.Count(a.Contains) / (double)e.Count;
    }

    public static bool ContainsNormalized(string? haystack, string? needle) =>
        !string.IsNullOrWhiteSpace(needle) && Normalize(haystack).Contains(Normalize(needle), StringComparison.Ordinal);

    public static string Truncate(string text, int max)
    {
        text = text.Trim();
        if (text.Length <= max) return text;
        var cut = text.LastIndexOf(' ', Math.Min(max, text.Length - 1));
        return text[..(cut > max / 2 ? cut : max)].TrimEnd(',', ';', ':', ' ') + "…";
    }

    [GeneratedRegex(@"(?<=[\.\!\?…])\s+(?=[\p{Lu}¿¡«""])")]
    private static partial Regex SentenceSplit();

    public static List<string> Sentences(string text) =>
        SentenceSplit().Split(text.Replace("\r", "")).SelectMany(s => s.Split('\n'))
            .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
}
