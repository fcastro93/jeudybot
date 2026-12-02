using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Acta.Core;
using Acta.Core.Data;
using Acta.Core.Indexing;
using Acta.Core.Meetings;

namespace Acta.App.Views;

/// <summary>Reuniones: lista a la izquierda y, a la derecha, la preparación o la ficha de la grabación.</summary>
public sealed class MeetingsView : UserControl
{
    private readonly MainWindow _shell;
    private readonly ActaServices _s;
    private readonly StackPanel _list = new();
    private readonly ContentControl _detail = new() { Focusable = false };
    private readonly TextBlock _space = Ui.Muted("", 11.5);
    private long? _selected;
    private string _detailKey = "";
    private RecordedMeetingPanel? _recorded;

    public MeetingsView(MainWindow shell)
    {
        _shell = shell;
        _s = shell.Services;
        var header = Ui.Grid("*,auto", "auto", Ui.Title("Reuniones"), Ui.Primary("Preparar reunión", NewMeeting, Glyph.Add).At(1));
        var left = new DockPanel { Margin = new Thickness(24, 20, 12, 0) };
        left.Children.Add(header.Docked(Dock.Top));
        left.Children.Add(new Border { Child = _space, Padding = new Thickness(2, 8, 0, 10) }.Docked(Dock.Bottom));
        left.Children.Add(Ui.Scroll(_list.M(0, 10, 8, 16)));
        var detailHost = new Border { Child = _detail, Background = Ui.B("Surface"), BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(1, 0, 0, 0) };
        var grid = Ui.Grid("360,*", "*", left, detailHost.At(1));
        Content = grid;
        ShowDetail(null);
        Unloaded += (_, _) => _recorded?.PausePlayback();
    }

    private void NewMeeting()
    {
        var meeting = new Meeting { Title = "", Kind = MeetingKind.Client };
        if (new MeetingEditDialog(_shell, meeting, _shell).ShowDialog() == true) OpenMeeting(meeting.Id);
    }

    // ---------- Lista ----------

    public void Refresh()
    {
        RebuildList();
        var meeting = _selected is { } id ? _s.Meetings.Get(id) : null;
        if (_selected is not null && meeting is null) { ShowDetail(null); return; }
        // La ficha solo se reconstruye si cambió de estado (para no interrumpir la reproducción ni lo que se esté editando).
        if (meeting is not null && DetailKey(meeting) != _detailKey) ShowDetail(meeting);
        else _recorded?.RefreshData();
        try { _space.Text = "Espacio usado por las grabaciones: " + TimeFormat.Bytes(_s.Storage.TotalUsage()); } catch { }
    }

    public void OpenMeeting(long id, double? seekTo = null)
    {
        var meeting = _s.Meetings.Get(id);
        if (meeting is null) return;
        if (_selected != id || DetailKey(meeting) != _detailKey) ShowDetail(meeting);
        RebuildList();
        if (seekTo is { } t) _recorded?.Seek(t, play: false);
    }

    /// <summary>Cambia la pestaña de la ficha grabada abierta (transcripcion, capturas, resumen, espacio).</summary>
    public void ShowRecordedTab(string tab) => _recorded?.ShowTab(tab);

    private static string DetailKey(Meeting m) => $"{m.Id}:{m.Status}:{m.AutoRecord}:{m.ScheduledAt?.Ticks}:{m.HasVideo}:{m.HasAudio}:{m.StatusDetail}";

    internal static (string Fg, string Bg) StatusColors(string status) => status switch
    {
        MeetingStatus.Scheduled => ("Accent", "AccentSoft"),
        MeetingStatus.Recording => ("Danger", "DangerSoft"),
        MeetingStatus.Processing => ("Warn", "WarnSoft"),
        MeetingStatus.Recorded => ("Ok", "OkSoft"),
        MeetingStatus.Failed => ("Danger", "DangerSoft"),
        _ => ("Muted", "Sunken"),
    };

    internal static string When(DateTime when)
    {
        var day = when.Date == DateTime.Today ? "Hoy" : when.Date == DateTime.Today.AddDays(1) ? "Mañana" : when.Date == DateTime.Today.AddDays(-1) ? "Ayer"
            : TaskDraftDialog.Capital(when.ToString("ddd d MMM", new System.Globalization.CultureInfo("es-ES")));
        return $"{day}, {when:HH:mm}";
    }

    private void RebuildList()
    {
        _list.Children.Clear();
        var all = _s.Meetings.All();
        if (all.Count == 0)
        {
            _list.Children.Add(Ui.Col(8, Ui.Icon(Glyph.Video, 26, "Faint").Left(), Ui.Text("Todavía no hay reuniones.", 15, bold: true),
                Ui.Muted("Prepara una reunión para vincularla a un cliente, proyecto o tarea, programar la grabación y tener después su transcripción, capturas y resumen.", 13)).M(0, 24, 0, 0));
            return;
        }
        void Group(string title, IEnumerable<Meeting> items)
        {
            var list = items.ToList();
            if (list.Count == 0) return;
            _list.Add(Ui.Text(title, 13, "Muted", bold: true).M(2, _list.Children.Count == 0 ? 4 : 16, 0, 6));
            foreach (var m in list) _list.Children.Add(Row(m));
        }
        Group("En curso", all.Where(m => m.Status is MeetingStatus.Recording or MeetingStatus.Processing));
        Group("Próximas", all.Where(m => m.Status is MeetingStatus.Prepared or MeetingStatus.Scheduled).OrderBy(m => m.ScheduledAt ?? DateTime.MaxValue));
        Group("Grabadas", all.Where(m => m.Status == MeetingStatus.Recorded).OrderByDescending(m => m.StartedAt ?? m.Created));
        Group("No realizadas", all.Where(m => m.Status is MeetingStatus.Failed or MeetingStatus.Cancelled).OrderByDescending(m => m.ScheduledAt ?? m.Created));
    }

    private FrameworkElement Row(Meeting m)
    {
        var (fg, bg) = StatusColors(m.Status);
        var when = m.StartedAt ?? m.ScheduledAt;
        var meta = Ui.Wrap(6, Ui.Chip(TaskDraftDialog.Capital(m.Status), fg, bg));
        if (when is { } w) meta.Children.Add(Ui.Chip(When(w), glyph: Glyph.Calendar).M(0, 0, 6, 6));
        if (m.AutoStartAt is { } auto && m.Status == MeetingStatus.Scheduled) meta.Children.Add(Ui.Chip($"Graba desde {auto:HH:mm}", "Accent", "AccentSoft", Glyph.Record).M(0, 0, 6, 6));
        if (m.Duration is { } d && m.Status == MeetingStatus.Recorded) meta.Children.Add(Ui.Chip(TimeFormat.Clock(d), glyph: Glyph.Clock).M(0, 0, 6, 6));
        var selected = m.Id == _selected;
        var card = new Border
        {
            Child = Ui.Col(6, Ui.Text(m.Title, 13.5), meta), Padding = new Thickness(12, 10, 12, 4), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 6),
            Background = Ui.B("Surface"), BorderBrush = Ui.B(selected ? "Accent" : "Line"), BorderThickness = new Thickness(selected ? 2 : 1), Cursor = Cursors.Hand, Focusable = true,
            FocusVisualStyle = Ui.S("FocusRing"),
        };
        System.Windows.Automation.AutomationProperties.SetName(card, m.Title);
        card.MouseLeftButtonUp += (_, _) => OpenMeeting(m.Id);
        card.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { OpenMeeting(m.Id); e.Handled = true; } };
        return card;
    }

    // ---------- Ficha ----------

    private void ShowDetail(Meeting? meeting)
    {
        _recorded?.Dispose();
        _recorded = null;
        _selected = meeting?.Id;
        _detailKey = meeting is null ? "" : DetailKey(meeting);
        // El chat sigue lo que hay en pantalla: el hilo de la tarea de la reunión (o el general).
        if (meeting is not null && _shell.CurrentView == "reuniones") _shell.Chat.SetTask(meeting.TaskId is { } linked ? _s.Tasks.Get(linked) : null);
        if (meeting is null)
        {
            _detail.Content = Ui.Col(8, Ui.Icon(Glyph.Video, 26, "Faint").Left(), Ui.Text("Elige una reunión", 15, bold: true),
                Ui.Muted("Antes de la reunión verás sus pendientes y documentos y podrás programar la grabación. Después, el video, la transcripción con marcas de tiempo, las capturas y el resumen.", 13)).M(28, 60, 28, 0).MaxW(440).Left().VTop();
            return;
        }
        if (meeting.Status is MeetingStatus.Recorded or MeetingStatus.Processing)
        {
            _recorded = new RecordedMeetingPanel(_shell, meeting, () => ShowDetail(_s.Meetings.Get(meeting.Id)), () => { ShowDetail(null); RebuildList(); });
            _detail.Content = _recorded;
            return;
        }
        _detail.Content = Ui.Scroll(BuildPrepared(meeting).M(26, 20, 26, 28));
    }

    private UIElement Header(Meeting meeting, params UIElement?[] actions)
    {
        var (fg, bg) = StatusColors(meeting.Status);
        var chips = Ui.Wrap(6, Ui.Chip(TaskDraftDialog.Capital(meeting.Status), fg, bg), Ui.Chip("Reunión " + (meeting.Kind == MeetingKind.Other ? "general" : meeting.Kind == MeetingKind.Client ? "con cliente" : meeting.Kind == MeetingKind.Incident ? "de incidente" : meeting.Kind)));
        if (meeting.Client is not null) chips.Children.Add(Ui.Chip(meeting.Client, glyph: Glyph.Person).M(0, 0, 6, 6));
        if (meeting.Project is not null) chips.Children.Add(Ui.Chip(meeting.Project).M(0, 0, 6, 6));
        if (meeting.Incident is not null) chips.Children.Add(Ui.Chip(meeting.Incident, "Warn", "WarnSoft").M(0, 0, 6, 6));
        if (meeting.Origin == "comando") chips.Children.Add(Ui.Chip("Preparada desde el comando local", glyph: Glyph.Terminal).M(0, 0, 6, 6));
        var actionRow = Ui.Row(2);
        foreach (var a in actions) actionRow.Add(a, 2);
        var col = Ui.Col(8, Ui.Grid("*,auto", "auto", Ui.Title(meeting.Title), actionRow.VTop().At(1)), chips);
        if (meeting.TaskId is { } taskId && _s.Tasks.Get(taskId) is { } task)
            col.Add(Ui.Ghost("Tarea: " + SpanishText.Truncate(task.Title, 70), () => _shell.OpenTask(task.Id), Glyph.Board), 0);
        return col;
    }

    private StackPanel BuildPrepared(Meeting meeting)
    {
        var recording = meeting.Status == MeetingStatus.Recording;
        var col = Ui.Col(16, Header(meeting,
            recording ? null : Ui.IconBtn(Glyph.Edit, "Editar la reunión", () => { if (new MeetingEditDialog(_shell, meeting, _shell).ShowDialog() == true) { ShowDetail(_s.Meetings.Get(meeting.Id)); RebuildList(); } }),
            recording ? null : Ui.IconBtn(Glyph.Delete, "Eliminar la reunión", () =>
            {
                if (!Dialogs.Confirm(_shell, "Eliminar la reunión", $"Se eliminará «{meeting.Title}» de la lista.", "Eliminar", danger: true)) return;
                _s.Meetings.Delete(meeting.Id);
                ShowDetail(null);
                RebuildList();
            })));

        if (meeting.Status == MeetingStatus.Failed) col.Add(Ui.Notice(meeting.StatusDetail ?? "La grabación no se inició.", "error"));
        else if (!string.IsNullOrEmpty(meeting.StatusDetail)) col.Add(Ui.Notice(meeting.StatusDetail, meeting.StatusDetail.StartsWith("Sin programar") ? "warn" : "info"));

        // ----- Grabación -----
        var rec = Ui.Col(10, Ui.H2("Grabación"));
        if (recording)
        {
            rec.Add(Ui.Notice("Se está grabando. Usa la franja roja de arriba o el indicador flotante para marcar momentos, pausar o detener.", "info"));
        }
        else
        {
            var readiness = _s.MeetingService.CheckReadiness(requireSourcesAvailableNow: false);
            rec.Add(SourcesSummary(readiness));
            foreach (var missing in readiness.Missing) rec.Add(Ui.Notice(missing, "error", Ui.Ghost("Abrir Ajustes", () => _shell.OpenSettings(missing.Contains("FFmpeg") ? "diagnostico" : "dispositivos"))), 6);
            // Los avisos (p. ej. que solo hay audio general del sistema) se muestran antes de iniciar.
            foreach (var notice in readiness.Notices) rec.Add(Ui.Notice(notice, "warn"), 6);

            if (meeting.ScheduledAt is { } at)
            {
                if (meeting is { Status: MeetingStatus.Scheduled, AutoStartAt: { } auto })
                    rec.Add(Ui.Notice($"Programada: Acta intentará iniciar la grabación {When(auto).ToLowerInvariant()} ({(meeting.LeadSeconds == 60 ? "un minuto" : meeting.LeadSeconds + " s")} antes del inicio). La app tiene que estar abierta a esa hora.", "ok",
                        Ui.Btn("Cancelar programación", () => { _s.MeetingService.CancelSchedule(meeting.Id); _shell.UpdateStatus(); })));
                else
                    rec.Add(Ui.Row(10, Ui.Btn("Programar inicio un minuto antes", () =>
                    {
                        var report = _s.MeetingService.Schedule(meeting);
                        if (!report.Ready) Dialogs.Error(_shell, "No se pudo programar:\n\n• " + string.Join("\n• ", report.Missing));
                        else _shell.Toast($"Programada: la grabación empezará a las {meeting.AutoStartAt:HH:mm}." + (report.Notices.Count > 0 ? " " + string.Join(" ", report.Notices) : ""), report.Notices.Count > 0 ? "warn" : "ok");
                        _shell.UpdateStatus();
                    }, "Btn", Glyph.Clock), Ui.Muted($"Inicio de la reunión: {When(at)}", 12).VCenter()));
            }
            else rec.Add(Ui.Muted("Para programar el inicio automático, edita la reunión y ponle fecha y hora.", 12));

            rec.Add(Ui.Row(8,
                Ui.AsyncBtn("Grabar ahora", async () => { await _shell.StartRecordingAsync(meeting.Id); }, "BtnRec", Glyph.Record),
                Ui.Btn("Probar sonido", () => new SoundCheckDialog(_s, _shell).ShowDialog(), "Btn", Glyph.Volume, "Graba unos segundos de prueba y dice si se oyó tu micrófono y el audio de la llamada"),
                Ui.Ghost("Cambiar fuentes", () => _shell.OpenSettings("dispositivos"), Glyph.Settings)), 4);
            rec.Add(Ui.Muted("Mientras se graba verás una franja roja en Acta y un indicador flotante con pausa, marca y detener. El indicador no sale en el video.", 11.5));
        }
        col.Add(Ui.Card(rec, 16, "Paper"));

        // ----- Preparación: pendientes, documentos y reuniones anteriores -----
        var context = _s.MeetingService.ContextFor(meeting);
        var prep = Ui.Col(6, Ui.H2("Para esta reunión"));
        if (context.PendingTasks.Count + context.Documents.Count + context.PreviousMeetings.Count + context.OpenItems.Count == 0)
            prep.Add(Ui.Muted("No hay pendientes ni documentos relacionados. Vincula la reunión a un cliente, proyecto, incidente o tarea para verlos aquí.", 12.5));
        if (context.PendingTasks.Count > 0)
        {
            prep.Add(Ui.Label($"Pendientes relacionados ({context.PendingTasks.Count})").M(0, 8));
            foreach (var t in context.PendingTasks.Take(10))
            {
                var task = t;
                var (fg, bg) = BoardView.StatusColors(t.Status);
                prep.Add(BoardView.LinkRow(Glyph.Board, t.Title, t.DueDate is { } d ? "Fecha: " + d.ToString("dd/MM/yyyy") : null, () => _shell.OpenTask(task.Id), Ui.Chip(TaskDraftDialog.Capital(t.Status), fg, bg)), 1);
            }
        }
        if (context.OpenItems.Count > 0)
        {
            prep.Add(Ui.Label("Quedó pendiente en la reunión anterior").M(0, 8));
            foreach (var item in context.OpenItems) prep.Add(Ui.Text("• " + item.Text, 13), 2);
        }
        if (context.Documents.Count > 0)
        {
            prep.Add(Ui.Label($"Documentos y entregables ({context.Documents.Count})").M(0, 8));
            foreach (var f in context.Documents.Take(12))
            {
                var file = f;
                prep.Add(BoardView.LinkRow(Glyph.Document, f.Meta.Title ?? Path.GetFileName(f.Path), $"{f.Path} · {f.Kind}", () =>
                {
                    if (_s.Indexer.FullPath(file.Path) is { } full && File.Exists(full)) Ui.OpenExternal(full);
                }), 1);
            }
        }
        if (context.PreviousMeetings.Count > 0)
        {
            prep.Add(Ui.Label("Reuniones anteriores").M(0, 8));
            foreach (var p in context.PreviousMeetings)
            {
                var previous = p;
                prep.Add(BoardView.LinkRow(Glyph.Video, p.Title, (p.StartedAt ?? p.Created).ToString("dd/MM/yyyy HH:mm"), () => OpenMeeting(previous.Id)), 1);
            }
        }
        col.Add(prep);

        var notes = Ui.Input(meeting.PrepNotes, "Temas a tratar, preguntas, lo que no quieres olvidar…", multiline: true);
        notes.MinHeight = 80;
        notes.LostFocus += (_, _) =>
        {
            var fresh = _s.Meetings.Get(meeting.Id);
            var value = string.IsNullOrWhiteSpace(notes.Text) ? null : notes.Text.Trim();
            if (fresh is null || fresh.PrepNotes == value) return;
            fresh.PrepNotes = value;
            meeting.PrepNotes = value;
            _s.Meetings.Save(fresh);
        };
        col.Add(Ui.Field("Notas de preparación", notes));
        return col;
    }

    internal static UIElement SourcesSummary(ReadinessReport report)
    {
        UIElement Line(string glyph, string label, string? value) =>
            Ui.Grid("auto,150,*", "auto", Ui.Icon(glyph, 14, value is null ? "Danger" : "Muted").VTop().M(0, 2, 10, 0), Ui.Muted(label, 12.5).At(1), Ui.Text(value ?? "Sin elegir", 13, value is null ? "Danger" : "Ink").At(2));
        return Ui.Col(6,
            Line(Glyph.Screen, "Video", report.VideoDescription),
            Line(Glyph.Mic, "Tu voz (micrófono)", report.MicDescription),
            Line(Glyph.Headphone, "Voz de la reunión", report.CallDescription));
    }
}

/// <summary>Crear o editar una reunión: vínculos, fecha y hora, y programación de la grabación.</summary>
public sealed class MeetingEditDialog : DialogWindow
{
    public MeetingEditDialog(MainWindow shell, Meeting meeting, Window? owner) : base(meeting.Id == 0 ? "Preparar reunión" : "Editar reunión", 620, owner)
    {
        var s = shell.Services;
        var tasks = s.Tasks.All();
        var title = Ui.Input(meeting.Title, "Por ejemplo: Seguimiento semanal con Ana");
        var kind = meeting.Kind;
        var kindCombo = Ui.Combo(MeetingKind.All, k => k switch { MeetingKind.Daily => "Diaria", MeetingKind.Weekly => "Semanal", MeetingKind.Client => "Con cliente", MeetingKind.Incident => "De incidente", _ => "Otra" }, k => k == meeting.Kind, k => kind = k);
        var client = Ui.Input(meeting.Client, "Opcional");
        var project = Ui.Input(meeting.Project, "Opcional");
        var incident = Ui.Input(meeting.Incident, "Opcional");
        long? taskId = meeting.TaskId;
        var taskCombo = Ui.Combo<TaskItem?>(new TaskItem?[] { null }.Concat(tasks.Where(t => t.Status != TaskState.Done || t.Id == meeting.TaskId)), t => t is null ? "Ninguna" : (t.Key is null ? "" : t.Key + " · ") + t.Title, t => t?.Id == meeting.TaskId, t =>
        {
            taskId = t?.Id;
            if (t is null) return;
            // Al elegir una tarea se proponen su cliente, proyecto e incidente (se pueden cambiar).
            if (client.Text.Length == 0) client.Text = t.Client ?? "";
            if (project.Text.Length == 0) project.Text = t.Project ?? "";
            if (incident.Text.Length == 0) incident.Text = t.Incident ?? "";
        });
        if (taskCombo.SelectedItem is null) taskCombo.SelectedIndex = 0;
        var date = new DatePicker { SelectedDate = meeting.ScheduledAt?.Date, FirstDayOfWeek = DayOfWeek.Monday, MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        var time = Ui.Input(meeting.ScheduledAt?.ToString("HH:mm"), "HH:mm");
        var auto = Ui.Check("Iniciar la grabación sola un minuto antes", meeting.AutoRecord);
        var problem = new ContentControl { Focusable = false };

        // Lo que se grabaría: se verifica antes de programar.
        var readiness = s.MeetingService.CheckReadiness(requireSourcesAvailableNow: false);
        var sources = Ui.Col(6, MeetingsView.SourcesSummary(readiness));
        foreach (var notice in readiness.Notices) sources.Add(Ui.Notice(notice, "warn"), 4);
        foreach (var missing in readiness.Missing) sources.Add(Ui.Notice(missing, "error"), 4);

        SetBody(Ui.Col(12,
            Ui.Field("Título", title),
            Ui.Grid("*,12,*", "auto", Ui.Field("Tipo", kindCombo), Ui.Field("Tarea relacionada", taskCombo).At(2)),
            Ui.Grid("*,12,*,12,*", "auto", Ui.Field("Cliente", client), Ui.Field("Proyecto", project).At(2), Ui.Field("Incidente", incident).At(4)),
            Ui.Grid("*,12,*", "auto", Ui.Field("Fecha", date), Ui.Field("Hora de inicio", time, "Formato 24 h, por ejemplo 15:00").At(2)),
            auto,
            Ui.Card(Ui.Col(8, Ui.Label("Fuentes con las que se grabará"), sources), 12, "Surface"),
            problem));

        var save = Ui.Primary("Guardar", () =>
        {
            void Fail(string message) => problem.Content = Ui.Notice(message, "error");
            if (title.Text.Trim().Length == 0) { Fail("Ponle un título a la reunión."); return; }
            DateTime? start = null;
            if (date.SelectedDate is { } d)
            {
                if (!TimeOnly.TryParse(time.Text.Trim().Replace('.', ':'), out var t)) { Fail("Escribe la hora de inicio, por ejemplo 15:00."); return; }
                start = d.Date + t.ToTimeSpan();
            }
            else if (time.Text.Trim().Length > 0)
            {
                if (!TimeOnly.TryParse(time.Text.Trim().Replace('.', ':'), out var t)) { Fail("No entiendo la hora; usa el formato 15:00."); return; }
                start = DateTime.Today + t.ToTimeSpan();
            }
            if (auto.IsChecked == true && start is null) { Fail("Para programar la grabación hace falta la fecha y la hora."); return; }

            meeting.Title = title.Text.Trim();
            meeting.Kind = kind;
            meeting.Client = Blank(client.Text);
            meeting.Project = Blank(project.Text);
            meeting.Incident = Blank(incident.Text);
            meeting.TaskId = taskId;
            meeting.ScheduledAt = start;
            if (auto.IsChecked == true)
            {
                var report = s.MeetingService.Schedule(meeting);
                if (!report.Ready)
                {
                    // La reunión queda guardada como preparada; se explica por qué no se pudo programar.
                    Dialogs.Error(this, "La reunión se guardó, pero la grabación no quedó programada:\n\n• " + string.Join("\n• ", report.Missing));
                }
                else shell.Toast($"Reunión guardada. La grabación empezará {MeetingsView.When(meeting.AutoStartAt!.Value).ToLowerInvariant()}." + (report.Notices.Count > 0 ? " " + string.Join(" ", report.Notices) : ""), report.Notices.Count > 0 ? "warn" : "ok");
            }
            else s.MeetingService.Prepare(meeting);
            shell.UpdateStatus();
            DialogResult = true;
        });
        save.IsDefault = true;
        SetFooter(CancelButton(), save);
        Loaded += (_, _) => title.Focus();
    }

    private static string? Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

/// <summary>Prueba previa de sonido: graba unos segundos reales y dice si se oyó cada pista.</summary>
public sealed class SoundCheckDialog : DialogWindow
{
    public SoundCheckDialog(ActaServices s, Window? owner) : base("Probar sonido", 520, owner)
    {
        var result = new ContentControl { Focusable = false };
        var (_, description, notice) = Acta.Core.Capture.MeetingRecorder.DescribeCallAudio(s.Settings.Current.CallAudioMode, s.Settings.Current.CallAudioProcess);
        Button? run = null;
        run = Ui.AsyncBtn("Grabar 6 segundos de prueba", async () =>
        {
            result.Content = Ui.Row(10, new ProgressBar { IsIndeterminate = true, Width = 120 }.VCenter(), Ui.Text("Grabando… habla y deja sonando la llamada o cualquier audio.", 13));
            var (test, recording) = await s.Setup.TestRecordingAsync(6);
            var col = Ui.Col(8, Ui.Notice(test.Summary, test.Ok ? "ok" : "warn"));
            if (recording is not null)
            {
                col.Add(Ui.Text($"Tu voz (micrófono): {Level(recording.MicRecorded, recording.MicPeak)}", 13));
                col.Add(Ui.Text($"Voz de la reunión ({recording.CallAudio}): {Level(recording.CallRecorded, recording.CallPeak)}", 13));
                foreach (var warning in recording.Warnings) col.Add(Ui.Notice(warning, "warn"));
            }
            if (test.Detail is not null) col.Add(Ui.Muted(test.Detail, 12));
            if (test.FilePath is { } file && File.Exists(file)) col.Add(Ui.Btn("Reproducir la prueba", () => Ui.OpenExternal(file), "Btn", Glyph.Play));
            result.Content = col;
        }, "BtnPrimary", Glyph.Record);
        SetBody(Ui.Col(12, Ui.H2("Prueba previa de sonido"),
            Ui.Text("Se graban unos segundos de la pantalla, tu micrófono y el audio de la llamada, tal como se grabaría la reunión.", 13),
            Ui.Muted("Audio de la llamada: " + description, 12.5), notice is null ? null : Ui.Notice(notice, "warn"), run, result));
        SetFooter(CancelButton("Cerrar"));
    }

    private static string Level(bool recorded, float peak) =>
        !recorded ? "no se pudo grabar" : peak < 0.003f ? "se grabó, pero en silencio (¿micrófono silenciado o nada sonando?)" : peak < 0.03f ? "se oye bajo" : "se oye bien";
}
