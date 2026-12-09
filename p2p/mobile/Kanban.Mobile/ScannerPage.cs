using Kanban.Mobile.Ui;
using Microsoft.Maui.Controls.Shapes;
using ZXing.Net.Maui;
using ZXing.Net.Maui.Controls;

namespace Kanban.Mobile;

public sealed class ScannerPage : AppPage
{
    private readonly Action<string> _onScan;
    private readonly CameraBarcodeReaderView _reader;
    private bool _handled;

    public ScannerPage(Action<string> onScan)
    {
        _onScan = onScan;
        BackgroundColor = Colors.Black;
        _reader = new CameraBarcodeReaderView { IsDetecting = true, Options = new BarcodeReaderOptions { Formats = BarcodeFormat.QrCode, AutoRotate = true, Multiple = false } };
        _reader.BarcodesDetected += (_, e) =>
        {
            var value = e.Results.FirstOrDefault()?.Value;
            if (_handled || string.IsNullOrWhiteSpace(value) || !value.StartsWith("aikanban://", StringComparison.OrdinalIgnoreCase)) return;
            _handled = true;
            MainThread.BeginInvokeOnMainThread(async () => { _reader.IsDetecting = false; Kit.Haptic(true); await Navigation.PopAsync(); _onScan(value); });
        };
        var frame = new Border { WidthRequest = 240, HeightRequest = 240, Stroke = Colors.White, StrokeThickness = 3, BackgroundColor = Colors.Transparent, StrokeShape = new RoundRectangle { CornerRadius = 28 }, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center };
        var caption = new VerticalStackLayout
        {
            Spacing = Theme.S1, VerticalOptions = LayoutOptions.End, Padding = new Thickness(Theme.S6, Theme.S6, Theme.S6, Theme.S8 + Theme.S6),
            Children =
            {
                Kit.Text("Scan the pairing code", Theme.Title, Colors.White, Theme.Medium).Also(l => l.HorizontalTextAlignment = TextAlignment.Center),
                Kit.Text("VS Code shows it under Mobile on the board.", Theme.Meta, Colors.White.WithAlpha(0.75f)).Also(l => l.HorizontalTextAlignment = TextAlignment.Center),
            },
        };
        var close = Kit.IconButton(Icons.Close, () => Navigation.PopAsync(), Colors.White, background: Colors.Black.WithAlpha(0.35f), description: "Close")
            .Also(b => { b.HorizontalOptions = LayoutOptions.Start; b.VerticalOptions = LayoutOptions.Start; b.Margin = Theme.S3; });
        Body = new Grid { Children = { _reader, frame, caption, close } };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        var status = await Permissions.CheckStatusAsync<Permissions.Camera>();
        if (status != PermissionStatus.Granted) status = await Permissions.RequestAsync<Permissions.Camera>();
        if (status != PermissionStatus.Granted)
        {
            await Toast.ShowAsync("Camera access is needed to scan. You can also open the pairing link directly.", error: true);
            await Task.Delay(1500);
            await Navigation.PopAsync();
        }
    }
}
