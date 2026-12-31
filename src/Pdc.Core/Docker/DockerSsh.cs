using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Pdc.Core.Storage;

namespace Pdc.Core.Docker;

public sealed record CommandResult(int Code, string Output, string Error)
{
    public bool Ok => Code == 0;
    /// <summary>The last thing it said, for error messages.</summary>
    public string Last => (Error + "\n" + Output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 }
        ? (Error.Trim().Length > 0 ? Error : Output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1]
        : $"exit code {Code}";
}

/// <summary>
/// ssh to one Docker machine. Everything goes in a small ssh config file, so commands need no
/// quoting and terminal tabs can use the same one. ssh can only read a key from a file, so the key
/// is written to a folder only this Windows user can open, and removed by <see cref="Forget"/>.
/// </summary>
public sealed class DockerSsh(DockerMachine machine, string sshExe, string? directory = null)
{
    private const string Alias = "pdc-docker";
    private string Dir { get; } = Path.Combine(directory ?? Path.Combine(PdcPaths.DataDir, "docker"), machine.Id);
    public string ConfigFile => Path.Combine(Dir, "config");
    private string KeyFile => Path.Combine(Dir, "key");
    private string KnownHostsFile => Path.Combine(Dir, "known_hosts");

    public static string KeyTarget(DockerMachine m) => CredentialStore.TargetFor(m.Id, "docker-key");

    /// <summary>Writes the files ssh needs, from the saved machine and the given private key.</summary>
    public void Prepare(string privateKey)
    {
        var dir = new DirectoryInfo(Dir);
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        if (!dir.Exists) { dir.Parent!.Create(); dir.Create(acl); }
        else dir.SetAccessControl(acl);
        File.WriteAllText(KeyFile, privateKey.ReplaceLineEndings("\n").TrimEnd() + "\n");
        File.WriteAllText(KnownHostsFile, string.Concat(machine.HostKeys.Select(k => $"{Alias} {k}\n")));
        File.WriteAllText(ConfigFile, Config());
    }

    internal string Config()
    {
        static string Q(string path) => "\"" + path.Replace("%", "%%") + "\"";
        return $"""
            Host {Alias}
              HostName {machine.Address}
              User {machine.User}
              Port {machine.Port}
              IdentityFile {Q(KeyFile)}
              IdentitiesOnly yes
              IdentityAgent none
              BatchMode yes
              HostKeyAlias {Alias}
              UserKnownHostsFile {Q(KnownHostsFile)}
              StrictHostKeyChecking {(machine.HostKeys.Count > 0 ? "yes" : "accept-new")}
              UpdateHostKeys no
              ConnectTimeout 10
              ServerAliveInterval 15
              ServerAliveCountMax 3
              LogLevel ERROR
            """.ReplaceLineEndings("\n") + "\n";
    }

    /// <summary>After a first connection with no known identity: remember the one it showed.</summary>
    public bool LearnHostKeys()
    {
        if (machine.HostKeys.Count > 0 || !File.Exists(KnownHostsFile)) return false;
        machine.HostKeys = File.ReadAllLines(KnownHostsFile).Select(l => l.Split(' ', 2))
            .Where(p => p.Length == 2 && p[0] == Alias).Select(p => p[1].Trim()).ToList();
        if (machine.HostKeys.Count == 0) return false;
        File.WriteAllText(ConfigFile, Config());
        return true;
    }

    /// <summary>Points ssh at the machine's current address.</summary>
    public void UpdateAddress() => File.WriteAllText(ConfigFile, Config());

    public void Forget() => DeleteDir(Dir);

    private static void DeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use: swept next time */ }
    }

    public ProcessStartInfo For(string command) => new(sshExe, ["-F", ConfigFile, Alias, command]);

    /// <summary>The same, as arguments for a terminal tab. The command must need no quoting.</summary>
    public IReadOnlyList<string> TerminalArgs(params string[] command) => [sshExe, "-F", ConfigFile, "-t", Alias, .. command];

    /// <summary>Runs a command, optionally feeding it input, reporting each line as it arrives.</summary>
    public async Task<CommandResult> RunAsync(string command, string? input, TimeSpan patience, Action<string>? onLine = null, CancellationToken ct = default)
    {
        var info = For(command);
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardOutputEncoding = info.StandardErrorEncoding = Encoding.UTF8;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        using var p = Process.Start(info) ?? throw new IOException("ssh did not start.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(patience);
        async Task<string> Read(StreamReader r)
        {
            var sb = new StringBuilder();
            while (await r.ReadLineAsync(limit.Token) is { } line) { sb.Append(line).Append('\n'); onLine?.Invoke(line); }
            return sb.ToString();
        }
        try
        {
            var so = Read(p.StandardOutput);
            var se = Read(p.StandardError);
            try
            {
                // Scripts must reach Linux with Unix line endings, however this file was saved.
                if (input is not null) await p.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(input.ReplaceLineEndings("\n")), limit.Token);
                p.StandardInput.Close();
            }
            catch (IOException) { /* it ended early; its message says why */ }
            await p.WaitForExitAsync(limit.Token);
            return new CommandResult(p.ExitCode, await so, await se);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            ct.ThrowIfCancellationRequested();
            return new CommandResult(-1, "", $"No answer within {patience.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>
    /// Wraps a command that runs until told to stop. When this side goes away its standard input
    /// ends, and the command is ended with it; otherwise a quiet one would stay behind for good.
    /// </summary>
    internal static string EndsWithUs(string command) =>
        $"{{ {command}; kill $$; }} & p=$!; cat > /dev/null 2>&1; pkill -P $p; kill $p 2>/dev/null";

    /// <summary>Runs a command until it ends or is cancelled, passing on each line. Never throws for a dropped connection.</summary>
    public async Task FollowAsync(string command, Action<string> onLine, CancellationToken ct)
    {
        var info = For(EndsWithUs(command));
        info.RedirectStandardInput = info.RedirectStandardOutput = true;
        info.StandardOutputEncoding = Encoding.UTF8;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        using var p = Process.Start(info) ?? throw new IOException("ssh did not start.");
        using var kill = ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { /* already gone */ } });
        try { while (await p.StandardOutput.ReadLineAsync(ct) is { } line) onLine(line); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { /* over */ }
    }

    /// <summary>Makes an ed25519 key pair without leaving it on disk.</summary>
    public static async Task<(string Private, string Public)> MakeKeyAsync(string keygenExe)
    {
        var dir = Directory.CreateTempSubdirectory("pdc-key-");
        try
        {
            var file = Path.Combine(dir.FullName, "key");
            using var p = Process.Start(new ProcessStartInfo(keygenExe, ["-q", "-t", "ed25519", "-N", "", "-C", "PDC", "-f", file])
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!;
            var err = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) throw new InvalidOperationException("Couldn't make a key: " + err.Trim());
            return (await File.ReadAllTextAsync(file), (await File.ReadAllTextAsync(file + ".pub")).Trim());
        }
        finally { DeleteDir(dir.FullName); }
    }
}
