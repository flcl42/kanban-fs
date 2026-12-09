using Kanban.Mobile.Core;
using Kanban.Mobile.Ui;
using Kanban.P2P.Client;
using Microsoft.Maui.Controls.Shapes;

namespace Kanban.Mobile;

/// <summary>
/// Quick capture: a title and notes on an open page, with agent, project, tags and "start now"
/// as pills docked above the keyboard. Lands in "new" unless started.
/// </summary>
public sealed class NewCardPage : AppPage
{
    private readonly BoardSession _session;
    private readonly Entry _title;
    private readonly Editor _description;
    private readonly HorizontalStackLayout _pills = new() { Spacing = Theme.S2, Padding = new Thickness(Theme.S3, 0) };
    private readonly Label _where = Kit.Text("", Theme.Caption, Theme.P.Muted);
    private readonly Border _create;
    private string? _model;
    private string? _project;
    private List<string> _tags = [];
    private bool _start;

    private readonly Action<CardDto>? _created;

    public NewCardPage(BoardSession session, Action<CardDto>? created = null)
    {
        _session = session; _created = created;
        _title = new Entry
        {
            Placeholder = "Task title", FontSize = Theme.Title + 2, FontFamily = Theme.Medium, TextColor = Theme.P.Text, PlaceholderColor = Theme.P.Faint,
            BackgroundColor = Colors.Transparent, ReturnType = ReturnType.Next, Text = Preferences.Get("new:title", ""),
        };
        _description = new Editor
        {
            Placeholder = "What should the agent do? Links, files, how you'll check it… Markdown works.", FontSize = Theme.Body, TextColor = Theme.P.Text,
            PlaceholderColor = Theme.P.Faint, BackgroundColor = Colors.Transparent, AutoSize = EditorAutoSizeOption.TextChanges, MinimumHeightRequest = 200,
            Text = Preferences.Get("new:description", ""),
        };
        _title.Completed += (_, _) => _description.Focus();
        _title.TextChanged += (_, _) => { Preferences.Set("new:title", _title.Text ?? ""); UpdateCreate(); };
        _description.TextChanged += (_, _) => Preferences.Set("new:description", _description.Text ?? "");
        _model = Suggestions(c => c.Model).FirstOrDefault();

        _create = Kit.Button("Create", CreateAsync, height: 40);
        var header = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) }, Padding = new Thickness(Theme.S1, Theme.S1, Theme.S3, Theme.S1) };
        header.Add(Kit.IconButton(Icons.Close, () => Navigation.PopModalAsync(), description: "Close"));
        header.Add(Kit.Text("New task", Theme.Headline + 1, font: Theme.Medium).Also(l => l.VerticalOptions = LayoutOptions.Center), 1);
        header.Add(_create.Also(b => b.VerticalOptions = LayoutOptions.Center), 2);

        var page = new VerticalStackLayout { Spacing = 0, Padding = new Thickness(Theme.S4, 0, Theme.S4, Theme.S6), Children = { _title, _description } };
        var dock = new VerticalStackLayout
        {
            Spacing = Theme.S2, Padding = new Thickness(0, Theme.S2, 0, Theme.S2), BackgroundColor = Theme.P.Surface,
            Children =
            {
                _where.Also(l => l.Margin = new Thickness(Theme.S4, 0)),
                new ScrollView { Orientation = ScrollOrientation.Horizontal, HorizontalScrollBarVisibility = ScrollBarVisibility.Never, Content = _pills },
            },
        };
        var layout = new Grid { RowDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) } };
        layout.Add(header, 0, 0);
        layout.Add(new ScrollView { Content = page }, 0, 1);
        layout.Add(new VerticalStackLayout { Children = { Kit.Divider(), dock } }, 0, 2);
        Body = layout;
        RenderPills();
        UpdateCreate();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(350), () => _title.Focus());
    }

    private IEnumerable<string> Suggestions(Func<CardDto, string> pick) =>
        (_session.Board?.Columns.SelectMany(c => c.Cards) ?? [])
            .OrderByDescending(c => c.ModifiedAtUtc).Select(pick).Where(v => !string.IsNullOrWhiteSpace(v))
            .GroupBy(v => v, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(8);

    private static string AgentOfModel(string? model) =>
        string.IsNullOrWhiteSpace(model) ? "" : BoardInsights.AgentOf(new CardDto("", "", "", "", [], "", model, "", null, "", "", "", "", false, null, null));

    /// <summary>"codex/gpt-6.1-sol/high" → "gpt-6.1-sol high" (the avatar already says Codex).</summary>
    public static string ModelLabel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return "Board default";
        var parts = model.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 1 && AgentOfModel(model) == parts[0].ToLowerInvariant()) parts.RemoveAt(0);
        return string.Join(" ", parts);
    }

    private void RenderPills()
    {
        _pills.Children.Clear();
        string agent = AgentOfModel(_model);
        _pills.Children.Add(Pill(agent.Length > 0 ? Kit.Avatar(agent, 22) : Icons.Make(Icons.Bolt, Theme.P.Muted, 18), ModelLabel(_model), false, PickModelAsync));
        _pills.Children.Add(Pill(Icons.Make(_start ? Icons.Check : Icons.Play, _start ? Theme.P.OnAccent : Theme.P.Muted, 18), "Start now", _start,
            () => { _start = !_start; Kit.Haptic(); RenderPills(); return Task.CompletedTask; }));
        _pills.Children.Add(Pill(Icons.Make(Icons.Board, _project is null ? Theme.P.Muted : Theme.P.AccentText, 18), _project ?? "Project", false, PickProjectAsync));
        _pills.Children.Add(Pill(Kit.Text("#", Theme.Body, _tags.Count == 0 ? Theme.P.Muted : Theme.P.AccentText, Theme.Medium), _tags.Count == 0 ? "Tags" : string.Join(" ", _tags), false, EditTagsAsync));
        string to = CardRow.TitleOf(_session.Board, (_start ? BoardInsights.QueueColumn(_session.Board) : BoardInsights.NewCardColumn(_session.Board)) ?? "new");
        _where.Text = _start ? $"Goes to {to}: an agent picks it up right away." : $"Lands in {to}. Start it when you're ready.";
    }

    private static View Pill(View lead, string text, bool on, Func<Task> tap)
    {
        var row = new HorizontalStackLayout { Spacing = 6, VerticalOptions = LayoutOptions.Center, Children = { lead.Also(v => v.VerticalOptions = LayoutOptions.Center) } };
        row.Children.Add(Kit.Text(text, Theme.Meta, on ? Theme.P.OnAccent : Theme.P.Text, Theme.Medium, lines: 1).Also(l => { l.VerticalOptions = LayoutOptions.Center; l.MaximumWidthRequest = 180; }));
        var pill = new Border
        {
            StrokeThickness = on ? 0 : 1, Stroke = Theme.P.Line, BackgroundColor = on ? Theme.P.Accent : Theme.P.Surface2, HeightRequest = 40,
            Padding = new Thickness(Theme.S3, 0, Theme.S4, 0), StrokeShape = new RoundRectangle { CornerRadius = 20 }, Content = row,
        };
        Kit.OnTap(pill, tap);
        return pill;
    }

    private Task PickModelAsync()
    {
        var options = Suggestions(c => c.Model).Prepend("").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return PickAsync("Agent", options, _model ?? "", m => AgentOfModel(m) is { Length: > 0 } a ? Kit.Avatar(a, 28) : Icons.Make(Icons.Bolt, Theme.P.Muted, 22),
            m => m.Length == 0 ? "Board default" : ModelLabel(m), m => m.Length == 0 ? "Whatever the runner is set to" : Theme.AgentName(AgentOfModel(m)),
            "Other model, e.g. claude/opus/max", v => { _model = string.IsNullOrWhiteSpace(v) ? null : v.Trim(); RenderPills(); });
    }

    private Task PickProjectAsync()
    {
        var options = Suggestions(c => c.Project).Prepend("").ToList();
        return PickAsync("Project", options, _project ?? "", _ => Icons.Make(Icons.Board, Theme.P.Muted, 22),
            p => p.Length == 0 ? "No project" : p, _ => null, "Other project", v => { _project = string.IsNullOrWhiteSpace(v) ? null : v.Trim(); RenderPills(); });
    }

    private Task EditTagsAsync()
    {
        var entry = new Entry { Text = string.Join(" ", _tags), Placeholder = "quic lc urgent", FontSize = Theme.Body, TextColor = Theme.P.Text, PlaceholderColor = Theme.P.Faint, BackgroundColor = Colors.Transparent };
        var known = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, Margin = new Thickness(Theme.S4, Theme.S3, Theme.S4, 0) };
        foreach (var tag in (_session.Board?.Columns.SelectMany(c => c.Cards).SelectMany(c => c.Tags) ?? []).GroupBy(t => t, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(12))
        {
            var chip = Kit.Chip("#" + tag, false, () => { entry.Text = ((entry.Text ?? "").Trim() + " " + tag).Trim(); });
            known.Children.Add(chip.Also(c => c.Margin = new Thickness(0, 0, Theme.S2, Theme.S2)));
        }
        var done = Kit.Button("Done", async () => { await CloseSheetAsync(); }, height: 44);
        var box = new Border { StrokeThickness = 1, Stroke = Theme.P.Line, BackgroundColor = Theme.P.Surface2, Padding = new Thickness(Theme.S3, 0), StrokeShape = new RoundRectangle { CornerRadius = 12 }, Margin = new Thickness(Theme.S4, 0), Content = entry };
        var stack = new VerticalStackLayout { Spacing = Theme.S2, Children = { box, known, done.Also(d => d.Margin = new Thickness(Theme.S4, Theme.S2)) } };
        entry.Completed += async (_, _) => await CloseSheetAsync();
        var shown = ShowSheetAsync(stack, "Tags");
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(300), () => entry.Focus());
        return shown.ContinueWith(_ => MainThread.BeginInvokeOnMainThread(() =>
        {
            _tags = (entry.Text ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(t => t.TrimStart('#')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            RenderPills();
        }));
    }

    /// <summary>A bottom-sheet list with a free-text row at the end.</summary>
    private Task PickAsync(string title, IReadOnlyList<string> options, string selected, Func<string, View> lead, Func<string, string> label,
        Func<string, string?> sub, string customPlaceholder, Action<string> picked)
    {
        var list = new VerticalStackLayout();
        foreach (var option in options)
        {
            bool on = string.Equals(option, selected, StringComparison.OrdinalIgnoreCase);
            var row = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = Theme.S3, Padding = new Thickness(Theme.S5, Theme.S2), MinimumHeightRequest = 56 };
            row.Add(lead(option).Also(v => v.VerticalOptions = LayoutOptions.Center));
            var text = new VerticalStackLayout { Spacing = 0, VerticalOptions = LayoutOptions.Center, Children = { Kit.Text(label(option), Theme.Body, font: on ? Theme.Medium : Theme.Regular, lines: 1) } };
            if (sub(option) is { Length: > 0 } s) text.Children.Add(Kit.Text(s, Theme.Caption, Theme.P.Muted));
            row.Add(text, 1);
            if (on) row.Add(Icons.Make(Icons.Check, Theme.P.Accent, 22).Also(v => v.VerticalOptions = LayoutOptions.Center), 2);
            Kit.OnTap(row, async () => { picked(option); Kit.Haptic(); await CloseSheetAsync(); });
            list.Children.Add(row);
        }
        var custom = new Entry { Placeholder = customPlaceholder, FontSize = Theme.Body, TextColor = Theme.P.Text, PlaceholderColor = Theme.P.Faint, BackgroundColor = Colors.Transparent, ReturnType = ReturnType.Done };
        custom.Completed += async (_, _) => { if (!string.IsNullOrWhiteSpace(custom.Text)) { picked(custom.Text); await CloseSheetAsync(); } };
        list.Children.Add(new Border
        {
            StrokeThickness = 1, Stroke = Theme.P.Line, BackgroundColor = Theme.P.Surface2, Padding = new Thickness(Theme.S3, 0), Margin = new Thickness(Theme.S4, Theme.S2, Theme.S4, 0),
            StrokeShape = new RoundRectangle { CornerRadius = 12 }, Content = custom,
        });
        return ShowSheetAsync(list, title);
    }

    private void UpdateCreate() => _create.Opacity = string.IsNullOrWhiteSpace(_title.Text) ? 0.4 : 1;

    private async Task CreateAsync()
    {
        string title = _title.Text?.Trim() ?? "";
        if (title.Length == 0) { _title.Focus(); return; }
        string? column = _start ? BoardInsights.QueueColumn(_session.Board) : BoardInsights.NewCardColumn(_session.Board);
        try
        {
            var card = await _session.CreateCardAsync(new CreateCardRequest(column, title, _description.Text?.Trim() ?? "", _tags, _project, _model, 0));
            Preferences.Remove("new:title"); Preferences.Remove("new:description");
            Kit.Haptic();
            await Navigation.PopModalAsync();
            _created?.Invoke(card);
        }
        catch (Exception ex) { await Toast.ShowAsync("Could not create: " + ex.Message, error: true); }
    }
}
