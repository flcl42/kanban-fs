using Kanban.Mobile.Core;
using Kanban.Mobile.Ui;

namespace Kanban.Mobile;

public partial class App : Application
{
    private const string LastPairingKey = "last-pairing";
    public static App? CurrentApp { get; private set; }
    private readonly IServiceProvider _services;
    private Window? _window;

    public App(IServiceProvider services)
    {
        InitializeComponent(); CurrentApp = this; _services = services;
        Theme.Apply(RequestedTheme);
        Microsoft.Maui.Controls.PlatformConfiguration.AndroidSpecific.Application.SetWindowSoftInputModeAdjust(this,
            Microsoft.Maui.Controls.PlatformConfiguration.AndroidSpecific.WindowSoftInputModeAdjust.Resize);
        RequestedThemeChanged += (_, e) => { Theme.Apply(e.RequestedTheme); MainThread.BeginInvokeOnMainThread(async () => await RebuildAsync()); };
    }

    private BoardSession Session => _services.GetRequiredService<BoardSession>();
    private PairingViewModel Pairings => _services.GetRequiredService<PairingViewModel>();

    /// <summary>The page the user is looking at (modal first).</summary>
    public static Page? TopPage
    {
        get
        {
            var root = CurrentApp?._window?.Page;
            if (root is null) return null;
            var nav = root.Navigation;
            if (nav.ModalStack.Count > 0) return nav.ModalStack[^1] is NavigationPage m ? m.CurrentPage : nav.ModalStack[^1];
            return root is NavigationPage n ? n.CurrentPage : root;
        }
    }

    public static void RememberPairing(string id) => Preferences.Set(LastPairingKey, id);

    protected override Window CreateWindow(IActivationState? activationState)
    {
        _window = new Window(new NavigationPage(new BoardsPage(Pairings)) { BarBackgroundColor = Theme.P.Background });
        _ = ResumeLastBoardAsync();
        return _window;
    }

    private async Task RebuildAsync()
    {
        if (_window is null) return;
        _window.Page = new NavigationPage(Session.Board is not null || Session.State != P2P.Client.ConnectionState.Disconnected
            ? new BoardHomePage(Session, Pairings) : new BoardsPage(Pairings));
        await Task.CompletedTask;
    }

    private async Task ResumeLastBoardAsync()
    {
        await Pairings.LoadAsync();
        string id = Preferences.Get(LastPairingKey, "");
        var last = Pairings.Pairings.FirstOrDefault(p => p.Id == id) ?? (Pairings.Pairings.Count == 1 ? Pairings.Pairings[0] : null);
        if (last is not null) await OpenBoardAsync(last);
    }

    /// <summary>Shows the board right away (skeleton while connecting) and connects in the background.</summary>
    private int _openGeneration;

    public async Task OpenBoardAsync(SavedPairing pairing)
    {
        int generation = Interlocked.Increment(ref _openGeneration);
        RememberPairing(pairing.Id);
        await MainThread.InvokeOnMainThreadAsync(() => _window!.Page = new NavigationPage(new BoardHomePage(Session, Pairings)));
        await Pairings.ConnectAsync(pairing);
        // A newer open (e.g. a pairing link arriving while the last board resumes) cancels this one: stay quiet.
        if (generation == _openGeneration && Pairings.Error is { } error) await Toast.ShowAsync(error, error: true);
    }

    public void ShowBoards() => _window!.Page = new NavigationPage(new BoardsPage(Pairings));

    public Task ScanAsync() =>
        TopPage?.Navigation.PushAsync(new ScannerPage(uri => _ = HandlePairingUriAsync(uri))) ?? Task.CompletedTask;

    public async Task HandlePairingUriAsync(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return;
        if (!Kanban.P2P.Client.PairingInfo.TryParse(uri, out var pairing, out var error))
        {
            await Toast.ShowAsync("Not a pairing code: " + error, error: true);
            return;
        }
        var saved = SavedPairing.FromPairing(pairing!);
        await _services.GetRequiredService<IPairingStore>().SaveAsync(saved);
        await Pairings.LoadAsync();
        await OpenBoardAsync(saved);
    }
}
