using System.IO;
using System.Windows;
using System.Windows.Controls;
using Acta.App.Views;
using Acta.Core;
using Acta.Core.Setup;

namespace Acta.App;

/// <summary>
/// Asistente de primera ejecución: carpetas, comprobación del equipo e instalación de componentes,
/// dispositivos, pruebas reales y resumen. <c>ShowDialog()</c> devuelve true solo si se termina.
/// </summary>
public sealed class SetupWindow : Window
{
    private static readonly string[] StepNames = ["Carpetas", "Equipo y componentes", "Dispositivos", "Pruebas", "Resumen"];

    private readonly ActaServices _services;
    private readonly DiagnosticsPanel _diagnostics;
    private readonly FunctionalTestsPanel _tests;
    private DevicesPanel? _devices;
    private readonly StackPanel _stepList = new();
    private readonly ScrollViewer _scroll;
    private readonly Button _back, _next;
    private readonly TextBlock _hint = Ui.Muted("", 12.5);
    private int _step;
    private string? _workFolder;
    private string _recordingsFolder;
    private bool _finished;

    public SetupWindow(ActaServices services)
    {
        _services = services;
        var settings = services.Settings.Current;
        _workFolder = string.IsNullOrWhiteSpace(settings.WorkFolder) ? null : settings.WorkFolder;
        _recordingsFolder = string.IsNullOrWhiteSpace(settings.RecordingsFolder) ? AppPaths.DefaultRecordingsFolder() : settings.RecordingsFolder;

        Title = "Acta: configuración inicial";
        Width = 1000;
        Height = 740;
        MinWidth = 880;
        MinHeight = 600;
        Background = Ui.B("Paper");
        FontFamily = Ui.Font("UiFont");
        UseLayoutRounding = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        try { Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Recursos/acta.ico")); } catch { }

        _diagnostics = new DiagnosticsPanel(services);
        _tests = new FunctionalTestsPanel(services);
        _diagnostics.Updated += () => { if (_step is 1 or 4) UpdateFooter(); if (_step == 4) ShowStep(); };

        // ----- Columna de pasos -----
        var logo = new Image { Width = 40, Height = 40, HorizontalAlignment = HorizontalAlignment.Left };
        try { logo.Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Recursos/acta.ico")); } catch { }
        var brand = Ui.Col(10, logo, Ui.Text("Acta", 20, "OnAccent", bold: true), Ui.Text("Configuración inicial", 12.5, "RailInk"));
        var side = new DockPanel { Background = Ui.B("Rail"), Width = 236 };
        side.Children.Add(brand.M(24, 26, 24, 26).Docked(Dock.Top));
        side.Children.Add(Ui.Text("Todo se guarda en este equipo. Solo se descarga lo que confirmes.", 12, "RailInk").M(24, 0, 24, 22).Docked(Dock.Bottom));
        side.Children.Add(_stepList.M(14, 0, 14, 0));

        // ----- Contenido y pie -----
        _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Padding = new Thickness(32, 28, 32, 28) };
        _back = Ui.Btn("Atrás", () => Go(_step - 1), glyph: Glyph.Back);
        _next = Ui.Primary("Siguiente", OnNext);
        _next.MinWidth = 120;
        _hint.VerticalAlignment = VerticalAlignment.Center;
        var footer = new Border
        {
            Background = Ui.B("Surface"), BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(32, 12, 32, 12),
            Child = Ui.Grid("*,auto,auto", "auto", _hint, _back.M(16, 0, 8, 0).At(1), _next.At(2)),
        };
        var main = new DockPanel();
        main.Children.Add(footer.Docked(Dock.Bottom));
        main.Children.Add(_scroll);

        Content = Ui.Grid("auto,*", "*", side, main.At(1));
        Closed += (_, _) => _diagnostics.CancelAll();
        ShowStep();
    }

    // ---------- Navegación ----------

    /// <summary>Salta a un paso sin validar (solo para las capturas de desarrollo).</summary>
    internal void GoToStep(int step) => Go(step);

    private void Go(int step)
    {
        _step = Math.Clamp(step, 0, StepNames.Length - 1);
        if (_step != StepNames.Length - 1) _summaryRefreshRequested = false;
        ShowStep();
    }

    private void OnNext()
    {
        if (_step == 0 && !SaveFolders()) return;
        if (_step == StepNames.Length - 1) { Finish(); return; }
        Go(_step + 1);
    }

    private void ShowStep()
    {
        RenderStepList();
        var content = _step switch
        {
            0 => FoldersStep(),
            1 => ComponentsStep(),
            2 => DevicesStep(),
            3 => TestsStep(),
            _ => SummaryStep(),
        };
        var capped = new Grid();
        capped.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = 780 });
        capped.Children.Add(content);
        _scroll.Content = capped;
        UpdateFooter();
    }

    private void RenderStepList()
    {
        _stepList.Children.Clear();
        for (var i = 0; i < StepNames.Length; i++)
        {
            var current = i == _step;
            var done = i < _step;
            var number = done
                ? (FrameworkElement)new TextBlock { Text = Glyph.Check, FontFamily = Ui.Font("IconFont"), FontSize = 11, Foreground = Ui.B("OnAccent"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                : new TextBlock { Text = (i + 1).ToString(), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Ui.B(current ? "Rail" : "RailInk"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var circle = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Child = number,
                Background = done ? Ui.B("Accent") : current ? System.Windows.Media.Brushes.White : null,
                BorderBrush = done || current ? null : Ui.B("Faint"), BorderThickness = new Thickness(done || current ? 0 : 1),
            };
            var label = Ui.Text(StepNames[i], 13, current ? "OnAccent" : "RailInk", bold: current, wrap: false);
            _stepList.Children.Add(new Border
            {
                Background = current ? Ui.B("RailActive") : null, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 9, 10, 9), Margin = new Thickness(0, 2, 0, 2),
                Child = Ui.Row(12, circle, label.VCenter()),
            });
        }
    }

    private void UpdateFooter()
    {
        _back.Visibility = _step == 0 ? Visibility.Hidden : Visibility.Visible;
        var last = _step == StepNames.Length - 1;
        _next.Content = last ? "Terminar" : "Siguiente";
        _next.IsEnabled = true;
        _hint.Foreground = Ui.B("Muted");
        switch (_step)
        {
            case 0:
                _next.IsEnabled = _workFolder is not null;
                _hint.Text = _workFolder is null ? "Elige la carpeta de trabajo para continuar." : "";
                break;
            case 1:
                _hint.Text = !_diagnostics.HasRun ? "Comprobando el equipo…"
                    : SetupService.CanFinish(_diagnostics.Items) ? "Puedes seguir aunque falten componentes opcionales: se pueden instalar después."
                    : "Falta algo indispensable. Puedes seguir viendo los pasos, pero no terminar hasta resolverlo.";
                break;
            case 2:
                _hint.Text = "Podrás cambiar estos dispositivos cuando quieras en Ajustes › Dispositivos.";
                break;
            case 3:
                _hint.Text = "Las pruebas son opcionales, pero confirman que todo funciona de verdad en este equipo.";
                break;
            default:
                var ready = _diagnostics.HasRun && SetupService.CanFinish(_diagnostics.Items);
                _next.IsEnabled = ready;
                _hint.Text = !_diagnostics.HasRun ? "Comprobando el equipo…" : ready ? "Puedes terminar: lo opcional que falte se instala después desde Ajustes." : "Resuelve lo indispensable para poder terminar.";
                if (_diagnostics.HasRun && !ready) _hint.Foreground = Ui.B("Danger");
                break;
        }
    }

    private void Finish()
    {
        if (!SetupService.CanFinish(_diagnostics.Items)) return;
        _services.Settings.Update(s => s.SetupCompleted = true);
        _finished = true;
        Log.Info("Configuración inicial terminada.");
        try { DialogResult = true; }
        catch (InvalidOperationException) { Close(); } // la ventana no se abrió como diálogo
    }

    /// <summary>¿Terminó el usuario el asistente? (equivale al resultado de ShowDialog).</summary>
    public bool Finished => _finished;

    /// <summary>Los paneles que se conservan entre pasos se sueltan de su contenedor anterior antes de volver a mostrarse.</summary>
    private static Border Host(FrameworkElement panel)
    {
        if (panel.Parent is Border previous) previous.Child = null;
        return new Border { Child = panel };
    }

    private static StackPanel StepHeader(string title, string intro) => Ui.Col(8, Ui.Title(title), Ui.Text(intro, 13.5, "Muted"));

    // ---------- Paso 1: carpetas ----------

    private UIElement FoldersStep()
    {
        var col = StepHeader("Te damos la bienvenida a Acta",
            "Acta organiza tus tareas, responde preguntas sobre el trabajo hecho y graba tus reuniones. Primero dile dónde está tu trabajo y dónde guardar las grabaciones.");

        // Carpeta de trabajo
        FrameworkElement workPath = _workFolder is null ? Ui.Text("Todavía no has elegido una carpeta.", 13, "Muted") : Ui.Selectable(_workFolder, 13);
        var pickWork = Ui.Btn(_workFolder is null ? "Elegir carpeta…" : "Cambiar…", () =>
        {
            var picked = Ui.PickFolder(this, "Elige tu carpeta de trabajo", _workFolder);
            if (picked is null) return;
            _workFolder = picked;
            ShowStep();
        }, _workFolder is null ? "BtnPrimary" : "Btn", Glyph.Folder);
        var work = Ui.Col(10,
            Ui.Text("Carpeta de trabajo", 13.5, bold: true),
            Ui.Muted("La carpeta del proyecto donde están tu bitácora, documentos y entregables.", 12.5),
            Ui.Grid("*,auto", "auto", workPath.VCenter(), pickWork.M(12, 0, 0, 0).At(1)),
            Ui.Notice("Acta solo lee esta carpeta: nunca crea, cambia ni borra nada dentro de ella.", "info"),
            _workFolder is null ? ExpectedContent() : FoundContent(_workFolder));
        col.Add(Ui.Card(work, 18), 22);

        // Carpeta de grabaciones
        var free = SystemInfo.FreeGb(_recordingsFolder);
        var pickRec = Ui.Btn("Cambiar…", () =>
        {
            var picked = Ui.PickFolder(this, "Elige dónde guardar las grabaciones", Directory.Exists(_recordingsFolder) ? _recordingsFolder : null);
            if (picked is null) return;
            _recordingsFolder = picked;
            ShowStep();
        }, glyph: Glyph.Folder);
        var rec = Ui.Col(10,
            Ui.Text("Carpeta de grabaciones", 13.5, bold: true),
            Ui.Muted("Aquí se guardan el video, el audio, las capturas y los clips de cada reunión (entre 150 MB y 1 GB por hora, según cuánto cambie la pantalla).", 12.5),
            Ui.Grid("*,auto", "auto", Ui.Selectable(_recordingsFolder, 13).VCenter(), pickRec.M(12, 0, 0, 0).At(1)),
            free is null ? null : Ui.Muted($"Espacio libre en esa unidad: {free:0.#} GB." + (free < 10 ? " Conviene tener al menos 10 GB." : ""), 12.5));
        col.Add(Ui.Card(rec, 18), 12);

        // Datos de la app
        var data = Ui.Col(8,
            Ui.Text("Datos de la app", 13.5, bold: true),
            Ui.Muted("El tablero, el historial del chat, las transcripciones, los ajustes y los componentes descargados quedan en esta carpeta de tu usuario. Nada se guarda en la carpeta de trabajo ni se sube a ningún sitio.", 12.5),
            Ui.Selectable(_services.Paths.Root, 13));
        col.Add(Ui.Card(data, 18), 12);
        return col;
    }

    private static UIElement ExpectedContent() => Ui.Muted(
        "Acta busca dentro: «contexto-proyecto.md», la carpeta «.bitacora» con entradas en Markdown, y documentos o entregables en Markdown, texto o PDF. Si falta alguno, igual funciona con lo que haya.", 12.5);

    private static UIElement FoundContent(string folder)
    {
        try
        {
            var hasContext = File.Exists(Path.Combine(folder, "contexto-proyecto.md"));
            var journal = Path.Combine(folder, ".bitacora");
            var entries = Directory.Exists(journal) ? Directory.EnumerateFiles(journal, "*.md", SearchOption.AllDirectories).Take(5000).Count() : -1;
            return Ui.Wrap(8,
                Ui.Chip(hasContext ? "contexto-proyecto.md" : "sin contexto-proyecto.md", hasContext ? "Ok" : "Muted", hasContext ? "OkSoft" : "Sunken", hasContext ? Glyph.Check : null),
                Ui.Chip(entries < 0 ? "sin carpeta .bitacora" : $".bitacora: {entries} {(entries == 1 ? "entrada" : "entradas")}", entries > 0 ? "Ok" : "Muted", entries > 0 ? "OkSoft" : "Sunken", entries > 0 ? Glyph.Check : null),
                !hasContext && entries <= 0 ? Ui.Chip("Se indexarán solo los documentos que haya", "Warn", "WarnSoft") : null);
        }
        catch (Exception ex)
        {
            return Ui.Notice("No se pudo leer la carpeta: " + ex.Message, "warn");
        }
    }

    private static bool IsInside(string path, string parent)
    {
        var p = Path.GetFullPath(path).TrimEnd('\\', '/') + "\\";
        var q = Path.GetFullPath(parent).TrimEnd('\\', '/') + "\\";
        return p.StartsWith(q, StringComparison.OrdinalIgnoreCase);
    }

    private bool SaveFolders()
    {
        if (_workFolder is null) return false;
        if (!Directory.Exists(_workFolder))
        {
            Dialogs.Error(this, $"La carpeta de trabajo ya no existe: {_workFolder}");
            return false;
        }
        // La carpeta de trabajo es de solo lectura: nada de la app puede quedar dentro de ella.
        if (IsInside(_recordingsFolder, _workFolder))
        {
            Dialogs.Error(this, "La carpeta de grabaciones no puede estar dentro de la carpeta de trabajo, porque Acta nunca escribe en la carpeta de trabajo. Elige otra ubicación.");
            return false;
        }
        if (IsInside(_services.Paths.Root, _workFolder))
        {
            Dialogs.Error(this, "Los datos de la app están dentro de la carpeta elegida. Elige como carpeta de trabajo la del proyecto, no una que contenga los datos de Acta.");
            return false;
        }
        if (!SystemInfo.CanWrite(_recordingsFolder, out var error))
        {
            Dialogs.Error(this, $"No se puede escribir en la carpeta de grabaciones ({_recordingsFolder}): {error}");
            return false;
        }
        _services.Settings.Update(s => { s.WorkFolder = _workFolder; s.RecordingsFolder = _recordingsFolder; });
        return true;
    }

    // ---------- Paso 2: componentes ----------

    private UIElement ComponentsStep()
    {
        var col = StepHeader("Equipo y componentes",
            "Acta revisa tu equipo y lo que ya tienes instalado, y reutiliza lo que funcione. Antes de descargar algo te muestra el tamaño y te pide confirmación.");
        col.Add(Host(_diagnostics), 22);
        _ = _diagnostics.RefreshAsync();
        return col;
    }

    // ---------- Paso 3: dispositivos ----------

    private UIElement DevicesStep()
    {
        var col = StepHeader("Dispositivos",
            "Elige con qué micrófono hablas, por dónde suena la app y qué se graba en las reuniones: la pantalla o ventana, tu voz y la voz de los demás.");
        _devices = new DevicesPanel(_services, applyDefaults: true);
        col.Add(_devices, 22);
        return col;
    }

    // ---------- Paso 4: pruebas ----------

    private UIElement TestsStep()
    {
        var col = StepHeader("Pruebas de funcionamiento",
            "Comprueba ahora que cada pieza funciona de verdad en este equipo. Si una prueba falla, vuelve al paso anterior que corresponda y repítela.");
        col.Add(Host(_tests), 22);
        return col;
    }

    // ---------- Paso 5: resumen ----------

    private bool _summaryRefreshRequested;

    private UIElement SummaryStep()
    {
        var col = StepHeader("Resumen", "Esto es lo que queda listo y lo que quedará limitado hasta que instales lo que falta.");
        if (!_summaryRefreshRequested)
        {
            // Se vuelve a comprobar una vez al llegar, para reflejar lo elegido en los pasos anteriores.
            _summaryRefreshRequested = true;
            _ = _diagnostics.RefreshAsync();
        }
        if (!_diagnostics.HasRun)
        {
            col.Add(Ui.Row(10, new ProgressBar { IsIndeterminate = true, Width = 140, VerticalAlignment = VerticalAlignment.Center }, Ui.Muted("Comprobando el equipo…", 13)), 22);
            return col;
        }

        var items = _diagnostics.Items;
        var blocking = items.Where(i => i.Required && i.State is not (CheckState.Ok or CheckState.Warning)).ToList();
        var limited = items.Where(i => !i.Required && i.State != CheckState.Ok).ToList();
        var ready = items.Where(i => i.State == CheckState.Ok || (i.Required && i.State == CheckState.Warning)).ToList();

        if (blocking.Count > 0)
        {
            var block = Ui.Col(8, Ui.Row(8, Ui.Icon(Glyph.Error, 15, "Danger"), Ui.Text("Falta lo indispensable", 14, bold: true)));
            foreach (var i in blocking) block.Add(Bullet(i.Title, i.Detail, "Danger"), 8);
            var folders = blocking.Any(i => i.Id is "carpeta-trabajo" or "carpeta-grabaciones");
            block.Add(Ui.Btn(folders ? "Ir a «Carpetas»" : "Ir a «Equipo y componentes»", () => Go(folders ? 0 : 1), glyph: Glyph.Back), 12);
            col.Add(Ui.Card(block, 18, "DangerSoft", null), 22);
        }

        if (limited.Count > 0)
        {
            var limitedBlock = Ui.Col(8,
                Ui.Row(8, Ui.Icon(Glyph.Warning, 15, "Warn"), Ui.Text($"Limitado por ahora ({limited.Count})", 14, bold: true)),
                Ui.Muted("Puedes terminar así. Estas funciones se activan cuando resuelvas lo que falta desde Ajustes › Diagnóstico.", 12.5));
            foreach (var i in limited)
                limitedBlock.Add(Bullet(i.Title, i.State == CheckState.Warning ? $"{i.Detail} Afecta a: {i.Features}" : "Sin esto no tendrás: " + i.Features, "Warn"), 8);
            col.Add(Ui.Card(limitedBlock, 18), blocking.Count > 0 ? 12 : 22);
        }

        var readyBlock = Ui.Col(8, Ui.Row(8, Ui.Icon(Glyph.Ok, 15, "Ok"), Ui.Text($"Listo ({ready.Count})", 14, bold: true)));
        foreach (var i in ready) readyBlock.Add(Bullet(i.Title, i.Detail, i.State == CheckState.Warning ? "Warn" : "Ok"), 8);
        col.Add(Ui.Card(readyBlock, 18), blocking.Count + limited.Count > 0 ? 12 : 22);

        var testsBlock = Ui.Col(8, Ui.Row(8, Ui.Icon(Glyph.Play, 14, "Accent"), Ui.Text("Pruebas", 14, bold: true)));
        foreach (var (id, title) in FunctionalTestsPanel.Tests)
        {
            if (_tests.Results.TryGetValue(id, out var result)) testsBlock.Add(Bullet(title, result.Summary, result.Ok ? "Ok" : "Danger"), 8);
            else testsBlock.Add(Bullet(title, "No se probó.", "Faint"), 8);
        }
        if (_tests.Results.Count < FunctionalTestsPanel.Tests.Count)
            testsBlock.Add(Ui.Ghost("Volver a las pruebas", () => Go(3), Glyph.Back), 8);
        col.Add(Ui.Card(testsBlock, 18), 12);

        col.Add(Ui.Muted("Después de terminar puedes repetir el diagnóstico, instalar componentes y cambiar carpetas o dispositivos en Ajustes. Una vez descargados los modelos, el asistente local, la voz y la transcripción funcionan sin conexión.", 12.5), 16);
        return col;
    }

    private static Grid Bullet(string title, string detail, string brush)
    {
        var dot = new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Background = Ui.B(brush), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(4, 6, 12, 0) };
        return Ui.Grid("auto,*", "auto", dot, Ui.Col(1, Ui.Text(title, 13, bold: true), Ui.Muted(detail, 12.5)).At(1));
    }
}
