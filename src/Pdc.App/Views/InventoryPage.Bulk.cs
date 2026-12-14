using Microsoft.UI.Xaml;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>One action on several guests: start, shut down, stop, reboot, back up, tag, untag, delete.</summary>
public sealed partial class InventoryPage
{
    private async void Bulk_Click(object sender, RoutedEventArgs e)
    {
        if (_state.Client is not { } client) return;
        var q = SearchBox.Text.Trim();
        var pool = _state.Guests.Where(g => !g.IsTemplate).OrderBy(g => g.VmId).ToList();
        var shown = q.Length == 0 ? pool : pool.Where(g => g.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || g.VmId.ToString().Contains(q) || g.Node.Contains(q, StringComparison.OrdinalIgnoreCase) || g.Status.Contains(q, StringComparison.OrdinalIgnoreCase) || g.Tags.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        var form = await Form.ShowAsync(XamlRoot, "Bulk actions",
        [
            new Field("action", "Action", FieldKind.Choice)
            {
                Default = "start",
                Options = [("start", "Start"), ("shutdown", "Shut down"), ("stop", "Stop (power off)"), ("reboot", "Reboot"), ("suspend", "Suspend (VMs)"),
                           ("backup", "Back up now"), ("addtag", "Add tag"), ("deltag", "Remove tag"), ("delete", "Delete")],
            },
            new Field("tag", "Tag") { ShowIf = ("action", ["addtag", "deltag"]), Placeholder = "prod" },
            new Field("guests", "Guests", FieldKind.Multi)
            {
                Options = pool.Select(g => (g.VmId.ToString(), $"{g.VmId} {g.Name}")).ToList(),
                Default = string.Join(',', q.Length > 0 ? shown.Select(g => g.VmId) : []),
                Hint = q.Length > 0 ? $"Ticked: the {shown.Count} guest(s) matching \"{q}\"." : "Tip: search first and the matching guests are ticked for you.",
            },
        ], null, "Next", validate: f => string.IsNullOrEmpty(f.GetValueOrDefault("guests")) ? "Tick at least one guest."
            : f.GetValueOrDefault("action") is "addtag" or "deltag" && string.IsNullOrWhiteSpace(f.GetValueOrDefault("tag")) ? "Enter a tag." : null);
        if (form is null) return;

        var ids = form["guests"]!.Split(',').Select(int.Parse).ToHashSet();
        var guests = pool.Where(g => ids.Contains(g.VmId)).ToList();
        var action = form.GetValueOrDefault("action") ?? "start";
        var label = action switch { "addtag" => $"add tag \"{form["tag"]}\" to", "deltag" => $"remove tag \"{form["tag"]}\" from", "backup" => "back up", _ => action.Replace("shutdown", "shut down") };
        var names = string.Join(", ", guests.Take(8).Select(g => g.DisplayName)) + (guests.Count > 8 ? $" and {guests.Count - 8} more" : "");

        if (action == "backup") { await GuestDialogs.BackupNowAsync(XamlRoot, guests); return; }
        if (action == "delete")
        {
            var stopped = guests.Where(g => !g.IsRunning).ToList();
            if (stopped.Count < guests.Count) _state.Info("Bulk delete", $"{guests.Count - stopped.Count} running guest(s) skipped. Stop them first.");
            if (stopped.Count == 0) return;
            var confirm = await Form.ShowAsync(XamlRoot, $"Delete {stopped.Count} guest(s)?",
                [new Field("confirm", $"Type delete {stopped.Count} to confirm") { Required = true }], null, "Delete",
                $"Deletes {string.Join(", ", stopped.Select(g => g.DisplayName))} and all their disks. This can't be undone. Protected guests are refused by the host.",
                f => f.GetValueOrDefault("confirm")?.Trim() == $"delete {stopped.Count}" ? null : $"Type exactly: delete {stopped.Count}");
            if (confirm is null) return;
            foreach (var g in stopped)
                await _state.RunTaskAsync($"Delete {g.DisplayName}", c => c.DeleteGuestAsync(g));
            await _state.RefreshAsync();
            return;
        }
        if (action is "stop" or "reboot" or "shutdown" or "suspend"
            && !await Dialogs.ConfirmAsync(XamlRoot, $"{char.ToUpper(label[0])}{label[1..]} {guests.Count} guest(s)?", names, char.ToUpper(label[0]) + label[1..], destructive: action is "stop"))
            return;

        if (action is "addtag" or "deltag")
        {
            var tag = form["tag"]!.Trim().ToLowerInvariant();
            foreach (var g in guests)
            {
                var tags = g.Tags.Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries).ToList();
                if (action == "addtag" && !tags.Contains(tag)) tags.Add(tag);
                if (action == "deltag") tags.Remove(tag);
                try
                {
                    await client.SetConfigAsync(g, tags.Count > 0 ? new Dictionary<string, string?> { ["tags"] = string.Join(';', tags) } : new Dictionary<string, string?> { ["delete"] = "tags" });
                }
                catch (Exception ex) { _state.Error(g.DisplayName, ex.Message); }
            }
            _state.Info("Tags", $"Updated {guests.Count} guest(s)");
            await _state.RefreshAsync();
            return;
        }

        // Power actions: start/stop/suspend use the node's bulk endpoints (one task per node, honouring start order); others go one by one.
        if (action is "start" or "stop" or "suspend")
        {
            var endpoint = action switch { "start" => "startall", "stop" => "stopall", _ => "suspendall" };
            foreach (var byNode in guests.GroupBy(g => g.Node))
                await _state.RunTaskAsync($"{char.ToUpper(action[0])}{action[1..]} {byNode.Count()} guest(s) on {byNode.Key}", c => c.BulkGuestsAsync(byNode.Key, endpoint, byNode.Select(g => g.VmId)));
        }
        else
        {
            foreach (var g in guests.Where(g => g.IsRunning))
                _ = _state.RunTaskAsync($"{char.ToUpper(label[0])}{label[1..]} {g.DisplayName}", c => c.GuestActionAsync(g, action));
        }
        await _state.RefreshAsync();
    }
}
