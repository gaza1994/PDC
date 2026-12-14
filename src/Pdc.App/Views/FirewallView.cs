using Microsoft.UI.Xaml;
using Pdc.App.Views.Kit;

namespace Pdc.App.Views;

public enum FirewallLevel { Datacenter, Node, Guest }

/// <summary>Firewall rules and options for one level (datacenter, node or guest).</summary>
public static class FirewallView
{
    public static FrameworkElement Build(string basePath, FirewallLevel level) => Ui.Label("The firewall editor is coming in a later phase.");
}
