using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Acta.Core.Formatting;

namespace Acta.App;

/// <summary>
/// Dibuja con formato lo que escriben Claude y el modelo local: títulos, negritas, listas y tablas,
/// en vez de los asteriscos y barras del Markdown. El texto sigue pudiéndose seleccionar y copiar.
/// </summary>
public static partial class Rich
{
    [GeneratedRegex(@"\[\d+\]")]
    private static partial Regex CitationRegex();

    /// <summary>Texto con formato si lo trae; si es un párrafo sencillo, el texto seleccionable de siempre.</summary>
    /// <param name="maxTableColumns">Tablas con más columnas se muestran como fichas, una por fila (caben mejor en un panel estrecho).</param>
    public static FrameworkElement View(string? text, double size = 13.5, int maxTableColumns = 3, string brush = "Ink")
    {
        if (!Markdown.HasFormatting(text)) return Ui.Selectable(text, size, brush);
        var box = new RichTextBox
        {
            IsReadOnly = true, IsReadOnlyCaretVisible = false, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(-3, 0, -3, 0),
            IsTabStop = false, IsDocumentEnabled = false, AcceptsTab = false, IsUndoEnabled = false, MinHeight = 0, Foreground = Ui.B(brush),
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Document = Document(text!, size, maxTableColumns, brush),
        };
        // La rueda del ratón mueve el chat, no este cuadro (que no tiene nada que desplazar).
        box.PreviewMouseWheel += (sender, e) =>
        {
            if (e.Handled || VisualTreeHelper.GetParent((DependencyObject)sender) is not UIElement parent) return;
            e.Handled = true;
            parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = sender });
        };
        return box;
    }

    public static FlowDocument Document(string markdown, double size, int maxTableColumns, string brush = "Ink")
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0), FontFamily = Ui.Font("UiFont"), FontSize = size, Foreground = Ui.B(brush),
            TextAlignment = TextAlignment.Left, IsOptimalParagraphEnabled = false, IsHyphenationEnabled = false, LineHeight = size * 1.45,
        };
        foreach (var block in Markdown.Parse(markdown))
        {
            switch (block.Kind)
            {
                case MdKind.Heading:
                    var heading = Para(block.Spans, size, new Thickness(0, doc.Blocks.Count == 0 ? 0 : 6, 0, 6));
                    heading.FontWeight = FontWeights.SemiBold;
                    heading.FontSize = block.Level switch { 1 => size + 3, 2 => size + 1.5, _ => size + 0.5 };
                    heading.LineHeight = double.NaN;
                    doc.Blocks.Add(heading);
                    break;
                case MdKind.Paragraph:
                    doc.Blocks.Add(Para(block.Spans, size, new Thickness(0, 0, 0, 8)));
                    break;
                case MdKind.Quote:
                    var quote = Para(block.Spans, size, new Thickness(0, 0, 0, 8));
                    quote.BorderBrush = Ui.B("Accent");
                    quote.BorderThickness = new Thickness(3, 0, 0, 0);
                    quote.Padding = new Thickness(10, 0, 0, 0);
                    quote.Foreground = Ui.B("Muted");
                    doc.Blocks.Add(quote);
                    break;
                case MdKind.Code:
                    doc.Blocks.Add(new Paragraph(new Run(block.Code))
                    {
                        FontFamily = Ui.Font("MonoFont"), FontSize = size - 1.5, Background = Ui.B("Sunken"), Padding = new Thickness(8, 6, 8, 6),
                        Margin = new Thickness(0, 0, 0, 8), LineHeight = double.NaN,
                    });
                    break;
                case MdKind.Rule:
                    doc.Blocks.Add(new Paragraph { BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 4, 0, 8), FontSize = 1, LineHeight = double.NaN });
                    break;
                case MdKind.List:
                    var at = 0;
                    doc.Blocks.Add(ListOf(block.Items, ref at, 0, size));
                    break;
                case MdKind.Table:
                    if (block.Header.Count <= maxTableColumns) doc.Blocks.Add(TableOf(block, size));
                    else foreach (var card in Cards(block, size)) doc.Blocks.Add(card);
                    break;
            }
        }
        if (doc.Blocks.LastBlock is { } lastBlock) lastBlock.Margin = new Thickness(lastBlock.Margin.Left, lastBlock.Margin.Top, lastBlock.Margin.Right, 0);
        return doc;
    }

    private static Paragraph Para(IEnumerable<MdSpan> spans, double size, Thickness margin)
    {
        var p = new Paragraph { Margin = margin };
        AddSpans(p.Inlines, spans, size);
        return p;
    }

    private static void AddSpans(InlineCollection inlines, IEnumerable<MdSpan> spans, double size)
    {
        foreach (var span in spans)
        {
            if (span.Code)
            {
                inlines.Add(Styled(new Run(span.Text) { FontFamily = Ui.Font("MonoFont"), FontSize = size - 1, Background = Ui.B("Sunken") }, span));
                continue;
            }
            // Las citas «[1]» se distinguen del texto: remiten a la lista de fuentes.
            var at = 0;
            foreach (Match m in CitationRegex().Matches(span.Text))
            {
                AddText(inlines, span.Text[at..m.Index], span);
                inlines.Add(new Run(m.Value) { Foreground = Ui.B("Accent"), FontWeight = FontWeights.SemiBold, FontSize = size - 2 });
                at = m.Index + m.Length;
            }
            AddText(inlines, span.Text[at..], span);
        }
    }

    private static void AddText(InlineCollection inlines, string text, MdSpan span)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) inlines.Add(new LineBreak());
            if (lines[i].Length > 0) inlines.Add(Styled(new Run(lines[i]), span));
        }
    }

    private static Run Styled(Run run, MdSpan span)
    {
        if (span.Bold) run.FontWeight = FontWeights.SemiBold;
        if (span.Italic) run.FontStyle = FontStyles.Italic;
        return run;
    }

    /// <summary>Lista con sus sublistas: los elementos de más nivel cuelgan del anterior.</summary>
    private static List ListOf(List<MdItem> items, ref int at, int level, double size)
    {
        var first = items[at];
        var list = new List
        {
            MarkerStyle = first.Checked is not null ? TextMarkerStyle.None : first.Number is not null ? TextMarkerStyle.Decimal : level == 0 ? TextMarkerStyle.Disc : TextMarkerStyle.Circle,
            StartIndex = Math.Max(1, first.Number ?? 1), Margin = new Thickness(0, 0, 0, level == 0 ? 8 : 0), Padding = new Thickness(first.Checked is not null ? 2 : 20, 0, 0, 0), MarkerOffset = 6,
        };
        while (at < items.Count && items[at].Level >= level)
        {
            var item = items[at];
            if (item.Level > level && list.ListItems.LastListItem is { } parent)
            {
                parent.Blocks.Add(ListOf(items, ref at, item.Level, size));
                continue;
            }
            var p = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
            if (item.Checked is { } done) p.Inlines.Add(new Run(done ? "☑  " : "☐  ") { Foreground = Ui.B(done ? "Accent" : "Muted") });
            AddSpans(p.Inlines, item.Spans, size);
            list.ListItems.Add(new ListItem(p));
            at++;
        }
        return list;
    }

    private static Table TableOf(MdBlock block, double size)
    {
        var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 2, 0, 10), FontSize = size - 1, LineHeight = double.NaN, BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(1, 1, 1, 0) };
        // Cada columna recibe ancho según lo que contiene, para que la de texto largo no quede estrujada.
        for (var c = 0; c < block.Header.Count; c++)
        {
            var longest = block.Rows.Select(r => c < r.Count ? Markdown.Text(r[c]).Length : 0).Append(Markdown.Text(block.Header[c]).Length).Max();
            table.Columns.Add(new TableColumn { Width = new GridLength(Math.Clamp(longest, 7, 42), GridUnitType.Star) });
        }
        var group = new TableRowGroup();
        TableRow Row(IReadOnlyList<IReadOnlyList<MdSpan>> cells, bool header)
        {
            var row = new TableRow { Background = header ? Ui.B("Sunken") : null, FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal };
            for (var c = 0; c < block.Header.Count; c++)
            {
                var p = new Paragraph { Margin = new Thickness(0), TextAlignment = TextAlignment.Left };
                if (c < cells.Count) AddSpans(p.Inlines, cells[c], size - 1);
                row.Cells.Add(new TableCell(p) { Padding = new Thickness(7, 4, 7, 5), BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(0, 0, c < block.Header.Count - 1 ? 1 : 0, 1) });
            }
            return row;
        }
        if (block.Header.Any(h => Markdown.Text(h).Trim().Length > 0)) group.Rows.Add(Row(block.Header, true));
        foreach (var row in block.Rows) group.Rows.Add(Row(row, false));
        table.RowGroups.Add(group);
        return table;
    }

    /// <summary>Una tabla ancha, fila a fila: el primer dato como título y debajo cada columna con su nombre.</summary>
    private static IEnumerable<Block> Cards(MdBlock block, double size)
    {
        for (var r = 0; r < block.Rows.Count; r++)
        {
            var row = block.Rows[r];
            var p = new Paragraph
            {
                Margin = new Thickness(0, 0, 0, r == block.Rows.Count - 1 ? 10 : 6), Padding = new Thickness(10, 6, 10, 7), Background = Ui.B("Surface"),
                BorderBrush = Ui.B("Line"), BorderThickness = new Thickness(1), FontSize = size - 0.5,
            };
            var title = new Span { FontWeight = FontWeights.SemiBold };
            AddSpans(title.Inlines, row.Count > 0 ? row[0] : [], size - 0.5);
            p.Inlines.Add(title);
            for (var c = 1; c < row.Count; c++)
            {
                if (Markdown.Text(row[c]).Trim().Length == 0) continue;
                p.Inlines.Add(new LineBreak());
                var name = c < block.Header.Count ? Markdown.Text(block.Header[c]).Trim() : "";
                if (name.Length > 0) p.Inlines.Add(new Run(name + ": ") { Foreground = Ui.B("Muted") });
                AddSpans(p.Inlines, row[c], size - 0.5);
            }
            yield return p;
        }
    }
}
