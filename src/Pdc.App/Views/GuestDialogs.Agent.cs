using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Api;
using Pdc.Core.Models;
using Windows.System;

namespace Pdc.App.Views;

public static partial class GuestDialogs
{
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(60);

    // Commands typed this session, newest last, shared by every guest (Up/Down recalls them).
    private static readonly List<string> RunHistory = [];

    /// <summary>
    /// Runs one command at a time inside a VM through the QEMU guest agent and shows its output.
    /// Not an interactive shell: each command runs on its own and PDC shows what it printed.
    /// </summary>
    public static async Task RunCommandAsync(XamlRoot root, Guest g)
    {
        if (State.Client is not { } client) return;

        var windows = false;
        try { windows = (await client.GetConfigAsync(g)).TryGetValue("ostype", out var os) && os.StartsWith("win", StringComparison.OrdinalIgnoreCase); }
        catch (PveApiException) { /* can't read the config: assume Linux */ }

        var shells = windows
            ? new[] { ("cmd", "Command Prompt (cmd /c)"), ("powershell", "PowerShell"), ("none", "No shell: run the program directly") }
            : new[] { ("sh", "sh -c"), ("bash", "bash -c"), ("none", "No shell: run the program directly") };

        var mono = (FontFamily)Application.Current.Resources["PdcMonoFont"];
        var panel = new StackPanel { Spacing = 10, MinWidth = 640 };
        panel.Children.Add(new TextBlock
        {
            Text = windows
                ? "Runs through the QEMU guest agent as SYSTEM. Each command runs on its own and you see its output when it finishes. It isn't a live shell, so anything that waits for input will time out after a minute."
                : "Runs through the QEMU guest agent as root. Each command runs on its own and you see its output when it finishes. It isn't a live shell, so anything that waits for input will time out after a minute.",
            TextWrapping = TextWrapping.Wrap, Foreground = Ui.Brush("PdcTextSecondaryBrush"),
        });

        var shell = new ComboBox { Header = "Run with", MinWidth = 260 };
        foreach (var (key, label) in shells) shell.Items.Add(new ComboBoxItem { Content = label, Tag = key });
        shell.SelectedIndex = 0;

        var box = new TextBox
        {
            Header = "Command", FontFamily = mono, HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = windows ? "e.g. ipconfig /all" : "e.g. df -h",
        };
        panel.Children.Add(box);
        panel.Children.Add(shell);

        var output = new TextBlock { FontFamily = mono, FontSize = 12, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, Text = "" };
        var scroll = new ScrollViewer { Content = output, Height = 320, Padding = new Thickness(10, 8, 10, 8) };
        panel.Children.Add(new Border { Background = Ui.Brush("PdcBgBrush"), BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Child = scroll });

        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var ring = new ProgressRing { IsActive = false, Width = 16, Height = 16, Visibility = Visibility.Collapsed };
        var statusText = new TextBlock { Foreground = Ui.Brush("PdcTextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
        var clear = new HyperlinkButton { Content = "Clear output", Padding = new Thickness(4, 0, 4, 0) };
        clear.Click += (_, _) => output.Text = "";
        status.Children.Add(ring);
        status.Children.Add(statusText);
        status.Children.Add(clear);
        panel.Children.Add(status);

        var dlg = Dialogs.Create(root, $"Run command on {g.DisplayName}", panel, "Run", "Close");
        dlg.Resources["ContentDialogMaxWidth"] = 760.0;

        var running = false;
        var historyIndex = RunHistory.Count;

        void Append(string text)
        {
            output.Text += (output.Text.Length > 0 && !output.Text.EndsWith('\n') ? "\n" : "") + text;
            scroll.DispatcherQueue.TryEnqueue(() => scroll.ChangeView(null, scroll.ScrollableHeight, null, true));
        }

        async Task Run()
        {
            var cmd = box.Text.Trim();
            if (running || cmd.Length == 0) return;
            running = true;
            dlg.IsPrimaryButtonEnabled = false;
            ring.IsActive = true; ring.Visibility = Visibility.Visible;
            statusText.Text = "Running…";
            if (RunHistory.Count == 0 || RunHistory[^1] != cmd) RunHistory.Add(cmd);
            historyIndex = RunHistory.Count;

            var argv = ((shell.SelectedItem as ComboBoxItem)?.Tag as string) switch
            {
                "sh" => new[] { "sh", "-c", cmd },
                "bash" => ["bash", "-c", cmd],
                "cmd" => ["cmd.exe", "/c", cmd],
                "powershell" => ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", cmd],
                _ => SplitArgs(cmd),
            };
            Append($"{(windows ? ">" : "#")} {cmd}");
            var started = DateTime.Now;
            try
            {
                var r = await client.AgentExecAsync(g, argv, RunTimeout);
                if (r.Output.Length > 0) Append(r.Output.TrimEnd('\n', '\r'));
                if (r.Error.Length > 0) Append(r.Error.TrimEnd('\n', '\r'));
                var took = (DateTime.Now - started).TotalSeconds;
                statusText.Text = !r.Exited
                    ? $"Still running after {RunTimeout.TotalSeconds:0} s. PDC stopped waiting, but it may carry on in the guest (process {r.Pid})."
                    : r.ExitCode is null ? "Ended by a signal."
                    : $"Exit code {r.ExitCode}  ·  {took:0.0} s" + (r.Truncated ? "  ·  output was cut short by the agent" : "");
                if (r.Exited && r.ExitCode is not null and not 0) Append($"(exit {r.ExitCode})");
            }
            catch (PveApiException ex)
            {
                Append($"(failed) {ex.Message}");
                statusText.Text = ex.Message.Contains("not running", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("agent", StringComparison.OrdinalIgnoreCase)
                    ? "The guest agent didn't answer. It must be installed and running in the VM, and turned on under Options."
                    : "The command couldn't be started.";
            }
            catch (Exception ex)
            {
                Append($"(failed) {ex.Message}");
                statusText.Text = "The command couldn't be started.";
            }
            finally
            {
                running = false;
                dlg.IsPrimaryButtonEnabled = true;
                ring.IsActive = false; ring.Visibility = Visibility.Collapsed;
                box.SelectAll();
                box.Focus(FocusState.Programmatic);
            }
        }

        // "Run" keeps the dialog open; Close closes it.
        dlg.PrimaryButtonClick += (s, e) => { e.Cancel = true; _ = Run(); };
        box.KeyDown += (s, e) =>
        {
            if (e.Key == VirtualKey.Enter) { e.Handled = true; _ = Run(); }
            else if (e.Key == VirtualKey.Up && RunHistory.Count > 0)
            {
                historyIndex = Math.Max(0, historyIndex - 1);
                box.Text = RunHistory[historyIndex]; box.SelectionStart = box.Text.Length; e.Handled = true;
            }
            else if (e.Key == VirtualKey.Down && RunHistory.Count > 0)
            {
                historyIndex = Math.Min(RunHistory.Count, historyIndex + 1);
                box.Text = historyIndex < RunHistory.Count ? RunHistory[historyIndex] : ""; box.SelectionStart = box.Text.Length; e.Handled = true;
            }
        };
        dlg.Opened += (_, _) => box.Focus(FocusState.Programmatic);
        await dlg.ShowAsync();
    }

    /// <summary>Splits a command line on spaces, keeping "double-quoted parts" together.</summary>
    internal static string[] SplitArgs(string line)
    {
        var args = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        foreach (var ch in line)
        {
            if (ch == '"') { quoted = !quoted; any = true; }
            else if (char.IsWhiteSpace(ch) && !quoted) { if (any) { args.Add(cur.ToString()); cur.Clear(); any = false; } }
            else { cur.Append(ch); any = true; }
        }
        if (any) args.Add(cur.ToString());
        return [.. args];
    }
}
