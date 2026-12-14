using Pdc.App.Views.Kit;

namespace Pdc.App.Views;

public sealed partial class DatacenterPage
{
    private partial void AddTabs(Tabs tabs)
    {
        tabs.Add("options", "Options", () => Ui.Label("Coming soon."));
    }
}
