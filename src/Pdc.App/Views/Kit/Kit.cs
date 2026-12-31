using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Pdc.App.Services;

namespace Pdc.App.Views.Kit;

/// <summary>Small building blocks shared by the generic sections and pages.</summary>
public static class Ui
{
    /// <summary>What a multi-line box holds, with normal line breaks (WinUI hands back bare \r). Set AcceptsReturn before Text, or only the first line is kept.</summary>
    public static string Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    public static AppState State => AppState.Current;
    public static Style Style(string key) => (Style)Application.Current.Resources[key];
    public static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    public static TextBlock Caps(string text) => new() { Text = text, Style = Style("PdcCaps"), Margin = new Thickness(0, 6, 0, 0) };
    public static TextBlock Label(string text, double size = 13) => new() { Text = text, Style = Style("PdcLabel"), FontSize = size, TextWrapping = TextWrapping.Wrap };
    public static TextBlock Mono(string text) => new() { Text = text, Style = Style("PdcMono"), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    public static TextBlock Strong(string text, double size = 14) => new() { Text = text, FontSize = size, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };

    public static Button Button(string text, Func<Task> act, bool primary = false, bool danger = false, string? tip = null)
    {
        var b = new Button { Content = text, Style = Style(primary ? "PdcPrimaryButton" : "PdcButton"), Padding = new Thickness(10, 4, 10, 4) };
        if (danger) b.Foreground = Brush("PdcDangerBrush");
        if (tip is not null) ToolTipService.SetToolTip(b, tip);
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try { await act(); }
            catch (Exception ex) { State.Error(text, ex.Message); }
            finally { b.IsEnabled = true; }
        };
        return b;
    }

    public static void Highlight(Button chip, bool on)
    {
        // Colour alone says nothing to a screen reader.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(chip, on ? "Selected" : "");
        if (chip.Style == Application.Current.Resources["PdcTab"])
        {
            // Page tabs: bright text over a 2px accent underline.
            chip.Background = Brush("PdcClearBrush");
            chip.BorderBrush = on ? Brush("PdcAccentBrush") : Brush("PdcClearBrush");
            chip.Foreground = on ? Brush("PdcTextBrush") : Brush("PdcTextSecondaryBrush");
            return;
        }
        chip.Background = on ? Brush("PdcAccentSubtleBrush") : Brush("PdcClearBrush");
        chip.Foreground = on ? Brush("PdcAccentTextBrush") : Brush("PdcTextBrush");
    }

    /// <summary>A card-like row: icon, title, subtitle and action buttons.</summary>
    public static Border Row(string? glyph, string title, string? sub, IEnumerable<FrameworkElement> actions, string? note = null, bool muted = false, string glyphBrush = "PdcAccentBrush")
    {
        var grid = new Grid { ColumnSpacing = 12, Opacity = muted ? 0.6 : 1 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (glyph is not null)
            grid.Children.Add(new Border
            {
                Width = 32, Height = 32, CornerRadius = new CornerRadius(7), Background = Brush("PdcSurfaceHoverBrush"), VerticalAlignment = VerticalAlignment.Center,
                Child = new FontIcon { Glyph = glyph, FontSize = 14, Foreground = Brush(glyphBrush) },
            });
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Strong(title));
        if (!string.IsNullOrEmpty(sub)) text.Children.Add(new TextBlock { Text = sub, Style = Style("PdcMono"), FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        if (!string.IsNullOrEmpty(note)) text.Children.Add(Label(note, 12));
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var acts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var a in actions) acts.Children.Add(a);
        Grid.SetColumn(acts, 2);
        grid.Children.Add(acts);
        return new Border { Background = Brush("PdcBgBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 12, 9), Child = grid };
    }

    public static Border Banner(string text, bool warning = true) => new()
    {
        Background = Brush("PdcAccentSubtleBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 12, 9),
        Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brush(warning ? "PdcAccentTextBrush" : "PdcTextBrush") },
    };

    public static ProgressRing Ring() => new() { IsActive = true, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(4) };

    /// <summary>Runs an API call that may start a task; tracks it in Activity. Returns true when it succeeded.</summary>
    public static Task<bool> Run(string title, Func<Pdc.Core.Api.PveClient, Task<string>> start) => State.RunTaskAsync(title, start);

    /// <summary>Runs a quick API call with a toast on success or failure.</summary>
    public static async Task<bool> Do(string title, string done, Func<Pdc.Core.Api.PveClient, Task> act)
    {
        if (State.Client is not { } c) return false;
        try { await act(c); State.Info(title, done); return true; }
        catch (Exception ex) { State.Error(title, ex.Message); return false; }
    }

    public static string Get(this IReadOnlyDictionary<string, string> d, string key, string fallback = "") =>
        d.TryGetValue(key, out var v) && v.Length > 0 ? v : fallback;

    public static bool On(this IReadOnlyDictionary<string, string> d, string key, bool fallback = false) =>
        d.TryGetValue(key, out var v) && v.Length > 0 ? v is "1" or "true" or "yes" or "on" : fallback;

    public static string Time(string? unix) =>
        long.TryParse(unix, out var t) && t > 0 ? DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime.ToString("dd MMM yyyy HH:mm") : "";
}

/// <summary>A row of chips that switches between lazily built views.</summary>
public sealed class Tabs
{
    private readonly StackPanel _root = new() { Spacing = 14 };
    private readonly WrapPanel _chips = new() { Spacing = 0 };
    private readonly ContentControl _host = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly List<(string Key, Button Chip, Func<FrameworkElement> Make)> _tabs = [];

    public Tabs()
    {
        // Underlined tabs on a hairline, like the guest and host pages.
        _root.Children.Add(new Border { Child = _chips, BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Ui.Brush("PdcBorderBrush") });
        _root.Children.Add(_host);
    }

    public string? Current { get; private set; }
    public FrameworkElement View => _root;

    public Tabs Add(string key, string label, Func<FrameworkElement> make)
    {
        var chip = new Button { Content = label, Tag = key, Style = Ui.Style("PdcTab") };
        chip.Click += (_, _) => Show(key);
        _chips.Children.Add(chip);
        _tabs.Add((key, chip, make));
        return this;
    }

    public void Show(string key)
    {
        if (_tabs.FirstOrDefault(t => t.Key == key) is not { Make: not null } tab) return;
        Current = key;
        foreach (var t in _tabs) Ui.Highlight(t.Chip, t.Key == key);
        try { _host.Content = tab.Make(); }
        catch (Exception ex) { _host.Content = Ui.Label(ex.Message); }
    }
}

/// <summary>Lays children out left to right and wraps onto new rows when they don't fit.</summary>
public sealed class WrapPanel : Panel
{
    public double Spacing { get; set; } = 6;

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size available)
    {
        double x = 0, y = 0, row = 0, width = 0;
        foreach (var c in Children)
        {
            c.Measure(new Windows.Foundation.Size(available.Width, double.PositiveInfinity));
            var d = c.DesiredSize;
            if (x > 0 && x + d.Width > available.Width) { y += row + Spacing; x = 0; row = 0; }
            x += d.Width + Spacing;
            row = Math.Max(row, d.Height);
            width = Math.Max(width, x - Spacing);
        }
        return new Windows.Foundation.Size(double.IsInfinity(available.Width) ? width : Math.Min(width, available.Width), y + row);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size final)
    {
        double x = 0, y = 0, row = 0;
        foreach (var c in Children)
        {
            var d = c.DesiredSize;
            if (x > 0 && x + d.Width > final.Width) { y += row + Spacing; x = 0; row = 0; }
            c.Arrange(new Windows.Foundation.Rect(x, y, d.Width, d.Height));
            x += d.Width + Spacing;
            row = Math.Max(row, d.Height);
        }
        return final;
    }
}
