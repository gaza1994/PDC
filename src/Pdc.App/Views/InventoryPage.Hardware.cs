using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Pdc.App.Services;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>The Hardware tab (VMs) / Resources tab (containers).</summary>
public sealed partial class InventoryPage
{
    private Dictionary<string, string> _hwCfg = [];

    private async Task BuildHardwareAsync(Guest g)
    {
        if (_state.Client is not { } client) return;
        if (HardwarePanel.Children.Count == 0)
            HardwarePanel.Children.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left });
        try { _hwCfg = await client.GetConfigAsync(g); }
        catch (Exception ex)
        {
            HardwarePanel.Children.Clear();
            HardwarePanel.Children.Add(Label(ex.Message));
            return;
        }
        if (_selected?.VmId != g.VmId) return;
        var cfg = _hwCfg;
        var vm = g.Type == GuestType.Qemu;
        HardwarePanel.Children.Clear();

        if (g.IsTemplate) HardwarePanel.Children.Add(Label("This is a template: its hardware can't be changed. Clone it to make a guest."));

        // System rows
        HardwarePanel.Children.Add(Caps("SYSTEM"));
        HardwarePanel.Children.Add(DeviceRow("", "Processor and memory", Hardware.SystemSummary(g.Type, cfg),
            Btn("Edit", () => Apply(g, GuestDialogs.CpuMemoryAsync(XamlRoot, g, cfg), "CPU and memory updated"))));
        if (vm)
        {
            var bios = cfg.GetValueOrDefault("bios") == "ovmf" ? "OVMF (UEFI)" : "SeaBIOS";
            var machine = cfg.GetValueOrDefault("machine") is { } m && m.Contains("q35") ? "q35" : "i440fx";
            var vga = PveProps.Parse(cfg.GetValueOrDefault("vga"))[""] ?? "default";
            HardwarePanel.Children.Add(DeviceRow("", "Firmware and display", $"{bios}  ·  {machine}  ·  display {vga}",
                Btn("Edit", () => Apply(g, GuestDialogs.SystemAsync(XamlRoot, g, cfg), "Firmware and display updated"))));
            var order = Hardware.BootOrder(cfg);
            HardwarePanel.Children.Add(DeviceRow("", "Boot order", order.Count > 0 ? string.Join("  →  ", order) : "default",
                Btn("Edit", () => Apply(g, GuestDialogs.BootOrderAsync(XamlRoot, g, cfg), "Boot order updated"))));
        }
        else
        {
            var dns = $"{cfg.GetValueOrDefault("searchdomain") ?? "host's domain"}  ·  {cfg.GetValueOrDefault("nameserver") ?? "host's DNS"}";
            HardwarePanel.Children.Add(DeviceRow("", "DNS", dns,
                Btn("Edit", () => Apply(g, GuestDialogs.DnsAsync(XamlRoot, g, cfg), "DNS updated"))));
        }

        // Devices
        HardwarePanel.Children.Add(Caps("DEVICES"));
        foreach (var d in Hardware.Devices(g.Type, cfg))
            HardwarePanel.Children.Add(DeviceRow(Glyph(d.Kind), d.Title, d.Summary, ButtonsFor(g, d, cfg)));

        // Add bar
        if (!g.IsTemplate)
        {
            HardwarePanel.Children.Add(Caps("ADD"));
            var add = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemHeight = 36, ItemWidth = 132 };
            void Add(string text, Func<Task> act) { var b = Btn("+ " + text, act); b.Margin = new Thickness(0, 0, 6, 6); b.HorizontalAlignment = HorizontalAlignment.Stretch; add.Children.Add(b); }
            if (vm)
            {
                Add("Disk", () => Apply(g, GuestDialogs.AddVmDiskAsync(XamlRoot, g, cfg), "Disk added"));
                Add("CD/DVD drive", () => Apply(g, GuestDialogs.CdAsync(XamlRoot, g, cfg, null), "CD/DVD drive added"));
                Add("Network card", () => Apply(g, GuestDialogs.NicAsync(XamlRoot, g, cfg, null), "Network card added"));
                if (Hardware.NextFree(cfg, "serial") is { } serial)
                    Add("Serial port", () => Apply(g, Task.FromResult<Dictionary<string, string?>?>(new() { [serial] = "socket" }),
                        $"Serial port {serial} added. The serial console works after the next full stop and start, once the guest OS uses it (e.g. console=ttyS0)."));
                Add("USB device", () => Apply(g, GuestDialogs.UsbAsync(XamlRoot, g, cfg), "USB device added"));
                Add("PCI device", () => Apply(g, GuestDialogs.PciAsync(XamlRoot, g, cfg), "PCI device added"));
                if (!cfg.ContainsKey("efidisk0")) Add("EFI disk", () => Apply(g, GuestDialogs.EfiOrTpmAsync(XamlRoot, g, tpm: false), "EFI disk added"));
                if (!cfg.ContainsKey("tpmstate0")) Add("TPM", () => Apply(g, GuestDialogs.EfiOrTpmAsync(XamlRoot, g, tpm: true), "TPM added"));
                if (!cfg.ContainsKey("audio0")) Add("Audio", () => Apply(g, Task.FromResult<Dictionary<string, string?>?>(new() { ["audio0"] = "device=ich9-intel-hda,driver=spice" }), "Audio device added (plays through SPICE)"));
                if (!cfg.ContainsKey("rng0")) Add("RNG", () => Apply(g, Task.FromResult<Dictionary<string, string?>?>(new() { ["rng0"] = "source=/dev/urandom" }), "Random number generator added"));
                if (!cfg.ContainsKey("watchdog")) Add("Watchdog", () => Apply(g, Task.FromResult<Dictionary<string, string?>?>(new() { ["watchdog"] = "model=i6300esb,action=reset" }), "Watchdog added (resets the VM if the guest hangs)"));
            }
            else
            {
                Add("Mount point", () => Apply(g, GuestDialogs.AddMountPointAsync(XamlRoot, g, cfg), "Mount point added"));
                Add("Network card", () => Apply(g, GuestDialogs.NicAsync(XamlRoot, g, cfg, null), "Network card added"));
            }
            HardwarePanel.Children.Add(add);
        }
    }

    private FrameworkElement[] ButtonsFor(Guest g, HwDevice d, Dictionary<string, string> cfg)
    {
        if (g.IsTemplate) return [];
        var list = new List<FrameworkElement>();
        switch (d.Kind)
        {
            case HwKind.Disk:
                list.Add(Btn("Options", () => Apply(g, GuestDialogs.EditVmDiskAsync(XamlRoot, g, d), $"{d.Key} updated")));
                list.Add(Btn("Grow", async () => { if (await GuestDialogs.ResizeDiskAsync(XamlRoot, g, d)) await Reload(g); }));
                list.Add(Btn("Move", async () => { if (await GuestDialogs.MoveDiskAsync(XamlRoot, g, d)) await Reload(g); }));
                list.Add(Danger("Detach", () => Detach(g, d)));
                break;
            case HwKind.RootFs:
                list.Add(Btn("Grow", async () => { if (await GuestDialogs.ResizeDiskAsync(XamlRoot, g, d)) await Reload(g); }));
                list.Add(Btn("Move", async () => { if (await GuestDialogs.MoveDiskAsync(XamlRoot, g, d)) await Reload(g); }));
                break;
            case HwKind.MountPoint:
                list.Add(Btn("Edit", () => Apply(g, GuestDialogs.EditMountPointAsync(XamlRoot, g, d), $"{d.Key} updated")));
                if (!d.IsBindMount)
                {
                    list.Add(Btn("Grow", async () => { if (await GuestDialogs.ResizeDiskAsync(XamlRoot, g, d)) await Reload(g); }));
                    list.Add(Btn("Move", async () => { if (await GuestDialogs.MoveDiskAsync(XamlRoot, g, d)) await Reload(g); }));
                }
                list.Add(Danger(d.IsBindMount ? "Remove" : "Detach", () => Detach(g, d)));
                break;
            case HwKind.Unused:
                list.Add(Btn("Reattach", () => Apply(g, GuestDialogs.ReattachAsync(XamlRoot, g, cfg, d), $"{d.Volume} reattached")));
                list.Add(Danger("Delete", () => DeleteUnused(g, d)));
                break;
            case HwKind.CdRom:
                list.Add(Btn("Change disc", () => Apply(g, GuestDialogs.CdAsync(XamlRoot, g, cfg, d), $"{d.Key}: disc changed")));
                if (d.Volume is not null and not "none")
                    list.Add(Btn("Eject", () => Apply(g, Task.FromResult<Dictionary<string, string?>?>(new() { [d.Key] = Hardware.WithIso(d.Value, null) }), $"{d.Key} ejected")));
                list.Add(Danger("Remove", () => Remove(g, d)));
                break;
            case HwKind.Net:
                list.Add(Btn("Edit", () => Apply(g, GuestDialogs.NicAsync(XamlRoot, g, cfg, d), $"{d.Key} updated")));
                list.Add(Danger("Remove", () => Remove(g, d)));
                break;
            case HwKind.EfiDisk or HwKind.Tpm:
                list.Add(Btn("Move", async () => { if (await GuestDialogs.MoveDiskAsync(XamlRoot, g, d)) await Reload(g); }));
                list.Add(Danger("Remove", () => Remove(g, d, extra: d.Kind == HwKind.Tpm
                    ? "Windows 11 won't boot without its TPM, and BitLocker keys stored in it are lost."
                    : "UEFI settings (boot entries, Secure Boot keys) are lost.")));
                break;
            default:
                list.Add(Danger("Remove", () => Remove(g, d)));
                break;
        }
        return list.ToArray();
    }

    // ---------------------------------------------------------------- actions

    /// <summary>Waits for a dialog's changes, sends them with the config digest, then reloads.</summary>
    private async Task Apply(Guest g, Task<Dictionary<string, string?>?> dialog, string done)
    {
        var changes = await dialog;
        if (changes is null || _state.Client is not { } client) return;
        if (changes.Count == 0) { _state.Info(g.DisplayName, "Nothing changed"); return; }
        if (_hwCfg.TryGetValue("digest", out var digest)) changes["digest"] = digest;
        try
        {
            await client.SetConfigAsync(g, changes);
            _state.Info(g.DisplayName, done);
        }
        catch (Exception ex)
        {
            _state.Error(g.DisplayName, ex.Message.Contains("digest", StringComparison.OrdinalIgnoreCase)
                ? "The config changed elsewhere meanwhile. Reloaded: try again."
                : ex.Message);
        }
        await Reload(g);
    }

    private async Task Reload(Guest g)
    {
        if (_selected?.VmId != g.VmId) return;
        await BuildHardwareAsync(g);
        await LoadPendingAsync(g);
    }

    private async Task Detach(Guest g, HwDevice d)
    {
        var bind = d.IsBindMount;
        if (!await Dialogs.ConfirmAsync(XamlRoot, $"{(bind ? "Remove" : "Detach")} {d.Key}?",
                bind ? "The bind mount is removed from the container. Files on the host are not touched."
                     : "The disk is unplugged and kept as an unused disk, so no data is lost. Delete it from there to free the space.",
                bind ? "Remove" : "Detach")) return;
        await Apply(g, Task.FromResult<Dictionary<string, string?>?>(new() { ["delete"] = d.Key }), $"{d.Key} {(bind ? "removed" : "detached")}");
    }

    private async Task Remove(Guest g, HwDevice d, string? extra = null)
    {
        if (!await Dialogs.ConfirmAsync(XamlRoot, $"Remove {d.Title.ToLowerInvariant()}?",
                $"{d.Key}: {d.Summary}{(extra is null ? "" : "\n\n" + extra)}", "Remove", destructive: extra is not null)) return;
        await Apply(g, Task.FromResult<Dictionary<string, string?>?>(new() { ["delete"] = d.Key }), $"{d.Key} removed");
    }

    private async Task DeleteUnused(Guest g, HwDevice d)
    {
        var confirm = new TextBox { Header = $"Type {d.Key} to confirm", PlaceholderText = d.Key };
        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        panel.Children.Add(new TextBlock { Text = $"{d.Volume} is deleted from storage. This can't be undone.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(confirm);
        var dlg = Dialogs.Create(XamlRoot, $"Delete {d.Key}?", panel, "Delete");
        dlg.IsPrimaryButtonEnabled = false;
        confirm.TextChanged += (_, _) => dlg.IsPrimaryButtonEnabled = confirm.Text.Trim() == d.Key;
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        await Apply(g, Task.FromResult<Dictionary<string, string?>?>(new() { ["delete"] = d.Key }), $"{d.Volume} deleted");
    }

    // ---------------------------------------------------------------- building blocks

    private static string Glyph(HwKind k) => k switch
    {
        HwKind.Disk or HwKind.RootFs or HwKind.MountPoint => "",
        HwKind.Unused => "",
        HwKind.CdRom => "",
        HwKind.EfiDisk or HwKind.Tpm => "",
        HwKind.Net => "",
        HwKind.Serial => "",
        HwKind.Usb => "",
        HwKind.Pci => "",
        HwKind.Audio => "",
        HwKind.Rng => "",
        HwKind.Watchdog => "",
        _ => "",
    };

    private static TextBlock Caps(string text) => new() { Text = text, Style = (Style)Application.Current.Resources["PdcCaps"], Margin = new Thickness(0, 6, 0, 0) };

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["PdcLabel"] };

    private static Border DeviceRow(string glyph, string title, string summary, params FrameworkElement[] buttons)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16, VerticalAlignment = VerticalAlignment.Center, Foreground = GuestRow.Res("PdcAccentBrush") });
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        text.Children.Add(new TextBlock { Text = summary, Style = (Style)Application.Current.Resources["PdcMono"], FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var b in buttons) actions.Children.Add(b);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        return new Border { Background = GuestRow.Res("PdcBgBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Child = grid };
    }

    private static Button Btn(string text, Func<Task> act)
    {
        var b = new Button { Content = text, Style = (Style)Application.Current.Resources["PdcButton"], Padding = new Thickness(10, 4, 10, 4) };
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try { await act(); }
            finally { b.IsEnabled = true; }
        };
        return b;
    }

    private static Button Danger(string text, Func<Task> act)
    {
        var b = Btn(text, act);
        b.Foreground = GuestRow.Res("PdcDangerBrush");
        return b;
    }
}
