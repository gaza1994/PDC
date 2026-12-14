using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace Pdc.App.Services;

/// <summary>
/// Updates for an installed PDC (Velopack). At start it checks quietly and downloads any new
/// version; the top bar then offers "Restart to update". Copies run from a build folder don't update.
/// </summary>
public static class Updates
{
    /// <summary>A downloaded update waiting for a restart, if any.</summary>
    public static UpdateInfo? Ready { get; private set; }

    /// <summary>Raised (on the UI thread) when an update has been downloaded.</summary>
    public static event Action? ReadyChanged;

    /// <summary>The source from Settings, else the one the release build baked in.</summary>
    public static string? Source
    {
        get
        {
            var setting = AppState.Current.Settings.UpdateSource;
            if (!string.IsNullOrWhiteSpace(setting)) return setting.Trim();
            var built = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "PdcUpdateSource")?.Value;
            return string.IsNullOrWhiteSpace(built) ? null : built.Trim();
        }
    }

    private static UpdateManager? Manager()
    {
        if (Source is not { } src) return null;
        try
        {
            // A GitHub repo's releases, or a folder / web address holding Velopack's release files.
            return src.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
                ? new UpdateManager(new GithubSource(src, null, false))
                : new UpdateManager(src);
        }
        catch (Exception ex) { Log.Write("update source not usable: " + ex.Message); return null; }
    }

    /// <summary>True when this copy was installed by the PDC installer (so it can update itself).</summary>
    public static bool IsInstalled
    {
        get { try { return new UpdateManager(Path.GetTempPath()).IsInstalled; } catch { return false; } }
    }

    public static string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";

    /// <summary>The quiet check at start: download anything new and offer a restart. Never shows errors.</summary>
    public static async Task CheckInBackgroundAsync()
    {
        if (!IsInstalled) return;
        try { await CheckAsync(); }
        catch (Exception ex) { Log.Write("update check failed: " + ex.Message); }
    }

    /// <summary>Checks for and downloads an update. Returns a line for the Settings page.</summary>
    public static async Task<string> CheckAsync()
    {
        if (!IsInstalled) return "Updates work in the installed copy of PDC (from its installer), not a build folder.";
        if (Manager() is not { } mgr) return "No update source is set.";
        if (Ready is not null) return $"Version {Ready.TargetFullRelease.Version} is downloaded. Restart PDC to update.";
        var info = await mgr.CheckForUpdatesAsync();
        if (info is null) return $"PDC {CurrentVersion} is the latest version.";
        await mgr.DownloadUpdatesAsync(info);
        Ready = info;
        ReadyChanged?.Invoke();
        return $"Version {info.TargetFullRelease.Version} is downloaded. Restart PDC to update.";
    }

    /// <summary>Closes PDC, installs the downloaded update and starts the new version.</summary>
    public static void RestartToUpdate()
    {
        if (Ready is null || Manager() is not { } mgr) return;
        mgr.ApplyUpdatesAndRestart(Ready);
    }
}
