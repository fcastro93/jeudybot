using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Acta.Core;
using Acta.Core.Assistant;
using Acta.Core.Data;
using Acta.Core.Indexing;
using Acta.Core.Meetings;
using Acta.Core.Tasks;

namespace Acta.App.Views;

/// <summary>Ficha de una reunión grabada: reproductor, transcripción, capturas, resumen con tareas propuestas y espacio.</summary>
public sealed class RecordedMeetingPanel : UserControl, IDisposable
{
    private readonly MainWindow _shell;
    private readonly ActaServices _s;
    private Meeting _meeting;
    private readonly Action _rebuild;
    private readonly Action _deleted;
    private readonly MediaElement _player = new() { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, ScrubbingEnabled = true, Stretch = Stretch.Uniform };
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, IsMoveToPointEnabled = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _clock = Ui.Text("00:00 / 00:00", 12.5, "Muted", wrap: false);
    private readonly Button _playButton;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly ContentControl _tabHost = new() { Focusable = false };
    private readonly List<(double Start, double End, Border Row)> _rows = [];
    private Border? _currentRow;
    private string _tab = "transcripcion";
    private bool _playing, _dragging, _opened, _disposed;
    private double? _pendingSeek;
    private bool _pendingPlay;
    private string _filter = "";

    public RecordedMeetingPanel(MainWindow shell, Meeting meeting, Action rebuild, Action deleted)
    {
        _shell = shell;
        _s = shell.Services;
        _meeting = meeting;
        _rebuild = rebuild;
        _deleted = deleted;

        _playButton = Ui.Btn("", TogglePlay, "BtnPrimary", Glyph.Play, "Reproducir o pausar");
        _playButton.Padding = new Thickness(11, 6, 11, 6);
        _player.MediaOpened += (_, _) =>
        {
            _opened = true;
            if (_player.NaturalDuration.HasTimeSpan) _seek.Maximum = Math.Max(1, _player.NaturalDuration.TimeSpan.TotalSeconds);
            if (_pendingSeek is { } t) { var play = _pendingPlay; _pendingSeek = null; Seek(t, play); }
            UpdateClock();
        };
        _player.MediaEnded += (_, _) => { _player.Pause(); SetPlaying(false); };
        _player.MediaFailed += (_, e) => { Log.Warn("Reproductor: " + e.ErrorException?.Message); _shell.Toast("Windows no pudo reproducir el archivo: " + e.ErrorException?.Message, "warn"); };
        _seek.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _dragging = true));
        _seek.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => { _dragging = false; _player.Position = TimeSpan.FromSeconds(_seek.Value); UpdateClock(); }));
        _seek.ValueChanged += (_, _) => { if (!_dragging && _opened && Math.Abs(_player.Position.TotalSeconds - _seek.Value) > 0.6) { _player.Position = TimeSpan.FromSeconds(_seek.Value); UpdateClock(); } };
        _timer.Tick += (_, _) => OnTick();
        Build();
        Unloaded += (_, _) => PausePlayback();
    }

    private double Position => _opened ? _player.Position.TotalSeconds : _pendingSeek ?? 0;
    private double Length => _meeting.Duration ?? (_player.NaturalDuration.HasTimeSpan ? _player.NaturalDuration.TimeSpan.TotalSeconds : 0);

    // ---------- Estructura ----------

    private void Build()
    {
        var m = _meeting;
        var (fg, bg) = MeetingsView.StatusColors(m.Status);
        var chips = Ui.Wrap(6, Ui.Chip(TaskDraftDialog.Capital(m.Status), fg, bg));
        if (m.StartedAt is { } started) chips.Children.Add(Ui.Chip(started.ToString("dd/MM/yyyy HH:mm"), glyph: Glyph.Calendar).M(0, 0, 6, 6));
        if (m.Duration is { } d) chips.Children.Add(Ui.Chip(TimeFormat.Clock(d), glyph: Glyph.Clock).M(0, 0, 6, 6));
        if (m.Client is not null) chips.Children.Add(Ui.Chip(m.Client, glyph: Glyph.Person).M(0, 0, 6, 6));
        if (m.Incident is not null) chips.Children.Add(Ui.Chip(m.Incident, "Warn", "WarnSoft").M(0, 0, 6, 6));
        if (m.CallAudio is not null) chips.Children.Add(Ui.Chip("Audio de la llamada: " + (m.CallAudio.StartsWith("aplicacion:") ? "solo " + m.CallAudio[11..] : m.CallAudio == "sistema" ? "todo el sistema" : m.CallAudio), glyph: Glyph.Headphone).M(0, 0, 6, 6));

        var header = Ui.Col(6, Ui.Title(m.Title), chips);
        if (m.TaskId is { } taskId && _s.Tasks.Get(taskId) is { } task)
            header.Add(Ui.Ghost("Tarea: " + SpanishText.Truncate(task.Title, 70), () => _shell.OpenTask(task.Id), Glyph.Board), 0);
        if (m.Status == MeetingStatus.Processing) header.Add(Ui.Notice("Se está transcribiendo y resumiendo en segundo plano; el avance aparece arriba. Ya puedes ver el video.", "info"), 4);
        if (!string.IsNullOrEmpty(m.StatusDetail)) header.Add(Ui.Notice(m.StatusDetail, m.StatusDetail.Contains("incompleto") || m.StatusDetail.Contains("no se") ? "warn" : "info"), 4);

        // ----- Reproductor -----
        UIElement playerArea;
        var source = m.HasVideo ? m.VideoPath : m.HasAudio ? m.AudioPath : null;
        if (source is null)
        {
            playerArea = Ui.Notice(StorageManager.Unavailable(m, "reproducir") ?? "No hay video ni audio de esta reunión.", "warn");
        }
        else
        {
            if (m.HasVideo)
            {
                _player.MaxHeight = 300;
                _player.MinHeight = 160;
            }
            else _player.Height = 0;
            var controls = Ui.Grid("auto,*,auto,auto,auto", "auto", _playButton, _seek.M(12, 0, 12, 0).At(1), _clock.VCenter().At(2),
                Ui.Btn("Capturar", () => _ = CaptureNowAsync(), "Btn", Glyph.Camera, "Guardar una captura de este momento").M(12, 0).At(3),
                Ui.IconBtn(Glyph.Open, "Abrir en el reproductor de Windows", () => Ui.OpenExternal(source)).At(4));
            var screen = new Border { Background = Brushes.Black, CornerRadius = new CornerRadius(8), Child = _player, ClipToBounds = true, Visibility = m.HasVideo ? Visibility.Visible : Visibility.Collapsed };
            var col = Ui.Col(8, screen, controls);
            if (!m.HasVideo) col.Add(Ui.Muted(StorageManager.Unavailable(m, "captura") ?? "Solo queda el audio de esta reunión.", 12));
            playerArea = col;
            try
            {
                _player.Source = new Uri(source);
                _player.Play();   // abrir y pausar para mostrar el primer cuadro
                _player.Pause();
                _timer.Start();
            }
            catch (Exception ex) { Log.Warn("No se pudo abrir el medio: " + ex.Message); }
        }

        var tabs = Ui.Row(0,
            Ui.Segment("Transcripción", "ficha", _tab == "transcripcion", () => ShowTab("transcripcion")),
            Ui.Segment("Capturas", "ficha", _tab == "capturas", () => ShowTab("capturas")),
            Ui.Segment("Resumen y tareas", "ficha", _tab == "resumen", () => ShowTab("resumen")),
            Ui.Segment("Espacio y archivos", "ficha", _tab == "espacio", () => ShowTab("espacio")));
        var tabBar = new Border { Child = tabs, BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(0, 0, 0, 1), Margin = new Thickness(0, 10, 0, 0) };

        var top = Ui.Col(12, header, playerArea, tabBar);
        var dock = new DockPanel { Margin = new Thickness(26, 20, 14, 0) };
        dock.Children.Add(top.M(0, 0, 12, 0).Docked(Dock.Top));
        dock.Children.Add(_tabHost);
        Content = dock;
        ShowTab(_tab);
    }

    public void ShowTab(string tab)
    {
        _tab = tab;
        _rows.Clear();
        _currentRow = null;
        UIElement content = tab switch
        {
            "capturas" => BuildCaptures(),
            "resumen" => BuildSummary(),
            "espacio" => BuildStorage(),
            _ => BuildTranscript(),
        };
        _tabHost.Content = Ui.Scroll(new Border { Child = content, Padding = new Thickness(0, 14, 14, 28) });
    }

    /// <summary>Vuelve a leer los datos (terminó el procesamiento, se añadió una captura…) sin tocar el reproductor.</summary>
    public void RefreshData()
    {
        if (_disposed) return;
        if (_s.Meetings.Get(_meeting.Id) is { } fresh) _meeting = fresh;
        if (!IsKeyboardFocusWithin || _tab != "resumen") ShowTab(_tab);
    }

    // ---------- Reproducción ----------

    public void Seek(double seconds, bool play)
    {
        if (!_opened) { _pendingSeek = seconds; _pendingPlay = play; return; }
        _player.Position = TimeSpan.FromSeconds(Math.Max(0, seconds));
        _seek.Value = Math.Max(0, seconds);
        if (play) { _player.Play(); SetPlaying(true); }
        UpdateClock();
    }

    public void PausePlayback()
    {
        if (!_playing) return;
        try { _player.Pause(); } catch { }
        SetPlaying(false);
    }

    private void TogglePlay()
    {
        if (_player.Source is null) return;
        if (_playing) _player.Pause();
        else
        {
            if (Length > 0 && Position >= Length - 0.3) _player.Position = TimeSpan.Zero;
            _player.Play();
        }
        SetPlaying(!_playing);
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        _playButton.Content = new TextBlock { Text = playing ? Glyph.Pause : Glyph.Play, FontFamily = Ui.Font("IconFont"), FontSize = 13 };
    }

    private void UpdateClock() => _clock.Text = $"{TimeFormat.Clock(Position)} / {TimeFormat.Clock(Length)}";

    private void OnTick()
    {
        if (!_opened) return;
        if (!_dragging) _seek.Value = Math.Min(_seek.Maximum, _player.Position.TotalSeconds);
        UpdateClock();
        if (_rows.Count == 0) return;
        var t = Position;
        Border? now = null;
        foreach (var (start, end, row) in _rows)
        {
            if (t >= start && t < end) { now = row; break; }
        }
        if (now == _currentRow) return;
        if (_currentRow is not null) _currentRow.Background = Brushes.Transparent;
        _currentRow = now;
        if (now is null) return;
        now.Background = Ui.B("AccentSoft");
        if (_playing) now.BringIntoView();
    }

    private async Task CaptureNowAsync()
    {
        if (StorageManager.Unavailable(_meeting, "captura") is { } problem) { _shell.Toast(problem, "warn"); return; }
        var t = Position;
        var capture = await _s.Recording.AddCaptureAtAsync(_meeting.Id, t);
        if (capture is null) { _shell.Toast("No se pudo extraer la imagen de ese momento.", "error"); return; }
        _shell.Toast($"Captura añadida en {TimeFormat.Clock(t)}.", "ok");
        if (_tab == "capturas") ShowTab("capturas");
    }

    // ---------- Transcripción ----------

    private UIElement BuildTranscript()
    {
        var segments = _s.Meetings.Segments(_meeting.Id);
        var col = Ui.Col(8);
        if (segments.Count == 0)
        {
            if (_meeting.Status == MeetingStatus.Processing) { col.Add(Ui.Muted("La transcripción aparecerá aquí cuando termine el procesamiento.", 13)); return col; }
            var problem = StorageManager.Unavailable(_meeting, "transcribir") ?? (_s.Transcriber.IsReady ? null : "Falta el modelo de transcripción (Ajustes › Diagnóstico).");
            col.Add(Ui.Notice(problem ?? "Esta reunión todavía no tiene transcripción.", problem is null ? "info" : "warn",
                problem is null ? Ui.Btn("Transcribir ahora", StartProcessing, "Btn", Glyph.Refresh)
                : !_s.Transcriber.IsReady && (_meeting.HasAudio || _meeting.HasVideo) ? Ui.Ghost("Abrir Ajustes", () => _shell.OpenSettings("diagnostico")) : null));
            return col;
        }

        var search = Ui.Input(_filter, "Buscar en la transcripción…");
        var copyAll = Ui.Ghost("Copiar todo", () => { if (Ui.CopyText(MeetingAnalyzer.TranscriptMarkdown(_meeting, segments))) _shell.Toast("Transcripción copiada con sus marcas de tiempo.", "ok"); }, Glyph.Copy);
        col.Add(Ui.Grid("*,auto", "auto", search, copyAll.M(8, 0).At(1)));
        var list = Ui.Col(0);
        col.Add(list);
        var canPlay = _meeting.HasVideo || _meeting.HasAudio;

        void Fill()
        {
            list.Children.Clear();
            _rows.Clear();
            _currentRow = null;
            var q = SpanishText.Normalize(_filter.Trim());
            foreach (var s in segments)
            {
                if (q.Length > 0 && !SpanishText.Normalize(s.Text).Contains(q)) continue;
                var segment = s;
                var time = new Button { Style = Ui.S("BtnGhost"), Content = TimeFormat.Clock(s.Start), FontFamily = Ui.Font("MonoFont"), FontSize = 12, Padding = new Thickness(6, 2, 6, 2), MinHeight = 22, VerticalAlignment = VerticalAlignment.Top,
                    ToolTip = canPlay ? "Reproducir desde aquí" : StorageManager.Unavailable(_meeting, "reproducir"), IsEnabled = canPlay };
                time.Click += (_, _) => Seek(segment.Start, play: true);
                var copy = Ui.IconBtn(Glyph.Copy, "Copiar esta cita con su minuto", () =>
                {
                    var quote = new ExcerptRef { MeetingId = _meeting.Id, MeetingTitle = _meeting.Title, MeetingDate = _meeting.StartedAt, T = segment.Start, End = segment.End, Text = segment.Text.Trim() }.Quote;
                    if (Ui.CopyText(quote)) _shell.Toast("Cita copiada con su minuto.", "ok");
                });
                copy.Opacity = 0.55;
                var row = new Border
                {
                    CornerRadius = new CornerRadius(6), Padding = new Thickness(2, 2, 2, 2), Background = Brushes.Transparent,
                    Child = Ui.Grid("auto,*,auto", "auto", time, Ui.Selectable(s.Text.Trim(), 13.5).M(6, 3, 6, 3).At(1), copy.VTop().At(2)),
                };
                list.Children.Add(row);
                _rows.Add((s.Start, s.End, row));
            }
            if (list.Children.Count == 0) list.Add(Ui.Muted("Nada coincide con la búsqueda.", 12.5).M(4, 8));
        }
        search.TextChanged += (_, _) => { _filter = search.Text; Fill(); };
        Fill();
        return col;
    }

    private void StartProcessing()
    {
        var id = _meeting.Id;
        var fresh = _s.Meetings.Get(id);
        if (fresh is null) return;
        fresh.Status = MeetingStatus.Processing;
        _s.Meetings.Save(fresh);
        _ = Task.Run(() => _s.Recording.ProcessAsync(id));
    }

    // ---------- Capturas ----------

    private UIElement BuildCaptures()
    {
        var captures = _s.Meetings.Captures(_meeting.Id).OrderBy(c => c.T).ToList();
        var col = Ui.Col(10);
        var unavailable = StorageManager.Unavailable(_meeting, "captura");
        col.Add(Ui.Grid("*,auto", "auto",
            Ui.Muted("Las que marcaste durante la reunión quedan aceptadas. Las sugeridas salen de cambios de pantalla y de pasajes donde se habla de lo que se muestra: acéptalas o descártalas.", 12.5),
            Ui.Btn("Añadir la del momento actual", () => _ = CaptureNowAsync(), "Btn", Glyph.Camera, unavailable).M(12, 0).VTop().At(1)));
        if (unavailable is not null) col.Add(Ui.Notice(unavailable, "warn"));
        if (captures.Count == 0) { col.Add(Ui.Muted("Esta reunión no tiene capturas.", 13)); return col; }

        var wrap = new WrapPanel();
        foreach (var c in captures)
        {
            var capture = c;
            var suggested = c.Status == CaptureStatus.Suggested;
            var thumb = Ui.Thumbnail(c.Path, 214, () => Seek(capture.T, play: false));
            thumb.ToolTip = "Ir a este momento";
            var actions = Ui.Row(0);
            if (suggested)
            {
                actions.Add(Ui.Ghost("Aceptar", () => { _s.Meetings.SetCaptureStatus(capture.Id, CaptureStatus.Accepted); ShowTab("capturas"); }, Glyph.Check));
                actions.Add(Ui.Ghost("Descartar", () => { _s.Meetings.SetCaptureStatus(capture.Id, CaptureStatus.Discarded); ShowTab("capturas"); }, Glyph.Close));
            }
            else
            {
                actions.Add(Ui.Ghost("Copiar", () => { if (Ui.CopyImage(capture.Path)) _shell.Toast("Imagen copiada.", "ok"); }, Glyph.Copy));
                actions.Add(Ui.IconBtn(Glyph.Edit, "Poner o cambiar la nota", () =>
                {
                    var note = Dialogs.Prompt(_shell, "Nota de la captura", "Qué se ve en esta captura", capture.Note);
                    if (note is null) return;
                    _s.Meetings.SetCaptureStatus(capture.Id, capture.Status, note.Length == 0 ? null : note);
                    ShowTab("capturas");
                }));
                actions.Add(Ui.IconBtn(Glyph.Delete, "Descartar esta captura", () => { _s.Meetings.SetCaptureStatus(capture.Id, CaptureStatus.Discarded); ShowTab("capturas"); }));
            }
            var card = Ui.Col(4, thumb,
                Ui.Row(6, Ui.Text("min " + TimeFormat.Clock(c.T), 12.5, bold: true), Ui.Chip(c.Origin, suggested ? "Warn" : "Muted", suggested ? "WarnSoft" : "Sunken")),
                c.Note is null ? null : Ui.Muted(SpanishText.Truncate(c.Note, 90), 11.5).MaxW(214), actions);
            wrap.Children.Add(card.M(0, 0, 14, 16).W(214));
        }
        col.Add(wrap);
        return col;
    }

    // ---------- Resumen y tareas ----------

    private UIElement BuildSummary()
    {
        var col = Ui.Col(12);
        var analyses = _s.Meetings.Analyses(_meeting.Id);
        var hasTranscript = _s.Meetings.HasTranscript(_meeting.Id);
        col.Add(Ui.Wrap(8,
            Ui.AsyncBtn("Volver a resumir en este equipo", async () => { await _s.Recording.AnalyzeAsync(_meeting.Id); ShowTab("resumen"); }, "Btn", Glyph.Refresh,
                "Usa el modelo local si está disponible; si no, reglas simples. No sale nada de este equipo.").Show(hasTranscript),
            Ui.Btn("Analizar con Claude", () => { if (new ShareMeetingDialog(_shell, _meeting, _shell).ShowDialog() == true) ShowTab("resumen"); }, "Btn", Glyph.Sparkle,
                "Prepara la transcripción y las capturas que elijas para una sesión separada de Claude Code con tu cuenta.").Show(hasTranscript)));
        if (analyses.Count == 0)
        {
            col.Add(Ui.Muted(hasTranscript ? "Todavía no hay resumen." : "El resumen se genera a partir de la transcripción.", 13));
            return col;
        }

        // ----- Tareas propuestas: se revisan antes de ir al tablero -----
        var proposals = _s.Meetings.Proposals(_meeting.Id);
        if (proposals.Count > 0)
        {
            var section = Ui.Col(8, Ui.H2("Tareas propuestas"), Ui.Muted("Nada se agrega al tablero sin tu revisión. El responsable y el plazo aparecen solo si se dijeron en la reunión.", 12));
            foreach (var p in proposals) section.Add(ProposalCard(p));
            col.Add(Ui.Card(section, 14, "Paper"));
        }

        foreach (var analysis in analyses.Take(4))
        {
            var block = Ui.Col(8, Ui.Row(8, Ui.H2(analysis.Origin == AnalysisOrigin.Claude ? "Análisis de Claude" : "Resumen local"),
                Ui.Chip($"{analysis.Origin}{(analysis.Model is null ? "" : " · " + analysis.Model)} · {analysis.Created:dd/MM HH:mm}")));
            if (analysis.Summary is { } summary)
            {
                if (summary.Overview.Length > 0) block.Add(Ui.Selectable(summary.Overview, 13.5));
                AddItems(block, "Acuerdos", summary.Agreements);
                AddItems(block, "Decisiones", summary.Decisions);
                AddItems(block, "Asuntos pendientes", summary.Pending);
                if (summary.Agreements.Count + summary.Decisions.Count + summary.Pending.Count == 0)
                    block.Add(Ui.Muted("No se detectaron acuerdos, decisiones ni pendientes explícitos.", 12.5));
            }
            else if (!string.IsNullOrEmpty(analysis.RawText)) block.Add(Ui.Selectable(analysis.RawText, 13.5));
            col.Add(block);
            if (analysis != analyses.Take(4).Last()) col.Add(Ui.Separator(4, 4));
        }
        return col;
    }

    private void AddItems(StackPanel block, string title, List<SummaryItem> items)
    {
        if (items.Count == 0) return;
        block.Add(Ui.Label(title).M(0, 6));
        foreach (var item in items)
        {
            var i = item;
            var minute = item.T is { } t
                ? Ui.Ghost(TimeFormat.Clock(t), () => Seek(i.T!.Value, play: true), Glyph.Play, item.Quote is null ? "Ir a ese momento" : "«" + SpanishText.Truncate(item.Quote, 300) + "»")
                : null;
            block.Add(Ui.Grid("auto,*,auto", "auto", Ui.Text("•", 13).VTop().M(2, 2, 8, 0), Ui.Selectable(item.Text, 13.5).M(0, 2).At(1), minute?.VTop().At(2)), 2);
        }
    }

    private UIElement ProposalCard(Proposal p)
    {
        var evidence = p.EvidenceText is null ? null : Ui.Muted("«" + SpanishText.Truncate(p.EvidenceText, 200) + "»", 12);
        var facts = Ui.Wrap(6,
            p.Owner is null ? Ui.Chip("Sin responsable dicho") : Ui.Chip("Responsable: " + p.Owner, "Ink", "Sunken", Glyph.Person),
            p.Due is null ? Ui.Chip("Sin plazo dicho") : Ui.Chip("Plazo: " + p.Due.Value.ToString("dd/MM/yyyy"), "Ink", "Sunken", Glyph.Calendar),
            p.EvidenceT is { } t ? Ui.Ghost("min " + TimeFormat.Clock(t), () => Seek(t, play: true), Glyph.Play, "Oír el momento que lo respalda") : null);

        UIElement actions;
        if (p.Status == ProposalStatus.Added)
            actions = Ui.Row(8, Ui.Chip("En el tablero", "Ok", "OkSoft", Glyph.Check), p.TaskId is { } taskId ? Ui.Ghost("Abrir la tarea", () => _shell.OpenTask(taskId)) : null);
        else if (p.Status == ProposalStatus.Rejected)
            actions = Ui.Row(8, Ui.Chip("Descartada"), Ui.Ghost("Recuperar", () => { p.Status = ProposalStatus.Proposed; _s.Meetings.SaveProposal(p); ShowTab("resumen"); }));
        else
            actions = Ui.Row(8,
                Ui.Btn("Revisar y agregar al tablero", () =>
                {
                    var draft = new TaskDraft
                    {
                        Title = p.Title, DueDate = p.Due, ParentTaskId = _meeting.TaskId, Client = _meeting.Client, Project = _meeting.Project, Incident = _meeting.Incident,
                        NextSteps = p.Owner is null ? null : "Responsable: " + p.Owner,
                    };
                    if (new TaskDraftDialog(_s, draft, _s.Tasks.All(), _shell, "Agregar al tablero").ShowDialog() != true) return;
                    p.TaskId = DictationParser.Apply(draft, _s.Tasks);
                    p.Title = draft.Title;
                    p.Status = ProposalStatus.Added;
                    _s.Meetings.SaveProposal(p);
                    _shell.Toast($"«{draft.Title}» se agregó al tablero.", "ok");
                    ShowTab("resumen");
                }, "BtnPrimary", Glyph.Add),
                Ui.Ghost("Descartar", () => { p.Status = ProposalStatus.Rejected; _s.Meetings.SaveProposal(p); ShowTab("resumen"); }));
        return Ui.Card(Ui.Col(6, Ui.Text(p.Title, 13.5, bold: true), facts, evidence, actions), 12);
    }

    // ---------- Espacio y borrado ----------

    private UIElement BuildStorage()
    {
        var m = _meeting;
        var usage = _s.Storage.Usage(m);
        var col = Ui.Col(12);
        UIElement Line(string label, string value) => Ui.Grid("200,*", "auto", Ui.Muted(label, 13), Ui.Text(value, 13).At(1));
        col.Add(Ui.Card(Ui.Col(6,
            Ui.Grid("*,auto", "auto", Ui.H2("Espacio usado: " + TimeFormat.Bytes(usage.Total)),
                m.Folder is { } folder && Directory.Exists(folder) ? Ui.Ghost("Abrir la carpeta", () => Ui.RevealInExplorer(folder), Glyph.Folder).At(1) : null),
            Line("Video", m.HasVideo ? TimeFormat.Bytes(usage.VideoBytes) : "borrado o no grabado"),
            Line("Audio", m.HasAudio ? TimeFormat.Bytes(usage.AudioBytes) : "borrado o no grabado"),
            Line("Capturas", $"{usage.CaptureCount} · {TimeFormat.Bytes(usage.CaptureBytes)}"),
            Line("Clips exportados", $"{usage.ClipCount} · {TimeFormat.Bytes(usage.ClipBytes)}"),
            Line("Transcripción y resumen", "en la base de Acta (ocupan muy poco)")), 14, "Paper"));

        var options = new DeleteOptions();
        var consequences = Ui.Muted("", 12.5);
        Button? delete = null;
        void Update()
        {
            var notes = new List<string>();
            if (options.Video && options.Audio) notes.Add("Sin video ni audio no se podrá reproducir, exportar clips, sacar capturas nuevas ni volver a transcribir.");
            else if (options.Video) notes.Add("Sin el video no se podrán sacar capturas nuevas ni clips de video; quedarán el audio, la transcripción y las capturas ya guardadas.");
            else if (options.Audio) notes.Add(m.HasVideo ? "El video conserva su propio sonido; se borra solo el archivo de audio aparte." : "Sin audio no se podrá reproducir ni volver a transcribir.");
            if (options.Transcript) notes.Add("Sin transcripción el chat ya no podrá citar esta reunión.");
            consequences.Text = string.Join(" ", notes);
            if (delete is not null) delete.IsEnabled = options.Video || options.Audio || options.Captures || options.Clips || options.Transcript || options.Summary;
        }
        var checks = Ui.Col(8,
            Ui.Check($"Video ({TimeFormat.Bytes(usage.VideoBytes)})", false, v => { options.Video = v; Update(); }).Show(m.HasVideo),
            Ui.Check($"Audio ({TimeFormat.Bytes(usage.AudioBytes)})", false, v => { options.Audio = v; Update(); }).Show(m.HasAudio),
            Ui.Check($"Capturas ({usage.CaptureCount})", false, v => { options.Captures = v; Update(); }).Show(usage.CaptureCount > 0),
            Ui.Check($"Clips exportados ({usage.ClipCount})", false, v => { options.Clips = v; Update(); }).Show(usage.ClipCount > 0),
            Ui.Check("Transcripción", false, v => { options.Transcript = v; Update(); }),
            Ui.Check("Resumen y tareas propuestas", false, v => { options.Summary = v; Update(); }));
        delete = Ui.AsyncBtn("Borrar lo marcado", async () =>
        {
            if (!Dialogs.Confirm(_shell, "Borrar archivos de la reunión", "Lo marcado se borrará del disco y no se puede recuperar. Lo que no marcaste se conserva y la ficha de la reunión seguirá disponible.", "Borrar", danger: true, detail: consequences.Text)) return;
            await ReleasePlayerAsync();
            var freed = _s.Storage.Delete(m.Id, options);
            _shell.Toast($"Se liberaron {TimeFormat.Bytes(freed)}. La ficha de la reunión sigue disponible.", "ok");
            _rebuild();
        }, "BtnDanger", Glyph.Delete);
        Update();
        col.Add(Ui.Col(8, Ui.H2("Liberar espacio"), Ui.Muted("Marca lo que quieres borrar; lo demás se conserva.", 12.5), checks, consequences, delete));

        col.Add(Ui.Separator(4, 4));
        col.Add(Ui.AsyncBtn("Eliminar la reunión completa", async () =>
        {
            if (!Dialogs.Confirm(_shell, "Eliminar la reunión", $"Se borrarán la ficha de «{m.Title}», su video, audio, capturas, clips, transcripción y resumen. No se puede deshacer.", "Eliminar todo", danger: true)) return;
            await ReleasePlayerAsync();
            _s.Storage.Delete(m.Id, new DeleteOptions { Video = true, Audio = true, Captures = true, Clips = true, Transcript = true, Summary = true });
            _s.Meetings.Delete(m.Id);
            _deleted();
        }, "BtnGhost", Glyph.Delete));
        return col;
    }

    private async Task ReleasePlayerAsync()
    {
        _timer.Stop();
        try { _player.Stop(); _player.Close(); _player.Source = null; } catch { }
        _opened = false;
        await Task.Delay(250); // Windows suelta el archivo un instante después
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        try { _player.Stop(); _player.Close(); _player.Source = null; } catch { }
    }
}

/// <summary>
/// «Analizar con Claude»: el usuario elige y revisa lo que se comparte; Acta lo copia a una carpeta
/// aparte y prepara la petición para una sesión separada de Claude Code con su propia cuenta.
/// </summary>
public sealed class ShareMeetingDialog : DialogWindow
{
    public ShareMeetingDialog(MainWindow shell, Meeting meeting, Window? owner) : base("Analizar con Claude", 780, owner)
    {
        var s = shell.Services;
        var captures = s.Meetings.Captures(meeting.Id).OrderBy(c => c.T).ToList();
        var selected = captures.Where(c => c.Status == CaptureStatus.Accepted).Select(c => c.Id).ToHashSet();
        var transcript = Ui.Check("Transcripción completa con marcas de tiempo", true);
        var summary = Ui.Check("Resumen local (para que Claude lo contraste)", false);
        var opus = Ui.Check("Usar Opus (más capaz; consume más de tu plan)", false);
        var stage = new ContentControl { Focusable = false };
        var flash = Ui.Muted("", 12);

        var captureWrap = new WrapPanel();
        foreach (var c in captures)
        {
            var capture = c;
            var check = Ui.Check("min " + TimeFormat.Clock(c.T), selected.Contains(c.Id), v => { if (v) selected.Add(capture.Id); else selected.Remove(capture.Id); });
            captureWrap.Children.Add(Ui.Col(4, Ui.Thumbnail(c.Path, 132), check).M(0, 0, 10, 10));
        }
        var captureScroll = Ui.Scroll(captureWrap);
        captureScroll.MaxHeight = 220;

        var choose = Ui.Col(10, Ui.H2("1. Elige qué compartir"),
            Ui.Notice("Nada sale de este equipo hasta que tú abras Claude Code. Acta no usa ninguna API de pago: la sesión corre con tu cuenta de Claude Code, separada de tus sesiones de trabajo.", "info"),
            transcript, summary,
            captures.Count == 0 ? Ui.Muted("Esta reunión no tiene capturas.", 12.5) : Ui.Col(6, Ui.Label($"Capturas ({captures.Count})"), captureScroll),
            opus);

        var answer = Ui.Input("", "Pega aquí el análisis de Claude…", multiline: true);
        answer.MinHeight = 110;
        answer.MaxHeight = 180;
        SharePackage? package = null;

        var prepare = Ui.Btn("Preparar para revisar", () =>
        {
            if (transcript.IsChecked != true && summary.IsChecked != true && selected.Count == 0) { flash.Text = "Elige al menos una cosa para compartir."; return; }
            try { package = s.Claude.PrepareMeetingShare(meeting.Id, transcript.IsChecked == true, summary.IsChecked == true, selected, opus.IsChecked == true); }
            catch (Exception ex) { Log.Error("Preparar análisis con Claude", ex); flash.Text = ex.Message; return; }
            var p = package;
            var files = Ui.Col(2);
            foreach (var f in p.Files)
            {
                var file = f;
                files.Add(BoardView.LinkRow(Glyph.Document, f.Name, $"{f.Description} · {TimeFormat.Bytes(f.Bytes)}", () => Ui.OpenExternal(file.Path)), 1);
            }
            var prompt = Ui.Input(p.Prompt, multiline: true);
            prompt.MinHeight = 90;
            prompt.MaxHeight = 150;
            prompt.FontSize = 12.5;
            stage.Content = Ui.Col(10, Ui.Separator(4, 4), Ui.H2("2. Revisa lo que se compartirá"),
                Ui.Grid("*,auto", "auto", Ui.Muted($"{p.Files.Count} archivos · {TimeFormat.Bytes(p.TotalBytes)} en una carpeta aparte. Ábrelos para revisarlos.", 12.5).VCenter(),
                    Ui.Ghost("Abrir la carpeta", () => Ui.RevealInExplorer(p.Folder), Glyph.Folder).At(1)),
                files,
                Ui.H2("3. Ábrelo en Claude Code y pega la petición").M(0, 6),
                prompt,
                Ui.Wrap(6,
                    Ui.Btn("Copiar petición", () => { if (Ui.CopyText(prompt.Text)) flash.Text = "Petición copiada."; }, "BtnPrimary", Glyph.Copy),
                    Ui.Btn($"Abrir terminal ({p.Command})", () =>
                    {
                        if (!ClaudeBridge.OpenTerminal(p.Command, p.Folder))
                            Dialogs.Info(this, "Claude Code no está instalado", $"No se encontró el comando «claude». Instálalo desde la página oficial o abre tú una terminal en la carpeta y ejecuta: {p.Command}", "https://code.claude.com/docs/es/setup");
                    }, "Btn", Glyph.Terminal)),
                Ui.H2("4. Pega el análisis para guardarlo en la reunión").M(0, 6),
                answer);
            flash.Text = "";
        }, "Btn", Glyph.Check);
        choose.Add(prepare);

        SetFooterLeft(flash);
        SetBody(Ui.Col(6, choose, stage));
        var save = Ui.Primary("Guardar análisis", () =>
        {
            if (package is null) { flash.Text = "Primero prepara lo que se va a compartir."; return; }
            if (answer.Text.Trim().Length < 3) { flash.Text = "Pega primero el análisis de Claude."; return; }
            s.Claude.SaveMeetingAnalysis(meeting.Id, answer.Text.Trim(), opus.IsChecked == true);
            shell.Toast("Análisis de Claude guardado en la reunión, aparte del resumen local.", "ok");
            DialogResult = true;
        });
        SetFooter(CancelButton("Cerrar"), save);
    }
}
