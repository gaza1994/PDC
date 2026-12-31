using System.Diagnostics;
using System.Text;

namespace Pdc.Core.Docker;

/// <summary>
/// A connection to a Docker machine that looks after itself: it finds the VM again if its address
/// changed, updates PDC's helpers on it, and streams figures over one long-lived ssh process.
/// </summary>
public sealed class DockerSession : IDisposable
{
    private readonly DockerMachine _machine;
    private readonly DockerSsh _ssh;
    private readonly Func<CancellationToken, Task<string?>> _findAddress;
    private readonly Action _save;
    private readonly HttpClient _http;
    private CancellationTokenSource? _watch;

    public DockerClient Client { get; }
    public DockerSsh Ssh => _ssh;
    public DockerFigures? Latest { get; private set; }
    /// <summary>Why there are no figures, when they should be arriving but aren't usable.</summary>
    public string? FiguresProblem { get; private set; }
    /// <summary>New figures arrived. Raised on a background thread.</summary>
    public event Action? FiguresChanged;

    /// <param name="findAddress">Asks PVE (the guest agent) for the VM's address now.</param>
    /// <param name="save">Saves the machine after something about it changed.</param>
    public DockerSession(DockerMachine machine, DockerSsh ssh, Func<CancellationToken, Task<string?>> findAddress, Action save)
    {
        (_machine, _ssh, _findAddress, _save) = (machine, ssh, findAddress, save);
        _http = DockerOverSsh.CreateClient(ssh.For);
        Client = new DockerClient(_http);
    }

    /// <summary>Connects, or throws with a reason worth showing.</summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        var hello = _machine.Added ? $"cat {DockerScripts.OwnFolder}/version 2>/dev/null; true" : "cat /etc/pdc-docker 2>/dev/null; true";
        var r = await _ssh.RunAsync(hello, null, TimeSpan.FromSeconds(20), ct: ct);
        if (!r.Ok && await _findAddress(ct) is { } ip && ip != _machine.Address)
        {
            // Its identity is pinned by name rather than address, so another machine that took the
            // old address, or has the new one, is still refused.
            _machine.Address = ip;
            _ssh.UpdateAddress();
            r = await _ssh.RunAsync(hello, null, TimeSpan.FromSeconds(20), ct: ct);
            if (r.Ok) _save();
        }
        if (!r.Ok) throw new IOException($"Couldn't connect to {_machine.Name} at {_machine.Address}: {r.Last}");
        if (_machine.Added)
        {
            var ok = await _ssh.RunAsync("sh -s", DockerScripts.Check, TimeSpan.FromSeconds(30), ct: ct);
            if (!ok.Ok) throw new IOException(ok.Last);
            if (r.Output.Trim() != DockerScripts.OwnVersion && await _ssh.RunAsync("sh -s", DockerScripts.OwnHelpers, TimeSpan.FromSeconds(20), ct: ct) is { Ok: false } bad)
                throw new IOException($"Couldn't put PDC's helpers on {_machine.Name}: {bad.Last}");
        }
        else if (r.Output.Trim() != DockerScripts.HelpersVersion)
        {
            var u = await _ssh.RunAsync(DockerScripts.RunAsRoot, DockerScripts.Helpers, TimeSpan.FromMinutes(1), ct: ct);
            if (!u.Ok) throw new IOException($"Couldn't update PDC's helpers on {_machine.Name}: {u.Last}");
        }
        await Client.VersionAsync(ct);
    }

    /// <summary>The last week of figures, in ten-minute blocks.</summary>
    public async Task<IReadOnlyList<DockerUsage>> WeekAsync(CancellationToken ct = default) => _machine.Added ? [] :
        DockerUsage.ParseAll((await _ssh.RunAsync(DockerScripts.ReadUsage, null, TimeSpan.FromSeconds(30), ct: ct)).Output);

    /// <summary>Starts streaming figures. Costs the machine a little, so only while someone is looking.</summary>
    public void StartWatching()
    {
        if (_watch is not null) return;
        _watch = new CancellationTokenSource();
        var ct = _watch.Token;
        _ = Task.Run(() => WatchAsync(ct), CancellationToken.None);
    }

    public void StopWatching()
    {
        _watch?.Cancel();
        _watch = null;
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var info = _ssh.For("sh -s");
                info.RedirectStandardInput = info.RedirectStandardOutput = true;
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                using var p = Process.Start(info)!;
                using var kill = ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { /* already gone */ } });
                await p.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(DockerScripts.Watch.ReplaceLineEndings("\n") + "\n"), ct);
                p.StandardInput.Close();
                var block = new List<string>();
                while (await p.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    if (line != ".") { block.Add(line); continue; }
                    if (DockerClient.ParseFigures(block) is { } f) (Latest, FiguresProblem) = (f, null);
                    else FiguresProblem = $"The machine sent figures PDC can't read: \"{block.LastOrDefault()}\"";
                    FiguresChanged?.Invoke();
                    block.Clear();
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { /* dropped: try again */ }
            catch (OperationCanceledException) { return; }
            Latest = null;
            FiguresProblem = "The connection for live figures keeps closing. Trying again.";
            FiguresChanged?.Invoke();
            try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { return; }
        }
    }

    public void Dispose()
    {
        StopWatching();
        _http.Dispose();
    }
}
