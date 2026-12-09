using Kanban.Mobile.Markdown;
using Kanban.Mobile.Ui;

namespace Kanban.Mobile;

/// <summary>Full-screen reading mode for a long Markdown text (task, report, comments).</summary>
public sealed class ReaderPage : AppPage
{
    public ReaderPage(string kicker, string title, string markdown)
    {
        var header = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, Padding = new Thickness(Theme.S1, Theme.S1, Theme.S4, Theme.S1) };
        header.Add(Kit.IconButton(Icons.Back, () => Navigation.PopAsync(), description: "Back"));
        header.Add(new VerticalStackLayout
        {
            Spacing = 0, VerticalOptions = LayoutOptions.Center,
            Children = { Kit.Text(kicker, Theme.Caption, Theme.P.Muted, Theme.Medium), Kit.Text(title, Theme.Headline, font: Theme.Medium, lines: 1) },
        }, 1);
        var body = new VerticalStackLayout
        {
            Padding = new Thickness(Theme.S5, Theme.S3, Theme.S5, Theme.S8),
            Children = { MarkdownRenderer.Render(markdown, Theme.Markdown(), openLink: Links.OpenAsync) },
        };
        var layout = new Grid { RowDefinitions = { new(GridLength.Auto), new(GridLength.Star) } };
        layout.Add(new VerticalStackLayout { Children = { header, Kit.Divider() } }, 0, 0);
        layout.Add(new ScrollView { Content = body }, 0, 1);
        Body = layout;
    }
}

public static class Links
{
    public static async Task OpenAsync(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto") await Launcher.OpenAsync(uri);
        else await Toast.ShowAsync("That link points to a file on the computer.");
    }
}
