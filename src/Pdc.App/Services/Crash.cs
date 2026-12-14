using System.Diagnostics;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Pdc.App.Services;

/// <summary>
/// What PDC does when something goes wrong that nothing else caught. Errors on the UI thread show a
/// "Something went wrong" box (copy details, restart, keep going) instead of PDC vanishing. Errors
/// it can't survive are written to last-crash.txt and shown the next time PDC starts.
/// </summary>
public static class Crash
{
    private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PDC", "logs");
    private static string LastCrashFile => Path.Combine(Dir, "last-crash.txt");
    private static bool _showing;

    public static void Install(Application app)
    {
        app.UnhandledException += (_, e) =>
        {
            // Keep PDC running and say what happened.
            e.Handled = true;
            var details = Describe(e.Exception, e.Message);
            Log.Write("unhandled UI error: " + details);
            _ = ShowAsync("Something went wrong",
                "PDC hit an error it didn't expect. You can usually keep going; if things look wrong, restart PDC.", details);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            // PDC can't continue: leave a note to show at the next start.
            var details = Describe(e.ExceptionObject as Exception, null);
            Log.Write("fatal error: " + details);
            try { Directory.CreateDirectory(Dir); File.WriteAllText(LastCrashFile, details); } catch { }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Write("unobserved task error: " + e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>If PDC crashed last time, say so once, with the details.</summary>
    public static async Task ShowLastCrashAsync()
    {
        string details;
        try
        {
            if (!File.Exists(LastCrashFile)) return;
            details = await File.ReadAllTextAsync(LastCrashFile);
            File.Move(LastCrashFile, Path.Combine(Dir, "last-crash.seen.txt"), overwrite: true);
        }
        catch { return; }
        await ShowAsync("PDC closed unexpectedly last time",
            "Here's what went wrong, in case it's worth reporting. Nothing needs doing now.", details, offerRestart: false);
    }

    private static string Describe(Exception? ex, string? message)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";
        return $"PDC {version} · {DateTime.Now:yyyy-MM-dd HH:mm:ss} · Windows {Environment.OSVersion.Version}{Environment.NewLine}" +
               (ex?.ToString() ?? message ?? "No details.");
    }

    private static async Task ShowAsync(string title, string intro, string details, bool offerRestart = true)
    {
        // One box at a time: a second error while one is showing is only logged.
        if (_showing || App.MainWindow?.Content is not FrameworkElement { XamlRoot: { } root }) return;
        _showing = true;
        try
        {
            var panel = new StackPanel { Spacing = 10, MaxWidth = 560 };
            panel.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap });
            var box = new TextBox
            {
                Text = details, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"), FontSize = 12,
                Height = 220,
            };
            ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
            panel.Children.Add(box);
            var copied = new TextBlock { Opacity = 0.7, FontSize = 12 };
            panel.Children.Add(copied);
            var dlg = new ContentDialog
            {
                XamlRoot = root, Title = title, Content = panel, RequestedTheme = ElementTheme.Dark,
                PrimaryButtonText = "Copy details",
                SecondaryButtonText = offerRestart ? "Restart PDC" : null,
                CloseButtonText = offerRestart ? "Keep going" : "Close",
                DefaultButton = ContentDialogButton.Close,
            };
            dlg.PrimaryButtonClick += (_, a) =>
            {
                // Copy without closing, so the box stays until the user is done with it.
                a.Cancel = true;
                var data = new DataPackage();
                data.SetText(details);
                Clipboard.SetContent(data);
                copied.Text = "Copied to the clipboard.";
            };
            if (await dlg.ShowAsync() == ContentDialogResult.Secondary) Restart();
        }
        catch (Exception ex) { Log.Write("couldn't show the error box: " + ex.Message); }
        finally { _showing = false; }
    }

    private static void Restart()
    {
        try
        {
            if (Environment.ProcessPath is { } exe) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Write("restart failed: " + ex.Message); return; }
        Application.Current.Exit();
    }
}
