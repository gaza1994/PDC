using CommunityToolkit.Mvvm.ComponentModel;

namespace Pdc.App.Views;

/// <summary>A PVE task started from PDC, tracked until it finishes.</summary>
public sealed class TrackedTask(string title, string node, string upid) : ObservableObject
{
    public string Title { get; } = title;
    public string Node { get; } = node;
    public string Upid { get; } = upid;
    public DateTime Started { get; } = DateTime.Now;

    // Written out by hand: the XAML compiler can't see source-generated partial properties.
    private string _status = "running";
    private bool _isRunning = true;
    private bool _succeeded;

    public string Status { get => _status; set => SetProperty(ref _status, value); }
    public bool IsRunning { get => _isRunning; set => SetProperty(ref _isRunning, value); }
    public bool Succeeded { get => _succeeded; set => SetProperty(ref _succeeded, value); }

    public string Subtitle => $"{Started:HH:mm:ss}  ·  {Node}";
}
