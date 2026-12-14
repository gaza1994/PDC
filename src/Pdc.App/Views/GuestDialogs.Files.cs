using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.Core.Api;
using Pdc.Core.Models;

namespace Pdc.App.Views;

public static partial class GuestDialogs
{
    /// <summary>Over this, warn that the guest agent is a slow way to move a file.</summary>
    private const long SlowSendBytes = 200L * 1024 * 1024;

    /// <summary>"Send file…": pick files on this PC and send them into the VM.</summary>
    public static async Task PickAndSendFilesAsync(XamlRoot root, Guest g)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow!));
        picker.FileTypeFilter.Add("*");
        var files = await picker.PickMultipleFilesAsync();
        if (files is { Count: > 0 }) await SendFilesAsync(root, g, files.Select(f => f.Path).ToList());
    }

    /// <summary>
    /// Sends files from this PC into a running VM through the guest agent: asks where to put them,
    /// then shows progress (Hide lets it carry on; Cancel stops it).
    /// </summary>
    public static async Task SendFilesAsync(XamlRoot root, Guest g, IReadOnlyList<string> paths)
    {
        const string title = "Send file";
        var name = g.DisplayName;
        if (g.Type != GuestType.Qemu || State.Client is not { } client) return;
        if (!g.IsRunning || g.IsPaused) { State.Error(title, $"Start {name} first: files go in through its guest agent."); return; }

        var files = paths.Where(File.Exists).Select(p => new FileInfo(p)).ToList();
        if (files.Count == 0) { State.Error(title, "Only files can be sent, not folders."); return; }
        var skipped = paths.Count - files.Count;

        var windows = false;
        try { windows = (await client.GetConfigAsync(g)).TryGetValue("ostype", out var os) && os.StartsWith("win", StringComparison.OrdinalIgnoreCase); }
        catch (PveApiException) { }

        // Where to: a full path for one file, a folder for several.
        var single = files.Count == 1;
        var total = files.Sum(f => f.Length);
        var panel = new StackPanel { Spacing = 12, MaxWidth = 560 };
        panel.Children.Add(Para(single
            ? $"Send {files[0].Name} ({Fmt.Bytes(total)}) into {name} through its guest agent."
            : $"Send {files.Count} files ({Fmt.Bytes(total)}) into {name} through its guest agent:\n" +
              string.Join("\n", files.Take(8).Select(f => "• " + f.Name)) + (files.Count > 8 ? $"\n• …and {files.Count - 8} more" : "")));
        if (skipped > 0) panel.Children.Add(Para($"{skipped} folder{(skipped == 1 ? "" : "s")} left out: only files can be sent."));
        var dest = new TextBox
        {
            Header = single ? $"Save in {name} as" : $"Folder in {name}",
            Text = single ? GuestFileSender.DefaultDestination(files[0].Name, windows) : (windows ? @"C:\Users\Public\Downloads" : "/tmp"),
        };
        panel.Children.Add(dest);
        panel.Children.Add(Para("The folder must already exist. A file with the same name there is replaced."));
        if (total > SlowSendBytes)
            panel.Children.Add(Warn($"{Fmt.Bytes(total)} is a lot for the guest agent: it moves files in small pieces, so this could take a long time. SSH or a shared folder is quicker for big files."));

        var ask = Dialogs.Create(root, title, panel, "Send", "Cancel");
        if (await ask.ShowAsync() != ContentDialogResult.Primary) return;
        var target = dest.Text.Trim();
        if (target.Length == 0) return;

        string DestFor(FileInfo f) => single ? target
            : windows ? target.TrimEnd('\\', '/') + "\\" + f.Name
            : target.TrimEnd('/') + "/" + f.Name;

        // Progress box: Hide closes it and the send carries on; Cancel stops it.
        using var cts = new CancellationTokenSource();
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Width = 440 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var box = new StackPanel { Spacing = 10 };
        box.Children.Add(status);
        box.Children.Add(bar);
        var progressDlg = new ContentDialog
        {
            XamlRoot = root, Title = $"Sending to {name}", Content = box, RequestedTheme = ElementTheme.Dark,
            CloseButtonText = "Hide", SecondaryButtonText = "Cancel", DefaultButton = ContentDialogButton.None,
        };
        progressDlg.SecondaryButtonClick += (_, _) => cts.Cancel();

        var sender = new GuestFileSender(client);
        async Task<int> SendAll()
        {
            long done = 0;
            var sent = 0;
            foreach (var f in files)
            {
                var before = done;
                status.Text = $"{f.Name}: {Fmt.Bytes(before)} of {Fmt.Bytes(total)}";
                var progress = new Progress<double>(p =>
                {
                    bar.Value = total == 0 ? 1 : (before + p * f.Length) / total;
                    status.Text = $"{f.Name}: {Fmt.Bytes(before + (long)(p * f.Length))} of {Fmt.Bytes(total)}";
                });
                await using var stream = f.OpenRead();
                await sender.SendAsync(g, stream, f.Length, DestFor(f), windows, progress, cts.Token);
                done += f.Length;
                sent++;
            }
            return sent;
        }

        var work = SendAll();
        var shown = progressDlg.ShowAsync().AsTask();
        await Task.WhenAny(work, shown);
        if (!shown.IsCompleted) { progressDlg.Hide(); await shown; }
        try
        {
            var sent = await work;
            State.Info(title, single ? $"Sent {files[0].Name} to {name}: {target}" : $"Sent {sent} files to {name}: {target}");
        }
        catch (OperationCanceledException) { State.Info(title, $"Stopped sending to {name}."); }
        catch (PveApiException ex) { State.Error(title, $"Couldn't send to {name}: {ex.Message}"); }
        catch (IOException ex) { State.Error(title, $"Couldn't read the file: {ex.Message}"); }
    }
}
