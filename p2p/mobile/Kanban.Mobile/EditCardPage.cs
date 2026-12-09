using Kanban.Mobile.Core;
using Kanban.Mobile.Markdown;
using Kanban.Mobile.Ui;
using Kanban.P2P.Client;
using Microsoft.Maui.Controls.Shapes;

namespace Kanban.Mobile;

/// <summary>Full-screen Markdown editor for a card: Write / Preview, a small formatting bar, fields below.</summary>
public sealed class EditCardPage : AppPage
{
    private readonly BoardSession _session;
    private readonly CardDto _card;
    private readonly Entry _title, _project, _model, _tags;
    private readonly Editor _description;
    private readonly Grid _content = new();
    private readonly Grid _mode = new() { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Auto) }, ColumnSpacing = Theme.S1 };
    private bool _preview;

    public EditCardPage(BoardSession session, CardDto card)
    {
        _session = session; _card = card;
        _title = Input(card.Title, "Title", Theme.Title, Theme.Medium);
        _description = new Editor { Text = card.Description, Placeholder = "Description (Markdown)", FontSize = Theme.Body, TextColor = Theme.P.Text, PlaceholderColor = Theme.P.Faint, BackgroundColor = Colors.Transparent, AutoSize = EditorAutoSizeOption.TextChanges, MinimumHeightRequest = 220 };
        _project = Input(card.Project, "Project");
        _model = Input(card.Model, "Model, e.g. claude/opus/max");
        _tags = Input(string.Join(" ", card.Tags), "Tags");

        var header = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) }, Padding = new Thickness(Theme.S1, Theme.S2, Theme.S4, Theme.S2) };
        header.Add(Kit.IconButton(Icons.Close, () => Navigation.PopModalAsync(), description: "Close"));
        header.Add(_mode.Also(m => m.VerticalOptions = LayoutOptions.Center), 1);
        header.Add(Kit.Button("Save", SaveAsync, height: 40).Also(b => b.VerticalOptions = LayoutOptions.Center), 2);

        var toolbar = new HorizontalStackLayout { Spacing = 0, Padding = new Thickness(Theme.S2, 0) };
        foreach (var (label, before, after) in new[] { ("B", "**", "**"), ("I", "_", "_"), ("H", "\n## ", ""), ("•", "\n- ", ""), ("☐", "\n- [ ] ", ""), ("</>", "`", "`"), ("```", "\n```\n", "\n```\n"), ("Link", "[", "](https://)") })
        {
            var key = new Border { StrokeThickness = 0, BackgroundColor = Colors.Transparent, WidthRequest = label.Length > 2 ? 56 : 44, HeightRequest = 44, Content = Kit.Text(label, Theme.Meta + 1, Theme.P.Muted, label == "B" ? Theme.Medium : Theme.Regular).Also(l => { l.HorizontalTextAlignment = TextAlignment.Center; l.VerticalTextAlignment = TextAlignment.Center; l.FontAttributes = label == "I" ? FontAttributes.Italic : FontAttributes.None; }) };
            Kit.OnTap(key, () => { Wrap(before, after); return Task.CompletedTask; });
            toolbar.Children.Add(key);
        }

        var layout = new Grid { RowDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) } };
        layout.Add(header, 0, 0);
        layout.Add(_content, 0, 1);
        layout.Add(new VerticalStackLayout { BackgroundColor = Theme.P.Surface, Children = { Kit.Divider(), new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = toolbar } } }.Also(t => t.SetBinding(IsVisibleProperty, new Binding(nameof(IsEnabled), source: _description))), 0, 2);
        Body = layout;
        Render();
    }

    private static Entry Input(string text, string placeholder, double size = Theme.Body, string font = Theme.Regular) => new()
    {
        Text = text, Placeholder = placeholder, FontSize = size, FontFamily = font, TextColor = Theme.P.Text, PlaceholderColor = Theme.P.Faint, BackgroundColor = Colors.Transparent,
    };

    private void Wrap(string before, string after)
    {
        string text = _description.Text ?? "";
        int start = Math.Clamp(_description.CursorPosition, 0, text.Length);
        int length = Math.Clamp(_description.SelectionLength, 0, text.Length - start);
        string selected = text.Substring(start, length);
        _description.Text = text[..start] + before + selected + after + text[(start + length)..];
        _description.Focus();
        _description.CursorPosition = start + before.Length + selected.Length;
        _description.SelectionLength = 0;
    }

    private void Render()
    {
        _mode.Children.Clear();
        AddMode("Write", false, 0);
        AddMode("Preview", true, 1);
        _content.Children.Clear();
        var stack = new VerticalStackLayout { Spacing = Theme.S3, Padding = new Thickness(Theme.S4, Theme.S2, Theme.S4, Theme.S8) };
        if (_preview)
        {
            stack.Children.Add(Kit.Text(_title.Text ?? "", Theme.Title, font: Theme.Medium));
            stack.Children.Add(Box(MarkdownRenderer.Render(string.IsNullOrWhiteSpace(_description.Text) ? "_No description._" : _description.Text, Theme.Markdown())));
        }
        else
        {
            stack.Children.Add(Box(_title));
            stack.Children.Add(Box(_description));
            stack.Children.Add(Kit.Text("Details", Theme.Caption, Theme.P.Muted, Theme.Medium).Also(l => l.Margin = new Thickness(Theme.S1, Theme.S3, 0, 0)));
            stack.Children.Add(Box(new VerticalStackLayout { Children = { _project, Kit.Divider(), _model, Kit.Divider(), _tags } }));
        }
        _description.IsEnabled = !_preview;
        _content.Children.Add(new ScrollView { Content = stack });
    }

    private void AddMode(string text, bool preview, int column)
    {
        bool on = _preview == preview;
        var chip = new Border
        {
            StrokeThickness = 0, BackgroundColor = on ? Theme.P.Surface3 : Colors.Transparent, HeightRequest = 36, Padding = new Thickness(Theme.S4, 0),
            StrokeShape = new RoundRectangle { CornerRadius = 18 },
            Content = Kit.Text(text, Theme.Meta, on ? Theme.P.Text : Theme.P.Muted, on ? Theme.Medium : Theme.Regular).Also(l => l.VerticalOptions = LayoutOptions.Center),
        };
        Kit.OnTap(chip, () => { if (_preview != preview) { _preview = preview; Render(); } return Task.CompletedTask; });
        _mode.Add(chip, column);
    }

    private static Border Box(View content) => new()
    {
        StrokeThickness = 0, BackgroundColor = Theme.P.Surface, Padding = new Thickness(Theme.S3, Theme.S2), StrokeShape = new RoundRectangle { CornerRadius = 14 }, Content = content,
    };

    private async Task SaveAsync()
    {
        try
        {
            var tags = (_tags.Text ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
            await _session.UpdateCardAsync(new UpdateCardRequest(_card.Id, _title.Text?.Trim(), _description.Text ?? "", tags, _project.Text?.Trim() ?? "", _model.Text?.Trim() ?? ""));
            Kit.Haptic();
            await Navigation.PopModalAsync();
            await Toast.ShowAsync("Saved");
        }
        catch (Exception ex) { await Toast.ShowAsync("Not saved: " + ex.Message, error: true); }
    }
}
