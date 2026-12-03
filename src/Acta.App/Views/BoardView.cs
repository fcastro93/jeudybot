using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Acta.Core;
using Acta.Core.Data;
using Acta.Core.Indexing;
using Acta.Core.Tasks;

namespace Acta.App.Views;

/// <summary>Dictado o escritura de una tarea: interpreta, muestra lo entendido y guarda solo tras la revisión.</summary>
public static class TaskDictation
{
    /// <returns>Texto corto con el resultado, para mostrarlo en el chat.</returns>
    public static async Task<string> RunAsync(MainWindow shell, string spoken, TaskItem? openTask)
    {
        var s = shell.Services;
        var tasks = s.Tasks.All();
        TaskDraft draft;
        try { draft = await s.Dictation.ParseAsync(spoken, tasks, openTask, DateOnly.FromDateTime(DateTime.Today)); }
        catch (Exception ex)
        {
            Log.Error("Dictado de tarea", ex);
            return "No pude interpretar el dictado: " + ex.Message;
        }
        var dialog = new TaskDraftDialog(s, draft, tasks, shell, "Esto es lo que entendí");
        if (dialog.ShowDialog() != true) return "No guardé nada: cancelaste la revisión.";
        var id = DictationParser.Apply(draft, s.Tasks);
        shell.OpenTask(id);
        var saved = s.Tasks.Get(id);
        return draft.Action == "actualizar" ? $"Tarea actualizada: «{saved?.Title}»." : $"Tarea creada: «{saved?.Title}»" + (saved?.DueDate is { } d ? $", para el {d:dd/MM/yyyy}." : ".");
    }
}

/// <summary>Revisión de una tarea antes de guardarla: muestra lo entendido y deja editar cada dato.</summary>
public sealed class TaskDraftDialog : DialogWindow
{
    public TaskDraftDialog(ActaServices s, TaskDraft draft, IReadOnlyList<TaskItem> tasks, Window? owner, string heading) : base(heading, 620, owner)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var understood = Ui.Text("", 13.5, bold: true);
        var problem = new ContentControl { Focusable = false };
        Button? save = null;

        var title = Ui.Input(draft.Title, "Qué hay que hacer");
        var client = Ui.Input(draft.Client, "Opcional");
        var project = Ui.Input(draft.Project, "Opcional");
        var incident = Ui.Input(draft.Incident, "Opcional");
        var next = Ui.Input(draft.NextSteps, "Opcional", multiline: true);
        next.MinHeight = 48;
        var due = new DatePicker { SelectedDate = draft.DueDate?.ToDateTime(TimeOnly.MinValue), FirstDayOfWeek = DayOfWeek.Monday, MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };

        var isUpdate = draft.Action == "actualizar";
        var candidates = draft.Candidates.Concat(tasks.Where(t => draft.Candidates.All(c => c.Id != t.Id))).ToList();
        var target = Ui.Combo<TaskItem?>(new TaskItem?[] { null }.Concat(candidates), t => t is null ? "Elige la tarea…" : TaskLabel(t, tasks), t => t?.Id == draft.TargetTaskId, t => { draft.TargetTaskId = t?.Id; Validate(); });
        if (target.SelectedItem is null) target.SelectedIndex = 0;
        var parent = Ui.Combo<TaskItem?>(new TaskItem?[] { null }.Concat(tasks.Where(t => t.ParentId is null)), t => t is null ? "Ninguna (tarea principal)" : t.Title, t => t?.Id == draft.ParentTaskId, t => { draft.ParentTaskId = t?.Id; Validate(); });
        if (parent.SelectedItem is null) parent.SelectedIndex = 0;
        var status = Ui.Combo<string?>(isUpdate ? new string?[] { null }.Concat(TaskState.All) : TaskState.All, v => v is null ? "Sin cambio" : Capital(v), v => v == (draft.Status ?? (isUpdate ? null : TaskState.Pending)), v => { draft.Status = v; Validate(); });
        if (status.SelectedItem is null) status.SelectedIndex = 0;

        void Read()
        {
            draft.Title = title.Text.Trim();
            draft.Client = Blank(client.Text);
            draft.Project = Blank(project.Text);
            draft.Incident = Blank(incident.Text);
            draft.NextSteps = Blank(next.Text);
            draft.DueDate = due.SelectedDate is { } d ? DateOnly.FromDateTime(d) : null;
        }
        void Validate()
        {
            Read();
            // Solo se pide lo indispensable: el título al crear, la tarea al actualizar.
            var missing = isUpdate ? (draft.TargetTaskId is null ? "Falta saber qué tarea quieres actualizar." : null) : (draft.Title.Length == 0 ? "Falta el título de la tarea." : null);
            problem.Content = missing is null ? null : Ui.Notice(missing, "warn");
            understood.Text = draft.Describe(today, tasks);
            if (save is not null) save.IsEnabled = missing is null;
        }
        foreach (var box in new[] { title, client, project, incident, next }) box.TextChanged += (_, _) => Validate();
        due.SelectedDateChanged += (_, _) => Validate();

        var body = Ui.Col(12);
        if (draft.Spoken.Length > 0) body.Add(Ui.Col(2, Ui.Label("Dijiste"), Ui.Muted("«" + draft.Spoken + "»", 13)));
        body.Add(Ui.Card(Ui.Col(2, Ui.Label("Entendí"), understood), 12, "AccentSoft", null));
        body.Add(problem);
        if (isUpdate)
        {
            body.Add(Ui.Field("Tarea que se actualiza", target));
            body.Add(Ui.Grid("*,12,*", "auto", Ui.Field("Nuevo estado", status), Ui.Field("Nueva fecha", due, "Vacío = sin cambio").At(2)));
            body.Add(Ui.Field("Próximo paso que se añade", next));
            body.Add(Ui.Field("Nuevo título", title, "Vacío = no cambia"));
        }
        else
        {
            body.Add(Ui.Field("Título", title));
            body.Add(Ui.Grid("*,12,*", "auto", Ui.Field("Fecha", due), Ui.Field("Estado", status).At(2)));
            body.Add(Ui.Grid("*,12,*,12,*", "auto", Ui.Field("Cliente", client), Ui.Field("Proyecto", project).At(2), Ui.Field("Incidente", incident).At(4)));
            body.Add(Ui.Field("Subtarea de", parent));
            body.Add(Ui.Field("Próximos pasos", next));
        }
        if (draft.UsedModel) body.Add(Ui.Muted("El modelo local ayudó a interpretar la frase; revisa los datos.", 11.5));
        SetBody(body);

        save = Ui.Primary(isUpdate ? "Actualizar tarea" : "Guardar tarea", () => { Read(); DialogResult = true; });
        save.IsDefault = true;
        SetFooter(CancelButton(), save);
        Validate();
        Loaded += (_, _) => { if (!isUpdate) { title.Focus(); title.CaretIndex = title.Text.Length; } };
    }

    private static string? Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    internal static string Capital(string text) => text.Length == 0 ? text : char.ToUpper(text[0]) + text[1..];
    private static string TaskLabel(TaskItem t, IReadOnlyList<TaskItem> all) =>
        (t.Key is null ? "" : t.Key + " · ") + t.Title + (t.ParentId is { } p && all.FirstOrDefault(x => x.Id == p) is { } parent ? $"  (en «{SpanishText.Truncate(parent.Title, 30)}»)" : "");
}

/// <summary>Revisión de las tareas encontradas en la bitácora y el contexto antes de pasarlas al tablero.</summary>
public sealed class TaskSuggestionsDialog : DialogWindow
{
    public List<TaskSuggestion> Chosen { get; } = [];
    public bool IgnoreRest { get; private set; }
    /// <summary>Título de la tarea de la que serán pasos todas las elegidas, o null si entran sueltas.</summary>
    public string? GroupTitle { get; private set; }
    /// <summary>Reunir también, bajo esa tarea, las que ya se habían añadido sueltas desde la carpeta de trabajo.</summary>
    public bool IncludeAlreadyAdded { get; private set; }

    public TaskSuggestionsDialog(IReadOnlyList<TaskSuggestion> suggestions, Window? owner, string? groupGuess = null, int alreadyAdded = 0) : base("Tareas encontradas en tu carpeta de trabajo", 680, owner)
    {
        var boxes = new List<(CheckBox Box, TaskSuggestion Item)>();
        var count = Ui.Muted("", 12.5);
        Button add = null!;
        CheckBox asOne = null!, include = null!;
        void Update()
        {
            var n = boxes.Count(b => b.Box.IsChecked == true);
            count.Text = n == 0 ? "Ninguna marcada" : n == 1 ? "1 marcada" : $"{n} marcadas";
            // Sin marcar ninguna también sirve para reunir las que ya estaban en el tablero.
            add.IsEnabled = n > 0 || (asOne.IsChecked == true && include.IsChecked == true && alreadyAdded > 0);
            add.Content = n == 0 && add.IsEnabled ? "Reunir las del tablero" : "Añadir al tablero";
        }

        var list = Ui.Col(0);
        foreach (var group in suggestions.GroupBy(x => x.Source))
        {
            list.Add(Ui.Text(group.Key, 12, "Muted", bold: true), list.Children.Count == 0 ? 0 : 16);
            foreach (var x in group.OrderBy(x => x.Task.Status == TaskState.Done))
            {
                var done = x.Task.Status == TaskState.Done;
                // Lo pendiente viene marcado; lo ya hecho solo se añade si el usuario lo pide.
                var box = new CheckBox { IsChecked = !done, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 10, 0) };
                box.Checked += (_, _) => Update();
                box.Unchecked += (_, _) => Update();
                System.Windows.Automation.AutomationProperties.SetName(box, x.Task.Title);
                boxes.Add((box, x));
                var (fg, bg) = BoardView.StatusColors(x.Task.Status);
                var text = Ui.Col(3,
                    Ui.Text((x.Task.Key is null ? "" : x.Task.Key + " · ") + x.Task.Title, 13),
                    Ui.Wrap(6, Ui.Chip(done ? "Hecha" : "Pendiente", fg, bg), x.Section is null ? null : Ui.Muted(SpanishText.Truncate(x.Section, 70), 11.5).VCenter(),
                        (x.ParentTitle ?? x.ParentKey) is { } parent ? Ui.Muted("· paso de «" + SpanishText.Truncate(parent, 50) + "»", 11.5).VCenter() : null));
                list.Add(Ui.Grid("auto,*", "auto", box, text.At(1)), 8);
            }
        }

        var all = Ui.Ghost("Marcar todas", () => { foreach (var b in boxes) b.Box.IsChecked = true; });
        var none = Ui.Ghost("Ninguna", () => { foreach (var b in boxes) b.Box.IsChecked = false; });
        var ignore = Ui.Check("No volver a proponer las que deje sin marcar", false);
        // Cuando todo lo encontrado son partes de un mismo trabajo (por ejemplo, los controles de una auditoría).
        var groupTitle = Ui.Input(groupGuess, "Nombre de la tarea");
        groupTitle.IsEnabled = false;
        System.Windows.Automation.AutomationProperties.SetName(groupTitle, "Nombre de la tarea que las reúne");
        include = Ui.Check(alreadyAdded == 1 ? "Reunir ahí también la tarea de estas fuentes que ya está suelta en el tablero"
            : $"Reunir ahí también las {alreadyAdded} tareas de estas fuentes que ya están sueltas en el tablero", true, _ => Update());
        include.IsEnabled = false;
        include.Visibility = alreadyAdded > 0 ? Visibility.Visible : Visibility.Collapsed;
        asOne = Ui.Check("Son partes de un mismo trabajo: añadirlas como pasos de una sola tarea", false, v => { groupTitle.IsEnabled = include.IsEnabled = v; Update(); if (v) groupTitle.Focus(); });
        SetBody(Ui.Col(12,
            Ui.Muted("Las saqué de casillas, listas de pendientes y tablas de tu bitácora y del contexto del proyecto. Marca las que quieras en el tablero; después podrás editarlas. Tu carpeta de trabajo no se modifica.", 12.5),
            Ui.Row(4, all, none, count.VCenter().M(10, 0, 0, 0)),
            Ui.Col(6, asOne, groupTitle.M(26, 0, 0, 0), include.M(26, 0, 0, 0)),
            list, ignore.M(0, 6, 0, 0)));

        add = Ui.Primary("Añadir al tablero", () =>
        {
            Chosen.AddRange(boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Item));
            IgnoreRest = ignore.IsChecked == true;
            if (asOne.IsChecked == true)
            {
                if (groupTitle.Text.Trim().Length < 3) { groupTitle.Focus(); return; }
                GroupTitle = groupTitle.Text.Trim();
                IncludeAlreadyAdded = include.IsChecked == true && alreadyAdded > 0;
            }
            DialogResult = true;
        });
        var onlyIgnore = Ui.Btn("Solo descartar", () => { IgnoreRest = true; DialogResult = true; }, tip: "No añade nada y deja de proponer las que no están marcadas");
        SetFooter(CancelButton(), onlyIgnore, add);
        Update();
    }
}

/// <summary>Elige tareas sueltas del tablero para dejarlas como pasos de una sola (nueva o existente).</summary>
public sealed class GroupTasksDialog : DialogWindow
{
    public List<TaskItem> Chosen { get; } = [];
    public string ParentTitle { get; private set; } = "";

    public GroupTasksDialog(IReadOnlyList<TaskItem> loose, IReadOnlyList<TaskItem> all, Window? owner, string? guess) : base("Unir tareas en una sola", 680, owner)
    {
        var boxes = new List<(CheckBox Box, TaskItem Item)>();
        var count = Ui.Muted("", 12.5);
        var title = Ui.Input(guess, "Nombre de la tarea que las reúne");
        System.Windows.Automation.AutomationProperties.SetName(title, "Nombre de la tarea que las reúne");
        Button join = null!;
        void Update()
        {
            var n = boxes.Count(b => b.Box.IsChecked == true);
            count.Text = n == 0 ? "Ninguna marcada" : n == 1 ? "1 marcada" : $"{n} marcadas";
            join.IsEnabled = n > 0 && title.Text.Trim().Length >= 3;
        }
        title.TextChanged += (_, _) => Update();

        var list = Ui.Col(0);
        foreach (var t in loose.OrderBy(t => t.Status == TaskState.Done))
        {
            var box = new CheckBox { IsChecked = false, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 10, 0) };
            box.Checked += (_, _) => Update();
            box.Unchecked += (_, _) => Update();
            System.Windows.Automation.AutomationProperties.SetName(box, t.Title);
            boxes.Add((box, t));
            var (fg, bg) = BoardView.StatusColors(t.Status);
            var steps = all.Count(x => x.ParentId == t.Id);
            list.Add(Ui.Grid("auto,*", "auto", box, Ui.Col(3,
                Ui.Text((t.Key is null ? "" : t.Key + " · ") + t.Title, 13),
                Ui.Wrap(6, Ui.Chip(char.ToUpper(t.Status[0]) + t.Status[1..], fg, bg), steps == 0 ? null : Ui.Muted(steps == 1 ? "con 1 paso" : $"con {steps} pasos", 11.5).VCenter())).At(1)), 8);
        }

        SetBody(Ui.Col(12,
            Ui.Muted("Marca las tareas que en realidad son partes de un mismo trabajo. Pasarán a ser pasos de la tarea que indiques: si ya existe una con ese nombre se usa esa; si no, se crea. Conservan su estado, sus notas y su chat.", 12.5),
            Ui.Col(4, Ui.Label("Tarea que las reúne"), title),
            Ui.Row(4, Ui.Ghost("Marcar todas", () => { foreach (var b in boxes) b.Box.IsChecked = true; }), Ui.Ghost("Ninguna", () => { foreach (var b in boxes) b.Box.IsChecked = false; }), count.VCenter().M(10, 0, 0, 0)),
            list));

        join = Ui.Primary("Unir", () =>
        {
            Chosen.AddRange(boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Item));
            ParentTitle = title.Text.Trim();
            DialogResult = true;
        });
        SetFooter(CancelButton(), join);
        Update();
    }
}

/// <summary>Tablero de tareas agrupado por cliente, proyecto o incidente, con la ficha de la tarea al lado.</summary>
public sealed class BoardView : UserControl
{
    private readonly MainWindow _shell;
    private readonly ActaServices _s;
    private readonly StackPanel _list = new();
    private readonly ContentControl _detail = new() { Focusable = false };
    private readonly ContentControl _importNotice = new() { Focusable = false };
    private readonly TextBox _search;
    private readonly Button _dictate;
    private readonly VoiceCapture _voice;
    private readonly DispatcherTimer _voiceTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private string _groupBy = "cliente";
    private bool _showDone;
    private long? _selected;
    private bool _busyVoice;

    public BoardView(MainWindow shell)
    {
        _shell = shell;
        _s = shell.Services;
        _voice = new VoiceCapture(_s);

        _search = Ui.Input("", "Buscar tarea…", changed: _ => RebuildList());
        _search.Width = 200;
        _dictate = Ui.Btn("Dictar tarea", ToggleDictation, "Btn", Glyph.Mic, "Di, por ejemplo: «Crea una tarea para revisar el informe del cliente Ana el viernes»");
        _voiceTimer.Tick += (_, _) => { if (_voice.IsRecording) SetDictateLabel($"Detener ({TimeFormat.Clock(_voice.Duration.TotalSeconds)})", Glyph.Stop); };

        var header = Ui.Grid("*,auto", "auto", Ui.Title("Tablero"),
            Ui.Row(8, _dictate, Ui.Primary("Nueva tarea", NewTask, Glyph.Add)).At(1));
        _search.Width = double.NaN;
        var filters = Ui.Col(8,
            Ui.Grid("*,auto", "auto", _search, Ui.Check("Mostrar hechas", false, v => { _showDone = v; RebuildList(); }).VCenter().M(14, 0, 2, 0).At(1)),
            Ui.Wrap(0,
                Ui.Row(0, Ui.Muted("Agrupar por", 12).VCenter().M(2, 0, 12, 0),
                    Ui.Segment("Cliente", "grupo", true, () => SetGroup("cliente")), Ui.Segment("Proyecto", "grupo", false, () => SetGroup("proyecto")), Ui.Segment("Incidente", "grupo", false, () => SetGroup("incidente"))),
                Ui.Ghost("Unir tareas…", GroupTasks, null, "Convierte varias tareas sueltas en pasos de una sola")));

        var left = new DockPanel { Margin = new Thickness(24, 20, 12, 0) };
        left.Children.Add(header.Docked(Dock.Top));
        left.Children.Add(filters.M(0, 12, 0, 6).Docked(Dock.Top));
        left.Children.Add(_importNotice.Docked(Dock.Top));
        left.Children.Add(Ui.Scroll(_list.M(0, 4, 8, 24)));

        var detailHost = new Border { Child = _detail, Background = Ui.B("Surface"), BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(1, 0, 0, 0) };
        var grid = Ui.Grid("5*,6*", "*", left, detailHost.At(1));
        grid.ColumnDefinitions[0].MinWidth = 330;
        Content = grid;
        ShowDetail(null);
    }

    private void SetGroup(string group)
    {
        _groupBy = group;
        RebuildList();
    }

    // ---------- Lista ----------

    public void Refresh()
    {
        RebuildList();
        RefreshImportNotice();
        if (_selected is { } id && _s.Tasks.Get(id) is null) ShowDetail(null);
    }

    /// <summary>Vuelve a dibujar la ficha abierta (cambió algo relacionado, como sus reuniones).</summary>
    public void RefreshDetail()
    {
        if (_selected is { } id && !IsKeyboardFocusWithin) ShowDetail(_s.Tasks.Get(id));
    }

    public void OpenTask(long id)
    {
        var task = _s.Tasks.Get(id);
        if (task is null) return;
        if (task.Status == TaskState.Done) _showDone = true;
        ShowDetail(task);
        RebuildList();
    }

    private List<TaskSuggestion> Suggestions()
    {
        try { return _s.Indexer.SuggestTasks(_s.Tasks.All(), _s.Settings.Current.IgnoredTaskSuggestions); }
        catch (Exception ex) { Log.Warn("Tareas propuestas desde la bitácora: " + ex.Message); return []; }
    }

    private void RefreshImportNotice()
    {
        var suggested = Suggestions();
        var open = suggested.Count(x => x.Task.Status != TaskState.Done);
        if (suggested.Count == 0) { _importNotice.Content = null; return; }
        var names = string.Join(", ", suggested.OrderBy(x => x.Task.Status == TaskState.Done).Take(3)
            .Select(x => (x.Task.Key is null ? "" : x.Task.Key + " ") + "«" + SpanishText.Truncate(x.Task.Title, 40) + "»")) + (suggested.Count > 3 ? "…" : "");
        var what = open == 0 ? (suggested.Count == 1 ? "una tarea ya hecha que no está" : $"{suggested.Count} tareas ya hechas que no están")
            : open == 1 ? "una tarea pendiente que no está" : $"{open} tareas pendientes que no están";
        _importNotice.Content = Ui.Notice($"Tu bitácora y el contexto del proyecto mencionan {what} en el tablero: {names}", "info",
            Ui.Btn("Revisar y añadir…", ReviewSuggestions)).M(0, 6, 8, 6);
    }

    private void ReviewSuggestions()
    {
        var suggested = Suggestions();
        if (suggested.Count == 0) { Refresh(); return; }
        // Las que ya se añadieron sueltas desde estas mismas fuentes: se pueden reunir con las nuevas.
        var already = _s.Indexer.TasksFromWorkFolder(_s.Tasks.All()).Where(x => x.Task.ParentId is null).ToList();
        var dialog = new TaskSuggestionsDialog(suggested, Window.GetWindow(this), GroupGuess(suggested.Select(x => x.Task)), already.Count);
        if (dialog.ShowDialog() != true) return;
        TaskGrouping.Import(_s.Tasks, dialog.Chosen, dialog.GroupTitle);
        var adopted = dialog.IncludeAlreadyAdded
            ? TaskGrouping.Adopt(_s.Tasks, TaskGrouping.FindOrCreateParent(_s.Tasks, dialog.GroupTitle, null, already.Select(x => x.Task)), already) : 0;
        if (dialog.IgnoreRest)
        {
            var rest = suggested.Except(dialog.Chosen).Select(x => x.Task.Title).ToList();
            if (rest.Count > 0) _s.Settings.Update(s => s.IgnoredTaskSuggestions = s.IgnoredTaskSuggestions.Concat(rest).Distinct().ToList());
        }
        if (dialog.Chosen.Count > 0)
            _shell.Toast(dialog.GroupTitle is { } title ? $"Se añadieron {dialog.Chosen.Count} pasos a «{SpanishText.Truncate(title, 50)}»" + (adopted > 0 ? $" y se reunieron ahí {adopted} que ya estaban en el tablero." : ".")
                : dialog.Chosen.Count == 1 ? "Se añadió 1 tarea al tablero." : $"Se añadieron {dialog.Chosen.Count} tareas al tablero.", "ok");
        else if (adopted > 0)
            _shell.Toast($"Se reunieron {adopted} tareas en «{SpanishText.Truncate(dialog.GroupTitle!, 50)}».", "ok");
        Refresh();
    }

    /// <summary>Nombre propuesto para la tarea que reúne a otras: el proyecto que comparten o el de la carpeta de trabajo.</summary>
    private string? GroupGuess(IEnumerable<TaskItem> tasks)
    {
        var projects = tasks.Select(t => t.Project).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList();
        if (projects.Count == 1) return projects[0];
        var folder = _s.Settings.Current.WorkFolder;
        return string.IsNullOrWhiteSpace(folder) ? null : System.IO.Path.GetFileName(folder.TrimEnd('\\', '/'));
    }

    /// <summary>Une tareas sueltas del tablero como pasos de una sola.</summary>
    private void GroupTasks()
    {
        var all = _s.Tasks.All();
        var loose = all.Where(t => t.ParentId is null).ToList();
        if (loose.Count < 2) { _shell.Toast("Hacen falta al menos dos tareas para unirlas.", "info"); return; }
        var dialog = new GroupTasksDialog(loose, all, Window.GetWindow(this), GroupGuess(loose));
        if (dialog.ShowDialog() != true) return;
        var parent = TaskGrouping.FindOrCreateParent(_s.Tasks, dialog.ParentTitle, null, dialog.Chosen);
        var moved = TaskGrouping.MoveUnder(_s.Tasks, parent, dialog.Chosen);
        _shell.Toast($"{(moved == 1 ? "1 tarea pasó" : moved + " tareas pasaron")} a ser pasos de «{SpanishText.Truncate(parent.Title, 50)}».", "ok");
        Refresh();
        OpenTask(parent.Id);
    }

    /// <summary>Qué decir cuando el tablero está vacío, según lo que haya en la carpeta de trabajo.</summary>
    private string EmptyBoardHint()
    {
        const string how = "Crea una con «Nueva tarea» o díctala («Crea una tarea para revisar el informe del cliente Ana el viernes»).";
        int entries;
        try { entries = _s.Indexer.Files().Count(f => f.Kind == FileKind.Journal); }
        catch { return how; }
        if (_s.Settings.Current.WorkFolder is null) return how;
        if (entries == 0)
            return how + " Tu carpeta de trabajo no tiene entradas en «.bitacora», así que no hay tareas que proponer desde ahí.";
        if (Suggestions().Count > 0) return how + " También puedes revisar las que encontré en tu bitácora con el aviso de arriba.";
        return how + $" Leí {(entries == 1 ? "la entrada" : $"las {entries} entradas")} de tu bitácora, pero no encontré tareas escritas de una forma que reconozca: " +
               "casillas «- [ ] …», una lista bajo un apartado «Pendientes» o «Próximos pasos», una tabla con columna «Estado», o el campo «tarea:» en el encabezado de la entrada.";
    }

    private void RebuildList()
    {
        _list.Children.Clear();
        var all = _s.Tasks.All();
        var query = SpanishText.Normalize(_search.Text.Trim());
        bool Matches(TaskItem t) => query.Length == 0 || SpanishText.Normalize($"{t.Title} {t.Key} {t.Client} {t.Project} {t.Incident}").Contains(query);
        bool Visible(TaskItem t) => (_showDone || t.Status != TaskState.Done || t.Id == _selected) && Matches(t);

        var top = all.Where(t => t.ParentId is null || all.All(p => p.Id != t.ParentId)).ToList();
        var visibleTop = top.Where(t => Visible(t) || all.Any(c => c.ParentId == t.Id && Visible(c))).ToList();
        if (all.Count == 0)
        {
            _list.Children.Add(Ui.Col(8, Ui.Icon(Glyph.Board, 26, "Faint").Left(),
                Ui.Text("Todavía no hay tareas.", 15, bold: true),
                Ui.Muted(EmptyBoardHint(), 13)).M(0, 30, 0, 0).MaxW(420).Left());
            return;
        }
        if (visibleTop.Count == 0)
        {
            _list.Children.Add(Ui.Muted(query.Length > 0 ? "Ninguna tarea coincide con la búsqueda." : "No hay tareas pendientes. Marca «Mostrar hechas» para ver las terminadas.", 13).M(0, 24));
            return;
        }

        string Key(TaskItem t) => (_groupBy switch { "proyecto" => t.Project, "incidente" => t.Incident, _ => t.Client }) ?? "";
        var none = _groupBy switch { "proyecto" => "Sin proyecto", "incidente" => "Sin incidente", _ => "Sin cliente" };
        foreach (var group in visibleTop.GroupBy(Key).OrderBy(g => g.Key.Length == 0).ThenBy(g => g.Key))
        {
            var open = group.Count(t => t.Status != TaskState.Done);
            _list.Add(Ui.Grid("*,auto", "auto", Ui.Text(group.Key.Length == 0 ? none : group.Key, 13, "Muted", bold: true), Ui.Muted($"{open} abierta{(open == 1 ? "" : "s")}", 11.5).At(1)).M(2, _list.Children.Count == 0 ? 6 : 18, 2, 6));
            foreach (var task in group.OrderBy(t => t.Status == TaskState.Done).ThenBy(t => t.DueDate ?? DateOnly.MaxValue).ThenBy(t => t.Id))
            {
                _list.Children.Add(TaskRow(task, false));
                foreach (var child in all.Where(c => c.ParentId == task.Id && Visible(c)).OrderBy(c => c.Status == TaskState.Done).ThenBy(c => c.DueDate ?? DateOnly.MaxValue))
                    _list.Children.Add(TaskRow(child, true));
            }
        }
    }

    internal static (string Fg, string Bg) StatusColors(string status) => status switch
    {
        TaskState.InProgress => ("Accent", "AccentSoft"),
        TaskState.Blocked => ("Danger", "DangerSoft"),
        TaskState.Done => ("Ok", "OkSoft"),
        _ => ("Muted", "Sunken"),
    };

    private FrameworkElement TaskRow(TaskItem task, bool child)
    {
        var (fg, bg) = StatusColors(task.Status);
        var title = Ui.Text(task.Title, 13.5, task.Status == TaskState.Done ? "Muted" : "Ink");
        if (task.Status == TaskState.Done) title.TextDecorations = TextDecorations.Strikethrough;
        var meta = Ui.Wrap(6, Ui.Chip(TaskDraftDialog.Capital(task.Status), fg, bg));
        if (task.Key is not null) meta.Children.Add(Ui.Chip(task.Key).M(0, 0, 6, 6));
        if (task.DueDate is { } due)
        {
            var today = DateOnly.FromDateTime(DateTime.Today);
            var late = due < today && task.Status != TaskState.Done;
            meta.Children.Add(Ui.Chip((late ? "Venció el " : "") + SpanishDates.Friendly(due, today), late ? "Danger" : "Muted", late ? "DangerSoft" : "Sunken", Glyph.Calendar).M(0, 0, 6, 6));
        }
        if (_groupBy != "cliente" && task.Client is not null) meta.Children.Add(Ui.Chip(task.Client, glyph: Glyph.Person).M(0, 0, 6, 6));
        if (_groupBy != "incidente" && task.Incident is not null) meta.Children.Add(Ui.Chip(task.Incident, "Warn", "WarnSoft").M(0, 0, 6, 6));

        var selected = task.Id == _selected;
        var card = new Border
        {
            Child = Ui.Col(6, title, meta), Padding = new Thickness(12, 10, 12, 4), CornerRadius = new CornerRadius(8), Margin = new Thickness(child ? 22 : 0, 0, 0, 6),
            Background = Ui.B("Surface"), BorderBrush = Ui.B(selected ? "Accent" : "Line"), BorderThickness = new Thickness(selected ? 2 : 1), Cursor = Cursors.Hand, Focusable = true,
            FocusVisualStyle = Ui.S("FocusRing"),
        };
        System.Windows.Automation.AutomationProperties.SetName(card, task.Title);
        card.MouseLeftButtonUp += (_, _) => { ShowDetail(task); RebuildList(); };
        card.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { ShowDetail(task); RebuildList(); e.Handled = true; } };
        return card;
    }

    // ---------- Alta y dictado ----------

    private void NewTask()
    {
        var draft = new TaskDraft();
        if (_selected is { } id && _s.Tasks.Get(id) is { ParentId: null } open)
        {
            draft.Client = open.Client;
            draft.Project = open.Project;
        }
        var dialog = new TaskDraftDialog(_s, draft, _s.Tasks.All(), _shell, "Nueva tarea");
        if (dialog.ShowDialog() != true) return;
        var newId = DictationParser.Apply(draft, _s.Tasks);
        OpenTask(newId);
    }

    private void SetDictateLabel(string label, string glyph)
    {
        _dictate.Content = Ui.Row(7, Ui.Icon(glyph, 13, glyph == Glyph.Stop ? "Rec" : "Ink"), Ui.Text(label, 13, wrap: false));
    }

    private async void ToggleDictation()
    {
        if (_busyVoice) return;
        if (!_voice.IsRecording)
        {
            if (_voice.Problem() is { } problem) { _shell.Toast(problem, "warn"); return; }
            try { _voice.Start(); }
            catch (Exception ex) { _shell.Toast("No se pudo abrir el micrófono: " + ex.Message, "error"); return; }
            SetDictateLabel("Detener (00:00)", Glyph.Stop);
            _voiceTimer.Start();
            return;
        }
        _voiceTimer.Stop();
        _busyVoice = true;
        SetDictateLabel("Transcribiendo…", Glyph.Clock);
        try
        {
            var text = await _voice.StopAndTranscribeAsync();
            if (text.Length == 0) _shell.Toast("No se entendió nada en el audio. Revisa el micrófono en Ajustes › Dispositivos.", "warn");
            else
            {
                var open = _selected is { } id ? _s.Tasks.Get(id) : null;
                var outcome = await TaskDictation.RunAsync(_shell, text, open);
                _shell.Toast(outcome, outcome.StartsWith("Tarea") ? "ok" : "info");
            }
        }
        catch (Exception ex)
        {
            Log.Error("Dictado", ex);
            _shell.Toast("No se pudo transcribir: " + ex.Message, "error");
        }
        finally
        {
            _busyVoice = false;
            SetDictateLabel("Dictar tarea", Glyph.Mic);
        }
    }

    // ---------- Ficha de la tarea ----------

    private void ShowDetail(TaskItem? task)
    {
        _selected = task?.Id;
        _shell.Chat.SetTask(task);
        if (task is null)
        {
            _detail.Content = Ui.Col(8, Ui.Icon(Glyph.Document, 26, "Faint").Left(), Ui.Text("Elige una tarea", 15, bold: true),
                Ui.Muted("Verás su estado, fechas, próximos pasos, la bitácora, los documentos y entregables relacionados y sus reuniones. El chat de la derecha pasará a ser el de esa tarea.", 13)).M(28, 60, 28, 0).MaxW(420).Left().VTop();
            return;
        }

        void Save(Action<TaskItem> change)
        {
            var fresh = _s.Tasks.Get(task.Id);
            if (fresh is null) return;
            change(fresh);
            change(task);
            _s.Tasks.Save(fresh);
        }
        TextBox Bound(string? value, Action<TaskItem, string?> set, string? placeholder = null, bool multiline = false)
        {
            var box = Ui.Input(value, placeholder, multiline);
            var last = value ?? "";
            box.LostFocus += (_, _) =>
            {
                if (box.Text == last) return;
                last = box.Text;
                var v = string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
                Save(t => set(t, v));
            };
            return box;
        }
        DatePicker Date(DateOnly? value, Action<TaskItem, DateOnly?> set)
        {
            var picker = new DatePicker { SelectedDate = value?.ToDateTime(TimeOnly.MinValue), FirstDayOfWeek = DayOfWeek.Monday, MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
            picker.SelectedDateChanged += (_, _) => Save(t => set(t, picker.SelectedDate is { } d ? DateOnly.FromDateTime(d) : null));
            return picker;
        }

        var title = Bound(task.Title, (t, v) => t.Title = v ?? t.Title);
        title.FontSize = 18;
        title.FontWeight = FontWeights.SemiBold;
        title.FontFamily = Ui.Font("DisplayFont");
        title.BorderBrush = System.Windows.Media.Brushes.Transparent;
        title.Padding = new Thickness(4, 4, 4, 4);
        title.TextWrapping = TextWrapping.Wrap;

        var status = Ui.Combo(TaskState.All, TaskDraftDialog.Capital, v => v == task.Status, v => Save(t => t.Status = v));
        var parentTask = task.ParentId is { } pid ? _s.Tasks.Get(pid) : null;

        var col = Ui.Col(14);
        if (parentTask is not null) col.Add(Ui.Ghost("Subtarea de «" + SpanishText.Truncate(parentTask.Title, 60) + "»", () => { ShowDetail(parentTask); RebuildList(); }, Glyph.Back));
        col.Add(Ui.Grid("*,auto", "auto", title, Ui.IconBtn(Glyph.Delete, "Eliminar la tarea", () => DeleteTask(task)).VTop().At(1)));
        col.Add(Ui.Grid("*,12,*,12,*", "auto", Ui.Field("Estado", status), Ui.Field("Inicio", Date(task.StartDate, (t, v) => t.StartDate = v)).At(2), Ui.Field("Fecha límite", Date(task.DueDate, (t, v) => t.DueDate = v)).At(4)));
        col.Add(Ui.Grid("*,12,*,12,*", "auto", Ui.Field("Cliente", Bound(task.Client, (t, v) => t.Client = v, "—")), Ui.Field("Proyecto", Bound(task.Project, (t, v) => t.Project = v, "—")).At(2),
            Ui.Field("Incidente", Bound(task.Incident, (t, v) => t.Incident = v, "—")).At(4)));
        var steps = Bound(task.NextSteps, (t, v) => t.NextSteps = v, "Qué sigue…", multiline: true);
        col.Add(Ui.Field("Próximos pasos", steps));
        var notes = Bound(task.Notes, (t, v) => t.Notes = v, "Notas propias (se guardan en Acta, no en la carpeta de trabajo)", multiline: true);
        notes.MinHeight = 44;
        col.Add(Ui.Field("Notas", notes));

        // ----- Subtareas -----
        if (task.ParentId is null)
        {
            var children = _s.Tasks.Children(task.Id);
            var section = Section("Subtareas", children.Count, Ui.Ghost("Añadir", () =>
            {
                var draft = new TaskDraft { ParentTaskId = task.Id, Client = task.Client, Project = task.Project, Incident = task.Incident };
                if (new TaskDraftDialog(_s, draft, _s.Tasks.All(), _shell, "Nueva subtarea").ShowDialog() != true) return;
                DictationParser.Apply(draft, _s.Tasks);
                ShowDetail(_s.Tasks.Get(task.Id));
            }, Glyph.Add));
            foreach (var child in children)
            {
                var c = child;
                var (fg, bg) = StatusColors(c.Status);
                section.Add(LinkRow(Glyph.ChevronRight, c.Title, null, () => { ShowDetail(c); RebuildList(); }, Ui.Chip(TaskDraftDialog.Capital(c.Status), fg, bg)), 2);
            }
            col.Add(section);
        }

        // ----- Bitácora, documentos y entregables (solo lectura) -----
        var manual = _s.Tasks.Files(task.Id);
        List<IndexedFile> files;
        try { files = _s.Indexer.FilesForTask(task, manual); } catch { files = []; }
        foreach (var (kind, label) in new[] { (FileKind.Journal, "Bitácora"), (FileKind.Document, "Documentos"), (FileKind.Deliverable, "Entregables") })
        {
            var ofKind = files.Where(f => f.Kind == kind || kind == FileKind.Document && f.Kind == FileKind.Context).ToList();
            var section = Section(label, ofKind.Count, kind == FileKind.Journal ? null : Ui.Ghost("Vincular", () => LinkFile(task, kind), Glyph.Link, "Relacionar con esta tarea un archivo de la carpeta de trabajo"));
            foreach (var f in ofKind.OrderByDescending(f => f.Mtime))
            {
                var file = f;
                var isManual = manual.Any(m => m.Path == f.Path);
                section.Add(LinkRow(Glyph.Document, f.Meta.Title ?? Path.GetFileName(f.Path), f.Path + (f.Error is null ? "" : " · " + f.Error), () =>
                {
                    if (_s.Indexer.FullPath(file.Path) is { } full && File.Exists(full)) Ui.OpenExternal(full);
                    else _shell.Toast("El archivo ya no está en la carpeta de trabajo.", "warn");
                }, isManual ? Ui.IconBtn(Glyph.Close, "Quitar el vínculo", () => { _s.Tasks.UnlinkFile(task.Id, file.Path); ShowDetail(_s.Tasks.Get(task.Id)); }) : null), 2);
            }
            if (ofKind.Count == 0 && kind == FileKind.Journal)
                section.Add(Ui.Muted("Ninguna entrada de .bitacora nombra esta tarea" + (task.Key is null ? " (ayuda ponerle la misma clave que usa la bitácora, p. ej. T-001)." : "."), 12), 2);
            col.Add(section);
        }

        // ----- Reuniones -----
        var meetings = _s.Meetings.ForTask(task.Id);
        var meetingSection = Section("Reuniones", meetings.Count, Ui.Ghost("Preparar reunión", () =>
        {
            var meeting = new Meeting { Title = "Reunión: " + SpanishText.Truncate(task.Title, 60), TaskId = task.Id, Client = task.Client, Project = task.Project, Incident = task.Incident,
                Kind = task.Incident is not null ? MeetingKind.Incident : task.Client is not null ? MeetingKind.Client : MeetingKind.Other };
            if (new MeetingEditDialog(_shell, meeting, _shell).ShowDialog() == true) _shell.OpenMeeting(meeting.Id);
        }, Glyph.Add));
        foreach (var m in meetings)
        {
            var meeting = m;
            var when = m.StartedAt ?? m.ScheduledAt;
            meetingSection.Add(LinkRow(Glyph.Video, m.Title, $"{(when is { } w ? w.ToString("dd/MM/yyyy HH:mm") + " · " : "")}{m.Status}", () => _shell.OpenMeeting(meeting.Id)), 2);
        }
        col.Add(meetingSection);

        // ----- Aclaraciones guardadas -----
        var clarifications = _s.Clarifications.ForTask(task.Id);
        if (clarifications.Count > 0)
        {
            var section = Section("Aclaraciones guardadas", clarifications.Count, null);
            foreach (var c in clarifications)
            {
                var item = c;
                section.Add(Ui.Card(Ui.Col(4, Ui.Text(c.Question, 12.5, bold: true), Ui.Selectable(c.Answer, 12.5),
                    Ui.Grid("*,auto", "auto", Ui.Muted($"{c.Created:dd/MM/yyyy} · {c.Provenance}", 11),
                        Ui.IconBtn(Glyph.Delete, "Eliminar esta aclaración", () =>
                        {
                            if (!Dialogs.Confirm(_shell, "Eliminar la aclaración", "Dejará de usarse como fuente en las consultas.", "Eliminar", danger: true)) return;
                            _s.Clarifications.Delete(item.Id);
                            ShowDetail(_s.Tasks.Get(task.Id));
                        }).At(1))), 10, "Paper"), 4);
            }
            col.Add(section);
        }

        var session = SafeSession(task);
        col.Add(Ui.Muted(session is null
            ? "La bitácora de esta tarea no anota una sesión de Claude Code; «Consultar a Claude» abrirá una sesión nueva con referencias."
            : $"Sesión de Claude Code anotada en la bitácora: {session.Value.SessionId} ({session.Value.Entry.Path}).", 11.5));

        _detail.Content = Ui.Scroll(col.M(24, 18, 24, 28));
    }

    private (string SessionId, IndexedFile Entry)? SafeSession(TaskItem task)
    {
        try { return _s.Indexer.SessionForTask(task); } catch { return null; }
    }

    private static StackPanel Section(string title, int count, UIElement? action)
    {
        var header = Ui.Grid("auto,auto,*,auto", "auto", Ui.Text(title, 13, bold: true).VCenter(), Ui.Muted(count.ToString(), 12).VCenter().M(8, 0).At(1), action?.At(3));
        var panel = Ui.Col(0, header);
        panel.Margin = new Thickness(0, 4, 0, 0);
        return panel;
    }

    internal static FrameworkElement LinkRow(string glyph, string title, string? subtitle, Action onClick, UIElement? trailing = null)
    {
        var text = Ui.Col(0, Ui.Text(title, 13), subtitle is null ? null : Ui.Muted(subtitle, 11.5));
        var content = Ui.Grid("auto,*", "auto", Ui.Icon(glyph, 13, "Muted").VTop().M(0, 3, 8, 0), text.At(1));
        var button = new Button { Style = Ui.S("BtnGhost"), Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 4, 6, 4), Foreground = Ui.B("Ink") };
        button.Click += (_, _) => onClick();
        System.Windows.Automation.AutomationProperties.SetName(button, title);
        return trailing is null ? button : Ui.Grid("*,auto", "auto", button, trailing.At(1));
    }

    private void DeleteTask(TaskItem task)
    {
        var children = _s.Tasks.Children(task.Id).Count;
        if (!Dialogs.Confirm(_shell, "Eliminar la tarea", $"Se eliminará «{task.Title}»{(children > 0 ? $" y sus {children} subtareas" : "")} del tablero. Los archivos de la carpeta de trabajo y las reuniones no se tocan.", "Eliminar", danger: true)) return;
        _s.Tasks.Delete(task.Id);
        ShowDetail(null);
        RebuildList();
    }

    private void LinkFile(TaskItem task, string kind)
    {
        var candidates = _s.Indexer.Files().Where(f => f.Kind is not (FileKind.Journal or FileKind.Session)).OrderBy(f => f.Kind != kind).ThenBy(f => f.Path).ToList();
        if (candidates.Count == 0) { _shell.Toast("La carpeta de trabajo no tiene documentos indexados.", "warn"); return; }
        var dialog = new PickFileDialog(candidates, _shell);
        if (dialog.ShowDialog() != true || dialog.Selected is null) return;
        _s.Tasks.LinkFile(task.Id, dialog.Selected.Path, dialog.Selected.Kind);
        ShowDetail(_s.Tasks.Get(task.Id));
    }

    private sealed class PickFileDialog : DialogWindow
    {
        public IndexedFile? Selected { get; private set; }

        public PickFileDialog(List<IndexedFile> files, Window owner) : base("Vincular un archivo", 560, owner)
        {
            var list = Ui.Col(0);
            var search = Ui.Input("", "Filtrar por nombre…");
            void Build()
            {
                list.Children.Clear();
                var q = SpanishText.Normalize(search.Text.Trim());
                foreach (var f in files.Where(f => q.Length == 0 || SpanishText.Normalize(f.Path).Contains(q)).Take(60))
                {
                    var file = f;
                    list.Add(LinkRow(Glyph.Document, f.Meta.Title ?? Path.GetFileName(f.Path), $"{f.Path} · {f.Kind}", () => { Selected = file; DialogResult = true; }), 1);
                }
                if (list.Children.Count == 0) list.Add(Ui.Muted("Nada coincide.", 12.5));
            }
            search.TextChanged += (_, _) => Build();
            Build();
            var scroll = Ui.Scroll(list);
            scroll.MaxHeight = 380;
            SetBody(Ui.Col(10, Ui.H2("Archivos de la carpeta de trabajo"), Ui.Muted("Solo se guarda el vínculo en Acta; el archivo no se modifica.", 12), search, scroll));
            SetFooter(CancelButton());
            Loaded += (_, _) => search.Focus();
        }
    }
}
