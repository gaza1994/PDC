namespace Pdc.Core.Storage;

/// <summary>Where PDC keeps its settings and logs: %LOCALAPPDATA%\PDC, or the folder in PDC_DATA_DIR
/// (for a portable copy, testing, or a demo that must not touch the real settings).</summary>
public static class PdcPaths
{
    public static string DataDir { get; } =
        Environment.GetEnvironmentVariable("PDC_DATA_DIR") is { Length: > 0 } custom
            ? Path.GetFullPath(custom)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PDC");

    public static string LogsDir => Path.Combine(DataDir, "logs");
}
