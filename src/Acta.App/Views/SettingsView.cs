using System.IO;
using System.Windows;
using System.Windows.Controls;
using Acta.Core;
using Acta.Core.Ai;
using Acta.Core.Data;
using Acta.Core.Setup;
using Acta.Core.Voice;

namespace Acta.App.Views;

/// <summary>Ajustes: dispositivos de entrada y salida, asistente y voz, carpetas y diagnóstico.</summary>
public sealed class SettingsView : UserControl
{
    private static readonly (string Id, string Label)[] Sections =
        [("dispositivos", "Dispositivos"), ("asistente", "Asistente y voz"), ("carpetas", "Carpetas"), ("diagnostico", "Diagnóstico")];

    private readonly MainWindow _shell;
    private readonly ActaServices _services;
    private readonly Dictionary<string, RadioButton> _segments = [];
    private readonly ScrollViewer _scroll;
    private DiagnosticsPanel? _diagnostics;
    private FunctionalTestsPanel? _tests;
    private string _section = "dispositivos";
    private int _assistantVersion;

    public SettingsView(MainWindow shell)
    {
        _shell = shell;
        _services = shell.Services;

        var segments = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (id, label) in Sections)
        {
            var segment = Ui.Segment(label, "ajustes", id == _section, () => { if (_section != id) { _section = id; Render(); } });
            _segments[id] = segment;
            segments.Children.Add(segment);
        }
        var header = new Border
        {
            Padding = new Thickness(24, 22, 24, 0), BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(0, 0, 0, 1),
            Child = Ui.Col(10, Ui.Title("Ajustes"), segments),
        };
        _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Padding = new Thickness(24, 20, 24, 24) };
        var dock = new DockPanel();
        dock.Children.Add(header.Docked(Dock.Top));
        dock.Children.Add(_scroll);
        Content = dock;
    }

    private AppSettings Settings => _services.Settings.Current;

    /// <summary>Se llama al entrar en Ajustes: vuelve a leer dispositivos, modelos y estado.</summary>
    public void OnShown() => Render();

    /// <summary>Abre una sección: "dispositivos", "asistente", "carpetas" o "diagnostico".</summary>
    public void ShowSection(string section)
    {
        if (!_segments.TryGetValue(section, out var segment)) return;
        _section = section;
        if (segment.IsChecked != true) segment.IsChecked = true; // no vuelve a pintar: _section ya coincide
        Render();
    }

    private void Render()
    {
        FrameworkElement content = _section switch
        {
            "asistente" => AssistantSection(),
            "carpetas" => FoldersSection(),
            "diagnostico" => DiagnosticsSection(),
            _ => DevicesSection(),
        };
        _scroll.Content = Capped(content, 820);
        _scroll.ScrollToTop();
    }

    /// <summary>Ocupa el ancho disponible hasta un máximo, alineado a la izquierda.</summary>
    private static Grid Capped(UIElement element, double maxWidth)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = maxWidth });
        grid.Children.Add(element);
        return grid;
    }

    private static Border SectionCard(string title, string? subtitle, params UIElement?[] children)
    {
        var body = Ui.Col(3, Ui.Text(title, 13.5, bold: true), subtitle is null ? null : Ui.Muted(subtitle, 12.5));
        foreach (var child in children) body.Add(child, 12);
        return Ui.Card(body, 16);
    }

    private static Border Host(FrameworkElement panel)
    {
        if (panel.Parent is Border previous) previous.Child = null;
        return new Border { Child = panel };
    }

    // ---------- Dispositivos ----------

    private FrameworkElement DevicesSection()
    {
        var devices = new DevicesPanel(_services);
        int[] rates = [5, 10, 15, 30];
        var fps = Ui.Combo(rates, r => r switch
        {
            5 => "5 imágenes por segundo (archivos más pequeños)",
            10 => "10 imágenes por segundo (recomendado para pantallas compartidas)",
            15 => "15 imágenes por segundo",
            _ => "30 imágenes por segundo (movimiento fluido; archivos más grandes)",
        }, r => r == (rates.Contains(Settings.Fps) ? Settings.Fps : 10), r => _services.Settings.Update(s => s.Fps = r));
        var quality = SectionCard("Fluidez del video", "Afecta al tamaño de las grabaciones y al uso del procesador mientras se graba.",
            Ui.Field("Imágenes por segundo", Capped(fps, 520)));
        return Ui.Col(14,
            Ui.Muted("Los cambios se guardan al momento y se usan en la próxima grabación, dictado o respuesta en voz alta.", 12.5),
            devices, quality);
    }

    // ---------- Asistente y voz ----------

    private FrameworkElement AssistantSection()
    {
        var version = ++_assistantVersion;

        // Ollama
        var ollamaState = new ContentControl { Focusable = false, Content = Ui.Muted("Comprobando si Ollama responde…", 12.5) };
        var modelHost = new ContentControl { Focusable = false };
        var url = Ui.Input(Settings.OllamaUrl, "http://127.0.0.1:11434");
        var saveUrl = Ui.Btn("Guardar y comprobar", () =>
        {
            var value = url.Text.Trim().TrimEnd('/');
            if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
            {
                Dialogs.Error(Window.GetWindow(this), "La dirección de Ollama debe ser como http://127.0.0.1:11434");
                return;
            }
            _services.Settings.Update(s => s.OllamaUrl = value);
            Render();
        }, glyph: Glyph.Refresh);
        var ollama = SectionCard("Asistente local (Ollama)",
            "Redacta las respuestas del chat, los resúmenes de reuniones y los borradores de mensajes. Sin Ollama, el chat muestra los extractos encontrados y los resúmenes se hacen con reglas simples.",
            Ui.Field("Dirección de Ollama", Capped(Ui.Grid("*,auto", "auto", url, saveUrl.M(8, 0, 0, 0).At(1)), 620),
                "Normalmente no hace falta cambiarla. Ollama se ejecuta en este mismo equipo."),
            ollamaState, modelHost);
        _ = LoadOllamaAsync(version, ollamaState, modelHost);

        // Transcripción
        var installed = _services.Transcriber.InstalledModels();
        UIElement whisperBody;
        if (installed.Count == 0)
            whisperBody = Ui.Notice("No hay ningún modelo de transcripción descargado. Sin él no funcionan el dictado, las preguntas por voz ni la transcripción de reuniones.", "warn",
                Ui.Btn("Ir a Diagnóstico", () => ShowSection("diagnostico"), glyph: Glyph.Download));
        else
        {
            var activeFile = Path.GetFileName(_services.Transcriber.ActiveModelPath());
            var combo = Ui.Combo(installed, WhisperLabel, f => f == activeFile, f =>
            {
                _services.Settings.Update(s => s.WhisperModel = f);
                _services.Transcriber.Unload();
                _shell.Toast("Modelo de transcripción cambiado. Se usará en el próximo dictado o reunión.", "ok");
            });
            whisperBody = Ui.Field("Modelo en uso", Capped(combo, 620),
                "Los modelos más grandes entienden mejor, pero tardan más. Puedes descargar otros en Diagnóstico.");
        }
        var whisper = SectionCard("Transcripción (whisper.cpp)", "Convierte en texto lo que dictas y lo que se dice en las reuniones. Funciona sin conexión.", whisperBody);

        // Voz
        var voices = _services.Speech.AvailableVoices();
        var activeVoice = _services.Speech.ActiveVoice();
        UIElement voiceBody;
        if (voices.Count == 0)
            voiceBody = Ui.Notice("No hay ninguna voz en español. El chat de texto funciona igual; para oír las respuestas instala una voz en Diagnóstico.", "warn",
                Ui.Btn("Ir a Diagnóstico", () => ShowSection("diagnostico"), glyph: Glyph.Download));
        else
        {
            var combo = Ui.Combo(voices, v => v.Display, v => activeVoice is not null && v.Engine == activeVoice.Engine && v.Id == activeVoice.Id,
                v => _services.Settings.Update(s => { s.TtsEngine = v.Engine; s.TtsVoice = v.Id; }));
            var test = Ui.AsyncBtn("Probar voz", async () =>
            {
                _services.Speech.Stop();
                await _services.Speech.SpeakAsync("Hola, soy la voz de Acta. Así sonarán las respuestas.");
            }, glyph: Glyph.Volume);
            voiceBody = Ui.Col(12,
                Ui.Field("Voz", Capped(Ui.Grid("*,auto", "auto", combo, test.M(8, 0, 0, 0).At(1)), 620), "Las voces de Windows y las de Piper funcionan sin conexión."),
                Ui.Check("Leer las respuestas del chat en voz alta", Settings.SpeakAnswers, v => _services.Settings.Update(s => s.SpeakAnswers = v)));
        }
        var voice = SectionCard("Voz del asistente", "Se oye por la salida elegida en Dispositivos. Siempre puedes pausar la lectura desde el chat.", voiceBody);

        return Ui.Col(14, ollama, whisper, voice, ClaudeCard());
    }

    private static string WhisperLabel(string file)
    {
        var known = Transcriber.Catalog.FirstOrDefault(m => m.File == file);
        return known is null ? file : $"{known.Label} · {TimeFormat.Bytes(known.Bytes)} ({file})";
    }

    private async Task LoadOllamaAsync(int version, ContentControl state, ContentControl modelHost)
    {
        string? ollamaVersion = null;
        List<OllamaModel> models = [];
        try
        {
            ollamaVersion = await _services.Ollama.VersionAsync();
            if (ollamaVersion is not null) models = await _services.Ollama.ModelsAsync();
        }
        catch (Exception ex) { Log.Warn("Ajustes, estado de Ollama: " + ex.Message); }
        if (version != _assistantVersion) return; // la sección se volvió a pintar mientras tanto

        if (ollamaVersion is null)
        {
            var installed = OllamaClient.FindExe() is not null;
            state.Content = Ui.Notice(installed
                    ? $"Ollama está instalado, pero no responde en {Settings.OllamaUrl}. Puedes iniciarlo desde Diagnóstico."
                    : "Ollama no está instalado. Puedes instalarlo desde Diagnóstico; mientras tanto el chat responde con extractos.",
                "warn", Ui.Btn("Ir a Diagnóstico", () => ShowSection("diagnostico"), glyph: Glyph.Open));
            modelHost.Content = null;
            return;
        }

        state.Content = Ui.Notice($"Ollama responde (versión {ollamaVersion}).", "ok");
        var ram = _services.Setup.System.RamGb;
        if (models.Count == 0)
        {
            modelHost.Content = Ui.Notice("Ollama no tiene ningún modelo descargado.", "warn", Ui.Btn("Ir a Diagnóstico", () => ShowSection("diagnostico"), glyph: Glyph.Download));
            return;
        }
        var combo = Ui.Combo(models.OrderBy(m => m.Bytes), m =>
                $"{m.Name} · {TimeFormat.Bytes(m.Bytes)}" + (ModelAdvisor.Fits(m.Bytes, ram) ? "" : " (grande para la memoria de este equipo)"),
            m => m.Name == Settings.ChatModel, m =>
            {
                _services.Settings.Update(s => s.ChatModel = m.Name);
                _shell.Toast($"El asistente usará {m.Name}.", "ok");
            });
        modelHost.Content = Ui.Field("Modelo de chat", Capped(combo, 620),
            string.IsNullOrEmpty(Settings.ChatModel)
                ? "Aún no hay un modelo elegido: elige uno de la lista."
                : $"Para {ram:0.#} GB de memoria se recomienda {ModelAdvisor.Recommend(ram).Name}. Puedes descargar otros en Diagnóstico.");
    }

    private Border ClaudeCard()
    {
        var path = ClaudeCli.Find();
        var state = path is null
            ? Ui.Notice("No se encontró el comando «claude» en este equipo. Las consultas siguen funcionando: la app copia la pregunta y tú la pegas donde uses Claude.", "info",
                Ui.Btn("Ver instalación oficial", () => Ui.OpenExternal("https://code.claude.com/docs/en/setup"), glyph: Glyph.Open))
            : Ui.Notice($"Claude Code encontrado en {path}.", "ok");
        return SectionCard("Claude Code (opcional)",
            "«Consultar a Claude» y «Analizar con Claude» preparan la pregunta o el paquete de la reunión para que lo revises; tú lo copias a Claude Code y pegas la respuesta de vuelta.",
            state,
            Ui.Muted("Acta no usa ninguna API de pago ni guarda credenciales: Claude se usa con tu propia cuenta, en tu terminal, y solo cuando tú lo decides. El historial del chat de Acta no se comparte con esas sesiones.", 12.5));
    }

    // ---------- Carpetas ----------

    private static bool IsInside(string path, string parent)
    {
        var p = Path.GetFullPath(path).TrimEnd('\\', '/') + "\\";
        var q = Path.GetFullPath(parent).TrimEnd('\\', '/') + "\\";
        return p.StartsWith(q, StringComparison.OrdinalIgnoreCase);
    }

    private FrameworkElement FoldersSection()
    {
        var owner = Window.GetWindow(this);
        var workFolder = Settings.WorkFolder;
        var recordings = Settings.RecordingsFolder ?? AppPaths.DefaultRecordingsFolder();

        // Carpeta de trabajo
        var indexed = 0;
        var sessions = 0;
        try { indexed = _services.Indexer.WorkFileCount(); sessions = _services.Indexer.SessionCount(); } catch { }
        var changeWork = Ui.AsyncBtn("Cambiar…", async () =>
        {
            var picked = Ui.PickFolder(owner, "Elige tu carpeta de trabajo", workFolder);
            if (picked is null || string.Equals(picked, workFolder, StringComparison.OrdinalIgnoreCase)) return;
            if (IsInside(recordings, picked) || IsInside(_services.Paths.Root, picked))
            {
                Dialogs.Error(owner, "Esa carpeta contiene las grabaciones o los datos de Acta. La carpeta de trabajo es de solo lectura, así que nada de la app puede estar dentro de ella.");
                return;
            }
            _services.Settings.Update(s => s.WorkFolder = picked);
            var stats = await _services.Indexer.StartAsync(picked);
            _shell.Toast($"Carpeta de trabajo cambiada: {stats.Total} archivos indexados. El tablero y las reuniones se conservan.", "ok");
            Render();
        }, glyph: Glyph.Folder);
        var rescan = Ui.AsyncBtn("Volver a leer ahora", async () =>
        {
            var stats = await _services.Indexer.ScanAsync();
            _shell.Toast(stats.AnyChange ? $"Índice actualizado: {stats.Added} nuevos, {stats.Updated} modificados, {stats.Removed} quitados." : "El índice ya estaba al día.", "ok");
            Render();
        }, glyph: Glyph.Refresh, tip: "La app ya detecta los cambios sola; esto fuerza una lectura completa");
        var work = SectionCard("Carpeta de trabajo", "De aquí se leen el contexto del proyecto, la bitácora, los documentos y los entregables.",
            workFolder is null ? Ui.Notice("No hay carpeta de trabajo elegida.", "warn") : Ui.Selectable(workFolder, 13),
            Ui.Notice($"Solo lectura: Acta nunca crea, cambia ni borra nada en esta carpeta. Ahora hay {indexed} archivos indexados.", "info"),
            Ui.Wrap(8, changeWork, workFolder is null ? null : rescan, workFolder is null ? null : Ui.Ghost("Abrir en el Explorador", () => Ui.RevealInExplorer(workFolder), Glyph.Open)));

        // Conversaciones de Claude Code
        var readSessions = Ui.Check("Leer también las conversaciones de Claude Code de esta carpeta", Settings.ReadClaudeSessions, async v =>
        {
            _services.Settings.Update(s => s.ReadClaudeSessions = v);
            _services.Indexer.IncludeClaudeSessions = v;
            if (workFolder is not null) await _services.Indexer.StartAsync(workFolder);
            _shell.Toast(v ? $"Conversaciones de Claude Code leídas: {_services.Indexer.SessionCount()}." : "Las conversaciones de Claude Code ya no se leen y se quitaron del índice.", "ok");
            Render();
        });
        var claude = SectionCard("Conversaciones de Claude Code", "Lo que le pediste a Claude Code en esta carpeta y lo que respondió, para que el chat pueda buscarlo y citarlo aunque no esté en la bitácora.",
            readSessions,
            Ui.Notice(Settings.ReadClaudeSessions
                ? (sessions == 0 ? "No encontré conversaciones de Claude Code para esta carpeta en este equipo." : sessions == 1 ? "Hay 1 conversación leída." : $"Hay {sessions} conversaciones leídas.") +
                  " Se leen de tu perfil de Windows (.claude\\projects), en solo lectura; no se copian ni salen de este equipo. No se leen los resultados de las herramientas ni los subagentes."
                : "Desactivado: el chat solo busca en la carpeta de trabajo, las reuniones y las aclaraciones guardadas.", "info"));

        // Grabaciones
        long used = 0;
        try { used = _services.Storage.TotalUsage(); } catch (Exception ex) { Log.Warn("Espacio usado: " + ex.Message); }
        var free = SystemInfo.FreeGb(recordings);
        var changeRec = Ui.Btn("Cambiar…", () =>
        {
            var picked = Ui.PickFolder(owner, "Elige dónde guardar las grabaciones", Directory.Exists(recordings) ? recordings : null);
            if (picked is null) return;
            if (workFolder is not null && IsInside(picked, workFolder))
            {
                Dialogs.Error(owner, "La carpeta de grabaciones no puede estar dentro de la carpeta de trabajo, porque Acta nunca escribe en la carpeta de trabajo.");
                return;
            }
            if (!SystemInfo.CanWrite(picked, out var error))
            {
                Dialogs.Error(owner, $"No se puede escribir en {picked}: {error}");
                return;
            }
            _services.Settings.Update(s => s.RecordingsFolder = picked);
            _shell.Toast("Las próximas grabaciones se guardarán en la carpeta nueva. Las anteriores siguen donde estaban.", "ok");
            Render();
        }, glyph: Glyph.Folder);
        var rec = SectionCard("Carpeta de grabaciones", "Video, audio, capturas y clips de cada reunión, cada una en su propia subcarpeta.",
            Ui.Selectable(recordings, 13),
            Ui.Wrap(8,
                Ui.Chip($"Usado por las reuniones: {TimeFormat.Bytes(used)}", "Ink", "Sunken"),
                free is null ? null : Ui.Chip($"Libre en la unidad: {free:0.#} GB", free < 10 ? "Warn" : "Ink", free < 10 ? "WarnSoft" : "Sunken")),
            Ui.Muted("Para liberar espacio, abre una reunión y borra su video o su audio: la transcripción, el resumen y las capturas que elijas se conservan.", 12.5),
            Ui.Wrap(8, changeRec, Ui.Ghost("Abrir en el Explorador", () => { Directory.CreateDirectory(recordings); Ui.RevealInExplorer(recordings); }, Glyph.Open)));

        // Datos de la app
        var data = SectionCard("Datos de la app", "Tablero, historial del chat, transcripciones, aclaraciones guardadas, ajustes y componentes descargados. Quedan solo en este equipo.",
            Ui.Selectable(_services.Paths.Root, 13),
            Ui.Wrap(8,
                Ui.Btn("Abrir carpeta de datos", () => Ui.RevealInExplorer(_services.Paths.Root), glyph: Glyph.Open),
                Ui.Btn("Abrir registros", () => { Directory.CreateDirectory(_services.Paths.Logs); Ui.RevealInExplorer(_services.Paths.Logs); }, glyph: Glyph.Document, tip: "Archivos de registro para diagnosticar problemas")));

        return Ui.Col(14, work, claude, rec, data);
    }

    // ---------- Diagnóstico ----------

    private FrameworkElement DiagnosticsSection()
    {
        _diagnostics ??= new DiagnosticsPanel(_services);
        _tests ??= new FunctionalTestsPanel(_services);
        _ = _diagnostics.RefreshAsync();
        return Ui.Col(0,
            Ui.Muted("Comprueba de nuevo el equipo, instala lo que falte y prueba que cada pieza funciona. Nada se descarga sin que lo confirmes.", 12.5),
            Host(_diagnostics).M(0, 16, 0, 0),
            Ui.Col(2, Ui.H2("Pruebas de funcionamiento"), Ui.Muted("Úsalas después de instalar o cambiar algo.", 12)).M(0, 26, 0, 10),
            Host(_tests));
    }
}
