using Microsoft.UI.Xaml;
using Pdc.App.Views.Kit;

namespace Pdc.App.Views;

public sealed partial class HostPage
{
    private FrameworkElement NetworkView() => Ui.Label("Network settings are coming in the next phase.");
    private FrameworkElement DisksView() => Ui.Label("Disks are coming in the next phase.");
}
