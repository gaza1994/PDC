using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Pdc.App.Services;
using Pdc.App.Views;
using Pdc.Core.Models;

namespace Pdc.App;

/// <summary>
/// The sidebar and the command palette. Guests opens out into every guest while a guest's page is
/// showing; Hosts opens out into the hosts, with the open host's guests under it.
/// </summary>
public sealed partial class MainWindow
{
    private string _navKey = "home";
    private object? _navArg;
    /// <summary>The page that is open, as Navigate knows it.</summary>
    public string Showing => _navKey;
    private string _navSignature = "";
    private CommandPalette? _palette;

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    private static readonly Brush Clear = (Brush)Application.Current.Resources["PdcClearBrush"];

    private void RebuildNav()
    {
        var state = AppState.Current;
        var guests = state.Guests.OrderBy(g => g.IsTemplate).ThenBy(g => g.VmId).ToList();
        var running = state.Tasks.Count(t => t.IsRunning && !AppState.IsConsoleTask(t.Type));
        // Only redraw when something the sidebar shows has changed, so it doesn't flicker every refresh.
        var waiting = state.Mcp.NeedsAnswer;
        var sig = $"{_navKey}|{_navArg}|{running}|{waiting}|{DockerCount()}|{(OnDocker ? string.Join(",", state.Docker.Containers.Select(c => $"{c.Name}:{c.Service}:{c.Stack}:{c.State}:{c.Failed}").Concat(state.Docker.AllStacks.Select(s => s.Name))) : "")}|" +
                  string.Join(",", guests.Select(g => $"{g.VmId}:{g.Name}:{g.Status}:{g.Lock}:{g.Node}:{state.RunningTaskFor(g.VmId) is not null}")) + "|" +
                  string.Join(",", state.Nodes.Select(n => $"{n.Name}:{n.Status}:{(int)(n.Cpu * 100)}:{(int)Fmt.Percent(n.Mem, n.MaxMem)}"));
        if (sig == _navSignature) return;
        _navSignature = sig;

        NavPanel.Children.Clear();
        Item("home", "\uE80F", "Home");

        var onGuest = _navKey == "guest";
        Item("guests", "\uE7F4", "Guests", count: guests.Count(g => !g.IsTemplate).ToString(), expanded: onGuest ? true : null,
             selected: _navKey == "guests");
        if (onGuest) Group(guests.Select(g => GuestItem(g, 26)));

        var onHost = _navKey == "host";
        Item("hosts", "\uE968", "Hosts", count: state.Nodes.Count.ToString(), expanded: onHost ? true : null, selected: _navKey == "hosts");
        if (onHost)
        {
            // Just the hosts: their guests live under Guests.
            Group(state.Nodes.OrderBy(n => n.Name).Select(NodeItem));
        }

        Item("docker", "\uF158", "Docker", count: DockerCount(), expanded: OnDocker ? true : null, selected: _navKey == "docker");
        if (OnDocker) Group(DockerItems());
        Item("images", "\uE958", "Storage & images");
        Item("backups", "\uE74E", "Backups");
        Item("activity", "\uE9D9", "Activity", count: running > 0 ? $"{running} running" : null);
        Item("datacenter", "\uE912", "Datacenter settings");
        Item("mcp", "\uE99A", "MCP", count: waiting > 0 ? waiting.ToString() : null, selected: _navKey is "mcp" or "ask", badge: true);
        Item("settings", "\uE713", "App settings");

        NodeStatusPanel.Children.Clear();
        foreach (var n in state.Nodes.OrderBy(n => n.Name))
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = Res(n.IsOnline ? "PdcRunningBrush" : "PdcDangerBrush"), VerticalAlignment = VerticalAlignment.Center });
            var name = new TextBlock { Text = n.Name, FontSize = 12, Foreground = Res("PdcTextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(name, 1);
            row.Children.Add(name);
            var load = new TextBlock
            {
                Text = n.IsOnline ? $"{n.Cpu * 100:0}% · {Fmt.Percent(n.Mem, n.MaxMem):0}%" : "offline",
                FontSize = 11, FontFamily = (FontFamily)Application.Current.Resources["PdcMonoFont"], Foreground = Res("PdcTextSecondaryBrush"),
            };
            ToolTipService.SetToolTip(load, "CPU · memory");
            Grid.SetColumn(load, 2);
            row.Children.Add(load);
            NodeStatusPanel.Children.Add(row);
        }
    }

    /// <summary>Beside Docker: running containers, or that setup is going on.</summary>
    private static string? DockerCount()
    {
        var d = AppState.Current.Docker;
        return d.SettingUp ? "setting up" : d.Session is null ? null : d.Containers.Count(c => c.IsRunning).ToString();
    }

    private bool OnDocker => _navKey is "container" or "stack";

    /// <summary>Every stack with its containers under it, then the ones on their own.</summary>
    private IEnumerable<FrameworkElement> DockerItems()
    {
        var d = AppState.Current.Docker;
        foreach (var s in d.AllStacks)
        {
            yield return DockerItem(s.Name, "stack", 26, s.Running > 0 && !s.Failed ? "PdcRunningBrush" : s.Failed ? "PdcDangerBrush" : null, s.Containers.Count == 0 ? "" : $"{s.Running}/{s.Containers.Count}");
            foreach (var c in s.Containers) yield return DockerItem(c.Name, "container", 42, c.IsRunning ? "PdcRunningBrush" : c.Failed ? "PdcDangerBrush" : null, "", s.NameOf(c));
        }
        foreach (var c in d.Containers.Where(c => c.Stack.Length == 0)) yield return DockerItem(c.Name, "container", 26, c.IsRunning ? "PdcRunningBrush" : c.Failed ? "PdcDangerBrush" : null, "");
    }

    private Button DockerItem(string name, string key, double indent, string? brush, string count, string? label = null)
    {
        var on = _navKey == key && Equals(_navArg, name);
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        if (brush is not null) dot.Fill = Res(brush);
        else { dot.Stroke = Res("PdcStoppedBrush"); dot.StrokeThickness = 1; }
        grid.Children.Add(dot);
        var text = new TextBlock { Text = label ?? name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = key == "stack" ? FontWeights.SemiBold : FontWeights.Normal };
        // A service's container can be called something else.
        if (label is not null && label != name) text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = $" ({name})", FontSize = 12, Foreground = Res("PdcTextSecondaryBrush") });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var n = new TextBlock { Text = count, FontSize = 11, FontFamily = (FontFamily)Application.Current.Resources["PdcMonoFont"], Foreground = Res("PdcTextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(n, 2);
        grid.Children.Add(n);
        var b = NavButton(grid, on, new Thickness(indent, 5, 10, 5), () => Navigate(key, name));
        ToolTipService.SetToolTip(b, label is null || label == name ? name : $"{label} (container {name})");
        return b;
    }

    private void Group(IEnumerable<FrameworkElement> items)
    {
        var panel = new StackPanel { Spacing = 1, Padding = new Thickness(0, 0, 0, 6), Margin = new Thickness(0, 0, 0, 4), BorderBrush = Res("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
        foreach (var i in items) panel.Children.Add(i);
        NavPanel.Children.Add(panel);
    }

    /// <summary>A top-level sidebar entry. expanded: null = no chevron, true = open (down), false = closed.</summary>
    private void Item(string key, string glyph, string text, string? count = null, bool? expanded = null, bool? selected = null, bool badge = false)
    {
        var on = selected ?? _navKey == key;
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon { Glyph = expanded == true ? "\uE70D" : glyph, FontSize = expanded == true ? 10 : 14, Foreground = Res(on ? "PdcAccentTextBrush" : "PdcTextSecondaryBrush") });
        var label = new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        if (count is not null)
        {
            var c = new TextBlock { Text = count, FontSize = 11, FontFamily = (FontFamily)Application.Current.Resources["PdcMonoFont"], Foreground = Res("PdcTextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
            FrameworkElement shown = c;
            if (badge)
            {
                // Something wants an answer, so it stands out.
                (c.Foreground, c.FontWeight, c.HorizontalAlignment) = (Res("TextOnAccentFillColorPrimaryBrush"), FontWeights.Bold, HorizontalAlignment.Center);
                shown = new Border { Child = c, Background = Res("PdcAccentBrush"), CornerRadius = new CornerRadius(9), MinWidth = 18, Padding = new Thickness(5, 1, 5, 1), VerticalAlignment = VerticalAlignment.Center };
            }
            Grid.SetColumn(shown, 2);
            grid.Children.Add(shown);
        }
        NavPanel.Children.Add(NavButton(grid, on, new Thickness(10, 8, 10, 8), () => Navigate(key)));
    }

    private FrameworkElement GuestItem(Guest g, double indent)
    {
        var on = _navKey == "guest" && Equals(_navArg, g.VmId);
        var busy = AppState.Current.RunningTaskFor(g.VmId) is not null || (g.IsLocked && g.Lock != "suspended");
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        if (busy) dot.Fill = Res("PdcBusyBrush");
        else if (g.IsRunning) dot.Fill = Res("PdcRunningBrush");
        else { dot.Stroke = Res("PdcStoppedBrush"); dot.StrokeThickness = 1; }
        grid.Children.Add(dot);
        var name = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(g.Name) ? $"{g.VmId}" : g.Name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Res(on ? "PdcTextBrush" : g.IsRunning ? "PdcTextBrush" : "PdcTextSecondaryBrush"),
        };
        if (g.IsTemplate) name.FontStyle = Windows.UI.Text.FontStyle.Italic;
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);
        var id = new TextBlock { Text = g.VmId.ToString(), FontSize = 11, FontFamily = (FontFamily)Application.Current.Resources["PdcMonoFont"], Foreground = Res("PdcTextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(id, 2);
        grid.Children.Add(id);
        var b = NavButton(grid, on, new Thickness(indent, 5, 10, 5), () => Navigate("guest", g.VmId));
        ToolTipService.SetToolTip(b, $"{(g.Type == GuestType.Lxc ? "Container" : "VM")} {g.VmId} on {g.Node} · {g.Status}");
        return b;
    }

    private FrameworkElement NodeItem(NodeInfo n)
    {
        var on = _navKey == "host" && Equals(_navArg, n.Name);
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = Res(n.IsOnline ? "PdcRunningBrush" : "PdcDangerBrush"), VerticalAlignment = VerticalAlignment.Center });
        var name = new TextBlock { Text = n.Name, FontSize = 13, FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal };
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);
        var load = new TextBlock { Text = n.IsOnline ? $"{n.Cpu * 100:0}% · {Fmt.Percent(n.Mem, n.MaxMem):0}%" : "offline", FontSize = 11, FontFamily = (FontFamily)Application.Current.Resources["PdcMonoFont"], Foreground = Res("PdcTextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(load, 2);
        grid.Children.Add(load);
        return NavButton(grid, on, new Thickness(26, 6, 10, 6), () => Navigate("host", n.Name));
    }

    private static Button NavButton(UIElement content, bool on, Thickness padding, Action click)
    {
        var b = new Button
        {
            Content = content, Style = (Style)Application.Current.Resources["PdcNavButton"], Padding = padding,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = on ? Res("PdcAccentSubtleBrush") : Clear,
            Foreground = Res("PdcTextBrush"),
        };
        b.Click += (_, _) => click();
        return b;
    }

    // ---------------------------------------------------------------- command palette

    public void OpenPalette()
    {
        if (AppState.Current.Client is null) return;
        _palette ??= new CommandPalette(this);
        PaletteHost.Child = _palette.View;
        PaletteLayer.Visibility = Visibility.Visible;
        _palette.Open();
    }

    public void ClosePalette()
    {
        PaletteLayer.Visibility = Visibility.Collapsed;
        PaletteHost.Child = null;
    }

    internal XamlRoot PaletteXamlRoot => Root.XamlRoot;

    private void PaletteLayer_Tapped(object sender, TappedRoutedEventArgs e)
    {
        // Only a click on the dimmed backdrop closes it, not one inside the card.
        if (ReferenceEquals(e.OriginalSource, PaletteLayer)) ClosePalette();
    }
}
