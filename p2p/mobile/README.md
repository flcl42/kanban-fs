# AI Kanban for Android

## Prerequisites

- .NET 10 SDK
- Android SDK and a supported JDK
- MAUI Android workload: `dotnet workload install maui-android`
- Android dependency setup: `dotnet build -t:InstallAndroidDependencies -f net10.0-android`

The dependency target can install Android SDK components. Review and run it on a machine where you want those tools installed.

## Build and deploy

From this directory, build and launch on a connected Android device or emulator with:

```sh
dotnet build -t:Run -f net10.0-android
```

The Android app project is in `Kanban.Mobile.slnx`. `Kanban.P2P.slnx` intentionally excludes the MAUI project so desktop builds do not need the Android workload.

## Pairing

In VS Code, run **AI Kanban: Show Mobile Pairing QR Code** and scan the code using the Android camera, or open **Scan pairing QR** inside the app. Android dispatches `aikanban://pair` links to AI Kanban; the app saves the runner details in Preferences and the pairing private key in Android SecureStorage, then connects and loads the board. A saved board can be reconnected or forgotten from the Boards screen. The runner's private key authorizes this phone, so deleting and recreating the runner pairing key requires scanning the new code.
