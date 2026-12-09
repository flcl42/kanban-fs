using Microsoft.Maui.Controls.Shapes;

namespace Kanban.Mobile.Ui;

/// <summary>Small view factories so pages read like layouts, not property soup.</summary>
public static class Kit
{
    public static Label Text(string text, double size = Theme.Body, Color? color = null, string font = Theme.Regular,
        int lines = 0, bool bold = false, double lineHeight = 1.25)
    {
        var label = new Label
        {
            Text = text, FontSize = size, TextColor = color ?? Theme.P.Text, FontFamily = font,
            LineHeight = lineHeight, FontAttributes = bold ? FontAttributes.Bold : FontAttributes.None,
        };
        if (lines > 0) { label.MaxLines = lines; label.LineBreakMode = LineBreakMode.TailTruncation; }
        return label;
    }

    /// <summary>Status pill: colored dot + label (never color alone).</summary>
    public static Border Pill(string text, Color color, bool strong = false, double size = Theme.Caption)
    {
        var row = new HorizontalStackLayout
        {
            Spacing = 6, VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Ellipse { Fill = new SolidColorBrush(color), WidthRequest = 7, HeightRequest = 7, VerticalOptions = LayoutOptions.Center },
                Text(text, size, strong ? Theme.P.Text : Theme.P.Muted, Theme.Medium),
            },
        };
        return new Border
        {
            StrokeThickness = 0, BackgroundColor = Theme.Soft(color), Padding = new Thickness(9, 4, 11, 4),
            StrokeShape = new RoundRectangle { CornerRadius = 999 }, Content = row,
            HorizontalOptions = LayoutOptions.Start, VerticalOptions = LayoutOptions.Center,
        };
    }

    public static Border Chip(string text, bool selected, Action onTap, string? count = null, Color? dot = null)
    {
        var row = new HorizontalStackLayout { Spacing = 6, VerticalOptions = LayoutOptions.Center };
        if (dot is not null) row.Children.Add(new Ellipse { Fill = new SolidColorBrush(dot), WidthRequest = 8, HeightRequest = 8, VerticalOptions = LayoutOptions.Center });
        row.Children.Add(Text(text, Theme.Meta, selected ? Theme.P.OnAccent : Theme.P.Text, Theme.Medium));
        if (count is not null) row.Children.Add(Text(count, Theme.Meta, selected ? Theme.P.OnAccent.WithAlpha(0.75f) : Theme.P.Muted));
        var chip = new Border
        {
            StrokeThickness = selected ? 0 : 1, Stroke = Theme.P.Line, BackgroundColor = selected ? Theme.P.Text : Theme.P.Surface,
            Padding = new Thickness(14, 0), HeightRequest = 36, StrokeShape = new RoundRectangle { CornerRadius = 18 }, Content = row,
        };
        OnTap(chip, () => { onTap(); return Task.CompletedTask; });
        return chip;
    }

    public static View Avatar(string agentKind, double size = 28)
    {
        var (shortName, color) = Theme.AgentBadge(agentKind);
        return new Border
        {
            WidthRequest = size, HeightRequest = size, StrokeThickness = 0, BackgroundColor = Theme.Soft(color),
            StrokeShape = new RoundRectangle { CornerRadius = size * 0.32 }, VerticalOptions = LayoutOptions.Start,
            Content = new Label
            {
                Text = shortName, FontSize = size * 0.4, FontFamily = Theme.Medium, TextColor = color,
                HorizontalTextAlignment = TextAlignment.Center, VerticalTextAlignment = TextAlignment.Center,
            },
        };
    }

    /// <summary>48dp touch target around a 24dp icon.</summary>
    public static Border IconButton(string icon, Func<Task> onTap, Color? color = null, double iconSize = 24, Color? background = null, string? description = null)
    {
        var button = new Border
        {
            WidthRequest = 48, HeightRequest = 48, StrokeThickness = 0, BackgroundColor = background ?? Colors.Transparent,
            StrokeShape = new RoundRectangle { CornerRadius = 24 }, Content = Icons.Make(icon, color ?? Theme.P.Text, iconSize),
        };
        if (description is not null) SemanticProperties.SetDescription(button, description);
        OnTap(button, onTap);
        return button;
    }

    public static Border Button(string text, Func<Task> onTap, bool primary = true, string? icon = null, Color? tint = null, double height = 48)
    {
        var fg = primary ? Theme.P.OnAccent : tint ?? Theme.P.Text;
        var row = new HorizontalStackLayout { Spacing = 8, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center };
        if (icon is not null) row.Children.Add(Icons.Make(icon, fg, 20));
        row.Children.Add(Text(text, Theme.Meta + 1, fg, Theme.Medium));
        var button = new Border
        {
            HeightRequest = height, Padding = new Thickness(20, 0), StrokeThickness = primary ? 0 : 1, Stroke = Theme.P.Line,
            BackgroundColor = primary ? tint ?? Theme.P.Accent : Theme.P.Surface,
            StrokeShape = new RoundRectangle { CornerRadius = height / 2 }, Content = row,
        };
        OnTap(button, onTap);
        return button;
    }

    public static BoxView Divider(double inset = 0) => new() { HeightRequest = 1, Color = Theme.P.Line, Margin = new Thickness(inset, 0, 0, 0) };

    /// <summary>Tap with press feedback; ignores taps while the previous one is still running.</summary>
    public static void OnTap(View view, Func<Task> action)
    {
        bool running = false;
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) =>
        {
            if (running) return;
            running = true;
            try
            {
                _ = view.FadeToAsync(0.55, 60).ContinueWith(_ => MainThread.BeginInvokeOnMainThread(() => view.FadeToAsync(1, 140)));
                await action();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { await Toast.ShowAsync(ex.Message, error: true); }
            finally { running = false; }
        };
        view.GestureRecognizers.Add(tap);
    }

    public static void Haptic(bool strong = false)
    {
        try { HapticFeedback.Default.Perform(strong ? HapticFeedbackType.LongPress : HapticFeedbackType.Click); } catch { }
    }
}
