using System.Text.RegularExpressions;
using Kanban.P2P.Client;

namespace Kanban.Mobile.Core;

/// <summary>One row of the chat screen.</summary>
public abstract record ChatEntry(DateTimeOffset? Time);
public sealed record RunEntry(DateTimeOffset? Time, string Title) : ChatEntry(Time);
public sealed record MessageEntry(DateTimeOffset? Time, string Kind, string Markdown, bool Pending = false) : ChatEntry(Time)
{
    public bool Mine => Kind == ChatKinds.User;
}
public sealed record ToolGroupEntry(DateTimeOffset? Time, IReadOnlyList<ChatItem> Tools) : ChatEntry(Time)
{
    public int Failed => Tools.Count(t => t.Ok == false);
    public string Summary
    {
        get
        {
            if (Tools.Count == 1) return Tools[0].Text;
            var names = Tools.Select(t => Verb(t)).Distinct().Take(3);
            return $"{Tools.Count} steps · {string.Join(", ", names)}";
        }
    }
    private static string Verb(ChatItem t)
    {
        int space = t.Text.IndexOf(' ');
        return space > 0 ? t.Text[..space].ToLowerInvariant() : (t.Tool ?? t.Text).ToLowerInvariant();
    }
}
/// <summary>A run event or a failure; a burst of errors is one entry with the rest in <see cref="Details"/>.</summary>
public sealed record StatusEntry(DateTimeOffset? Time, string Text, bool IsError, IReadOnlyList<string>? Details = null) : ChatEntry(Time);
/// <summary>The task itself (card description), pinned at the top of the conversation for context.</summary>
public sealed record TaskEntry(DateTimeOffset? Time, string Markdown) : ChatEntry(Time);
/// <summary>The card's Report section, shown as the agent's message when the logs don't already contain it.</summary>
public sealed record ReportEntry(DateTimeOffset? Time, string Markdown) : ChatEntry(Time);

public static partial class ChatTimeline
{
    /// <summary>Groups consecutive tool steps and appends replies that are still being sent.</summary>
    public static IReadOnlyList<ChatEntry> Build(IReadOnlyList<ChatItem> items, IEnumerable<string>? pendingReplies = null, CardDto? card = null)
    {
        var entries = new List<ChatEntry>();
        if (card is not null && !string.IsNullOrWhiteSpace(card.Description)) entries.Add(new TaskEntry(null, card.Description.Trim()));
        List<ChatItem>? tools = null;
        void Flush()
        {
            if (tools is { Count: > 0 }) entries.Add(new ToolGroupEntry(tools[0].Time, tools));
            tools = null;
        }
        foreach (var item in items)
        {
            if (item.Kind == ChatKinds.Tool) { (tools ??= []).Add(item); continue; }
            Flush();
            switch (item.Kind)
            {
                case ChatKinds.Run: entries.Add(new RunEntry(item.Time, item.Text)); break;
                case ChatKinds.Agent or ChatKinds.User or ChatKinds.Comment:
                    if (!string.IsNullOrWhiteSpace(item.Text)) entries.Add(new MessageEntry(item.Time, item.Kind, item.Text.Trim()));
                    break;
                case ChatKinds.Error: AddError(entries, item); break;
                default:
                    if (entries.LastOrDefault() is StatusEntry last && (last.Text == item.Text || last.Text.StartsWith(item.Text + ":", StringComparison.Ordinal))) break;
                    entries.Add(new StatusEntry(item.Time, item.Text, false));
                    break;
            }
        }
        Flush();
        if (card is not null && !string.IsNullOrWhiteSpace(card.Report) && !ReportAlreadySaid(card.Report, items))
        {
            // After the agent's last own entry, before the replies that followed it.
            int at = entries.FindLastIndex(e => e is not MessageEntry { Kind: ChatKinds.User or ChatKinds.Comment }) + 1;
            entries.Insert(Math.Max(at, entries.Count > 0 && entries[0] is TaskEntry ? 1 : 0), new ReportEntry(card.ModifiedAtUtc, card.Report.Trim()));
        }
        if (pendingReplies is not null)
            foreach (var text in pendingReplies)
                if (!entries.OfType<MessageEntry>().Any(m => m.Mine && m.Markdown.Trim() == text.Trim()))
                    entries.Add(new MessageEntry(DateTimeOffset.UtcNow, ChatKinds.User, text, Pending: true));
        return entries;
    }

    /// <summary>
    /// Runner and agent failures arrive as several lines (stderr, a sentence, the same as JSON, the runner's move).
    /// Keep one readable sentence; fold the rest into details; turn "Moved task to X … Reason: R" into "Moved to X: R".
    /// </summary>
    private static void AddError(List<ChatEntry> entries, ChatItem item)
    {
        var moved = MovedTask().Match(item.Text);
        if (moved.Success)
        {
            string text = $"Moved to {moved.Groups[1].Value}: {moved.Groups[2].Value.Trim().TrimEnd('.')}";
            int at = entries.FindLastIndex(e => e is StatusEntry { IsError: false } st && st.Text == $"Moved to {moved.Groups[1].Value}");
            if (at >= 0) entries[at] = new StatusEntry(entries[at].Time, text, false);
            else entries.Add(new StatusEntry(item.Time, text, false));
            return;
        }
        var (message, technical) = Humanize(item.Text);
        if (message.Length == 0) return;
        if (entries.LastOrDefault() is StatusEntry { IsError: true } burst)
        {
            var all = new List<string> { burst.Text };
            all.AddRange(burst.Details ?? []);
            if (all.Any(t => Same(t, message))) return;
            // A plain sentence beats a stack-trace-ish stderr line as the headline.
            bool burstTechnical = burst.Details?.Contains(TechnicalMark) == true;
            var details = (burst.Details ?? []).Where(d => d != TechnicalMark).ToList();
            if (burstTechnical && !technical) { details.Insert(0, burst.Text); entries[^1] = new StatusEntry(burst.Time, message, true, details); }
            else { details.Add(message); if (burstTechnical) details.Add(TechnicalMark); entries[^1] = burst with { Details = details }; }
            return;
        }
        entries.Add(new StatusEntry(item.Time, message, true, technical ? [TechnicalMark] : null));
    }

    private const string TechnicalMark = "\u0001technical";

    /// <summary>Drops the shell wrapper agents put around commands ("pwsh.exe" -Command "…") and JSON-doubled backslashes.</summary>
    public static string CleanCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";
        string s = command.Trim().Replace(@"\\", @"\");
        var m = ShellWrapper().Match(s);
        if (m.Success)
        {
            s = m.Groups[1].Value.Trim();
            if (s.Length > 1 && s[0] == '"' && s[^1] == '"') s = s[1..^1];
        }
        return s;
    }

    [GeneratedRegex(@"^""?[^""]*?(?:pwsh|powershell|bash|sh|zsh|cmd)(?:\.exe)?""?\s+(?:-NoProfile\s+|-NoLogo\s+)*(?:-Command|-c|/c)\s+(.+)$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ShellWrapper();

    /// <summary>True for an agent's stderr noise (a warning, not why the run stopped).</summary>
    public static bool IsTechnical(StatusEntry status) => status.Details?.Contains(TechnicalMark) == true;

    /// <summary>Error details for display, without internal markers.</summary>
    public static IReadOnlyList<string> VisibleDetails(StatusEntry status) => (status.Details ?? []).Where(d => d != TechnicalMark).ToList();

    private static bool Same(string a, string b) => Normalize(a) == Normalize(b) || Normalize(a).Contains(Normalize(b)) || Normalize(b).Contains(Normalize(a));
    private static string Normalize(string s) => NonWord().Replace(s.ToLowerInvariant(), "");

    private static (string Message, bool Technical) Humanize(string text)
    {
        text = text.Trim();
        var json = JsonMessage().Match(text);
        if (json.Success) return (json.Groups[1].Value.Trim(), false);
        var stderr = Stderr().Match(text);
        if (stderr.Success) return (stderr.Groups[1].Value.Trim(), true);
        return (text, false);
    }

    [GeneratedRegex(@"^Moved task to ([\w-]+):.*?Reason:\s*(.+?)(?:\s*Check logs for details\.?)?$", RegexOptions.Singleline)] private static partial Regex MovedTask();
    [GeneratedRegex(@"^\{\s*['""]message['""]\s*:\s*['""](.+?)['""]\s*[,}]", RegexOptions.Singleline)] private static partial Regex JsonMessage();
    [GeneratedRegex(@"^\w+ stderr:\s*(?:\d{4}-\d\d-\d\dT\S+\s+)?(?:ERROR|WARN|INFO|DEBUG)?\s*(?:[\w:]+:\s+)?(.+)$", RegexOptions.Singleline)] private static partial Regex Stderr();
    [GeneratedRegex(@"[^a-z0-9]+")] private static partial Regex NonWord();

    /// <summary>Drops a blockquote wrapper ("> ...") around a whole message, e.g. an agent's question in Comments.</summary>
    public static string Unquote(string markdown)
    {
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        if (!lines.Where(l => l.Trim().Length > 0).All(l => l.TrimStart().StartsWith('>'))) return markdown;
        return string.Join('\n', lines.Select(l => { var t = l.TrimStart(); return t.StartsWith("> ") ? t[2..] : t.StartsWith('>') ? t[1..] : t; }));
    }

    private static bool ReportAlreadySaid(string report, IReadOnlyList<ChatItem> items)
    {
        string probe = BoardInsights.Plain(report, 80).TrimEnd('…');
        if (probe.Length < 12) probe = report.Trim();
        return items.Any(i => i.Kind is ChatKinds.Agent or ChatKinds.Comment && BoardInsights.Plain(i.Text, 4000).Contains(probe, StringComparison.Ordinal));
    }

    /// <summary>One line about what a running agent is doing right now: its newest step or sentence.</summary>
    public static string? LatestActivity(IReadOnlyList<ChatItem> items)
    {
        var last = items.LastOrDefault(i => i.Kind is ChatKinds.Tool or ChatKinds.Agent or ChatKinds.Status);
        if (last is null) return null;
        string text = last.Kind == ChatKinds.Agent ? BoardInsights.Plain(last.Text, 140) : last.Text;
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>The newest thing the agent said, for headers and previews.</summary>
    public static string? LastAgentMessage(IReadOnlyList<ChatItem> items) =>
        items.LastOrDefault(i => i.Kind is ChatKinds.Agent or ChatKinds.Comment)?.Text;
}
