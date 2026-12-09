using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Kanban.Mobile;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode |
                           ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
[IntentFilter(new[] { Intent.ActionView }, Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
    DataScheme = "aikanban", DataHost = "pair")]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        ApplySystemBars();
        DispatchPairingIntent(Intent);
    }
    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent is not null) Intent = intent;
        DispatchPairingIntent(intent);
    }
    public override void OnConfigurationChanged(Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        ApplySystemBars();
    }

    /// <summary>Dark icons on the light theme, light icons on the dark theme (the app draws its own bar colors).</summary>
    private void ApplySystemBars()
    {
        if (Window is null) return;
        bool dark = (Resources?.Configuration?.UiMode & Android.Content.Res.UiMode.NightMask) == Android.Content.Res.UiMode.NightYes;
        var controller = AndroidX.Core.View.WindowCompat.GetInsetsController(Window, Window.DecorView);
        if (controller is null) return;
        controller.AppearanceLightStatusBars = !dark;
        controller.AppearanceLightNavigationBars = !dark;
    }

    private static void DispatchPairingIntent(Intent? intent)
    {
        var uri = intent?.DataString;
        if (!string.IsNullOrWhiteSpace(uri)) MainThread.BeginInvokeOnMainThread(async () => await (App.CurrentApp?.HandlePairingUriAsync(uri) ?? Task.CompletedTask));
    }
}
