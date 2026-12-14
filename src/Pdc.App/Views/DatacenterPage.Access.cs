using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Api;
using Pdc.Core.Models;
using Pdc.Core.Storage;

namespace Pdc.App.Views;

/// <summary>Users, API tokens, groups, roles, permissions, realms and two-factor.</summary>
public sealed partial class DatacenterPage
{
    partial void AddAccessTabs(Tabs tabs)
    {
        tabs.Add("users", "Users", UsersView)
            .Add("groups", "Groups", GroupsView)
            .Add("roles", "Roles", RolesView)
            .Add("acl", "Permissions", AclView)
            .Add("realms", "Realms", RealmsView)
            .Add("tfa", "Two-factor", TfaView);
    }

    /// <summary>["a","b"] or "a,b" → "a,b".</summary>
    private static string Csv(string raw)
    {
        if (!raw.StartsWith('[')) return raw;
        try { return string.Join(',', JsonDocument.Parse(raw).RootElement.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString())); }
        catch { return raw; }
    }

    private Task<IReadOnlyList<(string, string)>> GroupOptions() => Options("access/groups", "groupid");
    private Task<IReadOnlyList<(string, string)>> RoleOptions() => Options("access/roles", "roleid");
    private async Task<IReadOnlyList<(string, string)>> Options(string path, string key) => (await Client.GetRowsAsync(path)).Select(r => (r.Get(key), r.Get(key))).OrderBy(x => x.Item1).ToList();

    private static string ExpireText(string unix) => unix is "" or "0" ? "never expires" : "expires " + Ui.Time(unix);

    // ---------------------------------------------------------------- users

    private FrameworkElement UsersView()
    {
        var detail = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var list = new ListSection
        {
            Title = "Users",
            Intro = "Users in the pve realm have a password stored by the host; pam users must also exist on the host as Linux users.",
            Load = () => Client.GetRowsAsync("access/users", new Dictionary<string, string?> { ["full"] = "1" }),
            Describe = r => new RowInfo(r.Get("userid"),
                string.Join("  ·  ", new[] { $"{r.Get("firstname")} {r.Get("lastname")}".Trim(), r.Get("email"), Csv(r.Get("groups")) is { Length: > 0 } g ? "groups " + g : "", ExpireText(r.Get("expire")) }.Where(x => x.Length > 0)),
                "\uE77B", r.Get("comment"), Muted: !r.On("enable", true)),
            AddLabel = "User",
            Fields = row =>
            [
                new Field("userid", "User") { Required = true, CreateOnly = true, Placeholder = "alice@pve" },
                new Field("password", "Password", FieldKind.Password) { CreateOnly = true, Hint = "Only for the pve realm. Change it later with Password." },
                new Field("groups", "Groups", FieldKind.Multi) { LoadOptions = GroupOptions, Decode = Csv },
                new Field("firstname", "First name"),
                new Field("lastname", "Last name"),
                new Field("email", "Email"),
                new Field("expire", "Expires (Unix time, 0 = never)", FieldKind.Number) { Default = "0" },
                new Field("enable", "Enabled", FieldKind.Bool) { Default = "1" },
                new Field("comment", "Comment"),
            ],
            Create = form => Client.PostAsync("access/users", form),
            LoadForEdit = r => Client.GetObjectAsync($"access/users/{PveClient.Seg(r.Get("userid"))}"),
            Update = (r, form) => Client.PutAsync($"access/users/{PveClient.Seg(r.Get("userid"))}", form),
            CanDelete = r => r.Get("userid") != "root@pam",
            Delete = r => Client.DeleteAsync($"access/users/{PveClient.Seg(r.Get("userid"))}"),
            DeleteWarning = r => $"{r.Get("userid")} loses all access, and their API tokens stop working.",
            HeaderActions = [("Make a PDC token…", MakePdcTokenAsync)],
            Actions =
            [
                new RowAction("API tokens", r => { detail.Content = TokensView(r.Get("userid")); return Task.FromResult(false); }),
                new RowAction("Password", r => ChangePasswordAsync(r.Get("userid")), r => r.Get("userid").EndsWith("@pve") || r.Get("userid").EndsWith("@pam")),
                new RowAction("Unlock 2FA", r => Ui.Do(r.Get("userid"), "Two-factor unlocked", c => c.PutAsync($"access/users/{PveClient.Seg(r.Get("userid"))}/unlock-tfa")),
                    r => r.Get("tfa-locked-until").Length > 0 || r.On("totp-locked")),
            ],
        };
        return Stack.Of(list.Build(), detail);
    }

    private async Task<bool> ChangePasswordAsync(string userid)
    {
        var me = Client.Profile.FullUser;
        var form = await Form.ShowAsync(XamlRoot, $"Change password for {userid}",
        [
            new Field("password", "New password", FieldKind.Password) { Required = true },
            new Field("again", "New password again", FieldKind.Password) { Required = true },
            new Field("confirmation-password", $"Your current password ({me})", FieldKind.Password) { Required = true, Hint = "The host asks for it to confirm it's really you." },
        ], null, "Change", userid.EndsWith("@pam") ? "For pam users this changes the Linux password on the host." : null,
        f => f.GetValueOrDefault("password") != f.GetValueOrDefault("again") ? "The new passwords don't match." : (f.GetValueOrDefault("password")?.Length ?? 0) < 8 ? "Use at least 8 characters." : null);
        if (form is null) return false;
        form.Remove("again");
        form["userid"] = userid;
        return await Ui.Do(userid, "Password changed", c => c.PutAsync("access/password", form));
    }

    private FrameworkElement TokensView(string userid)
    {
        var path = $"access/users/{PveClient.Seg(userid)}/token";
        return new ListSection
        {
            Title = $"API tokens for {userid}",
            Intro = "A token's secret is shown once, when it's created. With privilege separation on, the token needs its own permissions.",
            Empty = "No tokens.",
            Load = () => Client.GetRowsAsync(path),
            Describe = r => new RowInfo($"{userid}!{r.Get("tokenid")}", $"{(r.On("privsep", true) ? "separate permissions" : "same permissions as the user")}  ·  {ExpireText(r.Get("expire"))}", "\uE8D7", r.Get("comment")),
            AddLabel = "Token",
            Fields = _ =>
            [
                new Field("tokenid", "Token ID") { Required = true, CreateOnly = true, Placeholder = "automation" },
                new Field("privsep", "Privilege separation", FieldKind.Bool) { Default = "1" },
                new Field("expire", "Expires (Unix time, 0 = never)", FieldKind.Number) { Default = "0" },
                new Field("comment", "Comment"),
            ],
            Create = async form =>
            {
                var id = form["tokenid"]!; form.Remove("tokenid");
                var res = await Client.PostAsync($"{path}/{PveClient.Seg(id)}", form);
                var value = res.TryGetProperty("value", out var v) ? v.GetString() : null;
                await Dialogs.ShowTextAsync(XamlRoot, "Copy the token now", $"Token ID:\n{userid}!{id}\n\nSecret (shown only this once):\n{value}");
            },
            LoadForEdit = r => Client.GetObjectAsync($"{path}/{PveClient.Seg(r.Get("tokenid"))}"),
            Update = (r, form) => Client.PutAsync($"{path}/{PveClient.Seg(r.Get("tokenid"))}", form),
            Delete = r => Client.DeleteAsync($"{path}/{PveClient.Seg(r.Get("tokenid"))}"),
            DeleteWarning = _ => "Anything using this token stops working.",
        }.Build();
    }

    /// <summary>
    /// Creates an API token for the signed-in user and saves it as a second PDC connection, so PDC
    /// can connect without the password (no 2-hour ticket renewals, no 2FA prompt).
    /// </summary>
    private async Task<bool> MakePdcTokenAsync()
    {
        var profile = Client.Profile;
        if (profile.AuthMode == AuthMode.ApiToken) { _state.Info("PDC token", "You're already connected with a token."); return false; }
        var user = profile.FullUser;
        var form = await Form.ShowAsync(XamlRoot, "Make a PDC token",
        [
            new Field("tokenid", "Token ID") { Required = true, Default = "pdc-" + Environment.MachineName.ToLowerInvariant() },
            new Field("privsep", "Separate permissions", FieldKind.Bool) { Default = "0", Hint = "Off: the token can do everything you can. On: you must grant it permissions yourself." },
        ], null, "Create",
        $"Creates an API token for {user} and saves a connection \"{profile} (token)\" that uses it. The secret goes straight into Windows Credential Manager.\n\n"
        + "Note: host shells and Enter container need a root@pam password sign-in; with a token, PDC uses SSH for those instead.");
        if (form is null) return false;
        var id = form["tokenid"]!.Trim();
        try
        {
            var res = await Client.PostAsync($"access/users/{PveClient.Seg(user)}/token/{PveClient.Seg(id)}", new Dictionary<string, string?> { ["privsep"] = form.GetValueOrDefault("privsep") ?? "0", ["comment"] = "Created by PDC" });
            var secret = res.GetProperty("value").GetString()!;
            var p = new ServerProfile
            {
                Name = $"{profile} (token)", Host = profile.Host, Port = profile.Port, AuthMode = AuthMode.ApiToken, User = $"{user}!{id}",
                PinnedCertFingerprint = profile.PinnedCertFingerprint, SshUser = profile.SshUser, SshPort = profile.SshPort, NodeSshHosts = new(profile.NodeSshHosts),
            };
            CredentialStore.Save(CredentialStore.TargetFor(p.Id, "secret"), p.FullUser, secret);
            _state.Settings.Profiles.Add(p);
            _state.SaveSettings();
            _state.Info("PDC token", $"Saved connection \"{p.Name}\"");
            return true;
        }
        catch (Exception ex) { _state.Error("PDC token", ex.Message); return false; }
    }

    // ---------------------------------------------------------------- groups, roles, permissions

    private FrameworkElement GroupsView() => new ListSection
    {
        Title = "Groups", Empty = "No groups.",
        Load = () => Client.GetRowsAsync("access/groups"),
        Describe = r => new RowInfo(r.Get("groupid"), Csv(r.Get("users")).Replace(",", ", "), "\uE716", r.Get("comment")),
        AddLabel = "Group",
        Fields = _ => [new Field("groupid", "Name") { Required = true, CreateOnly = true }, new Field("comment", "Comment")],
        Create = form => Client.PostAsync("access/groups", form),
        Update = (r, form) => Client.PutAsync($"access/groups/{PveClient.Seg(r.Get("groupid"))}", form),
        Delete = r => Client.DeleteAsync($"access/groups/{PveClient.Seg(r.Get("groupid"))}"),
        DeleteWarning = _ => "Members lose the permissions they had through this group.",
    }.Build();

    private FrameworkElement RolesView() => new ListSection
    {
        Title = "Roles", Intro = "Built-in roles can't be changed; make your own for custom sets of privileges.",
        Load = async () => (await Client.GetRowsAsync("access/roles")).OrderBy(r => r.On("special")).ThenBy(r => r.Get("roleid")).ToList(),
        Describe = r => new RowInfo(r.Get("roleid"), r.On("special") ? "built-in" : "custom", "\uE8D7", r.Get("privs").Replace(",", ", ")),
        AddLabel = "Role",
        Fields = _ =>
        [
            new Field("roleid", "Name") { Required = true, CreateOnly = true },
            new Field("privs", "Privileges", FieldKind.Multi) { LoadOptions = PrivilegeOptions },
        ],
        Create = form => Client.PostAsync("access/roles", form),
        CanEdit = r => !r.On("special"),
        LoadForEdit = async r =>
        {
            var o = await Client.GetObjectAsync($"access/roles/{PveClient.Seg(r.Get("roleid"))}");
            return new Dictionary<string, string> { ["roleid"] = r.Get("roleid"), ["privs"] = string.Join(',', o.Where(kv => kv.Value == "1").Select(kv => kv.Key)) };
        },
        Update = (r, form) => Client.PutAsync($"access/roles/{PveClient.Seg(r.Get("roleid"))}", new Dictionary<string, string?> { ["privs"] = form.GetValueOrDefault("privs") ?? "" }),
        CanDelete = r => !r.On("special"),
        Delete = r => Client.DeleteAsync($"access/roles/{PveClient.Seg(r.Get("roleid"))}"),
    }.Build();

    private async Task<IReadOnlyList<(string, string)>> PrivilegeOptions()
    {
        var all = await Client.GetObjectAsync("access/roles/Administrator");
        return all.Keys.Where(k => k != "digest").OrderBy(k => k).Select(k => (k, k)).ToList();
    }

    private FrameworkElement AclView() => new ListSection
    {
        Title = "Permissions",
        Intro = "Who has which role where. A path like /vms/101 or /storage/local; / is everything. Propagate passes it down to everything below.",
        Empty = "Only root@pam has access.",
        Load = async () => (await Client.GetRowsAsync("access/acl")).OrderBy(r => r.Get("path")).ToList(),
        Describe = r => new RowInfo($"{r.Get("path")}  →  {r.Get("ugid")}", $"{r.Get("roleid")}  ·  {r.Get("type")}{(r.On("propagate", true) ? "  ·  propagates" : "")}", "\uE72E"),
        AddLabel = "Permission",
        Fields = _ =>
        [
            new Field("path", "Path", FieldKind.EditChoice) { Required = true, Default = "/", LoadOptions = AclPathOptions },
            new Field("kind", "For", FieldKind.Choice) { Options = [("users", "User"), ("groups", "Group"), ("tokens", "API token")], Default = "users" },
            new Field("users", "User", FieldKind.Choice) { ShowIf = ("kind", ["users"]), LoadOptions = () => Options("access/users", "userid") },
            new Field("groups", "Group", FieldKind.Choice) { ShowIf = ("kind", ["groups"]), LoadOptions = GroupOptions },
            new Field("tokens", "Token") { ShowIf = ("kind", ["tokens"]), Placeholder = "user@pve!tokenid" },
            new Field("roles", "Role", FieldKind.Choice) { Required = true, LoadOptions = RoleOptions },
            new Field("propagate", "Propagate", FieldKind.Bool) { Default = "1" },
        ],
        Create = form =>
        {
            var kind = form.GetValueOrDefault("kind") ?? "users";
            var send = new Dictionary<string, string?> { ["path"] = form["path"], ["roles"] = form["roles"], ["propagate"] = form.GetValueOrDefault("propagate") ?? "1", [kind] = form.GetValueOrDefault(kind) };
            return Client.PutAsync("access/acl", send);
        },
        Delete = r => Client.PutAsync("access/acl", new Dictionary<string, string?>
        {
            ["path"] = r.Get("path"), ["roles"] = r.Get("roleid"), ["delete"] = "1",
            [r.Get("type") switch { "group" => "groups", "token" => "tokens", _ => "users" }] = r.Get("ugid"),
        }),
        DeleteWarning = r => $"{r.Get("ugid")} loses {r.Get("roleid")} on {r.Get("path")}.",
    }.Build();

    private Task<IReadOnlyList<(string, string)>> AclPathOptions()
    {
        IReadOnlyList<(string, string)> list =
        [
            ("/", "/ (everything)"), ("/vms", "/vms (all guests)"), ("/storage", "/storage (all storage)"), ("/nodes", "/nodes"), ("/pool", "/pool"), ("/sdn", "/sdn"),
            .. _state.Guests.OrderBy(g => g.VmId).Select(g => ($"/vms/{g.VmId}", $"/vms/{g.VmId}  ({g.Name})")),
            .. _state.Nodes.Select(n => ($"/nodes/{n.Name}", $"/nodes/{n.Name}")),
        ];
        return Task.FromResult(list);
    }

    // ---------------------------------------------------------------- realms and two-factor

    private FrameworkElement RealmsView() => new ListSection
    {
        Title = "Realms", Intro = "Where users sign in from: Linux (pam), PVE's own users (pve), or a directory (LDAP, Active Directory, OpenID).",
        Load = () => Client.GetRowsAsync("access/domains"),
        Describe = r => new RowInfo(r.Get("realm"), r.Get("type") + (r.On("default") ? "  ·  default" : ""), "\uE8D4", r.Get("comment")),
        AddLabel = "Realm",
        Fields = row =>
        [
            new Field("realm", "Name") { Required = true, CreateOnly = true },
            new Field("type", "Type", FieldKind.Choice) { Options = [("ldap", "LDAP"), ("ad", "Active Directory"), ("openid", "OpenID Connect")], Default = "ad", CreateOnly = true },
            new Field("server1", "Server") { ShowIf = ("type", ["ldap", "ad"]) },
            new Field("server2", "Fallback server") { ShowIf = ("type", ["ldap", "ad"]) },
            new Field("domain", "Domain") { ShowIf = ("type", ["ad"]), Placeholder = "corp.example.com" },
            new Field("base_dn", "Base DN") { ShowIf = ("type", ["ldap"]), Placeholder = "dc=example,dc=com" },
            new Field("user_attr", "User attribute") { ShowIf = ("type", ["ldap"]), Placeholder = "uid" },
            new Field("bind_dn", "Bind user") { ShowIf = ("type", ["ldap", "ad"]) },
            new Field("password", "Bind password", FieldKind.Password) { ShowIf = ("type", ["ldap", "ad"]), KeepWhenEmpty = true },
            new Field("mode", "Connection", FieldKind.Choice) { ShowIf = ("type", ["ldap", "ad"]), Options = [("ldap", "LDAP"), ("ldaps", "LDAPS"), ("ldap+starttls", "STARTTLS")], Default = "ldap" },
            new Field("issuer-url", "Issuer URL") { ShowIf = ("type", ["openid"]) },
            new Field("client-id", "Client ID") { ShowIf = ("type", ["openid"]) },
            new Field("client-key", "Client key", FieldKind.Password) { ShowIf = ("type", ["openid"]), KeepWhenEmpty = true },
            new Field("autocreate", "Create users on first sign-in", FieldKind.Bool) { ShowIf = ("type", ["openid"]) },
            new Field("default", "Default realm on the sign-in page", FieldKind.Bool),
            new Field("tfa", "Require two-factor") { Placeholder = "type=oath" },
            new Field("comment", "Comment"),
        ],
        Create = form => Client.PostAsync("access/domains", form),
        LoadForEdit = r => Client.GetObjectAsync($"access/domains/{PveClient.Seg(r.Get("realm"))}"),
        Update = (r, form) => Client.PutAsync($"access/domains/{PveClient.Seg(r.Get("realm"))}", form),
        CanDelete = r => r.Get("type") is not ("pam" or "pve"),
        Delete = r => Client.DeleteAsync($"access/domains/{PveClient.Seg(r.Get("realm"))}"),
        Actions = [new RowAction("Sync users", r => Ui.Run($"Sync realm {r.Get("realm")}", c => c.PostTaskAsync($"access/domains/{PveClient.Seg(r.Get("realm"))}/sync", new Dictionary<string, string?> { ["scope"] = "both", ["remove-vanished"] = "acl;entry;properties" })),
            r => r.Get("type") is "ldap" or "ad")],
    }.Build();

    private FrameworkElement TfaView()
    {
        var me = Client.Profile.FullUser;
        return new ListSection
        {
            Title = "Two-factor",
            Intro = "Second factors per user. To add an authenticator app or security key for yourself, use the web UI once (it needs to show a QR code or talk to the key); recovery keys can be made here.",
            Empty = "No one has two-factor set up.",
            Load = async () =>
            {
                var users = await Client.GetAsync("access/tfa");
                var rows = new List<Dictionary<string, string>>();
                foreach (var u in users.EnumerateArray())
                {
                    var uid = u.GetProperty("userid").GetString() ?? "";
                    if (u.TryGetProperty("entries", out var es))
                        foreach (var e in es.EnumerateArray())
                            rows.Add(new Dictionary<string, string>
                            {
                                ["userid"] = uid, ["id"] = e.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "", ["type"] = e.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "",
                                ["description"] = e.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "", ["created"] = e.TryGetProperty("created", out var c) ? c.ToString() : "",
                                ["enable"] = e.TryGetProperty("enable", out var en) && en.ValueKind == JsonValueKind.False ? "0" : "1",
                            });
                }
                return rows;
            },
            Describe = r => new RowInfo($"{r.Get("userid")}  ·  {r.Get("type")}", $"{r.Get("description")}  ·  added {Ui.Time(r.Get("created"))}", "\uE8D7", Muted: r.Get("enable") == "0"),
            HeaderActions =
            [
                ("Recovery keys for me…", async () =>
                {
                    var f = await Form.ShowAsync(XamlRoot, "New recovery keys",
                        [new Field("password", $"Your password ({me})", FieldKind.Password) { Required = true }], null, "Create",
                        "Creates one-time keys you can use if you lose your authenticator. Any previous recovery keys stop working.");
                    if (f is null) return false;
                    try
                    {
                        var res = await Client.PostAsync($"access/tfa/{PveClient.Seg(me)}", new Dictionary<string, string?> { ["type"] = "recovery", ["password"] = f["password"] });
                        var keys = res.TryGetProperty("recovery", out var k) ? string.Join("\n", k.EnumerateArray().Select(x => x.GetString())) : res.ToString();
                        await Dialogs.ShowTextAsync(XamlRoot, "Save these recovery keys now", keys);
                        return true;
                    }
                    catch (Exception ex) { _state.Error("Recovery keys", ex.Message); return false; }
                }),
            ],
            Actions =
            [
                new RowAction("Remove", async r =>
                {
                    var f = await Form.ShowAsync(XamlRoot, $"Remove {r.Get("type")} for {r.Get("userid")}?",
                        [new Field("password", $"Your password ({me})", FieldKind.Password) { Required = true }], null, "Remove",
                        "They'll be able to sign in without this factor.");
                    return f is not null && await Ui.Do(r.Get("userid"), "Removed", c => c.DeleteAsync($"access/tfa/{PveClient.Seg(r.Get("userid"))}/{PveClient.Seg(r.Get("id"))}", new Dictionary<string, string?> { ["password"] = f["password"] }));
                }, Danger: true),
            ],
        }.Build();
    }
}
