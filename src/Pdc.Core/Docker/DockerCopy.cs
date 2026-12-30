using System.Diagnostics;
using System.Formats.Tar;
using System.Text;

namespace Pdc.Core.Docker;

/// <summary>How far a copy is. Total is 0 when nobody knows how much there will be.</summary>
public sealed record CopyProgress(string What, long Done, long Total);

/// <summary>Raw data to and from the machine, as opposed to lines of text.</summary>
public interface IDockerCopy
{
    /// <summary>Runs a script and saves what it prints.</summary>
    Task<CommandResult> DownloadAsync(string script, Stream to, Action<long>? copied = null, CancellationToken ct = default);
    /// <summary>Runs a script that reads the data as its input.</summary>
    Task<CommandResult> UploadAsync(string script, Stream from, Action<long>? copied = null, CancellationToken ct = default);
    /// <summary>Runs a script that says "ready", then waits for its input to end before it finishes.</summary>
    Task<IAsyncDisposable> HoldAsync(string script, CancellationToken ct = default);
}

public sealed class DockerCopy(DockerSsh ssh) : IDockerCopy
{
    private const int Piece = 256 * 1024;

    /// <summary>A command that carries its script itself, which leaves its input free for data.</summary>
    internal static string Inline(string script) =>
        $"sh -c 'f=$(mktemp) && echo {Convert.ToBase64String(Encoding.UTF8.GetBytes(script.ReplaceLineEndings("\n") + "\n"))} | base64 -d > $f && sh $f; r=$?; rm -f $f; exit $r'";

    private Process Start(string script)
    {
        var info = ssh.For(Inline(script));
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardOutputEncoding = info.StandardErrorEncoding = Encoding.UTF8;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        return Process.Start(info) ?? throw new IOException("ssh did not start.");
    }

    private static async Task CopyAsync(Stream from, Stream to, Action<long>? copied, CancellationToken ct)
    {
        var piece = new byte[Piece];
        long done = 0;
        for (int n; (n = await from.ReadAsync(piece, ct).ConfigureAwait(false)) > 0;)
        {
            await to.WriteAsync(piece.AsMemory(0, n), ct).ConfigureAwait(false);
            copied?.Invoke(done += n);
        }
    }

    public async Task<CommandResult> DownloadAsync(string script, Stream to, Action<long>? copied = null, CancellationToken ct = default)
    {
        using var p = Start(script);
        p.StandardInput.Close();
        try
        {
            var said = p.StandardError.ReadToEndAsync(ct);
            await CopyAsync(p.StandardOutput.BaseStream, to, copied, ct).ConfigureAwait(false);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            return new CommandResult(p.ExitCode, "", await said.ConfigureAwait(false));
        }
        catch { Stop(p); throw; }
    }

    public async Task<CommandResult> UploadAsync(string script, Stream from, Action<long>? copied = null, CancellationToken ct = default)
    {
        using var p = Start(script);
        try
        {
            var (o, e) = (p.StandardOutput.ReadToEndAsync(ct), p.StandardError.ReadToEndAsync(ct));
            var input = p.StandardInput.BaseStream;
            // Reading the file and writing to ssh fail in the same way, so keep them apart: only
            // the second one means that the other side stopped early and has said why.
            var piece = new byte[Piece];
            long done = 0;
            for (int n; (n = await from.ReadAsync(piece, ct).ConfigureAwait(false)) > 0;)
            {
                try { await input.WriteAsync(piece.AsMemory(0, n), ct).ConfigureAwait(false); }
                catch (IOException) { break; }
                copied?.Invoke(done += n);
            }
            try { p.StandardInput.Close(); } catch (IOException) { /* as above */ }
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            return new CommandResult(p.ExitCode, await o.ConfigureAwait(false), await e.ConfigureAwait(false));
        }
        catch { Stop(p); throw; }
    }

    public async Task<IAsyncDisposable> HoldAsync(string script, CancellationToken ct = default)
    {
        var held = new Held(Start(script));
        try
        {
            if (!await held.ReadyAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException(held.Said.Length > 0 ? held.Said : "The Docker machine didn't answer.");
            return held;
        }
        catch { await held.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private static void Stop(Process p) { try { p.Kill(entireProcessTree: true); } catch { /* already gone */ } }

    private sealed class Held(Process p) : IAsyncDisposable
    {
        private readonly Task<string> _errors = p.StandardError.ReadToEndAsync();
        public string Said { get; private set; } = "";

        public async Task<bool> ReadyAsync(CancellationToken ct)
        {
            while (await p.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.Trim() == "ready") return true;
                Said = line.Trim();
            }
            if (Said.Length == 0) Said = (await _errors.ConfigureAwait(false)).Trim();
            return false;
        }

        /// <summary>Ends its input, and waits for it to put things back. Not cancellable on purpose.</summary>
        public async ValueTask DisposeAsync()
        {
            try { p.StandardInput.Close(); } catch (IOException) { /* it's gone, and does this by itself */ }
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try { await p.WaitForExitAsync(limit.Token).ConfigureAwait(false); } catch (OperationCanceledException) { Stop(p); }
            p.Dispose();
        }
    }
}

/// <summary>Images as TAR files, the way "docker save" and "docker load" do it.</summary>
public static class ImageFiles
{
    public enum Kind { Images, Container, Stack, Unknown }

    private static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";

    /// <summary>What a file holds. A compressed one isn't looked into: that means reading all of it.</summary>
    public static Kind Look(string path)
    {
        using var f = File.OpenRead(path);
        var head = new byte[4];
        var n = f.ReadAtLeast(head, 4, throwOnEndOfStream: false);
        if (n == 4 && head is [(byte)'P', (byte)'K', 3, 4]) return Kind.Stack;
        if (n >= 2 && head is [0x1f, 0x8b, ..]) return Kind.Images;
        f.Position = 0;
        try
        {
            using var tar = new TarReader(f);
            var any = false;
            while (tar.GetNextEntry() is { } e)
            {
                any = true;
                if (e.Name.TrimStart('.', '/') is "manifest.json" or "index.json" or "oci-layout") return Kind.Images;
            }
            return any ? Kind.Container : Kind.Unknown;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException) { return Kind.Unknown; }
    }

    public static string SaveScript(IEnumerable<string> images) => $"# pdc-move save\ndocker save {string.Join(' ', images.Select(Q))}";
    public const string LoadScript = "# pdc-move load\ndocker load";

    /// <summary>The names "docker load" says it loaded.</summary>
    public static IReadOnlyList<string> Loaded(string output) =>
        output.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("Loaded image", StringComparison.Ordinal) && l.Contains(": ")).Select(l => l[(l.IndexOf(": ", StringComparison.Ordinal) + 2)..]).ToList();

    /// <summary>Saves images to a file. Nothing is left behind if it fails or is cancelled.</summary>
    public static Task SaveAsync(IDockerCopy copy, IReadOnlyList<string> images, string path, Action<long>? copied, CancellationToken ct) =>
        WholeAsync(path, async f =>
        {
            var r = await copy.DownloadAsync(SaveScript(images), f, copied, ct).ConfigureAwait(false);
            if (!r.Ok) throw new InvalidOperationException(r.Last);
        });

    public static async Task<IReadOnlyList<string>> LoadAsync(IDockerCopy copy, Stream from, Action<long>? copied, CancellationToken ct)
    {
        var r = await copy.UploadAsync(LoadScript, from, copied, ct).ConfigureAwait(false);
        return r.Ok ? Loaded(r.Output) : throw new InvalidOperationException(r.Last);
    }

    /// <summary>Writes a file under a temporary name, so that a file with the real name is always complete.</summary>
    internal static async Task WholeAsync(string path, Func<FileStream, Task> write)
    {
        var part = path + ".part";
        try
        {
            await using (var f = new FileStream(part, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20)) await write(f).ConfigureAwait(false);
            File.Move(part, path, overwrite: true);
        }
        catch { try { File.Delete(part); } catch (IOException) { /* nothing more to do */ } throw; }
    }
}
