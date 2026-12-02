using Microsoft.Data.Sqlite;

namespace Acta.Core.Data;

/// <summary>
/// Acceso a la base SQLite de la app (tablero, reuniones, historial e índice de texto completo).
/// Cada operación abre su conexión; WAL permite que la app y el comando local escriban a la vez.
/// </summary>
public sealed class Database
{
    private readonly string _connectionString;

    public Database(string file)
    {
        File = file;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = file,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            ForeignKeys = true,
            DefaultTimeout = 15,
        }.ToString();
        using var c = Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
            cmd.ExecuteNonQuery();
        }
        Migrate(c);
    }

    public string File { get; }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=15000; PRAGMA foreign_keys=ON;";
        cmd.ExecuteNonQuery();
        return c;
    }

    private static SqliteCommand Build(SqliteConnection c, string sql, (string, object?)[] args, SqliteTransaction? tx = null)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value switch
            {
                null => DBNull.Value,
                bool b => b ? 1 : 0,
                DateTime dt => dt.ToString("yyyy-MM-ddTHH:mm:ss"),
                DateOnly d => d.ToString("yyyy-MM-dd"),
                _ => value,
            });
        return cmd;
    }

    public int Exec(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        using var cmd = Build(c, sql, args);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>Ejecuta un INSERT y devuelve el id generado.</summary>
    public long Insert(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        using var cmd = Build(c, sql + "; SELECT last_insert_rowid();", args);
        return (long)cmd.ExecuteScalar()!;
    }

    public T? Scalar<T>(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        using var cmd = Build(c, sql, args);
        var v = cmd.ExecuteScalar();
        if (v is null or DBNull) return default;
        return (T)Convert.ChangeType(v, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args)
    {
        using var c = Open();
        using var cmd = Build(c, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    public T? QueryOne<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args) where T : class
    {
        var l = Query(sql, map, args);
        return l.Count > 0 ? l[0] : null;
    }

    /// <summary>Ejecuta varias operaciones en una sola transacción.</summary>
    public void Transaction(Action<Tx> work)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        work(new Tx(c, tx));
        tx.Commit();
    }

    public sealed class Tx(SqliteConnection c, SqliteTransaction tx)
    {
        public int Exec(string sql, params (string, object?)[] args)
        {
            using var cmd = Build(c, sql, args, tx);
            return cmd.ExecuteNonQuery();
        }

        public long Insert(string sql, params (string, object?)[] args)
        {
            using var cmd = Build(c, sql + "; SELECT last_insert_rowid();", args, tx);
            return (long)cmd.ExecuteScalar()!;
        }
    }

    private static void Migrate(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = Schema;
        cmd.ExecuteNonQuery();
    }

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS tasks(
            id INTEGER PRIMARY KEY,
            parent_id INTEGER REFERENCES tasks(id) ON DELETE CASCADE,
            key TEXT, title TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'pendiente',
            client TEXT, project TEXT, incident TEXT,
            start_date TEXT, due_date TEXT, next_steps TEXT, notes TEXT,
            sort INTEGER NOT NULL DEFAULT 0, created TEXT NOT NULL, updated TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_tasks_parent ON tasks(parent_id);

        CREATE TABLE IF NOT EXISTS task_files(
            task_id INTEGER NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
            path TEXT NOT NULL, kind TEXT NOT NULL, PRIMARY KEY(task_id, path));

        CREATE TABLE IF NOT EXISTS meetings(
            id INTEGER PRIMARY KEY,
            title TEXT NOT NULL, kind TEXT NOT NULL DEFAULT 'otra',
            client TEXT, project TEXT, incident TEXT,
            task_id INTEGER REFERENCES tasks(id) ON DELETE SET NULL,
            scheduled_at TEXT, auto_record INTEGER NOT NULL DEFAULT 0, lead_seconds INTEGER NOT NULL DEFAULT 60,
            status TEXT NOT NULL DEFAULT 'preparada', status_detail TEXT,
            folder TEXT, video_path TEXT, audio_path TEXT, duration REAL, started_at TEXT,
            origin TEXT NOT NULL DEFAULT 'app', prep_notes TEXT, call_audio TEXT, created TEXT NOT NULL);

        CREATE TABLE IF NOT EXISTS meeting_marks(
            id INTEGER PRIMARY KEY, meeting_id INTEGER NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
            t REAL NOT NULL, note TEXT);

        CREATE TABLE IF NOT EXISTS meeting_segments(
            id INTEGER PRIMARY KEY, meeting_id INTEGER NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
            start REAL NOT NULL, "end" REAL NOT NULL, text TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_segments_meeting ON meeting_segments(meeting_id, start);

        CREATE TABLE IF NOT EXISTS captures(
            id INTEGER PRIMARY KEY, meeting_id INTEGER NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
            t REAL NOT NULL, path TEXT NOT NULL, origin TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'sugerida', note TEXT);

        CREATE TABLE IF NOT EXISTS meeting_analyses(
            id INTEGER PRIMARY KEY, meeting_id INTEGER NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
            origin TEXT NOT NULL, model TEXT, summary_json TEXT, raw_text TEXT, created TEXT NOT NULL);

        CREATE TABLE IF NOT EXISTS proposals(
            id INTEGER PRIMARY KEY, meeting_id INTEGER NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
            analysis_id INTEGER, title TEXT NOT NULL, owner TEXT, due TEXT,
            evidence_t REAL, evidence_text TEXT, status TEXT NOT NULL DEFAULT 'propuesta', task_id INTEGER);

        CREATE TABLE IF NOT EXISTS clarifications(
            id INTEGER PRIMARY KEY, task_id INTEGER REFERENCES tasks(id) ON DELETE SET NULL,
            question TEXT NOT NULL, answer TEXT NOT NULL, provenance TEXT NOT NULL,
            session_id TEXT, refs_json TEXT, created TEXT NOT NULL);

        CREATE TABLE IF NOT EXISTS chat_threads(
            id INTEGER PRIMARY KEY, task_id INTEGER REFERENCES tasks(id) ON DELETE CASCADE,
            title TEXT, created TEXT NOT NULL);

        CREATE TABLE IF NOT EXISTS chat_messages(
            id INTEGER PRIMARY KEY, thread_id INTEGER NOT NULL REFERENCES chat_threads(id) ON DELETE CASCADE,
            role TEXT NOT NULL, text TEXT NOT NULL, via TEXT NOT NULL DEFAULT 'texto',
            kind TEXT NOT NULL DEFAULT 'texto', data_json TEXT, state TEXT NOT NULL DEFAULT 'listo',
            reply_to INTEGER, created TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_messages_thread ON chat_messages(thread_id, id);

        CREATE TABLE IF NOT EXISTS files(
            id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE, kind TEXT NOT NULL,
            size INTEGER NOT NULL, mtime TEXT NOT NULL, meta_json TEXT, indexed_at TEXT NOT NULL, error TEXT);

        CREATE TABLE IF NOT EXISTS chunks(
            id INTEGER PRIMARY KEY,
            source_type TEXT NOT NULL, source_id INTEGER NOT NULL,
            locator TEXT NOT NULL, class TEXT NOT NULL DEFAULT 'otro',
            heading TEXT, text TEXT NOT NULL, t REAL, page INTEGER);
        CREATE INDEX IF NOT EXISTS ix_chunks_source ON chunks(source_type, source_id);

        CREATE VIRTUAL TABLE IF NOT EXISTS chunks_fts USING fts5(
            text, heading, content='chunks', content_rowid='id',
            tokenize='unicode61 remove_diacritics 2');
        CREATE TRIGGER IF NOT EXISTS chunks_ai AFTER INSERT ON chunks BEGIN
            INSERT INTO chunks_fts(rowid, text, heading) VALUES (new.id, new.text, new.heading);
        END;
        CREATE TRIGGER IF NOT EXISTS chunks_ad AFTER DELETE ON chunks BEGIN
            INSERT INTO chunks_fts(chunks_fts, rowid, text, heading) VALUES ('delete', old.id, old.text, old.heading);
        END;
        CREATE TRIGGER IF NOT EXISTS chunks_au AFTER UPDATE ON chunks BEGIN
            INSERT INTO chunks_fts(chunks_fts, rowid, text, heading) VALUES ('delete', old.id, old.text, old.heading);
            INSERT INTO chunks_fts(rowid, text, heading) VALUES (new.id, new.text, new.heading);
        END;
        """;
}

internal static class ReaderExtensions
{
    public static string? Str(this SqliteDataReader r, string col)
    {
        var i = r.GetOrdinal(col);
        return r.IsDBNull(i) ? null : r.GetString(i);
    }

    public static long Long(this SqliteDataReader r, string col) => r.GetInt64(r.GetOrdinal(col));

    public static long? LongN(this SqliteDataReader r, string col)
    {
        var i = r.GetOrdinal(col);
        return r.IsDBNull(i) ? null : r.GetInt64(i);
    }

    public static double? DoubleN(this SqliteDataReader r, string col)
    {
        var i = r.GetOrdinal(col);
        return r.IsDBNull(i) ? null : r.GetDouble(i);
    }

    public static bool Bool(this SqliteDataReader r, string col) => r.GetInt64(r.GetOrdinal(col)) != 0;

    public static DateTime? Date(this SqliteDataReader r, string col)
    {
        var s = r.Str(col);
        return DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var d) ? d : null;
    }
}
