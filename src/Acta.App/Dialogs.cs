using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Acta.App;

/// <summary>Ventana de diálogo con el aspecto de la app: título, cuerpo y botones al pie.</summary>
public class DialogWindow : Window
{
    private readonly StackPanel _footer = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly ContentControl _body = new() { Focusable = false };
    private readonly ContentControl _footerLeft = new() { Focusable = false, VerticalAlignment = VerticalAlignment.Center };

    public DialogWindow(string title, double width = 520, Window? owner = null)
    {
        Title = title;
        Width = width;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height - 60;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = Ui.B("Paper");
        FontFamily = Ui.Font("UiFont");
        UseLayoutRounding = true;
        Owner = owner ?? ActiveOwner();
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;

        var footerBar = new Border
        {
            Background = Ui.B("Surface"), BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(20, 12, 20, 12),
            Child = Ui.Grid("*,auto", "auto", _footerLeft, _footer.At(1)),
        };
        var dock = new DockPanel();
        dock.Children.Add(footerBar.Docked(Dock.Bottom));
        dock.Children.Add(new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(20, 18, 20, 18), Focusable = false });
        Content = dock;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; } };
    }

    internal static Window? ActiveOwner()
    {
        var app = Application.Current;
        if (app is null) return null;
        foreach (Window w in app.Windows) if (w.IsActive && w.IsVisible) return w;
        return app.MainWindow is { IsVisible: true } m ? m : null;
    }

    protected void SetBody(UIElement body) => _body.Content = body;
    protected void SetFooterLeft(UIElement? element) => _footerLeft.Content = element;

    protected void SetFooter(params Button[] buttons)
    {
        _footer.Children.Clear();
        foreach (var b in buttons) _footer.Add(b, 8);
    }

    protected Button CancelButton(string label = "Cancelar") => Ui.Btn(label, () => DialogResult = false);
}

public static class Dialogs
{
    /// <summary>En el modo de capturas de desarrollo no se muestran diálogos (nadie los cerraría).</summary>
    public static bool Silent { get; set; }

    private sealed class MessageDialog : DialogWindow
    {
        public MessageDialog(Window? owner, string title, string message, string ok, string? cancel, bool danger, string? detail = null) : base(title, 460, owner)
        {
            SetBody(Ui.Col(10, Ui.H2(title), Ui.Text(message), detail is null ? null : Ui.Selectable(detail, 12, "Muted")));
            var okButton = Ui.Btn(ok, () => DialogResult = true, danger ? "BtnDanger" : "BtnPrimary");
            okButton.IsDefault = true;
            if (cancel is null) SetFooter(okButton);
            else SetFooter(CancelButton(cancel), okButton);
            Loaded += (_, _) => okButton.Focus();
        }
    }

    public static bool Confirm(Window? owner, string title, string message, string ok = "Aceptar", string cancel = "Cancelar", bool danger = false, string? detail = null)
    {
        if (Silent) return false;
        return new MessageDialog(owner, title, message, ok, cancel, danger, detail).ShowDialog() == true;
    }

    public static void Info(Window? owner, string title, string message, string? detail = null)
    {
        if (Silent) return;
        new MessageDialog(owner, title, message, "Entendido", null, false, detail).ShowDialog();
    }

    public static void Error(Window? owner, string message)
    {
        Core.Log.Warn("Error mostrado al usuario: " + message);
        if (Silent) return;
        new MessageDialog(owner, "No se pudo completar", message, "Cerrar", null, false).ShowDialog();
    }

    private sealed class PromptDialog : DialogWindow
    {
        public string Value => _input.Text.Trim();
        private readonly TextBox _input;

        public PromptDialog(Window? owner, string title, string label, string? initial, bool multiline, string ok, string? help) : base(title, 480, owner)
        {
            _input = Ui.Input(initial, multiline: multiline);
            if (multiline) _input.MinHeight = 120;
            SetBody(Ui.Col(12, Ui.H2(title), Ui.Field(label, _input, help)));
            var okButton = Ui.Primary(ok, () => DialogResult = true);
            okButton.IsDefault = !multiline;
            SetFooter(CancelButton(), okButton);
            Loaded += (_, _) => { _input.Focus(); _input.SelectAll(); };
        }
    }

    public static string? Prompt(Window? owner, string title, string label, string? initial = null, bool multiline = false, string ok = "Guardar", string? help = null)
    {
        if (Silent) return null;
        var d = new PromptDialog(owner, title, label, initial, multiline, ok, help);
        return d.ShowDialog() == true ? d.Value : null;
    }
}

/// <summary>Muestra un texto largo (por ejemplo, una respuesta de Claude Code citada en el chat) para leerlo y copiarlo.</summary>
public sealed class TextDialog : DialogWindow
{
    public TextDialog(string title, string heading, string text, Window? owner, Action? readAloud = null) : base(title, 860, owner)
    {
        SetBody(Ui.Col(10, Ui.Muted(heading, 12.5), Rich.View(text, 13.5, maxTableColumns: 6)));
        var copy = Ui.Btn("Copiar", () => Ui.CopyText(Core.Formatting.Markdown.ToPlain(text)));
        if (readAloud is null) SetFooter(copy, CancelButton("Cerrar"));
        else SetFooter(Ui.Btn("Leer en voz alta", readAloud), copy, CancelButton("Cerrar"));
    }
}
