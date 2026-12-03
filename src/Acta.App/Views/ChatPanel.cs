using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Acta.Core.Tasks;
using Acta.Core;
using Acta.Core.Assistant;
using Acta.Core.Data;
using Acta.Core.Indexing;
using Acta.Core.Meetings;
using Acta.Core.Voice;

namespace Acta.App.Views;

/// <summary>Graba una frase con el micrófono elegido y la transcribe con el modelo local.</summary>
public sealed class VoiceCapture(ActaServices services) : IDisposable
{
    private MicRecorder? _mic;
    public bool IsRecording => _mic?.IsRecording == true;
    public float Level() => _mic?.TakeLevel() ?? 0;
    public TimeSpan Duration => _mic?.Duration ?? TimeSpan.Zero;

    /// <summary>Devuelve el motivo por el que no se puede dictar, o null si todo está listo.</summary>
    public string? Problem() =>
        !services.Transcriber.IsReady ? "Falta el modelo de transcripción. Descárgalo en Ajustes › Diagnóstico para poder dictar."
        : Acta.Core.Capture.CaptureSources.Microphones().Count == 0 ? "Windows no tiene ningún micrófono activo."
        : null;

    public void Start()
    {
        _mic?.Dispose();
        _mic = new MicRecorder();
        _mic.Start(services.Settings.Current.MicDeviceId);
        _ = services.Transcriber.WarmUpAsync();      // el modelo se carga mientras se habla
    }

    public void Cancel()
    {
        _mic?.Dispose();
        _mic = null;
    }

    /// <summary>Nombres propios del tablero, para que el modelo los escriba bien.</summary>
    public string? VocabularyHint()
    {
        var tasks = services.Tasks.All();
        var names = tasks.SelectMany(t => new[] { t.Client, t.Project, t.Incident }).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().Take(20).ToList();
        // «Claude» va siempre: sin la pista, el dictado lo escribe «cloud» o «cloude».
        return "Trabajo con Claude Code" + (names.Count == 0 ? "." : " y con: " + string.Join(", ", names) + ".");
    }

    public async Task<string> StopAndTranscribeAsync()
    {
        var mic = _mic;
        _mic = null;
        if (mic is null) return "";
        var raw = services.Paths.NewTempFile(".wav");
        var wav16 = services.Paths.NewTempFile(".wav");
        try
        {
            var saved = mic.Stop(raw);
            mic.Dispose();
            if (saved is null) return "";
            await Task.Run(() => AudioConvert.ToWhisperWav(saved, wav16));
            var segments = await services.Transcriber.TranscribeWavAsync(wav16, null, VocabularyHint());
            return Regex.Replace(string.Join(" ", segments.Select(s => s.Text.Trim())), @"\s+", " ").Trim();
        }
        finally
        {
            try { File.Delete(raw); } catch { }
            try { File.Delete(wav16); } catch { }
        }
    }

    public void Dispose() => Cancel();
}

/// <summary>Chat local de texto y voz. Cada tarea tiene su hilo; el historial vive solo en la base de la app.</summary>
public sealed partial class ChatPanel : UserControl
{
    private readonly MainWindow _shell;
    private readonly ActaServices _s;
    private readonly StackPanel _messages = new() { Margin = new Thickness(14, 10, 14, 10) };
    private readonly ScrollViewer _scroll;
    private readonly TextBox _input;
    private readonly TextBlock _contextTitle = Ui.Text("Chat general", 14, bold: true, wrap: false);
    private readonly TextBlock _contextHint = Ui.Muted("Pregunta sobre toda la carpeta de trabajo", 11.5);
    private readonly Button _micButton;
    private readonly Button _sendButton;
    private readonly Border _voiceBar = new() { Visibility = Visibility.Collapsed };
    private readonly Border _speechBar = new() { Visibility = Visibility.Collapsed };
    private readonly ProgressBar _voiceLevel = new() { Width = 90, Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _voiceText = Ui.Text("Escuchando…", 12.5, wrap: false);
    private readonly DispatcherTimer _voiceTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly VoiceCapture _voice;
    private readonly Dictionary<long, ContentControl> _hosts = [];
    private readonly HashSet<long> _spoken = [];
    private readonly List<long> _order = [];
    private ChatThread _thread;
    private TaskItem? _task;
    private string _via = "texto";
    private bool _transcribing;

    public ChatPanel(MainWindow shell)
    {
        _shell = shell;
        _s = shell.Services;
        _voice = new VoiceCapture(_s);
        _thread = _s.Chat.ThreadFor(null);

        // ----- Encabezado -----
        Button speakToggle = null!;
        void PaintSpeak()
        {
            var on = _s.Settings.Current.SpeakAnswers;
            speakToggle.Foreground = Ui.B(on ? "Accent" : "Faint");
            speakToggle.ToolTip = on ? "Las respuestas se leen en voz alta. Pulsa para silenciarlas." : "Las respuestas no se leen en voz alta. Pulsa para activarlo.";
        }
        void ToggleSpeak()
        {
            _s.Settings.Update(x => x.SpeakAnswers = !x.SpeakAnswers);
            if (!_s.Settings.Current.SpeakAnswers) _s.Speech.Stop();
            PaintSpeak();
        }
        speakToggle = Ui.IconBtn(Glyph.Volume, "", ToggleSpeak);
        PaintSpeak();
        var clear = Ui.IconBtn(Glyph.Clear, "Vaciar este chat", () =>
        {
            if (!Dialogs.Confirm(Window.GetWindow(this), "Vaciar el chat", "Se borrará el historial de este chat. Las aclaraciones guardadas y los clips exportados se conservan.", "Vaciar", danger: true)) return;
            _s.Chat.ClearThread(_thread.Id);
            Reload();
        });
        var header = new Border
        {
            Padding = new Thickness(16, 12, 8, 10), BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(0, 0, 0, 1),
            Child = Ui.Grid("*,auto", "auto", Ui.Col(1, _contextTitle, _contextHint), Ui.Row(0, speakToggle, clear).At(1)),
        };

        // ----- Barra de voz del asistente (pausar el audio) -----
        _s.Speech.StateChanged += () => Ui.OnUi(UpdateSpeechBar);

        // ----- Entrada -----
        _input = Ui.Input("", "Escribe o dicta una pregunta, o pide un mensaje…", multiline: true);
        _input.MinHeight = 44;
        _input.MaxHeight = 150;
        _input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None) { e.Handled = true; Send(); }
        };
        _input.TextChanged += (_, _) => { if (_input.Text.Length == 0) _via = "texto"; };
        _micButton = Ui.Btn("", ToggleMic, "Btn", Glyph.Mic, "Dictar (se transcribe en este equipo y puedes corregirlo antes de enviar)");
        _micButton.Padding = new Thickness(10, 6, 10, 6);
        _sendButton = Ui.Btn("", Send, "BtnPrimary", Glyph.Send, "Enviar (Intro)");
        _sendButton.Padding = new Thickness(11, 6, 11, 6);
        _voiceBar.Child = Ui.Row(10, Ui.Icon(Glyph.Mic, 14, "Rec"), _voiceText, _voiceLevel,
            Ui.Ghost("Cancelar", CancelMic));
        _voiceBar.Padding = new Thickness(4, 0, 0, 6);
        _voiceTimer.Tick += (_, _) =>
        {
            _voiceLevel.Value = MainWindow.Meter(_voice.Level());
            if (_voice.IsRecording) _voiceText.Text = $"Escuchando… {TimeFormat.Clock(_voice.Duration.TotalSeconds)}";
        };
        var inputRow = Ui.Grid("*,auto,auto", "auto", _input, _micButton.VTop().M(8, 0).At(1), _sendButton.VTop().M(6, 0).At(2));
        var footer = new Border
        {
            Padding = new Thickness(14, 10, 14, 12), BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(0, 1, 0, 0),
            Child = Ui.Col(0, _speechBar, _voiceBar, inputRow, Ui.Muted("Intro envía · Mayús+Intro salta de línea · Todo se procesa en este equipo", 11).M(2, 6)),
        };

        _scroll = new ScrollViewer { Content = _messages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        var dock = new DockPanel();
        dock.Children.Add(header.Docked(Dock.Top));
        dock.Children.Add(footer.Docked(Dock.Bottom));
        dock.Children.Add(_scroll);
        Content = dock;

        _s.Assistant.MessageChanged += m => Ui.OnUi(() => OnMessageChanged(m));
        Reload();
    }

    // ---------- Contexto ----------

    /// <summary>Cambia el chat al hilo de una tarea (o al general con null).</summary>
    public void SetTask(TaskItem? task)
    {
        if (_task?.Id == task?.Id && _thread.TaskId == task?.Id) { _task = task; UpdateHeader(); return; }
        _task = task;
        _thread = _s.Chat.ThreadFor(task?.Id);
        Reload();
    }

    private void UpdateHeader()
    {
        _contextTitle.Text = _task is null ? "Chat general" : _task.Title;
        _contextHint.Text = _task is null ? "Pregunta sobre toda la carpeta de trabajo" : "Busca primero en su bitácora, documentos y reuniones";
    }

    public void Reload()
    {
        UpdateHeader();
        _messages.Children.Clear();
        _hosts.Clear();
        _order.Clear();
        var list = _s.Chat.Messages(_thread.Id);
        if (list.Count == 0) _messages.Children.Add(EmptyState());
        ChatMessage? previous = null;
        foreach (var m in list)
        {
            AddHost(m, previous);
            previous = m;
        }
        foreach (var m in list) _spoken.Add(m.Id); // lo que ya estaba no se vuelve a leer en voz alta
        ScrollToEnd();
    }

    private UIElement EmptyState()
    {
        string[] examples = _task is null
            ? ["¿Qué cambió en el punto A?", "¿Qué se dijo sobre el banco?", "Crea una tarea para revisar el informe del cliente Ana el viernes"]
            : ["¿Qué cambió en el punto A?", "¿Por qué se hizo así?", "Prepárame un mensaje para mi jefe sobre A, B y C"];
        var col = Ui.Col(8, Ui.Icon(Glyph.Chat, 22, "Faint").Left(), Ui.Text("Pregunta por el trabajo hecho, pide extractos de una reunión o un mensaje con evidencia.", 13, "Muted"));
        foreach (var example in examples)
        {
            var e = example;
            col.Add(Ui.Ghost("«" + e + "»", () => { _input.Text = e; _input.Focus(); _input.CaretIndex = e.Length; }), 2);
        }
        col.Tag = "vacio";
        return col.M(4, 24, 4, 0);
    }

    private void AddHost(ChatMessage m, ChatMessage? previous)
    {
        if (_messages.Children.Count == 1 && _messages.Children[0] is FrameworkElement { Tag: "vacio" }) _messages.Children.Clear();
        _order.Add(m.Id);
        var host = new ContentControl { Focusable = false, Margin = new Thickness(0, 6, 0, 6), Content = Render(m, previous) };
        _hosts[m.Id] = host;
        _messages.Children.Add(host);
    }

    private void OnMessageChanged(ChatMessage m)
    {
        if (m.ThreadId != _thread.Id) return;
        var atEnd = _scroll.VerticalOffset >= _scroll.ScrollableHeight - 40;
        if (_hosts.TryGetValue(m.Id, out var host)) host.Content = Render(m, null);
        else AddHost(m, null);
        if (atEnd) ScrollToEnd();

        if (m is { Kind: MessageKind.Action, State: MessageState.Ready }) _shell.RefreshTaskDetail();
        if (m is { Role: "asistente", Kind: MessageKind.Answer or MessageKind.Action, State: MessageState.Ready } && _spoken.Add(m.Id) && _s.Settings.Current.SpeakAnswers && _s.Speech.IsReady)
            _ = SpeakAsync(m.Text);
    }

    private void ScrollToEnd() => Dispatcher.BeginInvoke(_scroll.ScrollToEnd, DispatcherPriority.Background);

    // ---------- Envío ----------

    [GeneratedRegex(@"^(por favor,? )?((crea|crear|creame|anade|anademe|agrega|agregame|apunta|anota|registra)\b.{0,25}\b(tarea|subtarea|pendiente)\b|recuerdame\b|(marca|pon|cambia|actualiza|mueve|pasa)\b.{0,30}\btarea\b)")]
    private static partial Regex TaskCommandRegex();

    public static bool LooksLikeTaskCommand(string text) => TaskCommandRegex().IsMatch(SpanishText.Normalize(text.Trim()));

    private void Send()
    {
        var text = _input.Text.Trim();
        if (text.Length == 0 || _transcribing) return;
        var via = _via;
        _input.Clear();
        _via = "texto";

        // Un simple cambio de estado («márcala como hecha», «el control 10.3.3 ya está terminado») lo aplica el chat y se puede deshacer.
        if (LooksLikeTaskCommand(text) && !TaskStatusCommand.IsStatusOnly(text, DateOnly.FromDateTime(DateTime.Today)))
        {
            // Dictado de tareas: se muestra lo entendido para revisarlo antes de guardar.
            var user = _s.Chat.Add(new ChatMessage { ThreadId = _thread.Id, Role = "usuario", Text = text, Via = via });
            OnMessageChanged(user);
            _ = RunTaskCommandAsync(text, user);
            return;
        }
        _s.Assistant.Send(_thread.Id, text, via);
        ScrollToEnd();
    }

    private async Task RunTaskCommandAsync(string text, ChatMessage user)
    {
        var outcome = await TaskDictation.RunAsync(_shell, text, _task);
        var note = _s.Chat.Add(new ChatMessage { ThreadId = _thread.Id, Role = "asistente", Kind = MessageKind.Notice, ReplyTo = user.Id, Text = outcome });
        OnMessageChanged(note);
    }

    /// <summary>Envía un texto como si lo hubiera escrito el usuario (botones de otras vistas).</summary>
    public void Ask(string text)
    {
        _input.Text = text;
        Send();
    }

    // ---------- Voz: entrada ----------

    private async void ToggleMic()
    {
        if (_transcribing) return;
        if (!_voice.IsRecording)
        {
            if (_voice.Problem() is { } problem)
            {
                _shell.Toast(problem, "warn");
                return;
            }
            try
            {
                _s.Speech.Stop();
                _voice.Start();
            }
            catch (Exception ex)
            {
                Log.Error("Micrófono", ex);
                _shell.Toast("No se pudo abrir el micrófono: " + ex.Message, "error");
                return;
            }
            _voiceText.Text = "Escuchando…";
            _voiceBar.Visibility = Visibility.Visible;
            _voiceTimer.Start();
            SetMicGlyph(Glyph.Stop, "Detener y transcribir");
            return;
        }

        _voiceTimer.Stop();
        _transcribing = true;
        _voiceText.Text = "Transcribiendo en este equipo…";
        _voiceLevel.IsIndeterminate = true;
        _micButton.IsEnabled = false;
        try
        {
            var text = await _voice.StopAndTranscribeAsync();
            if (text.Length == 0) _shell.Toast("No se entendió nada en el audio. Revisa el micrófono en Ajustes › Dispositivos.", "warn");
            else
            {
                // El texto queda en el cuadro para corregirlo antes de enviar.
                _input.Text = (_input.Text.Trim() + " " + text).Trim();
                _input.CaretIndex = _input.Text.Length;
                _via = "voz";
                _input.Focus();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Transcripción del dictado", ex);
            _shell.Toast("No se pudo transcribir: " + ex.Message, "error");
        }
        finally
        {
            _transcribing = false;
            _voiceLevel.IsIndeterminate = false;
            _micButton.IsEnabled = true;
            _voiceBar.Visibility = Visibility.Collapsed;
            SetMicGlyph(Glyph.Mic, "Dictar (se transcribe en este equipo y puedes corregirlo antes de enviar)");
        }
    }

    private void CancelMic()
    {
        if (_transcribing) return;
        _voiceTimer.Stop();
        _voice.Cancel();
        _voiceBar.Visibility = Visibility.Collapsed;
        SetMicGlyph(Glyph.Mic, "Dictar (se transcribe en este equipo y puedes corregirlo antes de enviar)");
    }

    private void SetMicGlyph(string glyph, string tip)
    {
        _micButton.Content = new TextBlock { Text = glyph, FontFamily = Ui.Font("IconFont"), FontSize = 13, Foreground = Ui.B(glyph == Glyph.Stop ? "Rec" : "Ink") };
        _micButton.ToolTip = tip;
    }

    // ---------- Voz: salida ----------

    private async Task SpeakAsync(string text)
    {
        try { await _s.Speech.SpeakAsync(text); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn("No se pudo leer en voz alta: " + ex.Message); }
    }

    public void StopAudio()
    {
        try { _s.Speech.Stop(); } catch { }
        _voice.Cancel();
    }

    private void UpdateSpeechBar()
    {
        var state = _s.Speech.State;
        if (state == SpeechState.Idle) { _speechBar.Visibility = Visibility.Collapsed; return; }
        var paused = state == SpeechState.Paused;
        _speechBar.Child = Ui.Row(6, Ui.Icon(Glyph.Volume, 13, "Accent"), Ui.Text(paused ? "Lectura en pausa" : "Leyendo la respuesta…", 12.5, wrap: false).VCenter(),
            paused ? Ui.Ghost("Continuar", _s.Speech.Resume, Glyph.Play) : Ui.Ghost("Pausar", _s.Speech.Pause, Glyph.Pause),
            Ui.Ghost("Detener", _s.Speech.Stop, Glyph.Stop));
        _speechBar.Padding = new Thickness(4, 0, 0, 6);
        _speechBar.Visibility = Visibility.Visible;
    }

    // ---------- Dibujo de mensajes ----------

    private FrameworkElement Render(ChatMessage m, ChatMessage? previous)
    {
        if (m.Role == "usuario")
        {
            var bubble = new Border
            {
                Background = Ui.B("UserBubble"), CornerRadius = new CornerRadius(12, 12, 3, 12), Padding = new Thickness(12, 8, 12, 9), HorizontalAlignment = HorizontalAlignment.Right,
                MaxWidth = 340, Child = Ui.Selectable(m.Text),
            };
            return m.Via == "voz" ? Ui.Col(2, bubble, Ui.Row(4, Ui.Icon(Glyph.Mic, 10, "Faint"), Ui.Muted("dictado", 10.5)).Right()) : bubble;
        }

        var body = new StackPanel();
        // Los trabajos corren en segundo plano y pueden terminar en otro orden: cada resultado dice a qué pedido responde.
        var position = _order.IndexOf(m.Id);
        var adjacent = position > 0 && _order[position - 1] == m.ReplyTo;
        if (!adjacent && m.ReplyTo is { } replyTo && m.Kind != MessageKind.Notice && _s.Chat.Get(replyTo) is { } request)
            body.Add(Ui.Muted("↳ " + SpanishText.Truncate(request.Text, 70), 11));

        if (m.State == MessageState.Working && m.Kind != MessageKind.Clip)
        {
            var what = m.Kind switch { MessageKind.Draft => "Preparando el borrador", MessageKind.Excerpts => "Buscando en las reuniones", MessageKind.Action => "Actualizando el tablero", _ => "Buscando en la bitácora, documentos y reuniones" };
            body.Add(Ui.Row(10, new ProgressBar { IsIndeterminate = true, Width = 60 }.VCenter(), Ui.Muted(what + "… Puedes seguir escribiendo.", 12.5)), 4);
            return body;
        }
        if (m.State == MessageState.Error) { body.Add(Ui.Notice(m.Text, "error"), 4); return body; }

        switch (m.Kind)
        {
            case MessageKind.Answer: RenderAnswer(body, m); break;
            case MessageKind.Draft: RenderDraft(body, m); break;
            case MessageKind.Excerpts: RenderExcerpts(body, m); break;
            case MessageKind.Clip: RenderClip(body, m); break;
            case MessageKind.Action: RenderAction(body, m); break;
            default: body.Add(Ui.Notice(m.Text, m.Text.StartsWith("No ") ? "warn" : "info"), 4); break;
        }
        return body;
    }

    /// <summary>Un cambio de estado hecho desde el chat: se puede deshacer, o elegir la tarea si quedó en duda.</summary>
    private void RenderAction(StackPanel body, ChatMessage m)
    {
        var data = m.Data<TaskActionData>() ?? new TaskActionData();
        body.Add(Ui.Selectable(m.Text, 13.5));
        if (data.Choices.Count > 0)
        {
            var choices = Ui.Col(4);
            foreach (var choice in data.Choices)
            {
                var id = choice.TaskId;
                var button = Ui.Btn(SpanishText.Truncate(choice.Title, 60), () => _s.Assistant.ChooseTask(m.Id, id), "Btn", null, $"{choice.Title} (ahora: {choice.Current})");
                button.HorizontalAlignment = HorizontalAlignment.Left;
                choices.Add(button);
            }
            body.Add(choices, 8);
        }
        if (data.Changes.Count > 0)
        {
            var first = data.Changes[0].TaskId;
            body.Add(Ui.Row(6,
                data.Undone ? null : Ui.Btn("Deshacer", () => _s.Assistant.UndoTaskAction(m.Id), "Btn", null, "Devuelve la tarea al estado que tenía"),
                data.Changes.Count == 1 ? Ui.Btn("Abrir la tarea", () => _shell.OpenTask(first), "BtnGhost") : null), 8);
        }
    }

    private void RenderAnswer(StackPanel body, ChatMessage m)
    {
        var data = m.Data<AnswerData>() ?? new AnswerData();
        body.Add(Ui.Selectable(m.Text, 13.5));
        if (data.Missing is not null)
        {
            var notice = Ui.Col(6, Ui.Text(data.Missing, 12.5), data.Verified is null ? null : Ui.Muted(data.Verified, 12));
            if (data.OfferClaude)
                notice.Add(Ui.Btn("Consultar a Claude", () => OpenClaudeConsult(m, data), "Btn", Glyph.Sparkle,
                    "Prepara una pregunta puntual para Claude Code. Tú la copias y pegas la respuesta aquí."), 4);
            body.Add(new Border { Child = Ui.Grid("auto,*", "auto", Ui.Icon(Glyph.Warning, 14, "Warn").VTop().M(0, 2, 8, 0), notice.At(1)), Background = Ui.B("WarnSoft"), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8) }, 8);
        }
        if (data.Sources.Count > 0)
        {
            var sources = Ui.Col(3, Ui.Label("Fuentes"));
            foreach (var source in data.Sources) sources.Add(SourceRow(source), 3);
            body.Add(sources, 10);
        }
        var actions = Ui.Row(0,
            Ui.IconBtn(Glyph.Copy, "Copiar la respuesta", () => { if (Ui.CopyText(m.Text)) _shell.Toast("Respuesta copiada.", "ok"); }),
            _s.Speech.IsReady ? Ui.IconBtn(Glyph.Volume, "Leer en voz alta", () => _ = SpeakAsync(m.Text)) : null,
            Ui.Muted(data.UsedModel ? "Redactado con el modelo local" : "Extractos tal como están en las fuentes", 11).VCenter().M(6, 0));
        body.Add(actions, 4);
    }

    private FrameworkElement SourceRow(SourceRef source)
    {
        var glyph = source.MeetingId is not null ? Glyph.Video : source.SourceType == ChunkSource.Clarification ? Glyph.Sparkle : Glyph.Document;
        var number = new Border
        {
            Child = Ui.Text(source.N.ToString(), 10.5, "Accent", bold: true), Background = Ui.B("AccentSoft"), CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 0, 5, 1),
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 6, 0),
        };
        var label = Ui.Text(source.Citation, 12, "Ink");
        var kind = source.Class switch { ChunkClass.Requested => "lo que se pidió", ChunkClass.Done => "lo que se hizo", ChunkClass.Reason => "la razón documentada", _ => source.Kind };
        var row = Ui.Grid("auto,auto,*", "auto", number, Ui.Icon(glyph, 12, "Muted").VTop().M(0, 3, 6, 0).At(1), Ui.Col(0, label, Ui.Muted(kind, 11)).At(2));
        var button = new Button { Style = Ui.S("BtnGhost"), Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(4, 3, 4, 3), Foreground = Ui.B("Ink") };
        button.ToolTip = SpanishText.Truncate(source.Excerpt, 400) + "\n\nPulsa para abrir la fuente.";
        button.Click += (_, _) => OpenSource(source);
        return button;
    }

    private void OpenSource(SourceRef source)
    {
        if (source.MeetingId is { } meetingId) { _shell.OpenMeeting(meetingId, source.T); return; }
        // Una conversación con Claude Code no es un documento que abrir: se muestra la respuesta completa.
        if (source.FilePath is not null && ClaudeSessions.IsSessionPath(source.FilePath))
        {
            var locator = source.Citation.Contains(", ") ? source.Citation[(source.Citation.LastIndexOf(", ", StringComparison.Ordinal) + 2)..] : "";
            var passage = _s.Indexer.SessionPassage(source.SourceId, locator);
            var whole = passage.Length > 0 ? passage : source.Excerpt;
            new TextDialog("Conversación con Claude Code", source.Citation, whole, Window.GetWindow(this),
                _s.Speech.IsReady ? () => _ = SpeakAsync(AssistantService.PlainText(whole)) : null).ShowDialog();
            return;
        }
        if (source.FilePath is not null && _s.Indexer.FullPath(source.FilePath) is { } full && File.Exists(full)) { Ui.OpenExternal(full); return; }
        if (source.SourceType == ChunkSource.Clarification && _s.Clarifications.Get(source.SourceId) is { } c)
            Dialogs.Info(Window.GetWindow(this), "Aclaración guardada", c.Question, $"{c.Answer}\n\nGuardada el {c.Created:dd/MM/yyyy HH:mm}. Procedencia: {c.Provenance}.");
    }

    private void OpenClaudeConsult(ChatMessage m, AnswerData data)
    {
        var question = data.Question.Length > 0 ? data.Question : m.ReplyTo is { } id ? _s.Chat.Get(id)?.Text ?? "" : "";
        var dialog = new ClaudeConsultDialog(_s, _task, question, data, Window.GetWindow(this));
        if (dialog.ShowDialog() != true || dialog.Saved is null) return;
        var note = _s.Chat.Add(new ChatMessage
        {
            ThreadId = _thread.Id, Role = "asistente", Kind = MessageKind.Notice, ReplyTo = m.ReplyTo,
            Text = $"Aclaración guardada ({dialog.Saved.Provenance}). Se usará como fuente la próxima vez que preguntes por esto.",
        });
        OnMessageChanged(note);
    }

    // ----- Borradores -----

    private void SaveData<T>(ChatMessage m, T data, string? text = null)
    {
        m.DataJson = JsonSerializer.Serialize(data, JsonDefaults.Options);
        if (text is not null) m.Text = text;
        _s.Chat.Update(m);
    }

    private void RenderDraft(StackPanel body, ChatMessage m)
    {
        var data = m.Data<DraftData>();
        if (data is null) { body.Add(Ui.Selectable(m.Text)); return; }
        var editor = Ui.Input(data.Body, multiline: true);
        editor.MinHeight = 120;
        editor.MaxHeight = 320;
        editor.LostFocus += (_, _) => { if (editor.Text != data.Body) { data.Body = editor.Text; SaveData(m, data); } };

        var card = Ui.Col(8,
            Ui.Row(6, Ui.Icon(Glyph.Edit, 13, "Accent"), Ui.Text("Borrador" + (data.Recipient is null ? "" : " para " + data.Recipient), 13, bold: true)),
            editor,
            Ui.Wrap(6,
                Ui.Btn("Copiar solo el mensaje", () => { if (Ui.CopyText(editor.Text)) _shell.Toast("Mensaje copiado. Las referencias no se copian.", "ok"); }, "BtnPrimary", Glyph.Copy),
                Ui.Btn("Ver con referencias al lado", () => new DraftDialog(_shell, m, data, Window.GetWindow(this)).ShowDialog(), "Btn", Glyph.Open)));
        if (data.Quote is { } quote) card.Add(ExcerptCard(quote, compact: true), 2);
        if (data.Captures.Count > 0) card.Add(CaptureStrip(data, m, () => editor.Text = data.Body), 2);
        if (data.References.Count > 0)
        {
            var refs = Ui.Col(3, Ui.Label("Referencias (no se copian con el mensaje)"));
            foreach (var r in data.References) refs.Add(SourceRow(r), 3);
            card.Add(refs, 6);
        }
        foreach (var note in data.Notes) card.Add(Ui.Notice(note, "warn"), 2);
        card.Add(Ui.Muted("Tú lo envías: Acta no manda mensajes. Puedes pedir cambios, por ejemplo «hazlo más corto y usa la segunda captura».", 11.5), 2);
        body.Add(Ui.Card(card, 12), 4);
    }

    /// <summary>Capturas candidatas del borrador; la elegida se resalta y se puede copiar como imagen.</summary>
    internal FrameworkElement CaptureStrip(DraftData data, ChatMessage m, Action onChanged, double width = 108)
    {
        var strip = new WrapPanel();
        void Build()
        {
            strip.Children.Clear();
            for (var i = 0; i < data.Captures.Count; i++)
            {
                var index = i;
                var capture = data.Captures[i];
                var thumb = Ui.Thumbnail(capture.Path, width, () =>
                {
                    if (data.SelectedCapture == index) return;
                    // El texto menciona el minuto de la captura: se actualiza al elegir otra.
                    var old = data.Capture;
                    data.SelectedCapture = index;
                    if (old is not null) data.Body = data.Body.Replace($"minuto {TimeFormat.Clock(old.T)}", $"minuto {TimeFormat.Clock(capture.T)}");
                    SaveData(m, data);
                    onChanged();
                    Build();
                });
                var selected = data.SelectedCapture == index;
                thumb.BorderBrush = Ui.B(selected ? "Accent" : "Line");
                thumb.BorderThickness = new Thickness(selected ? 2 : 1);
                thumb.ToolTip = $"{Ordinal(index)} captura · min {TimeFormat.Clock(capture.T)}" + (capture.Note is null ? "" : "\n" + capture.Note) + (selected ? "\n(elegida)" : "\nPulsa para usar esta");
                strip.Children.Add(Ui.Col(2, thumb, Ui.Muted($"{index + 1}ª · min {TimeFormat.Clock(capture.T)}", 10.5)).M(0, 0, 6, 4));
            }
        }
        Build();
        var buttons = Ui.Wrap(4,
            Ui.Ghost("Copiar imagen", () =>
            {
                if (data.Capture is { } c && Ui.CopyImage(c.Path)) _shell.Toast("Imagen copiada.", "ok");
                else _shell.Toast("No se pudo copiar la imagen (¿se borró la captura?).", "warn");
            }, Glyph.Copy),
            Ui.Ghost("Abrir el momento", () => { if (data.Capture is { } c) _shell.OpenMeeting(c.MeetingId, c.T); }, Glyph.Play));
        return Ui.Col(4, Ui.Label("Capturas"), strip, buttons);
    }

    private static string Ordinal(int index) => index switch { 0 => "Primera", 1 => "Segunda", 2 => "Tercera", 3 => "Cuarta", _ => $"{index + 1}ª" };

    // ----- Extractos y capturas -----

    internal FrameworkElement ExcerptCard(ExcerptRef e, bool compact = false)
    {
        var quote = Ui.Selectable("«" + e.Text + "»", 13);
        var where = Ui.Muted($"{e.MeetingTitle}{(e.MeetingDate is { } d ? $" · {d:dd/MM/yyyy}" : "")} · min {TimeFormat.Clock(e.T)}", 11.5);
        var actions = Ui.Wrap(2,
            Ui.Ghost("Copiar cita", () => { if (Ui.CopyText(e.Quote)) _shell.Toast("Cita copiada con su minuto.", "ok"); }, Glyph.Copy),
            Ui.Ghost("Abrir el momento", () => _shell.OpenMeeting(e.MeetingId, e.T), Glyph.Play),
            compact ? null : Ui.Ghost("Clip", () => Ask($"Dame el clip de cuando se dijo «{SpanishText.Truncate(e.Text, 80)}»"), Glyph.Cut, "Proponer un clip de este momento"));
        var content = Ui.Col(4, quote, where, actions);
        return new Border { Child = content, BorderBrush = Ui.B("Accent"), BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(10, 2, 0, 0), Margin = new Thickness(0, 2, 0, 2) };
    }

    private void RenderExcerpts(StackPanel body, ChatMessage m)
    {
        var data = m.Data<ExcerptsData>() ?? new ExcerptsData();
        if (m.Text.Length > 0) body.Add(Ui.Text(m.Text, 13.5));
        foreach (var e in data.Excerpts) body.Add(ExcerptCard(e), 8);
        if (data.Captures.Count > 0)
        {
            var strip = new WrapPanel();
            foreach (var c in data.Captures)
            {
                var capture = c;
                var thumb = Ui.Thumbnail(c.Path, 172, () => _shell.OpenMeeting(capture.MeetingId, capture.T));
                thumb.ToolTip = (c.Note ?? "Captura") + "\nPulsa para abrir ese momento de la reunión.";
                strip.Children.Add(Ui.Col(2, thumb,
                    Ui.Muted($"{c.MeetingTitle} · min {TimeFormat.Clock(c.T)}", 10.5).MaxW(172),
                    Ui.Row(0, Ui.Ghost("Copiar imagen", () => { if (Ui.CopyImage(capture.Path)) _shell.Toast("Imagen copiada.", "ok"); }, Glyph.Copy),
                        Ui.IconBtn(Glyph.Folder, "Mostrar el archivo", () => Ui.RevealInExplorer(capture.Path)))).M(0, 0, 8, 6));
            }
            body.Add(strip, 8);
        }
    }

    // ----- Clips -----

    private void RenderClip(StackPanel body, ChatMessage m)
    {
        var data = m.Data<ClipData>();
        if (data is null) { body.Add(Ui.Notice(m.Text, "warn"), 4); return; }
        var card = Ui.Col(8, Ui.Row(6, Ui.Icon(Glyph.Cut, 13, "Accent"), Ui.Text("Clip de «" + data.MeetingTitle + "»", 13, bold: true)));
        if (data.Text.Length > 0) card.Add(Ui.Muted("«" + SpanishText.Truncate(data.Text, 220) + "»", 12));
        if (data.Problem is not null) card.Add(Ui.Notice(data.Problem, "warn"));

        var start = data.Start;
        var end = data.End;
        var meeting = _s.Meetings.Get(data.MeetingId);
        var max = meeting?.Duration ?? data.Duration;
        var startBox = Ui.Input(TimeFormat.Clock(start)).W(64);
        var endBox = Ui.Input(TimeFormat.Clock(end)).W(64);
        var length = Ui.Muted("", 12).VCenter();
        void Paint()
        {
            startBox.Text = TimeFormat.Clock(start);
            endBox.Text = TimeFormat.Clock(end);
            length.Text = $"Duración: {TimeFormat.Clock(Math.Max(0, end - start))}";
        }
        void Nudge(bool isStart, double delta)
        {
            if (isStart) start = Math.Clamp(start + delta, 0, Math.Max(0, end - 1));
            else end = Math.Clamp(end + delta, start + 1, max > 0 ? max : end + delta);
            Paint();
        }
        void Parse()
        {
            if (ParseClock(startBox.Text) is { } s) start = Math.Clamp(s, 0, Math.Max(0, end - 1));
            if (ParseClock(endBox.Text) is { } e) end = Math.Max(start + 1, max > 0 ? Math.Min(e, max) : e);
            Paint();
        }
        startBox.LostFocus += (_, _) => Parse();
        endBox.LostFocus += (_, _) => Parse();
        Paint();

        var working = m.State == MessageState.Working;
        var adjust = Ui.Grid("auto,auto,auto,auto", "auto,auto",
            Ui.Muted("Inicio", 12).VCenter().M(0, 0, 8, 0), Ui.IconBtn("", "2 segundos antes", () => Nudge(true, -2)).At(1), startBox.At(2), Ui.IconBtn("", "2 segundos después", () => Nudge(true, 2)).At(3),
            Ui.Muted("Fin", 12).VCenter().M(0, 6, 8, 0).At(0, 1), Ui.IconBtn("", "2 segundos antes", () => Nudge(false, -2)).M(0, 6).At(1, 1), endBox.M(0, 6).At(2, 1), Ui.IconBtn("", "2 segundos después", () => Nudge(false, 2)).M(0, 6).At(3, 1));
        card.Add(adjust);
        card.Add(length);

        if (working) card.Add(Ui.Row(10, new ProgressBar { IsIndeterminate = true, Width = 80 }.VCenter(), Ui.Muted("Exportando en segundo plano…", 12.5)));
        else
        {
            var export = Ui.Btn(data.Path is null ? "Exportar clip" : "Exportar de nuevo", () =>
            {
                Parse();
                var (a, b) = (start, end);
                _ = Task.Run(async () =>
                {
                    try { await _s.Assistant.ExportClipAsync(m.Id, a, b); }
                    catch (Exception ex) { Log.Error("Exportar clip", ex); Ui.OnUi(() => _shell.Toast("No se pudo exportar el clip: " + ex.Message, "error")); }
                });
            }, data.Path is null ? "BtnPrimary" : "Btn", Glyph.Cut);
            export.IsEnabled = data.Problem is null || data.Path is not null || meeting is { HasAudio: true } or { HasVideo: true };
            var row = Ui.Wrap(6, export, Ui.Btn("Ver el momento", () => _shell.OpenMeeting(data.MeetingId, start), "Btn", Glyph.Play));
            card.Add(row);
            if (data.Path is { } path && File.Exists(path))
                card.Add(Ui.Notice($"Clip guardado{(data.AudioOnly ? " (solo audio)" : "")}: {Path.GetFileName(path)} · {TimeFormat.Bytes(new FileInfo(path).Length)}", "ok",
                    Ui.Row(0, Ui.Ghost("Abrir", () => Ui.OpenExternal(path)), Ui.Ghost("Carpeta", () => Ui.RevealInExplorer(path)))));
        }
        body.Add(Ui.Card(card, 12), 4);
    }

    /// <summary>"1:05" o "65" → segundos.</summary>
    public static double? ParseClock(string text)
    {
        var parts = text.Trim().Split(':');
        try
        {
            return parts.Length switch
            {
                1 => double.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture),
                2 => int.Parse(parts[0]) * 60 + double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                3 => int.Parse(parts[0]) * 3600 + int.Parse(parts[1]) * 60 + double.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture),
                _ => null,
            };
        }
        catch (FormatException) { return null; }
    }
}

/// <summary>El borrador con sus referencias al lado: a la izquierda el mensaje editable, a la derecha la evidencia.</summary>
public sealed class DraftDialog : DialogWindow
{
    public DraftDialog(MainWindow shell, ChatMessage message, DraftData data, Window? owner) : base("Borrador de mensaje", 1040, owner)
    {
        var s = shell.Services;
        var editor = Ui.Input(data.Body, multiline: true);
        editor.MinHeight = 380;
        editor.FontSize = 14;
        void Save()
        {
            data.Body = editor.Text;
            message.DataJson = JsonSerializer.Serialize(data, JsonDefaults.Options);
            s.Chat.Update(message);
        }

        var left = Ui.Col(8, Ui.H2("Mensaje" + (data.Recipient is null ? "" : " para " + data.Recipient)), editor,
            Ui.Muted("Solo este texto se copia. Tú lo envías por el medio que prefieras.", 12));

        var right = Ui.Col(6, Ui.H2("Referencias"));
        if (data.Quote is { } quote) { right.Add(Ui.Label("Cita de la reunión"), 6); right.Add(shell.Chat.ExcerptCard(quote, compact: true), 2); }
        if (data.Captures.Count > 0) right.Add(shell.Chat.CaptureStrip(data, message, () => editor.Text = data.Body, 132), 10);
        if (data.References.Count > 0)
        {
            right.Add(Ui.Label("Fuentes por tema"), 10);
            foreach (var r in data.References)
                right.Add(Ui.Col(1, Ui.Text((r.Topic is null ? "" : $"{r.Topic}: ") + r.Citation, 12.5, bold: true), Ui.Muted(SpanishText.Truncate(r.Excerpt, 260), 12)), 6);
        }
        foreach (var note in data.Notes) right.Add(Ui.Notice(note, "warn"), 8);

        var rightScroll = Ui.Scroll(right);
        rightScroll.MaxHeight = 480;
        SetBody(Ui.Grid("*,24,*", "auto", left, Ui.Card(rightScroll, 14).At(2)));
        var copy = Ui.Btn("Copiar solo el mensaje", () => { Save(); if (Ui.CopyText(editor.Text)) shell.Toast("Mensaje copiado. Las referencias no se copian.", "ok"); }, "BtnPrimary", Glyph.Copy);
        SetFooter(Ui.Btn("Cerrar", () => { Save(); DialogResult = true; }), copy);
        Closing += (_, _) => Save();
    }
}

/// <summary>
/// «Consultar a Claude»: prepara la pregunta puntual, indica de dónde saldrá la aclaración, deja
/// copiarla y abrir Claude Code, y guarda la respuesta que el usuario pega.
/// </summary>
public sealed class ClaudeConsultDialog : DialogWindow
{
    public Clarification? Saved { get; private set; }

    public ClaudeConsultDialog(ActaServices s, TaskItem? task, string question, AnswerData? context, Window? owner) : base("Consultar a Claude", 760, owner)
    {
        var consultation = s.Claude.Prepare(task, question, context);
        var flash = Ui.Muted("", 12);
        void Flash(string text) => flash.Text = text;
        var prompt = Ui.Input(consultation.Prompt, multiline: true);
        prompt.MinHeight = 150;
        prompt.MaxHeight = 220;
        prompt.FontSize = 12.5;
        var answer = Ui.Input("", "Pega aquí la respuesta de Claude…", multiline: true);
        answer.MinHeight = 110;
        answer.MaxHeight = 200;
        var installed = Acta.Core.Setup.ClaudeCli.Find() is not null;

        var provenance = Ui.Notice(consultation.Explanation, consultation.SessionCopy ? "ok" : "info");
        var command = Ui.Selectable(consultation.Command, 12.5, mono: true);
        var steps = Ui.Col(6,
            Ui.Text("1. Copia la pregunta.", 13, bold: true),
            Ui.Row(6,
                Ui.Btn("Copiar pregunta", () => { if (Ui.CopyText(prompt.Text)) Flash("Pregunta copiada."); }, "BtnPrimary", Glyph.Copy),
                Ui.Muted("Puedes editarla antes de copiarla.", 12).VCenter()),
            Ui.Text("2. Abre Claude Code y pégala.", 13, bold: true).M(0, 8),
            Ui.Card(Ui.Col(4, Ui.Muted(consultation.SessionCopy
                    ? "Este comando abre una copia de la sesión original; la sesión de trabajo no se modifica."
                    : "Este comando abre una sesión nueva en la carpeta de trabajo.", 12), command,
                Ui.Muted("Carpeta: " + consultation.WorkingDirectory, 11.5)), 10, "Sunken", null),
            Ui.Row(6,
                Ui.Btn("Abrir terminal con Claude Code", () =>
                {
                    if (!ClaudeBridge.OpenTerminal(consultation.Command, consultation.WorkingDirectory))
                        Dialogs.Info(this, "Claude Code no está instalado", "No se encontró el comando «claude» en este equipo. Instálalo desde la página oficial y vuelve a intentarlo, o copia el comando y ejecútalo donde lo tengas.",
                            "https://code.claude.com/docs/es/setup");
                }, "Btn", Glyph.Terminal),
                Ui.Ghost("Copiar comando", () => { if (Ui.CopyText(consultation.Command)) Flash("Comando copiado."); }, Glyph.Copy),
                installed ? null : Ui.Chip("Claude Code no detectado", "Warn", "WarnSoft")),
            Ui.Text("3. Pega la respuesta para guardarla como aclaración.", 13, bold: true).M(0, 8),
            answer,
            Ui.Muted("Se guarda aparte del chat y del hilo de trabajo, con la fecha, la tarea y de dónde salió, para reutilizarla en consultas futuras.", 12));

        SetFooterLeft(flash);
        SetBody(Ui.Col(12, Ui.H2("Pregunta puntual para Claude"), provenance, Ui.Field("Pregunta preparada", prompt), steps));
        var save = Ui.Primary("Guardar aclaración", () =>
        {
            if (answer.Text.Trim().Length < 3) { Flash("Pega primero la respuesta de Claude."); return; }
            consultation.Prompt = prompt.Text;
            Saved = s.Claude.SaveAnswer(consultation, answer.Text.Trim());
            DialogResult = true;
        });
        SetFooter(CancelButton("Cerrar"), save);
    }
}
