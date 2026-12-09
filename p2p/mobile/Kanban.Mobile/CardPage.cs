using Kanban.Mobile.Core;
using Kanban.Mobile.Markdown;
using Kanban.Mobile.Ui;
using Kanban.P2P.Client;
using Microsoft.Maui.Controls.Shapes;

namespace Kanban.Mobile;

/// <summary>A card is a conversation: the agent's chat tail on top of a docked composer; the task itself on a second tab.</summary>
public sealed class CardPage : AppPage
{
    private readonly BoardSession _session;
    private readonly CardViewModel _vm;
    private readonly Label _title = Kit.Text("", Theme.Headline + 1, font: Theme.Medium, lines: 1);
    private readonly HorizontalStackLayout _status = new() { Spacing = Theme.S2 };
    private readonly Grid _tabs = new() { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Star) } };
    private readonly ScrollView _chatScroll = new();
    private readonly VerticalStackLayout _chat = new() { Spacing = Theme.S3, Padding = new Thickness(Theme.S4, Theme.S4, Theme.S4, Theme.S5) };
    private readonly ScrollView _taskScroll = new() { IsVisible = false };
    private readonly Editor _composer;
    private readonly Border _send;
    private readonly VerticalStackLayout _composerArea = new() { Spacing = Theme.S2 };
    private readonly HorizontalStackLayout _quick = new() { Spacing = Theme.S2 };
    private readonly Label _effect = Kit.Text("", Theme.Caption, Theme.P.Faint);
    private readonly HashSet<int> _expanded = [];
    private IDispatcherTimer? _poll;
    private bool _chatTab = true;
    private int _maxItems = 120;
    private DateTimeOffset _lastReply = DateTimeOffset.MinValue;
    private bool _firstChat = true;
    private bool _typing, _stickToEnd = true;
    private View? _tabsRow;
    private Border? _editFab;

    public CardPage(BoardSession session, string id)
    {
        _session = session; _vm = new CardViewModel(session, id);
        _composer = new Editor
        {
            Placeholder = "Reply to the agent…", AutoSize = EditorAutoSizeOption.TextChanges, FontSize = Theme.Body, FontFamily = Theme.Regular,
            TextColor = Theme.P.Text, PlaceholderColor = Theme.P.Faint, BackgroundColor = Colors.Transparent, MaximumHeightRequest = 150,
            MinimumHeightRequest = 44, VerticalOptions = LayoutOptions.Center, Text = Preferences.Get(DraftKey, ""),
        };
        _send = Kit.IconButton(Icons.Send, SendAsync, Theme.P.OnAccent, 20, Theme.P.Accent, "Send");
        _composer.TextChanged += (_, _) => { Preferences.Set(DraftKey, _composer.Text ?? ""); UpdateSend(); UpdateComposerChrome(); };
        // While typing, give the screen to the conversation: no tabs, no chips, the newest message in view.
        _composer.Focused += (_, _) => { _typing = true; UpdateComposerChrome(); ScrollChatToEnd(false); };
        _composer.Unfocused += (_, _) => { _typing = false; UpdateComposerChrome(); };

        var header = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) }, Padding = new Thickness(Theme.S1, Theme.S2, Theme.S1, 0) };
        header.Add(Kit.IconButton(Icons.Back, () => Navigation.PopAsync(), description: "Back"));
        header.Add(new VerticalStackLayout { Spacing = Theme.S1, Padding = new Thickness(0, Theme.S2, 0, Theme.S2), Children = { _title, _status } }, 1);
        header.Add(Kit.IconButton(Icons.More, ShowMenuAsync, Theme.P.Muted, description: "More"), 2);

        _chatScroll.Content = _chat;
        _chatScroll.SizeChanged += (_, _) => { if (_stickToEnd) ScrollChatToEnd(false); };
        _chatScroll.Scrolled += (_, _) => _stickToEnd = IsNearEnd();
        var composerBox = new Border
        {
            StrokeThickness = 1, Stroke = Theme.P.Line, BackgroundColor = Theme.P.Surface2, Padding = new Thickness(Theme.S4, 2, 4, 2),
            StrokeShape = new RoundRectangle { CornerRadius = 24 },
            Content = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, Children = { _composer } }.Also(g => g.Add(_send.Also(s => s.VerticalOptions = LayoutOptions.End), 1)),
        };
        _effect.IsVisible = !string.IsNullOrWhiteSpace(_composer.Text);
        _composerArea.Padding = new Thickness(Theme.S3, Theme.S2, Theme.S3, Theme.S3);
        _composerArea.BackgroundColor = Theme.P.Background;
        _composerArea.Children.Add(new ScrollView { Orientation = ScrollOrientation.Horizontal, HorizontalScrollBarVisibility = ScrollBarVisibility.Never, Content = _quick });
        _composerArea.Children.Add(composerBox);
        _composerArea.Children.Add(_effect.Also(l => l.Margin = new Thickness(Theme.S4, 0)));

        var layout = new Grid { RowDefinitions = { new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) } };
        layout.Add(header, 0, 0);
        _tabsRow = new VerticalStackLayout { Children = { _tabs, Kit.Divider() } };
        layout.Add(_tabsRow, 0, 1);
        layout.Add(_chatScroll, 0, 2);
        layout.Add(_taskScroll, 0, 2);
        _editFab = new Border
        {
            StrokeThickness = 0, BackgroundColor = Theme.P.Accent, HeightRequest = 52, Padding = new Thickness(Theme.S4, 0, Theme.S5, 0), IsVisible = false,
            StrokeShape = new RoundRectangle { CornerRadius = 18 }, HorizontalOptions = LayoutOptions.End, VerticalOptions = LayoutOptions.End, Margin = Theme.S4,
            Shadow = new Shadow { Brush = new SolidColorBrush(Colors.Black), Opacity = Theme.P.Dark ? 0.5f : 0.2f, Radius = 12, Offset = new Point(0, 4) },
            Content = new HorizontalStackLayout { Spacing = Theme.S2, VerticalOptions = LayoutOptions.Center, Children = { Icons.Make(Icons.Edit, Theme.P.OnAccent, 20), Kit.Text("Edit", Theme.Body, Theme.P.OnAccent, Theme.Medium) } },
        };
        Kit.OnTap(_editFab, async () => { if (_vm.Card is { } c) await Navigation.PushModalAsync(new EditCardPage(_session, c), true); });
        layout.Add(_editFab, 0, 2);
        layout.Add(_composerArea, 0, 3);
        Body = layout;

        _vm.ChatChanged += (_, _) => MainThread.BeginInvokeOnMainThread(RenderChat);
        RenderTabs();
        RenderChat();
        UpdateSend();
    }

    protected override double ToastOffset => _chatTab ? 128 : Theme.S6;

    private string DraftKey => "draft:" + _vm.CardId[(_vm.CardId.LastIndexOf('/') + 1)..];

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _session.BoardUpdated += OnBoardUpdated;
        _poll = Dispatcher.CreateTimer();
        _poll.Interval = TimeSpan.FromSeconds(3);
        _poll.Tick += async (_, _) => await PollAsync();
        _poll.Start();
        await LoadAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _session.BoardUpdated -= OnBoardUpdated;
        _poll?.Stop();
    }

    private void OnBoardUpdated(object? sender, EventArgs e) => MainThread.BeginInvokeOnMainThread(async () => await LoadAsync(chat: false));

    private int _ticks;
    private async Task PollAsync()
    {
        // Fast while an agent is running or a reply was just sent; slow otherwise.
        bool hot = _vm.Card?.Active == true || DateTimeOffset.UtcNow - _lastReply < TimeSpan.FromMinutes(3);
        if (!hot && ++_ticks % 4 != 0) return;
        try { await _vm.RefreshChatAsync(_maxItems); } catch { }
    }

    private async Task LoadAsync(bool chat = true)
    {
        try
        {
            await _vm.LoadAsync();
            RenderHeader();
            if (!_chatTab) RenderTask();
            if (chat) await _vm.RefreshChatAsync(_maxItems);
        }
        catch (Exception ex) { await Toast.ShowAsync(ex.Message, error: true); }
    }

    // ---------- Header ----------

    private void RenderHeader()
    {
        var card = _vm.Card;
        if (card is null) return;
        _title.Text = card.Title;
        _status.Children.Clear();
        var columnPill = card.Active ? CardRow.WorkingPill() : Kit.Pill(CardRow.TitleOf(_session.Board, card.Column), Theme.ColumnColor(card.Column), strong: true);
        Kit.OnTap(columnPill, MoveAsync);
        _status.Children.Add(columnPill);
        string agent = BoardInsights.AgentOf(card);
        if (agent.Length > 0)
        {
            var row = new HorizontalStackLayout { Spacing = 6, VerticalOptions = LayoutOptions.Center, Children = { Kit.Avatar(agent, 20), Kit.Text(AgentLabel(card, agent), Theme.Caption, Theme.P.Muted).Also(l => l.VerticalOptions = LayoutOptions.Center) } };
            _status.Children.Add(row);
        }
        _composer.Placeholder = agent.Length > 0 ? $"Reply to {Theme.AgentName(agent)}…" : "Add a comment…";
        _effect.Text = BoardInsights.ReplyEffect(_session.Board, card);
        RenderQuickReplies(card);
    }

    private static string AgentLabel(CardDto card, string agent)
    {
        var parts = card.Model.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 0 && parts[0].Equals(agent, StringComparison.OrdinalIgnoreCase)) parts.RemoveAt(0);
        return parts.Count == 0 ? Theme.AgentName(agent) : $"{Theme.AgentName(agent)} {string.Join(" ", parts)}";
    }

    private void RenderTabs()
    {
        _tabs.Children.Clear();
        AddTab("Chat", true, 0);
        AddTab("Task", false, 1);
    }

    private void AddTab(string text, bool chat, int column)
    {
        bool selected = _chatTab == chat;
        var label = Kit.Text(text, Theme.Meta + 1, selected ? Theme.P.Text : Theme.P.Muted, selected ? Theme.Medium : Theme.Regular).Also(l => { l.HorizontalTextAlignment = TextAlignment.Center; l.VerticalOptions = LayoutOptions.Center; });
        var bar = new BoxView { HeightRequest = 3, Color = selected ? Theme.P.Accent : Colors.Transparent, CornerRadius = 1.5, WidthRequest = 48, VerticalOptions = LayoutOptions.End };
        var cell = new Grid { HeightRequest = 40, Children = { label, bar } };
        Kit.OnTap(cell, () =>
        {
            if (_chatTab == chat) return Task.CompletedTask;
            _chatTab = chat; Kit.Haptic();
            _chatScroll.IsVisible = chat; _taskScroll.IsVisible = !chat; _composerArea.IsVisible = chat; _editFab!.IsVisible = !chat;
            if (!chat) RenderTask(); else ScrollChatToEnd(false);
            RenderTabs();
            return Task.CompletedTask;
        });
        _tabs.Add(cell, column);
    }

    // ---------- Chat ----------

    private void RenderChat()
    {
        bool atEnd = _firstChat || IsNearEnd();
        _chat.Children.Clear();
        if (!_vm.ChatLoaded) { _chat.Children.Add(new ActivityIndicator { IsRunning = true, Color = Theme.P.Accent, Margin = Theme.S8 }); return; }
        var timeline = _vm.Timeline;
        if (_vm.ChatTruncated)
        {
            var earlier = Kit.Text("Show earlier", Theme.Meta, Theme.P.AccentText, Theme.Medium).Also(l => { l.HorizontalOptions = LayoutOptions.Center; l.Padding = Theme.S2; });
            Kit.OnTap(earlier, async () => { _maxItems = Math.Min(400, _maxItems * 2); await _vm.RefreshChatAsync(_maxItems); });
            _chat.Children.Add(earlier);
        }
        if (!timeline.Any(e => e is not TaskEntry)) _chat.Children.Add(EmptyChat());
        string? lastSpeaker = null;
        for (int i = 0; i < timeline.Count; i++)
        {
            var entry = timeline[i];
            switch (entry)
            {
                case RunEntry run: _chat.Children.Add(RunView(run)); lastSpeaker = null; break;
                case MessageEntry m when m.Mine: _chat.Children.Add(MineView(m)); lastSpeaker = "me"; break;
                case MessageEntry m when m.Kind == ChatKinds.Comment: _chat.Children.Add(NoteView(m, i == timeline.Count - 1)); lastSpeaker = null; break;
                case MessageEntry m:
                    _chat.Children.Add(AgentView(m, lastSpeaker != "agent")); lastSpeaker = "agent"; break;
                case ToolGroupEntry tools: _chat.Children.Add(ToolsView(tools, i)); break;
                case StatusEntry status: _chat.Children.Add(StatusView(status, i)); lastSpeaker = null; break;
                case TaskEntry task: _chat.Children.Add(TaskView(task)); lastSpeaker = null; break;
                case ReportEntry report: _chat.Children.Add(ReportView(report, lastSpeaker != "agent")); lastSpeaker = "agent"; break;
            }
        }
        if (_vm.Card?.Active == true) _chat.Children.Add(TypingView());
        else if (_vm.Card is { } queued && BoardInsights.RoleOf(queued.Column) == ColumnRole.Queued && timeline.LastOrDefault() is MessageEntry { Mine: true })
            _chat.Children.Add(StatusView(new StatusEntry(null, $"Queued. {(AgentKind.Length > 0 ? Theme.AgentName(AgentKind) : "The agent")} picks this up when the runner has a free slot.", false)));
        if (atEnd) ScrollChatToEnd(!_firstChat);
        _firstChat = false;
    }

    private bool IsNearEnd() => _chatScroll.ContentSize.Height - (_chatScroll.ScrollY + _chatScroll.Height) < 160;

    private void ScrollChatToEnd(bool animated) =>
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(80), async () =>
        {
            if (_chat.Children.LastOrDefault() is Element last) await _chatScroll.ScrollToAsync((Element)last, ScrollToPosition.End, animated);
        });

    private string AgentKind => _vm.Card is { } c ? BoardInsights.AgentOf(c) : "";

    private View EmptyChat() => new VerticalStackLayout
    {
        Spacing = Theme.S2, Padding = new Thickness(Theme.S2, Theme.S8),
        Children =
        {
            Kit.Avatar(AgentKind, 40),
            Kit.Text("No agent activity yet", Theme.Headline, font: Theme.Medium),
            Kit.Text(_vm.Card is { } c && BoardInsights.RoleOf(c.Column) is ColumnRole.Inbox or ColumnRole.Parked
                ? "Start the card to queue it; an agent picks it up from the backlog. Anything you write here goes into the card's comments."
                : "When an agent works on this card, its messages and steps appear here.", Theme.Meta, Theme.P.Muted),
        },
    };

    private View RunView(RunEntry run)
    {
        var row = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto), new(GridLength.Star) }, ColumnSpacing = Theme.S3, Margin = new Thickness(0, Theme.S3, 0, 0) };
        row.Add(new BoxView { HeightRequest = 1, Color = Theme.P.Line, VerticalOptions = LayoutOptions.Center });
        row.Add(Kit.Text($"{run.Title}{Time(run.Time, "  ")}", Theme.Caption, Theme.P.Faint), 1);
        row.Add(new BoxView { HeightRequest = 1, Color = Theme.P.Line, VerticalOptions = LayoutOptions.Center }, 2);
        return row;
    }

    private View AgentView(MessageEntry m, bool showName)
    {
        var stack = new VerticalStackLayout { Spacing = Theme.S2 };
        if (showName)
        {
            string agent = AgentKind;
            stack.Children.Add(new HorizontalStackLayout
            {
                Spacing = Theme.S2,
                Children =
                {
                    Kit.Avatar(agent, 22),
                    Kit.Text(agent.Length > 0 ? Theme.AgentName(agent) : "Agent", Theme.Meta, font: Theme.Medium).Also(l => l.VerticalOptions = LayoutOptions.Center),
                    Kit.Text(Time(m.Time), Theme.Caption, Theme.P.Faint).Also(l => l.VerticalOptions = LayoutOptions.Center),
                },
            });
        }
        stack.Children.Add(MarkdownRenderer.Render(m.Markdown, Theme.Markdown(), compact: true, openLink: OpenLinkAsync));
        return stack;
    }

    /// <summary>Long Markdown shown as a fixed-height preview that fades out, with a link to the full-screen reader.</summary>
    private View Collapsible(string markdown, double size, double maxHeight, string kicker, string more, Color fadeTo)
    {
        var body = MarkdownRenderer.Render(markdown, Theme.Markdown(size), compact: true, openLink: OpenLinkAsync);
        bool longText = markdown.Length > 600 || markdown.Split((char)10).Length > 12;
        if (!longText) return body;
        var fade = new BoxView
        {
            HeightRequest = 56, VerticalOptions = LayoutOptions.End, InputTransparent = true,
            Background = new LinearGradientBrush(new GradientStopCollection { new(fadeTo.WithAlpha(0), 0), new(fadeTo, 1) }, new Point(0, 0), new Point(0, 1)),
        };
        var clip = new Grid { HeightRequest = maxHeight, IsClippedToBounds = true, Children = { body, fade } };
        var link = new HorizontalStackLayout
        {
            Spacing = 4, Padding = new Thickness(0, Theme.S2, 0, 0),
            Children = { Kit.Text(more, Theme.Meta, Theme.P.AccentText, Theme.Medium), Icons.Make(Icons.ChevronRight, Theme.P.AccentText, 18) },
        };
        Kit.OnTap(link, () => Navigation.PushAsync(new ReaderPage(kicker, _vm.Card?.Title ?? "", markdown)));
        return new VerticalStackLayout { Children = { clip, link } };
    }

    /// <summary>The task as the first message: what the agent was asked to do.</summary>
    private View TaskView(TaskEntry task)
    {
        var stack = new VerticalStackLayout { Spacing = Theme.S2 };
        stack.Children.Add(new HorizontalStackLayout
        {
            Spacing = 6,
            Children = { Icons.Make(Icons.Article, Theme.P.Faint, 16), Kit.Text("Task", Theme.Caption, Theme.P.Muted, Theme.Medium).Also(l => l.VerticalOptions = LayoutOptions.Center) },
        });
        stack.Children.Add(Collapsible(task.Markdown, Theme.Meta + 1, 150, "Task", "Read the whole task", Theme.P.Surface));
        return new Border
        {
            StrokeThickness = 1, Stroke = Theme.P.Line, BackgroundColor = Theme.P.Surface, Padding = new Thickness(Theme.S4, Theme.S3),
            StrokeShape = new RoundRectangle { CornerRadius = 16 }, Content = stack,
        };
    }

    /// <summary>The card's report: the agent's own summary of the run.</summary>
    private View ReportView(ReportEntry report, bool showName)
    {
        var stack = new VerticalStackLayout { Spacing = Theme.S2 };
        string agent = AgentKind;
        var head = new HorizontalStackLayout { Spacing = Theme.S2 };
        head.Children.Add(Kit.Avatar(agent, 22));
        head.Children.Add(Kit.Text(agent.Length > 0 ? Theme.AgentName(agent) : "Agent", Theme.Meta, font: Theme.Medium).Also(l => l.VerticalOptions = LayoutOptions.Center));
        head.Children.Add(Kit.Pill("Report", Theme.ColumnColor("done"), size: Theme.Caption - 1));
        head.Children.Add(Kit.Text(Time(report.Time), Theme.Caption, Theme.P.Faint).Also(l => l.VerticalOptions = LayoutOptions.Center));
        stack.Children.Add(head);
        stack.Children.Add(Collapsible(report.Markdown, Theme.Body, 300, "Report", "Read the full report", Theme.P.Background));
        return stack;
    }

    private View MineView(MessageEntry m)
    {
        var bubble = new Border
        {
            StrokeThickness = 0, BackgroundColor = Theme.P.MineBubble, Padding = new Thickness(Theme.S4, Theme.S3),
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(20, 20, 20, 6) }, HorizontalOptions = LayoutOptions.End,
            MaximumWidthRequest = DeviceDisplay.MainDisplayInfo.Width / DeviceDisplay.MainDisplayInfo.Density * 0.8, Opacity = m.Pending ? 0.7 : 1,
            Content = MarkdownRenderer.Render(m.Markdown, Theme.MineMarkdown(), compact: true, openLink: OpenLinkAsync),
        };
        var meta = Kit.Text(m.Pending ? "Sending…" : Time(m.Time), Theme.Caption, Theme.P.Faint).Also(l => l.HorizontalOptions = LayoutOptions.End);
        return new VerticalStackLayout { Spacing = 4, Children = { bubble, meta } };
    }

    private string NoteLabel(string markdown) =>
        markdown.TrimEnd().EndsWith('?') ? $"{(AgentKind.Length > 0 ? Theme.AgentName(AgentKind) : "The agent")} asked" : "Note on the card";

    /// <summary>Text the agent (or the desktop) left in the card's Comments, e.g. a question.</summary>
    private View NoteView(MessageEntry m, bool last)
    {
        bool question = last && _vm.Card is { } c && BoardInsights.RoleOf(c.Column) == ColumnRole.NeedsYou;
        var color = question ? Theme.ColumnColor("blocked") : Theme.P.Faint;
        var stack = new VerticalStackLayout { Spacing = Theme.S2 };
        stack.Children.Add(new HorizontalStackLayout
        {
            Spacing = 6,
            Children = { Icons.Make(question ? Icons.Help : Icons.Article, color, 16), Kit.Text(question ? "Waiting for your answer" : NoteLabel(m.Markdown), Theme.Caption, question ? color : Theme.P.Muted, Theme.Medium).Also(l => l.VerticalOptions = LayoutOptions.Center) },
        });
        stack.Children.Add(MarkdownRenderer.Render(ChatTimeline.Unquote(m.Markdown), Theme.Markdown(), compact: true, openLink: OpenLinkAsync));
        return new Border
        {
            StrokeThickness = question ? 1.5 : 1, Stroke = question ? color : Theme.P.Line, BackgroundColor = question ? Theme.Soft(color) : Theme.P.Surface,
            Padding = new Thickness(Theme.S4, Theme.S3), StrokeShape = new RoundRectangle { CornerRadius = 16 }, Content = stack,
        };
    }

    private View ToolsView(ToolGroupEntry group, int key)
    {
        bool open = _expanded.Contains(key);
        var stack = new VerticalStackLayout { Spacing = 0 };
        var head = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto), new(GridLength.Auto) }, ColumnSpacing = Theme.S2, Padding = new Thickness(Theme.S3, Theme.S2), MinimumHeightRequest = 40 };
        head.Add(Icons.Make(Icons.Terminal, Theme.P.Muted, 16));
        head.Add(Kit.Text(group.Summary, Theme.Meta - 1, Theme.P.Muted, lines: 1).Also(l => l.VerticalOptions = LayoutOptions.Center), 1);
        if (group.Failed > 0) head.Add(Kit.Text($"{group.Failed} failed", Theme.Caption, Theme.P.Danger, Theme.Medium).Also(l => l.VerticalOptions = LayoutOptions.Center), 2);
        head.Add(Icons.Make(open ? Icons.ExpandLess : Icons.ExpandMore, Theme.P.Faint, 18), 3);
        stack.Children.Add(head);
        if (open)
            foreach (var tool in group.Tools)
            {
                var row = new VerticalStackLayout { Spacing = 2, Padding = new Thickness(Theme.S3 + 24, Theme.S1, Theme.S3, Theme.S2) };
                row.Children.Add(Kit.Text(tool.Text, Theme.Caption + 1, tool.Ok == false ? Theme.P.Danger : Theme.P.Text, lines: 2));
                string detail = ChatTimeline.CleanCommand(tool.Detail);
                string said = tool.Text.StartsWith("Ran ", StringComparison.Ordinal) ? tool.Text[4..].TrimEnd('.', '…') : tool.Text;
                if (detail.Length > 0 && !detail.StartsWith(said, StringComparison.Ordinal))
                    row.Children.Add(Kit.Text(detail, Theme.Caption - 1, Theme.P.Faint, Theme.Mono, lines: 3));
                stack.Children.Add(row);
            }
        var box = new Border { StrokeThickness = 1, Stroke = Theme.P.Line, BackgroundColor = Theme.P.Surface, StrokeShape = new RoundRectangle { CornerRadius = 12 }, Content = stack, HorizontalOptions = LayoutOptions.Fill };
        Kit.OnTap(head, () => { if (!_expanded.Remove(key)) _expanded.Add(key); RenderChat(); return Task.CompletedTask; });
        return box;
    }

    private View StatusView(StatusEntry status, int key = -1)
    {
        string lower = status.Text.ToLowerInvariant();
        bool noise = status.IsError && ChatTimeline.IsTechnical(status);
        var (icon, color) = noise ? (Icons.Warning, Theme.P.Faint)
            : status.IsError ? (Icons.Warning, Theme.P.Danger)
            : lower.StartsWith("blocked") || lower.Contains("to blocked") ? (Icons.Help, Theme.ColumnColor("blocked"))
            : lower.StartsWith("done") || lower.Contains("to done") ? (Icons.Done, Theme.ColumnColor("done"))
            : lower.StartsWith("failed") ? (Icons.Warning, Theme.P.Danger)
            : (Icons.Forward, Theme.P.Faint);
        var details = ChatTimeline.VisibleDetails(status);
        var row = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, ColumnSpacing = Theme.S2, Padding = new Thickness(Theme.S1, 0) };
        row.Add(Icons.Make(icon, color, 16).Also(v => { v.VerticalOptions = LayoutOptions.Start; v.Margin = new Thickness(0, 1, 0, 0); }));
        var text = new VerticalStackLayout { Spacing = 2 };
        text.Children.Add(Kit.Text(noise ? "Agent warning: " + status.Text : status.Text, Theme.Caption + 1, noise ? Theme.P.Faint : status.IsError ? Theme.P.Danger : Theme.P.Muted, lines: noise ? 2 : 4));
        bool open = key >= 0 && _expanded.Contains(key);
        string meta = Time(status.Time) + (details.Count > 0 ? (open ? "   Hide details" : $"   Details ({details.Count})") : "");
        if (meta.Trim().Length > 0) text.Children.Add(Kit.Text(meta, Theme.Caption, Theme.P.Faint));
        if (open)
            foreach (var d in details)
                text.Children.Add(Kit.Text(d, Theme.Caption, Theme.P.Muted, Theme.Mono, lines: 6).Also(l => l.Margin = new Thickness(0, Theme.S1, 0, 0)));
        row.Add(text, 1);
        if (details.Count > 0 && key >= 0) Kit.OnTap(row, () => { if (!_expanded.Remove(key)) _expanded.Add(key); RenderChat(); return Task.CompletedTask; });
        return row;
    }

    private View TypingView()
    {
        var dots = new HorizontalStackLayout { Spacing = 5, VerticalOptions = LayoutOptions.Center };
        for (int i = 0; i < 3; i++)
        {
            var dot = new Ellipse { Fill = new SolidColorBrush(Theme.P.Muted), WidthRequest = 6, HeightRequest = 6 };
            int delay = i * 180;
            dot.Loaded += async (_, _) => { await Task.Delay(delay); CardRow.Pulse(dot); };
            dots.Children.Add(dot);
        }
        return new HorizontalStackLayout { Spacing = Theme.S2, Children = { Kit.Avatar(AgentKind, 22), dots, Kit.Text("working", Theme.Caption, Theme.P.Faint).Also(l => l.VerticalOptions = LayoutOptions.Center) } };
    }

    private static string Time(DateTimeOffset? time, string prefix = "")
    {
        if (time is null) return "";
        var local = time.Value.ToLocalTime();
        string text = local.Date == DateTime.Today ? local.ToString("HH:mm") : local.Date == DateTime.Today.AddDays(-1) ? "Yesterday " + local.ToString("HH:mm") : local.ToString("MMM d, HH:mm");
        return prefix + text;
    }

    private static Task OpenLinkAsync(string url) => Links.OpenAsync(url);

    // ---------- Composer ----------

    private void RenderQuickReplies(CardDto card)
    {
        _quick.Children.Clear();
        var role = BoardInsights.RoleOf(card.Column);
        void Add(string text, Func<Task> action, bool primary = false)
        {
            var chip = new Border
            {
                StrokeThickness = primary ? 0 : 1, Stroke = Theme.P.Line, BackgroundColor = primary ? Theme.P.AccentSoft : Theme.P.Surface,
                HeightRequest = 36, Padding = new Thickness(Theme.S4, 0), StrokeShape = new RoundRectangle { CornerRadius = 18 },
                Content = Kit.Text(text, Theme.Meta, primary ? Theme.P.AccentText : Theme.P.Text, Theme.Medium).Also(l => l.VerticalOptions = LayoutOptions.Center),
            };
            Kit.OnTap(chip, action);
            _quick.Children.Add(chip);
        }
        void Fill(string text) { _composer.Text = text; _composer.Focus(); }
        if (_session.Board is { } board && BoardInsights.NextStep(board, card) is { } step && role is not (ColumnRole.Working or ColumnRole.Queued))
            Add(step.Label + (step.Label is "Start" or "Resume" ? " agent" : ""), async () => { await CardActions.MoveAsync(_session, card, step.ToColumn, this); await LoadAsync(); }, primary: true);
        if (role == ColumnRole.NeedsYou)
        {
            Add("Yes, go ahead", () => SendTextAsync("Yes, go ahead."));
            Add("Explain more", () => SendTextAsync("Can you explain the options and what you recommend?"));
            Add("Write…", () => { Fill(""); return Task.CompletedTask; });
        }
        else if (role is ColumnRole.Done or ColumnRole.Review)
        {
            Add("Request changes…", () => { Fill("Please change: "); return Task.CompletedTask; });
        }
        _quick.IsVisible = _quick.Children.Count > 0;
    }

    private void UpdateComposerChrome()
    {
        bool hasText = !string.IsNullOrWhiteSpace(_composer.Text);
        _effect.IsVisible = _typing || hasText;
        if (_quick.Parent is View strip) strip.IsVisible = !_typing && !hasText && _quick.Children.Count > 0;
        if (_tabsRow is not null) _tabsRow.IsVisible = !_typing;
    }

    private void UpdateSend()
    {
        bool can = !string.IsNullOrWhiteSpace(_composer.Text);
        _send.BackgroundColor = can ? Theme.P.Accent : Theme.P.Surface3;
        _send.Content = Icons.Make(Icons.Send, can ? Theme.P.OnAccent : Theme.P.Faint, 20);
    }

    private Task SendAsync() => SendTextAsync(_composer.Text);

    private async Task SendTextAsync(string? raw)
    {
        string text = raw?.Trim() ?? "";
        if (text.Length == 0 || _vm.Card is null) return;
        if (ReferenceEquals(raw, _composer.Text)) { _composer.Text = ""; Preferences.Remove(DraftKey); }
        Kit.Haptic();
        _lastReply = DateTimeOffset.UtcNow;
        _firstChat = true; // keep the tail in view
        try
        {
            await _vm.ReplyAsync(text);
            await _session.RefreshAsync();
            RenderHeader();
            var role = BoardInsights.RoleOf(_vm.Card!.Column);
            if (role == ColumnRole.Queued) await Toast.ShowAsync("Sent. The agent resumes when the runner picks it up.");
        }
        catch (Exception ex)
        {
            _composer.Text = text;
            await Toast.ShowAsync("Not sent: " + ex.Message, error: true);
        }
    }

    // ---------- Task tab ----------

    private void RenderTask()
    {
        var card = _vm.Card;
        var stack = new VerticalStackLayout { Spacing = Theme.S4, Padding = new Thickness(Theme.S4, Theme.S4, Theme.S4, 120) };
        if (card is null) { _taskScroll.Content = stack; return; }

        // Project and tags as chips (the agent is already in the header).
        var chips = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
        if (card.Project.Length > 0) chips.Children.Add(FactChip(Icons.Make(Icons.Folder, Theme.P.Muted, 16), card.Project));
        foreach (var tag in card.Tags) chips.Children.Add(FactChip(Kit.Text("#", Theme.Meta, Theme.P.Muted, Theme.Medium), tag));
        if (chips.Children.Count > 0) stack.Children.Add(chips);

        // Machine details stay one line each; tap to copy.
        var where = new VerticalStackLayout { Spacing = 0 };
        if (card.Repo.Length > 0) where.Children.Add(CopyRow("Repo", ShortPath(card.Repo), card.Repo));
        if (card.Agent.Length > 0) where.Children.Add(CopyRow("Session", card.Agent.Length > 13 ? card.Agent[..8] + "…" : card.Agent, card.Agent));
        if (where.Children.Count > 0) stack.Children.Add(Surface(where).Also(b => b.Padding = new Thickness(Theme.S4, Theme.S1)));

        Section(stack, "Description", card.Description, "No description yet. Tap Edit to add what the agent should do.");
        if (!string.IsNullOrWhiteSpace(card.Report)) Section(stack, "Report", card.Report, "");
        if (!string.IsNullOrWhiteSpace(card.Comments)) Section(stack, "Comments", card.Comments, "");
        stack.Children.Add(Kit.Text(card.Id, Theme.Caption, Theme.P.Faint, Theme.Mono).Also(l => l.Margin = new Thickness(Theme.S1, 0)));
        _taskScroll.Content = stack;
    }

    private static View FactChip(View lead, string text) => new Border
    {
        StrokeThickness = 1, Stroke = Theme.P.Line, BackgroundColor = Theme.P.Surface, HeightRequest = 34, Padding = new Thickness(Theme.S2, 0, Theme.S3, 0),
        Margin = new Thickness(0, 0, Theme.S2, Theme.S2), StrokeShape = new RoundRectangle { CornerRadius = 17 },
        Content = new HorizontalStackLayout { Spacing = 6, VerticalOptions = LayoutOptions.Center, Children = { lead.Also(v => v.VerticalOptions = LayoutOptions.Center), Kit.Text(text, Theme.Meta, Theme.P.Text, lines: 1).Also(l => l.VerticalOptions = LayoutOptions.Center) } },
    };

    private static View CopyRow(string name, string shown, string value)
    {
        var row = new Grid { ColumnDefinitions = { new(new GridLength(72)), new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = Theme.S2, MinimumHeightRequest = 44 };
        row.Add(Kit.Text(name, Theme.Meta, Theme.P.Muted).Also(l => l.VerticalOptions = LayoutOptions.Center));
        row.Add(Kit.Text(shown, Theme.Meta, Theme.P.Text, Theme.Mono, lines: 1).Also(l => { l.VerticalOptions = LayoutOptions.Center; l.LineBreakMode = LineBreakMode.HeadTruncation; }), 1);
        row.Add(Icons.Make(Icons.Copy, Theme.P.Faint, 18).Also(v => v.VerticalOptions = LayoutOptions.Center), 2);
        Kit.OnTap(row, async () => { await Clipboard.Default.SetTextAsync(value); Kit.Haptic(); await Toast.ShowAsync($"{name} copied"); });
        return row;
    }

    /// <summary>"c:\base\projects\nmc\x" → "nmc/x": the part a person recognises.</summary>
    private static string ShortPath(string path)
    {
        var parts = path.Split(['/', (char)92], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 2 ? path : "…/" + string.Join("/", parts[^2..]);
    }

    private void Section(Layout stack, string title, string markdown, string empty)
    {
        stack.Add(Kit.Text(title, Theme.Caption, Theme.P.Muted, Theme.Medium).Also(l => l.Margin = new Thickness(Theme.S1, Theme.S2, 0, -Theme.S2)));
        stack.Add(Surface(string.IsNullOrWhiteSpace(markdown)
            ? Kit.Text(empty, Theme.Meta, Theme.P.Faint)
            : Collapsible(markdown, Theme.Body, 360, title, $"Read the full {title.ToLowerInvariant()}", Theme.P.Surface)));
    }

    private static Border Surface(View content) => new()
    {
        StrokeThickness = 0, BackgroundColor = Theme.P.Surface, Padding = Theme.S4, StrokeShape = new RoundRectangle { CornerRadius = 16 }, Content = content,
    };

    private async Task ShowLogAsync()
    {
        await _vm.LoadLogAsync();
        var text = _vm.Log?.Text;
        var view = new ScrollView
        {
            Orientation = ScrollOrientation.Both, HeightRequest = 420,
            Content = Kit.Text(string.IsNullOrWhiteSpace(text) ? "No log yet." : text[^Math.Min(text.Length, 20000)..], Theme.Caption - 1, Theme.P.Text, Theme.Mono).Also(l => l.Padding = Theme.S4),
        };
        await ShowSheetAsync(view, _vm.Log?.Path is { Length: > 0 } p ? p : "Agent log");
    }

    // ---------- Menu ----------

    private Task MoveAsync() => _vm.Card is { } card
        ? CardActions.ShowMoveSheetAsync(_session, card, this, _ => MainThread.BeginInvokeOnMainThread(async () => { await Task.Delay(300); await LoadAsync(); }))
        : Task.CompletedTask;

    private Task ShowMenuAsync()
    {
        var card = _vm.Card;
        if (card is null) return Task.CompletedTask;
        var list = new VerticalStackLayout();
        void Item(string icon, string text, Func<Task> action)
        {
            var row = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, ColumnSpacing = Theme.S4, Padding = new Thickness(Theme.S5, 0), HeightRequest = 52 };
            row.Add(Icons.Make(icon, Theme.P.Muted, 22));
            row.Add(Kit.Text(text, Theme.Body).Also(l => l.VerticalOptions = LayoutOptions.Center), 1);
            Kit.OnTap(row, async () => { await CloseSheetAsync(); await action(); });
            list.Children.Add(row);
        }
        Item(Icons.Move, "Move to…", MoveAsync);
        Item(Icons.Edit, "Edit card", () => Navigation.PushModalAsync(new EditCardPage(_session, card), true));
        Item(Icons.Terminal, "Raw agent log", ShowLogAsync);
        Item(Icons.Refresh, "Refresh", () => LoadAsync());
        return ShowSheetAsync(list);
    }
}
