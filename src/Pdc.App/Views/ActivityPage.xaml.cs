using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Pdc.App.Services;

namespace Pdc.App.Views;

public sealed partial class ActivityPage : Page
{
    private readonly AppState _state = AppState.Current;

    public ActivityPage()
    {
        InitializeComponent();
        TaskList.ItemsSource = _state.Tasks;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _state.Tasks.CollectionChanged += Tasks_CollectionChanged;
        UpdateEmpty();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) => _state.Tasks.CollectionChanged -= Tasks_CollectionChanged;

    private void Tasks_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => UpdateEmpty();

    private void UpdateEmpty() => EmptyText.Visibility = _state.Tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private async void TaskList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TaskList.SelectedItem is not TrackedTask t || _state.Client is null) return;
        TaskList.SelectedItem = null;
        try
        {
            var log = await _state.Client.GetTaskLogAsync(t.Node, t.Upid);
            await Dialogs.ShowTextAsync(XamlRoot, t.Title, log.Count == 0 ? "(no output yet)" : string.Join("\n", log));
        }
        catch (Exception ex)
        {
            _state.Error("Task log", ex.Message);
        }
    }
}
