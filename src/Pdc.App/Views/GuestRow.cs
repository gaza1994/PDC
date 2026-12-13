using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>Display wrapper for a guest in the inventory list.</summary>
public sealed class GuestRow(Guest guest)
{
    // Internal on purpose: the XAML compiler (WinAppSDK 2.7) crashes reflecting over Core types with required members.
    internal Guest Guest { get; } = guest;

    public string Name => string.IsNullOrWhiteSpace(Guest.Name) ? $"{Guest.VmId}" : Guest.Name;
    public string Subtitle => $"{(Guest.Type == GuestType.Lxc ? "LXC" : "VM")} {Guest.VmId}  ·  {Guest.Node}" + (Guest.IsTemplate ? "  ·  template" : "");
    public string Glyph => Guest.IsTemplate ? "" : Guest.Type == GuestType.Lxc ? "" : "";
    public Brush IconBrush => Res(Guest.Type == GuestType.Lxc ? "PdcLxcBrush" : "PdcAccentBrush");
    public string StatusText => Guest.IsTemplate ? "template" : Guest.Status;
    public Brush StatusBrush => Res(Guest.IsRunning ? "PdcRunningBrush" : "PdcStoppedBrush");

    internal static Brush Res(string key) => (Brush)Application.Current.Resources[key];
}
