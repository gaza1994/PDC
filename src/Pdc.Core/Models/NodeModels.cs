namespace Pdc.Core.Models;

/// <summary>A node's status page: versions, CPU, memory, disks and uptime.</summary>
public sealed record NodeSummary(string PveVersion, string Kernel, string CpuModel, int Cpus, int Sockets, string LoadAvg, long Uptime,
    long MemUsed, long MemTotal, long SwapUsed, long SwapTotal, long RootUsed, long RootTotal, string BootMode, double Cpu, double IoWait);

/// <summary>A package with an update available.</summary>
public sealed record PackageUpdate(string Package, string Title, string OldVersion, string Version, string Priority, string Section);

public sealed record AptRepository(int Index, string Types, string Uris, string Suites, string Components, bool Enabled, string? Comment)
{
    public string Line => $"{Types} {Uris} {Suites} {Components}".Trim();
}

public sealed record AptRepoFile(string Path, IReadOnlyList<AptRepository> Repositories);

/// <summary>The standard PVE repositories (enterprise, no-subscription, test, ceph ...) and whether they're configured.</summary>
public sealed record StandardRepo(string Handle, string Name, bool? Enabled, string? Info);

public sealed record AptRepositories(string Digest, IReadOnlyList<AptRepoFile> Files, IReadOnlyList<StandardRepo> Standard, IReadOnlyList<string> Errors);

public sealed record NodeService(string Service, string Name, string Description, string State, string ActiveState, string UnitState)
{
    public bool IsRunning => State == "running" || ActiveState == "active";
}

public sealed record NodeCertificate(string FileName, string Subject, string Issuer, long NotBefore, long NotAfter, string Fingerprint, IReadOnlyList<string> San)
{
    public DateTime Expires => DateTimeOffset.FromUnixTimeSeconds(NotAfter).LocalDateTime;
    public int DaysLeft => (int)Math.Floor((Expires - DateTime.Now).TotalDays);
}
