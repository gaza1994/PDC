namespace Pdc.Core.Launchers;

/// <summary>Finds the native tools PDC launches. Paths can be overridden in settings.</summary>
public sealed class ToolLocator
{
    public string Ssh { get; init; } = "ssh.exe";
    public string Mstsc { get; init; } = "mstsc.exe";
    public string? WindowsTerminal { get; init; }
    public string? RemoteViewer { get; init; }

    /// <summary>pdc-term.exe, shipped next to PDC.exe: bridges a terminal tab to a PVE API shell.</summary>
    public string PdcTerm { get; init; } = Path.Combine(AppContext.BaseDirectory, "pdc-term.exe");

    public bool HasSsh => Ssh != "ssh.exe" || FindOnPath("ssh.exe") is not null;

    public static ToolLocator Detect(string? remoteViewerOverride = null, bool preferWindowsTerminal = true)
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var ssh = FirstExisting(Path.Combine(system, "OpenSSH", "ssh.exe")) ?? FindOnPath("ssh.exe") ?? "ssh.exe";
        var mstsc = FirstExisting(Path.Combine(system, "mstsc.exe")) ?? "mstsc.exe";
        var wt = preferWindowsTerminal
            ? FirstExisting(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe"))
              ?? FindOnPath("wt.exe")
            : null;
        var rv = FirstExisting(remoteViewerOverride) ?? FindOnPath("remote-viewer.exe") ?? FindVirtViewer();
        return new ToolLocator { Ssh = ssh, Mstsc = mstsc, WindowsTerminal = wt, RemoteViewer = rv };
    }

    private static string? FindVirtViewer()
    {
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            foreach (var dir in Directory.EnumerateDirectories(root, "VirtViewer*"))
                if (FirstExisting(Path.Combine(dir, "bin", "remote-viewer.exe")) is { } p) return p;
        }
        return null;
    }

    private static string? FirstExisting(string? path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null;

    public static string? FindOnPath(string exe)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), exe);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }
}
