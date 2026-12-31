using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pdc.Core.Mcp;

/// <summary>
/// PDC's end of the pipe. It only listens while MCP is on. "post" runs something on the app's own
/// thread, which is where the host lives.
/// </summary>
public sealed class McpPipeServer(string name, McpHost host, Func<Func<Task>, Task> post) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<(McpApp App, NamedPipeServerStream Pipe)> _open = [];
    private CancellationTokenSource? _listening;

    public void Listen(bool on)
    {
        lock (_lock)
        {
            if (on == _listening is not null) return;
            if (on) { _listening = new(); _ = AcceptAsync(_listening.Token); return; }
            _listening!.Cancel();
            _listening = null;
        }
        Close(null);
    }

    /// <summary>Closes an app's connections, or all of them.</summary>
    public void Close(McpApp? app)
    {
        List<NamedPipeServerStream> gone;
        lock (_lock) { gone = [.. _open.Where(o => app is null || o.App == app).Select(o => o.Pipe)]; _open.RemoveAll(o => gone.Contains(o.Pipe)); }
        foreach (var p in gone) p.Dispose();
    }

    private async Task AcceptAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct);
                _ = ServeAsync(pipe, ct);
            }
            catch (OperationCanceledException) { pipe?.Dispose(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pipe?.Dispose();
                try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var writing = new SemaphoreSlim(1, 1);
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(ct);
        McpApp? app = null;
        var calls = new List<Task>();
        try
        {
            var reader = new McpPipe.Reader(pipe);
            using (var soon = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                soon.CancelAfter(TimeSpan.FromSeconds(10));
                if (await McpPipe.ReadAsync(reader, soon.Token) is not { } hello) return;
                var program = Starter(pipe);
                await post(() => { app = host.Meet((string?)hello["app"] ?? "", program); app.Connections++; return Task.CompletedTask; });
            }
            lock (_lock) { if (ct.IsCancellationRequested) return; _open.Add((app!, pipe)); }
            while (await McpPipe.ReadAsync(reader, gone.Token) is { } m)
            {
                calls.RemoveAll(c => c.IsCompleted);
                if (calls.Count >= 20) await Task.WhenAny(calls); // a queue, not a flood
                calls.Add(AnswerAsync(pipe, writing, app!, m, gone.Token));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or JsonException or InvalidDataException or InvalidOperationException) { /* it hung up, or isn't one of ours */ }
        finally
        {
            gone.Cancel();
            lock (_lock) _open.RemoveAll(o => o.Pipe == pipe);
            pipe.Dispose();
            try { await Task.WhenAll(calls); } catch { /* each has said so itself */ }
            if (app is not null) await post(() => { app.Connections--; return Task.CompletedTask; });
        }
    }

    private async Task AnswerAsync(NamedPipeServerStream pipe, SemaphoreSlim writing, McpApp app, JsonObject m, CancellationToken ct)
    {
        try
        {
            (string Text, bool Error) r = ("", true);
            await post(async () => r = await host.CallAsync(app, m["tool"]?.GetValue<string>() ?? "", m["arguments"] as JsonObject ?? [], ct));
            await writing.WaitAsync(ct);
            try { await McpPipe.WriteAsync(pipe, new JsonObject { ["id"] = m["id"]?.DeepClone(), ["text"] = r.Text, ["error"] = r.Error }, ct); }
            finally { writing.Release(); }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { /* nobody left to tell */ }
    }

    public void Dispose() => Listen(false);

    // ---------------------------------------------------------------- who is it?

    /// <summary>
    /// The program that started pdc-mcp.exe. It helps the user recognise the app; it isn't proof, as
    /// any program of theirs could start one.
    /// </summary>
    private static string Starter(NamedPipeServerStream pipe)
    {
        try
        {
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid)) return "";
            var found = "";
            // Many apps start it through a command prompt, which says nothing about the app.
            for (var i = 0; i < 3; i++)
            {
                using var child = Process.GetProcessById((int)pid);
                if (NtQueryInformationProcess(child.Handle, 0, out var info, Marshal.SizeOf<BasicInfo>(), out _) != 0) break;
                try
                {
                    using var parent = Process.GetProcessById((int)info.Parent);
                    // Numbers are used again: a "parent" that's younger isn't the one that started it.
                    if (parent.StartTime > child.StartTime) break;
                    found = parent.MainModule?.FileName ?? "";
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { break; }
                if (!Path.GetFileName(found).Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)) break;
                pid = (uint)info.Parent;
            }
            return found;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return ""; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { public nint Exit, Peb, Affinity, Priority, Id, Parent; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(nint pipe, out uint pid);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int what, out BasicInfo info, int size, out int got);
}
