using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Mcp;
using Windows.System;

namespace Pdc.App.Views;

public sealed partial class AskPage : Page
{
    private static McpService Mcp => AppState.Current.Mcp;
    private static AskPdc Chat => Mcp.Chat;

    private readonly StackPanel _lines = new() { Spacing = 12, MaxWidth = 860, Padding = new Thickness(0, 0, 16, 0) };
    private readonly ScrollViewer _scroll;
    private readonly TextBox _box = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 160, PlaceholderText = "Say what you want. Enter sends it, Shift+Enter starts a new line." };
    private readonly Button _send = new() { Style = Ui.Style("PdcPrimaryButton"), VerticalAlignment = VerticalAlignment.Bottom, MinWidth = 80 };
    private readonly Grid _input = new() { ColumnSpacing = 10, MaxWidth = 860 };
    private readonly Dictionary<AskLine, (string Signature, FrameworkElement View, RequestCard? Card)> _views = [];
    private readonly StackPanel _start = new() { Spacing = 12, MaxWidth = 640, VerticalAlignment = VerticalAlignment.Top };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(20) };
    private (bool Key, AskModel Model)? _startShown;
    private readonly Button _model = new() { Style = Ui.Style("PdcButton"), Padding = new Thickness(10, 4, 10, 4) };

    public AskPage()
    {
        InitializeComponent();
        var banner = new PageBanner { Title = "Ask PDC", Subtitle = "Say what you want in your own words. Claude looks, and asks before it changes anything.", Glyph = "\uE99A", Art = "mcp" };
        var acts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        acts.Children.Add(Ui.Button("New chat", () => { Chat.Clear(); _box.Focus(FocusState.Programmatic); return Task.CompletedTask; }));
        ToolTipService.SetToolTip(_model, "The Claude model that answers. They cost different amounts.");
        acts.Children.Add(_model);
        acts.Children.Add(Ui.Button("API key…", KeyAsync));
        acts.Children.Add(Ui.Button("Requests", () => { App.MainWindow!.Navigate("mcp"); return Task.CompletedTask; }, tip: "Everything AI has asked for"));
        banner.Actions = acts;
        Body.Children.Add(banner);

        var middle = new Grid();
        middle.Children.Add(_start);
        middle.Children.Add(_lines);
        _scroll = new ScrollViewer { Content = middle };
        Grid.SetRow(_scroll, 1);
        Body.Children.Add(_scroll);

        _input.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _input.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _input.Children.Add(_box);
        Grid.SetColumn(_send, 1);
        _input.Children.Add(_send);
        Grid.SetRow(_input, 2);
        Body.Children.Add(_input);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_box, "Your message");

        _send.Click += (_, _) => { if (Chat.Busy) Chat.Stop(); else Send(); };
        // Before the box itself sees it, or Enter would add a line as well.
        _box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
            e.Handled = true;
            Send();
        };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Chat.Changed += Refresh; Mcp.Host.Changed += Refresh; _timer.Start(); Refresh(); _box.Focus(FocusState.Programmatic); };
        Unloaded += (_, _) => { Chat.Changed -= Refresh; Mcp.Host.Changed -= Refresh; _timer.Stop(); };
    }

    private async void Send()
    {
        var text = Ui.Lines(_box.Text);
        if (Chat.Busy || text.Trim().Length == 0) return;
        _box.Text = "";
        await Chat.SendAsync(text);
    }

    private void Refresh() => DockerUi.Safely(Update);

    private void Update()
    {
        var key = Mcp.HasKey;
        _input.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
        _send.Content = Chat.Busy ? "Stop" : "Send";
        _start.Visibility = Chat.Lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_startShown != (key, Mcp.Model)) { _startShown = (key, Mcp.Model); ModelMenu(); Start(key); }

        foreach (var gone in _views.Keys.Except(Chat.Lines).ToList()) { _lines.Children.Remove(_views[gone].View); _views.Remove(gone); }
        var atEnd = _scroll.VerticalOffset >= _scroll.ScrollableHeight - 60;
        var more = false;
        foreach (var l in Chat.Lines)
        {
            // A request that was only a look has nothing to approve, so it stays one line.
            var card = l.Entry is { State: not EntryState.Looked };
            var sig = card ? "card" : $"{l.Text}|{l.Busy}|{l.Entry?.Title}";
            if (_views.TryGetValue(l, out var v) && v.Signature == sig) { v.Card?.Update(); continue; }
            var c = card ? new RequestCard(l.Entry!) : null;
            var view = c?.View ?? Line(l);
            if (v.View is not null) _lines.Children[_lines.Children.IndexOf(v.View)] = view;
            else _lines.Children.Add(view);
            _views[l] = (sig, view, c);
            more = true;
        }
        if (_thinking is not null) { _lines.Children.Remove(_thinking); _thinking = null; }
        if (Chat.Busy && Chat.Lines.All(l => !l.Busy))
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            p.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16 });
            p.Children.Add(Ui.Label("Thinking…"));
            _lines.Children.Add(_thinking = p);
        }
        // Follow along, unless they've scrolled up to read something.
        if (more && atEnd) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { _scroll.UpdateLayout(); _scroll.ChangeView(null, _scroll.ScrollableHeight, null); });
    }

    private FrameworkElement? _thinking;

    private static FrameworkElement Line(AskLine l)
    {
        var text = new TextBlock { Text = l.Text, FontSize = 14, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        switch (l.By)
        {
            case SaidBy.User:
                return new Border { Background = Ui.Brush("PdcAccentSubtleBrush"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 620, Child = text };
            case SaidBy.Claude:
                text.Text = "";
                foreach (var (part, bold, code) in AiText.Parts(l.Text))
                {
                    var run = new Run { Text = part };
                    if (bold) run.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                    if (code) run.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
                    text.Inlines.Add(run);
                }
                return new Border { Background = Ui.Brush("PdcSurfaceBrush"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 720, Child = text };
            case SaidBy.Tool:
                var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(4, 0, 0, 0) };
                if (l.Busy) p.Children.Add(new ProgressRing { IsActive = true, Width = 14, Height = 14 });
                else p.Children.Add(new FontIcon { Glyph = l.Entry is null ? "\uE783" : "\uE73E", FontSize = 12, Foreground = Ui.Brush("PdcTextSecondaryBrush") });
                var t = Ui.Label(l.Entry is { } e ? $"Looked at: {e.Title}" : l.Busy ? "Looking…" : l.Text, 12);
                t.MaxWidth = 700;
                p.Children.Add(t);
                return p;
            default:
                text.Foreground = Ui.Brush("PdcDangerBrush");
                text.FontSize = 13;
                return text;
        }
    }

    // ---------------------------------------------------------------- before the first message

    private void ModelMenu()
    {
        var menu = new MenuFlyout();
        foreach (var m in AskModel.All)
        {
            var i = new RadioMenuFlyoutItem { Text = $"{m.Name}: {m.For}", KeyboardAcceleratorTextOverride = m.ShortPrice, IsChecked = m == Mcp.Model, GroupName = "ask-model" };
            i.Click += (_, _) => { Mcp.Model = m; Refresh(); };
            menu.Items.Add(i);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(new MenuFlyoutItem { Text = "Prices are in US dollars per million tokens", IsEnabled = false });
        var now = new MenuFlyoutItem { Text = "See current prices" };
        now.Click += async (_, _) => await PricesAsync();
        menu.Items.Add(now);
        _model.Flyout = menu;
        _model.Content = $"Model: {Mcp.Model.Name.Replace("Claude ", "")} ▾";
    }

    private void Start(bool key)
    {
        _start.Children.Clear();
        if (!key)
        {
            var p = new StackPanel { Spacing = 10 };
            p.Children.Add(Ui.Strong("This needs your own API key", 15));
            p.Children.Add(Ui.Label("The chat uses Claude through the Claude API. You pay Anthropic for what you use, and you can pick a different model under Model at the top. The key stays in Windows Credential Manager on this PC. What you type and what Claude looks at is sent to Anthropic, which can keep it for 30 days."));
            p.Children.Add(Ui.Label(Cost));
            p.Children.Add(Ui.Label("If you already have an AI app such as Claude Desktop, you don't need this: connect it on the MCP page instead."));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(Ui.Button("Add an API key…", KeyAsync, primary: true));
            row.Children.Add(Ui.Button("Get a key", async () => await Launcher.LaunchUriAsync(new Uri("https://platform.claude.com/settings/keys"))));
            row.Children.Add(Ui.Button("Prices", PricesAsync));
            p.Children.Add(row);
            _start.Children.Add(new Border { Style = Ui.Style("PdcCard"), Padding = new Thickness(18), Child = p });
            return;
        }
        _start.Children.Add(Ui.Label("For example:"));
        foreach (var s in new[]
        {
            "What's using the most memory on my server?", "Make me a Debian VM with 4 GB of memory and nginx on it", "Spin up a small Ubuntu container called scratch", "Is everything backed up?",
        })
        {
            var b = new Button { Content = s, Style = Ui.Style("PdcButton"), HorizontalAlignment = HorizontalAlignment.Left };
            b.Click += (_, _) => { _box.Text = s; _box.Focus(FocusState.Programmatic); _box.Select(s.Length, 0); };
            _start.Children.Add(b);
        }
        _start.Children.Add(Ui.Label(Cost, 12));
    }

    private static string Cost => $"{Mcp.Model.Name} costs {Mcp.Model.Price}. Each message sends the whole chat again, so long chats cost more: press New chat when you change subject. {(Mcp.Model.Fallback ? "If its safety checks turn a question down, another Claude model may answer, at its own price. " : "")}Your usage and spending are in the Claude Console.";

    private static async Task PricesAsync() => await Launcher.LaunchUriAsync(new Uri(AskModel.PricesPage));

    private async Task KeyAsync()
    {
        var box = new PasswordBox { PlaceholderText = Mcp.HasKey ? "A key is saved. Type a new one to replace it." : "sk-ant-…", Width = 440 };
        var p = new StackPanel { Spacing = 10 };
        p.Children.Add(box);
        p.Children.Add(Ui.Label($"Kept in Windows Credential Manager. Only used for this chat, which uses {Mcp.Model.Name}: {Mcp.Model.Price}.", 12));
        var dlg = Dialogs.Create(XamlRoot, "Claude API key", p, "Save");
        if (Mcp.HasKey) dlg.SecondaryButtonText = "Remove key";
        var r = await dlg.ShowAsync();
        if (r == ContentDialogResult.Secondary) Mcp.SetKey(null);
        else if (r == ContentDialogResult.Primary && box.Password.Trim().Length > 0) Mcp.SetKey(box.Password.Trim());
        Refresh();
    }
}
