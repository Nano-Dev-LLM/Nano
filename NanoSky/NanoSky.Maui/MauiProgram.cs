using NanoSky.Abstractions;
using NanoSky.Maui.Services;
using NanoSky.Services;

namespace NanoSky.Maui;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();

        // Register platform-specific OS adapters (Windows full parity, macOS, Android, iOS)
        var platform = PlatformServiceFactory.Create();
        builder.Services.AddSingleton(platform.Displays);
        builder.Services.AddSingleton(platform.Capture);
        builder.Services.AddSingleton(platform.Input);
        builder.Services.AddSingleton(platform.Accessibility);
        builder.Services.AddSingleton(platform.Hooks);
        builder.Services.AddSingleton(platform.Mic ?? NoOpMicCapture.Instance);
        builder.Services.AddSingleton(platform.AudioPlayer ?? NoOpLiveAudioPlayer.Instance);
        builder.Services.AddSingleton(platform.Overlay ?? NoOpOverlayHost.Instance);
        builder.Services.AddSingleton(platform.Annotation ?? NoOpAnnotationHost.Instance);
        builder.Services.AddSingleton(platform.InterruptGuard ?? NoOpInterruptGuard.Instance);
        builder.Services.AddSingleton(new LlmConfigStore(platform.SecretProtector));
        builder.Services.AddSingleton<ConfigurableLlmClient>();
        builder.Services.AddSingleton<NanoSkyShellController>();
        builder.Services.AddSingleton<MainPage>();

        return builder.Build();
    }
}
