using Kanban.Mobile.Core;
using Kanban.P2P.Client;
using Microsoft.Maui.Controls.Shapes;

namespace Kanban.Mobile.Ui;

/// <summary>Full-width list row for a card: agent, title, why-to-open preview, status. Swipe for the next step.</summary>
public static class CardRow
{
    public static View Create(BoardSession session, CardDto card, Func<Task> open, AppPage page, bool showColumn = true, Action<View>? decorate = null, string? activity = null)
    {
        var board = session.Board;
        string agent = BoardInsights.AgentOf(card);
        var now = DateTimeOffset.UtcNow;

        var meta = new HorizontalStackLayout { Spacing = Theme.S2, VerticalOptions = LayoutOptions.Center };
        if (card.Active) meta.Children.Add(WorkingPill());
        else if (showColumn) meta.Children.Add(Kit.Pill(TitleOf(board, card.Column), Theme.ColumnColor(card.Column)));
        if (decorate is not null && !string.IsNullOrWhiteSpace(card.Project)) meta.Children.Add(Kit.Text(card.Project, Theme.Caption, Theme.P.Muted).Also(l => l.VerticalOptions = LayoutOptions.Center));
        if (showColumn || decorate is not null) foreach (var tag in card.Tags.Where(t => !IsAgentTag(t)).Take(2))
            meta.Children.Add(Kit.Text("#" + tag, Theme.Caption, Theme.P.Faint).Also(l => l.VerticalOptions = LayoutOptions.Center));

        var title = Kit.Text(card.Title, Theme.Headline, font: Theme.Medium, lines: 2);
        var time = Kit.Text(BoardInsights.RelativeTime(card.ModifiedAtUtc, now), Theme.Caption, Theme.P.Faint).Also(l => { l.HorizontalOptions = LayoutOptions.End; l.VerticalOptions = LayoutOptions.Start; l.Margin = new Thickness(0, 2, 0, 0); });
        var top = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = Theme.S2 };
        top.Add(title); top.Add(time, 1);

        var text = new VerticalStackLayout { Spacing = 4 };
        text.Children.Add(top);
        string preview = activity ?? BoardInsights.Preview(card);
        if (activity is not null)
        {
            // Live line for a running agent: a terminal glyph and its newest step.
            var live = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, ColumnSpacing = 6 };
            live.Add(Icons.Make(Icons.Terminal, Theme.ColumnColor("doing"), 14).Also(v => { v.VerticalOptions = LayoutOptions.Start; v.Margin = new Thickness(0, 2, 0, 0); }));
            live.Add(Kit.Text(activity, Theme.Meta, Theme.P.Text, lines: 2, lineHeight: 1.3), 1);
            text.Children.Add(live);
        }
        else if (preview.Length > 0)
        {
            bool question = BoardInsights.RoleOf(card.Column) == ColumnRole.NeedsYou;
            text.Children.Add(Kit.Text(preview, Theme.Meta, question ? Theme.P.Text : Theme.P.Muted, lines: 2, lineHeight: 1.3));
        }
        if (meta.Children.Count > 0) text.Children.Add(meta.Also(m => m.Margin = new Thickness(0, 2, 0, 0)));

        var grid = new Grid
        {
            ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, ColumnSpacing = Theme.S3,
            Padding = new Thickness(Theme.S4, Theme.S3, Theme.S4, Theme.S3), BackgroundColor = Theme.P.Surface, MinimumHeightRequest = 64,
        };
        grid.Add(Kit.Avatar(agent, 32).Also(a => a.Margin = new Thickness(0, 1, 0, 0)));
        grid.Add(text, 1);
        Kit.OnTap(grid, open);
        decorate?.Invoke(grid);

        var swipe = new SwipeView { Content = grid, BackgroundColor = Theme.P.Surface, Threshold = 90 };
        if (board is not null && BoardInsights.NextStep(board, card) is { } step)
        {
            var color = Theme.ColumnColor(step.ToColumn);
            var item = new SwipeItemView
            {
                Content = SwipeLabel(step.Label, Icons.Forward, color),
                Command = new Command(async () => await CardActions.MoveAsync(session, card, step.ToColumn, page)),
            };
            swipe.LeftItems = new SwipeItems(new[] { item }) { Mode = SwipeMode.Execute };
        }
        var moveItem = new SwipeItemView
        {
            Content = SwipeLabel("Move", Icons.Move, Theme.P.Muted),
            Command = new Command(async () => await CardActions.ShowMoveSheetAsync(session, card, page)),
        };
        swipe.RightItems = new SwipeItems(new[] { moveItem }) { Mode = SwipeMode.Execute };
        return swipe;
    }

    private static View SwipeLabel(string text, string icon, Color color) => new Grid
    {
        BackgroundColor = Theme.Soft(color), WidthRequest = 112, Padding = new Thickness(Theme.S4, 0),
        Children =
        {
            new VerticalStackLayout
            {
                Spacing = 4, VerticalOptions = LayoutOptions.Center, HorizontalOptions = LayoutOptions.Center,
                Children = { Icons.Make(icon, color, 22), Kit.Text(text, Theme.Caption, color, Theme.Medium).Also(l => l.HorizontalTextAlignment = TextAlignment.Center) },
            },
        },
    };

    public static View WorkingPill()
    {
        var color = Theme.ColumnColor("doing");
        var dot = new Ellipse { Fill = new SolidColorBrush(color), WidthRequest = 7, HeightRequest = 7, VerticalOptions = LayoutOptions.Center };
        Pulse(dot);
        return new Border
        {
            StrokeThickness = 0, BackgroundColor = Theme.Soft(color), Padding = new Thickness(9, 4, 11, 4), StrokeShape = new RoundRectangle { CornerRadius = 999 },
            HorizontalOptions = LayoutOptions.Start,
            Content = new HorizontalStackLayout { Spacing = 6, Children = { dot, Kit.Text("Working", Theme.Caption, Theme.P.Text, Theme.Medium) } },
        };
    }

    /// <summary>The one looping animation in the app: the working dot.</summary>
    public static void Pulse(View dot)
    {
        void Start()
        {
            var breathe = new Animation
            {
                { 0, 0.5, new Animation(v => dot.Opacity = v, 1, 0.3) },
                { 0.5, 1, new Animation(v => dot.Opacity = v, 0.3, 1) },
            };
            breathe.Commit(dot, "pulse", length: 1400, easing: Easing.Linear, repeat: () => dot.IsLoaded);
        }
        dot.Loaded += (_, _) => Start();
        dot.Unloaded += (_, _) => dot.AbortAnimation("pulse");
    }

    public static string TitleOf(BoardSnapshot? board, string columnId) =>
        board?.Columns.FirstOrDefault(c => c.Id == columnId)?.Title ?? columnId;

    private static bool IsAgentTag(string tag) => tag.ToLowerInvariant() is "claude" or "codex" or "kimi" or "deepseek" or "opencode" or "devin";
}

public static class CardActions
{
    /// <summary>Moves optimistically and confirms at once with an Undo snackbar; the network catches up behind it.</summary>
    public static async Task MoveAsync(BoardSession session, CardDto card, string toColumn, AppPage page, bool undo = true)
    {
        string from = card.Column;
        int index = session.Board?.Columns.FirstOrDefault(c => c.Id == from)?.Cards.ToList().FindIndex(c => c.Id == card.Id) ?? -1;
        Kit.Haptic();
        var moving = session.MoveCardAsync(card.Id, toColumn, toColumn == from ? null : 0);
        string movedId = toColumn + "/" + card.FileName;
        var message = $"Moved to {CardRow.TitleOf(session.Board, toColumn)}";
        if (undo && from != toColumn)
            _ = Toast.ShowAsync(message, actionText: "Undo", action: async () =>
            {
                try { await moving; await session.MoveCardAsync(movedId, from, index < 0 ? null : index); Kit.Haptic(); }
                catch (Exception ex) { await Toast.ShowAsync("Could not undo: " + ex.Message, error: true); }
            });
        else _ = Toast.ShowAsync(message);
        try { await moving; }
        catch (Exception ex) { await Toast.ShowAsync("Not moved: " + ex.Message, error: true); }
    }

    public static Task ShowMoveSheetAsync(BoardSession session, CardDto card, AppPage page, Action<string>? moved = null)
    {
        var list = new VerticalStackLayout();
        var board = session.Board;
        if (board is null) return Task.CompletedTask;
        foreach (var column in board.Columns)
        {
            bool current = column.Id == card.Column;
            var row = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = Theme.S3, Padding = new Thickness(Theme.S5, 0), HeightRequest = 52 };
            row.Add(new Ellipse { Fill = new SolidColorBrush(Theme.ColumnColor(column.Id)), WidthRequest = 10, HeightRequest = 10, VerticalOptions = LayoutOptions.Center });
            row.Add(Kit.Text(column.Title, Theme.Body, font: current ? Theme.Medium : Theme.Regular).Also(l => l.VerticalOptions = LayoutOptions.Center), 1);
            row.Add(current ? Icons.Make(Icons.Check, Theme.P.Accent, 22) : Kit.Text(column.Cards.Count.ToString(), Theme.Meta, Theme.P.Faint).Also(l => l.VerticalOptions = LayoutOptions.Center), 2);
            if (current) row.BackgroundColor = Theme.P.AccentSoft.WithAlpha(0.5f);
            Kit.OnTap(row, async () =>
            {
                await page.CloseSheetAsync();
                if (!current) { await MoveAsync(session, card, column.Id, page); moved?.Invoke(column.Id); }
            });
            list.Children.Add(row);
        }
        return page.ShowSheetAsync(list, "Move to");
    }
}
