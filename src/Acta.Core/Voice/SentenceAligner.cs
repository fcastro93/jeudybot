using System.Text;

namespace Acta.Core.Voice;

/// <summary>
/// Whisper corta los segmentos por tiempo, a veces a mitad de frase («…enviar el reporte de facturas» /
/// «afectadas el viernes. Queda pendiente…»). Aquí se reagrupan por oraciones, repartiendo el tiempo de
/// cada segmento entre sus caracteres, para que cada cita, acuerdo o tarea quede completa y con su minuto.
/// </summary>
public static class SentenceAligner
{
    private const double MaxSeconds = 28;
    private const int MaxChars = 420;
    private static readonly string[] Abbreviations = ["sr", "sra", "srta", "dr", "dra", "ing", "lic", "etc", "ej", "aprox", "núm", "num", "pág", "pag", "art", "tel", "vs", "ud", "uds"];

    public static List<SpokenSegment> Align(IReadOnlyList<SpokenSegment> segments)
    {
        var result = new List<SpokenSegment>();
        var text = new StringBuilder();
        double start = 0, end = 0;

        void Flush()
        {
            var t = text.ToString().Trim();
            if (t.Length > 0) result.Add(new SpokenSegment(start, Math.Max(end, start), t));
            text.Clear();
        }

        foreach (var segment in segments)
        {
            var s = segment.Text.Trim();
            if (s.Length == 0) continue;
            // Un silencio largo o un tramo ya muy extenso cierran lo acumulado aunque no haya punto.
            if (text.Length > 0 && (segment.Start - end > 2.5 || segment.End - start > MaxSeconds || text.Length + s.Length > MaxChars)) Flush();

            double TimeAt(int index) => segment.Start + (segment.End - segment.Start) * index / s.Length;
            var from = 0;
            for (var i = 0; i < s.Length; i++)
            {
                if (!IsSentenceEnd(s, i)) continue;
                Append(s[from..(i + 1)], TimeAt(from), TimeAt(i + 1));
                Flush();
                from = i + 1;
            }
            if (from < s.Length) Append(s[from..], TimeAt(from), segment.End);
        }
        Flush();
        return result;

        void Append(string piece, double pieceStart, double pieceEnd)
        {
            if (string.IsNullOrWhiteSpace(piece)) return;
            if (text.Length == 0) start = pieceStart; else text.Append(' ');
            text.Append(piece.Trim());
            end = pieceEnd;
        }
    }

    /// <summary>¿Termina una oración en esta posición? No corta cifras («4.300»), siglas ni abreviaturas («Sr. Pérez»).</summary>
    private static bool IsSentenceEnd(string s, int i)
    {
        var c = s[i];
        if (c is not ('.' or '?' or '!' or '…')) return false;
        if (i + 1 < s.Length && !char.IsWhiteSpace(s[i + 1])) return false;   // «4.300», «archivo.txt», «...»
        if (c != '.') return true;
        var wordStart = i;
        while (wordStart > 0 && char.IsLetter(s[wordStart - 1])) wordStart--;
        var word = s[wordStart..i];
        if (word.Length == 1 && wordStart > 0 && s[wordStart - 1] == '.') return false;   // siglas: «S.A.»
        return !Abbreviations.Contains(word.ToLowerInvariant());
    }
}
