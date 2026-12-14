using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Pdc.App.Services;
using Pdc.App.Views.Kit;

namespace Pdc.App.Views;

/// <summary>Cluster-wide settings, one tab per area.</summary>
public sealed partial class DatacenterPage : Page
{
    private readonly AppState _state = AppState.Current;
    private Pdc.Core.Api.PveClient Client => _state.Client ?? throw new InvalidOperationException("Not connected.");

    public DatacenterPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        var tabs = new Tabs();
        AddTabs(tabs);
        Body.Content = tabs.View;
        tabs.Show(_lastTab ?? FirstTab);
    }

    private static string? _lastTab;
    private const string FirstTab = "options";

    private partial void AddTabs(Tabs tabs);
}
