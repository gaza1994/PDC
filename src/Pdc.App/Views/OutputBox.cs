using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Pdc.App.Views.Kit;

namespace Pdc.App.Views;

/// <summary>What a command prints, while it runs and after. It follows the end unless you scroll up.</summary>
internal sealed class OutputBox
{
    private readonly TextBlock _title = Ui.Label("", 12);
    private readonly TextBlock _text = new() { FontFamily = (FontFamily)Application.Current.Resources["PdcMonoFont"], FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Padding = new Thickness(0, 0, 18, 0) };
    private readonly ScrollViewer _scroll;
    private bool _follow = true;
    private string _said = "";

    public StackPanel View { get; } = new() { Spacing = 5 };

    public OutputBox()
    {
        _scroll = new ScrollViewer { Content = _text, MaxHeight = 260 };
        _scroll.ViewChanged += (_, e) => { if (!e.IsIntermediate) _follow = _scroll.VerticalOffset >= _scroll.ScrollableHeight - 30; };
        _text.SizeChanged += (_, _) => _scroll.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (_follow) _scroll.ChangeView(null, _scroll.ScrollableHeight, null, true); });
        var head = new Grid();
        _title.VerticalAlignment = VerticalAlignment.Bottom;
        head.Children.Add(_title);
        var copy = Copying.Button(() => _said, "Copies what it printed");
        copy.HorizontalAlignment = HorizontalAlignment.Right;
        head.Children.Add(copy);
        View.Children.Add(head);
        View.Children.Add(new Border
        {
            Background = Ui.Brush("PdcCodeBrush"), BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10, 0, 10), Child = _scroll,
        });
    }

    public void Set(string text, bool running)
    {
        _title.Text = running ? "What it's printing" : "What it printed";
        text = _said = text.TrimEnd();
        if (text.Length == 0) text = running ? "Nothing yet…" : "Nothing";
        if (_text.Text != text) _text.Text = text;
        _text.Foreground = Ui.Brush(running ? "PdcTextBrush" : "PdcTextSecondaryBrush");
    }
}
