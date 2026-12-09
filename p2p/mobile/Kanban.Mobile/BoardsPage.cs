using Kanban.Mobile.Core;
using Kanban.Mobile.Ui;
using Microsoft.Maui.Controls.Shapes;

namespace Kanban.Mobile;

/// <summary>First run and board switcher: explains pairing, scans the QR, lists boards paired on this phone.</summary>
public sealed class BoardsPage : AppPage
{
    private readonly PairingViewModel _vm;
    private readonly VerticalStackLayout _list = new() { Spacing = 0 };
    private readonly Label _error = Kit.Text("", Theme.Meta, Theme.P.Danger);

    public BoardsPage(PairingViewModel vm)
    {
        _vm = vm;
        var hero = new VerticalStackLayout
        {
            Spacing = Theme.S3, Padding = new Thickness(Theme.S6, Theme.S8 + Theme.S6, Theme.S6, Theme.S4),
            Children =
            {
                new Border
                {
                    WidthRequest = 56, HeightRequest = 56, StrokeThickness = 0, BackgroundColor = Theme.P.AccentSoft, HorizontalOptions = LayoutOptions.Start,
                    StrokeShape = new RoundRectangle { CornerRadius = 18 }, Content = Icons.Make(Icons.Board, Theme.P.AccentText, 28),
                },
                Kit.Text("AI Kanban", Theme.Display, font: Theme.Medium).Also(l => l.Margin = new Thickness(0, Theme.S3, 0, 0)),
                Kit.Text("Answer your agents, review their work and queue new tasks from your phone.", Theme.Body, Theme.P.Muted),
            },
        };
        var steps = new VerticalStackLayout { Spacing = Theme.S3, Padding = new Thickness(Theme.S4) };
        steps.Children.Add(Step("1", "In VS Code, open the board and press Mobile, or run “AI Kanban: Show Mobile Pairing QR Code”."));
        steps.Children.Add(Step("2", "Scan the code with your camera or the button below."));
        steps.Children.Add(Step("3", "The phone connects through your relay. No accounts, nothing in the cloud."));

        var scan = Kit.Button("Scan pairing code", async () => await App.CurrentApp!.ScanAsync(), icon: Icons.Qr, height: 52);
        var body = new VerticalStackLayout
        {
            Spacing = Theme.S4, Padding = new Thickness(Theme.S3, 0, Theme.S3, Theme.S8),
            Children = { _list, Surface(steps), scan.Also(s => s.Margin = new Thickness(Theme.S2, Theme.S2)), _error.Also(l => l.Margin = new Thickness(Theme.S3, 0)) },
        };
        Body = new ScrollView { Content = new VerticalStackLayout { Children = { hero, body } } };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _vm.LoadAsync();
        Render();
    }

    private void Render()
    {
        _list.Children.Clear();
        _error.Text = _vm.Error ?? "";
        if (_vm.Pairings.Count == 0) return;
        var rows = new VerticalStackLayout();
        rows.Children.Add(Kit.Text("Your boards", Theme.Caption, Theme.P.Muted, Theme.Medium).Also(l => l.Margin = new Thickness(Theme.S4, Theme.S4, Theme.S4, Theme.S1)));
        foreach (var pairing in _vm.Pairings)
        {
            var row = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = Theme.S3, Padding = new Thickness(Theme.S4, Theme.S3), MinimumHeightRequest = 64 };
            row.Add(new Border { WidthRequest = 40, HeightRequest = 40, StrokeThickness = 0, BackgroundColor = Theme.P.Surface2, StrokeShape = new RoundRectangle { CornerRadius = 12 }, Content = Kit.Text(pairing.BoardName[..1].ToUpperInvariant(), Theme.Headline, Theme.P.Text, Theme.Medium).Also(l => { l.HorizontalTextAlignment = TextAlignment.Center; l.VerticalTextAlignment = TextAlignment.Center; }) });
            row.Add(new VerticalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center, Children = { Kit.Text(pairing.BoardName, Theme.Body, font: Theme.Medium), Kit.Text($"{pairing.CircuitAddresses.Count} relay route{(pairing.CircuitAddresses.Count == 1 ? "" : "s")}", Theme.Caption, Theme.P.Faint) } }, 1);
            row.Add(Icons.Make(Icons.ChevronRight, Theme.P.Faint, 22), 2);
            Kit.OnTap(row, () => App.CurrentApp!.OpenBoardAsync(pairing));
            rows.Children.Add(row);
        }
        _list.Children.Add(Surface(rows, padding: 0));
    }

    private static View Step(string number, string text)
    {
        var row = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, ColumnSpacing = Theme.S3 };
        row.Add(new Border { WidthRequest = 26, HeightRequest = 26, StrokeThickness = 0, BackgroundColor = Theme.P.Surface2, StrokeShape = new RoundRectangle { CornerRadius = 13 }, VerticalOptions = LayoutOptions.Start, Content = Kit.Text(number, Theme.Caption, Theme.P.Muted, Theme.Medium).Also(l => { l.HorizontalTextAlignment = TextAlignment.Center; l.VerticalTextAlignment = TextAlignment.Center; }) });
        row.Add(Kit.Text(text, Theme.Meta, Theme.P.Text, lineHeight: 1.35), 1);
        return row;
    }

    private static Border Surface(View content, double padding = Theme.S2) => new()
    {
        StrokeThickness = 0, BackgroundColor = Theme.P.Surface, Padding = padding, StrokeShape = new RoundRectangle { CornerRadius = 16 }, Content = content,
    };
}
