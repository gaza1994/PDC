using Pdc.App.Views.Kit;

namespace Pdc.App.Views;

public sealed partial class DatacenterPage
{
    private partial void AddTabs(Tabs tabs)
    {
        tabs.Add("options", "Options", OptionsView)
            .Add("storage", "Storage", StorageView)
            .Add("pools", "Pools", PoolsView);
        AddAccessTabs(tabs);
        tabs.Add("firewall", "Firewall", () => FirewallView.Build("cluster/firewall", FirewallLevel.Datacenter));
        AddMoreTabs(tabs);
        AddClusterTabs(tabs);
    }

    partial void AddAccessTabs(Tabs tabs);
    partial void AddMoreTabs(Tabs tabs);
    partial void AddClusterTabs(Tabs tabs);

    /// <summary>Turns a nested API value ({"lower":"100"}) into PVE's property-string form (lower=100).</summary>
    internal static string JsonProps(string raw)
    {
        if (!raw.StartsWith('{')) return raw;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            return string.Join(',', doc.RootElement.EnumerateObject().Select(p => $"{p.Name}={(p.Value.ValueKind == System.Text.Json.JsonValueKind.String ? p.Value.GetString() : p.Value.ToString())}"));
        }
        catch { return raw; }
    }
}
