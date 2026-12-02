using System.Windows;
using System.Windows.Controls;
using Acta.Core;
using Acta.Core.Data;
using Acta.Core.Setup;

namespace Acta.App.Views;

/// <summary>
/// Diagnóstico del equipo: qué está listo, qué falta, para qué sirve cada cosa y cómo instalarla.
/// Se usa en el asistente de primera ejecución y en Ajustes › Diagnóstico.
/// </summary>
public sealed class DiagnosticsPanel : UserControl
{
    private readonly ActaServices _services;
    private readonly StackPanel _list = new();
    private readonly TextBlock _summary = Ui.Text("Comprobando el equipo…", 13.5, bold: true);
    private readonly TextBlock _summaryDetail = Ui.Muted("", 12);
    private readonly ProgressBar _busy = new() { IsIndeterminate = true, Width = 120, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    private readonly Button _recheck;
    private List<CheckItem> _items = [];
    /// <summary>Contenido en curso por comprobación (progreso, pasos, errores): sobrevive a «volver a comprobar».</summary>
    private readonly Dictionary<string, (UIElement Content, bool ClearWhenOk)> _inline = [];
    private readonly List<ContentControl> _hosts = [];
    private readonly Dictionary<string, CancellationTokenSource> _running = [];
    /// <summary>Comprobaciones con una acción en marcha o verificándose: no muestran sus botones de acción.</summary>
    private readonly HashSet<string> _busyItems = [];
    private int _refreshVersion;

    public DiagnosticsPanel(ActaServices services)
    {
        _services = services;
        _recheck = Ui.AsyncBtn("Volver a comprobar", RefreshAsync, glyph: Glyph.Refresh);
        var header = Ui.Grid("*,auto,auto", "auto", Ui.Col(2, _summary, _summaryDetail), _busy.M(12, 0, 12, 0).At(1), _recheck.At(2));
        Content = Ui.Col(16, header, _list);
    }

    /// <summary>Resultado de la última comprobación.</summary>
    public IReadOnlyList<CheckItem> Items => _items;
    /// <summary>¿Se comprobó el equipo al menos una vez?</summary>
    public bool HasRun { get; private set; }
    public bool IsBusy => _busyItems.Count > 0;
    /// <summary>Se avisa cada vez que termina una comprobación.</summary>
    public event Action? Updated;

    /// <summary>Cancela descargas e instalaciones en curso (al cerrar la ventana que contiene el panel).</summary>
    public void CancelAll()
    {
        foreach (var cts in _running.Values.ToList())
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task RefreshAsync()
    {
        var version = ++_refreshVersion;
        _busy.Visibility = Visibility.Visible;
        if (!HasRun) _summary.Text = "Comprobando el equipo…";
        try
        {
            var items = await _services.Setup.RunAsync();
            if (version != _refreshVersion) return; // llegó una comprobación más reciente
            _items = items;
            HasRun = true;
            Render();
        }
        catch (Exception ex)
        {
            Log.Error("Diagnóstico", ex);
            _summary.Text = "No se pudo completar la comprobación.";
            _summaryDetail.Text = ex.Message;
        }
        finally
        {
            if (version == _refreshVersion) _busy.Visibility = Visibility.Collapsed;
        }
        Updated?.Invoke();
    }

    // ---------- Presentación ----------

    private static bool IsFine(CheckItem i) => i.State is CheckState.Ok or CheckState.Warning;

    private void Render()
    {
        // Los bloques en curso se sueltan de su contenedor anterior para poder recolocarlos.
        foreach (var host in _hosts) host.Content = null;
        _hosts.Clear();
        _list.Children.Clear();

        var required = _items.Where(i => i.Required).ToList();
        var optional = _items.Where(i => !i.Required).ToList();
        var requiredPending = required.Count(i => !IsFine(i));
        var optionalPending = optional.Count(i => !IsFine(i));

        _summary.Text = requiredPending > 0
            ? $"Falta {(requiredPending == 1 ? "1 elemento indispensable" : requiredPending + " elementos indispensables")}"
            : "Lo indispensable está listo";
        _summary.Foreground = Ui.B(requiredPending > 0 ? "Danger" : "Ok");
        _summaryDetail.Text = optionalPending == 0
            ? "Todas las funciones opcionales están disponibles."
            : $"{optionalPending} {(optionalPending == 1 ? "componente opcional pendiente" : "componentes opcionales pendientes")}: la app funciona sin {(optionalPending == 1 ? "él" : "ellos")}, con las limitaciones que se indican abajo.";

        _list.Add(SectionHeader("Indispensable", "Sin esto la app no puede trabajar."));
        _list.Add(Ui.Card(Rows(required), 0), 8);

        _list.Add(SectionHeader("Opcional", "Cada componente activa una función. Puedes terminar sin ellos e instalarlos después."), 22);
        foreach (var group in optional.GroupBy(i => i.Group))
        {
            _list.Add(Ui.Label(group.Key).M(2, 0, 0, 0), 12);
            _list.Add(Ui.Card(Rows(group.ToList()), 0), 6);
        }
    }

    private static StackPanel SectionHeader(string title, string help) => Ui.Col(2, Ui.H2(title), Ui.Muted(help, 12));

    private StackPanel Rows(List<CheckItem> items)
    {
        var stack = new StackPanel();
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0) stack.Children.Add(new Border { Height = 1, Background = Ui.B("Line") });
            stack.Children.Add(Row(items[i]));
        }
        return stack;
    }

    private FrameworkElement Row(CheckItem item)
    {
        var (glyphText, fg, bg, label, isIcon) = item.State switch
        {
            CheckState.Ok => (Glyph.Check, "Ok", "OkSoft", "Listo", true),
            CheckState.Warning => ("!", "Warn", "WarnSoft", "Aviso", false),
            CheckState.Missing => item.Required ? ("!", "Danger", "DangerSoft", "Falta", false) : ("–", "Warn", "WarnSoft", "No instalado", false),
            _ => (Glyph.Close, "Danger", "DangerSoft", "No funciona", true),
        };
        var mark = isIcon ? Ui.Icon(glyphText, 11, fg) : Ui.Text(glyphText, 13, fg, bold: true, wrap: false);
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        mark.VerticalAlignment = VerticalAlignment.Center;
        var badge = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = Ui.B(bg), Child = mark, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 12, 0) };

        var body = Ui.Col(4,
            Ui.Row(8, Ui.Text(item.Title, 13.5, bold: true, wrap: false).VCenter(), Ui.Chip(label, fg, bg)),
            Ui.Selectable(item.Detail, 12.5, "Muted").M(-2, 0, 0, 0),
            FeaturesLine(item));

        var host = new ContentControl { Focusable = false };
        _hosts.Add(host);
        var running = _busyItems.Contains(item.Id);
        if (_inline.TryGetValue(item.Id, out var inline))
        {
            // Los pasos manuales dejan de tener sentido cuando la comprobación ya sale bien.
            if (inline.ClearWhenOk && item.State == CheckState.Ok && !running) _inline.Remove(item.Id);
            else { host.Content = inline.Content; host.Margin = new Thickness(0, 6, 0, 0); }
        }

        if (!running && item.Actions.Count > 0)
        {
            var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            foreach (var action in item.Actions)
            {
                var a = action;
                var glyph = a.Kind switch { ActionKind.Install => Glyph.Download, ActionKind.Run => Glyph.Play, _ => Glyph.Open };
                var button = Ui.Btn(a.Label, () => _ = StartActionAsync(item, a, askFirst: true), a.Primary ? "BtnPrimary" : "Btn", glyph);
                button.Margin = new Thickness(0, 0, 8, 6);
                actions.Children.Add(button);
            }
            body.Add(actions);
        }
        body.Add(host);

        return Ui.Grid("auto,*", "auto", badge, body.At(1)).M(16, 13, 16, 13);
    }

    private static TextBlock FeaturesLine(CheckItem item)
    {
        var t = Ui.Text("", 12, "Ink");
        t.Inlines.Add(Ui.Run(IsFine(item) ? "Sirve para: " : item.Required ? "Hace falta para: " : "Sin esto no tendrás: ", bold: true, brush: "Muted"));
        t.Inlines.Add(Ui.Run(item.Features, brush: "Muted"));
        return t;
    }

    // ---------- Acciones ----------

    private void SetInline(string itemId, UIElement? content, bool clearWhenOk = false)
    {
        if (content is null) _inline.Remove(itemId);
        else _inline[itemId] = (content, clearWhenOk);
        if (HasRun) Render();
    }

    private async Task StartActionAsync(CheckItem item, SetupAction action, bool askFirst)
    {
        if (_busyItems.Contains(item.Id)) return;

        if (action.Kind == ActionKind.Open)
        {
            if (action.Url is not null) Ui.OpenExternal(action.Url);
            SetInline(item.Id, StepsBlock(item, action, opened: true), clearWhenOk: true);
            return;
        }

        if (action.Kind == ActionKind.Install && askFirst)
        {
            var confirm = new InstallConfirmDialog(_services, action, Window.GetWindow(this));
            if (!Dialogs.Silent && confirm.ShowDialog() != true) return;
        }

        var cts = new CancellationTokenSource();
        _running[item.Id] = cts;
        _busyItems.Add(item.Id);
        var stage = Ui.Text(action.Kind == ActionKind.Run ? action.Label + "…" : "Preparando la descarga…", 12.5, bold: true);
        var amount = Ui.Muted("", 12);
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, IsIndeterminate = true };
        var cancel = Ui.Btn("Cancelar", () => { try { cts.Cancel(); } catch (ObjectDisposedException) { } }, glyph: Glyph.Close);
        SetInline(item.Id, Ui.Card(Ui.Grid("*,auto", "auto", Ui.Col(6, stage, bar, amount), cancel.M(14, 0, 0, 0).VCenter().At(1)), 12, "Paper"));

        var progress = new Progress<TransferProgress>(p =>
        {
            stage.Text = p.Stage;
            bar.IsIndeterminate = p.Fraction is null;
            if (p.Fraction is { } f) bar.Value = f;
            amount.Text = p.Total is > 0 ? $"{TimeFormat.Bytes(p.Received)} de {TimeFormat.Bytes(p.Total.Value)} ({p.Fraction:P0})"
                : p.Received > 0 ? TimeFormat.Bytes(p.Received) : "";
        });

        string? problem = null;
        var cancelled = false;
        try { await _services.Setup.ExecuteAsync(action, progress, cts.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        catch (Exception ex)
        {
            Log.Error($"Acción de instalación «{action.Id}»", ex);
            problem = ex.Message;
        }
        finally
        {
            _running.Remove(item.Id);
            cts.Dispose();
        }

        if (cancelled || problem is not null)
        {
            _busyItems.Remove(item.Id);
            var retry = Ui.Row(6,
                Ui.Btn("Reintentar", () => _ = StartActionAsync(item, action, askFirst: false), glyph: Glyph.Refresh),
                Ui.IconBtn(Glyph.Close, "Quitar este aviso", () => SetInline(item.Id, null)));
            var text = cancelled
                ? "Se canceló. Lo que ya se había descargado se conserva para continuar donde quedó."
                : $"No se pudo completar «{action.Label}»: {problem}";
            SetInline(item.Id, Ui.Notice(text, cancelled ? "warn" : "error", retry));
            return;
        }

        // Mientras se vuelve a comprobar, la fila sigue sin botones y dice que la acción terminó.
        SetInline(item.Id, Ui.Notice(action.Kind == ActionKind.Run ? "Hecho. Comprobando de nuevo…" : "Descarga completada y verificada. Comprobando de nuevo…", "ok"));
        try { await RefreshAsync(); }
        finally { _busyItems.Remove(item.Id); }
        // Si la instalación tiene pasos que hace el usuario (p. ej. el instalador de Ollama), se dejan a la vista.
        var after = _items.FirstOrDefault(i => i.Id == item.Id);
        if (after is not null && !IsFine(after) && action.Steps is { Length: > 0 }) SetInline(item.Id, StepsBlock(item, action, opened: false), clearWhenOk: true);
        else SetInline(item.Id, null);
    }

    private Border StepsBlock(CheckItem item, SetupAction action, bool opened)
    {
        var col = new StackPanel();
        col.Add(Ui.Text(opened ? $"Se abrió la fuente oficial{(action.Url is null ? "" : $" ({ShortUrl(action.Url)})")}. Sigue estos pasos:" : "Para terminar, sigue estos pasos:", 12.5, bold: true));
        var n = 1;
        foreach (var step in action.Steps ?? [])
            col.Add(Ui.Grid("22,*", "auto", Ui.Text($"{n++}.", 12.5, "Muted"), Ui.Selectable(step, 12.5).At(1)), 5);
        var recheck = Ui.AsyncBtn("Volver a comprobar", async () =>
        {
            await RefreshAsync();
            if (_items.FirstOrDefault(i => i.Id == item.Id) is { } now && !IsFine(now) && Window.GetWindow(this) is { } w && !Dialogs.Silent)
                Dialogs.Info(w, "Todavía no se detecta", $"«{item.Title}» sigue sin estar disponible. {now.Detail}");
        }, "BtnPrimary", Glyph.Refresh);
        var hide = Ui.Ghost("Ocultar pasos", () => SetInline(item.Id, null));
        var buttons = Ui.Row(8, recheck, action.Url is null ? null : Ui.Ghost("Abrir de nuevo", () => Ui.OpenExternal(action.Url), Glyph.Open), hide);
        col.Add(buttons, 10);
        return Ui.Card(col, 12, "Paper");
    }

    private static string ShortUrl(string url) =>
        url.StartsWith("ms-settings:") ? "Configuración de Windows" : Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    // ---------- Confirmación antes de descargar ----------

    private sealed class InstallConfirmDialog : DialogWindow
    {
        public InstallConfirmDialog(ActaServices services, SetupAction action, Window? owner) : base("Confirmar descarga", 540, owner)
        {
            var size = Ui.Text("Consultando el tamaño…", 13, bold: true);
            var body = new StackPanel();
            body.Add(Ui.H2(action.Label));
            if (!string.IsNullOrWhiteSpace(action.Description)) body.Add(Ui.Text(action.Description), 10);
            var facts = Ui.Grid("auto,*", "auto,auto",
                Ui.Muted("Tamaño de la descarga", 12.5).M(0, 0, 16, 6), size.At(1),
                action.Url is null ? null : Ui.Muted("Fuente", 12.5).M(0, 0, 16, 0).At(0, 1),
                action.Url is null ? null : Ui.Selectable(action.Url, 12.5).At(1, 1));
            body.Add(Ui.Card(facts, 12, "Surface"), 14);
            if (action.Steps is { Length: > 0 })
            {
                body.Add(Ui.Text("Después de la descarga tendrás que hacer esto a mano:", 12.5, bold: true), 14);
                var n = 1;
                foreach (var step in action.Steps) body.Add(Ui.Grid("22,*", "auto", Ui.Text($"{n++}.", 12.5, "Muted"), Ui.Text(step, 12.5).At(1)), 5);
            }
            body.Add(Ui.Muted("No se descarga nada hasta que pulses «Descargar». Podrás cancelar en cualquier momento y reintentar después.", 12), 14);
            SetBody(body);
            var ok = Ui.Primary("Descargar", () => DialogResult = true, Glyph.Download);
            ok.IsDefault = true;
            SetFooter(CancelButton(), ok);

            Loaded += async (_, _) =>
            {
                long? bytes = action.Bytes;
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    bytes = await services.Setup.ResolveSizeAsync(action, cts.Token) ?? action.Bytes;
                }
                catch (Exception ex) { Log.Warn($"No se pudo consultar el tamaño de «{action.Id}»: {ex.Message}"); }
                size.Text = bytes is > 0 ? $"{(action.Id.StartsWith("modelo-chat:") || action.Bytes is null ? "" : "≈ ")}{TimeFormat.Bytes(bytes.Value)}" : "Tamaño no disponible (la fuente no lo informa)";
            };
        }
    }
}
