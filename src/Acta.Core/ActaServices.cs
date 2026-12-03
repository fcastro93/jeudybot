using Acta.Core.Ai;
using Acta.Core.Assistant;
using Acta.Core.Capture;
using Acta.Core.Data;
using Acta.Core.Indexing;
using Acta.Core.Meetings;
using Acta.Core.Setup;
using Acta.Core.Tasks;
using Acta.Core.Voice;

namespace Acta.Core;

/// <summary>Raíz de servicios de la app: los crea una vez a partir de la carpeta de datos.</summary>
public sealed class ActaServices : IDisposable
{
    /// <summary>Nombre del mutex que indica que la app (la ventana) está abierta.</summary>
    public const string AppMutexName = @"Local\Acta.App.EnEjecucion";

    public ActaServices(string? dataRoot = null)
    {
        Paths = new AppPaths(dataRoot);
        Log.Init(Paths);
        Settings = new SettingsStore(Paths);
        Db = new Database(Paths.Database);
        Tasks = new TaskRepository(Db);
        Meetings = new MeetingRepository(Db);
        Chat = new ChatRepository(Db);
        Clarifications = new ClarificationRepository(Db);
        Indexer = new WorkFolderIndexer(Db) { IncludeClaudeSessions = Settings.Current.ReadClaudeSessions };
        Search = new SearchService(Db);
        Media = new MediaTools(Paths, Settings);
        Ollama = new OllamaClient(Settings);
        Transcriber = new Transcriber(Paths, Settings);
        Speech = new SpeechService(Paths, Settings);
        Setup = new SetupService(Paths, Settings, Ollama, Transcriber, Speech, Media);
        Dictation = new DictationParser(Ollama, Settings);
        MeetingService = new MeetingService(Settings, Meetings, Tasks, Indexer, Media);
        Analyzer = new MeetingAnalyzer(Ollama, Settings);
        Recording = new RecordingController(Settings, Meetings, MeetingService, Media, Transcriber, Analyzer, Search);
        Scheduler = new MeetingScheduler(Meetings);
        Storage = new StorageManager(Db, Meetings);
        Assistant = new AssistantService(Chat, Tasks, Meetings, Indexer, Search, Ollama, Settings, Media);
        Claude = new ClaudeBridge(Paths, Settings, Indexer, Meetings, Clarifications);
    }

    public AppPaths Paths { get; }
    public SettingsStore Settings { get; }
    public Database Db { get; }
    public TaskRepository Tasks { get; }
    public MeetingRepository Meetings { get; }
    public ChatRepository Chat { get; }
    public ClarificationRepository Clarifications { get; }
    public WorkFolderIndexer Indexer { get; }
    public SearchService Search { get; }
    public MediaTools Media { get; }
    public OllamaClient Ollama { get; }
    public Transcriber Transcriber { get; }
    public SpeechService Speech { get; }
    public SetupService Setup { get; }
    public DictationParser Dictation { get; }
    public MeetingService MeetingService { get; }
    public MeetingAnalyzer Analyzer { get; }
    public RecordingController Recording { get; }
    public MeetingScheduler Scheduler { get; }
    public StorageManager Storage { get; }
    public AssistantService Assistant { get; }
    public ClaudeBridge Claude { get; }

    /// <summary>¿Hay una ventana de Acta abierta en esta sesión de Windows?</summary>
    public static bool IsAppRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(AppMutexName, out var m)) return false;
            m.Dispose();
            return true;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        Scheduler.Dispose();
        Indexer.Dispose();
        Speech.Dispose();
        Transcriber.Dispose();
    }
}
