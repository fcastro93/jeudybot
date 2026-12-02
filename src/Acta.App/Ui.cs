using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Acta.App;

/// <summary>Glifos de Segoe Fluent Icons / Segoe MDL2 Assets usados en la app.</summary>
public static class Glyph
{
    public const string Board = "", Video = "", Settings = "", Mic = "", Send = "", Play = "",
        Pause = "", Stop = "", Add = "", Delete = "", Copy = "", Folder = "", Refresh = "",
        Flag = "", Record = "", Volume = "", Search = "", Chat = "", Calendar = "", Edit = "",
        Check = "", Close = "", Warning = "", Info = "", Document = "", Camera = "", Cut = "",
        Open = "", Download = "", Link = "", Clock = "", Back = "", More = "", Error = "",
        Ok = "", Missing = "", Screen = "", Headphone = "", Speaker = "", Person = "", Import = "",
        Sparkle = "", Terminal = "", Clear = "", ChevronRight = "", ChevronDown = "", Save = "";
}

/// <summary>Constructores cortos para armar la interfaz en código (se comprueba al compilar).</summary>
public static class Ui
{
    public static Brush B(string key) => (Brush)Application.Current.FindResource(key);
    public static FontFamily Font(string key) => (FontFamily)Application.Current.FindResource(key);
    public static Style S(string key) => (Style)Application.Current.FindResource(key);

    // ---------- Texto ----------

    public static TextBlock Text(string? text, double size = 13, string brush = "Ink", bool bold = false, bool wrap = true) => new()
    {
        Text = text ?? "", FontSize = size, Foreground = B(brush), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
        LineHeight = size <= 14 ? size * 1.45 : double.NaN,
    };

    public static TextBlock Title(string text) => new()
    {
        Text = text, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = B("Ink"), FontFamily = Font("DisplayFont"), TextWrapping = TextWrapping.Wrap,
    };

    public static TextBlock H2(string text) => new()
    {
        Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = B("Ink"), FontFamily = Font("DisplayFont"), TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>Rótulo pequeño en versalitas para secciones y campos.</summary>
    public static TextBlock Label(string text) => new()
    {
        Text = text.ToUpperInvariant(), FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = B("Faint"),
    };

    public static TextBlock Muted(string? text, double size = 12) => Text(text, size, "Muted");

    public static TextBlock Icon(string glyph, double size = 15, string brush = "Ink") => new()
    {
        Text = glyph, FontFamily = Font("IconFont"), FontSize = size, Foreground = B(brush), VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>Texto seleccionable (para citas, comandos y respuestas que el usuario quiere copiar).</summary>
    public static TextBox Selectable(string? text, double size = 13, string brush = "Ink", bool mono = false) => new()
    {
        Text = text ?? "", IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, TextWrapping = TextWrapping.Wrap,
        FontSize = size, Foreground = B(brush), Padding = new Thickness(0), MinHeight = 0, Style = null, FontFamily = Font(mono ? "MonoFont" : "UiFont"),
        IsTabStop = false,
    };

    // ---------- Botones ----------

    public static Button Btn(string label, Action onClick, string style = "Btn", string? glyph = null, string? tip = null)
    {
        var b = new Button { Style = S(style), ToolTip = tip };
        if (glyph is null) b.Content = label;
        else
        {
            var icon = new TextBlock { Text = glyph, FontFamily = Font("IconFont"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(icon);
            if (label.Length > 0) row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            b.Content = row;
        }
        b.Click += (_, _) => onClick();
        if (label.Length > 0) System.Windows.Automation.AutomationProperties.SetName(b, label);
        else if (tip is not null) System.Windows.Automation.AutomationProperties.SetName(b, tip);
        return b;
    }

    public static Button Primary(string label, Action onClick, string? glyph = null) => Btn(label, onClick, "BtnPrimary", glyph);
    public static Button Ghost(string label, Action onClick, string? glyph = null, string? tip = null) => Btn(label, onClick, "BtnGhost", glyph, tip);
    public static Button IconBtn(string glyph, string tip, Action onClick) => Btn("", onClick, "BtnGhost", glyph, tip);

    /// <summary>Botón con tarea asíncrona: se desactiva mientras corre y muestra los errores.</summary>
    public static Button AsyncBtn(string label, Func<Task> onClick, string style = "Btn", string? glyph = null, string? tip = null)
    {
        Button? b = null;
        b = Btn(label, async () =>
        {
            b!.IsEnabled = false;
            try { await onClick(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Core.Log.Error(label, ex); Dialogs.Error(Window.GetWindow(b), ex.Message); }
            finally { b.IsEnabled = true; }
        }, style, glyph, tip);
        return b;
    }

    // ---------- Disposición ----------

    public static StackPanel Col(double gap, params UIElement?[] children) => Stack(Orientation.Vertical, gap, children);
    public static StackPanel Row(double gap, params UIElement?[] children) => Stack(Orientation.Horizontal, gap, children);

    private static StackPanel Stack(Orientation o, double gap, UIElement?[] children)
    {
        var p = new StackPanel { Orientation = o };
        foreach (var c in children) p.Add(c, gap);
        return p;
    }

    /// <summary>Añade un hijo dejando <paramref name="gap"/> de separación con el anterior.</summary>
    public static T Add<T>(this T panel, UIElement? child, double gap = 0) where T : Panel
    {
        if (child is null) return panel;
        if (gap > 0 && panel.Children.Count > 0 && child is FrameworkElement fe && panel is StackPanel sp)
        {
            var m = fe.Margin;
            fe.Margin = sp.Orientation == Orientation.Vertical ? new Thickness(m.Left, m.Top + gap, m.Right, m.Bottom) : new Thickness(m.Left + gap, m.Top, m.Right, m.Bottom);
        }
        panel.Children.Add(child);
        return panel;
    }

    public static WrapPanel Wrap(double gap, params UIElement?[] children)
    {
        var p = new WrapPanel();
        foreach (var c in children)
        {
            if (c is null) continue;
            if (c is FrameworkElement fe) fe.Margin = new Thickness(0, 0, gap, gap);
            p.Children.Add(c);
        }
        return p;
    }

    /// <summary>Rejilla definida con texto: "*,auto,200" para columnas y filas.</summary>
    public static Grid Grid(string cols, string rows = "auto", params UIElement?[] children)
    {
        var g = new Grid();
        foreach (var c in cols.Split(',')) g.ColumnDefinitions.Add(new ColumnDefinition { Width = Len(c) });
        foreach (var r in rows.Split(',')) g.RowDefinitions.Add(new RowDefinition { Height = Len(r) });
        foreach (var c in children) if (c is not null) g.Children.Add(c);
        return g;
    }

    private static GridLength Len(string s)
    {
        s = s.Trim().ToLowerInvariant();
        if (s == "auto") return GridLength.Auto;
        if (s.EndsWith('*')) return new GridLength(s.Length == 1 ? 1 : double.Parse(s[..^1], System.Globalization.CultureInfo.InvariantCulture), GridUnitType.Star);
        return new GridLength(double.Parse(s, System.Globalization.CultureInfo.InvariantCulture));
    }

    public static T At<T>(this T el, int col, int row = 0, int colSpan = 1, int rowSpan = 1) where T : UIElement
    {
        System.Windows.Controls.Grid.SetColumn(el, col);
        System.Windows.Controls.Grid.SetRow(el, row);
        if (colSpan > 1) System.Windows.Controls.Grid.SetColumnSpan(el, colSpan);
        if (rowSpan > 1) System.Windows.Controls.Grid.SetRowSpan(el, rowSpan);
        return el;
    }

    public static T Docked<T>(this T el, Dock dock) where T : UIElement { DockPanel.SetDock(el, dock); return el; }
    public static T M<T>(this T el, double left, double top = 0, double right = 0, double bottom = 0) where T : FrameworkElement { el.Margin = new Thickness(left, top, right, bottom); return el; }
    public static T W<T>(this T el, double width) where T : FrameworkElement { el.Width = width; return el; }
    public static T MaxW<T>(this T el, double width) where T : FrameworkElement { el.MaxWidth = width; return el; }
    public static T Right<T>(this T el) where T : FrameworkElement { el.HorizontalAlignment = HorizontalAlignment.Right; return el; }
    public static T Left<T>(this T el) where T : FrameworkElement { el.HorizontalAlignment = HorizontalAlignment.Left; return el; }
    public static T Stretch<T>(this T el) where T : FrameworkElement { el.HorizontalAlignment = HorizontalAlignment.Stretch; return el; }
    public static T VCenter<T>(this T el) where T : FrameworkElement { el.VerticalAlignment = VerticalAlignment.Center; return el; }
    public static T VTop<T>(this T el) where T : FrameworkElement { el.VerticalAlignment = VerticalAlignment.Top; return el; }
    public static T Tip<T>(this T el, string? tip) where T : FrameworkElement { el.ToolTip = tip; return el; }
    public static T Show<T>(this T el, bool visible) where T : UIElement { el.Visibility = visible ? Visibility.Visible : Visibility.Collapsed; return el; }

    public static Border Card(UIElement child, double padding = 16, string background = "Surface", string? border = "Line", double radius = 8) => new()
    {
        Child = child, Padding = new Thickness(padding), Background = B(background), CornerRadius = new CornerRadius(radius),
        BorderBrush = border is null ? null : B(border), BorderThickness = new Thickness(border is null ? 0 : 1), SnapsToDevicePixels = true,
    };

    /// <summary>Aviso en línea: información, advertencia, error o correcto.</summary>
    public static Border Notice(string text, string kind = "info", UIElement? action = null)
    {
        var (bg, fg, glyph) = kind switch
        {
            "warn" => ("WarnSoft", "Warn", Glyph.Warning),
            "error" => ("DangerSoft", "Danger", Glyph.Error),
            "ok" => ("OkSoft", "Ok", Glyph.Ok),
            _ => ("AccentSoft", "Accent", Glyph.Info),
        };
        var grid = Grid("auto,*,auto", "auto", Icon(glyph, 14, fg).VTop().M(0, 2, 8, 0), Text(text, 12.5).At(1), action?.At(2));
        if (action is FrameworkElement fe) fe.Margin = new Thickness(10, 0, 0, 0);
        return new Border { Child = grid, Background = B(bg), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8) };
    }

    public static Border Chip(string text, string fg = "Muted", string bg = "Sunken", string? glyph = null)
    {
        var row = Row(5, glyph is null ? null : Icon(glyph, 11, fg), Text(text, 11.5, fg, wrap: false));
        return new Border { Child = row, Background = B(bg), CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 3), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
    }

    public static Border Separator(double top = 12, double bottom = 12) => new() { Height = 1, Background = B("Line"), Margin = new Thickness(0, top, 0, bottom) };

    public static ScrollViewer Scroll(UIElement child, double padding = 0) => new()
    {
        Content = child, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Padding = new Thickness(padding), Focusable = false,
    };

    /// <summary>Campo con su rótulo encima.</summary>
    public static StackPanel Field(string label, UIElement input, string? help = null) =>
        Col(4, Label(label), input, help is null ? null : Muted(help, 11.5));

    // ---------- Campos ----------

    public static TextBox Input(string? text = "", string? placeholder = null, bool multiline = false, Action<string>? changed = null)
    {
        var t = new TextBox { Text = text ?? "", Tag = placeholder };
        if (multiline)
        {
            t.AcceptsReturn = true;
            t.TextWrapping = TextWrapping.Wrap;
            t.VerticalContentAlignment = VerticalAlignment.Top;
            t.MinHeight = 64;
            t.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        if (changed is not null) t.TextChanged += (_, _) => changed(t.Text);
        return t;
    }

    public sealed record Option<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    public static ComboBox Combo<T>(IEnumerable<T> items, Func<T, string> label, Func<T, bool> isSelected, Action<T> changed)
    {
        var c = new ComboBox();
        foreach (var item in items)
        {
            var option = new Option<T>(item, label(item));
            c.Items.Add(option);
            if (c.SelectedItem is null && isSelected(item)) c.SelectedItem = option;
        }
        c.ToolTip = c.SelectedItem?.ToString();   // los nombres largos se recortan con «…»: el texto completo queda en la ayuda
        c.SelectionChanged += (_, _) =>
        {
            c.ToolTip = c.SelectedItem?.ToString();
            if (c.SelectedItem is Option<T> o) changed(o.Value);
        };
        return c;
    }

    public static CheckBox Check(string label, bool value, Action<bool>? changed = null)
    {
        var c = new CheckBox { Content = Text(label), IsChecked = value };
        if (changed is not null) { c.Checked += (_, _) => changed(true); c.Unchecked += (_, _) => changed(false); }
        return c;
    }

    public static RadioButton Segment(string label, string group, bool selected, Action onSelected)
    {
        var r = new RadioButton { Style = S("Segment"), Content = label, GroupName = group, IsChecked = selected };
        r.Checked += (_, _) => onSelected();
        return r;
    }

    // ---------- Imágenes y sistema ----------

    /// <summary>Carga una imagen sin dejar el archivo bloqueado (para poder borrarlo después).</summary>
    public static BitmapImage? LoadImage(string? path, int decodeWidth = 0)
    {
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) { Core.Log.Warn($"No se pudo cargar la imagen {path}: {ex.Message}"); return null; }
    }

    public static Border Thumbnail(string? path, double width, Action? onClick = null)
    {
        var image = LoadImage(path, (int)(width * 2));
        var border = new Border
        {
            Width = width, Height = width * 9 / 16, CornerRadius = new CornerRadius(6), BorderBrush = B("Line"), BorderThickness = new Thickness(1), Background = B("Sunken"),
            Child = image is null ? Muted("sin imagen", 11).VCenter().M(8, 0) : null, ClipToBounds = true,
        };
        if (image is not null) border.Background = new ImageBrush(image) { Stretch = System.Windows.Media.Stretch.UniformToFill };
        if (onClick is not null) { border.Cursor = Cursors.Hand; border.MouseLeftButtonUp += (_, _) => onClick(); }
        return border;
    }

    public static void OpenExternal(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Core.Log.Warn($"No se pudo abrir {target}: {ex.Message}"); Dialogs.Error(null, $"No se pudo abrir {target}: {ex.Message}"); }
    }

    public static void RevealInExplorer(string path)
    {
        try
        {
            if (System.IO.File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (System.IO.Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
        }
        catch (Exception ex) { Core.Log.Warn($"No se pudo abrir el Explorador: {ex.Message}"); }
    }

    public static bool CopyText(string text)
    {
        for (var i = 0; i < 4; i++)
        {
            try { Clipboard.SetDataObject(text, true); return true; }
            catch (System.Runtime.InteropServices.COMException) { Thread.Sleep(60); }
        }
        return false;
    }

    public static bool CopyImage(string path)
    {
        var image = LoadImage(path);
        if (image is null) return false;
        try { Clipboard.SetImage(image); return true; } catch { return false; }
    }

    public static string? PickFolder(Window? owner, string title, string? initial = null)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title, Multiselect = false };
        if (!string.IsNullOrEmpty(initial) && System.IO.Directory.Exists(initial)) dialog.InitialDirectory = initial;
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }

    /// <summary>Ejecuta en el hilo de la interfaz (los servicios avisan desde hilos de trabajo).</summary>
    public static void OnUi(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null) return;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public static Run Run(string text, bool bold = false, string? brush = null)
    {
        var run = new Run(text) { FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        if (brush is not null) run.Foreground = B(brush);
        return run;
    }
}
