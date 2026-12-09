using Kanban.Mobile.Core;
using Kanban.Mobile.Ui;
using Kanban.P2P.Client;
using Microsoft.Maui.Controls.Shapes;

namespace Kanban.Mobile;

/// <summary>Home of a connected board: Inbox (triage), Board (one column at a time), Runner (connection).</summary>
public sealed class BoardHomePage : AppPage
{
    private enum Tab { Inbox, Board, Runner }

    private readonly BoardSession _session;
    private readonly PairingViewModel _pairings;
    private readonly Label _title = Kit.Text("", Theme.Title, font: Theme.Medium, lines: 1);
    private readonly HorizontalStackLayout _connection = new() { Spacing = 6 };
    private readonly ScrollView _scroll = new();
    private readonly Grid _nav = new() { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Star), new(GridLength.Star) } };
    private readonly Border _fab;
    private readonly Border _banner = new() { IsVisible = false, StrokeThickness = 0 };
    private Tab _tab = Tab.Inbox;
    private string? _column;
    private bool _renderQueued;
    private readonly Entry _searchField;
    private readonly Grid _searchHeader;
    private readonly View _header;
    private string? _query;
    private View? _navHost;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string? Text, DateTimeOffset At)> _activity = new();
    private IDispatcherTimer? _liveTimer;

    public BoardHomePage(BoardSession session, PairingViewModel pairings)
    {
        _session = session; _pairings = pairings;
        _fab = MakeFab();
        var header = new Grid
        {
            Padding = new Thickness(Theme.S5, Theme.S1, Theme.S1, 0), ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto), new(GridLength.Auto) },
            Children = { new VerticalStackLayout { Spacing = 0, VerticalOptions = LayoutOptions.Center, Children = { _title, _connection } } },
        };
        header.Add(Kit.IconButton(Icons.Search, () => { StartSearch(); return Task.CompletedTask; }, Theme.P.Muted, description: "Search"), 1);
        header.Add(Kit.IconButton(Icons.Refresh, async () => await RefreshAsync(), Theme.P.Muted, description: "Refresh"), 2);

        // Search replaces the header in place: back arrow + field; results replace the list.
        _searchField = new Entry { Placeholder = "Search cards", FontSize = Theme.Body + 1, TextColor = Theme.P.Text, PlaceholderColor = Theme.P.Faint, BackgroundColor = Colors.Transparent, ReturnType = ReturnType.Search, VerticalOptions = LayoutOptions.Center };
        _searchField.TextChanged += (_, _) => { _query = _searchField.Text ?? ""; Render(); };
        _searchHeader = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, Padding = new Thickness(Theme.S1, Theme.S1, Theme.S4, Theme.S1), IsVisible = false };
        _searchHeader.Add(Kit.IconButton(Icons.Back, () => { StopSearch(); return Task.CompletedTask; }, description: "Close search"));
        _searchHeader.Add(new Border { StrokeThickness = 0, BackgroundColor = Theme.P.Surface2, Padding = new Thickness(Theme.S3, 0), HeightRequest = 44, StrokeShape = new RoundRectangle { CornerRadius = 22 }, Content = _searchField }, 1);
        _header = header;

        var layout = new Grid { RowDefinitions = { new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) } };
        layout.Add(header, 0, 0);
        layout.Add(_searchHeader, 0, 0);
        layout.Add(_banner, 0, 1);
        layout.Add(new RefreshView { Content = _scroll, RefreshColor = Theme.P.Accent, Command = new Command(async () => await RefreshAsync()) }.Also(r =>
            r.Command = new Command(async () => { await RefreshAsync(); r.IsRefreshing = false; })), 0, 2);
        layout.Add(_fab, 0, 2);
        _navHost = new VerticalStackLayout { Children = { Kit.Divider(), _nav }, BackgroundColor = Theme.P.Surface };
        layout.Add(_navHost, 0, 3);
        Body = layout;

        _session.BoardUpdated += OnBoardUpdated;
        _session.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(BoardSession.State) or nameof(BoardSession.LastError)) QueueRender(); };
        Render();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        Render();
        // While agents run, re-render now and then so their latest step stays fresh.
        _liveTimer ??= Dispatcher.CreateTimer();
        _liveTimer.Interval = TimeSpan.FromSeconds(12);
        _liveTimer.Tick -= OnLiveTick; _liveTimer.Tick += OnLiveTick;
        _liveTimer.Start();
    }

    protected override void OnDisappearing() { base.OnDisappearing(); _liveTimer?.Stop(); }

    private void OnLiveTick(object? sender, EventArgs e)
    {
        if (_tab == Tab.Inbox && _session.Board?.Columns.Any(c => c.Cards.Any(x => x.Active)) == true) QueueRender();
    }

    protected override double ToastOffset => _fab.IsVisible ? 156 : 84;

    private void OnBoardUpdated(object? sender, EventArgs e) => QueueRender();

    private void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        MainThread.BeginInvokeOnMainThread(async () => { await Task.Delay(60); _renderQueued = false; Render(); });
    }

    private async Task RefreshAsync()
    {
        try
        {
            if (_session.State is ConnectionState.Failed or ConnectionState.Disconnected) await _session.ReconnectAsync();
            else await _session.RefreshAsync();
        }
        catch (Exception ex) { await Toast.ShowAsync(ex.Message, error: true); }
    }

    private void Render()
    {
        var board = _session.Board;
        _title.Text = board?.Name ?? _session.BoardName ?? "Board";
        RenderConnection();
        RenderNav(board);
        _fab.IsVisible = _tab != Tab.Runner && board is not null;
        if (_navHost is not null) _navHost.IsVisible = _query is null;
        if (_query is not null) { _fab.IsVisible = false; _scroll.Content = SearchView(board); return; }
        _scroll.Content = _tab switch
        {
            Tab.Inbox => board is null ? Skeleton() : InboxView(board),
            Tab.Board => board is null ? Skeleton() : BoardView(board),
            _ => RunnerView(),
        };
    }

    private void RenderConnection()
    {
        _connection.Children.Clear();
        var (text, color) = _session.State switch
        {
            ConnectionState.Connected => (_session.ConnectedVia is { } via && via.Contains("quic", StringComparison.OrdinalIgnoreCase) ? "Live over QUIC" : "Live", Theme.P.Success),
            ConnectionState.Connecting or ConnectionState.Reconnecting when _session.IsStale && _session.RunnerPeerId is { } peer && _session.Cache?.SavedAt(peer) is { } at
                => ($"Connecting… cards as of {at.ToLocalTime():HH:mm}", Theme.P.Warning),
            ConnectionState.Connecting => ("Connecting…", Theme.P.Warning),
            ConnectionState.Reconnecting => ("Reconnecting…", Theme.P.Warning),
            ConnectionState.Failed => ("Offline", Theme.P.Danger),
            _ => ("Not connected", Theme.P.Faint),
        };
        var dot = new Ellipse { Fill = new SolidColorBrush(color), WidthRequest = 7, HeightRequest = 7, VerticalOptions = LayoutOptions.Center };
        _connection.Children.Add(dot);
        _connection.Children.Add(Kit.Text(text, Theme.Caption, Theme.P.Muted));
        bool problem = _session.State is ConnectionState.Failed or ConnectionState.Reconnecting && !string.IsNullOrWhiteSpace(_session.LastError);
        _banner.IsVisible = problem;
        if (problem)
        {
            var row = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = Theme.S3, Padding = new Thickness(Theme.S4, Theme.S2) };
            row.Add(Icons.Make(Icons.Wifi, Theme.P.Danger, 18));
            row.Add(Kit.Text(_session.LastError!, Theme.Caption, Theme.P.Text, lines: 2).Also(l => l.VerticalOptions = LayoutOptions.Center), 1);
            row.Add(Kit.Text("Retry", Theme.Meta, Theme.P.AccentText, Theme.Medium).Also(l => { l.VerticalOptions = LayoutOptions.Center; Kit.OnTap(l, RefreshAsync); }), 2);
            _banner.BackgroundColor = Theme.P.DangerSoft;
            _banner.Content = row;
        }
    }

    private void RenderNav(BoardSnapshot? board)
    {
        _nav.Children.Clear();
        int attention = BoardInsights.AttentionCount(board);
        AddNav(Tab.Inbox, "Inbox", Icons.Inbox, attention > 0 ? attention.ToString() : null, 0);
        AddNav(Tab.Board, "Board", Icons.Board, null, 1);
        AddNav(Tab.Runner, "Runner", Icons.Link, null, 2);
    }

    private void AddNav(Tab tab, string text, string icon, string? badge, int column)
    {
        bool selected = _tab == tab;
        var color = selected ? Theme.P.Text : Theme.P.Muted;
        var pill = new Border
        {
            StrokeThickness = 0, BackgroundColor = selected ? Theme.P.AccentSoft : Colors.Transparent, WidthRequest = 60, HeightRequest = 32,
            StrokeShape = new RoundRectangle { CornerRadius = 16 }, HorizontalOptions = LayoutOptions.Center,
            Content = Icons.Make(icon, selected ? Theme.P.AccentText : color, 22),
        };
        var iconGrid = new Grid { HorizontalOptions = LayoutOptions.Center, Children = { pill } };
        if (badge is not null)
            iconGrid.Children.Add(new Border
            {
                StrokeThickness = 0, BackgroundColor = Theme.ColumnColor("blocked"), HeightRequest = 18, MinimumWidthRequest = 18, Padding = new Thickness(5, 0),
                StrokeShape = new RoundRectangle { CornerRadius = 9 }, HorizontalOptions = LayoutOptions.End, VerticalOptions = LayoutOptions.Start, Margin = new Thickness(0, -4, 4, 0),
                Content = Kit.Text(badge, 11, Colors.White, Theme.Medium).Also(l => { l.HorizontalTextAlignment = TextAlignment.Center; l.VerticalTextAlignment = TextAlignment.Center; }),
            });
        var item = new VerticalStackLayout
        {
            Spacing = 4, Padding = new Thickness(0, Theme.S3, 0, Theme.S3), BackgroundColor = Colors.Transparent,
            Children = { iconGrid, Kit.Text(text, Theme.Caption, color, selected ? Theme.Medium : Theme.Regular).Also(l => l.HorizontalTextAlignment = TextAlignment.Center) },
        };
        Kit.OnTap(item, () => { if (_tab != tab) { _tab = tab; Kit.Haptic(); Render(); _ = _scroll.ScrollToAsync(0, 0, false); } return Task.CompletedTask; });
        _nav.Add(item, column);
    }

    // ---------- Inbox ----------

    private View InboxView(BoardSnapshot board)
    {
        var stack = new VerticalStackLayout { Padding = new Thickness(0, 0, 0, 112) };
        var sections = BoardInsights.Inbox(board);
        int working = board.Columns.SelectMany(c => c.Cards).Count(c => c.Active);
        if (!sections.Any(s => s.Key == "needs-you"))
            stack.Children.Add(EmptyHint(Icons.Done, "Nothing needs you",
                working > 0 ? $"{working} {(working == 1 ? "agent is" : "agents are")} working. You'll see questions here." : "Agents' questions and finished work show up here."));
        foreach (var section in sections)
        {
            stack.Children.Add(SectionHeader(section.Title, section.Subtitle, section.Key switch { "needs-you" => Theme.ColumnColor("blocked"), "review" => Theme.ColumnColor("review"), _ => null }));
            var group = new VerticalStackLayout();
            int limit = section.Key is "done" or "new" or "queued" ? 4 : section.Key == "review" ? 5 : 50;
            foreach (var card in section.Cards.Take(limit))
            {
                if (group.Children.Count > 0) group.Children.Add(Kit.Divider(Theme.S4 + 32 + Theme.S3));
                group.Children.Add(CardRow.Create(_session, card, () => OpenCardAsync(card), this, showColumn: false,
                    activity: section.Key == "working" && card.Active ? ActivityOf(card) : null));
            }
            stack.Children.Add(Group(group));
            if (section.Cards.Count > limit)
            {
                var more = Kit.Text($"Show all {section.Cards.Count}", Theme.Meta, Theme.P.AccentText, Theme.Medium).Also(l => l.Margin = new Thickness(Theme.S5, Theme.S2, 0, 0));
                string column = section.Cards[0].Column;
                Kit.OnTap(more, () => { _tab = Tab.Board; _column = column; Render(); return Task.CompletedTask; });
                stack.Children.Add(more);
            }
        }
        return stack;
    }

    /// <summary>Latest step of a running agent; fetched in the background at most every 10 s per card.</summary>
    private string? ActivityOf(CardDto card)
    {
        string key = card.FileName;
        _activity.TryGetValue(key, out var known);
        if (DateTimeOffset.UtcNow - known.At > TimeSpan.FromSeconds(10))
        {
            _activity[key] = (known.Text, DateTimeOffset.UtcNow);
            _ = Task.Run(async () =>
            {
                try
                {
                    var chat = await _session.GetCardChatAsync(card.Id, 8);
                    string? text = ChatTimeline.LatestActivity(chat.Items);
                    if (text != known.Text) { _activity[key] = (text, DateTimeOffset.UtcNow); QueueRender(); }
                }
                catch { }
            });
        }
        return known.Text;
    }

    private static View Group(View content) => new Border
    {
        StrokeThickness = 0, BackgroundColor = Theme.P.Surface, Margin = new Thickness(Theme.S3, 0),
        StrokeShape = new RoundRectangle { CornerRadius = 16 }, Content = content,
    };

    private static View SectionHeader(string title, string subtitle, Color? accent)
    {
        var row = new HorizontalStackLayout { Spacing = Theme.S2, Margin = new Thickness(Theme.S5, Theme.S5, Theme.S5, Theme.S2) };
        if (accent is not null) row.Children.Add(new Ellipse { Fill = new SolidColorBrush(accent), WidthRequest = 8, HeightRequest = 8, VerticalOptions = LayoutOptions.Center });
        row.Children.Add(Kit.Text(title, Theme.Headline, font: Theme.Medium).Also(l => l.VerticalOptions = LayoutOptions.Center));
        row.Children.Add(Kit.Text(subtitle, Theme.Caption, Theme.P.Faint).Also(l => l.VerticalOptions = LayoutOptions.Center));
        return row;
    }

    private static View EmptyHint(string icon, string title, string text) => new VerticalStackLayout
    {
        Spacing = Theme.S2, Padding = new Thickness(Theme.S6, Theme.S6, Theme.S6, Theme.S2),
        Children =
        {
            Icons.Make(icon, Theme.P.Success, 32).Also(v => v.HorizontalOptions = LayoutOptions.Start),
            Kit.Text(title, Theme.Title - 2, font: Theme.Medium),
            Kit.Text(text, Theme.Meta, Theme.P.Muted),
        },
    };

    private static View Skeleton()
    {
        var stack = new VerticalStackLayout { Spacing = Theme.S3, Padding = new Thickness(Theme.S3, Theme.S6) };
        for (int i = 0; i < 5; i++)
        {
            var block = new Border { StrokeThickness = 0, BackgroundColor = Theme.P.Surface, HeightRequest = 84, StrokeShape = new RoundRectangle { CornerRadius = 16 } };
            var fade = new Animation { { 0, 0.5, new Animation(v => block.Opacity = v, 1, 0.5) }, { 0.5, 1, new Animation(v => block.Opacity = v, 0.5, 1) } };
            block.Loaded += (_, _) => fade.Commit(block, "skeleton", length: 1300, repeat: () => block.IsLoaded);
            stack.Children.Add(block);
        }
        return stack;
    }

    // ---------- Search ----------

    private void StartSearch()
    {
        _query = "";
        _header.IsVisible = false; _searchHeader.IsVisible = true;
        Render();
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(120), () => _searchField.Focus());
    }

    private void StopSearch()
    {
        _query = null; _searchField.Text = "";
        HideKeyboard();
        _header.IsVisible = true; _searchHeader.IsVisible = false;
        Render();
    }

    protected override bool OnBackButtonPressed()
    {
        if (_query is not null && !SheetOpen) { StopSearch(); return true; }
        return base.OnBackButtonPressed();
    }

    private View SearchView(BoardSnapshot? board)
    {
        var stack = new VerticalStackLayout { Padding = new Thickness(0, Theme.S2, 0, Theme.S8) };
        if (string.IsNullOrWhiteSpace(_query))
        {
            stack.Children.Add(Kit.Text("Titles, notes, reports, projects and tags.", Theme.Meta, Theme.P.Muted).Also(l => l.Margin = new Thickness(Theme.S5, Theme.S4)));
            return stack;
        }
        var results = BoardInsights.Search(board, _query);
        stack.Children.Add(Kit.Text(results.Count == 0 ? $"Nothing matches “{_query.Trim()}”." : results.Count == 1 ? "1 card" : $"{results.Count} cards", Theme.Caption, Theme.P.Muted).Also(l => l.Margin = new Thickness(Theme.S5, Theme.S2)));
        if (results.Count == 0) return stack;
        var group = new VerticalStackLayout();
        foreach (var card in results)
        {
            if (group.Children.Count > 0) group.Children.Add(Kit.Divider(Theme.S4 + 32 + Theme.S3));
            group.Children.Add(CardRow.Create(_session, card, () => OpenCardAsync(card), this, showColumn: true));
        }
        stack.Children.Add(Group(group));
        return stack;
    }

    // ---------- Board ----------

    private View BoardView(BoardSnapshot board)
    {
        if (_column is null || board.Columns.All(c => c.Id != _column))
            _column = board.Columns.FirstOrDefault(c => BoardInsights.RoleOf(c.Id) == ColumnRole.NeedsYou && c.Cards.Count > 0)?.Id
                ?? board.Columns.FirstOrDefault(c => c.Cards.Count > 0)?.Id ?? board.Columns.FirstOrDefault()?.Id;
        var column = board.Columns.FirstOrDefault(c => c.Id == _column);

        var chips = new HorizontalStackLayout { Spacing = Theme.S2, Padding = new Thickness(Theme.S4, Theme.S2, Theme.S4, Theme.S3) };
        foreach (var c in board.Columns)
        {
            var chip = Kit.Chip(c.Title, c.Id == _column, () => { _column = c.Id; Kit.Haptic(); Render(); }, c.Cards.Count.ToString(), Theme.ColumnColor(c.Id));
            var drop = new DropGestureRecognizer { AllowDrop = true };
            drop.DragOver += (_, e) => { e.AcceptedOperation = DataPackageOperation.Copy; chip.Scale = 1.08; };
            drop.DragLeave += (_, _) => chip.Scale = 1;
            drop.Drop += async (_, e) => { chip.Scale = 1; if (DraggedCard(e) is { } dragged && dragged.Column != c.Id) await CardActions.MoveAsync(_session, dragged, c.Id, this); };
            chip.GestureRecognizers.Add(drop);
            chips.Children.Add(chip);
        }
        var stack = new VerticalStackLayout { Padding = new Thickness(0, 0, 0, 112) };
        var strip = new ScrollView { Orientation = ScrollOrientation.Horizontal, HorizontalScrollBarVisibility = ScrollBarVisibility.Never, Content = chips };
        stack.Children.Add(strip);
        int selectedIndex = board.Columns.ToList().FindIndex(c => c.Id == _column);
        if (selectedIndex > 1)
            strip.Loaded += (_, _) => Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(50), async () =>
            {
                if (chips.Children.ElementAtOrDefault(selectedIndex - 1) is Element before) await strip.ScrollToAsync(before, ScrollToPosition.Start, false);
            });
        if (column is null) return stack;

        stack.Children.Add(Kit.Text(ColumnHint(column.Id), Theme.Caption, Theme.P.Faint).Also(l => l.Margin = new Thickness(Theme.S5, 0, Theme.S5, Theme.S2)));
        if (column.Cards.Count == 0)
        {
            stack.Children.Add(EmptyHint(Icons.Inbox, $"{column.Title} is empty", "Long-press a card elsewhere and drop it on this chip to move it here."));
            return stack;
        }
        var group = new VerticalStackLayout();
        for (int i = 0; i < column.Cards.Count; i++)
        {
            var card = column.Cards[i];
            int index = i;
            if (group.Children.Count > 0) group.Children.Add(Kit.Divider(Theme.S4 + 32 + Theme.S3));
            group.Children.Add(CardRow.Create(_session, card, () => OpenCardAsync(card), this, showColumn: false, decorate: row =>
            {
                var drag = new DragGestureRecognizer();
                drag.DragStarting += (_, e) => { e.Data.Properties["cardId"] = card.Id; Kit.Haptic(true); };
                row.GestureRecognizers.Add(drag);
                var drop = new DropGestureRecognizer { AllowDrop = true };
                drop.Drop += async (_, e) => { if (DraggedCard(e) is { } dragged && dragged.Id != card.Id) { await _session.MoveCardAsync(dragged.Id, column.Id, index); Kit.Haptic(); } };
                row.GestureRecognizers.Add(drop);
            }));
        }
        stack.Children.Add(Group(group));
        stack.Children.Add(Kit.Text("Swipe right for the next step, left to move. Long-press to drag onto a column.", Theme.Caption, Theme.P.Faint)
            .Also(l => { l.Margin = new Thickness(Theme.S5, Theme.S3); l.HorizontalTextAlignment = TextAlignment.Center; }));
        return stack;
    }

    private CardDto? DraggedCard(DropEventArgs e) =>
        e.Data.Properties.TryGetValue("cardId", out var value) && value?.ToString() is { } id
            ? _session.Board?.Columns.SelectMany(c => c.Cards).FirstOrDefault(c => c.Id == id) : null;

    private static string ColumnHint(string columnId) => BoardInsights.RoleOf(columnId) switch
    {
        ColumnRole.Inbox => "New ideas. Start one to queue it for an agent.",
        ColumnRole.Parked => "Parked for later.",
        ColumnRole.Queued => "Agents pick cards up from here.",
        ColumnRole.Working => "Agents are working on these.",
        ColumnRole.NeedsYou => "Agents are waiting for your answer.",
        ColumnRole.Review => "Waiting for your review.",
        ColumnRole.Done => "Finished by agents. Confirm or reply to reopen.",
        ColumnRole.Archived => "Confirmed and closed.",
        _ => "",
    };

    // ---------- Runner ----------

    private View RunnerView()
    {
        var stack = new VerticalStackLayout { Spacing = Theme.S3, Padding = new Thickness(Theme.S3, Theme.S4, Theme.S3, Theme.S8) };
        var info = new VerticalStackLayout { Spacing = Theme.S3, Padding = Theme.S4 };
        bool live = _session.State == ConnectionState.Connected;
        var (stateText, stateColor) = _session.State switch
        {
            ConnectionState.Connected => ("Connected to the runner", Theme.P.Success),
            ConnectionState.Connecting or ConnectionState.Reconnecting => ("Connecting to the runner…", Theme.P.Warning),
            ConnectionState.Failed => ("Can't reach the runner", Theme.P.Danger),
            _ => ("Not connected", Theme.P.Faint),
        };
        var status = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, ColumnSpacing = Theme.S3 };
        status.Add(new Border { WidthRequest = 40, HeightRequest = 40, StrokeThickness = 0, BackgroundColor = Theme.Soft(stateColor), StrokeShape = new RoundRectangle { CornerRadius = 20 }, Content = Icons.Make(Icons.Wifi, stateColor, 22), VerticalOptions = LayoutOptions.Start });
        status.Add(new VerticalStackLayout
        {
            Spacing = 2,
            Children =
            {
                Kit.Text(stateText, Theme.Body, font: Theme.Medium),
                Kit.Text(live ? BoardInsights.DescribeRoute(_session.ConnectedVia) + ". End-to-end encrypted." : _session.LastError ?? "The runner on your computer must be running with mobile access on.", Theme.Meta, Theme.P.Muted),
            },
        }, 1);
        info.Children.Add(status);
        if (!string.IsNullOrEmpty(_session.RunnerPeerId))
        {
            var id = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, MinimumHeightRequest = 40 };
            id.Add(Kit.Text("Runner " + Shorten(_session.RunnerPeerId), Theme.Caption, Theme.P.Faint, Theme.Mono).Also(l => l.VerticalOptions = LayoutOptions.Center));
            id.Add(Icons.Make(Icons.Copy, Theme.P.Faint, 16).Also(v => v.VerticalOptions = LayoutOptions.Center), 1);
            Kit.OnTap(id, async () => { await Clipboard.Default.SetTextAsync(_session.RunnerPeerId!); await Toast.ShowAsync("Runner id copied"); });
            info.Children.Add(id);
        }
        if (!live) info.Children.Add(new HorizontalStackLayout { Children = { Kit.Button("Reconnect", async () => { await _session.ReconnectAsync(); Render(); }, primary: true, icon: Icons.Refresh) } });
        stack.Children.Add(Group(info));

        var boards = new VerticalStackLayout { Spacing = 0 };
        boards.Children.Add(Kit.Text("Boards on this phone", Theme.Headline, font: Theme.Medium).Also(l => l.Margin = new Thickness(Theme.S4, Theme.S4, Theme.S4, Theme.S2)));
        foreach (var pairing in _pairings.Pairings)
        {
            bool current = pairing.RunnerPeerId == _session.RunnerPeerId;
            var row = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, Padding = new Thickness(Theme.S4, Theme.S2), MinimumHeightRequest = 56 };
            row.Add(new VerticalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center, Children = { Kit.Text(pairing.BoardName, Theme.Body, font: Theme.Medium), Kit.Text(Shorten(pairing.RunnerPeerId), Theme.Caption, Theme.P.Faint) } });
            if (current) row.Add(Kit.Pill("Open", Theme.P.Success), 1);
            else
            {
                // Tap the row to switch; the trash button forgets that board without opening it.
                row.Add(Kit.IconButton(Icons.Delete, async () =>
                {
                    if (!await DisplayAlertAsync($"Forget {pairing.BoardName}?", "This phone will need a new QR scan to connect to it again.", "Forget", "Cancel")) return;
                    await _pairings.ForgetAsync(pairing);
                    _session.Cache?.Remove(pairing.RunnerPeerId);
                    Render();
                }, Theme.P.Faint, 22, description: $"Forget {pairing.BoardName}"), 1);
                Kit.OnTap(row, async () => { await _pairings.ConnectAsync(pairing); App.RememberPairing(pairing.Id); Render(); });
            }
            boards.Children.Add(row);
        }
        var scan = Kit.Button("Pair another board", async () => await App.CurrentApp!.ScanAsync(), primary: false, icon: Icons.Qr);
        boards.Children.Add(scan.Also(s => s.Margin = new Thickness(Theme.S4, Theme.S2, Theme.S4, Theme.S4)));
        stack.Children.Add(Group(boards));

        var forget = Kit.Button("Forget this board", async () =>
        {
            if (!await DisplayAlertAsync("Forget board?", "This phone will need a new QR scan to connect again.", "Forget", "Cancel")) return;
            var saved = _pairings.Pairings.FirstOrDefault(p => p.RunnerPeerId == _session.RunnerPeerId);
            await _session.DisconnectAsync();
            if (saved is not null) { await _pairings.ForgetAsync(saved); _session.Cache?.Remove(saved.RunnerPeerId); }
            App.CurrentApp!.ShowBoards();
        }, primary: false, icon: Icons.Logout, tint: Theme.P.Danger);
        stack.Children.Add(forget.Also(f => f.Margin = new Thickness(Theme.S2, Theme.S2)));
        stack.Children.Add(Kit.Text("Replies, moves and new cards go straight to the runner on your computer through an encrypted libp2p relay.", Theme.Caption, Theme.P.Faint)
            .Also(l => l.Margin = new Thickness(Theme.S3, Theme.S2)));
        return stack;
    }

    private static void AddFact(Layout stack, string name, string value)
    {
        var row = new Grid { ColumnDefinitions = { new(new GridLength(96)), new(GridLength.Star) } };
        row.Add(Kit.Text(name, Theme.Meta, Theme.P.Muted));
        row.Add(Kit.Text(value, Theme.Meta, lines: 3), 1);
        stack.Add(row);
    }

    private static string Shorten(string? peerId) => string.IsNullOrEmpty(peerId) ? "—" : peerId.Length > 16 ? peerId[..8] + "…" + peerId[^6..] : peerId;

    // ---------- Navigation ----------

    private Border MakeFab()
    {
        var fab = new Border
        {
            StrokeThickness = 0, BackgroundColor = Theme.P.Accent, HeightRequest = 56, Padding = new Thickness(Theme.S5, 0, Theme.S6, 0),
            StrokeShape = new RoundRectangle { CornerRadius = 18 }, HorizontalOptions = LayoutOptions.End, VerticalOptions = LayoutOptions.End,
            Margin = new Thickness(0, 0, Theme.S4, Theme.S4),
            Shadow = new Shadow { Brush = new SolidColorBrush(Colors.Black), Opacity = Theme.P.Dark ? 0.5f : 0.22f, Radius = 14, Offset = new Point(0, 4) },
            Content = new HorizontalStackLayout { Spacing = Theme.S2, VerticalOptions = LayoutOptions.Center, Children = { Icons.Make(Icons.Add, Theme.P.OnAccent, 22), Kit.Text("New task", Theme.Body, Theme.P.OnAccent, Theme.Medium) } },
        };
        Kit.OnTap(fab, async () => await Navigation.PushModalAsync(new NewCardPage(_session, Created), true));
        return fab;
    }

    /// <summary>After capture: show the card where it landed and offer to open it.</summary>
    private void Created(CardDto card)
    {
        if (_tab == Tab.Board) { _column = card.Column; Render(); }
        _ = Toast.ShowAsync($"Added to {CardRow.TitleOf(_session.Board, card.Column)}", actionText: "Open", action: () => OpenCardAsync(card));
    }

    private Task OpenCardAsync(CardDto card) => Navigation.PushAsync(new CardPage(_session, card.Id), true);
}
