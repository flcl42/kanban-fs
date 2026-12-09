using System.Text.RegularExpressions;
using Kanban.P2P.Client;

namespace Kanban.Mobile.Core;

/// <summary>What a column means for the person holding the phone.</summary>
public enum ColumnRole { Inbox, Parked, Queued, Working, NeedsYou, Review, Done, Archived, Other }

/// <summary>A one-tap step that moves a card forward ("Start", "Resume", "Confirm").</summary>
public sealed record FlowStep(string Label, string ToColumn);

public sealed record InboxSection(string Key, string Title, string Subtitle, IReadOnlyList<CardDto> Cards);

/// <summary>Mobile-first reading of a board: triage sections, next steps and short previews.</summary>
public static partial class BoardInsights
{
    public static ColumnRole RoleOf(string columnId) => columnId.ToLowerInvariant() switch
    {
        "new" or "inbox" or "ideas" => ColumnRole.Inbox,
        "later" or "someday" or "icebox" => ColumnRole.Parked,
        "backlog" or "todo" or "queue" or "ready" => ColumnRole.Queued,
        "doing" or "in-progress" or "progress" or "wip" => ColumnRole.Working,
        "blocked" or "waiting" or "question" or "questions" => ColumnRole.NeedsYou,
        "review" or "verify" or "qa" => ColumnRole.Review,
        "done" => ColumnRole.Done,
        "confirmed" or "archive" or "archived" or "closed" => ColumnRole.Archived,
        _ => ColumnRole.Other,
    };

    /// <summary>The obvious next column for a card, if the board has it.</summary>
    public static FlowStep? NextStep(BoardSnapshot board, CardDto card)
    {
        FlowStep? To(string label, params ColumnRole[] roles)
        {
            foreach (var role in roles)
                if (board.Columns.FirstOrDefault(c => RoleOf(c.Id) == role && c.Id != card.Column) is { } column)
                    return new FlowStep(label, column.Id);
            return null;
        }
        return RoleOf(card.Column) switch
        {
            ColumnRole.Inbox or ColumnRole.Parked or ColumnRole.Other => To("Start", ColumnRole.Queued),
            ColumnRole.NeedsYou => To("Resume", ColumnRole.Queued),
            ColumnRole.Queued => To("Park", ColumnRole.Parked, ColumnRole.Inbox),
            ColumnRole.Working => card.Active ? null : To("Done", ColumnRole.Done),
            ColumnRole.Review => To("Approve", ColumnRole.Done, ColumnRole.Archived),
            ColumnRole.Done => To("Confirm", ColumnRole.Archived),
            ColumnRole.Archived => To("Reopen", ColumnRole.Queued),
            _ => null,
        };
    }

    /// <summary>Where new cards go: the board's "new" column, else the first inbox-like column, else the first column.</summary>
    public static string? NewCardColumn(BoardSnapshot? board)
    {
        if (board is null || board.Columns.Count == 0) return null;
        return (board.Columns.FirstOrDefault(c => c.Id == "new")
            ?? board.Columns.FirstOrDefault(c => RoleOf(c.Id) == ColumnRole.Inbox)
            ?? board.Columns[0]).Id;
    }

    /// <summary>Column the agent picks work up from (where "Start now" sends a new card).</summary>
    public static string? QueueColumn(BoardSnapshot? board) =>
        board?.Columns.FirstOrDefault(c => RoleOf(c.Id) == ColumnRole.Queued)?.Id;

    /// <summary>Triage view: what needs you, what is running, what is next, what finished.</summary>
    public static IReadOnlyList<InboxSection> Inbox(BoardSnapshot board)
    {
        IEnumerable<CardDto> In(params ColumnRole[] roles) =>
            board.Columns.Where(c => roles.Contains(RoleOf(c.Id))).SelectMany(c => c.Cards);
        var needsYou = In(ColumnRole.NeedsYou).OrderByDescending(Recency).ToList();
        var review = In(ColumnRole.Review).OrderByDescending(Recency).ToList();
        var working = board.Columns.SelectMany(c => c.Cards)
            .Where(c => c.Active || RoleOf(c.Column) == ColumnRole.Working).OrderByDescending(Recency).ToList();
        var queued = In(ColumnRole.Queued).Where(c => !c.Active).ToList();
        var inbox = In(ColumnRole.Inbox).ToList();
        var done = In(ColumnRole.Done).OrderByDescending(Recency).ToList();
        var sections = new List<InboxSection>();
        if (needsYou.Count > 0) sections.Add(new("needs-you", "Waiting for you", Plural(needsYou.Count, "agent is asking", "agents are asking"), needsYou));
        if (working.Count > 0) sections.Add(new("working", "Working", Plural(working.Count(c => c.Active), "agent running", "agents running"), working));
        if (review.Count > 0) sections.Add(new("review", "To review", Plural(review.Count, "result", "results"), review));
        if (queued.Count > 0) sections.Add(new("queued", "Up next", "Agents pick these up", queued));
        if (done.Count > 0) sections.Add(new("done", "Ready to confirm", "Finished by agents", done));
        if (inbox.Count > 0) sections.Add(new("new", "New", "Not started", inbox));
        return sections;
    }

    /// <summary>Cards whose title, text, project or tags contain every word of the query.</summary>
    public static IReadOnlyList<CardDto> Search(BoardSnapshot? board, string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (board is null || words.Length == 0) return [];
        return board.Columns.SelectMany(c => c.Cards)
            .Select(c => (Card: c, Hay: string.Join(" ", c.Title, c.Project, string.Join(" ", c.Tags), c.Model, c.Description, c.Report)))
            .Where(x => words.All(w => x.Hay.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(x => words.All(w => x.Card.Title.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(x => Recency(x.Card))
            .Select(x => x.Card).Take(50).ToList();
    }

    public static int AttentionCount(BoardSnapshot? board) =>
        board?.Columns.Where(c => RoleOf(c.Id) is ColumnRole.NeedsYou or ColumnRole.Review).Sum(c => c.Cards.Count) ?? 0;

    private static DateTimeOffset Recency(CardDto card) => card.ModifiedAtUtc ?? DateTimeOffset.MinValue;

    private static string Plural(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";

    /// <summary>One line that tells the user why to open the card.</summary>
    public static string Preview(CardDto card)
    {
        string text = RoleOf(card.Column) switch
        {
            ColumnRole.NeedsYou => LastBlock(card.Comments) is { Length: > 0 } q ? (LastIsMine(card.Comments) ? "You: " + q : q) : card.Report,
            ColumnRole.Done or ColumnRole.Review or ColumnRole.Archived => FirstNonEmpty(card.Report, LastBlock(card.Comments), card.Description),
            _ => FirstNonEmpty(card.Description, LastBlock(card.Comments)),
        };
        return Plain(text, 160);
    }

    /// <summary>Last paragraph-ish block of a comments section, without reply headings.</summary>
    public static string LastBlock(string? comments)
    {
        if (string.IsNullOrWhiteSpace(comments)) return "";
        var blocks = BlockSplit().Split(comments.Replace("\r\n", "\n").Trim())
            .Select(b => b.Trim()).Where(b => b.Length > 0).ToList();
        for (int i = blocks.Count - 1; i >= 0; i--)
        {
            var lines = blocks[i].Split('\n').Where(l => !l.TrimStart().StartsWith("###", StringComparison.Ordinal)).ToArray();
            var text = string.Join("\n", lines).Trim();
            if (text.Length > 0) return text;
        }
        return "";
    }

    /// <summary>True when the newest heading in Comments is one of the phone's or desktop's "### Reply (…)" headings.</summary>
    public static bool LastIsMine(string? comments)
    {
        if (string.IsNullOrWhiteSpace(comments)) return false;
        // Only when the last paragraph itself sits under the reply heading; text after it is someone else's.
        var paragraphs = comments.ReplaceLineEndings("\n").Split("\n\n").Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        return paragraphs.Count > 0 && paragraphs[^1].StartsWith("### Reply", StringComparison.OrdinalIgnoreCase);
    }

    private static string FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

    /// <summary>Markdown to a single plain line (no Markdig dependency in Core).</summary>
    public static string Plain(string? markdown, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        string s = markdown.Replace("\r\n", "\n");
        s = Fence().Replace(s, "$1");
        s = Image().Replace(s, "$1");
        s = Link().Replace(s, "$1");
        s = LinePrefix().Replace(s, "");
        s = Emphasis().Replace(s, "$2");
        s = s.Replace("`", "");
        s = Spaces().Replace(s, " ").Trim();
        return s.Length <= maxChars ? s : s[..Math.Max(0, maxChars - 1)].TrimEnd() + "…";
    }

    public static string RelativeTime(DateTimeOffset? time, DateTimeOffset now)
    {
        if (time is null) return "";
        var d = now - time.Value;
        if (d < TimeSpan.FromMinutes(1)) return "now";
        if (d < TimeSpan.FromHours(1)) return $"{(int)d.TotalMinutes}m";
        if (d < TimeSpan.FromDays(1)) return $"{(int)d.TotalHours}h";
        if (d < TimeSpan.FromDays(7)) return $"{(int)d.TotalDays}d";
        return time.Value.ToLocalTime().ToString("MMM d");
    }

    /// <summary>"claude" / "codex" … from the card, falling back to its model ("claude/sonnet/max").</summary>
    public static string AgentOf(CardDto card)
    {
        if (!string.IsNullOrWhiteSpace(card.AgentKind)) return card.AgentKind!.ToLowerInvariant();
        string model = card.Model.ToLowerInvariant();
        foreach (var kind in new[] { "claude", "codex", "kimi", "deepseek", "opencode", "devin" })
            if (model.StartsWith(kind, StringComparison.Ordinal)) return kind;
        foreach (var tag in card.Tags)
            if (tag.ToLowerInvariant() is "claude" or "codex" or "kimi" or "deepseek" or "opencode" or "devin") return tag.ToLowerInvariant();
        if (model.StartsWith("gpt", StringComparison.Ordinal)) return "codex";
        return "";
    }

    /// <summary>"tcp /ip4/1.2.3.4/tcp/4001/p2p/…/p2p-circuit/…" → "Relayed via 1.2.3.4 over TCP".</summary>
    public static string DescribeRoute(string? via)
    {
        if (string.IsNullOrWhiteSpace(via)) return "Not connected";
        string lower = via.ToLowerInvariant();
        string transport = lower.Contains("quic") ? "QUIC" : lower.Contains("tcp") ? "TCP" : lower.Contains("ws") ? "WebSocket" : "libp2p";
        var host = Regex.Match(via, "/(?:ip4|ip6|dns4|dns6|dns)/([^/]+)");
        bool relayed = lower.Contains("p2p-circuit") || lower.Contains("relay") || host.Success;
        string where = host.Success ? host.Groups[1].Value : "the relay";
        return relayed ? $"Relayed via {where} over {transport}" : $"Direct over {transport}";
    }

    /// <summary>What a reply will do, said before the user sends it.</summary>
    public static string ReplyEffect(BoardSnapshot? board, CardDto card)
    {
        string agent = AgentOf(card) is { Length: > 0 } a ? char.ToUpperInvariant(a[0]) + a[1..] : "The agent";
        return RoleOf(card.Column) switch
        {
            ColumnRole.NeedsYou => $"Your answer resumes {agent}.",
            ColumnRole.Done => $"Sending reopens the card for {agent}.",
            ColumnRole.Working => card.Active ? $"{agent} reads this on its next turn." : "Saved as a comment on the card.",
            _ => "Saved as a comment on the card.",
        };
    }

    [GeneratedRegex(@"\n\s*\n|(?=^###\s)", RegexOptions.Multiline)] private static partial Regex BlockSplit();
    [GeneratedRegex(@"```[^\n]*\n([\s\S]*?)```")] private static partial Regex Fence();
    [GeneratedRegex(@"!\[([^\]]*)\]\([^)]*\)")] private static partial Regex Image();
    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")] private static partial Regex Link();
    [GeneratedRegex(@"^\s{0,3}(#{1,6}\s+|>\s?|[-*+]\s+(\[[ xX]\]\s+)?|\d+[.)]\s+)", RegexOptions.Multiline)] private static partial Regex LinePrefix();
    [GeneratedRegex(@"(\*\*|__|\*|_|~~)(\S(?:.*?\S)?)\1")] private static partial Regex Emphasis();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}
