namespace Pdc.Core.Models;

public enum AuthMode
{
    /// <summary>Username + password (+ optional TOTP), ticket based.</summary>
    Password,
    /// <summary>API token: user@realm!tokenid + secret.</summary>
    ApiToken,
}

/// <summary>A saved connection to a PVE host or cluster. Secrets live in the credential store, never here.</summary>
public sealed class ServerProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>Host name or IP of any cluster member.</summary>
    public string Host { get; set; } = "";
    public int Port { get; set; } = 8006;
    public AuthMode AuthMode { get; set; } = AuthMode.Password;
    /// <summary>For Password mode: e.g. "root". For ApiToken mode: "user@realm!tokenid".</summary>
    public string User { get; set; } = "root";
    public string Realm { get; set; } = "pam";
    /// <summary>SHA-256 fingerprint (hex, colon separated) of an accepted self-signed certificate.</summary>
    public string? PinnedCertFingerprint { get; set; }

    /// <summary>Default SSH user for nodes in this profile.</summary>
    public string SshUser { get; set; } = "root";
    public int SshPort { get; set; } = 22;
    /// <summary>Optional per-node SSH host overrides (node name → host/IP).</summary>
    public Dictionary<string, string> NodeSshHosts
    {
        get => _nodeSshHosts;
        // JSON deserialization hands us a case-sensitive dictionary; node names are case-insensitive.
        set => _nodeSshHosts = new Dictionary<string, string>(value ?? [], StringComparer.OrdinalIgnoreCase);
    }
    private Dictionary<string, string> _nodeSshHosts = new(StringComparer.OrdinalIgnoreCase);

    public string BaseUrl => $"https://{Host}:{Port}";

    public string FullUser => AuthMode == AuthMode.ApiToken || User.Contains('@') ? User : $"{User}@{Realm}";

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Host : Name;
}
