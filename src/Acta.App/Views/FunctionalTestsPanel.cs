using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Acta.Core;
using Acta.Core.Setup;
using Acta.Core.Voice;

namespace Acta.App.Views;

/// <summary>
/// Pruebas de funcionamiento real: una respuesta de Ollama, una frase con la voz local, una
/// transcripción en español y una grabación corta de pantalla, micrófono y audio de la llamada.
/// </summary>
public sealed class FunctionalTestsPanel : UserControl
{
    public const string Ollama = "ollama", Voice = "voz", Transcription = "transcripcion", Recording = "grabacion";

    private static readonly (string Id, string Title)[] Catalog =
    [
        (Ollama, "Respuesta del asistente local"), (Voice, "Voz local"), (Transcription, "Transcripción en español"), (Recording, "Grabación de prueba"),
    ];

    private readonly ActaServices _services;
    private readonly Dictionary<string, FunctionalTest> _results = [];
    private readonly Dictionary<string, ContentControl> _resultHosts = [];
    private readonly List<Button> _buttons = [];
    private bool _running;

    public FunctionalTestsPanel(ActaServices services)
    {
        _services = services;
        var list = new StackPanel();

        list.Add(TestCard(Ollama, Glyph.Chat, Catalog[0].Title,
            "Le pide a Ollama una respuesta corta con el modelo elegido. La primera vez puede tardar mientras el modelo se carga en memoria.",
            ("Probar respuesta", () => RunAsync(Ollama, "Esperando la respuesta de Ollama…", () => _services.Setup.TestOllamaAsync()))));

        list.Add(TestCard(Voice, Glyph.Volume, Catalog[1].Title,
            "Lee una frase en voz alta por la salida de audio elegida. Sube el volumen para comprobar que se oye.",
            ("Decir una frase", () => RunAsync(Voice, "Reproduciendo la frase…", () => _services.Setup.TestVoiceAsync()))), 10);

        list.Add(TestCard(Transcription, Glyph.Mic, Catalog[2].Title,
            $"Transcribe una muestra en español («{SetupService.TestPhrase}») generada con la voz local, o lo que digas al micrófono durante 5 segundos.",
            ("Transcribir la muestra", () => RunAsync(Transcription, "Transcribiendo la muestra…", () => _services.Setup.TestTranscriptionAsync())),
            ("Probar con mi voz (5 s)", TranscribeMyVoiceAsync)), 10);

        list.Add(TestCard(Recording, Glyph.Record, Catalog[3].Title,
            "Graba 6 segundos de la pantalla o ventana elegida, tu micrófono y el audio de la llamada. Habla y deja sonando algo (un video, una llamada de prueba) mientras dura.",
            ("Grabar 6 segundos", RecordAsync)), 10);

        Content = list;
    }

    /// <summary>Resultados de las pruebas hechas en esta sesión, por identificador (ollama, voz, transcripcion, grabacion).</summary>
    public IReadOnlyDictionary<string, FunctionalTest> Results => _results;
    public static IReadOnlyList<(string Id, string Title)> Tests => Catalog;
    public event Action? Updated;

    private Border TestCard(string id, string glyph, string title, string description, params (string Label, Func<Task> Run)[] actions)
    {
        var host = new ContentControl { Focusable = false };
        _resultHosts[id] = host;
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        for (var i = 0; i < actions.Length; i++)
        {
            var (label, run) = actions[i];
            var b = Ui.AsyncBtn(label, run, i == 0 ? "BtnPrimary" : "Btn", i == 0 ? Glyph.Play : null);
            b.Margin = new Thickness(0, 0, 8, 6);
            _buttons.Add(b);
            buttons.Children.Add(b);
        }
        var icon = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(8), Background = Ui.B("AccentSoft"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 14, 0),
            Child = new TextBlock { Text = glyph, FontFamily = Ui.Font("IconFont"), FontSize = 16, Foreground = Ui.B("Accent"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var body = Ui.Col(4, Ui.Text(title, 13.5, bold: true), Ui.Muted(description, 12.5), buttons, host);
        return Ui.Card(Ui.Grid("auto,*", "auto", icon, body.At(1)), 16);
    }

    /// <summary>Solo una prueba a la vez: comparten micrófono, altavoces y procesador.</summary>
    private bool Begin(string id, string busyText)
    {
        if (_running) return false;
        _running = true;
        foreach (var b in _buttons) b.IsEnabled = false;
        ShowBusy(id, busyText);
        return true;
    }

    private void End()
    {
        _running = false;
        // AsyncBtn reactiva su propio botón; aquí se reactivan los demás.
        foreach (var b in _buttons) b.IsEnabled = true;
    }

    private void ShowBusy(string id, string text) =>
        _resultHosts[id].Content = Ui.Row(10, new ProgressBar { IsIndeterminate = true, Width = 120, VerticalAlignment = VerticalAlignment.Center }, Ui.Muted(text, 12.5).VCenter()).M(0, 4);

    private void ShowResult(string id, FunctionalTest test, UIElement? extra = null)
    {
        _results[id] = test;
        var col = Ui.Col(6, Ui.Notice(test.Summary, test.Ok ? "ok" : "error"));
        if (!string.IsNullOrWhiteSpace(test.Detail))
            col.Add(Ui.Card(Ui.Selectable(test.Detail, 12.5), 10, "Paper"), 6);
        col.Add(extra, 6);
        _resultHosts[id].Content = col.M(0, 2);
        Updated?.Invoke();
    }

    private async Task RunAsync(string id, string busyText, Func<Task<FunctionalTest>> test)
    {
        if (!Begin(id, busyText)) return;
        try
        {
            FunctionalTest result;
            try { result = await test(); }
            catch (Exception ex)
            {
                Log.Error($"Prueba «{id}»", ex);
                result = new FunctionalTest(false, "La prueba falló.", ex.Message);
            }
            ShowResult(id, result);
        }
        finally { End(); }
    }

    private async Task TranscribeMyVoiceAsync()
    {
        if (!_services.Transcriber.IsReady)
        {
            ShowResult(Transcription, new FunctionalTest(false, "Falta el modelo de transcripción.", "Descárgalo en el paso de componentes (Voz › Modelo de transcripción en español)."));
            return;
        }
        if (!Begin(Transcription, "Habla ahora: grabando 5 segundos…")) return;
        var wav = _services.Paths.NewTempFile(".wav");
        using var mic = new MicRecorder();
        try
        {
            FunctionalTest result;
            try
            {
                mic.Start(_services.Settings.Current.MicDeviceId);
                for (var left = 5; left > 0; left--)
                {
                    ShowBusy(Transcription, $"Habla ahora ({mic.DeviceName}): quedan {left} s…");
                    await Task.Delay(1000);
                }
                var peak = mic.Peak;
                var file = mic.Stop(wav);
                if (file is null) result = new FunctionalTest(false, "El micrófono no entregó audio.", "Revisa el micrófono elegido en Dispositivos y el permiso de micrófono de Windows.");
                else if (peak < 0.01f) result = new FunctionalTest(false, "El micrófono grabó, pero casi en silencio.", "Acércate al micrófono o revisa que no esté silenciado.");
                else
                {
                    ShowBusy(Transcription, "Transcribiendo lo que dijiste…");
                    result = await _services.Setup.TranscribeSampleAsync(file, null);
                    if (result.Ok) result = result with { Summary = "Esto es lo que se entendió. " + result.Summary };
                }
            }
            catch (Exception ex)
            {
                Log.Error("Prueba de transcripción con micrófono", ex);
                result = new FunctionalTest(false, "No se pudo grabar con el micrófono.", ex.Message);
            }
            ShowResult(Transcription, result);
        }
        finally
        {
            try { System.IO.File.Delete(wav); } catch { }
            End();
        }
    }

    private async Task RecordAsync()
    {
        if (!Begin(Recording, "Grabando 6 segundos: habla y deja sonando algo…")) return;
        var started = DateTime.Now;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) =>
        {
            var left = 6 - (int)(DateTime.Now - started).TotalSeconds;
            ShowBusy(Recording, left > 0 ? $"Grabando: quedan {left} s. Habla y deja sonando algo…" : "Guardando el video y el audio…");
        };
        timer.Start();
        try
        {
            FunctionalTest test;
            Core.Capture.RecordingResult? result = null;
            try { (test, result) = await _services.Setup.TestRecordingAsync(6); }
            catch (Exception ex)
            {
                Log.Error("Grabación de prueba", ex);
                test = new FunctionalTest(false, "No se pudo hacer la grabación de prueba.", ex.Message);
            }
            timer.Stop();

            UIElement? extra = null;
            if (result is not null)
            {
                var tracks = Ui.Wrap(8,
                    TrackChip("Pantalla", result.VideoPath is not null, result.VideoPath is not null ? "grabada" : "sin video"),
                    TrackChip("Tu micrófono", result.MicRecorded && result.MicPeak > 0.02f, !result.MicRecorded ? "no se grabó" : result.MicPeak > 0.02f ? "se oyó tu voz" : "en silencio"),
                    TrackChip("Audio de la llamada", result.CallRecorded && result.CallPeak > 0.004f, !result.CallRecorded ? "no se grabó" : result.CallPeak > 0.004f ? "se oyó sonido" : "no sonaba nada"));
                var file = test.FilePath;
                var open = file is null || !System.IO.File.Exists(file) ? null : Ui.Row(8,
                    Ui.Btn("Reproducir la grabación", () => Ui.OpenExternal(file), glyph: Glyph.Play),
                    Ui.Ghost("Mostrar el archivo", () => Ui.RevealInExplorer(file), Glyph.Folder));
                extra = Ui.Col(8, tracks, open, Ui.Muted("Al reproducirla deberías oír tu voz y el sonido que estaba sonando. La grabación de prueba se reemplaza cada vez.", 12));
            }
            ShowResult(Recording, test, extra);
        }
        finally
        {
            timer.Stop();
            End();
        }
    }

    private static Border TrackChip(string name, bool good, string state) =>
        Ui.Chip($"{name}: {state}", good ? "Ok" : "Warn", good ? "OkSoft" : "WarnSoft", good ? Glyph.Check : Glyph.Warning);
}
