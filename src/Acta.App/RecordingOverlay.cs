using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Acta.Core.Capture;
using Acta.Core.Data;

namespace Acta.App;

/// <summary>
/// Indicador de grabación siempre visible (encima de las demás ventanas). Windows lo excluye de la
/// captura, así que no aparece en el video.
/// </summary>
public sealed class RecordingOverlay : Window
{
    private readonly TextBlock _clock;
    private readonly TextBlock _label;
    private readonly ProgressBar _mic, _call;
    private readonly Button _pause;
    private readonly Border _frame;
    private bool _paused;

    public RecordingOverlay(MainWindow shell)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Title = "Acta: grabando";
        FontFamily = Ui.Font("UiFont");

        var rec = shell.Services.Recording;
        _clock = Ui.Text("00:00", 14, "OnAccent", bold: true, wrap: false);
        _clock.FontFamily = Ui.Font("MonoFont");
        _label = Ui.Text("Grabando", 12, "OnAccent", wrap: false);
        _mic = Level();
        _call = Level();
        var dot = new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = Ui.B("Rec"), VerticalAlignment = VerticalAlignment.Center };
        dot.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, 0.3, TimeSpan.FromSeconds(0.8)) { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });

        Button Small(string glyph, string tip, Action action)
        {
            var b = Ui.IconBtn(glyph, tip, action);
            b.Foreground = Brushes.White;
            return b;
        }
        _pause = Small(Glyph.Pause, "Pausar o reanudar la grabación", () => { if (rec.IsPaused) rec.Resume(); else rec.Pause(); });
        var mark = Small(Glyph.Flag, "Marcar este momento", () => { if (rec.Mark() is { } t) shell.Toast($"Momento marcado en {TimeFormat.Clock(t)}.", "ok"); });
        var stop = Small(Glyph.Stop, "Detener la grabación", () => _ = shell.StopRecordingAsync());
        var open = Small(Glyph.Open, "Abrir Acta", shell.BringToFront);

        var levels = Ui.Col(3, Ui.Row(5, Ui.Icon(Glyph.Mic, 10, "OnAccent"), _mic), Ui.Row(5, Ui.Icon(Glyph.Headphone, 10, "OnAccent"), _call));
        _frame = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(242, 32, 38, 43)), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 6, 6, 6), Margin = new Thickness(10),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.35 },
            Child = Ui.Row(10, dot, _clock, _label.VCenter(), levels.VCenter(), Ui.Row(0, mark, _pause, stop, open)),
        };
        Content = _frame;
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) try { DragMove(); } catch { } };

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (!CaptureSources.ExcludeFromCapture(handle)) Core.Log.Warn("El indicador de grabación no se pudo excluir de la captura.");
        };
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - 8;
            Top = area.Top + 8;
        };
    }

    private static ProgressBar Level() => new()
    {
        Width = 44, Height = 4, Minimum = 0, Maximum = 1, Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
    };

    public void Update(TimeSpan elapsed, bool paused, double mic, double call)
    {
        _clock.Text = TimeFormat.Clock(elapsed.TotalSeconds);
        _mic.Value = mic;
        _call.Value = call;
        if (paused == _paused) return;
        _paused = paused;
        _label.Text = paused ? "En pausa" : "Grabando";
        _pause.Content = new TextBlock { Text = paused ? Glyph.Play : Glyph.Pause, FontFamily = Ui.Font("IconFont"), FontSize = 13 };
    }
}
