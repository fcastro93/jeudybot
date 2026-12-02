using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Acta.Core;
using Acta.Core.Capture;
using Acta.Core.Voice;

namespace Acta.App.Views;

/// <summary>
/// Dispositivos que usa la app: micrófono (tu voz), salida de audio de la app, de dónde se toma el
/// audio de la llamada (la voz de los demás) y qué pantalla o ventana se graba.
/// </summary>
public sealed class DevicesPanel : UserControl
{
    private readonly ActaServices _services;
    private readonly bool _applyDefaults;
    private readonly DispatcherTimer _meterTimer = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private MicRecorder? _meter;
    private ProgressBar? _micBar;
    private TextBlock? _micResult;
    private Button? _micTest;
    private DateTime _meterStarted;
    private float _meterPeak;

    /// <param name="applyDefaults">
    /// En el asistente inicial: si aún no se eligió qué grabar, deja elegida la pantalla principal
    /// para que el usuario la vea y la confirme o la cambie.
    /// </param>
    public DevicesPanel(ActaServices services, bool applyDefaults = false)
    {
        _services = services;
        _applyDefaults = applyDefaults;
        _meterTimer.Tick += (_, _) => OnMeterTick();
        Unloaded += (_, _) => StopMeter(null);
        Rebuild();
    }

    /// <summary>Se avisa cuando el usuario cambia cualquier dispositivo.</summary>
    public event Action? Changed;

    private AppSettings Settings => _services.Settings.Current;

    private void Save(Action<AppSettings> change)
    {
        _services.Settings.Update(change);
        Changed?.Invoke();
    }

    /// <summary>Reconstruye después de que el desplegable termine de cerrarse (no durante su propio evento).</summary>
    private void Later(Action action) => Dispatcher.BeginInvoke(action, DispatcherPriority.Background);

    /// <summary>Vuelve a leer los dispositivos, ventanas y aplicaciones disponibles.</summary>
    public void Rebuild()
    {
        StopMeter(null);
        if (_applyDefaults && Settings.VideoSource is null && CaptureSources.Monitors() is { Count: > 0 } monitors)
            _services.Settings.Update(s => s.VideoSource = CaptureSources.ToSetting(monitors.FirstOrDefault(m => m.Primary) ?? monitors[0]));

        var mics = CaptureSources.Microphones();
        var outputs = CaptureSources.Outputs();

        var refresh = Ui.Btn("Actualizar listas", Rebuild, glyph: Glyph.Refresh, tip: "Vuelve a leer micrófonos, salidas, ventanas y aplicaciones abiertas");
        var header = Ui.Grid("*,auto", "auto",
            Ui.Muted("Si conectas unos auriculares o abres la aplicación de la reunión después de entrar aquí, pulsa «Actualizar listas».", 12.5).VCenter(),
            refresh.M(12, 0, 0, 0).At(1));

        Content = Ui.Col(14, header, MicCard(mics), OutputCard(outputs), CallCard(outputs), VideoCard());
    }

    private static Border SectionCard(string glyph, string title, string subtitle, params UIElement?[] children)
    {
        var icon = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(8), Background = Ui.B("AccentSoft"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 14, 0),
            Child = new TextBlock { Text = glyph, FontFamily = Ui.Font("IconFont"), FontSize = 16, Foreground = Ui.B("Accent"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var body = Ui.Col(3, Ui.Text(title, 13.5, bold: true), Ui.Muted(subtitle, 12.5));
        foreach (var child in children) body.Add(child, 12);
        return Ui.Card(Ui.Grid("auto,*", "auto", icon, body.At(1)), 16);
    }

    /// <summary>Ocupa el ancho disponible hasta un máximo, alineado a la izquierda.</summary>
    private static Grid Capped(UIElement element, double maxWidth)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = maxWidth });
        grid.Children.Add(element);
        return grid;
    }

    private sealed record DeviceChoice(string? Id, string Label);

    private static List<DeviceChoice> DeviceChoices(List<AudioDevice> devices, string? savedId)
    {
        var defaultName = devices.FirstOrDefault(d => d.IsDefault)?.Name ?? devices.FirstOrDefault()?.Name;
        var list = new List<DeviceChoice> { new(null, defaultName is null ? "Predeterminado de Windows" : $"Predeterminado de Windows ({defaultName})") };
        list.AddRange(devices.Select(d => new DeviceChoice(d.Id, d.Name)));
        if (savedId is not null && devices.All(d => d.Id != savedId)) list.Add(new DeviceChoice(savedId, "Dispositivo elegido antes (no conectado ahora)"));
        return list;
    }

    // ---------- Micrófono ----------

    private Border MicCard(List<AudioDevice> mics)
    {
        var combo = Ui.Combo(DeviceChoices(mics, Settings.MicDeviceId), c => c.Label, c => c.Id == Settings.MicDeviceId, c =>
        {
            StopMeter(null);
            Save(s => s.MicDeviceId = c.Id);
        });
        _micBar = new ProgressBar { Minimum = 0, Maximum = 1, Width = 220, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        _micResult = Ui.Muted("", 12.5);
        _micResult.VerticalAlignment = VerticalAlignment.Center;
        _micTest = Ui.Btn("Probar micrófono", ToggleMeter, glyph: Glyph.Mic);
        var test = Ui.Wrap(12, _micTest, _micBar, _micResult);
        UIElement? problem = null;
        if (mics.Count == 0)
            problem = Ui.Notice("Windows no tiene ningún micrófono activo. Conecta uno o revisa Configuración de Windows › Privacidad y seguridad › Micrófono.", "warn",
                Ui.Btn("Abrir privacidad", () => Ui.OpenExternal("ms-settings:privacy-microphone"), glyph: Glyph.Open));
        else if (Settings.MicDeviceId is not null && mics.All(m => m.Id != Settings.MicDeviceId))
            problem = Ui.Notice($"El micrófono elegido no está conectado. Mientras tanto se usará «{mics[0].Name}».", "warn");
        return SectionCard(Glyph.Mic, "Micrófono: tu voz",
            "Se usa para dictar tareas, hacer preguntas por voz y grabar lo que dices en las reuniones.",
            Ui.Field("Dispositivo de entrada", Capped(combo, 520)), test, problem);
    }

    private void ToggleMeter()
    {
        if (_meter is not null) { StopMeter("Prueba detenida."); return; }
        try
        {
            _meter = new MicRecorder();
            _meter.Start(Settings.MicDeviceId);
        }
        catch (Exception ex)
        {
            Log.Warn("Prueba de micrófono: " + ex.Message);
            _meter?.Dispose();
            _meter = null;
            if (_micResult is not null) { _micResult.Text = "No se pudo abrir el micrófono: " + ex.Message; _micResult.Foreground = Ui.B("Danger"); }
            return;
        }
        _meterStarted = DateTime.Now;
        _meterPeak = 0;
        if (_micTest is not null) _micTest.Content = "Detener prueba";
        if (_micResult is not null) { _micResult.Text = $"Habla ahora ({_meter.DeviceName})…"; _micResult.Foreground = Ui.B("Muted"); }
        _meterTimer.Start();
    }

    private void OnMeterTick()
    {
        if (_meter is null) { _meterTimer.Stop(); return; }
        var level = _meter.TakeLevel();
        if (level > _meterPeak) _meterPeak = level;
        if (_micBar is not null) _micBar.Value = MainWindow.Meter(level);
        // La prueba se detiene sola: el medidor guarda el audio en memoria mientras está activo.
        if ((DateTime.Now - _meterStarted).TotalSeconds < 10) return;
        var heard = _meterPeak > 0.02f;
        StopMeter(heard ? "Se oyó tu voz: el micrófono funciona." : "No se detectó sonido. Revisa que el micrófono no esté silenciado o elige otro.", heard ? "Ok" : "Warn");
    }

    private void StopMeter(string? message, string brush = "Muted")
    {
        _meterTimer.Stop();
        try { _meter?.Dispose(); } catch { }
        _meter = null;
        if (_micBar is not null) _micBar.Value = 0;
        if (_micTest is not null) _micTest.Content = TestMicContent();
        if (message is not null && _micResult is not null) { _micResult.Text = message; _micResult.Foreground = Ui.B(brush); }
    }

    private static StackPanel TestMicContent() => Ui.Row(7,
        new TextBlock { Text = Glyph.Mic, FontFamily = Ui.Font("IconFont"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
        new TextBlock { Text = "Probar micrófono", VerticalAlignment = VerticalAlignment.Center });

    // ---------- Salida de la app ----------

    private Border OutputCard(List<AudioDevice> outputs)
    {
        var combo = Ui.Combo(DeviceChoices(outputs, Settings.OutputDeviceId), c => c.Label, c => c.Id == Settings.OutputDeviceId, c => Save(s => s.OutputDeviceId = c.Id));
        var status = Ui.Muted("", 12.5);
        status.VerticalAlignment = VerticalAlignment.Center;
        var test = Ui.AsyncBtn("Probar sonido", async () =>
        {
            status.Text = "Reproduciendo…";
            status.Foreground = Ui.B("Muted");
            try
            {
                if (_services.Speech.IsReady) await _services.Speech.SpeakAsync("Esta es la salida de audio de Acta.");
                else
                {
                    var tone = _services.Paths.NewTempFile(".wav");
                    try { WriteTone(tone); await _services.Speech.PlayFileAsync(tone); }
                    finally { try { File.Delete(tone); } catch { } }
                }
                status.Text = "Si no lo oíste, elige otra salida o sube el volumen.";
            }
            catch (Exception ex)
            {
                Log.Warn("Prueba de sonido: " + ex.Message);
                status.Text = "No se pudo reproducir: " + ex.Message;
                status.Foreground = Ui.B("Danger");
            }
        }, glyph: Glyph.Volume);
        return SectionCard(Glyph.Speaker, "Sonido de la app",
            "Por aquí se oye la voz del asistente cuando lee las respuestas y los sonidos de prueba.",
            Ui.Field("Dispositivo de salida", Capped(combo, 520)),
            Ui.Wrap(12, test, status),
            outputs.Count == 0 ? Ui.Notice("Windows no tiene ninguna salida de audio activa.", "warn") : null);
    }

    /// <summary>Tono corto de 660 Hz para probar la salida cuando no hay ninguna voz instalada.</summary>
    private static void WriteTone(string path)
    {
        const int rate = 44100;
        var samples = rate * 7 / 10;
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + samples * 2); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(samples * 2);
        for (var i = 0; i < samples; i++)
        {
            var fade = Math.Min(1.0, Math.Min(i, samples - i) / (rate * 0.03));
            w.Write((short)(Math.Sin(2 * Math.PI * 660 * i / rate) * 0.3 * fade * short.MaxValue));
        }
    }

    // ---------- Audio de la llamada ----------

    private sealed record AppChoice(string Process, string Label);

    private List<AppChoice> AppChoices()
    {
        var list = new List<AppChoice>();
        foreach (var app in CaptureSources.AudioApps()) list.Add(new AppChoice(app.ProcessName, app.Display));
        // Aplicaciones de reunión abiertas que todavía no han emitido sonido.
        foreach (var name in CaptureSources.MeetingApps)
        {
            if (list.Any(a => a.Process.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                var processes = Process.GetProcessesByName(name);
                if (processes.Length > 0) list.Add(new AppChoice(processes[0].ProcessName, $"{processes[0].ProcessName} (abierta, sin sonido todavía)"));
                foreach (var p in processes) p.Dispose();
            }
            catch { }
        }
        var saved = Settings.CallAudioProcess;
        if (!string.IsNullOrWhiteSpace(saved) && list.All(a => !a.Process.Equals(saved, StringComparison.OrdinalIgnoreCase)))
            list.Add(new AppChoice(saved, $"{saved} (no está abierta ahora)"));
        return list;
    }

    private Border CallCard(List<AudioDevice> outputs)
    {
        var supportsApp = CaptureSources.SupportsProcessLoopback;
        var mode = supportsApp ? Settings.CallAudioMode : "sistema";
        var apps = AppChoices();

        var modes = new List<(string Value, string Label)>
        {
            ("aplicacion", "Solo la aplicación de la reunión (recomendado)"),
            ("sistema", "Todo el audio del sistema"),
        };
        var modeCombo = Ui.Combo(modes, m => m.Label, m => m.Value == mode, m =>
        {
            Save(s =>
            {
                s.CallAudioMode = m.Value;
                // Al pasar a «solo la aplicación» se propone la primera candidata para que no quede vacío.
                if (m.Value == "aplicacion" && string.IsNullOrWhiteSpace(s.CallAudioProcess) && apps.Count > 0) s.CallAudioProcess = apps[0].Process;
            });
            Later(Rebuild);
        });
        modeCombo.IsEnabled = supportsApp;

        UIElement? appField = null;
        if (mode == "aplicacion")
        {
            if (apps.Count == 0)
                appField = Ui.Notice("No hay ninguna aplicación de reunión abierta ni sonando. Abre Teams, Zoom, Meet (en el navegador) o la que uses, y pulsa «Actualizar listas».", "warn");
            else
            {
                var appCombo = Ui.Combo(apps, a => a.Label, a => a.Process.Equals(Settings.CallAudioProcess, StringComparison.OrdinalIgnoreCase), a =>
                {
                    Save(s => s.CallAudioProcess = a.Process);
                    Later(Rebuild);
                });
                appField = Ui.Field("Aplicación de la reunión", Capped(appCombo, 520),
                    "Si la reunión es en el navegador, elige el navegador: se grabará el sonido de todas sus pestañas.");
            }
        }

        var deviceCombo = Ui.Combo(DeviceChoices(outputs, Settings.CallOutputDeviceId), c => c.Label, c => c.Id == Settings.CallOutputDeviceId, c => Save(s => s.CallOutputDeviceId = c.Id));
        var deviceField = Ui.Field("Dispositivo por el que escuchas la llamada", Capped(deviceCombo, 520),
            "Se usa cuando se graba todo el audio del sistema: se toma lo que suena en este dispositivo (altavoces o auriculares).");

        var (effective, description, notice) = MeetingRecorder.DescribeCallAudio(Settings.CallAudioMode, Settings.CallAudioProcess);
        var summary = notice is null
            ? Ui.Notice($"Ahora mismo se grabaría: {description.ToLowerInvariant()}. No entran notificaciones ni otras aplicaciones.", "ok")
            : Ui.Notice($"Ahora mismo se grabaría: {description.ToLowerInvariant()}. {notice}", effective == "sistema" && Settings.CallAudioMode == "aplicacion" ? "warn" : "info");

        return SectionCard(Glyph.Headphone, "Audio de la llamada: la voz de los demás",
            "La grabación guarda dos pistas: tu micrófono y lo que se oye de la reunión. Aquí eliges de dónde sale lo segundo.",
            Ui.Field("Qué se graba", Capped(modeCombo, 520),
                supportsApp ? null : "Este Windows solo permite grabar el audio general del sistema (hace falta Windows 10 versión 2004 o posterior para grabar una sola aplicación)."),
            appField, deviceField, summary);
    }

    // ---------- Video ----------

    private sealed record VideoChoice(VideoSourceSetting? Setting, string Label);

    private static bool Same(VideoSourceSetting? a, VideoSourceSetting? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a.Kind != b.Kind) return false;
        return a.Kind == "ventana"
            ? string.Equals(a.ProcessName, b.ProcessName, StringComparison.OrdinalIgnoreCase) && string.Equals(a.TitleHint, b.TitleHint, StringComparison.OrdinalIgnoreCase)
            : string.Equals(a.MonitorDevice, b.MonitorDevice, StringComparison.OrdinalIgnoreCase);
    }

    private Border VideoCard()
    {
        var saved = Settings.VideoSource;
        var choices = new List<VideoChoice>();
        if (saved is null) choices.Add(new VideoChoice(null, "Elige una pantalla o una ventana…"));
        foreach (var m in CaptureSources.Monitors()) choices.Add(new VideoChoice(CaptureSources.ToSetting(m), m.Display));
        foreach (var w in CaptureSources.Windows())
        {
            var setting = CaptureSources.ToSetting(w);
            if (choices.Any(c => Same(c.Setting, setting))) continue; // varias ventanas de la misma aplicación con el mismo título estable
            choices.Add(new VideoChoice(setting, "Ventana: " + w.Display));
        }
        if (saved is not null && choices.All(c => !Same(c.Setting, saved)))
            choices.Add(new VideoChoice(saved, $"{(saved.Kind == "ventana" ? "Ventana" : "Pantalla")}: {saved.DisplayName ?? saved.ProcessName ?? saved.MonitorDevice} (no disponible ahora)"));

        var combo = Ui.Combo(choices, c => c.Label, c => Same(c.Setting, saved), c =>
        {
            if (c.Setting is null) return;
            Save(s => s.VideoSource = c.Setting);
            Later(Rebuild);
        });

        UIElement? state;
        if (!CaptureSources.IsCaptureSupported())
            state = Ui.Notice("Este Windows no admite la captura de pantalla (se necesita Windows 10 versión 1903 o posterior).", "error");
        else if (saved is null)
            state = Ui.Notice("Todavía no has elegido qué grabar. Sin esto no se puede iniciar ni programar una grabación.", "warn");
        else
        {
            var resolved = CaptureSources.Resolve(saved, out var problem);
            state = resolved is null ? Ui.Notice(problem ?? "La fuente elegida no está disponible ahora.", "warn")
                : problem is not null ? Ui.Notice(problem, "warn")
                : Ui.Notice($"Se grabará: {resolved.Display}.", "ok");
        }

        return SectionCard(Glyph.Screen, "Video: qué pantalla o ventana se graba",
            "Elige la pantalla completa donde verás la reunión o solo la ventana de la aplicación.",
            Ui.Field("Fuente de video", Capped(combo, 620),
                "Una ventana se graba aunque quede detrás de otras, pero no mientras está minimizada. La elección se recuerda por aplicación para las próximas reuniones."),
            state);
    }
}
