using Microsoft.UI.Xaml;

namespace Pdc.App;

public partial class App : Application
{
    public static MainWindow? MainWindow { get; private set; }

    public App()
    {
        InitializeComponent();
        Services.Crash.Install(this);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        MainWindow = new MainWindow();
        MainWindow.Activate();
        if (MainWindow.Content is FrameworkElement root)
        {
            var started = false;
            root.Loaded += async (_, _) =>
            {
                if (started) return;
                started = true;
                await Services.Crash.ShowLastCrashAsync();
                await Services.Updates.CheckInBackgroundAsync();
            };
        }
    }
}
