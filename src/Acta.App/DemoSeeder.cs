using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Acta.Core;
using Acta.Core.Data;

namespace Acta.App;

/// <summary>
/// Datos ficticios para desarrollar y probar sin tocar datos reales: copia el proyecto de ejemplo del
/// repositorio a la carpeta de datos de demostración, importa sus tareas y crea una reunión ya
/// «grabada» a partir del guion (transcripción, capturas dibujadas y resumen local).
/// </summary>
public static class DemoSeeder
{
    public static string DemoRoot() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Acta-Demo");

    /// <summary>Busca la carpeta «ejemplos» del repositorio subiendo desde el ejecutable.</summary>
    public static string? FindExamples()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "ejemplos", "proyecto-ficticio");
            if (Directory.Exists(candidate)) return Path.Combine(dir.FullName, "ejemplos");
        }
        return null;
    }

    public static async Task SeedAsync(ActaServices s, string examples)
    {
        var work = Path.Combine(s.Paths.Root, "proyecto-ficticio");
        if (!Directory.Exists(work)) CopyDirectory(Path.Combine(examples, "proyecto-ficticio"), work);
        var recordings = Path.Combine(s.Paths.Root, "grabaciones");
        Directory.CreateDirectory(recordings);
        s.Settings.Update(x =>
        {
            x.WorkFolder = work;
            x.RecordingsFolder = recordings;
            x.SetupCompleted = true;
        });
        await s.Indexer.StartAsync(work, watch: false);
        if (s.Tasks.All().Count > 0) return;

        foreach (var t in s.Indexer.SuggestTasksFromJournal(s.Tasks.All())) s.Tasks.Save(t);
        var report = s.Tasks.GetByKey("T-001");
        var incident = s.Tasks.GetByKey("T-002");
        if (report is not null)
        {
            report.Status = TaskState.InProgress;
            report.DueDate = DateOnly.FromDateTime(DateTime.Today.AddDays(5));
            report.NextSteps = "Validar las cifras del punto C con contabilidad.";
            s.Tasks.Save(report);
            s.Tasks.Save(new TaskItem { ParentId = report.Id, Title = "Validar las cifras del punto C", Client = report.Client, Project = report.Project, DueDate = DateOnly.FromDateTime(DateTime.Today.AddDays(2)) });
        }
        if (incident is not null)
        {
            incident.Status = TaskState.Blocked;
            incident.DueDate = DateOnly.FromDateTime(DateTime.Today.AddDays(-1));
            s.Tasks.Save(incident);
        }
        s.Tasks.Save(new TaskItem { Title = "Renovar el certificado del portal", Project = "Portal de facturación", DueDate = DateOnly.FromDateTime(DateTime.Today.AddDays(12)) });

        // Reunión ya grabada, a partir del guion.
        var lines = File.ReadAllLines(Path.Combine(examples, "reunion-ficticia", "guion.md"))
            .Select(l => Regex.Match(l, @"^\[(\d+):(\d+)\]\s+(.+)$")).Where(m => m.Success)
            .Select(m => (Start: int.Parse(m.Groups[1].Value) * 60.0 + int.Parse(m.Groups[2].Value), Text: m.Groups[3].Value)).ToList();
        var folder = Path.Combine(recordings, "reunion-ficticia");
        Directory.CreateDirectory(Path.Combine(folder, "capturas"));
        var meeting = new Meeting
        {
            Title = "Seguimiento semanal con Ana Morales", Kind = MeetingKind.Client, Client = "Ana Morales", Project = "Portal de facturación", Incident = "INC-204",
            TaskId = report?.Id, Status = MeetingStatus.Recorded, Folder = folder, StartedAt = DateTime.Today.AddDays(-7).AddHours(10), Duration = 80, CallAudio = "sistema",
            StatusDetail = "Reunión de demostración creada a partir del guion: no tiene video ni audio.",
        };
        s.Meetings.Save(meeting);
        s.Meetings.ReplaceSegments(meeting.Id, lines.Select((l, i) => (l.Start, i + 1 < lines.Count ? lines[i + 1].Start - 0.5 : l.Start + 6, l.Text)));
        s.Search.IndexTranscript(meeting.Id, s.Meetings.Segments(meeting.Id));
        (double T, string Origin, string Status, string? Note, string Screen, bool Error)[] captures =
        [
            (10, CaptureOrigin.ScreenChange, CaptureStatus.Suggested, null, "Informe trimestral · Punto A: conciliación por semana", false),
            (32, CaptureOrigin.Mark, CaptureStatus.Accepted, "error en pantalla", "Importar lote · Error: 37 facturas duplicadas", true),
            (36, CaptureOrigin.Passage, CaptureStatus.Suggested, "Como pueden ver, aquí aparece el error de facturas duplicadas", "Detalle del lote de noviembre · duplicadas resaltadas", true),
            (67, CaptureOrigin.ScreenChange, CaptureStatus.Suggested, null, "Calendario de migración · tres fases", false),
        ];
        foreach (var c in captures)
        {
            var path = Path.Combine(folder, "capturas", $"captura-{(int)c.T:000}.png");
            DrawScreen(path, c.Screen, c.Error);
            s.Meetings.AddCapture(new CaptureItem { MeetingId = meeting.Id, T = c.T, Path = path, Origin = c.Origin, Status = c.Status, Note = c.Note });
        }
        s.Meetings.AddMark(meeting.Id, 32, "error en pantalla");
        await s.Recording.AnalyzeAsync(meeting.Id);

        s.MeetingService.Prepare(new Meeting
        {
            Title = "Revisión del incidente INC-204", Kind = MeetingKind.Incident, Client = "Ana Morales", Incident = "INC-204", TaskId = incident?.Id,
            ScheduledAt = DateTime.Today.AddDays(1).AddHours(15), PrepNotes = "Confirmar con el banco el formato del archivo.",
        });
    }

    /// <summary>Dibuja una «pantalla compartida» ficticia para que las capturas de ejemplo se distingan.</summary>
    private static void DrawScreen(string path, string caption, bool error)
    {
        const int w = 1280, h = 720;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(244, 246, 248)), null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(32, 38, 43)), null, new Rect(0, 0, w, 64));
            Text(dc, "Portal de facturación (pantalla ficticia)", 22, Brushes.White, 28, 18);
            dc.DrawRoundedRectangle(Brushes.White, new Pen(new SolidColorBrush(Color.FromRgb(210, 214, 220)), 1), new Rect(60, 110, w - 120, h - 190), 10, 10);
            Text(dc, caption, 34, error ? new SolidColorBrush(Color.FromRgb(180, 35, 24)) : new SolidColorBrush(Color.FromRgb(30, 34, 38)), 100, 150);
            for (var i = 0; i < 6; i++)
            {
                var y = 250 + i * 54;
                var highlight = error && i is 2 or 3;
                dc.DrawRoundedRectangle(new SolidColorBrush(highlight ? Color.FromRgb(253, 236, 234) : Color.FromRgb(238, 241, 244)), null, new Rect(100, y, w - 200, 38), 6, 6);
                dc.DrawRoundedRectangle(new SolidColorBrush(highlight ? Color.FromRgb(217, 45, 32) : Color.FromRgb(15, 110, 100)), null, new Rect(116, y + 11, 140 + i * 37 % 160, 16), 4, 4);
            }
        }
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void Text(DrawingContext dc, string text, double size, Brush brush, double x, double y) =>
        dc.DrawText(new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Semibold"), size, brush, 1.0), new Point(x, y));

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(dir.Replace(from, to));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) File.Copy(file, file.Replace(from, to), overwrite: true);
    }
}
