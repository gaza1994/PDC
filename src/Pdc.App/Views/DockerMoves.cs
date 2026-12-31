using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>Exporting and importing stacks and images, and signing in to where private images are kept.</summary>
public static class DockerMoves
{
    private static AppState State => AppState.Current;
    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    // ---------------------------------------------------------------- files

    private static async Task<string?> SaveAsAsync(string name, string kind, string ending)
    {
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = name };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow!));
        picker.FileTypeChoices.Add(kind, [ending]);
        return (await picker.PickSaveFileAsync())?.Path;
    }

    private static async Task<string?> PickAsync(params string[] endings)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow!));
        foreach (var e in endings) picker.FileTypeFilter.Add(e);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    /// <summary>The save box makes an empty file straight away. Not left behind when nothing came of it.</summary>
    private static void DropEmpty(string path)
    {
        try { if (new FileInfo(path) is { Exists: true, Length: 0 }) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* harmless */ }
    }

    /// <summary>A long copy behind a box with a bar. "Hide" lets it carry on. Returns false if it was cancelled.</summary>
    internal static async Task<bool> CopyingAsync(XamlRoot root, string title, Func<Action<CopyProgress>, CancellationToken, Task> work)
    {
        using var cancel = new CancellationTokenSource();
        CopyProgress? now = null;
        var what = Text("Getting ready…");
        var bar = new ProgressBar { IsIndeterminate = true, Width = 460 };
        var much = Ui.Label("", 12);
        var dlg = new ContentDialog
        {
            XamlRoot = root, Title = title, RequestedTheme = ElementTheme.Dark, DefaultButton = ContentDialogButton.None,
            PrimaryButtonText = "Hide", CloseButtonText = "Cancel", Content = Stacked(10, what, bar, much, Ui.Label("If you hide this, it carries on. Closing PDC stops it.", 12)),
        };
        var tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        tick.Tick += (_, _) =>
        {
            if (now is not { } p || cancel.IsCancellationRequested) return;
            what.Text = p.What + "…";
            bar.IsIndeterminate = p.Total == 0;
            if (p.Total > 0) bar.Value = 100.0 * p.Done / p.Total;
            much.Text = p.Done == 0 ? "" : p.Total > p.Done ? $"{Fmt.Bytes(p.Done)} of about {Fmt.Bytes(p.Total)}" : Fmt.Bytes(p.Done);
        };
        tick.Start();
        var job = Task.Run(() => work(p => now = p, cancel.Token));
        try
        {
            if (await Dialogs.BesideAsync(dlg, job) is { } pressed && pressed != ContentDialogResult.Primary) cancel.Cancel();
            await job;
            return true;
        }
        catch (OperationCanceledException) { return false; }
        finally { tick.Stop(); }
    }

    // ---------------------------------------------------------------- export a stack

    public static async Task ExportStackAsync(XamlRoot root, DockerService docker, DockerStack s)
    {
        var (ok, found) = await Dialogs.WhileCheckingAsync(root, $"Export {s.Name}", "Finding out what it uses…", async stop =>
        {
            // Only for show, and measuring a lot of data takes minutes.
            var measuring = docker.VolumeSizesAsync();
            IReadOnlyDictionary<string, long>? sizes = null;
            if (await Task.WhenAny(measuring, Task.Delay(15000, stop)) == measuring && measuring.IsCompletedSuccessfully) sizes = await measuring;
            else _ = measuring.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            return (Plan: await docker.PlanExportAsync(s, sizes ?? new Dictionary<string, long>()), Files: await docker.Stacks!.ReadAsync(s), Measured: sizes is not null);
        });
        if (!ok) return;
        var (plan, files, measured) = found;

        var body = new StackPanel { Spacing = 12, Width = 500 };
        body.Children.Add(Wrapped($"Saves {s.Name} to one file on this PC: its compose file"
            + (plan.Images.Count > 0 ? $" and {Count(plan.Images.Count, "image")} (about {Fmt.Bytes(plan.Images.DistinctBy(i => i.Id).Sum(i => i.Size))})" : "") + ". Import it on any Docker machine in PDC."));
        var data = new CheckBox { Content = "Include its data" + (measured ? $" ({Fmt.Bytes(plan.Volumes.Sum(v => v.Size))})" : ", which may be a lot") };
        if (plan.Volumes.Count > 0)
            body.Children.Add(Explained(data, $"{string.Join(", ", plan.Volumes.Select(v => v.Name))}. "
                + (s.Running > 0 ? "The stack stops while this is copied, then starts again." : "") + " Without it, the copy starts empty."));
        var env = new CheckBox { Content = "Include its .env" };
        if (files.Env.Trim().Length > 0) body.Children.Add(Explained(env, "It usually holds passwords, and anyone with the file could read them. Without it you fill them in again when importing."));
        if (plan.Missing.Count > 0) body.Children.Add(Listed("These images aren't on this machine, so they're downloaded where it's imported", plan.Missing));
        if (plan.LeftOut.Count > 0) body.Children.Add(Listed("Not included. Move these yourself if you need them", plan.LeftOut));
        var dlg = Dialogs.Create(root, $"Export {s.Name}", new ScrollViewer { Content = body, MaxHeight = 460, Padding = new Thickness(0, 0, 18, 0) }, "Choose where…");
        dlg.Resources["ContentDialogMaxWidth"] = 640.0;
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        if (await SaveAsAsync($"{s.Name} stack", "PDC stack", ".zip") is not { } path) return;
        var (withEnv, withData) = (env.IsChecked == true, data.IsChecked == true);
        try
        {
            if (await docker.CopyAsync(root, $"Exporting {s.Name}", s.Name, (_, copy, say, ct) => StackPack.ExportAsync(copy, s, files, plan, withEnv, withData, path, say, ct)))
                State.Info("Docker", $"{s.Name} is saved in {Path.GetFileName(path)} ({Fmt.Bytes(new FileInfo(path).Length)})");
        }
        catch (Exception ex) { State.Error($"Exporting {s.Name}", ex.Message); }
        finally { DropEmpty(path); }
    }

    /// <summary>Runs a copy on the page's thread's behalf: the service keeps score there, the bytes move elsewhere.</summary>
    private static async Task<bool> CopyAsync(this DockerService docker, XamlRoot root, string title, string? stack, Func<DockerSession, IDockerCopy, Action<CopyProgress>, CancellationToken, Task> work)
    {
        var done = false;
        await docker.CopyAsync(stack, async (s, copy) => done = await CopyingAsync(root, title, (say, ct) => work(s, copy, say, ct)));
        return done;
    }

    private static StackPanel Explained(CheckBox box, string explain)
    {
        var t = Ui.Label(explain, 12);
        t.TextWrapping = TextWrapping.Wrap;
        t.Margin = new Thickness(28, -4, 0, 0);
        return Stacked(0, box, t);
    }

    private static StackPanel Listed(string title, IEnumerable<string> items) =>
        Stacked(3, Ui.Strong(title + ":", 13), Wrapped(string.Join("\n", items), mono: true));

    // ---------------------------------------------------------------- import a stack

    public static async Task ImportStackAsync(XamlRoot root, DockerService docker)
    {
        if (await PickAsync(".zip") is { } path) await ImportStackAsync(root, docker, path);
    }

    internal static async Task ImportStackAsync(XamlRoot root, DockerService docker, string path)
    {
        var (ok, found) = await Dialogs.WhileCheckingAsync(root, "Import a stack", "Looking at the file…", async _ => (Pack: await Task.Run(() => StackPack.Open(path)), Here: await docker.ArchitectureAsync()));
        if (!ok) return;
        var (pack, here) = found;
        var l = pack.List;

        ComposeFile? compose = null;
        string? broken = null;
        try { compose = ComposeFile.Parse(pack.Compose); }
        catch (ComposeException ex) { broken = $"Its compose file has a mistake in it: {ex.Message}"; }
        // Left out when it was exported: the names are there to be filled in.
        var env = l.HasEnv ? pack.Env : string.Concat(l.EnvNames.Select(n => $"{n}=change-me\n"));

        var name = new TextBox { Header = "What to call it", Text = DockerStacks.IsName(l.Name) ? l.Name : "", CornerRadius = new CornerRadius(6), IsSpellCheckEnabled = false };
        var problem = Ui.Label("", 12);
        problem.Foreground = Ui.Brush("PdcDangerBrush");
        problem.TextWrapping = TextWrapping.Wrap;

        // What would stop it from starting. It's still imported, and can be put right on its page.
        var stops = new List<string>();
        if (broken is not null) stops.Add(broken);
        if (!l.HasEnv && l.EnvNames.Count > 0) stops.Add($"Its .env was left out, so fill these in again: {string.Join(", ", l.EnvNames)}.");
        if (compose is not null)
        {
            var taken = new Dictionary<int, string>();
            foreach (var c in docker.Containers.Where(c => c.IsRunning)) foreach (var p in c.Ports.Where(p => p.IsTcp)) taken.TryAdd(p.Public, c.Name);
            stops.AddRange(new StackFiles(compose, new EnvFile(env)).Problems(taken).Select(p => p + "."));
            stops.AddRange(compose.Services.Where(s => s.ContainerName.Length > 0 && docker.Containers.Any(c => c.Name == s.ContainerName)).Select(s => $"There's already a container called {s.ContainerName}."));
        }
        var notes = new List<string>();
        if (l.Images.Count > 0 && here.Length > 0 && l.Architecture.Length > 0 && here != l.Architecture) notes.Add($"It comes from a machine with another kind of processor ({l.Architecture}, this one is {here}), so its images probably won't run here.");
        if (l.Images.Where(i => docker.Things?.Images.Any(h => h.Reference == i.Name && h.Id != i.Id) == true).Select(i => i.Name).ToList() is { Count: > 0 } other) notes.Add($"This machine has a different version of {string.Join(", ", other)}. The one in the file takes over the name. Containers already running aren't affected until they're next updated or changed.");
        if (docker.Session?.Latest?.Machine is { } u && (u.DiskTotalKb - u.DiskUsedKb) * 1024 < pack.Unpacked) notes.Add($"It needs up to {Fmt.Bytes(pack.Unpacked)}, and this machine has {Fmt.Bytes((u.DiskTotalKb - u.DiskUsedKb) * 1024)} free.");

        var body = new StackPanel { Spacing = 12, Width = 500 };
        body.Children.Add(Stacked(4, name, problem));
        body.Children.Add(Facts(
            ("Exported", Text(l.Made.LocalDateTime.ToString("d MMM yyyy, HH:mm"))),
            ("Containers", Wrapped(compose is null ? "–" : string.Join(", ", compose.Services.Select(s => s.Name)))),
            ("Images", Wrapped(l.Images.Count == 0 ? "None, they're downloaded" : string.Join("\n", l.Images.Select(i => $"{i.Name}  ({Fmt.Bytes(i.Size)})")))),
            ("Data", Wrapped(l.Volumes.Count == 0 ? "None, it starts empty" : string.Join("\n", l.Volumes.Select(v => $"{v.Key}  ({Fmt.Bytes(v.Size)})"))))));
        if (l.LeftOut.Count > 0) body.Children.Add(Listed("Used by the stack but not in the file", l.LeftOut));
        foreach (var n in notes) body.Children.Add(Notice("PdcLxcBrush", "Before you import it", n));
        if (stops.Count > 0) body.Children.Add(Notice("PdcLxcBrush", "It will be imported but not started", string.Join("\n", stops)));
        body.Children.Add(Ui.Label("Only import files from someone you trust. A stack can do anything on the Docker machine.", 12));
        var dlg = Dialogs.Create(root, "Import a stack", new ScrollViewer { Content = body, MaxHeight = 500, Padding = new Thickness(0, 0, 18, 0) }, stops.Count > 0 ? "Import" : "Import and start");
        dlg.Resources["ContentDialogMaxWidth"] = 640.0;
        void Check()
        {
            var n = name.Text.Trim();
            var clash = l.Volumes.Select(v => v.For(n)).Where(v => docker.Things?.Volumes.Any(h => h.Name == v) == true).ToList();
            problem.Text = !DockerStacks.IsName(n) ? "Small letters, numbers, - and _ only."
                : docker.AllStacks.Any(s => s.Name == n) ? $"There's already a stack called {n}. Give this one another name."
                : clash.Count == 0 ? ""
                : l.Volumes.Any(v => v.Fixed && clash.Contains(v.Name)) ? $"This machine already has the volume {clash[0]}, and the stack always uses that name. PDC won't write over it. Export it without its data instead."
                : $"This machine already has the volume {clash[0]}, and PDC won't write over it. Give the stack another name.";
            problem.Visibility = problem.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            dlg.IsPrimaryButtonEnabled = problem.Text.Length == 0;
        }
        name.TextChanged += (_, _) => Check();
        Check();
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var called = name.Text.Trim();
        var start = stops.Count == 0;
        var stack = new DockerStack(called, $"{DockerStacks.Root}/{called}", "compose.yaml", []);
        var isSaved = false;
        try
        {
            var stacks = docker.Stacks!;
            var done = await docker.CopyAsync(root, $"Importing {called}", called, (_, copy, say, ct) => StackPack.ImportAsync(copy, pack, called,
                saved => stacks.DeployAsync(stack, pack.Compose, env, null, line =>
                {
                    if (line == "Saved.") { isSaved = true; saved(); }
                    else say(new(line, 0, 0));
                }, andStart: start, ct: ct), say, ct));
            if (!done && !isSaved) return;
            if (!done) State.Info("Docker", $"{called} was imported, but you stopped it from starting.");
            else State.Info("Docker", start ? $"{called} is imported and running" : $"{called} is imported. Put its settings right, then deploy it.");
        }
        catch (Exception ex)
        {
            State.Error($"Importing {called}", ex.Message);
            if (!isSaved) return;
            start = false;
        }
        App.MainWindow?.Navigate("stack", called, start ? "summary" : "compose");
    }

    // ---------------------------------------------------------------- images

    public static async Task ExportImageAsync(XamlRoot root, DockerService docker, DockerImage i)
    {
        if (await SaveAsAsync(System.Text.RegularExpressions.Regex.Replace(i.Reference, @"[\\/:*?""<>|]", "-"), "Docker image", ".tar") is not { } path) return;
        try
        {
            if (await docker.CopyAsync(root, $"Exporting {i.Name}", null, (_, copy, say, ct) =>
                    ImageFiles.SaveAsync(copy, [i.Reference], path, n => say(new("Copying the image", n, Math.Max(n, i.Size))), ct)))
                State.Info("Docker", $"{i.Name} is saved in {Path.GetFileName(path)} ({Fmt.Bytes(new FileInfo(path).Length)})");
        }
        finally { DropEmpty(path); }
    }

    public static async Task ImportImageAsync(XamlRoot root, DockerService docker)
    {
        if (await PickAsync(".tar", ".gz", ".tgz") is { } path) await ImportImageAsync(root, docker, path);
    }

    internal static async Task ImportImageAsync(XamlRoot root, DockerService docker, string path)
    {
        var (ok, kind) = await Dialogs.WhileCheckingAsync(root, "Import an image", "Looking at the file…", _ => Task.Run(() => ImageFiles.Look(path)));
        if (!ok) return;
        var why = kind switch
        {
            ImageFiles.Kind.Stack => "That's a ZIP file. If it's a stack exported from PDC, import it on the Stacks tab.",
            ImageFiles.Kind.Container => "That TAR has a container's files in it, not an image. It was probably made with \"docker export\". Use \"docker save\" instead, or Export… in PDC.",
            ImageFiles.Kind.Unknown => "That isn't a TAR file.",
            _ => null,
        };
        if (why is not null) { State.Error("Import an image", why); return; }
        IReadOnlyList<string> loaded = [];
        try
        {
            if (!await docker.CopyAsync(root, "Importing an image", null, async (_, copy, say, ct) =>
                {
                    await using var f = File.OpenRead(path);
                    loaded = await ImageFiles.LoadAsync(copy, f, n => say(new("Loading the image", n, f.Length)), ct);
                })) return;
            State.Info("Docker", loaded.Count == 0 ? "The file is loaded." : $"Loaded {string.Join(", ", loaded)}");
        }
        catch (Exception ex) { State.Error("Import an image", ex.Message); }
    }

    // ---------------------------------------------------------------- registries

    public static async Task RegistriesAsync(XamlRoot root, DockerService docker)
    {
        var list = new StackPanel { Spacing = 2 };
        var where = new ComboBox { Header = "Where", HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6) };
        foreach (var (h, t) in new[] { (Registries.Hub, "Docker Hub"), (Registries.GitHub, "GitHub (ghcr.io)"), ("", "Somewhere else") }) where.Items.Add(new ComboBoxItem { Content = t, Tag = h });
        where.SelectedIndex = 0;
        var address = new TextBox { Header = "Address", PlaceholderText = "registry.example.com", CornerRadius = new CornerRadius(6), Visibility = Visibility.Collapsed };
        var user = new TextBox { Header = "User name", CornerRadius = new CornerRadius(6), IsSpellCheckEnabled = false };
        var token = new PasswordBox { Header = "Access token", CornerRadius = new CornerRadius(6) };
        var help = Ui.Label("", 12);
        help.TextWrapping = TextWrapping.Wrap;
        var problem = Ui.Label("", 12);
        problem.TextWrapping = TextWrapping.Wrap;
        problem.IsTextSelectionEnabled = true;
        problem.Foreground = Ui.Brush("PdcDangerBrush");
        var ring = new ProgressRing { IsActive = false, Width = 18, Height = 18 };

        string Host() => (string)((ComboBoxItem)where.SelectedItem).Tag;
        static string Called(string host) => host switch { Registries.Hub => "Docker Hub", Registries.GitHub => "GitHub", _ => host };
        void List()
        {
            list.Children.Clear();
            foreach (var a in docker.Accounts)
            {
                var g = Row([1.2, 1.4, -1], last: true);
                Put(g, 0, Text(Called(a.Host)));
                Put(g, 1, Text(a.User, "PdcTextSecondaryBrush"));
                Put(g, 2, Ui.Button("Sign out", () => { docker.SignOut(a); List(); return Task.CompletedTask; }));
                list.Children.Add(g);
            }
            if (docker.Accounts.Count == 0) list.Children.Add(Ui.Label("Not signed in anywhere. Public images don't need it."));
        }
        void Help()
        {
            address.Visibility = Host().Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            help.Text = Host() switch
            {
                Registries.Hub => "On hub.docker.com: Account settings, Personal access tokens. \"Read-only\" is enough.",
                Registries.GitHub => "On github.com: Settings, Developer settings, Personal access tokens (classic), with \"read:packages\". The newer fine-grained kind doesn't work here.",
                _ => "A token, or a password if it doesn't have those.",
            };
            problem.Text = "";
        }
        where.SelectionChanged += (_, _) => Help();
        Help();
        List();

        var add = Ui.Button("Sign in", () => Task.CompletedTask, primary: true);
        add.Click += async (_, _) =>
        {
            problem.Text = "";
            var host = Host().Length > 0 ? Host() : Registries.Clean(address.Text);
            if (host is null) { problem.Text = "Fill in its address, like registry.example.com or nas:5000."; return; }
            if (user.Text.Trim().Length == 0 || token.Password.Trim().Length == 0) { problem.Text = "Fill in the user name and the token."; return; }
            add.IsEnabled = false;
            ring.IsActive = true;
            try
            {
                await docker.SignInAsync(host, user.Text.Trim(), token.Password.Trim());
                (user.Text, token.Password, address.Text) = ("", "", "");
                List();
            }
            catch (Exception ex) { problem.Text = $"{Called(host)} didn't accept that: {ex.Message}"; }
            ring.IsActive = false;
            add.IsEnabled = true;
        };
        var body = new StackPanel { Spacing = 12, Width = 480 };
        body.Children.Add(list);
        body.Children.Add(Ui.Strong("Sign in", 14));
        body.Children.Add(where);
        body.Children.Add(address);
        body.Children.Add(Columns(1, 1, user, token));
        body.Children.Add(help);
        body.Children.Add(problem);
        body.Children.Add(Buttons(add, ring));
        body.Children.Add(Ui.Label("Tokens stay in Windows Credential Manager. The Docker machine only has them while it downloads, so commands you type in its shell aren't signed in.", 12));
        foreach (var t in body.Children.OfType<TextBlock>()) t.TextWrapping = TextWrapping.Wrap;
        var dlg = Dialogs.Create(root, "Registries", new ScrollViewer { Content = body, MaxHeight = 520, Padding = new Thickness(0, 0, 18, 0) }, "Done", null);
        dlg.DefaultButton = ContentDialogButton.None;
        dlg.Resources["ContentDialogMaxWidth"] = 620.0;
        await dlg.ShowAsync();
    }
}
