using System.Text;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Kanban.Mobile.Markdown;

// Non-UI part of the renderer: the shared Markdig pipeline and the plain-text preview helper.
// This file deliberately depends only on the BCL and Markdig.
public static partial class MarkdownRenderer
{
    /// <summary>
    /// GitHub-flavoured subset. Deliberately not UseAdvancedExtensions(): math ($...$), single-tilde
    /// subscript, generic attributes ({...}) and list extras (a. / i.) misparse ordinary agent prose
    /// such as "$5 or $10", "~5 min ... ~10 min", or "A. Something".
    /// </summary>
    internal static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseTaskLists()
        .UseAutoLinks()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .UseAlertBlocks()
        .Build();

    /// <summary>
    /// Strips Markdown for one-line previews: drops heading marks, emphasis, link URLs (keeps link text),
    /// code fences (keeps the code), collapses all whitespace to single spaces and truncates with "…"
    /// so the result is at most <paramref name="maxChars"/> characters long. Never throws.
    /// </summary>
    public static string ToPlainText(string markdown, int maxChars)
    {
        if (string.IsNullOrEmpty(markdown) || maxChars <= 0) return "";
        string text;
        try
        {
            var doc = Markdig.Markdown.Parse(markdown, Pipeline);
            var sb = new StringBuilder(Math.Min(markdown.Length, maxChars * 2 + 16));
            // Gather a bit more than needed so whitespace collapsing still leaves enough text.
            var budget = (long)maxChars * 2 + 64;
            PlainBlocks(doc, sb, budget);
            text = sb.ToString();
        }
        catch
        {
            text = markdown;
        }
        return Truncate(CollapseWhitespace(text), maxChars);
    }

    private static void PlainBlocks(ContainerBlock container, StringBuilder sb, long budget)
    {
        foreach (var block in container)
        {
            if (sb.Length > budget) return;
            switch (block)
            {
                case LinkReferenceDefinitionGroup:
                case LinkReferenceDefinition:
                case ThematicBreakBlock:
                case BlankLineBlock:
                    break;
                case CodeBlock code:
                    sb.Append(' ').Append(code.Lines.ToString()).Append(' ');
                    break;
                case HtmlBlock html:
                    sb.Append(' ').Append(StripTags(html.Lines.ToString())).Append(' ');
                    break;
                case LeafBlock leaf when leaf.Inline is not null:
                    sb.Append(' ');
                    PlainInlines(leaf.Inline, sb, budget);
                    sb.Append(' ');
                    break;
                case LeafBlock leaf:
                    sb.Append(' ').Append(leaf.Lines.ToString()).Append(' ');
                    break;
                case ContainerBlock child:
                    PlainBlocks(child, sb, budget);
                    break;
            }
        }
    }

    private static void PlainInlines(ContainerInline container, StringBuilder sb, long budget)
    {
        for (var node = container.FirstChild; node is not null; node = node.NextSibling)
        {
            if (sb.Length > budget) return;
            switch (node)
            {
                case LiteralInline literal: sb.Append(literal.Content.AsSpan()); break;
                case CodeInline code: sb.Append(code.Content); break;
                case LineBreakInline: sb.Append(' '); break;
                case HtmlEntityInline entity: sb.Append(entity.Transcoded.AsSpan()); break;
                case HtmlInline html: sb.Append(html.Tag); break;
                case AutolinkInline auto: sb.Append(auto.Url); break;
                case TaskList task: sb.Append(task.Checked ? "\u2611 " : "\u2610 "); break;
                case LinkInline link when link.FirstChild is null: sb.Append(link.IsImage ? "" : link.Url); break;
                case ContainerInline child: PlainInlines(child, sb, budget); break;
            }
        }
    }

    private static string StripTags(string html)
    {
        var sb = new StringBuilder(html.Length);
        var inTag = false;
        foreach (var c in html)
        {
            if (c == '<') inTag = true;
            else if (c == '>' && inTag) { inTag = false; sb.Append(' '); }
            else if (!inTag) sb.Append(c);
        }
        return sb.ToString();
    }

    private static string CollapseWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Truncate(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        if (maxChars == 1) return "\u2026";
        var cut = maxChars - 1;
        // Prefer a word boundary if one is reasonably close to the limit.
        var space = text.LastIndexOf(' ', cut);
        if (space >= cut * 0.6) cut = space;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd() + "\u2026";
    }
}
