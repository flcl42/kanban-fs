using System.Globalization;
using System.Text;
using Markdig.Extensions.Alerts;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.Maui.Controls.Shapes;

namespace Kanban.Mobile.Markdown;

/// <summary>
/// Turns Markdown into a small native MAUI view tree: one <see cref="Label"/> with a
/// <see cref="FormattedString"/> per paragraph / list item / table cell, plus a few container views.
/// </summary>
public static partial class MarkdownRenderer
{
    private const int MaxNesting = 10;

    private static readonly string PlatformMonoFont =
#if ANDROID
        "monospace";
#elif IOS || MACCATALYST
        "Menlo";
#elif WINDOWS
        "Consolas";
#else
        "monospace";
#endif

    private static readonly string[] Bullets = ["\u2022", "\u25E6", "\u2023"];

    /// <summary>
    /// Builds a view tree for <paramref name="markdown"/>. Must be called on the UI thread.
    /// </summary>
    /// <param name="compact">Chat-bubble mode: smaller headings, tighter spacing, H1/H2 as bold paragraphs.</param>
    /// <param name="openLink">Invoked when a link is tapped. Default: http(s)/mailto via the system launcher, anything else ignored.</param>
    public static View Render(string markdown, MarkdownStyle style, bool compact = false, Func<string, Task>? openLink = null)
    {
        ArgumentNullException.ThrowIfNull(style);
        markdown ??= "";
        var ctx = new Ctx(style, compact, openLink ?? DefaultOpenLink, style.MonoFont ?? PlatformMonoFont, markdown, style.Text, 0);
        var root = new VerticalStackLayout { Spacing = ctx.ParagraphSpacing };
        if (markdown.Length == 0) return root;
        try
        {
            var doc = Markdig.Markdown.Parse(markdown, Pipeline);
            AddBlocks(root, doc, ctx);
        }
        catch
        {
            root.Children.Clear();
            root.Children.Add(PlainLabel(markdown, ctx));
        }
        return root;
    }

    private static async Task DefaultOpenLink(string url)
    {
        try
        {
            if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto))
                await Launcher.Default.OpenAsync(uri);
        }
        catch
        {
            // Opening a link must never crash the app.
        }
    }

    // ---------------------------------------------------------------- context

    private sealed record Ctx(MarkdownStyle Style, bool Compact, Func<string, Task> OpenLink, string Mono, string Source, Color TextColor, int Depth)
    {
        public double FontSize => Style.FontSize;
        public double ParagraphSpacing => FontSize * (Compact ? 0.5 : 0.75);
        public double InnerSpacing => FontSize * (Compact ? 0.3 : 0.4);
        public double ItemSpacing => FontSize * (Compact ? 0.15 : 0.25);
        public double CodeFontSize => Math.Round(FontSize * 0.85, 1);
        public double InlineCodeFontSize => Math.Round(FontSize * 0.9, 1);
        public Ctx Nested() => this with { Depth = Depth + 1 };
    }

    // ---------------------------------------------------------------- blocks

    private static void AddBlocks(Layout target, ContainerBlock container, Ctx ctx)
    {
        foreach (var block in container)
        {
            View? view;
            try
            {
                view = RenderBlock(block, ctx, isFirst: target.Children.Count == 0);
            }
            catch
            {
                view = PlainLabel(SourceOf(block, ctx), ctx);
            }
            if (view is not null) target.Children.Add(view);
        }
    }

    private static View? RenderBlock(Block block, Ctx ctx, bool isFirst)
    {
        if (ctx.Depth > MaxNesting) return PlainLabel(SourceOf(block, ctx), ctx);
        switch (block)
        {
            case BlankLineBlock:
            case LinkReferenceDefinitionGroup:
            case LinkReferenceDefinition:
                return null;
            case HeadingBlock heading:
                return RenderHeading(heading, ctx, isFirst);
            case ParagraphBlock paragraph:
                return InlineLabel(paragraph.Inline, ctx, ctx.FontSize, ctx.TextColor, bold: false);
            case ThematicBreakBlock:
                return new BoxView { HeightRequest = 1, Color = ctx.Style.Rule, Margin = new Thickness(0, ctx.FontSize * 0.25) };
            case CodeBlock code: // fenced and indented
                return RenderCode(code, ctx);
            case HtmlBlock html:
                return new Label
                {
                    Text = html.Lines.ToString().TrimEnd(),
                    TextColor = ctx.Style.Muted,
                    FontSize = Math.Round(ctx.FontSize * 0.9, 1),
                    LineHeight = ctx.Style.LineHeight,
                };
            case ListBlock list:
                return RenderList(list, ctx);
            case Table table:
                return table.IsValid() ? RenderTable(table, ctx) : PlainLabel(SourceOf(block, ctx), ctx);
            case QuoteBlock quote:
                return RenderQuote(quote, ctx);
            case LeafBlock leaf when leaf.Inline is not null:
                return InlineLabel(leaf.Inline, ctx, ctx.FontSize, ctx.TextColor, bold: false);
            case LeafBlock leaf:
                return PlainLabel(leaf.Lines.ToString(), ctx);
            case ContainerBlock container:
                return Stack(container, ctx.Nested(), ctx.ParagraphSpacing);
            default:
                return PlainLabel(SourceOf(block, ctx), ctx);
        }
    }

    private static View Stack(ContainerBlock container, Ctx ctx, double spacing)
    {
        var stack = new VerticalStackLayout { Spacing = spacing };
        AddBlocks(stack, container, ctx);
        return stack.Children.Count == 1 ? (View)stack.Children[0] : stack;
    }

    private static View RenderHeading(HeadingBlock heading, Ctx ctx, bool isFirst)
    {
        var level = Math.Clamp(heading.Level, 1, 6);
        double scale = ctx.Compact
            ? 1.0 // compact: every heading is a bold paragraph
            : level switch { 1 => 1.55, 2 => 1.3, 3 => 1.15, 4 => 1.05, 5 => 1.0, _ => 0.95 };
        var color = level >= 5 ? ctx.Style.Muted : ctx.TextColor;
        var label = InlineLabel(heading.Inline, ctx, Math.Round(ctx.FontSize * scale, 1), color, bold: true);
        if (!isFirst)
        {
            var extra = ctx.Compact ? ctx.FontSize * 0.1 : ctx.FontSize * (level <= 2 ? 0.5 : 0.3);
            label.Margin = new Thickness(0, extra, 0, 0);
        }
        return label;
    }

    private static View RenderCode(CodeBlock code, Ctx ctx)
    {
        var text = code.Lines.ToString().Replace("\t", "    ").TrimEnd('\n', '\r', ' ');
        var codeLabel = new Label
        {
            Text = text,
            FontFamily = ctx.Mono,
            FontSize = ctx.CodeFontSize,
            TextColor = ctx.Style.CodeText,
            LineHeight = Math.Min(ctx.Style.LineHeight, 1.25),
            LineBreakMode = LineBreakMode.NoWrap,
        };
        var scroller = new ScrollView
        {
            Orientation = ScrollOrientation.Horizontal,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Never,
            Content = codeLabel,
        };

        var language = (code as FencedCodeBlock)?.Info?.Trim();
        View content;
        if (string.IsNullOrEmpty(language))
        {
            codeLabel.Padding = new Thickness(12, 10);
            content = scroller;
        }
        else
        {
            codeLabel.Padding = new Thickness(12, 2, 12, 10);
            var grid = new Grid { RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto) } };
            grid.Add(new Label
            {
                Text = language,
                FontSize = Math.Round(ctx.FontSize * 0.7, 1),
                TextColor = ctx.Style.Muted,
                HorizontalOptions = LayoutOptions.End,
                Padding = new Thickness(12, 6, 12, 0),
                LineBreakMode = LineBreakMode.TailTruncation,
            }, 0, 0);
            grid.Add(scroller, 0, 1);
            content = grid;
        }

        return new Border
        {
            BackgroundColor = ctx.Style.CodeBackground,
            StrokeThickness = 0,
            Stroke = Colors.Transparent,
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            Padding = 0,
            Content = content,
        };
    }

    private static View RenderQuote(QuoteBlock quote, Ctx ctx)
    {
        var inner = ctx.Nested() with { TextColor = ctx.Style.QuoteText };
        var stack = new VerticalStackLayout { Spacing = ctx.InnerSpacing };
        if (quote is AlertBlock alert)
        {
            var kind = alert.Kind.ToString();
            if (kind.Length > 0)
                stack.Children.Add(new Label
                {
                    Text = char.ToUpperInvariant(kind[0]) + kind[1..].ToLowerInvariant(),
                    FontSize = ctx.FontSize,
                    FontAttributes = FontAttributes.Bold,
                    TextColor = ctx.Style.Accent,
                });
        }
        AddBlocks(stack, quote, inner);

        var grid = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(new GridLength(3)), new ColumnDefinition(GridLength.Star) },
            ColumnSpacing = 10,
        };
        grid.Add(Fill(ctx.Style.QuoteBar), 0, 0);
        grid.Add(stack.Children.Count == 1 ? (View)stack.Children[0] : stack, 1, 0);
        return grid;
    }

    private static View RenderList(ListBlock list, Ctx ctx)
    {
        var inner = ctx.Nested();
        var items = list.OfType<ListItemBlock>().ToList();
        var stack = new VerticalStackLayout { Spacing = list.IsLoose ? ctx.InnerSpacing : ctx.ItemSpacing };

        var start = 1;
        if (list.IsOrdered && !string.IsNullOrEmpty(list.OrderedStart)
            && int.TryParse(list.OrderedStart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            start = parsed;
        var delimiter = list.OrderedDelimiter == ')' ? ")" : ".";

        var hasTask = items.Any(i => TaskOf(i) is not null);
        double markerWidth;
        if (list.IsOrdered)
        {
            var maxDigits = Math.Max(
                (start + Math.Max(items.Count - 1, 0)).ToString(CultureInfo.InvariantCulture).Length,
                start.ToString(CultureInfo.InvariantCulture).Length);
            markerWidth = ctx.FontSize * (0.6 * (maxDigits + 1) + 0.1);
        }
        else
        {
            markerWidth = ctx.FontSize * 0.9;
        }
        if (hasTask) markerWidth = Math.Max(markerWidth, ctx.FontSize * 1.25);

        var bullet = Bullets[Math.Min(ListDepth(list), Bullets.Length - 1)];
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            try
            {
                stack.Children.Add(RenderListItem(item, inner, list.IsOrdered ? (start + index).ToString(CultureInfo.InvariantCulture) + delimiter : bullet, list.IsOrdered, markerWidth));
            }
            catch
            {
                stack.Children.Add(PlainLabel(SourceOf(item, ctx), ctx));
            }
        }
        return stack;
    }

    private static int ListDepth(ListBlock list)
    {
        var depth = 0;
        for (var parent = list.Parent; parent is not null; parent = parent.Parent)
            if (parent is ListBlock) depth++;
        return depth;
    }

    private static TaskList? TaskOf(ListItemBlock item)
        => item.Count > 0 && item[0] is ParagraphBlock { Inline.FirstChild: TaskList task } ? task : null;

    private static View RenderListItem(ListItemBlock item, Ctx ctx, string marker, bool ordered, double markerWidth)
    {
        var task = TaskOf(item);
        var itemCtx = task is { Checked: true } ? ctx with { TextColor = ctx.Style.Muted } : ctx;
        var markerLabel = new Label
        {
            Text = task is null ? marker : (task.Checked ? "\u2611\uFE0E" : "\u2610\uFE0E"),
            FontSize = ctx.FontSize,
            LineHeight = ctx.Style.LineHeight,
            TextColor = task is { Checked: false } ? ctx.TextColor : ctx.Style.Muted,
            HorizontalTextAlignment = ordered && task is null ? TextAlignment.End : TextAlignment.Center,
            VerticalOptions = LayoutOptions.Start,
        };

        View content;
        if (item.Count == 1 && item[0] is ParagraphBlock only)
        {
            content = InlineLabel(only.Inline, itemCtx, ctx.FontSize, itemCtx.TextColor, bold: false);
        }
        else if (item.Count == 0)
        {
            content = new Label { Text = "", FontSize = ctx.FontSize };
        }
        else
        {
            var body = new VerticalStackLayout { Spacing = ctx.InnerSpacing };
            AddBlocks(body, item, itemCtx);
            content = body;
        }

        var grid = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(new GridLength(markerWidth)), new ColumnDefinition(GridLength.Star) },
            ColumnSpacing = ctx.FontSize * 0.35,
        };
        grid.Add(markerLabel, 0, 0);
        grid.Add(content, 1, 0);
        return grid;
    }

    private static View RenderTable(Table table, Ctx ctx)
    {
        var rows = table.OfType<TableRow>().ToList();
        var columnCount = 0;
        foreach (var row in rows)
        {
            var count = 0;
            foreach (var cell in row.OfType<TableCell>())
                count = Math.Max(count, (cell.ColumnIndex >= 0 ? cell.ColumnIndex : count) + Math.Max(1, cell.ColumnSpan));
            columnCount = Math.Max(columnCount, count);
        }
        if (rows.Count == 0 || columnCount == 0) return PlainLabel(SourceOf(table, ctx), ctx);

        // Layout: thin 1px tracks between cells hold the border lines, so borders cost
        // (columns + rows + 2) empty views in total instead of one Border per cell.
        var grid = new Grid { HorizontalOptions = LayoutOptions.Start, ColumnSpacing = 0, RowSpacing = 0 };
        for (var c = 0; c < columnCount; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        }
        grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1)));
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(new GridLength(1)));
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        }
        grid.RowDefinitions.Add(new RowDefinition(new GridLength(1)));
        var allColumns = columnCount * 2 + 1;
        var allRows = rows.Count * 2 + 1;

        for (var r = 0; r < rows.Count; r++)
        {
            if (!rows[r].IsHeader) continue;
            var background = Fill(ctx.Style.TableHeaderBackground);
            grid.Add(background, 0, r * 2 + 1);
            Grid.SetColumnSpan(background, allColumns);
        }

        var maxCellWidth = Math.Max(160, ctx.FontSize * 18);
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            var next = 0;
            foreach (var cell in row.OfType<TableCell>())
            {
                var column = cell.ColumnIndex >= 0 ? cell.ColumnIndex : next;
                var span = Math.Max(1, cell.ColumnSpan);
                next = column + span;
                if (column >= columnCount) continue;
                span = Math.Min(span, columnCount - column);

                var alignment = column < table.ColumnDefinitions.Count ? table.ColumnDefinitions[column].Alignment : null;
                var label = CellLabel(cell, ctx, row.IsHeader);
                label.Padding = new Thickness(8, 5);
                label.MaximumWidthRequest = maxCellWidth;
                label.HorizontalTextAlignment = alignment switch
                {
                    TableColumnAlign.Center => TextAlignment.Center,
                    TableColumnAlign.Right => TextAlignment.End,
                    _ => TextAlignment.Start,
                };
                label.VerticalOptions = LayoutOptions.Center;
                grid.Add(label, column * 2 + 1, r * 2 + 1);
                if (span > 1) Grid.SetColumnSpan(label, span * 2 - 1);
            }
        }

        for (var c = 0; c <= columnCount; c++)
        {
            var line = Fill(ctx.Style.TableBorder);
            grid.Add(line, c * 2, 0);
            Grid.SetRowSpan(line, allRows);
        }
        for (var r = 0; r <= rows.Count; r++)
        {
            var line = Fill(ctx.Style.TableBorder);
            grid.Add(line, 0, r * 2);
            Grid.SetColumnSpan(line, allColumns);
        }

        return new ScrollView
        {
            Orientation = ScrollOrientation.Horizontal,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Never,
            Content = grid,
        };
    }

    private static Label CellLabel(TableCell cell, Ctx ctx, bool header)
    {
        var builder = new InlineBuilder(ctx, ctx.FontSize, ctx.TextColor, header);
        var first = true;
        foreach (var block in cell)
        {
            if (block is not LeafBlock leaf) continue;
            if (!first) builder.AppendRaw("\n");
            first = false;
            if (leaf.Inline is not null) builder.Walk(leaf.Inline);
            else builder.AppendRaw(leaf.Lines.ToString());
        }
        return builder.BuildLabel();
    }

    // ---------------------------------------------------------------- helpers

    private static Label InlineLabel(ContainerInline? inline, Ctx ctx, double fontSize, Color color, bool bold)
    {
        var builder = new InlineBuilder(ctx, fontSize, color, bold);
        if (inline is not null) builder.Walk(inline);
        return builder.BuildLabel();
    }

    private static Label PlainLabel(string text, Ctx ctx) => new()
    {
        Text = text,
        FontSize = ctx.FontSize,
        TextColor = ctx.TextColor,
        LineHeight = ctx.Style.LineHeight,
    };

    /// <summary>
    /// A colored rectangle with no intrinsic size (unlike BoxView's 40x40 default), so it only
    /// fills the grid tracks it is placed in and never stretches Auto rows/columns.
    /// </summary>
    private static ContentView Fill(Color color) => new() { BackgroundColor = color };

    private static string SourceOf(MarkdownObject node, Ctx ctx)
    {
        try
        {
            var span = node.Span;
            if (span.Start >= 0 && span.End >= span.Start && span.Start < ctx.Source.Length)
                return ctx.Source.Substring(span.Start, Math.Min(span.End, ctx.Source.Length - 1) - span.Start + 1);
        }
        catch
        {
            // fall through
        }
        return node is LeafBlock leaf ? leaf.Lines.ToString() : "";
    }

    // ---------------------------------------------------------------- inlines

    private readonly record struct RunStyle(bool Bold, bool Italic, bool Strike, bool Code, bool Muted, string? Link);

    /// <summary>Accumulates inline text into as few <see cref="Span"/>s as possible (one per style run).</summary>
    private sealed class InlineBuilder(Ctx ctx, double fontSize, Color color, bool bold)
    {
        private readonly List<(string Text, RunStyle Style)> _runs = [];
        private readonly StringBuilder _run = new();
        private RunStyle _current;

        public void Walk(ContainerInline container) => WalkChildren(container.FirstChild, default);

        public void AppendRaw(string text) => Append(text, default);

        private void WalkChildren(Inline? node, RunStyle style)
        {
            for (; node is not null; node = node.NextSibling) Visit(node, style);
        }

        private void Visit(Inline node, RunStyle style)
        {
            switch (node)
            {
                case LiteralInline literal:
                    Append(literal.Content.ToString(), style);
                    break;
                case CodeInline code:
                    Append("\u00A0" + code.Content + "\u00A0", style with { Code = true });
                    break;
                case LineBreakInline lineBreak:
                    Append(lineBreak.IsHard ? "\n" : " ", style);
                    break;
                case EmphasisInline emphasis:
                    WalkChildren(emphasis.FirstChild, ApplyEmphasis(emphasis, style));
                    break;
                case TaskList task:
                    // List items draw their own checkbox marker; this only fires for a stray task marker.
                    var drawnByItem = task.PreviousSibling is null
                        && task.Parent?.ParentBlock is ParagraphBlock { Parent: ListItemBlock item } paragraph
                        && TaskOf(item) == task && item[0] == paragraph;
                    if (!drawnByItem)
                        Append(task.Checked ? "\u2611\uFE0E " : "\u2610\uFE0E ", style);
                    break;
                case LinkInline link:
                    VisitLink(link, style);
                    break;
                case AutolinkInline auto:
                    Append(auto.Url, style with { Link = auto.IsEmail ? "mailto:" + auto.Url : auto.Url });
                    break;
                case HtmlEntityInline entity:
                    Append(entity.Transcoded.ToString(), style);
                    break;
                case HtmlInline html:
                    Append(html.Tag ?? "", style with { Muted = true });
                    break;
                case ContainerInline container:
                    WalkChildren(container.FirstChild, style);
                    break;
                    // Unknown leaf inlines are skipped.
            }
        }

        private void VisitLink(LinkInline link, RunStyle style)
        {
            var url = link.GetDynamicUrl?.Invoke() ?? link.Url;
            var linkStyle = string.IsNullOrWhiteSpace(url) ? style : style with { Link = url };
            if (link.IsImage)
            {
                var alt = new StringBuilder();
                CollectText(link, alt);
                var text = alt.ToString().Trim();
                Append(text.Length > 0 ? text : "image", linkStyle);
            }
            else if (link.FirstChild is null)
            {
                Append(url ?? "", linkStyle);
            }
            else
            {
                WalkChildren(link.FirstChild, linkStyle);
            }
        }

        private static void CollectText(ContainerInline container, StringBuilder sb)
        {
            for (var node = container.FirstChild; node is not null; node = node.NextSibling)
            {
                switch (node)
                {
                    case LiteralInline literal: sb.Append(literal.Content.ToString()); break;
                    case CodeInline code: sb.Append(code.Content); break;
                    case LineBreakInline: sb.Append(' '); break;
                    case HtmlEntityInline entity: sb.Append(entity.Transcoded.ToString()); break;
                    case ContainerInline child: CollectText(child, sb); break;
                }
            }
        }

        private static RunStyle ApplyEmphasis(EmphasisInline emphasis, RunStyle style) => emphasis.DelimiterChar switch
        {
            '*' or '_' when emphasis.DelimiterCount >= 3 => style with { Bold = true, Italic = true },
            '*' or '_' when emphasis.DelimiterCount == 2 => style with { Bold = true },
            '*' or '_' => style with { Italic = true },
            '~' => style with { Strike = true },
            _ => style,
        };

        private void Append(string text, RunStyle style)
        {
            if (text.Length == 0) return;
            if (_run.Length > 0 && style != _current) Flush();
            _current = style;
            _run.Append(text);
        }

        private void Flush()
        {
            if (_run.Length == 0) return;
            _runs.Add((_run.ToString(), _current));
            _run.Clear();
        }

        public Label BuildLabel()
        {
            Flush();
            // Leading whitespace only appears after a skipped task-list marker ("[ ] text").
            while (_runs.Count > 0 && _runs[0].Text.TrimStart(' ').Length == 0) _runs.RemoveAt(0);
            if (_runs.Count > 0) _runs[0] = (_runs[0].Text.TrimStart(' '), _runs[0].Style);
            var label = new Label
            {
                FontSize = fontSize,
                TextColor = color,
                LineHeight = ctx.Style.LineHeight,
                FontAttributes = bold ? FontAttributes.Bold : FontAttributes.None,
            };
            // Fast path: unformatted paragraph → plain Text, no spannable.
            if (_runs.Count == 0)
            {
                label.Text = "";
                return label;
            }
            if (_runs.Count == 1 && _runs[0].Style == default)
            {
                label.Text = _runs[0].Text;
                return label;
            }
            var formatted = new FormattedString();
            foreach (var (text, style) in _runs) formatted.Spans.Add(CreateSpan(text, style));
            label.FormattedText = formatted;
            return label;
        }

        private Span CreateSpan(string text, RunStyle style)
        {
            var attributes = FontAttributes.None;
            if (bold || style.Bold) attributes |= FontAttributes.Bold;
            if (style.Italic) attributes |= FontAttributes.Italic;
            var decorations = TextDecorations.None;
            if (style.Strike) decorations |= TextDecorations.Strikethrough;
            if (style.Link is not null) decorations |= TextDecorations.Underline;

            var span = new Span
            {
                Text = text,
                FontSize = style.Code ? Math.Min(fontSize, ctx.InlineCodeFontSize) : fontSize,
                TextColor = style.Link is not null ? ctx.Style.Accent
                    : style.Code ? ctx.Style.CodeText
                    : style.Muted ? ctx.Style.Muted
                    : color,
                FontAttributes = attributes,
                TextDecorations = decorations,
            };
            if (style.Code)
            {
                span.FontFamily = ctx.Mono;
                span.BackgroundColor = ctx.Style.CodeBackground;
            }
            if (style.Link is { } url)
            {
                var open = ctx.OpenLink;
                var tap = new TapGestureRecognizer();
                tap.Tapped += async (_, _) =>
                {
                    try { await open(url); }
                    catch { /* a failing link handler must never crash the app */ }
                };
                span.GestureRecognizers.Add(tap);
            }
            return span;
        }
    }
}
