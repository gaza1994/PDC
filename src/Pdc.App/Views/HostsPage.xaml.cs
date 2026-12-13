using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Pdc.App.Services;
using Pdc.Core.Launchers;
using Pdc.Core.Models;

namespace Pdc.App.Views;

public sealed class NodeRow(NodeInfo node, SshTarget ssh, int guests, int running, bool apiShell)
{
    public string Name => node.Name;
    public string Status => node.Status;
    public bool IsOnline => node.IsOnline;
    public Brush StatusBrush => GuestRow.Res(node.IsOnline ? "PdcRunningBrush" : "PdcDangerBrush");
    public string SshText => apiShell
        ? "Shell via the PVE API (uses your PDC login)"
        : $"SSH {ssh.User}@{ssh.Host}" + (ssh.Port != 22 ? $":{ssh.Port}" : "");
    /// <summary>SSH-only buttons (key setup, test, address) are hidden while the API shell is in use.</summary>
    public Visibility SshVisibility => apiShell ? Visibility.Collapsed : Visibility.Visible;
    public double CpuPercent => Math.Clamp(node.Cpu * 100, 0, 100);
    public string CpuText => $"{node.Cpu * 100:0.#}% of {node.MaxCpu} cores";
    public double MemPercent => Fmt.Percent(node.Mem, node.MaxMem);
    public string MemText => $"{Fmt.Bytes(node.Mem)} / {Fmt.Bytes(node.MaxMem)}";
    public string Summary => $"{guests} guests, {running} running" + (node.Uptime > 0 ? $"  ·  up {Fmt.Uptime(node.Uptime)}" : "");
}

public sealed partial class HostsPage : Page
{
    private readonly AppState _state = AppState.Current;

    public HostsPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _state.InventoryChanged += OnChanged;
        Render();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) => _state.InventoryChanged -= OnChanged;

    private void OnChanged(object? sender, EventArgs e) => Render();

    private void Render()
    {
        NodeGrid.ItemsSource = _state.Nodes.Select(n =>
        {
            var guests = _state.Guests.Where(g => g.Node == n.Name && !g.IsTemplate).ToList();
            return new NodeRow(n, Target(n.Name), guests.Count, guests.Count(g => g.IsRunning), _state.Client?.HasRootShell == true);
        }).ToList();
    }

    private SshTarget Target(string node) =>
        ConsoleLauncher.ResolveSshTarget(_state.Profile!, node, _state.Nodes.FirstOrDefault(n => n.Name == node)?.Ip);

    private void Shell_Click(object sender, RoutedEventArgs e) => _state.OpenHostShell((string)((Button)sender).Tag);

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await _state.RefreshAsync();

    private void SetupKey_Click(object sender, RoutedEventArgs e) => _state.SetupSshKey((string)((Button)sender).Tag);

    /// <summary>Non-interactive SSH check: key auth must work for one-click shells without a password prompt.</summary>
    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var node = (string)button.Tag;
        var t = Target(node);
        button.IsEnabled = false;
        try
        {
            var psi = new ProcessStartInfo(_state.Tools.Ssh)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in new[] { "-o", "BatchMode=yes", "-o", "ConnectTimeout=6", "-o", "StrictHostKeyChecking=accept-new",
                                      "-p", t.Port.ToString(), $"{t.User}@{t.Host}", "pveversion" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            if (p.ExitCode == 0)
                _state.Info($"SSH to {node} works", (await stdout).Trim());
            else
                _state.Error($"SSH to {node} failed",
                    $"{(await stderr).Trim()}\nShells still open, but ask for a password. Click \"Set up key\" to install your SSH key once.");
        }
        catch (Exception ex)
        {
            _state.Error("SSH test", ex.Message);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private async void EditHost_Click(object sender, RoutedEventArgs e)
    {
        var node = (string)((Button)sender).Tag;
        var p = _state.Profile!;
        var current = p.NodeSshHosts.GetValueOrDefault(node, "");
        var value = await Dialogs.PromptAsync(XamlRoot, $"SSH address for {node}",
            "Host name or IP PDC should SSH to for this node. Leave empty to use the address the cluster reports.",
            Target(node).Host, current);
        if (value is null) return;
        if (string.IsNullOrWhiteSpace(value)) p.NodeSshHosts.Remove(node);
        else p.NodeSshHosts[node] = value;
        _state.SaveSettings();
        Render();
    }
}
