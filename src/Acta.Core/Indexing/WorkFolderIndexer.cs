using System.Text.Json;
using Acta.Core.Data;

namespace Acta.Core.Indexing;

public sealed record IndexStats(int Total, int Added, int Updated, int Removed, int Failed)
{
    public bool AnyChange => Added + Updated + Removed > 0;
}

/// <summary>
/// Mantiene el índice de la carpeta de trabajo: contexto-proyecto.md, .bitacora/, documentos y
/// entregables. La carpeta se trata como de solo lectura: aquí nunca se crea, modifica ni borra nada.
/// </summary>
public sealed class WorkFolderIndexer : IDisposable
{
    private const long MaxFileBytes = 40L * 1024 * 1024;
    private static readonly string[] SkippedDirs = ["node_modules", "bin", "obj", "__pycache__", "$recycle.bin"];

    private readonly Database _db;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private FileSystemWatcher? _watcher;
    private System.Threading.Timer? _debounce;
    private string? _root;
    private readonly List<FileSystemWatcher> _sessionWatchers = [];
    private System.Threading.Timer? _sessionDebounce;
    private Dictionary<string, string> _sessionPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Indexar también las conversaciones de Claude Code de la carpeta de trabajo (se leen, nunca se tocan).</summary>
    public bool IncludeClaudeSessions { get; set; } = true;

    /// <summary>Dónde guarda Claude Code sus conversaciones; null usa el lugar habitual (<c>%USERPROFILE%\.claude\projects</c>).</summary>
    public string? ClaudeProjectsDir { get; set; }

    public WorkFolderIndexer(Database db) => _db = db;

    public string? Root => _root;
    public event Action<IndexStats>? Indexed;

    /// <summary>Fija la carpeta de trabajo, la indexa y empieza a vigilar altas, cambios y bajas.</summary>
    public async Task<IndexStats> StartAsync(string? root, bool watch = true, CancellationToken ct = default)
    {
        StopWatching();
        _root = string.IsNullOrWhiteSpace(root) ? null : Path.GetFullPath(root);
        var stats = await ScanAsync(ct);
        if (watch && _root is not null && Directory.Exists(_root))
        {
            try
            {
                _watcher = new FileSystemWatcher(_root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                _watcher.Created += OnFsEvent;
                _watcher.Changed += OnFsEvent;
                _watcher.Deleted += OnFsEvent;
                _watcher.Renamed += OnFsEvent;
                _watcher.Error += (_, _) => ScheduleScan();
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) { Log.Warn($"No se pudo vigilar la carpeta de trabajo: {ex.Message}"); }
            WatchSessions();
        }
        return stats;
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e) => ScheduleScan();

    /// <summary>Vigila las conversaciones de Claude Code. Mientras Claude trabaja el archivo cambia sin parar: se relee con calma.</summary>
    private void WatchSessions()
    {
        if (!IncludeClaudeSessions || _root is null) return;
        try
        {
            var projects = ClaudeProjectsDir ?? ClaudeSessions.DefaultProjectsDir();
            foreach (var dir in ClaudeSessions.SessionDirs(projects, _root).Concat(ClaudeSessions.AncestorDirs(projects, _root)))
            {
                var watcher = new FileSystemWatcher(dir, "*.jsonl") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                FileSystemEventHandler changed = (_, _) =>
                {
                    _sessionDebounce?.Dispose();
                    _sessionDebounce = new System.Threading.Timer(_ => _ = ScanAsync(), null, 20_000, Timeout.Infinite);
                };
                watcher.Created += changed;
                watcher.Changed += changed;
                watcher.Deleted += changed;
                watcher.EnableRaisingEvents = true;
                _sessionWatchers.Add(watcher);
            }
        }
        catch (Exception ex) { Log.Warn($"No se pudieron vigilar las conversaciones de Claude Code: {ex.Message}"); }
    }

    private void ScheduleScan()
    {
        // Varias notificaciones seguidas (guardar un archivo genera 3 o 4) se agrupan en un solo repaso.
        _debounce?.Dispose();
        _debounce = new System.Threading.Timer(_ => _ = ScanAsync(), null, 1200, Timeout.Infinite);
    }

    public static string ClassifyPath(string relativePath)
    {
        var p = relativePath.Replace('\\', '/');
        if (ClaudeSessions.IsSessionPath(p)) return FileKind.Session;
        var lower = SpanishText.Normalize(p);
        if (lower == "contexto-proyecto.md") return FileKind.Context;
        if (lower.StartsWith(".bitacora/")) return FileKind.Journal;
        var dirs = lower.Split('/')[..^1];
        if (dirs.Any(d => d.StartsWith("entregable") || d.StartsWith("deliverable"))) return FileKind.Deliverable;
        return FileKind.Document;
    }

    private IEnumerable<string> EnumerateFiles(string dir)
    {
        IEnumerable<string> files, subdirs;
        try
        {
            files = Directory.EnumerateFiles(dir);
            subdirs = Directory.EnumerateDirectories(dir);
        }
        catch { yield break; }

        foreach (var f in files)
            if (TextExtraction.IsSupported(f)) yield return f;

        foreach (var d in subdirs)
        {
            var name = Path.GetFileName(d);
            // Las carpetas ocultas (.git, .claude…) se omiten, salvo la bitácora.
            if (name.StartsWith('.') && !name.Equals(".bitacora", StringComparison.OrdinalIgnoreCase)) continue;
            if (SkippedDirs.Contains(name.ToLowerInvariant())) continue;
            foreach (var f in EnumerateFiles(d)) yield return f;
        }
    }

    /// <summary>Compara la carpeta con el índice y aplica altas, cambios y bajas.</summary>
    public async Task<IndexStats> ScanAsync(CancellationToken ct = default)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            return await Task.Run(() => ScanCore(ct), ct);
        }
        finally { _scanGate.Release(); }
    }

    private IndexStats ScanCore(CancellationToken ct)
    {
        var known = _db.Query("SELECT id, path, size, mtime FROM files",
            r => (Id: r.GetInt64(0), Path: r.GetString(1), Size: r.GetInt64(2), Mtime: r.GetString(3)))
            .ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase);

        int added = 0, updated = 0, removed = 0, failed = 0, total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_root is not null && Directory.Exists(_root))
        {
            foreach (var full in EnumerateFiles(_root))
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(_root, full).Replace('\\', '/');
                FileInfo info;
                try { info = new FileInfo(full); if (!info.Exists) continue; }
                catch { continue; }
                seen.Add(rel);
                total++;
                var mtime = info.LastWriteTimeUtc.ToString("o");
                if (known.TryGetValue(rel, out var k) && k.Size == info.Length && k.Mtime == mtime) continue;

                var ok = IndexFile(rel, full, info.Length, mtime, k.Id);
                if (!ok) failed++;
                if (k.Id == 0) added++; else updated++;
            }
        }

        // Conversaciones de Claude Code de esta carpeta: viven fuera de ella, en el perfil del usuario.
        var sessions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (IncludeClaudeSessions && _root is not null && Directory.Exists(_root))
        {
            List<FileInfo> files;
            try { files = ClaudeSessions.SessionFiles(ClaudeProjectsDir ?? ClaudeSessions.DefaultProjectsDir(), _root); }
            catch (Exception ex) { Log.Warn($"No se pudieron listar las conversaciones de Claude Code: {ex.Message}"); files = []; }
            foreach (var info in files)
            {
                ct.ThrowIfCancellationRequested();
                var rel = ClaudeSessions.Prefix + info.Name;
                if (!seen.Add(rel)) continue;
                sessions[rel] = info.FullName;
                var mtime = info.LastWriteTimeUtc.ToString("o");
                if (known.TryGetValue(rel, out var k) && k.Size == info.Length && k.Mtime == mtime) continue;
                var ok = IndexFile(rel, info.FullName, info.Length, mtime, k.Id);
                if (!ok) failed++;
                if (k.Id == 0) added++; else updated++;
            }
        }
        _sessionPaths = sessions;

        foreach (var k in known.Values.Where(k => !seen.Contains(k.Path)))
        {
            RemoveFile(k.Id);
            removed++;
        }

        var stats = new IndexStats(total, added, updated, removed, failed);
        if (stats.AnyChange) Log.Info($"Índice: {total} archivos (+{added} ~{updated} -{removed}, {failed} con error)");
        Indexed?.Invoke(stats);
        return stats;
    }

    private bool IndexFile(string rel, string full, long size, string mtime, long existingId)
    {
        ExtractedDocument? doc = null;
        string? error = null;
        try
        {
            if (ClaudeSessions.IsSessionPath(rel)) doc = ClaudeSessions.Extract(full);
            else if (size > MaxFileBytes) error = "El archivo supera 40 MB y no se indexa.";
            else
            {
                doc = TextExtraction.Extract(full);
                error = doc.Warning;
            }
        }
        catch (IOException ex) { error = "No se pudo leer (¿está abierto en otro programa?): " + ex.Message; }
        catch (Exception ex) { error = "No se pudo extraer el texto: " + ex.Message; }

        var kind = ClassifyPath(rel);
        var meta = doc?.Meta ?? new FileMeta();
        _db.Transaction(tx =>
        {
            long id = existingId;
            var args = new (string, object?)[]
            {
                ("@p", rel), ("@k", kind), ("@s", size), ("@m", mtime),
                ("@meta", JsonSerializer.Serialize(meta, JsonDefaults.Options)),
                ("@now", DateTime.Now), ("@e", error), ("@id", existingId),
            };
            if (id == 0)
                id = tx.Insert("INSERT INTO files(path,kind,size,mtime,meta_json,indexed_at,error) VALUES(@p,@k,@s,@m,@meta,@now,@e)", args);
            else
            {
                tx.Exec("UPDATE files SET kind=@k,size=@s,mtime=@m,meta_json=@meta,indexed_at=@now,error=@e WHERE id=@id", args);
                tx.Exec("DELETE FROM chunks WHERE source_type=@st AND source_id=@id", ("@st", ChunkSource.File), ("@id", id));
            }
            if (doc is null) return;
            foreach (var c in doc.Chunks)
                tx.Exec("INSERT INTO chunks(source_type,source_id,locator,class,heading,text,t,page) VALUES(@st,@id,@loc,@cl,@h,@tx,NULL,@pg)",
                    ("@st", ChunkSource.File), ("@id", id), ("@loc", c.Locator), ("@cl", c.Class), ("@h", c.Heading),
                    ("@tx", c.Text), ("@pg", c.Page));
        });
        if (error is not null) Log.Warn($"{rel}: {error}");
        return error is null;
    }

    private void RemoveFile(long id)
    {
        _db.Transaction(tx =>
        {
            tx.Exec("DELETE FROM chunks WHERE source_type=@st AND source_id=@id", ("@st", ChunkSource.File), ("@id", id));
            tx.Exec("DELETE FROM files WHERE id=@id", ("@id", id));
        });
    }

    // ---------- Consultas sobre lo indexado ----------

    private static IndexedFile MapFile(Microsoft.Data.Sqlite.SqliteDataReader r)
    {
        var json = r.Str("meta_json");
        return new IndexedFile
        {
            Id = r.Long("id"), Path = r.Str("path") ?? "", Kind = r.Str("kind") ?? FileKind.Document, Size = r.Long("size"),
            Mtime = DateTime.TryParse(r.Str("mtime"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToLocalTime() : DateTime.MinValue,
            Meta = (json is null ? null : JsonSerializer.Deserialize<FileMeta>(json, JsonDefaults.Options)) ?? new FileMeta(),
            Error = r.Str("error"),
        };
    }

    public List<IndexedFile> Files() => _db.Query("SELECT * FROM files ORDER BY kind, path", MapFile);

    /// <summary>Archivos de la carpeta de trabajo (sin las conversaciones de Claude Code).</summary>
    public int WorkFileCount() => (int)_db.Scalar<long>("SELECT COUNT(*) FROM files WHERE kind<>@k", ("@k", FileKind.Session));
    public int SessionCount() => (int)_db.Scalar<long>("SELECT COUNT(*) FROM files WHERE kind=@k", ("@k", FileKind.Session));

    /// <summary>Lo último que respondió Claude Code en la conversación más reciente de la carpeta de trabajo.</summary>
    public (IndexedFile File, string Locator, string Text)? LatestSessionAnswer()
    {
        foreach (var file in Files().Where(f => f.Kind == FileKind.Session).OrderByDescending(f => f.Mtime))
        {
            var locator = _db.QueryOne("SELECT locator FROM chunks WHERE source_type=@st AND source_id=@id ORDER BY id DESC LIMIT 1",
                r => r.GetString(0), ("@st", ChunkSource.File), ("@id", file.Id));
            if (locator is not null) return (file, locator, SessionPassage(file.Id, locator));
        }
        return null;
    }

    /// <summary>La respuesta (o el pedido) completo de una conversación, aunque el índice lo guarde en varios fragmentos.</summary>
    public string SessionPassage(long fileId, string locator) =>
        string.Join("\n\n", _db.Query("SELECT text FROM chunks WHERE source_type=@st AND source_id=@id AND locator=@l ORDER BY id",
            r => r.GetString(0), ("@st", ChunkSource.File), ("@id", fileId), ("@l", locator)));
    public IndexedFile? File(long id) => _db.QueryOne("SELECT * FROM files WHERE id=@id", MapFile, ("@id", id));
    public IndexedFile? FileByPath(string rel) =>
        _db.QueryOne("SELECT * FROM files WHERE path=@p COLLATE NOCASE", MapFile, ("@p", rel.Replace('\\', '/')));

    public string? FullPath(string relativePath) =>
        ClaudeSessions.IsSessionPath(relativePath) ? _sessionPaths.GetValueOrDefault(relativePath.Replace('\\', '/'))
        : _root is null ? null : Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));

    public string FileText(long fileId) =>
        string.Join("\n\n", _db.Query("SELECT text FROM chunks WHERE source_type=@st AND source_id=@id ORDER BY id",
            r => r.GetString(0), ("@st", ChunkSource.File), ("@id", fileId)));

    /// <summary>
    /// Archivos relacionados con una tarea: entradas de bitácora que la nombran por clave o título,
    /// y los documentos y entregables que esas entradas mencionan por ruta o nombre de archivo.
    /// </summary>
    public List<IndexedFile> FilesForTask(TaskItem task, IEnumerable<TaskFile>? manualLinks = null)
    {
        var all = Files();
        var result = new Dictionary<long, IndexedFile>();
        var journal = all.Where(f => f.Kind == FileKind.Journal && JournalMatchesTask(f, task)).ToList();
        foreach (var j in journal) result[j.Id] = j;

        if (journal.Count > 0)
        {
            var journalText = SpanishText.Normalize(string.Join("\n", journal.Select(j => FileText(j.Id))));
            foreach (var f in all.Where(f => f.Kind is FileKind.Document or FileKind.Deliverable))
            {
                var name = SpanishText.Normalize(System.IO.Path.GetFileName(f.Path));
                if (journalText.Contains(SpanishText.Normalize(f.Path)) || journalText.Contains(name)) result[f.Id] = f;
            }
        }
        foreach (var link in manualLinks ?? [])
            if (all.FirstOrDefault(f => f.Path.Equals(link.Path, StringComparison.OrdinalIgnoreCase)) is { } f) result[f.Id] = f;

        // La conversación de Claude Code que la bitácora de la tarea anota («sesion_claude: …») también es suya.
        var noted = journal.Select(j => j.Meta.SessionId).Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (noted.Count > 0)
            foreach (var s in all.Where(f => f.Kind == FileKind.Session && f.Meta.SessionId is { } id && noted.Contains(id))) result[s.Id] = s;

        return result.Values.OrderBy(f => f.Kind).ThenBy(f => f.Path).ToList();
    }

    public static bool JournalMatchesTask(IndexedFile f, TaskItem task)
    {
        if (!string.IsNullOrWhiteSpace(task.Key) && !string.IsNullOrWhiteSpace(f.Meta.TaskKey))
            return string.Equals(f.Meta.TaskKey.Trim(), task.Key.Trim(), StringComparison.OrdinalIgnoreCase);
        var title = SpanishText.Normalize(task.Title);
        return title.Length > 0 &&
               (SpanishText.Normalize(f.Meta.TaskTitle) == title || SpanishText.Normalize(f.Meta.TaskKey) == title);
    }

    /// <summary>Tareas que aparecen en la bitácora y todavía no están en el tablero.</summary>
    public List<TaskItem> SuggestTasksFromJournal(IReadOnlyCollection<TaskItem> existing)
    {
        var suggestions = new List<TaskItem>();
        var groups = Files().Where(f => f.Kind == FileKind.Journal && (f.Meta.TaskKey ?? f.Meta.TaskTitle) is not null)
            .GroupBy(f => (f.Meta.TaskKey ?? f.Meta.TaskTitle)!.Trim(), StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups)
        {
            var first = g.OrderBy(f => f.Meta.Date ?? f.Path).First();
            var hasKey = g.Any(f => f.Meta.TaskKey is not null);
            var title = g.Select(f => f.Meta.TaskTitle).FirstOrDefault(t => t is not null) ?? (hasKey ? first.Meta.Title : g.Key) ?? g.Key;
            var candidate = new TaskItem
            {
                Key = hasKey ? g.Key : null,
                Title = title,
                Client = g.Select(f => f.Meta.Client).FirstOrDefault(v => v is not null),
                Project = g.Select(f => f.Meta.Project).FirstOrDefault(v => v is not null),
                Incident = g.Select(f => f.Meta.Incident).FirstOrDefault(v => v is not null),
                StartDate = DateOnly.TryParse(first.Meta.Date, out var d) ? d : null,
                Status = TaskState.InProgress,
            };
            if (existing.Any(t => g.Any(f => JournalMatchesTask(f, t)) ||
                                  SpanishText.Normalize(t.Title) == SpanishText.Normalize(candidate.Title))) continue;
            suggestions.Add(candidate);
        }
        return suggestions;
    }

    /// <summary>
    /// Todo lo que se puede proponer para el tablero: las tareas que la bitácora declara en sus metadatos
    /// y las que aparecen escritas como casillas, listas de pendientes o tablas con estado en la bitácora
    /// y en contexto-proyecto.md. No incluye las que ya están en el tablero ni las descartadas.
    /// </summary>
    public List<TaskSuggestion> SuggestTasks(IReadOnlyCollection<TaskItem> existing, IEnumerable<string>? ignored = null)
    {
        var skip = new HashSet<string>(existing.Select(t => SpanishText.Normalize(t.Title)));
        var keys = new HashSet<string>(existing.Where(t => !string.IsNullOrWhiteSpace(t.Key)).Select(t => t.Key!.Trim()), StringComparer.OrdinalIgnoreCase);
        // Una fila «10.4.1: …» ya añadida o descartada no se vuelve a proponer aunque su texto cambie.
        var ids = new HashSet<string>(existing.Select(t => Tasks.JournalTaskFinder.LeadingId(t.Title)).OfType<string>());
        foreach (var i in ignored ?? [])
        {
            skip.Add(SpanishText.Normalize(i));
            if (Tasks.JournalTaskFinder.LeadingId(i) is { } id) ids.Add(id);
        }

        var result = new List<TaskSuggestion>();
        foreach (var t in SuggestTasksFromJournal(existing))
        {
            if (!skip.Add(SpanishText.Normalize(t.Title))) continue;
            if (t.Key is not null) keys.Add(t.Key);
            result.Add(new TaskSuggestion(t, ".bitacora", "Entrada de la bitácora"));
        }

        if (_root is null) return result;
        // Primero el contexto y después la bitácora en orden: la mención más reciente decide el estado.
        var sources = Files().Where(f => f.Kind is FileKind.Context or FileKind.Journal && System.IO.Path.GetExtension(f.Path).ToLowerInvariant() is ".md" or ".markdown")
            .OrderBy(f => f.Kind == FileKind.Context ? 0 : 1).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, TaskSuggestion>();
        foreach (var file in sources)
        {
            string text;
            try { text = TextExtraction.ReadShared(System.IO.Path.Combine(_root, file.Path)); }
            catch (Exception ex) { Log.Warn($"No se pudo leer {file.Path} para buscar tareas: {ex.Message}"); continue; }
            foreach (var c in Tasks.JournalTaskFinder.Find(text))
            {
                var norm = SpanishText.Normalize(c.Title);
                if (skip.Contains(norm) || (c.Key is not null && keys.Contains(c.Key))) continue;
                if (Tasks.JournalTaskFinder.LeadingId(c.Title) is { } id && ids.Contains(id)) continue;
                var item = new TaskItem
                {
                    Key = c.Key, Title = c.Title, Status = c.Done ? TaskState.Done : TaskState.Pending,
                    Client = file.Meta.Client, Project = file.Meta.Project, Incident = file.Meta.Incident,
                };
                // Lo que una entrada anota dentro de su tarea («tarea: T-001») son pasos de esa tarea, no tareas aparte.
                var isStep = file.Kind == FileKind.Journal && (file.Meta.TaskKey ?? file.Meta.TaskTitle) is not null
                             && SpanishText.Normalize(file.Meta.TaskTitle) != norm;
                found[norm] = isStep ? new TaskSuggestion(item, file.Path, c.Section, file.Meta.TaskKey, file.Meta.TaskTitle)
                                     : new TaskSuggestion(item, file.Path, c.Section);
            }
        }
        result.AddRange(found.Values);
        return result;
    }

    /// <summary>
    /// Tareas del tablero que salieron de la carpeta de trabajo (mismo título, clave o número), con el
    /// título con el que hoy se propondrían. Sirve para reunirlas o retocarlas al revisar las propuestas.
    /// </summary>
    public List<(TaskItem Task, string Title, string Source)> TasksFromWorkFolder(IReadOnlyCollection<TaskItem> existing)
    {
        var result = new Dictionary<long, (TaskItem, string, string)>();
        if (_root is null || existing.Count == 0) return [];
        var sources = Files().Where(f => f.Kind is FileKind.Context or FileKind.Journal && System.IO.Path.GetExtension(f.Path).ToLowerInvariant() is ".md" or ".markdown")
            .OrderBy(f => f.Kind == FileKind.Context ? 0 : 1).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var file in sources)
        {
            string text;
            try { text = TextExtraction.ReadShared(System.IO.Path.Combine(_root, file.Path)); }
            catch { continue; }
            foreach (var c in Tasks.JournalTaskFinder.Find(text))
            {
                var norm = SpanishText.Normalize(c.Title);
                var id = Tasks.JournalTaskFinder.LeadingId(c.Title);
                var match = existing.FirstOrDefault(t => SpanishText.Normalize(t.Title) == norm)
                            ?? (c.Key is null ? null : existing.FirstOrDefault(t => string.Equals(t.Key?.Trim(), c.Key, StringComparison.OrdinalIgnoreCase)))
                            ?? (id is null ? null : existing.FirstOrDefault(t => Tasks.JournalTaskFinder.LeadingId(t.Title) == id));
                if (match is not null) result[match.Id] = (match, c.Title, file.Path);
            }
        }
        return result.Values.ToList();
    }

    /// <summary>Identificador de la sesión de Claude Code más reciente anotada en la bitácora de la tarea.</summary>
    public (string SessionId, IndexedFile Entry)? SessionForTask(TaskItem task)
    {
        var entry = Files().Where(f => f.Kind == FileKind.Journal && f.Meta.SessionId is not null && JournalMatchesTask(f, task))
            .OrderByDescending(f => f.Meta.Date ?? "").ThenByDescending(f => f.Path).FirstOrDefault();
        return entry is null ? null : (entry.Meta.SessionId!, entry);
    }

    private void StopWatching()
    {
        _debounce?.Dispose();
        _debounce = null;
        _watcher?.Dispose();
        _watcher = null;
        _sessionDebounce?.Dispose();
        _sessionDebounce = null;
        foreach (var w in _sessionWatchers) w.Dispose();
        _sessionWatchers.Clear();
    }

    public void Dispose() => StopWatching();
}
