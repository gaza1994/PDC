using System.Runtime.InteropServices;
using System.Text;
using Pdc.Core.Terminal;

namespace Pdc.Term;

/// <summary>
/// pdc-term: PDC opens this in a Windows Terminal tab. It collects the session from PDC over a
/// private named pipe, connects to the node's API terminal (the same one the PVE web UI's Shell
/// button uses) and passes keystrokes, output and window size back and forth. No SSH, no keys.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Log.Write($"pdc-term {typeof(Program).Assembly.GetName().Version} started, pid {Environment.ProcessId}, args {args.Length}");
        if (args.Length != 2 || args[0] != "--pipe")
        {
            Console.Error.WriteLine("pdc-term is opened by PDC: PVE Desktop Client.");
            return 2;
        }

        TermSession session;
        try
        {
            session = await TermHandoff.ReceiveAsync(args[1]);
        }
        catch (Exception ex)
        {
            return Fail($"Could not get the session from PDC: {ex.Message}");
        }

        try { Console.Title = session.Title; } catch { /* no console title, fine */ }
        Console.Write($"\x1b[90mConnecting to {session.Title}…\x1b[0m\r\n");

        TermProxyConnection conn;
        try
        {
            conn = await TermProxyConnection.ConnectAsync(session);
        }
        catch (Exception ex)
        {
            return Fail($"Could not open the terminal: {ex.Message}");
        }

        Log.Write($"connected to {session.ApiPath}, task {conn.Upid ?? "(none)"}");
        var raw = RawConsole.Enter();
        var stdout = Console.OpenStandardOutput();
        var cts = new CancellationTokenSource();
        var exitCode = 0;
        try
        {
            Console.Write("\x1b[1A\x1b[2K\r"); // drop the "Connecting" line
            if (!conn.InitialOutput.IsEmpty) stdout.Write(conn.InitialOutput.Span);

            var (cols, rows) = RawConsole.Size();
            await conn.ResizeAsync(cols, rows);
            if (!string.IsNullOrEmpty(session.InitialInput))
            {
                if (session.InitialInputDelayMs > 0) await Task.Delay(session.InitialInputDelayMs);
                await conn.SendInputAsync(session.InitialInput);
            }

            var logout = new LogoutWatch();
            var output = Task.Run(async () =>
            {
                var buf = new byte[64 * 1024];
                int n;
                while ((n = await conn.ReceiveAsync(buf, cts.Token)) > 0)
                {
                    stdout.Write(buf, 0, n);
                    stdout.Flush();
                    logout.Saw(buf.AsSpan(0, n));
                }
                Log.Write("node closed the connection");
            });

            // Keystrokes: a blocking console read on its own thread (it ends with the process).
            var input = new Thread(() =>
            {
                try
                {
                    foreach (var chunk in RawConsole.ReadInput())
                    {
                        if (cts.IsCancellationRequested) { AnyKey.Set(); break; } // session over: this key dismisses the error
                        conn.SendInputAsync(chunk, cts.Token).GetAwaiter().GetResult();
                    }
                }
                catch { /* session closed */ }
            }) { IsBackground = true };
            input.Start();

            // Window size, keep-alive, and noticing the shell has exited. The proxy on port 8006 only
            // hangs up once something is sent after the shell ends, so: the web UI's keep-alive every
            // second, and the node's task for this terminal checked every second.
            var housekeeping = Task.Run(async () =>
            {
                var last = (cols, rows);
                var tick = 0;
                bool? lastRunning = true;
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(250, cts.Token);
                    tick++;
                    // The node's terminal (termproxy) only notices the shell has gone when something else
                    // happens. Input makes it read the dead pty and fail its task ("error reading from pty",
                    // shown red in the task log), so after "logout" and a quiet moment PDC hangs up first:
                    // termproxy then ends as a normal client disconnect and its task finishes OK.
                    switch (logout.Check())
                    {
                        case LogoutWatch.Step.Nudge:
                            Log.Write("shell logged out: hanging up");
                            cts.Cancel();
                            continue;
                        case LogoutWatch.Step.GiveUp:
                            Log.Write("shell logged out and node still open: closing");
                            cts.Cancel();
                            continue;
                    }
                    var now = RawConsole.Size();
                    if (now != last) { last = now; await conn.ResizeAsync(now.cols, now.rows, cts.Token); }
                    if (tick % 4 != 0) continue;
                    await conn.PingAsync(cts.Token);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var running = await conn.IsShellRunningAsync(cts.Token);
                    if (running != lastRunning || tick % 40 == 0)
                        Log.Write($"task check: {(running is null ? "unknown (" + conn.LastStatusError + ")" : running.Value ? "running" : "stopped")} in {sw.ElapsedMilliseconds} ms");
                    lastRunning = running;
                    if (running == false)
                    {
                        Log.Write("terminal task stopped: shell exited");
                        await Task.Delay(300, cts.Token); // let the last output arrive
                        cts.Cancel();
                    }
                }
            });

            var finished = await Task.WhenAny(output, housekeeping);
            cts.Cancel();
            try { await finished; }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Write($"error in {(finished == output ? "output" : "housekeeping")}: " + ex);
                raw.Dispose();
                Console.Write($"\r\n\x1b[31mThe connection dropped: {ex.Message}\x1b[0m\r\n\r\nPress any key to close.");
                AnyKey.Wait(); // the keyboard thread owns the console read
                exitCode = 1;
            }
        }
        finally
        {
            raw.Dispose();
            Log.Write($"exiting with {exitCode}");
            _ = conn.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)).ContinueWith(_ => { });
        }
        // Exit now: the keyboard thread is parked in a console read that only a keystroke would end.
        Environment.Exit(exitCode);
        return exitCode;
    }

    private static readonly ManualResetEventSlim AnyKey = new();

    /// <summary>For failures before the session starts (no keyboard thread yet).</summary>
    private static int Fail(string message)
    {
        Console.Write($"\r\n\x1b[31m{message}\x1b[0m\r\n\r\nPress any key to close.");
        try { Console.ReadKey(intercept: true); } catch { }
        return 1;
    }
}

/// <summary>Puts the console into raw VT mode (like a Unix tty in raw mode) and restores it after.</summary>
/// <summary>Last session's events, for diagnosing: %LOCALAPPDATA%\PDC\logs\pdc-term.log (no secrets; earlier sessions kept).</summary>
internal static class Log
{
    private static readonly string File = Init();

    private static string Init()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PDC", "logs");
        try
        {
            Directory.CreateDirectory(dir);
            var f = Path.Combine(dir, "pdc-term.log");
            // Keep earlier sessions, but not forever.
            if (System.IO.File.Exists(f) && new FileInfo(f).Length > 256 * 1024) System.IO.File.Move(f, f + ".1", overwrite: true);
            System.IO.File.AppendAllText(f, Environment.NewLine);
            return f;
        }
        catch { return ""; }
    }

    public static void Write(string msg)
    {
        if (File.Length == 0) return;
        try { System.IO.File.AppendAllText(File, $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}"); } catch { }
    }
}

internal sealed class RawConsole : IDisposable
{
    private const int STD_INPUT = -10, STD_OUTPUT = -11;
    private const uint ENABLE_PROCESSED_INPUT = 0x1, ENABLE_LINE_INPUT = 0x2, ENABLE_ECHO_INPUT = 0x4,
                       ENABLE_WINDOW_INPUT = 0x8, ENABLE_MOUSE_INPUT = 0x10, ENABLE_VIRTUAL_TERMINAL_INPUT = 0x200;
    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x4, DISABLE_NEWLINE_AUTO_RETURN = 0x8;

    private readonly nint _in, _out;
    private readonly uint _inMode, _outMode, _outCp;
    private bool _disposed;

    private RawConsole()
    {
        _in = GetStdHandle(STD_INPUT);
        _out = GetStdHandle(STD_OUTPUT);
        GetConsoleMode(_in, out _inMode);
        GetConsoleMode(_out, out _outMode);
        _outCp = GetConsoleOutputCP();
        SetConsoleOutputCP(65001); // output bytes are UTF-8
        SetConsoleMode(_in, (_inMode & ~(ENABLE_PROCESSED_INPUT | ENABLE_LINE_INPUT | ENABLE_ECHO_INPUT | ENABLE_WINDOW_INPUT | ENABLE_MOUSE_INPUT))
                            | ENABLE_VIRTUAL_TERMINAL_INPUT);
        SetConsoleMode(_out, _outMode | ENABLE_VIRTUAL_TERMINAL_PROCESSING | DISABLE_NEWLINE_AUTO_RETURN);
    }

    public static RawConsole Enter() => new();

    public static (int cols, int rows) Size()
    {
        try { return (Math.Max(Console.WindowWidth, 1), Math.Max(Console.WindowHeight, 1)); }
        catch { return (80, 24); }
    }

    /// <summary>Keystrokes as text, VT sequences included (arrows arrive as ESC [ A and so on).</summary>
    public static IEnumerable<string> ReadInput()
    {
        var h = GetStdHandle(STD_INPUT);
        var buf = new char[4096];
        char? pendingHigh = null;
        while (ReadConsoleW(h, buf, buf.Length, out var n, 0) && n > 0)
        {
            var sb = new StringBuilder(n + 1);
            if (pendingHigh is { } p) { sb.Append(p); pendingHigh = null; }
            sb.Append(buf, 0, n);
            if (char.IsHighSurrogate(sb[^1])) { pendingHigh = sb[^1]; sb.Length--; } // finish the pair next read
            if (sb.Length > 0) yield return sb.ToString();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SetConsoleMode(_in, _inMode);
        SetConsoleMode(_out, _outMode);
        SetConsoleOutputCP(_outCp);
    }

    [DllImport("kernel32.dll")] private static extern nint GetStdHandle(int n);
    [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(nint h, out uint mode);
    [DllImport("kernel32.dll")] private static extern bool SetConsoleMode(nint h, uint mode);
    [DllImport("kernel32.dll")] private static extern uint GetConsoleOutputCP();
    [DllImport("kernel32.dll")] private static extern bool SetConsoleOutputCP(uint cp);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ReadConsoleW(nint h, [Out] char[] buf, int toRead, out int read, nint inputControl);
}
