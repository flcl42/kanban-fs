using Kanban.Mobile.Core;
using Kanban.P2P.Client;

namespace Kanban.Mobile.Core.Tests;

public sealed class InsightsTests
{
    private static CardDto Card(string column, string file, string comments = "", string report = "", string description = "", bool active = false, string model = "", string? kind = null, int minutesAgo = 0) =>
        new($"{column}/{file}", column, file, file.Replace(".md", ""), [], "", model, "", kind, "", description, comments, report, active, DateTimeOffset.UtcNow.AddMinutes(-minutesAgo), null);

    private static BoardSnapshot Board(params CardDto[] cards)
    {
        string[] ids = ["new", "later", "backlog", "blocked", "doing", "done", "review", "confirmed"];
        return new BoardSnapshot("b", "r", ids.Select(id => new ColumnDto(id, id, cards.Where(c => c.Column == id).ToList())).ToList());
    }

    [Fact]
    public void Inbox_puts_questions_first_then_running_agents()
    {
        var board = Board(Card("blocked", "q.md", "> Which port?"), Card("doing", "w.md", active: true), Card("done", "d.md"), Card("new", "n.md"), Card("backlog", "b.md"), Card("review", "r.md"));
        var sections = BoardInsights.Inbox(board);
        Assert.Equal(["needs-you", "working", "review", "queued", "done", "new"], sections.Select(s => s.Key));
        Assert.Equal(2, BoardInsights.AttentionCount(board));
    }

    [Fact]
    public void Next_steps_follow_the_agent_flow()
    {
        var board = Board();
        Assert.Equal(new FlowStep("Start", "backlog"), BoardInsights.NextStep(board, Card("new", "a.md")));
        Assert.Equal(new FlowStep("Resume", "backlog"), BoardInsights.NextStep(board, Card("blocked", "a.md")));
        Assert.Equal(new FlowStep("Confirm", "confirmed"), BoardInsights.NextStep(board, Card("done", "a.md")));
        Assert.Null(BoardInsights.NextStep(board, Card("doing", "a.md", active: true)));
    }

    [Fact]
    public void New_cards_go_to_new_column()
    {
        Assert.Equal("new", BoardInsights.NewCardColumn(Board()));
        Assert.Equal("backlog", BoardInsights.QueueColumn(Board()));
    }

    [Fact]
    public void Preview_shows_the_agents_question_for_blocked_cards()
    {
        var card = Card("blocked", "a.md", comments: "Earlier note\n\n### Reply (mobile, 2026-12-04 10:00 UTC)\nok\n\n> **Which** port should I use? See [docs](https://x.y)", report: "Blocked.");
        Assert.Equal("Which port should I use? See docs", BoardInsights.Preview(card));
    }

    [Fact]
    public void Plain_strips_markdown_and_truncates()
    {
        Assert.Equal("Title with code and link", BoardInsights.Plain("# Title with `code` and [link](http://a)", 100));
        Assert.Equal("abcd…", BoardInsights.Plain("abcdefghij", 5));
    }

    [Fact]
    public void Agent_is_inferred_from_kind_model_or_tags()
    {
        Assert.Equal("claude", BoardInsights.AgentOf(Card("new", "a.md", kind: "claude")));
        Assert.Equal("codex", BoardInsights.AgentOf(Card("new", "a.md", model: "codex/gpt-6.2-sol/max")));
        Assert.Equal("codex", BoardInsights.AgentOf(Card("new", "a.md", model: "gpt-6-luna")));
        Assert.Equal("", BoardInsights.AgentOf(Card("new", "a.md")));
    }

    [Fact]
    public void Timeline_groups_tools_dedupes_status_and_keeps_pending_replies()
    {
        var t = DateTimeOffset.UtcNow;
        ChatItem[] items =
        [
            new(ChatKinds.Run, t, "Claude"),
            new(ChatKinds.Tool, t, "Ran git status", "Bash", null, true),
            new(ChatKinds.Tool, t, "Read a.md", "Read", null, false),
            new(ChatKinds.Agent, t, "Question?"),
            new(ChatKinds.Status, t, "Moved to blocked"),
            new(ChatKinds.Status, t, "Moved to blocked"),
            new(ChatKinds.User, t, "yes"),
        ];
        var entries = ChatTimeline.Build(items, ["yes", "and more"]);
        Assert.Collection(entries,
            e => Assert.IsType<RunEntry>(e),
            e => { var g = Assert.IsType<ToolGroupEntry>(e); Assert.Equal(2, g.Tools.Count); Assert.Equal(1, g.Failed); Assert.Equal("2 steps · ran, read", g.Summary); },
            e => Assert.Equal("Question?", Assert.IsType<MessageEntry>(e).Markdown),
            e => Assert.IsType<StatusEntry>(e),
            e => Assert.True(Assert.IsType<MessageEntry>(e).Mine),
            e => Assert.True(Assert.IsType<MessageEntry>(e).Pending));
    }

    [Fact]
    public void Timeline_pins_the_task_and_adds_the_report_once()
    {
        var t = DateTimeOffset.UtcNow;
        var card = Card("blocked", "a.md", description: "Do **X**", report: "All 12 tests passed and the build is green.");
        var empty = ChatTimeline.Build([], null, card);
        Assert.Collection(empty, e => Assert.IsType<TaskEntry>(e), e => Assert.IsType<ReportEntry>(e));
        ChatItem[] said = [new(ChatKinds.Agent, t, "Summary: **All 12 tests passed** and the build is green."), new(ChatKinds.User, t, "thanks")];
        var withLog = ChatTimeline.Build(said, null, card);
        Assert.DoesNotContain(withLog, e => e is ReportEntry);
        ChatItem[] other = [new(ChatKinds.Agent, t, "Working on it"), new(ChatKinds.User, t, "ok?")];
        var mixed = ChatTimeline.Build(other, null, card);
        Assert.IsType<ReportEntry>(mixed[2]);
        Assert.True(Assert.IsType<MessageEntry>(mixed[3]).Mine);
    }

    [Fact]
    public void Routes_and_own_replies_read_like_sentences()
    {
        Assert.Equal("Relayed via 139.177.181.61 over TCP", BoardInsights.DescribeRoute("tcp /ip4/139.177.181.61/tcp/4001/p2p/12D3/p2p-circuit/p2p/12D4"));
        Assert.Equal("Relayed via 1.2.3.4 over QUIC", BoardInsights.DescribeRoute("/ip4/1.2.3.4/udp/4001/quic-v1/p2p/x/p2p-circuit"));
        Assert.Equal("Not connected", BoardInsights.DescribeRoute(null));
        string comments = string.Join((char)10, "> Ship?", "", "### Reply (mobile, 2026-12-05 10:00 UTC)", "ship it");
        Assert.Equal("You: ship it", BoardInsights.Preview(Card("blocked", "a.md", comments: comments)));
        Assert.Equal("Which port?", ChatTimeline.Unquote("> Which port?"));
    }

    [Fact]
    public void Error_bursts_collapse_to_one_readable_line()
    {
        var t = DateTimeOffset.UtcNow;
        ChatItem[] items =
        [
            new(ChatKinds.Error, t, "Codex stderr: 2026-12-01T21:33:52.002547Z ERROR codex_core::session: failed to record rollout items"),
            new(ChatKinds.Error, t, "Your workspace is out of credits. Ask your workspace owner to refill in order to continue."),
            new(ChatKinds.Error, t, "{'message': 'Your workspace is out of credits. Ask your workspace owner to refill in order to continue.'}"),
            new(ChatKinds.Status, t, "Moved to blocked"),
            new(ChatKinds.Error, t, "Moved task to blocked: c:/base/tasks/blocked/x.md. Reason: codex exited with code 1. Check logs for details."),
        ];
        var entries = ChatTimeline.Build(items);
        Assert.Collection(entries,
            e => { var s = Assert.IsType<StatusEntry>(e); Assert.True(s.IsError); Assert.StartsWith("Your workspace is out of credits", s.Text); Assert.Equal(["failed to record rollout items"], ChatTimeline.VisibleDetails(s)); },
            e => { var s = Assert.IsType<StatusEntry>(e); Assert.False(s.IsError); Assert.Equal("Moved to blocked: codex exited with code 1", s.Text); });
    }

    [Fact]
    public void Commands_lose_their_shell_wrapper()
    {
        string raw = "\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -Command \"docker ps -a\"";
        Assert.Equal("docker ps -a", ChatTimeline.CleanCommand(raw));
        Assert.Equal("git status", ChatTimeline.CleanCommand("/bin/bash -lc git status".Replace("-lc", "-c")));
    }

    [Fact]
    public void Search_matches_all_words_and_ranks_titles_first()
    {
        var board = Board(Card("new", "a.md", description: "quic retry tokens"), Card("done", "quic-retry.md"), Card("new", "c.md", description: "unrelated"));
        Assert.Equal(["done/quic-retry.md", "new/a.md"], BoardInsights.Search(board, "QUIC retry").Select(c => c.Id));
        Assert.Empty(BoardInsights.Search(board, "  "));
    }

    [Fact]
    public async Task Fake_chat_supports_cursor()
    {
        var client = new FakeKanbanBoardClient();
        var first = await client.GetCardChatAsync("blocked/relay-config.md");
        Assert.False(first.Unchanged);
        Assert.Contains(first.Items, i => i.Kind == ChatKinds.Tool && i.Ok == false);
        var again = await client.GetCardChatAsync("blocked/relay-config.md", since: first.Cursor);
        Assert.True(again.Unchanged);
    }
}
