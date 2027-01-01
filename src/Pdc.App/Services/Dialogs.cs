using Pdc.App.Views.Kit;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Pdc.App.Services;

public static class Dialogs
{
    public static ContentDialog Create(XamlRoot root, string title, object content, string primary, string? close = "Cancel") => new()
    {
        XamlRoot = root,
        Title = title,
        Content = content,
        PrimaryButtonText = primary,
        CloseButtonText = close,
        DefaultButton = ContentDialogButton.Primary,
        RequestedTheme = ElementTheme.Dark,
    };

    /// <summary>
    /// Runs a slow check behind a "Checking…" box with a spinner and Cancel, so a wait of several
    /// seconds doesn't look like PDC has frozen. Quick checks (under 300 ms) never show the box.
    /// Returns (false, default) if the user cancelled; the check's own exceptions reach the caller.
    /// </summary>
    public static async Task<(bool Ok, T? Value)> WhileCheckingAsync<T>(XamlRoot root, string title, string message, Func<CancellationToken, Task<T>> work)
    {
        using var cts = new CancellationTokenSource();
        var workTask = work(cts.Token);
        if (await Task.WhenAny(workTask, Task.Delay(300)) == workTask) return (true, await workTask);

        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(0, 4, 0, 4) };
        panel.Children.Add(new ProgressRing { IsActive = true, Width = 24, Height = 24 });
        panel.Children.Add(new TextBlock { Text = message, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
        var dlg = new ContentDialog
        {
            XamlRoot = root, Title = title, Content = panel, CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.None, RequestedTheme = ElementTheme.Dark,
        };
        if (await BesideAsync(dlg, workTask) is not null)
        {
            // Cancelled: stop the check and quietly let it wind down.
            cts.Cancel();
            _ = workTask.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            return (false, default);
        }
        return (true, await workTask);
    }

    /// <summary>
    /// Shows a box while a job runs. Returns the button that closed it, or null once the job is done. Only one
    /// box can be open at a time: if another one is, this waits for the job without its box.
    /// </summary>
    public static async Task<ContentDialogResult?> BesideAsync(ContentDialog dlg, Task job)
    {
        try
        {
            var shown = dlg.ShowAsync().AsTask();
            if (await Task.WhenAny(job, shown) != job) return await shown;
            dlg.Hide();
            await shown;
        }
        catch (Exception ex)
        {
            Log.Write($"The box \"{dlg.Title}\" couldn't open: {ex.Message}");
            await Task.WhenAny(job);
        }
        return null;
    }

    /// <summary>
    /// Shows a spinner box until a long job finishes, so it's clear something is happening.
    /// "Hide" only closes the box: the job carries on and its result still comes back.
    /// </summary>
    public static async Task<T> WhileWorkingAsync<T>(XamlRoot root, string title, string message, Task<T> work)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(0, 4, 0, 4) };
        panel.Children.Add(new ProgressRing { IsActive = true, Width = 24, Height = 24 });
        panel.Children.Add(new TextBlock { Text = message, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
        var dlg = new ContentDialog
        {
            XamlRoot = root, Title = title, Content = panel, CloseButtonText = "Hide",
            DefaultButton = ContentDialogButton.None, RequestedTheme = ElementTheme.Dark,
        };
        await BesideAsync(dlg, work);
        return await work;
    }

    /// <inheritdoc cref="WhileWorkingAsync{T}(XamlRoot, string, string, Task{T})"/>
    public static Task WhileWorkingAsync(XamlRoot root, string title, string message, Task work) =>
        WhileWorkingAsync(root, title, message, AsBool(work));

    private static async Task<bool> AsBool(Task t) { await t; return true; }

    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string message, string primary, bool destructive = false)
    {
        var dlg = Create(root, title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }, primary);
        if (destructive) dlg.DefaultButton = ContentDialogButton.Close;
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    public static async Task<string?> PromptAsync(XamlRoot root, string title, string message, string placeholder = "", string initial = "")
    {
        var box = new TextBox { PlaceholderText = placeholder, Text = initial };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        var dlg = Create(root, title, panel, "OK");
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { dlg.Hide(); box.Tag = "ok"; } };
        var result = await dlg.ShowAsync();
        return result == ContentDialogResult.Primary || (string?)box.Tag == "ok" ? box.Text.Trim() : null;
    }

    public static async Task ShowTextAsync(XamlRoot root, string title, string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontFamily = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["PdcMonoFont"],
            FontSize = 12,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.NoWrap,
            // WinUI's scrollbars sit on top of the content: leave room so they don't cover the last line.
            Padding = new Thickness(0, 0, 18, 18),
        };
        var scroll = new ScrollViewer
        {
            Content = tb, MaxHeight = 480, MinWidth = 640,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var dlg = Create(root, title, scroll, "Close", null);
        dlg.SecondaryButtonText = "Copy";
        var copy = Copying.Press(() => text, said => dlg.SecondaryButtonText = said);
        dlg.SecondaryButtonClick += (_, a) => { a.Cancel = true; copy(); }; // stays open
        dlg.Resources["ContentDialogMaxWidth"] = 960.0;
        await dlg.ShowAsync();
    }
}
