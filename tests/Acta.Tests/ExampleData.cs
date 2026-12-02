using System.Text.RegularExpressions;
using Acta.Core;
using Acta.Core.Data;
using Acta.Core.Meetings;

namespace Acta.Tests;

/// <summary>Monta la app completa sobre el proyecto ficticio, con datos en una carpeta temporal.</summary>
public sealed class ExampleApp : IDisposable
{
    public ExampleApp(bool ollamaOff = true)
    {
        Env = new TestEnvironment(copyExampleProject: true);
        // Las pruebas de unidad no dependen de Ollama: se apunta a un puerto cerrado para forzar el modo sin modelo.
        if (ollamaOff) Env.Settings.Update(s => s.OllamaUrl = "http://127.0.0.1:9");
        Services = new ActaServices(Env.Paths.Root);
    }

    public TestEnvironment Env { get; }
    public ActaServices Services { get; }

    public async Task<ExampleApp> IndexAsync()
    {
        await Services.Indexer.StartAsync(Env.WorkFolder, watch: false);
        return this;
    }

    /// <summary>Importa al tablero las tareas que aparecen en la bitácora (T-001 y T-002).</summary>
    public (TaskItem Report, TaskItem Incident) ImportTasks()
    {
        foreach (var t in Services.Indexer.SuggestTasksFromJournal(Services.Tasks.All())) Services.Tasks.Save(t);
        return (Services.Tasks.GetByKey("T-001")!, Services.Tasks.GetByKey("T-002")!);
    }

    public static List<(double Start, string Text)> ScriptLines()
    {
        var file = Path.Combine(TestEnvironment.RepoRoot, "ejemplos", "reunion-ficticia", "guion.md");
        return File.ReadAllLines(file)
            .Select(l => Regex.Match(l, @"^\[(\d+):(\d+)\]\s+(.+)$")).Where(m => m.Success)
            .Select(m => (int.Parse(m.Groups[1].Value) * 60.0 + int.Parse(m.Groups[2].Value), m.Groups[3].Value)).ToList();
    }

    /// <summary>
    /// Crea la reunión ficticia ya «grabada» a partir del guion: transcripción, capturas (imágenes de
    /// relleno) y análisis local por reglas. No usa micrófono, pantalla ni modelos.
    /// </summary>
    public async Task<Meeting> SeedMeetingAsync(long? taskId, DateTime? startedAt = null, bool withMedia = false)
    {
        var s = Services;
        var folder = Path.Combine(Env.Recordings, "reunion-ficticia-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(folder, "capturas"));
        var lines = ScriptLines();
        var meeting = new Meeting
        {
            Title = "Seguimiento semanal con Ana Morales", Kind = MeetingKind.Client, Client = "Ana Morales", Project = "Portal de facturación",
            Incident = "INC-204", TaskId = taskId, Status = MeetingStatus.Recorded, Folder = folder,
            StartedAt = startedAt ?? new DateTime(2026, 11, 25, 10, 0, 0), Duration = 80,
        };
        if (withMedia)
        {
            // Medios de relleno: basta con que los archivos existan para probar el control de espacio.
            meeting.VideoPath = Path.Combine(folder, "video.mp4");
            meeting.AudioPath = Path.Combine(folder, "audio.m4a");
            File.WriteAllBytes(meeting.VideoPath, new byte[200_000]);
            File.WriteAllBytes(meeting.AudioPath, new byte[40_000]);
        }
        s.Meetings.Save(meeting);

        var segments = lines.Select((l, i) => (l.Start, i + 1 < lines.Count ? lines[i + 1].Start - 0.5 : l.Start + 6, l.Text)).ToList();
        s.Meetings.ReplaceSegments(meeting.Id, segments);
        s.Search.IndexTranscript(meeting.Id, s.Meetings.Segments(meeting.Id));

        // Capturas: una marcada por el usuario cuando se muestra el error, otras detectadas por cambio de pantalla.
        (double T, string Origin, string Status, string? Note)[] captures =
        [
            (10, CaptureOrigin.ScreenChange, CaptureStatus.Suggested, null),
            (32, CaptureOrigin.Mark, CaptureStatus.Accepted, "error en pantalla"),
            (36, CaptureOrigin.Passage, CaptureStatus.Suggested, "Como pueden ver, aquí aparece el error de facturas duplicadas"),
            (67, CaptureOrigin.ScreenChange, CaptureStatus.Suggested, null),
        ];
        foreach (var c in captures)
        {
            var path = Path.Combine(folder, "capturas", $"captura-{(int)c.T:000}.png");
            File.WriteAllBytes(path, TinyPng);
            s.Meetings.AddCapture(new CaptureItem { MeetingId = meeting.Id, T = c.T, Path = path, Origin = c.Origin, Status = c.Status, Note = c.Note });
        }
        s.Meetings.AddMark(meeting.Id, 32, "error en pantalla");
        await s.Recording.AnalyzeAsync(meeting.Id);
        return s.Meetings.Get(meeting.Id)!;
    }

    /// <summary>PNG válido de 1×1 píxel.</summary>
    public static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    public void Dispose()
    {
        Services.Dispose();
        Env.Dispose();
    }
}
