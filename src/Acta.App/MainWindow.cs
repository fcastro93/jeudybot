using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Acta.App.Views;
using Acta.Core;
using Acta.Core.Data;
using Acta.Core.Meetings;

namespace Acta.App;

/// <summary>Ventana principal: barra lateral, vista central, chat a la derecha y franja de grabación siempre visible.</summary>
public sealed class MainWindow : Window
{
    public ActaServices Services { get; }
    public ChatPanel Chat { get; }
    public MeetingsView MeetingsPanel => _meetings;

    private readonly BoardView _board;
    private readonly MeetingsView _meetings;
    private readonly SettingsView _settings;
    private readonly ContentControl _content = new() { Focusable = false };
    private readonly Dictionary<string, RadioButton> _nav = [];
    private readonly Border _banner = new() { Visibility = Visibility.Collapsed };
    private readonly Border _toast = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = Ui.Muted("", 11.5);
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private RecordingOverlay? _overlay;
    private (long MeetingId, PipelineProgress Progress)? _processing;
    private string _meetingsSignature = "";
    private DateTime _lastPoll = DateTime.MinValue;
    private string? _assistantStatus;
    private bool _closingConfirmed;
    public string CurrentView { get; private set; } = "";

    public MainWindow(ActaServices services)
    {
        Services = services;
        Title = "Acta";
        Width = 1360;
        Height = 860;
        MinWidth = 1080;
        MinHeight = 640;
        Background = Ui.B("Paper");
        FontFamily = Ui.Font("UiFont");
        UseLayoutRounding = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (SystemParameters.WorkArea.Width < 1400 || SystemParameters.WorkArea.Height < 900) WindowState = WindowState.Maximized;

        Chat = new ChatPanel(this);
        _board = new BoardView(this);
        _meetings = new MeetingsView(this);
        _settings = new SettingsView(this);

        // ----- Barra lateral -----
        var rail = new DockPanel { Background = Ui.B("Rail"), Width = 84 };
        var logo = new Image { Source = Ui.LoadImage(null), Width = 36, Height = 36, Margin = new Thickness(0, 16, 0, 14) };
        try { logo.Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Recursos/acta.ico")); } catch { }
        rail.Children.Add(logo.Docked(Dock.Top));
        var navStack = new StackPanel();
        navStack.Children.Add(NavItem("tablero", Glyph.Board, "Tablero"));
        navStack.Children.Add(NavItem("reuniones", Glyph.Video, "Reuniones"));
        var settingsItem = NavItem("configuracion", Glyph.Settings, "Ajustes");
        settingsItem.Margin = new Thickness(0, 0, 0, 10);
        rail.Children.Add(settingsItem.Docked(Dock.Bottom));
        rail.Children.Add(navStack);

        // ----- Centro -----
        var statusBar = new Border
        {
            Child = _status, Padding = new Thickness(20, 5, 20, 6), BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Background = Ui.B("Paper"),
        };
        _status.TextWrapping = TextWrapping.NoWrap;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        var center = new DockPanel();
        center.Children.Add(_banner.Docked(Dock.Top));
        center.Children.Add(statusBar.Docked(Dock.Bottom));
        var contentLayer = new Grid();
        contentLayer.Children.Add(_content);
        _toast.HorizontalAlignment = HorizontalAlignment.Center;
        _toast.VerticalAlignment = VerticalAlignment.Bottom;
        _toast.Margin = new Thickness(24, 0, 24, 18);
        contentLayer.Children.Add(_toast);
        center.Children.Add(contentLayer);

        var chatHost = new Border { Child = Chat, BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(1, 0, 0, 0), Background = Ui.B("Surface") };
        var root = Ui.Grid("auto,*,auto,430", "*", rail, center.At(1),
            new GridSplitter { Width = 5, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Stretch, Focusable = false }.At(2),
            chatHost.At(3));
        root.ColumnDefinitions[3].MinWidth = 340;
        root.ColumnDefinitions[3].MaxWidth = 640;
        root.ColumnDefinitions[1].MinWidth = 520;
        Content = root;

        // ----- Eventos de los servicios -----
        var rec = services.Recording;
        rec.StateChanged += () => Ui.OnUi(OnRecordingStateChanged);
        rec.Processing += (id, p) => Ui.OnUi(() => { _processing = (id, p); UpdateBanner(); });
        rec.Processed += (id, error) => Ui.OnUi(() =>
        {
            _processing = null;
            UpdateBanner();
            _meetings.Refresh();
            var title = services.Meetings.Get(id)?.Title;
            if (error is null) Toast($"«{title}» ya tiene transcripción, capturas y resumen.", "ok");
            else Toast($"«{title}»: {error}", "warn");
        });
        rec.StartFailed += (meeting, why) => Ui.OnUi(() =>
        {
            BringToFront();
            System.Media.SystemSounds.Exclamation.Play();
            _meetings.Refresh();
            Dialogs.Error(this, $"La grabación programada de «{meeting.Title}» no pudo empezar.\n\n{why}");
        });
        services.Scheduler.StartDue += meeting => Ui.OnUi(() => _ = StartRecordingAsync(meeting.Id, scheduled: true));
        services.Indexer.Indexed += _ => Ui.OnUi(() => { UpdateStatus(); _board.Refresh(); });
        services.Meetings.Changed += () => Ui.OnUi(() => { _meetings.Refresh(); _board.RefreshDetail(); });
        services.Tasks.Changed += () => Ui.OnUi(_board.Refresh);
        services.Settings.Changed += () => Ui.OnUi(UpdateStatus);

        _tick.Tick += (_, _) => OnTick();
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); _toast.Visibility = Visibility.Collapsed; };
        Loaded += async (_, _) => await StartAsync();
        Closing += OnClosing;
        PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            if (e.Key == Key.D1) { Navigate("tablero"); e.Handled = true; }
            else if (e.Key == Key.D2) { Navigate("reuniones"); e.Handled = true; }
            else if (e.Key == Key.D3) { Navigate("configuracion"); e.Handled = true; }
        };
        Navigate("tablero");
    }

    private RadioButton NavItem(string view, string glyph, string label)
    {
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = glyph, FontFamily = Ui.Font("IconFont"), FontSize = 20, HorizontalAlignment = HorizontalAlignment.Center });
        content.Children.Add(new TextBlock { Text = label, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0) });
        var item = new RadioButton { Style = Ui.S("NavItem"), Content = content, GroupName = "nav" };
        System.Windows.Automation.AutomationProperties.SetName(item, label);
        item.Checked += (_, _) => Navigate(view);
        _nav[view] = item;
        return item;
    }

    private async Task StartAsync()
    {
        _tick.Start();
        UpdateStatus();
        Services.Scheduler.Start();
        _ = RefreshAssistantStatusAsync();
        try
        {
            var folder = Services.Settings.Current.WorkFolder;
            if (!string.IsNullOrEmpty(folder)) await Services.Indexer.StartAsync(folder);
        }
        catch (Exception ex)
        {
            Log.Error("No se pudo indexar la carpeta de trabajo", ex);
            Toast("No se pudo leer la carpeta de trabajo: " + ex.Message, "error");
        }
        _board.Refresh();
        UpdateStatus();
    }

    // ---------- Navegación ----------

    public void Navigate(string view)
    {
        if (CurrentView == view) return;
        CurrentView = view;
        if (_nav.TryGetValue(view, out var item) && item.IsChecked != true) item.IsChecked = true;
        switch (view)
        {
            case "reuniones": _content.Content = _meetings; _meetings.Refresh(); break;
            case "configuracion": _content.Content = _settings; _settings.OnShown(); break;
            default: _content.Content = _board; _board.Refresh(); break;
        }
    }

    /// <summary>Vuelve a dibujar la ficha de la tarea abierta (el chat le cambió el estado).</summary>
    public void RefreshTaskDetail() => _board.RefreshDetail();

    public void OpenTask(long id)
    {
        Navigate("tablero");
        _board.OpenTask(id);
    }

    /// <summary>Abre la ficha de una reunión; con <paramref name="seekTo"/> salta a ese segundo de la grabación.</summary>
    public void OpenMeeting(long id, double? seekTo = null)
    {
        Navigate("reuniones");
        _meetings.OpenMeeting(id, seekTo);
    }

    public void OpenSettings(string? section = null)
    {
        Navigate("configuracion");
        if (section is not null) _settings.ShowSection(section);
    }

    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        Topmost = true;
        Topmost = false;
    }

    // ---------- Avisos ----------

    public void Toast(string message, string kind = "info")
    {
        var (bg, glyph) = kind switch
        {
            "ok" => ("#1B7438", Glyph.Ok),
            "warn" => ("#8A4B00", Glyph.Warning),
            "error" => ("#B42318", Glyph.Error),
            _ => ("#262C31", Glyph.Info),
        };
        var text = Ui.Text(message, 13, "OnAccent");
        text.MaxWidth = 560;
        var close = Ui.IconBtn(Glyph.Close, "Cerrar aviso", () => _toast.Visibility = Visibility.Collapsed);
        close.Foreground = Brushes.White;
        _toast.Child = Ui.Row(10, Ui.Icon(glyph, 15, "OnAccent").VTop().M(0, 2), text, close.VTop());
        _toast.Background = (Brush)new BrushConverter().ConvertFromString(bg)!;
        _toast.CornerRadius = new CornerRadius(8);
        _toast.Padding = new Thickness(14, 8, 6, 8);
        _toast.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.25 };
        _toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(kind is "error" or "warn" ? 12 : 6);
        _toastTimer.Start();
    }

    private async Task RefreshAssistantStatusAsync()
    {
        try
        {
            var running = await Services.Ollama.IsRunningAsync();
            var model = Services.Settings.Current.ChatModel;
            _assistantStatus = running && !string.IsNullOrEmpty(model) ? $"Asistente local: {model}"
                : running ? "Asistente local: Ollama sin modelo (respuestas con extractos)"
                : "Asistente local: sin Ollama (respuestas con extractos)";
        }
        catch { _assistantStatus = null; }
        UpdateStatus();
    }

    public void UpdateStatus()
    {
        var s = Services.Settings.Current;
        var parts = new List<string>();
        if (string.IsNullOrEmpty(s.WorkFolder)) parts.Add("Sin carpeta de trabajo");
        else
        {
            var count = 0;
            var sessions = 0;
            try { count = Services.Indexer.WorkFileCount(); sessions = Services.Indexer.SessionCount(); } catch { }
            parts.Add($"{s.WorkFolder} (solo lectura) · {count} archivos indexados" + (sessions == 0 ? "" : sessions == 1 ? " · 1 conversación de Claude" : $" · {sessions} conversaciones de Claude"));
        }
        if (_assistantStatus is not null) parts.Add(_assistantStatus);
        if (Services.Scheduler.Next() is { AutoStartAt: { } at } next)
            parts.Add($"Próxima grabación: {(at.Date == DateTime.Today ? "hoy" : at.ToString("dd/MM"))} {at:HH:mm} «{next.Title}»");
        _status.Text = string.Join("     ·     ", parts);
    }

    // ---------- Grabación ----------

    /// <summary>Inicia la grabación de una reunión. Si falta algo, lo explica y no graba.</summary>
    public async Task<bool> StartRecordingAsync(long meetingId, bool scheduled = false)
    {
        ReadinessReport report;
        try { report = await Services.Recording.StartAsync(meetingId, scheduled); }
        catch (Exception ex)
        {
            Log.Error("Inicio de grabación", ex);
            Dialogs.Error(this, "No se pudo iniciar la grabación: " + ex.Message);
            return false;
        }
        if (!report.Ready)
        {
            // Las programadas avisan por el evento StartFailed (queda anotado en la reunión).
            if (!scheduled) Dialogs.Error(this, "No se puede grabar todavía:\n\n• " + string.Join("\n• ", report.Missing));
            return false;
        }
        var meeting = Services.Meetings.Get(meetingId);
        if (scheduled) System.Media.SystemSounds.Asterisk.Play();
        Toast($"Grabando «{meeting?.Title}»: {report.VideoDescription}. Tu voz: {report.MicDescription}. Llamada: {report.CallDescription}." +
              (report.Notices.Count > 0 ? " " + string.Join(" ", report.Notices) : ""), report.Notices.Count > 0 ? "warn" : "info");
        _meetings.Refresh();
        return true;
    }

    public async Task StopRecordingAsync()
    {
        var meeting = Services.Recording.Current;
        if (meeting is null) return;
        _banner.IsEnabled = false;
        try
        {
            var result = await Services.Recording.StopAsync();
            if (result is null) Toast("La grabación no se pudo cerrar bien; revisa la ficha de la reunión.", "error");
            else if (!result.MicRecorded || !result.CallRecorded)
                Toast($"Grabación guardada, pero {(result.MicRecorded ? "" : "no se grabó tu micrófono")}{(!result.MicRecorded && !result.CallRecorded ? " ni " : "")}{(result.CallRecorded ? "" : "no se grabó el audio de la llamada")}.", "warn");
        }
        finally { _banner.IsEnabled = true; }
        _meetings.Refresh();
    }

    private void OnRecordingStateChanged()
    {
        var rec = Services.Recording;
        if (rec.IsRecording)
        {
            if (_overlay is null)
            {
                _overlay = new RecordingOverlay(this);
                _overlay.Show();
            }
        }
        else if (_overlay is not null)
        {
            _overlay.Close();
            _overlay = null;
        }
        UpdateBanner();
        _meetings.Refresh();
        UpdateStatus();
    }

    private TextBlock? _bannerClock;
    private ProgressBar? _micLevel, _callLevel;
    private string _bannerKey = "";

    private void UpdateBanner()
    {
        var rec = Services.Recording;
        if (rec.IsRecording && rec.Current is { } meeting)
        {
            var key = $"rec:{meeting.Id}:{rec.IsPaused}";
            if (_bannerKey != key)
            {
                _bannerKey = key;
                _bannerClock = Ui.Text("00:00", 15, "OnAccent", bold: true, wrap: false);
                _bannerClock.FontFamily = Ui.Font("MonoFont");
                _micLevel = LevelBar();
                _callLevel = LevelBar();
                var dot = new System.Windows.Shapes.Ellipse { Width = 11, Height = 11, Fill = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
                if (!rec.IsPaused)
                    dot.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, 0.25, TimeSpan.FromSeconds(0.8)) { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
                var title = Ui.Text((rec.IsPaused ? "En pausa: " : "Grabando: ") + meeting.Title, 13.5, "OnAccent", bold: true, wrap: false);
                var levels = Ui.Row(6, Ui.Icon(Glyph.Mic, 12, "OnAccent").Tip("Tu micrófono"), _micLevel, Ui.Icon(Glyph.Headphone, 12, "OnAccent").M(8, 0).Tip("Audio de la llamada"), _callLevel);
                var mark = BannerButton("Marcar momento", Glyph.Flag, () =>
                {
                    var t = rec.Mark();
                    if (t is not null) Toast($"Momento marcado en {TimeFormat.Clock(t.Value)}; se guardó la captura.", "ok");
                });
                var pause = rec.IsPaused ? BannerButton("Reanudar", Glyph.Play, rec.Resume) : BannerButton("Pausar", Glyph.Pause, rec.Pause);
                var stop = BannerButton("Detener", Glyph.Stop, () => _ = StopRecordingAsync());
                var open = BannerButton("Ver reunión", Glyph.Open, () => OpenMeeting(meeting.Id));
                _banner.Background = rec.IsPaused ? Ui.B("Warn") : Ui.B("Rec");
                _banner.Padding = new Thickness(20, 8, 14, 8);
                _banner.Child = Ui.Grid("auto,auto,*,auto,auto", "auto", dot, _bannerClock.M(10, 0, 14, 0).At(1), title.VCenter().At(2), levels.M(0, 0, 16, 0).At(3), Ui.Row(6, open, mark, pause, stop).At(4));
            }
            _banner.Visibility = Visibility.Visible;
            return;
        }
        if (_processing is { } p)
        {
            var title = Services.Meetings.Get(p.MeetingId)?.Title ?? "reunión";
            var bar = new ProgressBar { Width = 180, Minimum = 0, Maximum = 1, Value = p.Progress.Fraction ?? 0, IsIndeterminate = p.Progress.Fraction is null, VerticalAlignment = VerticalAlignment.Center };
            var pct = p.Progress.Fraction is { } f ? $" {f:P0}" : "…";
            _bannerKey = "proc";
            _banner.Background = Ui.B("AccentSoft");
            _banner.Padding = new Thickness(20, 8, 20, 8);
            _banner.Child = Ui.Row(12, Ui.Icon(Glyph.Clock, 14, "Accent"), Ui.Text($"Procesando «{title}»: {p.Progress.Stage.ToLowerInvariant()}{pct}", 13, wrap: false), bar,
                Ui.Muted("Puedes seguir usando la app.", 12).VCenter());
            _banner.Visibility = Visibility.Visible;
            return;
        }
        _bannerKey = "";
        _banner.Visibility = Visibility.Collapsed;
    }

    private static ProgressBar LevelBar() => new()
    {
        Width = 70, Height = 5, Minimum = 0, Maximum = 1, Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center,
    };

    private static Button BannerButton(string label, string glyph, Action onClick)
    {
        var b = Ui.Btn(label, onClick, "BtnGhost", glyph);
        b.Foreground = Brushes.White;
        return b;
    }

    /// <summary>Nivel de audio (0–1) en escala perceptual para las barras.</summary>
    public static double Meter(float peak) => peak <= 0.0005f ? 0 : Math.Clamp((20 * Math.Log10(peak) + 54) / 54, 0, 1);

    private void OnTick()
    {
        var rec = Services.Recording;
        if (rec.IsRecording && rec.Recorder is { } recorder)
        {
            if (_bannerClock is not null) _bannerClock.Text = TimeFormat.Clock(rec.Elapsed.TotalSeconds);
            var (mic, call) = recorder.TakeLevels();
            if (_micLevel is not null) _micLevel.Value = Meter(mic);
            if (_callLevel is not null) _callLevel.Value = Meter(call);
            _overlay?.Update(rec.Elapsed, rec.IsPaused, Meter(mic), Meter(call));
        }

        // Reuniones creadas o programadas desde fuera (acta-cli): se detectan consultando la base.
        if ((DateTime.Now - _lastPoll).TotalSeconds < 4) return;
        _lastPoll = DateTime.Now;
        try
        {
            var all = Services.Meetings.All();
            var signature = string.Join("|", all.Select(m => $"{m.Id}:{m.Status}:{m.ScheduledAt?.Ticks}:{m.AutoRecord}"));
            if (_meetingsSignature.Length > 0 && signature != _meetingsSignature)
            {
                var known = _meetingsSignature.Split('|').Select(x => x.Split(':')[0]).ToHashSet();
                var fresh = all.FirstOrDefault(m => m.Origin == "comando" && !known.Contains(m.Id.ToString()));
                if (fresh is not null)
                    Toast($"Se preparó la reunión «{fresh.Title}» desde el comando local" + (fresh.AutoStartAt is { } at ? $"; la grabación se intentará iniciar a las {at:HH:mm}." : "."), "info");
                _meetings.Refresh();
                UpdateStatus();
            }
            _meetingsSignature = signature;
        }
        catch (Exception ex) { Log.Warn("Sondeo de reuniones: " + ex.Message); }
    }

    // ---------- Cierre ----------

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closingConfirmed) return;
        if (Services.Recording.IsRecording)
        {
            e.Cancel = true;
            if (!Dialogs.Confirm(this, "Hay una grabación en curso", $"Se está grabando «{Services.Recording.Current?.Title}». ¿Detener la grabación, guardarla y cerrar Acta?",
                    "Detener y cerrar", "Seguir grabando", danger: true)) return;
            await StopRecordingAsync();
            _closingConfirmed = true;
            Close();
            return;
        }
        var pending = Services.Meetings.PendingAutoStart().Where(m => m.AutoStartAt > DateTime.Now.AddMinutes(-10)).ToList();
        if (pending.Count > 0)
        {
            var next = pending[0];
            if (!Dialogs.Confirm(this, "Hay grabaciones programadas",
                    $"«{next.Title}» debe empezar a grabarse a las {next.AutoStartAt:HH:mm}. Si cierras Acta, no se grabará. Puedes minimizar la ventana en su lugar.",
                    "Cerrar de todos modos", "No cerrar", danger: true))
            {
                e.Cancel = true;
                return;
            }
        }
        Chat.StopAudio();
    }
}
