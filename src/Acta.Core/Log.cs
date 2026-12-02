namespace Acta.Core;

/// <summary>Registro mínimo en archivo (registros\acta-AAAA-MM-DD.log). No sale del equipo.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _dir;

    public static void Init(AppPaths paths) => _dir = paths.Logs;

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("AVISO", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}";
        System.Diagnostics.Debug.WriteLine(line);
        if (_dir is null) return;
        try
        {
            lock (Gate)
                File.AppendAllText(Path.Combine(_dir, $"acta-{DateTime.Now:yyyy-MM-dd}.log"), line + Environment.NewLine);
        }
        catch { /* el registro nunca debe tumbar la app */ }
    }
}
