using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Acta.Core.Data;

public sealed class TaskRepository(Database db)
{
    public event Action? Changed;

    private static TaskItem Map(SqliteDataReader r) => new()
    {
        Id = r.Long("id"),
        ParentId = r.LongN("parent_id"),
        Key = r.Str("key"),
        Title = r.Str("title") ?? "",
        Status = r.Str("status") ?? TaskState.Pending,
        Client = r.Str("client"),
        Project = r.Str("project"),
        Incident = r.Str("incident"),
        StartDate = ParseDate(r.Str("start_date")),
        DueDate = ParseDate(r.Str("due_date")),
        NextSteps = r.Str("next_steps"),
        Notes = r.Str("notes"),
        Sort = (int)r.Long("sort"),
        Created = r.Date("created") ?? DateTime.Now,
        Updated = r.Date("updated") ?? DateTime.Now,
    };

    internal static DateOnly? ParseDate(string? s) =>
        DateOnly.TryParseExact(s, "yyyy-MM-dd", out var d) ? d : null;

    public List<TaskItem> All() => db.Query("SELECT * FROM tasks ORDER BY sort, id", Map);
    public TaskItem? Get(long id) => db.QueryOne("SELECT * FROM tasks WHERE id=@id", Map, ("@id", id));
    public TaskItem? GetByKey(string key) =>
        db.QueryOne("SELECT * FROM tasks WHERE key=@k COLLATE NOCASE", Map, ("@k", key));
    public List<TaskItem> Children(long id) =>
        db.Query("SELECT * FROM tasks WHERE parent_id=@id ORDER BY sort, id", Map, ("@id", id));

    public long Save(TaskItem t)
    {
        var now = DateTime.Now;
        var args = new (string, object?)[]
        {
            ("@parent", t.ParentId), ("@key", Clean(t.Key)), ("@title", t.Title.Trim()), ("@status", t.Status),
            ("@client", Clean(t.Client)), ("@project", Clean(t.Project)), ("@incident", Clean(t.Incident)),
            ("@start", t.StartDate), ("@due", t.DueDate), ("@next", Clean(t.NextSteps)), ("@notes", Clean(t.Notes)),
            ("@sort", t.Sort), ("@now", now), ("@id", t.Id),
        };
        if (t.Id == 0)
        {
            t.Created = t.Updated = now;
            t.Id = db.Insert("""
                INSERT INTO tasks(parent_id,key,title,status,client,project,incident,start_date,due_date,next_steps,notes,sort,created,updated)
                VALUES(@parent,@key,@title,@status,@client,@project,@incident,@start,@due,@next,@notes,@sort,@now,@now)
                """, args);
        }
        else
        {
            t.Updated = now;
            db.Exec("""
                UPDATE tasks SET parent_id=@parent,key=@key,title=@title,status=@status,client=@client,project=@project,
                    incident=@incident,start_date=@start,due_date=@due,next_steps=@next,notes=@notes,sort=@sort,updated=@now
                WHERE id=@id
                """, args);
        }
        Changed?.Invoke();
        return t.Id;
    }

    public void Delete(long id)
    {
        db.Exec("DELETE FROM tasks WHERE id=@id", ("@id", id));
        Changed?.Invoke();
    }

    public List<TaskFile> Files(long taskId) =>
        db.Query("SELECT task_id, path, kind FROM task_files WHERE task_id=@id ORDER BY kind, path",
            r => new TaskFile(r.GetInt64(0), r.GetString(1), r.GetString(2)), ("@id", taskId));

    public void LinkFile(long taskId, string path, string kind)
    {
        db.Exec("INSERT OR REPLACE INTO task_files(task_id, path, kind) VALUES(@t,@p,@k)",
            ("@t", taskId), ("@p", path), ("@k", kind));
        Changed?.Invoke();
    }

    public void UnlinkFile(long taskId, string path)
    {
        db.Exec("DELETE FROM task_files WHERE task_id=@t AND path=@p", ("@t", taskId), ("@p", path));
        Changed?.Invoke();
    }

    /// <summary>Valores ya usados de cliente, proyecto o incidente, para sugerirlos al editar.</summary>
    public List<string> DistinctValues(string column)
    {
        if (column is not ("client" or "project" or "incident")) throw new ArgumentException(column);
        return db.Query(
            $"SELECT DISTINCT {column} FROM (SELECT {column} FROM tasks UNION SELECT {column} FROM meetings) WHERE {column} IS NOT NULL AND {column}<>'' ORDER BY 1",
            r => r.GetString(0));
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public sealed class MeetingRepository(Database db)
{
    public event Action? Changed;
    public void NotifyChanged() => Changed?.Invoke();

    private static Meeting Map(SqliteDataReader r) => new()
    {
        Id = r.Long("id"),
        Title = r.Str("title") ?? "",
        Kind = r.Str("kind") ?? MeetingKind.Other,
        Client = r.Str("client"),
        Project = r.Str("project"),
        Incident = r.Str("incident"),
        TaskId = r.LongN("task_id"),
        ScheduledAt = r.Date("scheduled_at"),
        AutoRecord = r.Bool("auto_record"),
        LeadSeconds = (int)r.Long("lead_seconds"),
        Status = r.Str("status") ?? MeetingStatus.Prepared,
        StatusDetail = r.Str("status_detail"),
        Folder = r.Str("folder"),
        VideoPath = r.Str("video_path"),
        AudioPath = r.Str("audio_path"),
        Duration = r.DoubleN("duration"),
        StartedAt = r.Date("started_at"),
        Origin = r.Str("origin") ?? "app",
        PrepNotes = r.Str("prep_notes"),
        CallAudio = r.Str("call_audio"),
        Created = r.Date("created") ?? DateTime.Now,
    };

    public List<Meeting> All() =>
        db.Query("SELECT * FROM meetings ORDER BY COALESCE(started_at, scheduled_at, created) DESC, id DESC", Map);
    public Meeting? Get(long id) => db.QueryOne("SELECT * FROM meetings WHERE id=@id", Map, ("@id", id));
    public List<Meeting> ForTask(long taskId) =>
        db.Query("SELECT * FROM meetings WHERE task_id=@id ORDER BY COALESCE(started_at, scheduled_at, created) DESC", Map, ("@id", taskId));

    /// <summary>Reuniones con inicio automático todavía pendiente.</summary>
    public List<Meeting> PendingAutoStart() =>
        db.Query("SELECT * FROM meetings WHERE auto_record=1 AND status=@s AND scheduled_at IS NOT NULL ORDER BY scheduled_at",
            Map, ("@s", MeetingStatus.Scheduled));

    public long Save(Meeting m)
    {
        var args = new (string, object?)[]
        {
            ("@title", m.Title.Trim()), ("@kind", m.Kind), ("@client", Clean(m.Client)), ("@project", Clean(m.Project)),
            ("@incident", Clean(m.Incident)), ("@task", m.TaskId), ("@sched", m.ScheduledAt), ("@auto", m.AutoRecord),
            ("@lead", m.LeadSeconds), ("@status", m.Status), ("@detail", m.StatusDetail), ("@folder", m.Folder),
            ("@video", m.VideoPath), ("@audio", m.AudioPath), ("@dur", m.Duration), ("@started", m.StartedAt),
            ("@origin", m.Origin), ("@prep", Clean(m.PrepNotes)), ("@call", m.CallAudio), ("@now", DateTime.Now), ("@id", m.Id),
        };
        if (m.Id == 0)
        {
            m.Created = DateTime.Now;
            m.Id = db.Insert("""
                INSERT INTO meetings(title,kind,client,project,incident,task_id,scheduled_at,auto_record,lead_seconds,status,
                    status_detail,folder,video_path,audio_path,duration,started_at,origin,prep_notes,call_audio,created)
                VALUES(@title,@kind,@client,@project,@incident,@task,@sched,@auto,@lead,@status,@detail,@folder,@video,@audio,
                    @dur,@started,@origin,@prep,@call,@now)
                """, args);
        }
        else
        {
            db.Exec("""
                UPDATE meetings SET title=@title,kind=@kind,client=@client,project=@project,incident=@incident,task_id=@task,
                    scheduled_at=@sched,auto_record=@auto,lead_seconds=@lead,status=@status,status_detail=@detail,folder=@folder,
                    video_path=@video,audio_path=@audio,duration=@dur,started_at=@started,origin=@origin,prep_notes=@prep,
                    call_audio=@call
                WHERE id=@id
                """, args);
        }
        Changed?.Invoke();
        return m.Id;
    }

    public void Delete(long id)
    {
        db.Exec("DELETE FROM chunks WHERE source_type IN (@a,@b) AND source_id=@id",
            ("@a", ChunkSource.Meeting), ("@b", ChunkSource.Analysis), ("@id", id));
        db.Exec("DELETE FROM meetings WHERE id=@id", ("@id", id));
        Changed?.Invoke();
    }

    // ---- marcas ----
    public long AddMark(long meetingId, double t, string? note) =>
        db.Insert("INSERT INTO meeting_marks(meeting_id,t,note) VALUES(@m,@t,@n)", ("@m", meetingId), ("@t", t), ("@n", note));

    public List<MeetingMark> Marks(long meetingId) =>
        db.Query("SELECT id, meeting_id, t, note FROM meeting_marks WHERE meeting_id=@m ORDER BY t",
            r => new MeetingMark(r.GetInt64(0), r.GetInt64(1), r.GetDouble(2), r.IsDBNull(3) ? null : r.GetString(3)), ("@m", meetingId));

    // ---- transcripción ----
    public void ReplaceSegments(long meetingId, IEnumerable<(double Start, double End, string Text)> segments)
    {
        db.Transaction(tx =>
        {
            tx.Exec("DELETE FROM meeting_segments WHERE meeting_id=@m", ("@m", meetingId));
            tx.Exec("DELETE FROM chunks WHERE source_type=@s AND source_id=@m", ("@s", ChunkSource.Meeting), ("@m", meetingId));
            foreach (var s in segments)
            {
                tx.Exec("INSERT INTO meeting_segments(meeting_id,start,\"end\",text) VALUES(@m,@a,@b,@t)",
                    ("@m", meetingId), ("@a", s.Start), ("@b", s.End), ("@t", s.Text.Trim()));
            }
        });
        Changed?.Invoke();
    }

    public List<TranscriptSegment> Segments(long meetingId) =>
        db.Query("SELECT id, meeting_id, start, \"end\", text FROM meeting_segments WHERE meeting_id=@m ORDER BY start",
            r => new TranscriptSegment(r.GetInt64(0), r.GetInt64(1), r.GetDouble(2), r.GetDouble(3), r.GetString(4)), ("@m", meetingId));

    public bool HasTranscript(long meetingId) =>
        db.Scalar<long>("SELECT COUNT(*) FROM meeting_segments WHERE meeting_id=@m", ("@m", meetingId)) > 0;

    // ---- capturas ----
    private static CaptureItem MapCapture(SqliteDataReader r) => new()
    {
        Id = r.Long("id"), MeetingId = r.Long("meeting_id"), T = r.GetDouble(r.GetOrdinal("t")),
        Path = r.Str("path") ?? "", Origin = r.Str("origin") ?? CaptureOrigin.Manual,
        Status = r.Str("status") ?? CaptureStatus.Suggested, Note = r.Str("note"),
    };

    public long AddCapture(CaptureItem c)
    {
        c.Id = db.Insert("INSERT INTO captures(meeting_id,t,path,origin,status,note) VALUES(@m,@t,@p,@o,@s,@n)",
            ("@m", c.MeetingId), ("@t", c.T), ("@p", c.Path), ("@o", c.Origin), ("@s", c.Status), ("@n", c.Note));
        Changed?.Invoke();
        return c.Id;
    }

    public List<CaptureItem> Captures(long meetingId, bool includeDiscarded = false) =>
        db.Query("SELECT * FROM captures WHERE meeting_id=@m" + (includeDiscarded ? "" : " AND status<>'descartada'") + " ORDER BY t",
            MapCapture, ("@m", meetingId));

    public CaptureItem? GetCapture(long id) => db.QueryOne("SELECT * FROM captures WHERE id=@id", MapCapture, ("@id", id));

    public void SetCaptureStatus(long id, string status, string? note = null)
    {
        db.Exec("UPDATE captures SET status=@s, note=COALESCE(@n, note) WHERE id=@id", ("@s", status), ("@n", note), ("@id", id));
        Changed?.Invoke();
    }

    // ---- análisis ----
    public long AddAnalysis(MeetingAnalysis a)
    {
        a.Created = DateTime.Now;
        a.Id = db.Insert("INSERT INTO meeting_analyses(meeting_id,origin,model,summary_json,raw_text,created) VALUES(@m,@o,@mo,@j,@r,@c)",
            ("@m", a.MeetingId), ("@o", a.Origin), ("@mo", a.Model),
            ("@j", a.Summary is null ? null : JsonSerializer.Serialize(a.Summary, JsonDefaults.Options)),
            ("@r", a.RawText), ("@c", a.Created));
        Changed?.Invoke();
        return a.Id;
    }

    public List<MeetingAnalysis> Analyses(long meetingId) =>
        db.Query("SELECT * FROM meeting_analyses WHERE meeting_id=@m ORDER BY id DESC", r =>
        {
            var json = r.Str("summary_json");
            return new MeetingAnalysis
            {
                Id = r.Long("id"), MeetingId = r.Long("meeting_id"), Origin = r.Str("origin") ?? "",
                Model = r.Str("model"), RawText = r.Str("raw_text"), Created = r.Date("created") ?? DateTime.Now,
                Summary = json is null ? null : JsonSerializer.Deserialize<MeetingSummary>(json, JsonDefaults.Options),
            };
        }, ("@m", meetingId));

    // ---- tareas propuestas ----
    private static Proposal MapProposal(SqliteDataReader r) => new()
    {
        Id = r.Long("id"), MeetingId = r.Long("meeting_id"), AnalysisId = r.LongN("analysis_id"),
        Title = r.Str("title") ?? "", Owner = r.Str("owner"), Due = TaskRepository.ParseDate(r.Str("due")),
        EvidenceT = r.DoubleN("evidence_t"), EvidenceText = r.Str("evidence_text"),
        Status = r.Str("status") ?? ProposalStatus.Proposed, TaskId = r.LongN("task_id"),
    };

    public void ReplaceProposals(long meetingId, long analysisId, IEnumerable<Proposal> proposals)
    {
        db.Transaction(tx =>
        {
            tx.Exec("DELETE FROM proposals WHERE meeting_id=@m AND status=@s", ("@m", meetingId), ("@s", ProposalStatus.Proposed));
            foreach (var p in proposals)
                tx.Exec("INSERT INTO proposals(meeting_id,analysis_id,title,owner,due,evidence_t,evidence_text,status) VALUES(@m,@a,@t,@o,@d,@et,@ex,@s)",
                    ("@m", meetingId), ("@a", analysisId), ("@t", p.Title), ("@o", p.Owner), ("@d", p.Due),
                    ("@et", p.EvidenceT), ("@ex", p.EvidenceText), ("@s", ProposalStatus.Proposed));
        });
        Changed?.Invoke();
    }

    public List<Proposal> Proposals(long meetingId) =>
        db.Query("SELECT * FROM proposals WHERE meeting_id=@m ORDER BY id", MapProposal, ("@m", meetingId));

    public void SaveProposal(Proposal p)
    {
        db.Exec("UPDATE proposals SET title=@t, owner=@o, due=@d, status=@s, task_id=@task WHERE id=@id",
            ("@t", p.Title), ("@o", p.Owner), ("@d", p.Due), ("@s", p.Status), ("@task", p.TaskId), ("@id", p.Id));
        Changed?.Invoke();
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public sealed class ClarificationRepository(Database db)
{
    private static Clarification Map(SqliteDataReader r) => new()
    {
        Id = r.Long("id"), TaskId = r.LongN("task_id"), Question = r.Str("question") ?? "", Answer = r.Str("answer") ?? "",
        Provenance = r.Str("provenance") ?? "", SessionId = r.Str("session_id"), RefsJson = r.Str("refs_json"),
        Created = r.Date("created") ?? DateTime.Now,
    };

    /// <summary>Guarda la aclaración aparte del historial de chat y la deja indexada para reutilizarla.</summary>
    public long Add(Clarification c)
    {
        c.Created = DateTime.Now;
        c.Id = db.Insert("INSERT INTO clarifications(task_id,question,answer,provenance,session_id,refs_json,created) VALUES(@t,@q,@a,@p,@s,@r,@c)",
            ("@t", c.TaskId), ("@q", c.Question), ("@a", c.Answer), ("@p", c.Provenance), ("@s", c.SessionId),
            ("@r", c.RefsJson), ("@c", c.Created));
        db.Exec("INSERT INTO chunks(source_type,source_id,locator,class,heading,text) VALUES(@st,@id,@loc,@cl,@h,@tx)",
            ("@st", ChunkSource.Clarification), ("@id", c.Id),
            ("@loc", $"aclaración del {c.Created:dd/MM/yyyy}"), ("@cl", ChunkClass.Reason),
            ("@h", c.Question), ("@tx", c.Answer));
        return c.Id;
    }

    public Clarification? Get(long id) => db.QueryOne("SELECT * FROM clarifications WHERE id=@id", Map, ("@id", id));
    public List<Clarification> ForTask(long taskId) =>
        db.Query("SELECT * FROM clarifications WHERE task_id=@t ORDER BY id DESC", Map, ("@t", taskId));
    public List<Clarification> All() => db.Query("SELECT * FROM clarifications ORDER BY id DESC", Map);

    public void Delete(long id)
    {
        db.Exec("DELETE FROM chunks WHERE source_type=@st AND source_id=@id", ("@st", ChunkSource.Clarification), ("@id", id));
        db.Exec("DELETE FROM clarifications WHERE id=@id", ("@id", id));
    }
}

/// <summary>
/// Historial del chat de voz y texto. Vive solo en la base de la app: nunca se escribe en la
/// carpeta de trabajo, en la bitácora ni en la memoria de Claude Code.
/// </summary>
public sealed class ChatRepository(Database db)
{
    private static ChatMessage Map(SqliteDataReader r) => new()
    {
        Id = r.Long("id"), ThreadId = r.Long("thread_id"), Role = r.Str("role") ?? "usuario", Text = r.Str("text") ?? "",
        Via = r.Str("via") ?? "texto", Kind = r.Str("kind") ?? MessageKind.Text, DataJson = r.Str("data_json"),
        State = r.Str("state") ?? MessageState.Ready, ReplyTo = r.LongN("reply_to"), Created = r.Date("created") ?? DateTime.Now,
    };

    /// <summary>Un hilo por tarea; el hilo general tiene task_id nulo.</summary>
    public ChatThread ThreadFor(long? taskId)
    {
        var found = db.QueryOne(
            taskId is null ? "SELECT * FROM chat_threads WHERE task_id IS NULL ORDER BY id LIMIT 1"
                           : "SELECT * FROM chat_threads WHERE task_id=@t ORDER BY id LIMIT 1",
            r => new ChatThread { Id = r.Long("id"), TaskId = r.LongN("task_id"), Title = r.Str("title"), Created = r.Date("created") ?? DateTime.Now },
            ("@t", taskId));
        if (found is not null) return found;
        var t = new ChatThread { TaskId = taskId, Created = DateTime.Now };
        t.Id = db.Insert("INSERT INTO chat_threads(task_id,title,created) VALUES(@t,NULL,@c)", ("@t", taskId), ("@c", t.Created));
        return t;
    }

    public ChatThread? GetThread(long id) =>
        db.QueryOne("SELECT * FROM chat_threads WHERE id=@id",
            r => new ChatThread { Id = r.Long("id"), TaskId = r.LongN("task_id"), Title = r.Str("title"), Created = r.Date("created") ?? DateTime.Now },
            ("@id", id));

    public List<ChatMessage> Messages(long threadId) =>
        db.Query("SELECT * FROM chat_messages WHERE thread_id=@t ORDER BY id", Map, ("@t", threadId));

    public ChatMessage? Get(long id) => db.QueryOne("SELECT * FROM chat_messages WHERE id=@id", Map, ("@id", id));

    public ChatMessage Add(ChatMessage m)
    {
        m.Created = DateTime.Now;
        m.Id = db.Insert("INSERT INTO chat_messages(thread_id,role,text,via,kind,data_json,state,reply_to,created) VALUES(@t,@r,@x,@v,@k,@d,@s,@rt,@c)",
            ("@t", m.ThreadId), ("@r", m.Role), ("@x", m.Text), ("@v", m.Via), ("@k", m.Kind), ("@d", m.DataJson),
            ("@s", m.State), ("@rt", m.ReplyTo), ("@c", m.Created));
        return m;
    }

    public void Update(ChatMessage m) =>
        db.Exec("UPDATE chat_messages SET text=@x, kind=@k, data_json=@d, state=@s WHERE id=@id",
            ("@x", m.Text), ("@k", m.Kind), ("@d", m.DataJson), ("@s", m.State), ("@id", m.Id));

    public void ClearThread(long threadId) => db.Exec("DELETE FROM chat_messages WHERE thread_id=@t", ("@t", threadId));

    /// <summary>Marca como fallidos los trabajos que quedaron a medias si la app se cerró.</summary>
    public void FailOrphans() =>
        db.Exec("UPDATE chat_messages SET state=@e, text=CASE WHEN text='' THEN 'La app se cerró antes de terminar este resultado.' ELSE text END WHERE state=@w",
            ("@e", MessageState.Error), ("@w", MessageState.Working));
}
