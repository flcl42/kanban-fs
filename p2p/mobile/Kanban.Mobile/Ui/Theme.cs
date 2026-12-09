using Kanban.Mobile.Core;
using Kanban.Mobile.Markdown;

namespace Kanban.Mobile.Ui;

public sealed record Palette(
    bool Dark,
    Color Background, Color Surface, Color Surface2, Color Surface3, Color Line,
    Color Text, Color Muted, Color Faint,
    Color Accent, Color AccentText, Color AccentSoft, Color OnAccent,
    Color Danger, Color DangerSoft, Color Success, Color Warning, Color Scrim,
    Color MineBubble, Color OnMine, Color CodeBg);

/// <summary>Design tokens. Colors follow the system light/dark setting.</summary>
public static class Theme
{
    public static readonly Palette Light = new(
        false,
        Background: C("#F3F4F7"), Surface: C("#FFFFFF"), Surface2: C("#EBEDF1"), Surface3: C("#E0E3E9"), Line: C("#E1E4EA"),
        Text: C("#14161B"), Muted: C("#5C626D"), Faint: C("#8F95A0"),
        Accent: C("#4B4FD6"), AccentText: C("#3B3FC4"), AccentSoft: C("#E8E8FB"), OnAccent: C("#FFFFFF"),
        Danger: C("#C23B2A"), DangerSoft: C("#FBE8E5"), Success: C("#1E8E5A"), Warning: C("#B86E00"), Scrim: C("#59000000"),
        MineBubble: C("#4B4FD6"), OnMine: C("#FFFFFF"), CodeBg: C("#EEF0F4"));

    public static readonly Palette DarkPalette = new(
        true,
        Background: C("#111214"), Surface: C("#1A1B1F"), Surface2: C("#232529"), Surface3: C("#2D3035"), Line: C("#2B2E33"),
        Text: C("#ECEEF1"), Muted: C("#A3A8B1"), Faint: C("#6F747D"),
        Accent: C("#8C8EF8"), AccentText: C("#A9ABFB"), AccentSoft: C("#272852"), OnAccent: C("#101114"),
        Danger: C("#F08672"), DangerSoft: C("#3B211C"), Success: C("#4CC38A"), Warning: C("#E6A740"), Scrim: C("#8C000000"),
        MineBubble: C("#4346C4"), OnMine: C("#FFFFFF"), CodeBg: C("#141518"));

    public static Palette P { get; private set; } = Light;

    public static void Apply(AppTheme theme) => P = theme == AppTheme.Dark ? DarkPalette : Light;

    // Type scale (sp) and font families (Android system fonts).
    public const double Display = 26, Title = 20, Headline = 15.5, Body = 15.5, Meta = 13.5, Small = 12.5, Caption = 12;
    public const string Regular = "sans-serif", Medium = "sans-serif-medium", Mono = "monospace";

    // Spacing (dp).
    public const double S1 = 4, S2 = 8, S3 = 12, S4 = 16, S5 = 20, S6 = 24, S8 = 32;

    public static Color C(string hex) => Color.FromArgb(hex);

    /// <summary>Semantic color of a column (also used for its dot and pill).</summary>
    public static Color ColumnColor(string columnId) => BoardInsights.RoleOf(columnId) switch
    {
        ColumnRole.Inbox => C(P.Dark ? "#9CA3AF" : "#7C8089"),
        ColumnRole.Parked => C(P.Dark ? "#8B8B95" : "#9A968D"),
        ColumnRole.Queued => C(P.Dark ? "#8486F7" : "#4B4FD6"),
        ColumnRole.Working => C(P.Dark ? "#5AA9FA" : "#1F78D1"),
        ColumnRole.NeedsYou => C(P.Dark ? "#F2A93B" : "#C77700"),
        ColumnRole.Review => C(P.Dark ? "#C08CF5" : "#8B4FD6"),
        ColumnRole.Done => C(P.Dark ? "#4CC38A" : "#1E8E5A"),
        ColumnRole.Archived => C(P.Dark ? "#7FA894" : "#5E8A74"),
        _ => P.Muted,
    };

    public static Color Soft(Color c) => c.WithAlpha(P.Dark ? 0.18f : 0.12f);

    public static (string Short, Color Color) AgentBadge(string kind) => kind switch
    {
        "claude" => ("Cl", C("#D97757")),
        "codex" => ("Cx", C(P.Dark ? "#4CC3A0" : "#10A37F")),
        "kimi" => ("Ki", C("#3B82F6")),
        "deepseek" => ("Ds", C("#4D6BFE")),
        "opencode" => ("Oc", C("#8B8B95")),
        "devin" => ("Dv", C("#0EA5E9")),
        "" => ("—", P.Faint),
        _ => (kind.Length >= 2 ? char.ToUpperInvariant(kind[0]) + kind[1..2] : kind.ToUpperInvariant(), P.Muted),
    };

    public static string AgentName(string kind) => kind switch
    {
        "" => "No agent",
        "deepseek" => "DeepSeek",
        "opencode" => "opencode",
        _ => char.ToUpperInvariant(kind[0]) + kind[1..],
    };

    public static MarkdownStyle Markdown(double size = Body, Color? text = null) => new(
        Text: text ?? P.Text, Muted: P.Muted, Accent: P.AccentText, CodeText: P.Dark ? C("#E8C9A0") : C("#9A3E1C"),
        CodeBackground: P.CodeBg, QuoteBar: P.Surface3, QuoteText: P.Muted, Rule: P.Line,
        TableBorder: P.Line, TableHeaderBackground: P.Surface2, FontSize: size, LineHeight: 1.35);

    public static MarkdownStyle MineMarkdown() => Markdown(Body, P.OnMine) with
    {
        Muted = P.OnMine.WithAlpha(0.8f), Accent = P.OnMine, CodeText = P.OnMine, CodeBackground = C("#33000000"),
        QuoteBar = P.OnMine.WithAlpha(0.5f), QuoteText = P.OnMine.WithAlpha(0.85f),
    };
}
