using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>What a container's page and a stack's page have in common: a way back, a banner, a notice and tabs.</summary>
internal sealed class DockerShell
{
    private readonly List<(string Key, Button Tab)> _tabs = [];
    private readonly Border _bar;
    private string _said = "", _acts = "";

    public PageBanner Banner { get; } = new() { Glyph = "\uF158", Art = "docker" };
    public ContentControl Notice { get; } = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
    public ContentControl Host { get; } = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };

    public DockerShell(StackPanel body, string title, Action<string> choose, params (string Key, string Label)[] tabs)
    {
        Banner.Title = title;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (key, label) in tabs)
        {
            var b = new Button { Content = label, Style = Ui.Style("PdcTab") };
            b.Click += (_, _) => choose(key);
            _tabs.Add((key, b));
            row.Children.Add(b);
        }
        _bar = new Border { Child = row, BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Ui.Brush("PdcBorderBrush"), Visibility = tabs.Length > 0 ? Visibility.Visible : Visibility.Collapsed };
        body.Children.Clear();
        var back = Go("‹ Docker", () => App.MainWindow?.Navigate("docker"));
        back.HorizontalAlignment = HorizontalAlignment.Left;
        foreach (var e in new UIElement[] { back, Banner, Notice, _bar, Host }) body.Children.Add(e);
    }

    public void Select(string key) { foreach (var (k, b) in _tabs) Ui.Highlight(b, k == key); }
    public void Label(string key, string text) => _tabs.First(t => t.Key == key).Tab.Content = text;

    /// <summary>Subtitles move every few seconds; only touch the banner when the words did.</summary>
    public void Say(string text) { if (text != _said) Banner.Subtitle = _said = text; }

    /// <summary>Replaces the buttons, when what they depend on changed.</summary>
    public void Actions(string signature, Func<UIElement> make) { if (signature != _acts) { _acts = signature; Banner.Actions = make(); } }

    private string _told = "";

    /// <summary>Replaces the notice only when what it says changed, so its buttons stay put under the mouse.</summary>
    public void Tell(string signature, Func<UIElement?> make) { if (signature != _told) { Tell(make()); _told = signature; } }

    public void Tell(UIElement? notice)
    {
        _told = "";
        Notice.Content = notice;
        Notice.Visibility = notice is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Instead of the page: why there's nothing to show. Null when there is.</summary>
    public static UIElement? Missing(DockerService docker, bool there, string what)
    {
        if (docker.Session is null)
            return docker.Connecting ? Buttons(Ui.Ring(), Ui.Label("Connecting to the Docker machine…"))
                : Kit.Ui.Row("\uF158", "Not connected to the Docker machine", docker.ConnectError, [Ui.Button("Try again", () => docker.ConnectAsync(), primary: true)]);
        return there ? null : Kit.Ui.Row("\uF158", what, "It may have been deleted, or renamed.", [Ui.Button("All containers and stacks", () => { App.MainWindow?.Navigate("docker"); return Task.CompletedTask; })]);
    }

    public static Button More(params (string Text, Func<Task> Act)?[] items)
    {
        var menu = new MenuFlyout();
        foreach (var i in items)
        {
            if (i is not { } x) { menu.Items.Add(new MenuFlyoutSeparator()); continue; }
            var m = new MenuFlyoutItem { Text = x.Text };
            m.Click += async (_, _) => { try { await x.Act(); } catch (Exception ex) { AppState.Current.Error(x.Text, ex.Message); } };
            menu.Items.Add(m);
        }
        var b = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 13 }, Style = Ui.Style("PdcButton"), Padding = new Thickness(8, 6, 8, 6), Flyout = menu };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, "More");
        return b;
    }
}
