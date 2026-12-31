using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using Pdc.Core.Models;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>Images, volumes and networks.</summary>
public sealed partial class DockerPage
{
    private void ShowThings()
    {
        if (Docker.Things is not { } t)
        {
            _tabHost.Content = Docker.ThingsProblem is { } why ? Notice("PdcDangerBrush", "Couldn't read what's on the machine", why, Ui.Button("Try again", Docker.RefreshThingsAsync)) : Ui.Ring();
            return;
        }
        _tabHost.Content = _tab switch { "images" => Images(t), "volumes" => Volumes(t), _ => Networks(t) };
    }

    private static StackPanel Table(double[] widths, params string[] heads)
    {
        var rows = new StackPanel();
        var head = Row(widths, last: false);
        for (var i = 0; i < heads.Length; i++) Put(head, i, new TextBlock { Text = heads[i], Style = Ui.Style("PdcCaps") });
        rows.Children.Add(head);
        return rows;
    }

    private static StackPanel Right(params UIElement?[] items)
    {
        var s = Buttons(items);
        s.HorizontalAlignment = HorizontalAlignment.Right;
        return s;
    }

    /// <summary>The containers using something, as links.</summary>
    private static FrameworkElement Users(IReadOnlyList<DockerContainer> users)
    {
        if (users.Count == 0) return Text("Nothing", "PdcTextSecondaryBrush");
        if (users.Count == 1) return Go(users[0].Name, () => App.MainWindow?.Navigate("container", users[0].Name));
        var t = Text(string.Join(", ", users.Select(u => u.Name)));
        ToolTipService.SetToolTip(t, t.Text);
        return t;
    }

    private static string Short(string name) => name.Length == 64 && name.All(char.IsAsciiHexDigit) ? name[..12] + "…" : name;

    /// <summary>Deletes several, one by one, and says which wouldn't go.</summary>
    private async Task DeleteAllAsync<T>(IReadOnlyList<T> items, string what, Func<T, string> name, Func<DockerClient, T, Task> delete)
    {
        var failed = new List<string>();
        await Dialogs.WhileWorkingAsync(XamlRoot, "Cleaning up", $"Deleting {items.Count} {what}…", Docker.ChangeAsync(async c =>
        {
            foreach (var i in items)
                try { await delete(c, i); }
                catch (InvalidOperationException ex) { failed.Add($"{name(i)}: {ex.Message}"); }
        }));
        if (failed.Count > 0) _state.Error($"Deleted {items.Count - failed.Count} of {items.Count} {what}", string.Join("\n", failed));
        else _state.Info("Docker", $"Deleted {items.Count} {what}.");
    }

    // ---------------------------------------------------------------- images

    private UIElement Images(DockerThings t)
    {
        double[] widths = [2.6, 0.7, 0.9, 1.7, -1];
        var used = t.Images.ToDictionary(i => i, i => (IReadOnlyList<DockerContainer>)Docker.Containers.Where(c => c.ImageId == i.Id).ToList());
        var unused = t.Images.Where(i => used[i].Count == 0).ToList();
        var rows = Table(widths, "IMAGE", "SIZE", "MADE", "USED BY");
        foreach (var i in t.Images)
        {
            var g = Row(widths, i == t.Images[^1]);
            var name = Text(i.Name, size: 12, mono: true);
            ToolTipService.SetToolTip(name, $"{i.Name}\n{i.Id}");
            Put(g, 0, Marked(name, Docker.HasNewer(i)));
            Put(g, 1, Text(Fmt.Bytes(i.Size)));
            Put(g, 2, Text(i.Created.LocalDateTime.ToString("d MMM yyyy")));
            Put(g, 3, Users(used[i]));
            Put(g, 4, Right(
                i.Reference.Length > 0 ? Ui.Button("Update", () => UpdateImageAsync(i, used[i]), tip: "Fetch the newest version, and move whatever uses it over") : null,
                i.Reference.Length > 0 ? Ui.Button("Run…", () => ContainerDialog.NewAsync(XamlRoot, Docker, i.Reference), tip: "Start a container from it") : null,
                i.Reference.Length > 0 ? DockerShell.More(("Export…", () => DockerMoves.ExportImageAsync(XamlRoot, Docker, i)), null, ("Delete…", () => DeleteImageAsync(i, used[i])))
                    : DockerShell.More(("Delete…", () => DeleteImageAsync(i, used[i])))));
            rows.Children.Add(g);
        }
        if (t.Images.Count == 0) rows.Children.Add(Ui.Label("No images yet. They're downloaded when you start something."));
        var page = Stacked(14);
        if (unused.Count > 0)
            page.Children.Add(Notice("PdcBorderBrush", $"Up to {Fmt.Bytes(unused.DistinctBy(i => i.Id).Sum(i => i.Size))} can be freed", $"{unused.Count} image{(unused.Count == 1 ? " isn't" : "s aren't")} used by any container. {(unused.Count == 1 ? "It downloads again if you ever need it" : "They download again if you ever need them")}.",
                Ui.Button("Clean up…", CleanImagesAsync)));
        page.Children.Add(Card("Images", rows, Buttons(
            t.Images.Any(ImageUpdates.CanCheck) ? Ui.Button("Check for updates", CheckForUpdatesAsync, tip: "PDC also checks by itself, twice a day. Nothing is downloaded until you press Update.") : null,
            Ui.Button("Registries…", () => DockerMoves.RegistriesAsync(XamlRoot, Docker), tip: "Sign in to Docker Hub, GitHub or elsewhere for private images"),
            Ui.Button("Import…", () => DockerMoves.ImportImageAsync(XamlRoot, Docker), tip: "Load a TAR file made by docker save"),
            Ui.Button("Download an image…", PullAsync))));
        return page;
    }

    private async Task CheckForUpdatesAsync()
    {
        await Dialogs.WhileWorkingAsync(XamlRoot, "Checking for updates", "Asking where each image came from…", Docker.CheckImagesAsync(all: true));
        if (Docker.ImageCheckProblem is { } why) _state.Error("Couldn't check every image", why);
        else _state.Info("Docker", Docker.Newer.Count switch { 0 => "Every image is up to date.", 1 => $"{Docker.Newer[0].Name} has a newer version.", var n => $"{n} images have newer versions." });
    }

    private async Task PullAsync()
    {
        var name = (await Dialogs.PromptAsync(XamlRoot, "Download an image", "Its name, as guides give it. Without a version you get the latest.", "nginx:1.29"))?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        await WithOutputAsync(XamlRoot, $"Downloading {name}", say => Docker.ChangeAsync(_ => Docker.Jobs!.PullAsync(name, missing: false, say)));
        _state.Info("Docker", $"{name} is downloaded.");
    }

    private async Task UpdateImageAsync(DockerImage i, IReadOnlyList<DockerContainer> users)
    {
        var alone = users.Where(c => c.Stack.Length == 0).Select(c => c.Name).ToList();
        var stacks = users.Where(c => c.Stack.Length > 0).Select(c => c.Stack).Distinct().ToList();
        if (users.Count > 0 && !await Dialogs.ConfirmAsync(XamlRoot, $"Update {i.Name}?",
                "This fetches the newest version. If there is one, these restart on it, with their volumes and folders kept:\n"
                + string.Join("\n", alone.Select(n => $"•  {n}").Concat(stacks.Select(s => $"•  the stack {s}, if it's running")))
                + "\nAnything a container saved elsewhere inside itself is lost.", "Update")) return;
        var said = "";
        await WithOutputAsync(XamlRoot, $"Updating {i.Name}", async say => said = await Docker.UpdateImageAsync(i.Reference, null, say));
        _state.Info(i.Name, said);
    }

    private async Task DeleteImageAsync(DockerImage i, IReadOnlyList<DockerContainer> users)
    {
        if (users.Count > 0) { _state.Error($"{i.Name} is in use", $"Delete {string.Join(", ", users.Select(u => u.Name))} first."); return; }
        if (await Dialogs.ConfirmAsync(XamlRoot, $"Delete the image {i.Name}?", "No container uses it. It downloads again if you ever need it.", "Delete", destructive: true))
            await Docker.ChangeAsync(c => c.RemoveImageAsync(i.Key));
    }

    private async Task CleanImagesAsync()
    {
        if (!await Dialogs.ConfirmAsync(XamlRoot, "Delete every image nothing uses?", "Images of stopped containers are kept. The rest download again if you ever need them, except any you built yourself on the machine.", "Clean up", destructive: true)) return;
        long freed = 0;
        await Dialogs.WhileWorkingAsync(XamlRoot, "Cleaning up", "Deleting images nothing uses…", Docker.ChangeAsync(async c => freed = await c.PruneImagesAsync()));
        _state.Info("Docker", $"Freed {Fmt.Bytes(freed)}.");
    }

    // ---------------------------------------------------------------- volumes

    private UIElement Volumes(DockerThings t)
    {
        double[] widths = [2.2, 0.8, 1.2, 1.7, -1];
        var rows = Table(widths, "VOLUME", "SIZE", "STACK", "USED BY");
        var cells = new Dictionary<string, TextBlock>();
        var unused = t.Volumes.Where(v => !Docker.Containers.Any(c => c.Volumes.Contains(v.Name))).ToList();
        foreach (var v in t.Volumes)
        {
            var g = Row(widths, v == t.Volumes[^1]);
            var name = Text(Short(v.Name), size: 12, mono: true);
            ToolTipService.SetToolTip(name, v.Name + (v.Unnamed ? "\nDocker made this one for a container that didn't name its storage." : ""));
            Put(g, 0, name);
            Put(g, 1, cells[v.Name] = Text("…", "PdcTextSecondaryBrush"));
            Put(g, 2, Text(v.Stack.Length > 0 ? v.Stack : "–", v.Stack.Length > 0 ? "PdcTextBrush" : "PdcTextSecondaryBrush"));
            var users = Docker.Containers.Where(c => c.Volumes.Contains(v.Name)).ToList();
            Put(g, 3, Users(users));
            Put(g, 4, Right(Ui.Button("Delete…", async () =>
            {
                if (users.Count > 0) { _state.Error($"{Short(v.Name)} is in use", $"Delete {string.Join(", ", users.Select(u => u.Name))} first."); return; }
                if (await Dialogs.ConfirmAsync(XamlRoot, $"Delete the volume {Short(v.Name)}?", "Everything in it is deleted, and PDC can't bring it back." + (v.Stack.Length > 0 ? $" It was made for the stack \"{v.Stack}\"." : ""), "Delete its data", destructive: true))
                    await Docker.ChangeAsync(c => c.RemoveVolumeAsync(v.Name));
            })));
            rows.Children.Add(g);
        }
        if (t.Volumes.Count == 0) rows.Children.Add(Ui.Label("No volumes yet. A volume is a named place where containers keep data."));
        else _ = ContainerPage.FillSizesAsync(Docker, cells);
        return Card("Volumes", rows, Buttons(
            unused.Count > 0 ? Ui.Button("Clean up…", () => CleanVolumesAsync(unused), tip: "Choose from the ones nothing uses") : null,
            Ui.Button("New volume…", NewVolumeAsync)));
    }

    private async Task NewVolumeAsync()
    {
        var name = (await Dialogs.PromptAsync(XamlRoot, "New volume", "A name for it. Containers can then keep data in it.", "app-data"))?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        if (!ContainerForm.IsName(name)) throw new InvalidOperationException("Use two or more letters, numbers, dots, dashes and _, starting with a letter or number.");
        if (Docker.Things?.Volumes.Any(v => v.Name == name) == true) throw new InvalidOperationException($"There's already a volume called {name}.");
        await Docker.ChangeAsync(c => c.CreateVolumeAsync(name));
    }

    /// <summary>Nothing is ticked to begin with: this is people's data.</summary>
    private async Task CleanVolumesAsync(IReadOnlyList<DockerVolume> unused)
    {
        IReadOnlyDictionary<string, long> sizes = new Dictionary<string, long>();
        try { sizes = await Docker.VolumeSizesAsync(); } catch (Exception ex) { Log.Write($"Docker: volume sizes: {ex.Message}"); }
        var boxes = unused.Select(v => new CheckBox
        {
            Tag = v,
            Content = $"{Short(v.Name)}   {(sizes.TryGetValue(v.Name, out var b) ? Fmt.Bytes(b) : "")}{(v.Stack.Length > 0 ? $"   from the stack {v.Stack}" : v.Unnamed ? "   unnamed" : "")}{(v.Created is { } at ? $"   {at.LocalDateTime:d MMM yyyy}" : "")}",
        }).ToList();
        var list = Stacked(0, [.. boxes]);
        list.Padding = new Thickness(0, 0, 18, 0);
        var dlg = Dialogs.Create(XamlRoot, "Delete volumes nothing uses", Stacked(12, Ui.Label("Tick the ones to delete. Their data goes for good. One may belong to a container or stack you removed but want back."), new ScrollViewer { Content = list, MaxHeight = 320, Width = 520 }), "Delete");
        dlg.Resources["ContentDialogMaxWidth"] = 640.0;
        dlg.DefaultButton = ContentDialogButton.Close;
        dlg.IsPrimaryButtonEnabled = false;
        void Count() { var n = boxes.Count(b => b.IsChecked == true); dlg.IsPrimaryButtonEnabled = n > 0; dlg.PrimaryButtonText = n > 0 ? $"Delete {n}" : "Delete"; }
        foreach (var b in boxes) { b.Checked += (_, _) => Count(); b.Unchecked += (_, _) => Count(); }
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        await DeleteAllAsync(boxes.Where(b => b.IsChecked == true).Select(b => (DockerVolume)b.Tag).ToList(), "volumes", v => Short(v.Name), (c, v) => c.RemoveVolumeAsync(v.Name));
    }

    // ---------------------------------------------------------------- networks

    private UIElement Networks(DockerThings t)
    {
        double[] widths = [1.8, 0.8, 1.2, 1.1, 2, 0.9];
        var rows = Table(widths, "NETWORK", "KIND", "ADDRESSES", "STACK", "CONNECTED");
        List<DockerContainer> On(DockerNet n) => Docker.Containers.Where(c => c.Networks.Contains(n.Name)).ToList();
        var unused = t.Networks.Where(n => !n.BuiltIn && On(n).Count == 0).ToList();
        foreach (var n in t.Networks)
        {
            var g = Row(widths, n == t.Networks[^1]);
            var name = Text(n.Name);
            ToolTipService.SetToolTip(name, n.Name);
            Put(g, 0, name);
            Put(g, 1, Text(n.Driver + (n.Internal ? ", closed" : ""), "PdcTextSecondaryBrush"));
            Put(g, 2, Text(n.Subnet.Length > 0 ? n.Subnet : "–", size: 12, mono: true));
            Put(g, 3, Text(n.Stack.Length > 0 ? n.Stack : n.BuiltIn ? "Docker's own" : "–", "PdcTextSecondaryBrush"));
            var users = On(n);
            Put(g, 4, Users(users));
            if (!n.BuiltIn) Put(g, 5, Right(Ui.Button("Delete…", async () =>
            {
                if (users.Count > 0) { _state.Error($"{n.Name} is in use", $"{string.Join(", ", users.Select(u => u.Name))} {(users.Count == 1 ? "is" : "are")} connected to it."); return; }
                if (await Dialogs.ConfirmAsync(XamlRoot, $"Delete the network {n.Name}?", "Nothing is connected to it." + (n.Stack.Length > 0 ? $" The stack \"{n.Stack}\" makes it again when it's deployed." : ""), "Delete", destructive: true))
                    await Docker.ChangeAsync(c => c.RemoveNetworkAsync(n.Id));
            })));
            rows.Children.Add(g);
        }
        return Card("Networks", rows, Buttons(
            unused.Count > 0 ? Ui.Button("Clean up…", async () =>
            {
                if (await Dialogs.ConfirmAsync(XamlRoot, "Delete networks nothing uses?", string.Join("\n", unused.Select(n => $"•  {n.Name}")) + "\nStacks make their own again when they're deployed.", "Clean up", destructive: true))
                    await DeleteAllAsync(unused, "networks", n => n.Name, (c, n) => c.RemoveNetworkAsync(n.Id));
            }) : null,
            Ui.Button("New network…", NewNetworkAsync)));
    }

    private async Task NewNetworkAsync()
    {
        var name = new TextBox { Header = "Name", PlaceholderText = "backend", CornerRadius = new CornerRadius(6) };
        var subnet = new TextBox { Header = "Addresses (optional)", PlaceholderText = "172.30.0.0/24", CornerRadius = new CornerRadius(6) };
        var closed = new CheckBox { Content = "Closed: its containers reach each other, but not the internet" };
        var dlg = Dialogs.Create(XamlRoot, "New network", Stacked(12, Ui.Label("Containers on the same network reach each other by name."), name, subnet, closed), "Create");
        name.Loaded += (_, _) => name.Focus(FocusState.Programmatic);
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var n = name.Text.Trim();
        if (!ContainerForm.IsName(n)) throw new InvalidOperationException("Its name needs two or more letters, numbers, dots, dashes and _, starting with a letter or number.");
        // Docker allows two with the same name, which only causes trouble.
        if (Docker.Things?.Networks.Any(x => x.Name == n) == true) throw new InvalidOperationException($"There's already a network called {n}.");
        await Docker.ChangeAsync(c => c.CreateNetworkAsync(n, subnet.Text.Trim(), closed.IsChecked == true));
    }
}
