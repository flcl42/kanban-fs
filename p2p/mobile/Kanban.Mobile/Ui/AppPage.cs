using Microsoft.Maui.Controls.Shapes;

namespace Kanban.Mobile.Ui;

/// <summary>Page with its own header, a bottom sheet layer and a snackbar layer. No platform nav bar.</summary>
public abstract class AppPage : ContentPage
{
    private readonly Grid _root = new();
    private readonly Grid _sheetLayer = new() { IsVisible = false };
    private readonly Grid _toastLayer = new() { VerticalOptions = LayoutOptions.End }; // only as tall as the snackbar, so it blocks nothing else
    private Border? _sheet;
    private TaskCompletionSource? _sheetClosed;
    private View? _body;

    protected AppPage()
    {
        NavigationPage.SetHasNavigationBar(this, false);
        BackgroundColor = Theme.P.Background;
        SafeAreaEdges = SafeAreaEdges.All; // stay clear of the status bar, gesture bar and keyboard
        _root.Children.Add(_toastLayer);
        _root.Children.Add(_sheetLayer);
        Content = _root;
    }

    protected View Body
    {
        set
        {
            if (_body is not null) _root.Children.Remove(_body);
            _body = value;
            _root.Children.Insert(0, value);
        }
    }

    public bool SheetOpen => _sheetLayer.IsVisible;

    /// <summary>Shows content in a bottom sheet; completes when it is closed.</summary>
    public Task ShowSheetAsync(View content, string? title = null)
    {
        HideKeyboard();
        _sheetLayer.Children.Clear();
        var scrim = new BoxView { Color = Theme.P.Scrim, Opacity = 0 };
        var tap = new TapGestureRecognizer(); tap.Tapped += async (_, _) => await CloseSheetAsync(); scrim.GestureRecognizers.Add(tap);
        var stack = new VerticalStackLayout { Spacing = 0 };
        stack.Children.Add(new Border
        {
            WidthRequest = 36, HeightRequest = 4, StrokeThickness = 0, BackgroundColor = Theme.P.Surface3,
            StrokeShape = new RoundRectangle { CornerRadius = 2 }, HorizontalOptions = LayoutOptions.Center, Margin = new Thickness(0, 10, 0, 6),
        });
        if (title is not null) stack.Children.Add(Kit.Text(title, Theme.Headline + 2, font: Theme.Medium).Also(l => l.Margin = new Thickness(Theme.S5, Theme.S2, Theme.S5, Theme.S3)));
        stack.Children.Add(content);
        _sheet = new Border
        {
            StrokeThickness = 0, BackgroundColor = Theme.P.Surface, VerticalOptions = LayoutOptions.End, Padding = new Thickness(0, 0, 0, Theme.S4),
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(24, 24, 0, 0) },
            Content = SheetScroll(stack),
            TranslationY = 900,
        };
        _sheetLayer.Children.Add(scrim);
        _sheetLayer.Children.Add(_sheet);
        _sheetLayer.IsVisible = true;
        _sheetClosed = new TaskCompletionSource();
        _ = scrim.FadeToAsync(1, 180);
        _ = _sheet.TranslateToAsync(0, 0, 260, Easing.CubicOut);
        return _sheetClosed.Task;
    }

    /// <summary>Drops focus from any text field on the page so the keyboard goes away.</summary>
    public void HideKeyboard()
    {
        if (_body is null) return;
        foreach (var input in _body.GetVisualTreeDescendants().OfType<InputView>().Where(v => v.IsFocused).ToList())
        {
            _ = input.HideSoftInputAsync(CancellationToken.None);
            input.Unfocus();
        }
    }

    /// <summary>As tall as the content, at most 85% of the page (a ScrollView alone would always take the maximum).</summary>
    private ScrollView SheetScroll(View content)
    {
        double max = Math.Max(320, Height * 0.85);
        var scroll = new ScrollView { Content = content, HeightRequest = max };
        // Measure once attached (handlers exist then); the ScrollView stretches content to its viewport, so Height won't do.
        bool sized = false;
        scroll.SizeChanged += (_, _) =>
        {
            if (sized || scroll.Width <= 0) return;
            var desired = content.Measure(scroll.Width, double.PositiveInfinity);
            if (desired.Height <= 0) return;
            sized = true;
            scroll.HeightRequest = Math.Min(desired.Height, max);
        };
        return scroll;
    }

    public async Task CloseSheetAsync()
    {
        if (!_sheetLayer.IsVisible || _sheet is null) return;
        var sheet = _sheet; _sheet = null;
        var scrim = _sheetLayer.Children.OfType<BoxView>().FirstOrDefault();
        await Task.WhenAll(sheet.TranslateToAsync(0, sheet.Height + 40, 200, Easing.CubicIn), scrim?.FadeToAsync(0, 200) ?? Task.CompletedTask);
        _sheetLayer.IsVisible = false;
        _sheetLayer.Children.Clear();
        _sheetClosed?.TrySetResult();
    }

    protected override bool OnBackButtonPressed()
    {
        if (SheetOpen) { _ = CloseSheetAsync(); return true; }
        return base.OnBackButtonPressed();
    }

    /// <summary>Distance of the snackbar from the bottom, so it clears docked bars and the FAB.</summary>
    protected virtual double ToastOffset => Theme.S6;

    internal async Task ShowToastAsync(string text, bool error, string? actionText, Func<Task>? action)
    {
        var row = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = Theme.S3 };
        row.Add(Kit.Text(text, Theme.Meta, error ? Theme.C("#FFD2C8") : Theme.C("#F2F2F4"), lines: 3).Also(l => l.VerticalOptions = LayoutOptions.Center));
        var toast = new Border
        {
            StrokeThickness = 0, BackgroundColor = Theme.C(Theme.P.Dark ? "#34363C" : "#24262B"), Padding = new Thickness(Theme.S4, Theme.S3),
            StrokeShape = new RoundRectangle { CornerRadius = 12 }, Margin = new Thickness(Theme.S3, 0, Theme.S3, ToastOffset), Opacity = 0, TranslationY = 16,
            Content = row,
        };
        if (actionText is not null && action is not null)
        {
            var act = Kit.Text(actionText, Theme.Meta, Theme.C("#B7B9FF"), Theme.Medium).Also(l => { l.VerticalOptions = LayoutOptions.Center; l.Padding = new Thickness(8, 6); });
            Kit.OnTap(act, async () => { toast.IsVisible = false; await action(); });
            row.Add(act, 1);
        }
        _toastLayer.Children.Clear();
        _toastLayer.Children.Add(toast);
        await Task.WhenAll(toast.FadeToAsync(1, 160), toast.TranslateToAsync(0, 0, 160, Easing.CubicOut));
        await Task.Delay(actionText is null ? 2600 : 4500);
        if (_toastLayer.Children.Contains(toast)) { await toast.FadeToAsync(0, 200); _toastLayer.Children.Remove(toast); }
    }
}

public static class Toast
{
    public static Task ShowAsync(string text, bool error = false, string? actionText = null, Func<Task>? action = null)
    {
        var page = App.TopPage as AppPage;
        // Cancellations come from superseded work (a newer refresh or connect); they are not news.
        if (error && (text.Contains("was canceled", StringComparison.OrdinalIgnoreCase) || text.Contains("was cancelled", StringComparison.OrdinalIgnoreCase))) return Task.CompletedTask;
        return page is null ? Task.CompletedTask : MainThread.InvokeOnMainThreadAsync(() => page.ShowToastAsync(text, error, actionText, action));
    }
}

public static class ViewExtensions
{
    public static T Also<T>(this T view, Action<T> configure) { configure(view); return view; }
}
