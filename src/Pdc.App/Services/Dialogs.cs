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
        };
        var scroll = new ScrollViewer
        {
            Content = tb, MaxHeight = 480, MinWidth = 640,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var dlg = Create(root, title, scroll, "Close", null);
        dlg.Resources["ContentDialogMaxWidth"] = 960.0;
        await dlg.ShowAsync();
    }
}
