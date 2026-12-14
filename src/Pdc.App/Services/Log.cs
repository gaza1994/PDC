namespace Pdc.App.Services;

/// <summary>
/// App errors worth diagnosing, at %LOCALAPPDATA%\PDC\logs\pdc.log. No secrets: only what failed and why.
/// </summary>
public static class Log
{
    private static readonly string File = Init();

    private static string Init()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PDC", "logs");
            Directory.CreateDirectory(dir);
            var f = Path.Combine(dir, "pdc.log");
            if (System.IO.File.Exists(f) && new FileInfo(f).Length > 256 * 1024) System.IO.File.Move(f, f + ".1", overwrite: true);
            return f;
        }
        catch { return ""; }
    }

    public static void Write(string msg)
    {
        if (File.Length == 0) return;
        try { System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}"); } catch { }
    }
}
