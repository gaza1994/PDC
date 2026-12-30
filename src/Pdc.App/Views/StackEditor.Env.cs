using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>The .env tab: a row for each value, or the file as text.</summary>
internal sealed partial class StackEditor
{
    private readonly StackPanel _envRows = new() { Spacing = 6 };
    private ScrollViewer _envScroll = null!;
    private readonly Button _asRows = new() { Content = "Rows", Style = Ui.Style("PdcChip") }, _asText = new() { Content = "Text", Style = Ui.Style("PdcChip") };
    private readonly Dictionary<string, StackPanel> _uses = [];

    private void BuildEnvPane()
    {
        var bar = new Grid { Margin = new Thickness(10, 8, 10, 0) };
        bar.Children.Add(Buttons(_asRows, _asText));
        var right = Buttons(Ui.Button("Paste…", PasteEnvAsync, tip: "Add the contents of a .env file"), Ui.Button("Import…", ImportEnvAsync, tip: "Add the values from a .env file on this PC"));
        right.HorizontalAlignment = HorizontalAlignment.Right;
        bar.Children.Add(right);
        _envPane.Children.Add(bar);
        _envScroll = new ScrollViewer { Content = Stacked(12, _envRows, Ui.Label("Compose fills these in wherever the compose file says ${NAME}. On the Docker machine this file is plain text, readable only by PDC's user there and by root.", 12)), Padding = new Thickness(14, 8, 18, 14), MaxHeight = 590 };
        Grid.SetRow(_envScroll, 1);
        Grid.SetRow(_env, 1);
        _envPane.Children.Add(_envScroll);
        _envPane.Children.Add(_env);
        _asRows.Click += (_, _) => EnvAs(text: false);
        _asText.Click += (_, _) => EnvAs(text: true);
        EnvAs(text: false);
        EnvRows();
    }

    private void EnvAs(bool text)
    {
        if (_typed is { IsRunning: true }) Settle();
        _envScroll.Visibility = text ? Visibility.Collapsed : Visibility.Visible;
        _env.Visibility = text ? Visibility.Visible : Visibility.Collapsed;
        Ui.Highlight(_asRows, !text);
        Ui.Highlight(_asText, text);
    }

    /// <summary>Takes a change made in a row, without redrawing the rows under the cursor.</summary>
    private void SetEnv(EnvFile env)
    {
        _d.Files = _d.Files with { Env = env };
        _envShown = env.Text;
        _env.Text = env.Text;
        if (_d.Broken is null) Form();
        EnvUse();
        Problems();
        Edited?.Invoke();
    }

    private void EnvRows()
    {
        _envRows.Children.Clear();
        _uses.Clear();
        var values = _d.Files.Env.Values;
        if (values.Count > 0) _envRows.Children.Add(EnvLine(Ui.Label("Name", 12), Ui.Label("Value", 12), null));
        else _envRows.Children.Add(Ui.Label("Nothing here yet. Passwords you type in the builder are kept here."));
        foreach (var (n, v) in values) AddEnvRow(n, v);
        var add = Go("Add a value", () => AddEnvRow("", "", focus: true), 12);
        add.HorizontalAlignment = HorizontalAlignment.Left;
        _envRows.Children.Add(add);
        EnvUse();
    }

    private static Grid EnvLine(FrameworkElement a, FrameworkElement b, FrameworkElement? c)
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        Put(g, 0, a);
        Put(g, 1, b);
        if (c is not null) Put(g, 2, c);
        return g;
    }

    private void AddEnvRow(string name, string value, bool focus = false)
    {
        var saved = name; // what it's called in the file, or "" while it isn't there
        var error = Error();
        var use = new StackPanel();
        var row = Stacked(4);

        void Named(string typed)
        {
            typed = typed.Trim();
            var env = _d.Files.Env;
            var why = typed.Length == 0 && saved.Length == 0 ? null
                : !EnvFile.IsName(typed) ? "A name uses letters, numbers and _, and doesn't start with a number."
                : typed != saved && env.Get(typed) is not null ? $"{typed} is already there."
                : null;
            error.Text = why ?? "";
            error.Visibility = why is null ? Visibility.Collapsed : Visibility.Visible;
            if (why is null) _wrong.Remove(error); else _wrong.Add(error);
            if (why is not null || typed == saved || typed.Length == 0) { Problems(); return; }
            _uses.Remove(saved);
            _uses[typed] = use;
            env = saved.Length == 0 ? env.Set(typed, value) : env.Rename(saved, typed);
            saved = typed;
            SetEnv(env);
        }

        var first = Box(name, "e.g. DB_PASSWORD", Named);
        FrameworkElement Second()
        {
            if (!StackFiles.IsSecret(saved)) return Box(value, "value", v => { value = v; if (saved.Length > 0) SetEnv(_d.Files.Env.Set(saved, v)); });
            var p = new PasswordBox { Password = value, CornerRadius = new CornerRadius(6), PasswordRevealMode = PasswordRevealMode.Peek };
            p.PasswordChanged += (_, _) => { if (p.Password != value) { value = p.Password; SetEnv(_d.Files.Env.Set(saved, value)); } };
            return p;
        }
        var remove = new Button { Content = new FontIcon { Glyph = "\uE711", FontSize = 11 }, Style = Ui.Style("PdcButton"), Padding = new Thickness(8, 7, 8, 7) };
        ToolTipService.SetToolTip(remove, "Remove");
        remove.Click += (_, _) =>
        {
            _wrong.Remove(error);
            _envRows.Children.Remove(row);
            _uses.Remove(saved);
            if (saved.Length > 0) SetEnv(_d.Files.Env.Remove(saved)); else Problems();
        };
        var line = EnvLine(first, Second(), remove);
        // A name that has become a password's: hide what's typed next to it.
        first.LostFocus += (_, _) =>
        {
            if (StackFiles.IsSecret(saved) == line.Children.OfType<PasswordBox>().Any()) return;
            line.Children.RemoveAt(1);
            var s = Second();
            Grid.SetColumn(s, 1);
            line.Children.Insert(1, s);
        };
        foreach (var e in new UIElement[] { line, error, use }) row.Children.Add(e);
        if (name.Length > 0) _uses[name] = use;
        // Before "Add a value", which is last once the list is drawn.
        if (focus) { _envRows.Children.Insert(_envRows.Children.Count - 1, row); first.Loaded += (_, _) => first.Focus(FocusState.Programmatic); }
        else _envRows.Children.Add(row);
    }

    /// <summary>Says which values no container gets, with a way to pass them on.</summary>
    private void EnvUse()
    {
        var unused = _d.Broken is null ? _d.Files.Unused() : [];
        foreach (var (name, box) in _uses)
        {
            var none = unused.Contains(name);
            if (none == box.Children.Count > 0) continue;
            box.Children.Clear();
            if (!none) continue;
            var line = new WrapPanel();
            var said = Ui.Label("No container gets this yet. Pass it to:", 12);
            said.Margin = new Thickness(0, 0, 8, 0);
            line.Children.Add(said);
            foreach (var s in _d.Files.Compose.Services)
            {
                var service = s.Name;
                var go = Go(service, () =>
                {
                    try { _d.Files = _d.Files.Give(service, name); }
                    catch (ComposeException ex) { AppState.Current.Error(service, ex.Message); return; }
                    _d.Selected = service;
                    ShowFiles();
                    Form();
                    EnvUse();
                    Problems();
                    Edited?.Invoke();
                }, 12);
                go.Margin = new Thickness(0, 0, 10, 0);
                line.Children.Add(go);
            }
            box.Children.Add(line);
        }
    }

    private void MergeEnv(string text)
    {
        var more = new EnvFile(Ui.Lines(text));
        if (more.Values.Count == 0) throw new InvalidOperationException("There are no NAME=value lines in it.");
        Settle();
        var changed = more.Values.Count(v => _d.Files.Env.Get(v.Name) is { } was && was != v.Value);
        SetEnv(_d.Files.Env.Merge(more));
        EnvRows();
        AppState.Current.Info(".env", $"Added {more.Values.Count} value{(more.Values.Count == 1 ? "" : "s")}" + (changed > 0 ? $", replacing {changed} that {(changed == 1 ? "was" : "were")} different" : ""));
    }

    private async Task PasteEnvAsync()
    {
        var box = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = Mono, FontSize = 12, Height = 220, Width = 560, IsSpellCheckEnabled = false, PlaceholderText = "DB_USER=app\nDB_PASSWORD=…" };
        var said = Ui.Label("One NAME=value on each line. Names that are already there take the new value.", 12);
        var dlg = Dialogs.Create(_root.XamlRoot, "Paste a .env file", Stacked(10, box, said), "Add");
        dlg.Resources["ContentDialogMaxWidth"] = 720.0;
        dlg.DefaultButton = ContentDialogButton.None; // Enter is for new lines
        dlg.IsPrimaryButtonEnabled = false;
        box.TextChanged += (_, _) =>
        {
            var n = new EnvFile(Ui.Lines(box.Text)).Values.Count;
            dlg.IsPrimaryButtonEnabled = n > 0;
            said.Text = n > 0 ? $"{n} value{(n == 1 ? "" : "s")}. Names that are already there take the new value." : "One NAME=value on each line.";
        };
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        if (await dlg.ShowAsync() == ContentDialogResult.Primary) MergeEnv(box.Text);
    }

    private async Task ImportEnvAsync()
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow!));
        picker.FileTypeFilter.Add("*");
        if (await picker.PickSingleFileAsync() is not { } file) return;
        if (new FileInfo(file.Path).Length > 1_000_000) throw new InvalidOperationException($"{file.Name} is too big to be a .env file.");
        MergeEnv(await System.IO.File.ReadAllTextAsync(file.Path));
    }
}
