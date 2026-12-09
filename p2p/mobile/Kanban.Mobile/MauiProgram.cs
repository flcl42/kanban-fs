using Kanban.Mobile.Core;
using ZXing.Net.Maui.Controls;

namespace Kanban.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>().UseBarcodeReader();
#if ANDROID
        // Inputs sit in our own rounded fields: drop Android's underline and default padding.
        Microsoft.Maui.Handlers.EntryHandler.Mapper.AppendToMapping("Plain", (handler, _) =>
        {
            handler.PlatformView.BackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(Android.Graphics.Color.Transparent);
            handler.PlatformView.SetPadding(0, handler.PlatformView.PaddingTop, 0, handler.PlatformView.PaddingBottom);
        });
        Microsoft.Maui.Handlers.EditorHandler.Mapper.AppendToMapping("Plain", (handler, _) =>
        {
            handler.PlatformView.BackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(Android.Graphics.Color.Transparent);
            handler.PlatformView.SetPadding(0, handler.PlatformView.PaddingTop, 0, handler.PlatformView.PaddingBottom);
        });
#endif
        builder.Services.AddSingleton<IPairingStore, MobilePairingStore>();
        builder.Services.AddSingleton<IKanbanBoardClientFactory, LibP2PClientFactory>();
        builder.Services.AddSingleton(sp => new BoardSession(sp.GetRequiredService<IKanbanBoardClientFactory>()) { Cache = new BoardCache(FileSystem.AppDataDirectory) });
        builder.Services.AddSingleton<PairingViewModel>();
        return builder.Build();
    }
}
