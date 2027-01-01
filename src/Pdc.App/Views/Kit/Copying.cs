using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Pdc.App.Views.Kit;

/// <summary>Copying text to the clipboard.</summary>
public static class Copying
{
    /// <summary>Copies, and says how it went in a word or two for the button to show.</summary>
    public static string Copy(string text)
    {
        if (text.Length == 0) return "Nothing to copy";
        try
        {
            var d = new DataPackage();
            d.SetText(Ui.Lines(text).Replace("\n", "\r\n"));
            Clipboard.SetContent(d);
            return "Copied";
        }
        catch (Exception ex) // another program can be holding the clipboard
        {
            Services.Log.Write("couldn't copy: " + ex.Message);
            return "Try again";
        }
    }

    /// <summary>A Copy button that takes the text as it is when pressed, and says so for a moment.</summary>
    public static Button Button(Func<string> text, string tip)
    {
        var b = new Button { Content = "Copy", Style = Ui.Style("PdcButton"), Padding = new Thickness(10, 4, 10, 4) };
        ToolTipService.SetToolTip(b, tip);
        var press = Press(text, said => b.Content = said);
        b.Click += (_, _) => press();
        return b;
    }

    /// <summary>What a Copy button does: copies, shows how it went, and goes back to "Copy" after a moment.</summary>
    public static Action Press(Func<string> text, Action<string> show)
    {
        var back = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        back.Tick += (_, _) => { back.Stop(); show("Copy"); };
        return () => { show(Copy(text())); back.Stop(); back.Start(); };
    }
}
