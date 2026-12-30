using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>The form for one container on its own: a new one, or changing one that's there.</summary>
internal static class ContainerDialog
{
    public static async Task NewAsync(XamlRoot root, DockerService docker, string image = "")
    {
        var form = ContainerForm.Empty with { Image = image };
        string? problem = null;
        while (await ShowAsync(root, docker, form, null, problem) is { } f)
        {
            try
            {
                await WithOutputAsync(root, $"Starting {(f.Name.Length > 0 ? f.Name : f.Image)}", say => docker.ChangeAsync(_ => docker.Jobs!.StartNewAsync(f, say)));
                AppState.Current.Info("Docker", $"{(f.Name.Length > 0 ? f.Name : f.Image)} is started.");
                if (f.Name.Length > 0) App.MainWindow?.Navigate("container", f.Name);
                return;
            }
            // What was typed isn't lost: it opens again, saying what went wrong.
            catch (Exception ex) { (form, problem) = (f, ex.Message); }
        }
    }

    /// <summary>Returns its name afterwards, or null if nothing changed.</summary>
    public static async Task<string?> ChangeAsync(XamlRoot root, DockerService docker, DockerContainer c)
    {
        var was = await docker.Session!.Client.FormAsync(c.Id);
        var form = was;
        string? problem = null;
        while (await ShowAsync(root, docker, form, c, problem) is { } f)
        {
            try
            {
                await WithOutputAsync(root, $"Changing {c.Name}", say => docker.ReplaceAsync(c, f, say));
                AppState.Current.Info(c.Name, "Changed.");
                return f.Name.Length > 0 ? f.Name : c.Name;
            }
            catch (Exception ex) { (form, problem) = (f, ex.Message); }
        }
        return null;
    }

    private static async Task<ContainerForm?> ShowAsync(XamlRoot root, DockerService docker, ContainerForm form, DockerContainer? existing, string? problem)
    {
        // A stopped container holds no port, so only running ones count.
        var taken = docker.Containers.Where(x => x.IsRunning && x.Id != existing?.Id).SelectMany(x => x.Ports.Where(p => p.IsTcp).Select(p => (p.Public, x.Name))).GroupBy(p => p.Public).ToDictionary(g => g.Key, g => g.First().Name);
        var names = docker.Containers.Where(x => x.Id != existing?.Id).Select(x => x.Name).ToHashSet();
        var body = new StackPanel { Spacing = 16, Padding = new Thickness(0, 0, 18, 4) };
        var said = Ui.Label("", 12);
        var dlg = Dialogs.Create(root, existing is null ? "New container" : $"Change {existing.Name}", Stacked(10, new ScrollViewer { Content = body, Width = 600, MaxHeight = 520 }, said), existing is null ? "Start it" : "Change it");
        dlg.Resources["ContentDialogMaxWidth"] = 760.0;
        dlg.Resources["ContentDialogMaxHeight"] = 860.0;
        dlg.DefaultButton = ContentDialogButton.None;
        IReadOnlyList<string> missed = [];

        void Check()
        {
            var bad = form.Problems(taken).ToList();
            if (names.Contains(form.Name)) bad.Add($"There's already a container called {form.Name}");
            dlg.IsPrimaryButtonEnabled = bad.Count == 0;
            // An empty form isn't a mistake.
            said.Text = form.Image.Length == 0 && bad.Count == 1 ? "" : string.Join("\n", bad.Select(b => b + "."));
            said.Foreground = Ui.Brush("PdcDangerBrush");
            said.Visibility = said.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void Draw()
        {
            body.Children.Clear();
            if (problem is not null) body.Children.Add(Notice("PdcDangerBrush", existing is null ? "It didn't start" : "It wasn't changed", problem));
            if (existing is null) body.Children.Add(Paste(d => { (form, missed, problem) = (ContainerForm.From(d.Draft), d.Missed, null); Draw(); }));
            else body.Children.Add(Ui.Label("PDC swaps it for a new one with these settings, and puts the old one back if that doesn't start. Volumes and folders are kept. Anything else it saved inside itself is lost.", 12));
            if (missed.Count > 0) body.Children.Add(Notice("PdcLxcBrush", "Left out of the command", string.Join(", ", missed)));
            if (form.Rest is { } rest) body.Children.Add(Ui.Label($"Also kept from the command: {string.Join(", ", rest.Keys.Select(k => k.Key.Replace('_', ' ')))}.", 12));

            var two = Columns(1, 1, Field("Image", Box(form.Image, "nginx:1.29", v => { form = form with { Image = v.Trim() }; Check(); })),
                Field(existing is null ? "Name (Docker makes one up if it's empty)" : "Name", Box(form.Name, "web", v => { form = form with { Name = v.Trim() }; Check(); })));
            var restarts = new List<(string, string)> { ("unless-stopped", "Unless you stop it"), ("always", "Always"), ("on-failure", "After an error"), ("", "Never") };
            if (restarts.All(r => r.Item1 != form.Restart)) restarts.Add((form.Restart, form.Restart));
            var nets = new List<(string, string)> { ("", "Docker's default") };
            nets.AddRange((docker.Things?.Networks ?? []).Where(n => !n.BuiltIn).Select(n => (n.Name, n.Name)));
            nets.Add(("host", "The machine's own (host)"));
            nets.Add(("none", "None"));
            if (nets.All(n => n.Item1 != form.Network)) nets.Add((form.Network, form.Network));
            var choices = Columns(1, 1, Field("Restarts", Choice(restarts, form.Restart, v => { form = form with { Restart = v }; Check(); })), Field("Network", Choice(nets, form.Network, v => { form = form with { Network = v }; Check(); })));
            body.Children.Add(two);
            body.Children.Add(choices);
            body.Children.Add(Rows("Ports", "On the machine", "In the container", "8080", "80", form.Ports, "Add a port", l => { form = form with { Ports = l }; Check(); }));
            body.Children.Add(Rows("Storage", "Volume or folder", "In the container", "app-data or /srv/files", "/data", form.Volumes, "Add storage", l => { form = form with { Volumes = l }; Check(); }));
            body.Children.Add(Rows("Settings (environment variables)", "Name", "Value", "TZ", "Europe/London", form.Settings, "Add a setting", l => { form = form with { Settings = l }; Check(); }, settings: true));
            Check();
        }
        Draw();
        return await dlg.ShowAsync() == ContentDialogResult.Primary ? form : null;
    }

    private static StackPanel Field(string label, UIElement input) => Stacked(5, Ui.Label(label, 12), input);

    private static TextBox Box(string text, string hint, Action<string> changed)
    {
        var b = new TextBox { Text = text, PlaceholderText = hint, PlaceholderForeground = Ui.Brush("PdcTextTertiaryBrush"), CornerRadius = new CornerRadius(6), IsSpellCheckEnabled = false };
        var was = text;
        b.TextChanged += (_, _) => { if (b.Text != was) changed(was = b.Text); };
        return b;
    }

    private static ComboBox Choice(IEnumerable<(string Value, string Label)> items, string now, Action<string> changed)
    {
        var c = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6) };
        foreach (var (v, l) in items) c.Items.Add(new ComboBoxItem { Content = l, Tag = v });
        c.SelectedItem = c.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == now);
        c.SelectionChanged += (_, _) => { if (c.SelectedItem is ComboBoxItem i) changed((string)i.Tag); };
        return c;
    }

    /// <summary>Fills in the form from a command. It opens in place, because only one box can show at a time.</summary>
    private static StackPanel Paste(Action<(ComposeDraft Draft, IReadOnlyList<string> Missed)> use)
    {
        var box = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = Mono, FontSize = 12, Height = 100, IsSpellCheckEnabled = false, Visibility = Visibility.Collapsed, PlaceholderText = "docker run -d --name uptime-kuma -p 3001:3001 louislam/uptime-kuma:1" };
        var err = Ui.Label("", 12);
        err.Visibility = Visibility.Collapsed;
        Button? go = null;
        go = Ui.Button("Paste docker run…", () =>
        {
            if (box.Visibility == Visibility.Collapsed) { box.Visibility = Visibility.Visible; go!.Content = "Fill in the form"; box.Focus(FocusState.Programmatic); return Task.CompletedTask; }
            try { use(DockerRun.Parse(Ui.Lines(box.Text))); }
            catch (ComposeException ex) { err.Text = ex.Message; err.Visibility = Visibility.Visible; }
            return Task.CompletedTask;
        });
        go.HorizontalAlignment = HorizontalAlignment.Left;
        return Stacked(8, box, err, go);
    }

    private static StackPanel Rows(string title, string left, string right, string hintA, string hintB, IReadOnlyList<(string A, string B)> start, string add, Action<IReadOnlyList<(string, string)>> changed, bool settings = false)
    {
        var rows = start.Select(r => new[] { r.A, r.B }).ToList();
        var list = new StackPanel { Spacing = 6 };
        void Tell() => changed(rows.Where(r => r[0].Trim().Length + r[1].Trim().Length > 0).Select(r => (r[0].Trim(), settings ? r[1] : r[1].Trim())).ToList());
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
        var heads = Line(Ui.Label(left, 12), Ui.Label(right, 12), null);
        void Heads() => heads.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        void AddRow(string[] r)
        {
            FrameworkElement second;
            if (settings && StackFiles.IsSecret(r[0]))
            {
                var p = new PasswordBox { Password = r[1], CornerRadius = new CornerRadius(6), PasswordRevealMode = PasswordRevealMode.Peek };
                p.PasswordChanged += (_, _) => { if (p.Password != r[1]) { r[1] = p.Password; Tell(); } };
                second = p;
            }
            else second = Box(r[1], hintB, v => { r[1] = v; Tell(); });
            var x = new Button { Content = new FontIcon { Glyph = "\uE711", FontSize = 11 }, Style = Ui.Style("PdcButton"), Padding = new Thickness(8, 7, 8, 7) };
            ToolTipService.SetToolTip(x, "Remove");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(x, "Remove");
            var line = Line(Box(r[0], hintA, v => { r[0] = v; Tell(); }), second, x);
            x.Click += (_, _) => { rows.Remove(r); list.Children.Remove(line); Heads(); Tell(); };
            list.Children.Add(line);
        }
        foreach (var r in rows) AddRow(r);
        Heads();
        var more = Go(add, () => { var r = new[] { "", "" }; rows.Add(r); AddRow(r); Heads(); }, 12);
        more.HorizontalAlignment = HorizontalAlignment.Left;
        return Stacked(6, Ui.Strong(title, 13), heads, list, more);
    }
}
