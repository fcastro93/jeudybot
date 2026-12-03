using System.Text.Json;
using System.Text.Json.Serialization;

namespace Acta.Core;

/// <summary>Fuente de video elegida para grabar: un monitor o una ventana.</summary>
public sealed class VideoSourceSetting
{
    /// <summary>"monitor" o "ventana".</summary>
    public string Kind { get; set; } = "monitor";
    /// <summary>Nombre del dispositivo del monitor (p. ej. \\.\DISPLAY1).</summary>
    public string? MonitorDevice { get; set; }
    /// <summary>Nombre del proceso dueño de la ventana (p. ej. "ms-teams").</summary>
    public string? ProcessName { get; set; }
    /// <summary>Fragmento del título para volver a encontrar la ventana al iniciar una grabación programada.</summary>
    public string? TitleHint { get; set; }
    public string? DisplayName { get; set; }
}

public sealed class AppSettings
{
    public bool SetupCompleted { get; set; }
    /// <summary>Tareas propuestas desde la bitácora que el usuario decidió no pasar al tablero.</summary>
    public List<string> IgnoredTaskSuggestions { get; set; } = [];

    /// <summary>Leer también (solo lectura) las conversaciones de Claude Code de la carpeta de trabajo guardadas en este equipo.</summary>
    public bool ReadClaudeSessions { get; set; } = true;
    public string? WorkFolder { get; set; }
    public string? RecordingsFolder { get; set; }

    public string OllamaUrl { get; set; } = "http://127.0.0.1:11434";
    public string? ChatModel { get; set; }

    /// <summary>Nombre de archivo del modelo de Whisper dentro de componentes\whisper.</summary>
    public string? WhisperModel { get; set; }

    /// <summary>"sistema" (voz de Windows) o "piper".</summary>
    public string TtsEngine { get; set; } = "sistema";
    public string? TtsVoice { get; set; }
    public bool SpeakAnswers { get; set; } = true;

    /// <summary>Micrófono (entrada) para dictar y grabar. Null = el predeterminado de Windows.</summary>
    public string? MicDeviceId { get; set; }
    /// <summary>Salida por la que la app lee respuestas y reproduce pruebas. Null = la predeterminada.</summary>
    public string? OutputDeviceId { get; set; }
    /// <summary>Dispositivo de salida donde suena la llamada (se graba su audio). Null = el predeterminado.</summary>
    public string? CallOutputDeviceId { get; set; }
    /// <summary>"aplicacion" (solo el audio de la app de reunión) o "sistema" (todo lo que suena).</summary>
    public string CallAudioMode { get; set; } = "sistema";
    public string? CallAudioProcess { get; set; }
    public VideoSourceSetting? VideoSource { get; set; }
    public int Fps { get; set; } = 10;

    /// <summary>Rutas opcionales a componentes ya instalados en el equipo (se reutilizan).</summary>
    public string? FfmpegPath { get; set; }
    public string? PiperPath { get; set; }
    public string? PiperVoicePath { get; set; }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _file;
    private readonly object _gate = new();

    public SettingsStore(AppPaths paths)
    {
        _file = paths.SettingsFile;
        Current = Load();
    }

    public AppSettings Current { get; private set; }
    public event Action? Changed;

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_file))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_file), Json) ?? new AppSettings();
        }
        catch (Exception ex) { Log.Warn($"No se pudo leer config.json: {ex.Message}"); }
        return new AppSettings();
    }

    /// <summary>Vuelve a leer el archivo (lo usa la app cuando el comando local cambia algo).</summary>
    public void Reload() { lock (_gate) Current = Load(); }

    public void Save()
    {
        lock (_gate)
        {
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Current, Json));
            File.Move(tmp, _file, overwrite: true);
        }
        Changed?.Invoke();
    }

    public void Update(Action<AppSettings> change)
    {
        lock (_gate) change(Current);
        Save();
    }
}
