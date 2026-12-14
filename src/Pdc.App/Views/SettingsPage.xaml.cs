using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;

namespace Pdc.App.Views;

public sealed partial class SettingsPage : Page
{
    private readonly AppState _state = AppState.Current;

    public SettingsPage()
    {
        InitializeComponent();
        var p = _state.Profile!;
        SshUserBox.Text = p.SshUser;
        SshPortBox.Value = p.SshPort;
        GuestUserBox.Text = _state.Settings.GuestSshUser;
        WtBox.IsChecked = _state.Settings.PreferWindowsTerminal;
        ViewerBox.Text = _state.Settings.RemoteViewerPath ?? "";
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        AboutText.Text = $"PDC: PVE Desktop Client {version?.ToString(3)}";
        ShowTools();
        UpdateSourceBox.Text = _state.Settings.UpdateSource ?? "";
        UpdateSourceBox.PlaceholderText = Updates.Source ?? "Not set";
        UpdateStatus.Text = Updates.IsInstalled
            ? $"Installed version {Updates.CurrentVersion}."
            : "This copy runs from a build folder, so it doesn't update itself. Use the installer for updates.";
        RestartUpdateButton.Visibility = Updates.Ready is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdatesButton.IsEnabled = false;
        UpdateRing.IsActive = true;
        UpdateStatus.Text = "Checking…";
        try { UpdateStatus.Text = await Updates.CheckAsync(); }
        catch (Exception ex) { UpdateStatus.Text = "Couldn't check for updates: " + ex.Message; }
        finally
        {
            UpdateRing.IsActive = false;
            CheckUpdatesButton.IsEnabled = true;
            RestartUpdateButton.Visibility = Updates.Ready is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void RestartUpdate_Click(object sender, RoutedEventArgs e) => Updates.RestartToUpdate();

    private void ShowTools()
    {
        var t = _state.Tools;
        static string Line(string name, string? path, string hint) => path is null ? $"✗ {name}: not found. {hint}" : $"✓ {name}: {path}";
        ToolStatus.Text = string.Join("\n",
            Line("ssh", t.HasSsh ? t.Ssh : null, "Settings → System → Optional features → OpenSSH Client"),
            Line("Windows Terminal", t.WindowsTerminal, "winget install Microsoft.WindowsTerminal"),
            Line("mstsc", t.Mstsc, ""),
            Line("remote-viewer", t.RemoteViewer, "winget install RedHat.VirtViewer"));
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var p = _state.Profile!;
        p.SshUser = string.IsNullOrWhiteSpace(SshUserBox.Text) ? "root" : SshUserBox.Text.Trim();
        p.SshPort = double.IsNaN(SshPortBox.Value) ? 22 : (int)SshPortBox.Value;
        _state.Settings.GuestSshUser = string.IsNullOrWhiteSpace(GuestUserBox.Text) ? "root" : GuestUserBox.Text.Trim();
        _state.Settings.PreferWindowsTerminal = WtBox.IsChecked == true;
        _state.Settings.RemoteViewerPath = string.IsNullOrWhiteSpace(ViewerBox.Text) ? null : ViewerBox.Text.Trim();
        _state.Settings.UpdateSource = string.IsNullOrWhiteSpace(UpdateSourceBox.Text) ? null : UpdateSourceBox.Text.Trim();
        _state.SaveSettings();
        ShowTools();
        SavedText.Text = "Saved.";
    }
}
