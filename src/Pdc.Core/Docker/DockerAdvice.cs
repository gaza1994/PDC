using System.Globalization;

namespace Pdc.Core.Docker;

/// <summary>The machine's figures at one moment. Busy is in cores (1.5 = one and a half cores busy).</summary>
public sealed record DockerUsage(DateTimeOffset Time, double Busy, int Cores, long MemUsedKb, long MemTotalKb, long DiskUsedKb, long DiskTotalKb)
{
    /// <summary>"time busy-cores-x100 cores mem-used mem-total disk-used disk-total", or null.</summary>
    public static DockerUsage? Parse(string line)
    {
        var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length != 7) return null;
        var n = new double[7];
        for (var i = 0; i < 7; i++) if (!double.TryParse(p[i], CultureInfo.InvariantCulture, out n[i])) return null;
        return new DockerUsage(DateTimeOffset.FromUnixTimeSeconds((long)n[0]), n[1] / 100, (int)n[2], (long)n[3], (long)n[4], (long)n[5], (long)n[6]);
    }

    public static IReadOnlyList<DockerUsage> ParseAll(string text) => text.Split('\n').Select(Parse).OfType<DockerUsage>().ToList();
}

/// <summary>What the VM has now, and what the host could still give it.</summary>
public sealed record DockerRoom(int MemoryGb, int Cores, int DiskGb, int SpareMemoryGb, int HostCores, int SpareDiskGb);

public enum Resource { Memory, Cores, Disk }

/// <summary>One resource on the card. Percentages are of what the machine has now.</summary>
public sealed record ResourceView(Resource Kind, double Now, double Peak, bool Tight, bool Plenty, int Has, int? Next, string? Why)
{
    /// <summary>A size it could drop to, after a quiet week.</summary>
    public int? Less { get; init; }
}

/// <summary>Turns a week of figures into plain advice. Thresholds are starting points, to tune with real use.</summary>
public static class DockerAdvice
{
    private static readonly int[] MemorySizes = [2, 3, 4, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128, 192, 256];
    private static readonly int[] CoreCounts = [1, 2, 4, 6, 8, 12, 16, 24, 32, 48, 64];

    /// <summary>
    /// Memory the host can still promise: its total, less a reserve for itself (2 GB or a tenth), less
    /// everything its running guests are allowed to use, whether or not they're using it.
    /// </summary>
    public static int SpareMemoryGb(long hostTotal, IEnumerable<long> runningGuestsMax)
    {
        var reserve = Math.Max(2L << 30, hostTotal / 10);
        return (int)Math.Max(0, (hostTotal - reserve - runningGuestsMax.Sum()) >> 30);
    }

    public static int? NextMemory(int has) => MemorySizes.Cast<int?>().FirstOrDefault(s => s > has);
    public static int? NextCores(int has, int hostCores) => has >= hostCores ? null : Math.Min(hostCores, CoreCounts.FirstOrDefault(c => c > has, hostCores));
    public static int NextDisk(int has) => (has + Math.Max(10, has / 2) + 9) / 10 * 10;

    public static IReadOnlyList<ResourceView> For(IReadOnlyList<DockerUsage> week, DockerUsage now, DockerRoom room)
    {
        static double Pct(double part, double whole) => whole <= 0 ? 0 : Math.Clamp(part / whole * 100, 0, 100);
        // Enough of a week to call it quiet.
        var wholeWeek = week.Count > 0 && now.Time - week[0].Time > TimeSpan.FromDays(6);

        // Memory: against what it has now, so advice settles down straight after a bump.
        var memNow = Pct(now.MemUsedKb, now.MemTotalKb);
        var memPeak = Math.Max(memNow, week.Count == 0 ? 0 : Pct(week.Max(u => u.MemUsedKb), now.MemTotalKb));
        var memTight = memPeak > 85;
        int? memNext = NextMemory(room.MemoryGb);
        string? memWhy = null;
        if (memNext is { } mn && mn - room.MemoryGb > room.SpareMemoryGb)
        {
            memNext = room.SpareMemoryGb > 0 ? room.MemoryGb + room.SpareMemoryGb : null;
            if (memNext is null) memWhy = "the host has no memory to spare";
        }
        int? memLess = wholeWeek && memPeak < 30 ? MemorySizes.LastOrDefault(s => s < room.MemoryGb) : null;

        // Cores: half an hour at full stretch counts, a short spike doesn't.
        var cpuNow = Pct(now.Busy, now.Cores);
        var cpuPeak = Math.Max(week.Count == 0 ? cpuNow : 0, week.Count == 0 ? 0 : week.Max(u => Pct(u.Busy, now.Cores)));
        var run = 0; var longest = 0;
        foreach (var u in week) { run = Pct(u.Busy, now.Cores) > 80 ? run + 1 : 0; longest = Math.Max(longest, run); }
        var cpuTight = longest >= 3;
        var coreNext = NextCores(room.Cores, room.HostCores);
        int? coreLess = wholeWeek && cpuPeak < 30 ? CoreCounts.LastOrDefault(c => c < room.Cores) : null;

        // Disk: only what's used now matters, as it doesn't come and go.
        var diskNow = Pct(now.DiskUsedKb, now.DiskTotalKb);
        var diskPeak = Math.Max(diskNow, week.Count == 0 ? 0 : Pct(week.Max(u => u.DiskUsedKb), now.DiskTotalKb));
        int? diskNext = NextDisk(room.DiskGb);
        string? diskWhy = null;
        // Leave the storage a little room of its own.
        if (diskNext - room.DiskGb > room.SpareDiskGb - 5) { diskNext = null; diskWhy = "its storage is nearly full"; }

        return
        [
            new(Resource.Memory, memNow, memPeak, memTight, !memTight && memPeak < 70, room.MemoryGb, memNext, memWhy) { Less = memLess is 0 ? null : memLess },
            new(Resource.Cores, cpuNow, cpuPeak, cpuTight, !cpuTight && cpuPeak < 70, room.Cores, coreNext, coreNext is null ? "it already has every core the host has" : null) { Less = coreLess is 0 ? null : coreLess },
            new(Resource.Disk, diskNow, diskPeak, diskNow > 80, diskNow < 70, room.DiskGb, diskNext, diskWhy),
        ];
    }
}
