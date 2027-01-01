using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>
/// The stack editor: a form on the left, the files on the right, each following the other. The files
/// are the real thing; the form changes only the lines it understands.
/// </summary>
internal sealed partial class StackEditor
{
    private static string s_view = "split";

    private readonly StackDraft _d;
    private readonly Func<IReadOnlyDictionary<int, string>> _taken;
    private readonly DispatcherQueueTimer _typed;
    private readonly StackPanel _root = new() { Spacing = 14 };
    private readonly Grid _panes = new() { ColumnSpacing = 14 };
    private readonly StackPanel _notices = new() { Spacing = 8 };
    private readonly StackPanel _above = new(), _side = new() { Spacing = 14 };
    private readonly StackPanel _views = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly ContentControl _form = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly WrapPanel _names = new();
    private readonly Border _builder, _source;
    private readonly HashSet<TextBlock> _wrong = [];
    private readonly Button _deploy;
    private bool _busy;

    // The files
    private readonly TextBox _yaml = Code(), _env = Code();
    private readonly TextBlock _numbers = new() { FontFamily = Mono, FontSize = 13, TextAlignment = TextAlignment.Right, Padding = new Thickness(10, 0, 8, 0), Foreground = Ui.Brush("PdcTextTertiaryBrush"), LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
    private readonly Border _mark = new() { Background = Ui.Brush("PdcAccentSubtleBrush"), Opacity = 0.45, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly ScrollViewer _yamlScroll;
    private readonly Grid _envPane;
    private readonly Button _yamlTab = new() { Content = "compose.yaml", Style = Ui.Style("PdcChip") }, _envTab = new() { Content = ".env", Style = Ui.Style("PdcChip") };
    private string _yamlShown = "", _envShown = "";

    public FrameworkElement View => _root;
    /// <summary>Something changed, so whether there's anything to save may have too.</summary>
    public event Action? Edited;

    /// <param name="taken">Ports other containers use, and which ones.</param>
    public StackEditor(StackDraft draft, Func<IReadOnlyDictionary<int, string>> taken, Func<Task> deploy)
    {
        (_d, _taken) = (draft, taken);
        _typed = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _typed.Interval = TimeSpan.FromMilliseconds(300);
        _typed.IsRepeating = false;
        _typed.Tick += (_, _) => Safely(Typed);

        foreach (var (key, label) in new[] { ("builder", "Builder"), ("split", "Split"), ("yaml", "YAML") })
        {
            var b = new Button { Content = label, Tag = key, Style = Ui.Style("PdcChip") };
            b.Click += (_, _) => { s_view = key; Arrange(); };
            _views.Children.Add(b);
        }
        _deploy = Ui.Button("Save and deploy", async () => { _busy = true; Problems(); try { await deploy(); } finally { _busy = false; Problems(); } }, primary: true, tip: "Checks the files, saves them on the Docker machine, then starts whatever changed");
        var top = new Grid();
        top.Children.Add(_views);
        var right = Buttons(Ui.Button("Paste docker run…", PasteAsync, tip: "Add a container from a docker run command"), _deploy);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        top.Children.Add(right);

        _builder = new Border { Style = Ui.Style("PdcCard"), Padding = new Thickness(16, 14, 16, 16), VerticalAlignment = VerticalAlignment.Top, Child = Stacked(14, _names, _form) };

        var sheet = new Grid();
        sheet.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        sheet.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumnSpan(_mark, 2);
        sheet.Children.Add(_mark);
        sheet.Children.Add(_numbers);
        Grid.SetColumn(_yaml, 1);
        sheet.Children.Add(_yaml);
        _yamlScroll = new ScrollViewer { Content = sheet, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 380, MaxHeight = 640 };
        _envPane = new Grid { MinHeight = 380, Visibility = Visibility.Collapsed, RowSpacing = 4 };
        _envPane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _envPane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        BuildEnvPane();
        var tabs = new Grid();
        tabs.Children.Add(Buttons(_yamlTab, _envTab));
        StartFind(tabs);
        var files = new Border { Padding = new Thickness(10, 8, 10, 8), BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1), Child = tabs };
        _source = new Border { Style = Ui.Style("PdcCard"), Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Top, Child = Stacked(0, files, _findBar, _yamlScroll, _envPane) };
        _yamlTab.Click += (_, _) => File(env: false);
        _envTab.Click += (_, _) => File(env: true);
        File(env: false);

        _yaml.TextChanged += (_, _) => { if (Ui.Lines(_yaml.Text) != _yamlShown) { Numbers(); Soon(); } };
        _env.TextChanged += (_, _) => { if (Ui.Lines(_env.Text) != _envShown) Soon(); };
        _yaml.PreviewKeyDown += Keys;
        StartHints(sheet);
        _yaml.SizeChanged += (_, _) => Mark(false);

        _side.Children.Add(_source);
        foreach (var e in new UIElement[] { top, _above, _panes }) _root.Children.Add(e);
        ShowFiles();
        Arrange();
        Form();
        Problems();
    }

    private static TextBox Code()
    {
        var t = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = Mono, FontSize = 13, IsSpellCheckEnabled = false, BorderThickness = new Thickness(0), Padding = new Thickness(6, 10, 24, 18), VerticalAlignment = VerticalAlignment.Stretch };
        foreach (var k in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" }) t.Resources[k] = Ui.Brush("PdcClearBrush");
        t.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        return t;
    }

    private void Arrange()
    {
        foreach (var b in _views.Children.OfType<Button>()) Ui.Highlight(b, (string)b.Tag == s_view);
        _panes.Children.Clear();
        _panes.ColumnDefinitions.Clear();
        // Warnings come and go as you type, so in the split view they sit where they don't move the form.
        _above.Children.Clear();
        if (_side.Children.Count > 1) _side.Children.RemoveAt(0);
        if (s_view == "split") _side.Children.Insert(0, _notices);
        else _above.Children.Add(_notices);
        void Add(FrameworkElement b, double w)
        {
            _panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });
            Grid.SetColumn(b, _panes.ColumnDefinitions.Count - 1);
            _panes.Children.Add(b);
        }
        if (s_view != "yaml") Add(_builder, 1);
        if (s_view != "builder") Add(_side, 1.05);
        Mark(true);
    }

    private void File(bool env)
    {
        _yamlScroll.Visibility = env ? Visibility.Collapsed : Visibility.Visible;
        _envPane.Visibility = env ? Visibility.Visible : Visibility.Collapsed;
        if (env) _findBar.Visibility = Visibility.Collapsed;
        _findButton!.Visibility = env ? Visibility.Collapsed : Visibility.Visible;
        Ui.Highlight(_yamlTab, !env);
        Ui.Highlight(_envTab, env);
    }

    // ---------------------------------------------------------------- the files

    private void ShowFiles()
    {
        var yaml = _d.Broken ?? _d.Files.Compose.Text;
        if (yaml != _yamlShown) { _yamlShown = yaml; _yaml.Text = yaml; Numbers(); }
        if (_d.Files.Env.Text != _envShown) { _envShown = _d.Files.Env.Text; _env.Text = _envShown; EnvRows(); }
        Mark(true);
    }

    private bool _waited;

    private void Soon()
    {
        _waited = false;
        _typed.Interval = TimeSpan.FromMilliseconds(300);
        _typed.Start();
    }

    /// <summary>Half a word is a mistake too, so a new one is only pointed out after a longer pause.</summary>
    private void Typed()
    {
        if (!_waited && _d.Broken is null)
            try { ComposeFile.Parse(Ui.Lines(_yaml.Text)); }
            catch (ComposeException)
            {
                _waited = true;
                _typed.Interval = TimeSpan.FromMilliseconds(1300);
                _typed.Start();
                return;
            }
        ReadFiles();
    }

    /// <summary>Typing in a file: the form follows, or waits while the file has a mistake.</summary>
    private void ReadFiles()
    {
        _yamlShown = Ui.Lines(_yaml.Text);
        _envShown = Ui.Lines(_env.Text);
        try
        {
            _d.Files = new(ComposeFile.Parse(_yamlShown), new EnvFile(_envShown));
            _d.Broken = null;
        }
        catch (ComposeException) { _d.Broken = _yamlShown; }
        Form();
        EnvRows();
        Mark(false);
        Problems();
        Edited?.Invoke();
    }

    /// <summary>Makes sure the last keystrokes count, before deploying.</summary>
    public void Settle() { if (_typed.IsRunning) { _typed.Stop(); ReadFiles(); } }

    private void Numbers() => _numbers.Text = string.Join('\n', Enumerable.Range(1, Ui.Lines(_yaml.Text).Count(c => c == '\n') + 1));

    /// <summary>Highlights the selected container's lines, and scrolls to them if asked.</summary>
    private void Mark(bool scroll) => _yaml.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => Safely(() =>
    {
        var text = _yaml.Text;
        if (text.Length == 0 || _yaml.ActualHeight < 1 || !_yaml.IsLoaded) { _mark.Visibility = Visibility.Collapsed; return; }
        var pad = _yaml.Padding.Top; // the positions leave it out
        var first = _yaml.GetRectFromCharacterIndex(0, false);
        if (first.Height > 0) { _numbers.LineHeight = first.Height; _numbers.Margin = new Thickness(0, first.Top + pad, 0, 0); }
        var s = _d.Broken is null ? _d.Files.Compose.Services.FirstOrDefault(x => x.Name == _d.Selected) : null;
        if (s is null || s.Start + s.Length > text.Length) { _mark.Visibility = Visibility.Collapsed; return; }
        var (a, b) = (_yaml.GetRectFromCharacterIndex(s.Start, false), _yaml.GetRectFromCharacterIndex(Math.Max(s.Start, s.Start + s.Length - 1), false));
        _mark.Margin = new Thickness(0, a.Top + pad, 0, 0);
        _mark.Height = Math.Max(1, b.Bottom - a.Top);
        _mark.Visibility = Visibility.Visible;
        if (scroll && (a.Top < _yamlScroll.VerticalOffset || a.Top > _yamlScroll.VerticalOffset + _yamlScroll.ViewportHeight - 80)) _yamlScroll.ChangeView(null, Math.Max(0, a.Top - 40), null);
    }));

    private void GoToLine(int line)
    {
        if (s_view == "builder") { s_view = "split"; Arrange(); }
        File(env: false);
        var text = _yaml.Text;
        var at = 0;
        for (var i = 1; i < line && text.IndexOf('\r', at) is >= 0 and var n; i++) at = n + 1;
        _yaml.Focus(FocusState.Programmatic);
        _yaml.Select(at, Math.Max(0, (text.IndexOf('\r', at) is >= 0 and var e ? e : text.Length) - at));
        _yamlScroll.ChangeView(null, Math.Max(0, _yaml.GetRectFromCharacterIndex(Math.Min(at, Math.Max(0, text.Length - 1)), false).Top - 120), null);
    }

    private bool _leaving;

    /// <summary>Tab gives two spaces, and Enter keeps the indentation. Shift+Tab goes back out of the box, and Esc then Tab goes on.</summary>
    private void Keys(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (HintKey(e.Key)) { e.Handled = true; return; }
        if (e.Key == Windows.System.VirtualKey.Shift) return;
        var leaving = _leaving;
        _leaving = e.Key == Windows.System.VirtualKey.Escape;
        if (_leaving && Finding) { CloseFind(); e.Handled = true; return; }
        string? put = null;
        if (e.Key == Windows.System.VirtualKey.Tab)
        {
            if (leaving || Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
            put = "  ";
        }
        else if (e.Key == Windows.System.VirtualKey.Enter)
        {
            var (text, at) = (_yaml.Text, _yaml.SelectionStart);
            var from = at == 0 ? 0 : text.LastIndexOf('\r', at - 1) + 1;
            var line = text[from..at];
            put = "\r" + new string(' ', line.TakeWhile(c => c == ' ').Count() + (line.TrimEnd().EndsWith(':') ? 2 : 0));
        }
        if (put is null) return;
        e.Handled = true;
        var start = _yaml.SelectionStart;
        _yaml.SelectedText = put;
        _yaml.Select(start + put.Length, 0);
    }

    // ---------------------------------------------------------------- what's wrong

    private void Problems()
    {
        _notices.Children.Clear();
        ComposeException? bad = null;
        if (_d.Broken is { } b) try { ComposeFile.Parse(b); } catch (ComposeException ex) { bad = ex; }
        _deploy.IsEnabled = !_busy && bad is null && _wrong.Count == 0;
        if (_d.Failure is { } f) _notices.Children.Add(Notice("PdcDangerBrush", "It didn't deploy", f, Ui.Button("Dismiss", () => { _d.Failure = null; Problems(); return Task.CompletedTask; })));
        if (bad is not null)
            _notices.Children.Add(Notice("PdcDangerBrush", bad.Line > 0 ? $"Line {bad.Line} of the YAML has a mistake" : "The YAML has a mistake", bad.Message + " The builder waits until it's fixed.",
                bad.Line > 0 ? [Ui.Button("Go to it", () => { GoToLine(bad.Line); return Task.CompletedTask; })] : []));
        if (_d.Missed.Count > 0)
            _notices.Children.Add(Notice("PdcLxcBrush", "Some of it couldn't be carried over", string.Join("\n", _d.Missed.Select(m => "• " + m)), Ui.Button("Dismiss", () => { _d.Missed = []; Problems(); return Task.CompletedTask; })));
        if (_d.Broken is null && _d.Files.Problems(_taken()) is { Count: > 0 } p)
            _notices.Children.Add(Notice("PdcLxcBrush", p.Count == 1 ? p[0] : "Before you deploy", p.Count == 1 ? null : string.Join("\n", p.Select(x => "• " + x))));
        _notices.Visibility = _above.Visibility = _notices.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Redraws what depends on other containers, or on a deploy that failed.</summary>
    public void Refresh() => Problems();

    // ---------------------------------------------------------------- the form

    /// <summary>Makes a change from the form. If it can't be made, says why under the field and leaves the file alone.</summary>
    private bool Try(Func<StackFiles, StackFiles> edit, TextBlock error)
    {
        try
        {
            var before = _d.Files.Compose.Text;
            _d.Files = edit(_d.Files);
            if (_d.Files.Compose.Text != before) EnvUse();
            _wrong.Remove(error);
            error.Visibility = Visibility.Collapsed;
            ShowFiles();
            Edited?.Invoke();
            return true;
        }
        catch (ComposeException ex)
        {
            _wrong.Add(error);
            error.Text = ex.Message;
            error.Visibility = Visibility.Visible;
            return false;
        }
        finally { Problems(); }
    }

    private static TextBlock Error() => new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Brush("PdcDangerBrush"), Visibility = Visibility.Collapsed };

    private static StackPanel Field(string label, UIElement input, TextBlock error) => Stacked(5, Ui.Label(label, 12), input, error);

    private void Form()
    {
        _wrong.Clear();
        _names.Children.Clear();
        var c = _d.Files.Compose;
        _builder.Opacity = _d.Broken is null ? 1 : 0.45;
        _form.IsEnabled = _d.Broken is null;
        if (c.Services.All(s => s.Name != _d.Selected)) _d.Selected = c.Services.FirstOrDefault()?.Name;
        foreach (var s in c.Services)
        {
            var b = new Button { Content = s.Name, Style = Ui.Style("PdcChip"), IsEnabled = _d.Broken is null };
            Ui.Highlight(b, s.Name == _d.Selected);
            b.Click += (_, _) => { _d.Selected = s.Name; Form(); Mark(true); };
            _names.Children.Add(b);
        }
        var oops = Error();
        _names.Children.Add(new Button { Content = "+ Container", Style = Ui.Style("PdcChip"), IsEnabled = _d.Broken is null }.Also(b => b.Click += (_, _) =>
        {
            var n = 1;
            while (_d.Files.Compose.Services.Any(s => s.Name == "app" + n)) n++;
            var d = new ComposeDraft("app" + n);
            d.Set("restart", "unless-stopped");
            if (Try(f => f.Add(d), oops)) { _d.Selected = d.Name; Form(); Mark(true); }
        }));
        var one = c.Services.FirstOrDefault(s => s.Name == _d.Selected);
        _form.Content = one is null ? Stacked(8, Ui.Label("No containers yet. Add one, or paste a docker run command."), oops) : Stacked(16, oops, Fields(one));
    }

    private StackPanel Fields(ComposeService s)
    {
        var name = s.Name; // follows renames
        var f = new StackPanel { Spacing = 16 };

        var (nameErr, containerErr, imageErr, restartErr) = (Error(), Error(), Error(), Error());
        var chip = _names.Children.OfType<Button>().First(b => (string)b.Content == s.Name);
        // Two names that are the same stay the same. Decided here rather than at each key, or typing past a match would join them.
        var together = s.ContainerName == s.Name && !s.Locked.Contains("container_name");
        var containerBox = Box(s.ContainerName, "Docker makes one up", v => { if (Try(x => x with { Compose = x.Compose.SetContainerName(name, v.Trim()) }, containerErr)) together = v.Trim() == name; });
        containerBox.IsEnabled = !s.Locked.Contains("container_name");
        ToolTipService.SetToolTip(containerBox, "What docker ps and docker logs call it. Leave it empty unless you want a fixed name.");
        var nameBox = Box(name, "e.g. jellyfin", v =>
        {
            if (!Try(x => x with { Compose = x.Compose.Rename(name, v.Trim(), together) }, nameErr)) return;
            _d.Selected = name = v.Trim();
            chip.Content = name;
            if (together) containerBox.Text = name;
        });
        ToolTipService.SetToolTip(nameBox, "Its name in the compose file, and the address the stack's other containers reach it at.");
        var imageBox = Box(s.Image, "e.g. jellyfin/jellyfin:latest", v => Try(x => x with { Compose = x.Compose.Set(name, "image", v.Trim()) }, imageErr));
        var restart = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6) };
        var rules = new List<(string Value, string Label)> { ("", "Never"), ("unless-stopped", "Unless you stop it"), ("always", "Always"), ("on-failure", "After an error") };
        var now = s.Restart == "no" ? "" : s.Restart;
        if (rules.All(r => r.Value != now)) rules.Add((now, now));
        foreach (var r in rules) restart.Items.Add(r.Label);
        restart.SelectedIndex = rules.FindIndex(r => r.Value == now);
        restart.SelectionChanged += (_, _) => Try(x => x with { Compose = x.Compose.Set(name, "restart", rules[restart.SelectedIndex].Value) }, restartErr);
        imageBox.IsEnabled = !s.Locked.Contains("image");
        restart.IsEnabled = !s.Locked.Contains("restart");
        f.Children.Add(Columns(1, 1, Field("Service name", nameBox, nameErr), Field("Container name (optional)", containerBox, containerErr)));
        f.Children.Add(Columns(1, 1, Field("Image", imageBox, imageErr), Field("Restart it", restart, restartErr)));

        f.Children.Add(Rows("Ports", "Port on your network", "Port in the container", "8080", "80", s.Ports, s.Locked.Contains("ports"), "Add a port",
            (i, a, b) => x => x with { Compose = x.Compose.SetPort(name, i, a, b) }, i => x => x with { Compose = x.Compose.Remove(name, "ports", i) }, (a, b) => b.Trim().Length > 0));
        f.Children.Add(Rows("Storage", "Volume name, or folder on the machine", "Where the container sees it", "config", "/config", s.Volumes, s.Locked.Contains("volumes"), "Add storage",
            (i, a, b) => x => x with { Compose = x.Compose.SetVolume(name, i, a, b) }, i => x => x with { Compose = x.Compose.Remove(name, "volumes", i) }, (a, b) => b.Trim().Length > 1));
        f.Children.Add(Rows("Settings", "Name", "Value", "TZ", "Europe/London", s.Settings, s.Locked.Contains("environment"), "Add a setting",
            (i, a, b) => x => x.SetSetting(name, i, a, b), i => x => x.RemoveSetting(name, i), (a, b) => a.Trim().Length > 0, settings: true));

        var others = _d.Files.Compose.Services.Where(o => o.Name != s.Name).ToList();
        if (others.Count > 0)
        {
            var err = Error();
            var picks = new WrapPanel();
            foreach (var o in others)
            {
                var b = new Button { Content = o.Name, Style = Ui.Style("PdcChip"), IsEnabled = !s.Locked.Contains("depends_on") };
                var on = s.After.Contains(o.Name);
                Ui.Highlight(b, on);
                b.Click += (_, _) => { if (Try(x => x with { Compose = x.Compose.SetAfter(name, o.Name, !on) }, err)) { on = !on; Ui.Highlight(b, on); } };
                picks.Children.Add(b);
            }
            f.Children.Add(Field("Start it after", picks, err));
        }
        if (s.Extra.Count > 0) f.Children.Add(Ui.Label($"Also in the YAML, and left as it is: {string.Join(", ", s.Extra)}.", 12));
        if (others.Count > 0)
        {
            var err = Error();
            f.Children.Add(Stacked(4, Ui.Button($"Remove {s.Name} from the stack", () => { if (Try(x => x with { Compose = x.Compose.RemoveService(name) }, err)) { Form(); Mark(true); } return Task.CompletedTask; }, danger: true), err));
        }
        return f;
    }

    /// <summary>A list of pairs. A new line joins the file once enough of it is filled in.</summary>
    private StackPanel Rows(string title, string left, string right, string hintA, string hintB, IReadOnlyList<ComposeRow> rows, bool locked, string add,
        Func<int, string, string, Func<StackFiles, StackFiles>> set, Func<int, Func<StackFiles, StackFiles>> remove, Func<string, string, bool> enough, bool settings = false)
    {
        var err = Error();
        var list = new StackPanel { Spacing = 6 };
        var count = rows.Count;
        var heads = Line(Ui.Label(left, 12), Ui.Label(right, 12), null);
        heads.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;

        static Grid Line(FrameworkElement a, FrameworkElement b, FrameworkElement? c)
        {
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            Put(g, 0, a);
            Put(g, 1, b);
            if (c is not null) Put(g, 2, c);
            return g;
        }

        void AddRow(int index, string a, string b, bool fixedRow)
        {
            var err1 = err;
            string secretBefore = a;
            void Apply()
            {
                if (index < 0 && !enough(a, b)) return;
                if (Try(set(index, a, b), err1) && index < 0) index = count++;
            }
            var first = Box(a, hintA, v => { a = v; Apply(); });
            void Typed(string v) { b = v; Apply(); }
            Control second = settings && StackFiles.IsSecret(a) && !fixedRow ? SecretBox(b, Typed) : Box(b, hintB, Typed);
            // A name that has become a password's: hide what's typed after it.
            if (settings) first.LostFocus += (_, _) => { if (index >= 0 && _wrong.Count == 0 && StackFiles.IsSecret(a) != StackFiles.IsSecret(secretBefore)) Form(); };
            if (fixedRow) { first.IsEnabled = false; second.IsEnabled = false; }
            var x = new Button { Content = new FontIcon { Glyph = "\uE711", FontSize = 11 }, Style = Ui.Style("PdcButton"), Padding = new Thickness(8, 7, 8, 7), IsEnabled = !locked };
            ToolTipService.SetToolTip(x, "Remove");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(x, a.Length > 0 ? $"Remove {a}" : "Remove");
            Grid? line = null;
            x.Click += (_, _) => { if (index < 0) { list.Children.Remove(line); _wrong.Remove(err1); err1.Visibility = Visibility.Collapsed; Problems(); } else if (Try(remove(index), err1)) Form(); };
            line = Line(first, second, x);
            list.Children.Add(line);
        }

        for (var i = 0; i < rows.Count; i++) AddRow(i, rows[i].A, settings ? _d.Files.Shown(rows[i]) : rows[i].B, rows[i].Locked || locked);
        var more = Go(add, () => { heads.Visibility = Visibility.Visible; AddRow(-1, "", "", false); }, 12);
        more.HorizontalAlignment = HorizontalAlignment.Left;
        var s = Stacked(6, Ui.Strong(title, 13), heads, list, err);
        if (!locked) s.Children.Add(more);
        if (locked || rows.Any(r => r.Locked)) s.Children.Add(Ui.Label("Greyed out ones are written in a way only the YAML can change.", 12));
        return s;
    }

    // ---------------------------------------------------------------- docker run

    private async Task PasteAsync()
    {
        var box = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = Mono, FontSize = 12, Height = 190, Width = 560, IsSpellCheckEnabled = false, PlaceholderText = "docker run -d --name uptime-kuma -p 3001:3001 -v uptime-kuma:/app/data louislam/uptime-kuma:1" };
        var said = Ui.Label("Paste the whole command, over as many lines as it has. PDC lists anything it can't carry over.", 12);
        var dlg = Dialogs.Create(_root.XamlRoot, "Paste a docker run command", Stacked(10, box, said), "Add to stack");
        dlg.Resources["ContentDialogMaxWidth"] = 720.0;
        dlg.DefaultButton = ContentDialogButton.None; // Enter is for new lines
        dlg.IsPrimaryButtonEnabled = false;
        (ComposeDraft Draft, IReadOnlyList<string> Missed)? got = null;
        box.TextChanged += (_, _) =>
        {
            try
            {
                got = DockerRun.Parse(Ui.Lines(box.Text));
                said.Text = $"Adds {got.Value.Draft.Name}." + (got.Value.Missed.Count > 0 ? $" Can't carry over: {string.Join(", ", got.Value.Missed)}." : " Everything in it can be carried over.");
            }
            catch (ComposeException ex) { got = null; said.Text = box.Text.Trim().Length == 0 ? "" : ex.Message; }
            dlg.IsPrimaryButtonEnabled = got is not null;
        };
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || got is not { } g) return;
        Settle();
        if (_d.Broken is not null) throw new ComposeException("Fix the mistake in the YAML first.");
        _d.Add(g.Draft, g.Missed);
        if (_d.Hash is null && _d.Name.Length == 0) _d.Name = g.Draft.Name.ToLowerInvariant().Replace('.', '-');
        ShowFiles();
        Form();
        Problems();
        Edited?.Invoke();
    }
}

internal static class Also_
{
    public static T Also<T>(this T x, Action<T> act) { act(x); return x; }
}
