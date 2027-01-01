namespace NanoSky.Maui;

public partial class App : Application
{
    private readonly MainPage _mainPage;

    public App(MainPage mainPage)
    {
        InitializeComponent();
        UserAppTheme = AppTheme.Dark;
        _mainPage = mainPage;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        // .NET 9/10 MAUI pattern (avoids obsolete Application.MainPage setter warning CS0618).
        var window = new Window(_mainPage)
        {
            Title = "Nano"
        };
#if WINDOWS || MACCATALYST
        window.Width = 380;
        window.Height = 74;
        window.MinimumWidth = 340;
        window.MinimumHeight = 70;
#endif
        return window;
    }
}
