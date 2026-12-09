namespace Kanban.Mobile.Markdown;

/// <summary>Colors and metrics used by <see cref="MarkdownRenderer.Render"/>.</summary>
/// <param name="Accent">Link color.</param>
/// <param name="MonoFont">Font family for code; null selects the platform monospace font.</param>
public sealed record MarkdownStyle(
    Color Text,
    Color Muted,
    Color Accent,
    Color CodeText,
    Color CodeBackground,
    Color QuoteBar,
    Color QuoteText,
    Color Rule,
    Color TableBorder,
    Color TableHeaderBackground,
    double FontSize = 15,
    double LineHeight = 1.3,
    string? MonoFont = null);
