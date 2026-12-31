using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Pdc.App.Services;
using Pdc.Core.Api;
using Pdc.Core.Models;
using Pdc.Core.Storage;

namespace Pdc.App.Views;

public sealed partial class LoginPage : Page
{
    private static bool _autoConnectTried; // once per run: not again after Disconnect
    private readonly AppState _state = AppState.Current;
    private ServerProfile? _editing;
    private bool _loading;

    public LoginPage()
    {
        InitializeComponent();
        BusySlot.Children.Add(SpinnerSlot(Busy));
        AuthBox.SelectedIndex = 0;
        RealmBox.SelectedIndex = 0;
        _loading = true;
        AutoConnectBox.IsChecked = _state.Settings.AutoConnect;
        _loading = false;

        if (_state.Settings.Profiles.Count > 0) ShowSaved();
        else ShowForm(null);

        Loaded += async (_, _) =>
        {
            if (_autoConnectTried || !_state.Settings.AutoConnect) return;
            _autoConnectTried = true;
            if (Ordered().FirstOrDefault() is { } last && StoredSecret(last) is not null)
                await QuickConnectAsync(last);
        };
    }

    // ---------------------------------------------------------------- saved connections

    /// <summary>Last used first, then by name.</summary>
    private IEnumerable<ServerProfile> Ordered() =>
        _state.Settings.Profiles.OrderByDescending(p => p.Id == _state.Settings.LastProfileId).ThenBy(p => p.Name);

    private static string? StoredSecret(ServerProfile p) => CredentialStore.Read(CredentialStore.TargetFor(p.Id, "secret"));

    private void ShowSaved()
    {
        SavedList.Children.Clear();
        foreach (var p in Ordered()) SavedList.Children.Add(BuildSavedRow(p));
        QuickError.Visibility = Visibility.Collapsed;
        FormPanel.Visibility = Visibility.Collapsed;
        QuickPanel.Visibility = Visibility.Visible;
    }

    /// <summary>One saved connection: name, who and where, Connect, and edit.</summary>
    private Border BuildSavedRow(ServerProfile p)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        text.Children.Add(new TextBlock { Text = p.Name, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock
        {
            Text = $"{p.FullUser}  ·  {p.Host}{(p.Port != 8006 ? $":{p.Port}" : "")}",
            Style = (Style)Application.Current.Resources["PdcMono"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        // A server badge in front of the name.
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(9), VerticalAlignment = VerticalAlignment.Center,
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PdcAccentSubtleBrush"],
            Child = new FontIcon { Glyph = "\uE968", FontSize = 16, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PdcAccentTextBrush"] },
        });
        row.Children.Add(text);
        grid.Children.Add(row);

        var busy = new ProgressRing { IsActive = false, Width = 14, Height = 14, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x1C, 0x17, 0x14)) };
        var connectContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        connectContent.Children.Add(SpinnerSlot(busy));
        connectContent.Children.Add(new TextBlock { Text = "Connect" });
        var connect = new Button { Content = connectContent, Style = (Style)Application.Current.Resources["PdcPrimaryButton"], Tag = busy, Padding = new Thickness(16, 6, 16, 6) };
        connect.Click += async (_, _) => await QuickConnectAsync(p, connect);
        Grid.SetColumn(connect, 1);
        grid.Children.Add(connect);

        var edit = new Button
        {
            Content = new FontIcon { Glyph = "\uE70F", FontSize = 13 },
            Style = (Style)Application.Current.Resources["PdcButton"],
            Padding = new Thickness(10, 8, 10, 8),
        };
        ToolTipService.SetToolTip(edit, "Edit or forget this connection");
        edit.Click += (_, _) => ShowForm(p);
        Grid.SetColumn(edit, 2);
        grid.Children.Add(edit);

        return new Border
        {
            Child = grid,
            Padding = new Thickness(14, 10, 10, 10),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = GuestRow.Res("PdcBorderBrush"),
            Background = GuestRow.Res("PdcSurfaceHoverBrush"),
        };
    }

    /// <summary>One click: use the remembered secret; without one, open the form to ask for it.</summary>
    private async Task QuickConnectAsync(ServerProfile p, Button? button = null)
    {
        var secret = StoredSecret(p);
        if (secret is null)
        {
            ShowForm(p);
            SecretBox.Focus(FocusState.Programmatic);
            return;
        }

        var busy = button?.Tag as ProgressRing;
        foreach (var b in SavedList.Children.OfType<Border>().SelectMany(Buttons)) b.IsEnabled = false;
        if (busy is not null) busy.IsActive = true;
        QuickError.Visibility = Visibility.Collapsed;
        try
        {
            var client = await LoginWithPromptsAsync(p, secret);
            if (client is null) return;
            await FinishAsync(client, p);
        }
        catch (Exception ex)
        {
            QuickError.Text = Describe(ex, p);
            QuickError.Visibility = Visibility.Visible;
        }
        finally
        {
            if (busy is not null) busy.IsActive = false;
            foreach (var b in SavedList.Children.OfType<Border>().SelectMany(Buttons)) b.IsEnabled = true;
        }
    }

    private static IEnumerable<Button> Buttons(Border row) => ((Grid)row.Child).Children.OfType<Button>();

    private void AutoConnect_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.Settings.AutoConnect = AutoConnectBox.IsChecked == true;
        _state.SaveSettings();
    }

    private void New_Click(object sender, RoutedEventArgs e) => ShowForm(null);

    private void Back_Click(object sender, RoutedEventArgs e) => ShowSaved();

    // ---------------------------------------------------------------- full form

    private void ShowForm(ServerProfile? profile)
    {
        _editing = profile;
        var p = profile ?? new ServerProfile();
        FormTitle.Text = profile is null ? (_state.Settings.Profiles.Count == 0 ? "Connect" : "New connection") : $"Edit {profile.Name}";
        DeleteButton.Visibility = profile is null ? Visibility.Collapsed : Visibility.Visible;
        BackLink.Visibility = _state.Settings.Profiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NameBox.Text = p.Name;
        HostBox.Text = p.Host;
        PortBox.Value = p.Port;
        AuthBox.SelectedIndex = p.AuthMode == AuthMode.ApiToken ? 1 : 0;
        if (p.AuthMode == AuthMode.ApiToken) TokenIdBox.Text = p.User;
        else { UserBox.Text = p.User; RealmBox.Text = p.Realm; }
        SecretBox.Password = profile is null ? "" : StoredSecret(profile) ?? "";
        ErrorText.Visibility = Visibility.Collapsed;
        QuickPanel.Visibility = Visibility.Collapsed;
        FormPanel.Visibility = Visibility.Visible;
    }

    private void AuthBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var token = AuthBox.SelectedIndex == 1;
        PasswordUserRow.Visibility = token ? Visibility.Collapsed : Visibility.Visible;
        TokenIdBox.Visibility = token ? Visibility.Visible : Visibility.Collapsed;
        SecretBox.Header = token ? "Token secret" : "Password";
    }

    private void SecretBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) Connect_Click(sender, e);
    }

    private ServerProfile BuildProfile()
    {
        var p = _editing ?? new ServerProfile();
        p.Host = HostBox.Text.Trim();
        p.Port = double.IsNaN(PortBox.Value) ? 8006 : (int)PortBox.Value;
        p.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? p.Host : NameBox.Text.Trim();
        p.AuthMode = AuthBox.SelectedIndex == 1 ? AuthMode.ApiToken : AuthMode.Password;
        if (p.AuthMode == AuthMode.ApiToken)
        {
            p.User = TokenIdBox.Text.Trim();
        }
        else
        {
            p.User = UserBox.Text.Trim();
            p.Realm = string.IsNullOrWhiteSpace(RealmBox.Text) ? "pam" : RealmBox.Text.Trim();
        }
        return p;
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var profile = BuildProfile();
        if (string.IsNullOrWhiteSpace(profile.Host)) { ShowError("Enter a host."); return; }
        if (profile.AuthMode == AuthMode.ApiToken && !profile.User.Contains('!'))
        {
            ShowError("Token ID must look like user@realm!tokenid.");
            return;
        }

        SetBusy(true);
        try
        {
            var client = await LoginWithPromptsAsync(profile, SecretBox.Password);
            if (client is null) return;

            if (!_state.Settings.Profiles.Contains(profile)) _state.Settings.Profiles.Add(profile);
            var target = CredentialStore.TargetFor(profile.Id, "secret");
            if (RememberBox.IsChecked == true) CredentialStore.Save(target, profile.FullUser, SecretBox.Password);
            else CredentialStore.Delete(target);

            await FinishAsync(client, profile);
        }
        catch (Exception ex)
        {
            ShowError(Describe(ex, profile));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task FinishAsync(PveClient client, ServerProfile profile)
    {
        _state.SetClient(client); // remembers this as the last used connection
        await _state.RefreshAsync();
        App.MainWindow!.ShowWorkspace();
    }

    private static string Describe(Exception ex, ServerProfile profile) =>
        ex is HttpRequestException or TaskCanceledException ? $"Could not reach {profile.BaseUrl}: {ex.Message}" : ex.Message;

    /// <summary>Logs in, asking the user to trust a new certificate or enter a TOTP code when needed.</summary>
    private async Task<PveClient?> LoginWithPromptsAsync(ServerProfile profile, string secret)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var client = new PveClient(profile);
            try
            {
                if (profile.AuthMode == AuthMode.ApiToken)
                {
                    client.UseApiToken(secret);
                    await client.GetNextIdAsync(); // cheap call to validate the token
                }
                else
                {
                    try
                    {
                        await client.LoginAsync(secret);
                    }
                    catch (TotpRequiredException)
                    {
                        var code = await Dialogs.PromptAsync(XamlRoot, "Two-factor code", "Enter the code from your authenticator app.", "123456");
                        if (code is null) { client.Dispose(); return null; }
                        await client.CompleteTotpAsync(code);
                    }
                }
                return client;
            }
            catch (UntrustedCertificateException cert)
            {
                client.Dispose();
                var trust = await Dialogs.ConfirmAsync(XamlRoot, "Trust this certificate?",
                    $"{profile.Host} presented a certificate that Windows does not trust (PVE hosts use a self-signed one by default).\n\n" +
                    $"{cert.Subject}\n\nSHA-256 fingerprint:\n{cert.Fingerprint}\n\n" +
                    "Check it matches the fingerprint under Node → System → Certificates in the PVE web UI. PDC will remember it for this connection.",
                    "Trust and connect");
                if (!trust) return null;
                profile.PinnedCertFingerprint = cert.Fingerprint;
            }
            catch (PveApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                client.Dispose();
                throw new InvalidOperationException("Login failed: wrong user, realm, password or token.");
            }
        }
        return null;
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_editing is null) return;
        // Their keys sign in as root, so they don't stay behind where nothing could reach them.
        var docker = _state.Settings.DockerMachines.Where(m => m.ProfileId == _editing.Id).ToList();
        if (docker.Count > 0)
        {
            var it = docker.Count == 1 ? "it" : "them";
            if (!await Services.Dialogs.ConfirmAsync(XamlRoot, "Forget this connection?", $"PDC also forgets {string.Join(" and ", docker.Select(m => m.Name))}, the Docker machine{(docker.Count == 1 ? "" : "s")} it manages there, and deletes the key it signs in to {it} with. Nothing on {it} changes. To manage {it} again, connect to the host and add {it} on the Docker page.", "Forget", destructive: true) || _editing is null) return;
            foreach (var m in docker)
            {
                CredentialStore.Delete(Pdc.Core.Docker.DockerSsh.KeyTarget(m));
                _state.Settings.DockerMachines.Remove(m);
            }
        }
        CredentialStore.Delete(CredentialStore.TargetFor(_editing.Id, "secret"));
        _state.Mcp.ForgetChats(_editing);
        _state.Settings.Profiles.Remove(_editing);
        _state.SaveSettings();
        if (_state.Settings.Profiles.Count > 0) ShowSaved();
        else ShowForm(null);
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private readonly ProgressRing Busy = new() { IsActive = false, Width = 16, Height = 16, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x1C, 0x17, 0x14)) };

    private void SetBusy(bool busy)
    {
        Busy.IsActive = busy;
        ConnectButton.IsEnabled = !busy;
        if (busy) ErrorText.Visibility = Visibility.Collapsed;
    }

    /// <summary>A plug icon that turns into the spinner while connecting.</summary>
    private static Grid SpinnerSlot(ProgressRing ring)
    {
        var icon = new FontIcon { Glyph = "\uE703", FontSize = 14 };
        ring.Visibility = Visibility.Collapsed;
        ring.RegisterPropertyChangedCallback(ProgressRing.IsActiveProperty, (_, _) =>
        {
            ring.Visibility = ring.IsActive ? Visibility.Visible : Visibility.Collapsed;
            icon.Visibility = ring.IsActive ? Visibility.Collapsed : Visibility.Visible;
        });
        var g = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(icon);
        g.Children.Add(ring);
        return g;
    }
}
