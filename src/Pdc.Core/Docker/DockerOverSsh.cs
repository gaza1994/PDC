using System.Diagnostics;
using System.Text;

namespace Pdc.Core.Docker;

/// <summary>
/// An HttpClient for the Docker Engine API whose connections are ssh processes running
/// "docker system dial-stdio", so no Docker port is ever opened on the network.
/// </summary>
public static class DockerOverSsh
{
    /// <param name="ssh">Makes the ssh command for a remote command line.</param>
    public static HttpClient CreateClient(Func<string, ProcessStartInfo> ssh)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = (_, _) => ValueTask.FromResult<Stream>(ProcessStream.Start(ssh("docker system dial-stdio"))),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            UseProxy = false,
            MaxConnectionsPerServer = 4, // each one is an ssh process, and sshd turns away bursts of them
        };
        return new HttpClient(handler) { BaseAddress = new Uri("http://docker/"), Timeout = Timeout.InfiniteTimeSpan };
    }
}

/// <summary>A process's stdin and stdout as one two-way stream. Disposing it ends the process.</summary>
public sealed class ProcessStream : Stream
{
    private readonly Process _process;
    private readonly Stream _in, _out;
    private readonly StringBuilder _errors = new();
    private int _disposed;

    private ProcessStream(Process p)
    {
        _process = p;
        _in = p.StandardInput.BaseStream;
        _out = p.StandardOutput.BaseStream;
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_errors) _errors.AppendLine(e.Data); };
        p.BeginErrorReadLine();
    }

    public static ProcessStream Start(ProcessStartInfo info)
    {
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        return new ProcessStream(Process.Start(info) ?? throw new IOException($"{info.FileName} did not start."));
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        // A pipe read can't be cancelled on Windows, so cancelling ends the process, which ends the read.
        using var stop = ct.Register(Kill);
        int n;
        try { n = await _out.ReadAsync(buffer, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { n = 0; }
        ct.ThrowIfCancellationRequested();
        if (n == 0 && buffer.Length > 0 && _disposed == 0 && _process.WaitForExit(2000) && _process.ExitCode != 0)
        {
            string why;
            lock (_errors) why = _errors.ToString().Trim();
            throw new IOException(why.Length > 0 ? why : $"The connection ended with exit code {_process.ExitCode}.");
        }
        return n;
    }

    public override Task<int> ReadAsync(byte[] b, int offset, int count, CancellationToken ct) => ReadAsync(b.AsMemory(offset, count), ct).AsTask();
    public override int Read(byte[] b, int offset, int count) => ReadAsync(b.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        await _in.WriteAsync(buffer, ct);
        await _in.FlushAsync(ct);
    }

    public override Task WriteAsync(byte[] b, int offset, int count, CancellationToken ct) => WriteAsync(b.AsMemory(offset, count), ct).AsTask();
    public override void Write(byte[] b, int offset, int count) { _in.Write(b, offset, count); _in.Flush(); }
    public override void Flush() => _in.Flush();
    public override Task FlushAsync(CancellationToken ct) => _in.FlushAsync(ct);

    private void Kill()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { /* already gone */ }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Kill();
            _process.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>
/// Docker's log stream for containers without a terminal: frames of an 8-byte header
/// (stream number, three zeros, big-endian length) followed by that much text.
/// </summary>
public static class DockerLogFrames
{
    public static async IAsyncEnumerable<(bool IsError, string Text)> ReadAsync(Stream s,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var head = new byte[8];
        while (await s.ReadAtLeastAsync(head, 8, throwOnEndOfStream: false, ct) == 8)
        {
            var body = new byte[System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(4))];
            await s.ReadExactlyAsync(body, ct);
            yield return (head[0] == 2, Encoding.UTF8.GetString(body));
        }
    }
}
