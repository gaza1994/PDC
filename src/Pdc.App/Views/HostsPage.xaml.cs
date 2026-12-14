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
    : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private NodeInfo node = node;
    private int guests = guests, running = running;

    /// <summary>New numbers for the same card: everything re-reads, nothing is rebuilt.</summary>
    public void Update(NodeInfo n, int guestCount, int runningCount)
    {
        node = n; guests = guestCount; running = runningCount;
        OnPropertyChanged(string.Empty);
    }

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

    private readonly System.Collections.ObjectModel.ObservableCollection<NodeRow> _rows = [];
    private readonly Dictionary<string, NodeInfo> _live = [];
    // Each node's own live CPU and memory every 2 s (the cluster list only changes every ~10 s).
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _polling;

    public HostsPage()
    {
        InitializeComponent();
        NodeGrid.ItemsSource = _rows;
        _timer.Tick += async (_, _) => await PollAsync();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _state.InventoryChanged += OnChanged;
        Render();
        _timer.Start();
        _ = PollAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _state.InventoryChanged -= OnChanged;
        _timer.Stop();
    }

    private void OnChanged(object? sender, EventArgs e) => Render();

    private async Task PollAsync()
    {
        if (_polling || _state.Client is not { } client) return;
        _polling = true;
        try
        {
            var online = _state.Nodes.Where(n => n.IsOnline).ToList();
            var results = await Task.WhenAll(online.Select(async n =>
            {
                try { return await client.GetNodeStatusAsync(n); } catch { return null; }
            }));
            foreach (var r in results) if (r is not null) _live[r.Name] = r;
            Render();
        }
        finally { _polling = false; }
    }

    private void Render()
    {
        var apiShell = _state.Client?.HasRootShell == true;
        var nodes = _state.Nodes.Select(n => n.IsOnline && _live.TryGetValue(n.Name, out var l) ? l : n).ToList();
        // Same cards in the same places: update them rather than rebuilding (no re-animation).
        if (_rows.Count != nodes.Count || _rows.Select(r => r.Name).Where((name, i) => name != nodes[i].Name).Any())
        {
            _rows.Clear();
            foreach (var n in nodes)
            {
                var (count, run) = Counts(n.Name);
                _rows.Add(new NodeRow(n, Target(n.Name), count, run, apiShell));
            }
            return;
        }
        for (var i = 0; i < nodes.Count; i++)
        {
            var (count, run) = Counts(nodes[i].Name);
            _rows[i].Update(nodes[i], count, run);
        }
    }

    private (int Count, int Running) Counts(string node)
    {
        var guests = _state.Guests.Where(g => g.Node == node && !g.IsTemplate).ToList();
        return (guests.Count, guests.Count(g => g.IsRunning));
    }

    private SshTarget Target(string node) =>
        ConsoleLauncher.ResolveSshTarget(_state.Profile!, node, _state.Nodes.FirstOrDefault(n => n.Name == node)?.Ip);

    private void Shell_Click(object sender, RoutedEventArgs e) => _state.OpenHostShell((string)((Button)sender).Tag);

    private void Manage_Click(object sender, RoutedEventArgs e) => App.MainWindow?.OpenHost((string)((Button)sender).Tag);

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
