using System.Text.Json.Serialization;

namespace Pdc.Core.Models;

public enum GuestType { Qemu, Lxc }

public static class GuestTypeExtensions
{
    /// <summary>The path segment PVE uses: "qemu" or "lxc".</summary>
    public static string ApiName(this GuestType t) => t == GuestType.Qemu ? "qemu" : "lxc";
    public static GuestType ParseGuestType(string s) =>
        s.Equals("lxc", StringComparison.OrdinalIgnoreCase) ? GuestType.Lxc : GuestType.Qemu;
}

/// <summary>A VM or container as reported by /cluster/resources?type=vm.</summary>
public sealed record Guest
{
    public required GuestType Type { get; init; }
    public required int VmId { get; init; }
    public required string Node { get; init; }
    public string Name { get; init; } = "";
    public string Status { get; init; } = "unknown";
    public bool IsTemplate { get; init; }
    public double Cpu { get; init; }
    public int MaxCpu { get; init; }
    public long Mem { get; init; }
    public long MaxMem { get; init; }
    public long Disk { get; init; }
    public long MaxDisk { get; init; }
    public long Uptime { get; init; }
    public string Tags { get; init; } = "";

    public bool IsRunning => Status == "running";
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"{VmId}" : $"{VmId} ({Name})";
}

public sealed record NodeInfo
{
    public required string Name { get; init; }
    public string Status { get; init; } = "unknown";
    public double Cpu { get; init; }
    public int MaxCpu { get; init; }
    public long Mem { get; init; }
    public long MaxMem { get; init; }
    public long Uptime { get; init; }
    /// <summary>Cluster-reported address (from /cluster/status), if known.</summary>
    public string? Ip { get; init; }

    public bool IsOnline => Status == "online";
}

public sealed record PveTaskStatus(string Status, string? ExitStatus)
{
    public bool IsRunning => Status == "running";
    public bool Succeeded => !IsRunning && ExitStatus == "OK";
}

public sealed record Snapshot(string Name, string Description, long? SnapTime, string? Parent);

public sealed record StorageInfo(string Storage, string Type, string Content, long Avail, long Total);

public sealed record StorageItem(string VolId, string Format, long Size);

public sealed class LoginResult
{
    [JsonPropertyName("ticket")] public string Ticket { get; set; } = "";
    [JsonPropertyName("CSRFPreventionToken")] public string? CsrfToken { get; set; }
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("NeedTFA")] public int? NeedTfa { get; set; }
}
