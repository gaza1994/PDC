using CommunityToolkit.Mvvm.ComponentModel;
using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.App.Views;

/// <summary>A PVE task in the Activity list: started from PDC, or picked up from the cluster's history.</summary>
public sealed class TrackedTask(string title, string node, string upid, DateTime started, string user = "") : ObservableObject
{
    public string Title { get; } = title;
    public string Node { get; } = node;
    public string Upid { get; } = upid;
    public DateTime Started { get; } = started;
    public string User { get; } = user;
    /// <summary>The VM or container the task is about, if any.</summary>
    public int? GuestId { get; } = TaskNames.GuestId(TaskNames.FromUpid(upid).Id);
    public string Type { get; } = TaskNames.FromUpid(upid).Type;

    public static TrackedTask FromHistory(PveTaskInfo t)
    {
        var task = new TrackedTask(TaskNames.Describe(t.Type, t.Id), t.Node, t.Upid, t.Started, t.User);
        task.Apply(t);
        return task;
    }

    public void Apply(PveTaskInfo t)
    {
        IsRunning = t.IsRunning;
        Succeeded = t.Succeeded;
        Status = t.IsRunning ? "running" : t.ExitStatus ?? "";
    }

    // Written out by hand: the XAML compiler can't see source-generated partial properties.
    private string _status = "running";
    private bool _isRunning = true;
    private bool _succeeded;

    public string Status { get => _status; set { if (SetProperty(ref _status, value)) OnPropertyChanged(nameof(StatusBrush)); } }
    public bool IsRunning { get => _isRunning; set => SetProperty(ref _isRunning, value); }
    public bool Succeeded { get => _succeeded; set { if (SetProperty(ref _succeeded, value)) OnPropertyChanged(nameof(StatusBrush)); } }

    public Microsoft.UI.Xaml.Media.Brush StatusBrush =>
        GuestRow.Res(IsRunning ? "PdcAccentBrush" : Succeeded ? "PdcTextSecondaryBrush" : "PdcDangerBrush");

    public string Subtitle =>
        (Started.Date == DateTime.Today ? $"{Started:HH:mm:ss}" : $"{Started:dd MMM HH:mm}")
        + $"  ·  {Node}" + (User.Length > 0 ? $"  ·  {User}" : "");
}
