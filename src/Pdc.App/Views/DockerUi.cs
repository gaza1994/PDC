using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using Pdc.Core.Launchers;

namespace Pdc.App.Views;

/// <summary>Drawing pieces shared by the Docker, container and stack pages.</summary>
internal static class DockerUi
{
    /// <summary>For timers and queued work: an error there would close PDC without a word, so it's shown and logged instead.</summary>
    public static void Safely(Action act)
    {
        try { act(); }
        catch (Exception ex)
        {
            Log.Write($"Docker page: {ex}");
            if (ex.Message != s_said) AppState.Current.Error("Docker", s_said = ex.Message); // once, not every few seconds
        }
    }
    private static string? s_said;

    // ---------------------------------------------------------------- building blocks

    public static FontFamily Mono => (FontFamily)Application.Current.Resources["PdcMonoFont"];

    /// <summary>A card with a titled header, as on the guest and home pages.</summary>
    public static Border Card(string title, UIElement body, UIElement? right = null)
    {
        var head = new Grid { Padding = new Thickness(16, 11, 16, 11), BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
        head.Children.Add(Ui.Strong(title));
        if (right is FrameworkElement r) { r.HorizontalAlignment = HorizontalAlignment.Right; r.VerticalAlignment = VerticalAlignment.Center; head.Children.Add(r); }
        var s = new StackPanel();
        s.Children.Add(head);
        s.Children.Add(new Border { Padding = new Thickness(16, 14, 16, 16), Child = body });
        return new Border { Style = Ui.Style("PdcCard"), Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Top, Child = s };
    }

    public static Grid Columns(double left, double right, UIElement a, UIElement b)
    {
        var g = new Grid { ColumnSpacing = 16 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(left, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(right, GridUnitType.Star) });
        g.Children.Add(a);
        Grid.SetColumn((FrameworkElement)b, 1);
        g.Children.Add(b);
        return g;
    }

    public static StackPanel Stacked(double spacing, params UIElement[] items)
    {
        var s = new StackPanel { Spacing = spacing };
        foreach (var i in items) s.Children.Add(i);
        return s;
    }

    public static TextBlock Text(string text, string brush = "PdcTextBrush", double size = 13, bool mono = false)
    {
        var t = new TextBlock { Text = text, FontSize = size, Foreground = Ui.Brush(brush), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (mono) t.FontFamily = Mono;
        return t;
    }

    /// <summary>A thin bar, filled to a percentage, optionally with a mark for the week's peak.</summary>
    public static Grid Bar(double percent, string brush, double? mark = null, double height = 7)
    {
        var g = new Grid { Height = height + 6 };
        g.Children.Add(new Border { Height = height, CornerRadius = new CornerRadius(height / 2), Background = Ui.Brush("PdcTrackBrush") });
        Grid Split(double p)
        {
            var s = new Grid();
            s.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(p, 0.01, 100), GridUnitType.Star) });
            s.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.01, 100 - p), GridUnitType.Star) });
            g.Children.Add(s);
            return s;
        }
        if (percent > 0) Split(percent).Children.Add(new Border { Height = height, MinWidth = height, CornerRadius = new CornerRadius(height / 2), Background = Ui.Brush(brush) });
        if (mark is { } k) Split(k).Children.Add(new Border { Width = 2, HorizontalAlignment = HorizontalAlignment.Right, Background = Ui.Brush("PdcTextBrush") });
        return g;
    }

    // ---------------------------------------------------------------- rows

    /// <summary>A table row. Widths are shares of the space; -1 fits its contents, at a steady width.</summary>
    public static Grid Row(double[] widths, bool last)
    {
        var g = new Grid { ColumnSpacing = 12, MinHeight = 44, BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1) };
        foreach (var w in widths) g.ColumnDefinitions.Add(new ColumnDefinition { Width = w < 0 ? new GridLength(166) : new GridLength(w, GridUnitType.Star) });
        return g;
    }

    public static Grid Columns3(double a, double b, double lastPixels)
    {
        var g = new Grid { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(a, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(b, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(lastPixels) });
        return g;
    }

    public static void Put(Grid g, int column, FrameworkElement e)
    {
        Grid.SetColumn(e, column);
        if (e is TextBlock) e.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(e);
    }

    public static StackPanel State(string text, string brush) => new()
    {
        Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center,
        Children = { new Ellipse { Width = 8, Height = 8, Fill = Ui.Brush(brush), VerticalAlignment = VerticalAlignment.Center }, Text(text, brush) },
    };

    public static Grid Attention(string brush, string text, string link, Func<Task> act)
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Ui.Brush(brush), VerticalAlignment = VerticalAlignment.Center });
        var t = new TextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Put(g, 1, t);
        var l = new HyperlinkButton { Content = link, Padding = new Thickness(0), FontSize = 13 };
        l.Click += async (_, _) => await act();
        Put(g, 2, l);
        return g;
    }

    /// <summary>Text that goes somewhere when clicked.</summary>
    public static HyperlinkButton Go(string text, Action act, double size = 13, bool mono = false)
    {
        var l = new HyperlinkButton { Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis }, Padding = new Thickness(0), FontSize = size, VerticalAlignment = VerticalAlignment.Center };
        if (mono) l.FontFamily = Mono;
        l.Click += (_, _) => act();
        ToolTipService.SetToolTip(l, text);
        return l;
    }

    public static void OpenLink(string url)
    {
        try { ConsoleLauncher.Start(ConsoleLauncher.Browser(url)); }
        catch (Exception ex) { AppState.Current.Error("Could not open the browser", ex.Message); }
    }

    public static StackPanel Buttons(params UIElement?[] items)
    {
        var s = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var i in items) if (i is not null) s.Children.Add(i);
        return s;
    }

    /// <summary>Names on the left, what they are on the right.</summary>
    public static Grid Facts(params (string Name, FrameworkElement Value)[] facts)
    {
        var g = new Grid { ColumnSpacing = 14, RowSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (var (name, value) in facts)
        {
            var row = g.RowDefinitions.Count;
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var n = Text(name, "PdcTextSecondaryBrush");
            n.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetRow(n, row);
            Grid.SetRow(value, row);
            Grid.SetColumn(value, 1);
            value.VerticalAlignment = VerticalAlignment.Top;
            g.Children.Add(n);
            g.Children.Add(value);
        }
        return g;
    }

    public static TextBlock Wrapped(string text, bool mono = false) =>
        new() { Text = text, FontSize = mono ? 12 : 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = mono ? Mono : FontFamily.XamlAutoFontFamily };

    /// <summary>A coloured box with something to say, and perhaps a way to deal with it.</summary>
    public static Border Notice(string brush, string title, string? text, params UIElement[] actions)
    {
        var g = new Grid { ColumnSpacing = 14 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var words = Stacked(3, Ui.Strong(title, 13));
        if (!string.IsNullOrEmpty(text)) words.Children.Add(Wrapped(text));
        words.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(words);
        if (actions.Length > 0) Put(g, 1, Buttons(actions));
        return new Border { BorderBrush = Ui.Brush(brush), BorderThickness = new Thickness(1), Background = Ui.Brush("PdcSurfaceBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 11, 16, 11), Child = g };
    }

    /// <summary>Text with a small "Update" mark beside it when there's a newer version.</summary>
    public static FrameworkElement Marked(TextBlock text, bool newer, string tip = "A newer version is available")
    {
        if (!newer) return text;
        var g = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(text);
        var mark = new Border { Background = Ui.Brush("PdcAccentSubtleBrush"), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1, 6, 2), VerticalAlignment = VerticalAlignment.Center, Child = Text("Update", "PdcAccentTextBrush", 11) };
        ToolTipService.SetToolTip(mark, tip);
        Put(g, 1, mark);
        return g;
    }

    public static (string Text, string Brush) StateOf(DockerContainer c, string? busy) =>
        (busy ?? (c.State == "exited" ? "stopped" : c.State), busy is not null ? "PdcBusyBrush" : c.IsRunning ? "PdcRunningBrush" : c.Failed ? "PdcDangerBrush" : "PdcStoppedBrush");

    public static (string Text, string Brush) StateOf(DockerStack s, string? busy) =>
        busy is not null ? (busy, "PdcBusyBrush")
        : s.Containers.Count == 0 ? ("not deployed", "PdcStoppedBrush")
        : s.Running == s.Containers.Count ? ("running", "PdcRunningBrush")
        : s.Running == 0 ? ("stopped", s.Failed ? "PdcDangerBrush" : "PdcStoppedBrush")
        : ($"{s.Containers.Count - s.Running} stopped", s.Failed ? "PdcDangerBrush" : "PdcLxcBrush");

    /// <summary>A container's ports, the web ones as links.</summary>
    public static StackPanel Ports(DockerService docker, DockerContainer c, int most)
    {
        var ports = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var p in c.Ports.Take(most))
        {
            if (!p.IsTcp) { ports.Children.Add(Text($"{p.Public}/{p.Protocol}", size: 12, mono: true)); continue; }
            var l = Go(p.Public.ToString(), () => OpenLink(docker.Link(p)), 12, mono: true);
            ToolTipService.SetToolTip(l, docker.Link(p));
            ports.Children.Add(l);
        }
        if (c.Ports.Count == 0) ports.Children.Add(Text("–", "PdcTextSecondaryBrush"));
        if (c.Ports.Count > most) ports.Children.Add(Text($"+{c.Ports.Count - most} more", "PdcTextSecondaryBrush", 11));
        return ports;
    }

    public static async Task DeleteAsync(XamlRoot root, DockerService docker, DockerContainer c)
    {
        var text = (c.IsRunning ? "It's running, and will be stopped first. " : "") + "Anything it stored inside itself is lost. Its volumes and folders are kept."
            + (c.Stack.Length > 0 ? $" It belongs to the stack \"{c.Stack}\", which makes it again next time it's deployed." : "");
        if (await Dialogs.ConfirmAsync(root, $"Delete the container {c.Name}?", text, "Delete", destructive: true)) await docker.ActAsync(c, "delete");
    }

    /// <summary>
    /// Runs a long job behind a box showing what it says. "Hide" only closes the box. The job's own
    /// exceptions reach the caller.
    /// </summary>
    public static async Task WithOutputAsync(XamlRoot root, string title, Func<Action<string>, Task> work)
    {
        var ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        var lines = new List<string>();
        var text = new TextBlock { FontFamily = Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Brush("PdcTextSecondaryBrush"), Padding = new Thickness(0, 0, 18, 0) };
        var scroll = new ScrollViewer { Content = text, Height = 200, Width = 560 };
        var dlg = new ContentDialog
        {
            XamlRoot = root, Title = title, CloseButtonText = "Hide", DefaultButton = ContentDialogButton.None, RequestedTheme = ElementTheme.Dark,
            Content = Stacked(12, Buttons(Ui.Ring(), Ui.Label("You can hide this. It carries on."), Copying.Button(() => string.Join("\n", lines), "Copies everything it has said so far")), scroll),
        };
        dlg.Resources["ContentDialogMaxWidth"] = 720.0;
        var job = work(l => ui.TryEnqueue(() =>
        {
            lines.Add(l);
            text.Text = string.Join("\n", lines.TakeLast(80));
            scroll.UpdateLayout();
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
        }));
        await Dialogs.BesideAsync(dlg, job);
        await job;
    }

    /// <summary>
    /// A box for a value. One with several lines gets room for them, because a single-line box would keep
    /// only the first. Reports what was typed, never what the box itself made of the text.
    /// </summary>
    public static TextBox Box(string text, string hint, Action<string> changed)
    {
        var b = new TextBox { AcceptsReturn = HasLines(text), PlaceholderText = hint, PlaceholderForeground = Ui.Brush("PdcTextTertiaryBrush"), CornerRadius = new CornerRadius(6), IsSpellCheckEnabled = false };
        if (b.AcceptsReturn) { b.MaxHeight = 150; b.FontFamily = Mono; b.FontSize = 12; ScrollViewer.SetVerticalScrollBarVisibility(b, ScrollBarVisibility.Auto); ScrollViewer.SetHorizontalScrollBarVisibility(b, ScrollBarVisibility.Auto); }
        b.Text = text;
        var was = Ui.Lines(b.Text);
        b.TextChanged += (_, _) => { if (Ui.Lines(b.Text) is var now && now != was) changed(was = now); };
        return b;
    }

    /// <summary>The same for a password. A password box has one line, so a key with several stays hidden behind a button.</summary>
    public static Control SecretBox(string text, Action<string> changed)
    {
        if (HasLines(text))
        {
            var host = new ContentControl { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            host.Content = Ui.Button($"Show and edit ({Ui.Lines(text).TrimEnd('\n').Split('\n').Length} lines)", () => { host.Content = Box(text, "", changed); return Task.CompletedTask; });
            return host;
        }
        var was = text;
        var p = new PasswordBox { Password = text, CornerRadius = new CornerRadius(6), PasswordRevealMode = PasswordRevealMode.Peek };
        p.PasswordChanged += (_, _) => { if (p.Password != was) changed(was = p.Password); };
        return p;
    }

    private static bool HasLines(string text) => text.Contains('\n') || text.Contains('\r');
}
