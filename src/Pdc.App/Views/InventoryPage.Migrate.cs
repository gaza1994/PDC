using Microsoft.UI.Xaml;
using Pdc.App.Views.Kit;
using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>Moves a guest to another host in the cluster (only shown with more than one host).</summary>
public sealed partial class InventoryPage
{
    private async void Migrate_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } g || _state.Client is not { } client) return;
        var others = _state.Nodes.Where(n => n.Name != g.Node && n.IsOnline).Select(n => (n.Name, n.Name)).ToList();
        if (others.Count == 0) { _state.Info("Migrate", "No other host is online."); return; }
        var path = PveClient.GuestPath(g);
        var note = "";
        if (g.Type == GuestType.Qemu)
        {
            try
            {
                var pre = await client.GetObjectAsync($"{path}/migrate");
                if (pre.Get("local_disks") is { Length: > 2 } ld) note += "Has local disks; they're copied to the target (slower). ";
                if (pre.Get("local_resources") is { Length: > 2 } lr) note += $"Uses local devices that can't move: {lr}. ";
            }
            catch { }
        }
        var running = g.IsRunning;
        var form = await Form.ShowAsync(XamlRoot, $"Migrate {g.DisplayName}",
        [
            new Field("target", "To host", FieldKind.Choice) { Options = others, Default = others[0].Item1, Required = true },
            new Field("online", "Live (keep it running)", FieldKind.Bool) { Default = running && g.Type == GuestType.Qemu ? "1" : "0", ShowIf = null },
            new Field("with-local-disks", "Copy local disks", FieldKind.Bool) { Default = "1" },
            new Field("targetstorage", "Target storage") { Placeholder = "same as now" },
        ], null, "Migrate",
        (g.Type == GuestType.Lxc && running ? "Containers can't move live: it's stopped, moved and started again. " : "") + note);
        if (form is null) return;
        var send = new Dictionary<string, string?> { ["target"] = form["target"] };
        if (g.Type == GuestType.Qemu)
        {
            if (running) send["online"] = form.GetValueOrDefault("online") ?? "0";
            send["with-local-disks"] = form.GetValueOrDefault("with-local-disks") ?? "1";
        }
        else if (running) send["restart"] = "1";
        if (form.GetValueOrDefault("targetstorage") is { Length: > 0 } ts) send["targetstorage"] = ts;
        await _state.RunTaskAsync($"Migrate {g.DisplayName} to {form["target"]}", c => c.PostTaskAsync($"{path}/migrate", send));
        await _state.RefreshAsync();
    }
}
