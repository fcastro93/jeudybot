namespace Acta.Core;

/// <summary>
/// Ubicaciones de los datos propios de la app. Todo vive fuera del repositorio y fuera de la
/// carpeta de trabajo del usuario (que solo se lee). La raíz por defecto es %LOCALAPPDATA%\Acta;
/// la variable de entorno ACTA_DATOS la cambia (útil para desarrollo y pruebas con datos ficticios).
/// </summary>
public sealed class AppPaths
{
    public const string DataRootEnvVar = "ACTA_DATOS";

    public AppPaths(string? root = null)
    {
        Root = Path.GetFullPath(root ?? DefaultRoot());
        Directory.CreateDirectory(Root);
        foreach (var d in new[] { Components, Logs, Share, Temp }) Directory.CreateDirectory(d);
    }

    public static string DefaultRoot()
    {
        var env = Environment.GetEnvironmentVariable(DataRootEnvVar);
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Acta");
    }

    public static string DefaultRecordingsFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Acta");

    public string Root { get; }
    public string Database => Path.Combine(Root, "acta.db");
    public string SettingsFile => Path.Combine(Root, "config.json");
    public string Components => Path.Combine(Root, "componentes");
    public string FfmpegDir => Path.Combine(Components, "ffmpeg");
    public string WhisperDir => Path.Combine(Components, "whisper");
    public string PiperDir => Path.Combine(Components, "piper");
    public string Downloads => Path.Combine(Components, "descargas");
    public string Logs => Path.Combine(Root, "registros");
    public string Share => Path.Combine(Root, "compartir");
    public string Temp => Path.Combine(Root, "tmp");

    public string NewTempFile(string extension)
    {
        Directory.CreateDirectory(Temp);
        return Path.Combine(Temp, Guid.NewGuid().ToString("N") + extension);
    }
}
