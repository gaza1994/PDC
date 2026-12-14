using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>Display wrapper for a guest in the inventory list.</summary>
public sealed class GuestRow(Guest guest, string? busy = null)
{
    // Internal on purpose: the XAML compiler (WinAppSDK 2.7) crashes reflecting over Core types with required members.
    internal Guest Guest { get; } = guest;

    public string Name => string.IsNullOrWhiteSpace(Guest.Name) ? $"{Guest.VmId}" : Guest.Name;
    public string Subtitle => $"{(Guest.Type == GuestType.Lxc ? "LXC" : "VM")} {Guest.VmId}  ·  {Guest.Node}" + (Guest.IsTemplate ? "  ·  template" : "");
    public string Glyph => Guest.IsTemplate ? "" : Guest.Type == GuestType.Lxc ? "" : "";
    public Brush IconBrush => Res(Guest.Type == GuestType.Lxc ? "PdcLxcBrush" : "PdcAccentBrush");
    /// <summary>The running task's name ("Start VM 101") while the guest is busy.</summary>
    public string? Busy { get; } = busy;
    public string StatusText => Busy is not null ? BusyVerb(Busy)
        : Guest.IsLocked ? LockVerb(Guest.Lock)
        : Guest.IsPaused ? "paused"
        : Guest.IsTemplate ? "template" : Guest.Status;
    public Brush StatusBrush => Res(Busy is not null || (Guest.IsLocked && Guest.Lock != "suspended") ? "PdcBusyBrush"
        : Guest.IsPaused ? "PdcLxcBrush"
        : Guest.IsRunning ? "PdcRunningBrush" : "PdcStoppedBrush");

    /// <summary>What a node lock means, as a status: "backup" → "backing up…".</summary>
    internal static string LockVerb(string lockName) => lockName switch
    {
        "backup" => "backing up…", "migrate" => "migrating…", "snapshot" => "snapshotting…",
        "snapshot-delete" => "deleting snapshot…", "rollback" => "rolling back…", "clone" => "cloning…",
        "create" => "creating…", "disk" => "moving disk…", "suspending" => "hibernating…", "suspended" => "hibernated",
        "copy" => "copying…", "mounted" => "disk mounted",
        _ => $"locked ({lockName})",
    };

    /// <summary>"Start VM 101" → "starting…".</summary>
    internal static string BusyVerb(string task)
    {
        var verb = task.Split(' ')[0].ToLowerInvariant();
        return verb switch
        {
            "start" => "starting…", "stop" => "stopping…", "shut" => "shutting down…", "reboot" => "rebooting…",
            "create" => "creating…", "clone" => "cloning…", "delete" => "deleting…", "snapshot" => "snapshotting…",
            "roll" => "rolling back…", "migrate" => "migrating…", "backup" => "backing up…", "resize" => "resizing…",
            _ => "working…",
        };
    }

    /// <summary>Everything the row shows; when it is unchanged the row needn't be redrawn.</summary>
    public string Signature => $"{Name}|{Subtitle}|{Glyph}|{StatusText}|{Guest.Type}|{Guest.IsRunning}|{Busy}|{Guest.Lock}|{Guest.QmpStatus}|{Guest.Tags}|{Guest.Cpu:0.###}|{Guest.Mem / 1048576}|{Guest.MaxMem}|{Guest.Uptime / 60}";

    internal static Brush Res(string key) => (Brush)Application.Current.Resources[key];
}
