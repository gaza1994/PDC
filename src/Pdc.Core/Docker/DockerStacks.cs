using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Pdc.Core.Docker;

/// <summary>A stack: a compose file on the machine, containers made from one, or both. File is empty when PDC can't edit it.</summary>
public sealed record DockerStack(string Name, string Folder, string File, IReadOnlyList<DockerContainer> Containers)
{
    public int Running => Containers.Count(c => c.IsRunning);
    /// <summary>In the folder PDC looks after, so removing it may tidy up its files.</summary>
    public bool IsOurs => Folder == $"{DockerStacks.Root}/{Name}";
    public bool Failed => Containers.Any(c => c.Failed);
    /// <summary>What to call a container within its stack: its service, unless several share that.</summary>
    public string NameOf(DockerContainer c) => c.Service.Length == 0 || Containers.Count(x => x.Service == c.Service) > 1 ? c.Name : c.Service;
}

/// <summary>A stack's files as they are on the machine. Hash: of both, to notice if they change there meanwhile.</summary>
public sealed record StackSource(string Compose, string Env, string Hash);

/// <summary>Reads, saves and runs stacks, with the machine's own docker compose.</summary>
public sealed partial class DockerStacks(Func<string, string?, TimeSpan, Action<string>?, CancellationToken, Task<CommandResult>> run)
{
    public const string Root = "/opt/stacks";
    private static readonly string[] FileNames = ["compose.yaml", "compose.yml", "docker-compose.yaml", "docker-compose.yml"];
    /// <summary>Someone changed the file on the machine since it was opened.</summary>
    private const int ChangedMeanwhile = 9;
    /// <summary>A stack that was removed left its .env here, with other values.</summary>
    private const int EnvWasKept = 10;

    /// <summary>Runs a script from standard input, saved first so docker can't swallow the rest of it.</summary>
    internal const string RunScript = "sh -c 'f=$(mktemp) && cat > $f && sh $f < /dev/null 2>&1; r=$?; rm -f $f; exit $r'";

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]*$")] private static partial Regex GoodName();
    public static bool IsName(string s) => s.Length <= 60 && GoodName().IsMatch(s);

    private static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";
    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    /// <summary>The stacks that have a file under <see cref="Root"/>, as name and file name.</summary>
    public async Task<IReadOnlyList<(string Name, string File)>> FilesAsync(CancellationToken ct = default)
    {
        var r = await run(RunScript, $"""
            # pdc-stack list
            cd {Root} 2>/dev/null || exit 0
            for d in */; do for f in {string.Join(' ', FileNames)}; do [ -f "$d$f" ] && echo "$d$f" && break; done; done
            true
            """, TimeSpan.FromSeconds(20), null, ct);
        if (!r.Ok) throw new IOException(r.Last);
        return r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split('/', 2)).Where(p => p.Length == 2 && FileNames.Contains(p[1])).Select(p => (p[0], p[1])).ToList();
    }

    /// <summary>Puts files and containers together.</summary>
    public static IReadOnlyList<DockerStack> Combine(IReadOnlyList<(string Name, string File)> files, IReadOnlyList<DockerContainer> containers)
    {
        var made = containers.Where(c => c.Stack.Length > 0).GroupBy(c => c.Stack).ToDictionary(g => g.Key, g => g.ToList());
        var list = files.Select(f =>
        {
            var own = made.GetValueOrDefault(f.Name, []);
            // Another folder's stack can have the same name as a folder here.
            var folder = own.FirstOrDefault()?.StackFolder is { Length: > 0 } w ? w : $"{Root}/{f.Name}";
            return folder == $"{Root}/{f.Name}" ? new DockerStack(f.Name, folder, f.File, own) : FromContainers(f.Name, own);
        }).ToList();
        list.AddRange(made.Where(m => files.All(f => f.Name != m.Key)).Select(m => FromContainers(m.Key, m.Value)));
        return list.OrderBy(s => s.Name, StringComparer.Ordinal).ToList();

        static DockerStack FromContainers(string name, List<DockerContainer> own)
        {
            var (folder, file) = (own[0].StackFolder, own[0].StackFile);
            // Several files, or a file kept elsewhere: only its containers can be managed.
            var one = !file.Contains(',') && folder.Length > 0 && file.StartsWith(folder + "/", StringComparison.Ordinal) && !file[(folder.Length + 1)..].Contains('/');
            return new(name, folder, one ? file[(folder.Length + 1)..] : "", own);
        }
    }

    public async Task<StackSource> ReadAsync(DockerStack s, CancellationToken ct = default)
    {
        var r = await run(RunScript, $"""
            # pdc-stack read {s.Name}
            cd {Q(s.Folder)} || exit 1
            if [ ! -r {Q(s.File)} ]; then echo "PDC isn't allowed to read "{Q(s.Folder + "/" + s.File)}; exit 1; fi
            base64 -w0 {Q(s.File)}; echo
            [ -r .env ] && base64 -w0 .env; echo
            """, TimeSpan.FromSeconds(20), null, ct);
        if (!r.Ok) throw new IOException(r.Last);
        var p = r.Output.Split('\n');
        var (compose, env) = (Convert.FromBase64String(p[0].Trim()), Convert.FromBase64String(p.Length > 1 ? p[1].Trim() : ""));
        return new(Encoding.UTF8.GetString(compose), Encoding.UTF8.GetString(env), Hash(compose, env));
    }

    /// <summary>The .env that a removed stack of this name left behind, or "".</summary>
    public async Task<string> KeptEnvAsync(string name, CancellationToken ct = default)
    {
        var r = await run(RunScript, $"# pdc-stack kept-env {name}\nbase64 -w0 {Q($"{Root}/{name}/.env")}\n", TimeSpan.FromSeconds(20), null, ct);
        return r.Ok ? Encoding.UTF8.GetString(Convert.FromBase64String(r.Output.Trim())) : throw new IOException(r.Last);
    }

    public static string Hash(string compose, string env) => Hash(Encoding.UTF8.GetBytes(compose), Encoding.UTF8.GetBytes(env));
    private static string Hash(byte[] compose, byte[] env) => $"{Convert.ToHexStringLower(SHA256.HashData(compose))}.{Convert.ToHexStringLower(SHA256.HashData(env))}";

    /// <summary>docker compose for this stack, using its file when there is one.</summary>
    internal static string Compose(DockerStack s, string? file = null) =>
        $"docker compose --progress plain -p {Q(s.Name)}" + (s.File.Length == 0 ? "" : $" --project-directory {Q(s.Folder)} -f {Q($"{s.Folder}/{file ?? s.File}")}");

    /// <summary>
    /// Defines "up", which starts whatever changed. Containers whose service has gone from the file are
    /// stopped and renamed first: compose may make the new ones before it removes the old, and then a
    /// renamed service can't have its container's name or port. They're only deleted once the rest has
    /// started, and put back if it doesn't. Images are fetched while the old ones still run.
    /// </summary>
    private static string Up(DockerStack s)
    {
        const string service = "'{{index .Config.Labels \"com.docker.compose.service\"}}'", name = "'{{.Name}}'", on = "'{{if .State.Running}}{{.Id}}{{end}}'";
        var compose = Compose(s);
        return $$"""
            up() (
            ours() { docker ps -aq --filter label=com.docker.compose.project={{Q(s.Name)}} --filter label=com.docker.compose.oneoff=False; }
            service() { docker inspect -f {{service}} "$1"; }
            among() { for x in $2; do [ "$x" != "$1" ] || return 0; done; return 1; }
            want=$({{compose}} --profile '*' config --services) || exit 1
            had=; gone=; ran=
            for c in $(ours); do
              n=$(service $c) || continue
              had="$had $n"
              among "$n" "$want" || gone="$gone $c"
            done
            back() {
              # What this made for services that weren't there before. Volumes are kept.
              for c in $(ours); do n=$(service $c) || continue; among "$n" "$had" || docker rm -f $c > /dev/null; done
              for c in $gone; do
                n=$(docker inspect -f {{name}} $c); n=${n#/}
                case $n in *-before-deploy) docker rename $c "${n%-before-deploy}";; esac
              done
              [ -z "$ran" ] || docker start $ran > /dev/null
              echo "It didn't start, so what it was replacing is back as it was."
              exit 1
            }
            if [ -n "$gone" ]; then
              {{compose}} pull --ignore-buildable --policy missing || exit 1
              # Losing the connection must not end this halfway.
              trap '' PIPE HUP
              ran=$(docker inspect -f {{on}} $gone)
              for c in $gone; do n=$(docker inspect -f {{name}} $c); docker rename $c "${n#/}-before-deploy" || back; done
              [ -z "$ran" ] || docker stop $ran > /dev/null || back
            fi
            if COMPOSE_IGNORE_ORPHANS=true {{compose}} up -d; then [ -z "$gone" ] || docker rm $gone > /dev/null; exit 0; fi
            [ -z "$gone" ] || back
            exit 1
            )
            """;
    }

    /// <summary>
    /// Checks the files with docker compose, saves them, then starts whatever changed. Nothing is
    /// saved if the check fails. hash: from when the files were opened; null for a new stack.
    /// </summary>
    /// <param name="replaces">A container this stack takes over from. It's put back if the stack doesn't start.</param>
    /// <param name="setEnvAside">For a new stack: rename a .env left by an earlier one, instead of refusing.</param>
    public async Task DeployAsync(DockerStack s, string compose, string env, string? hash, Action<string>? onLine = null, string? replaces = null, bool andStart = true, bool setEnvAside = false, CancellationToken ct = default)
    {
        var check = hash is null
            ? $"for f in {string.Join(' ', FileNames)}; do [ ! -e $f ] || {{ echo \"There's already a stack called {s.Name}.\"; exit 1; }}; done"
            : $"[ \"$(sha256sum < {Q(s.File)} | cut -d' ' -f1).$(cat .env 2>/dev/null | sha256sum | cut -d' ' -f1)\" = {hash} ] || exit {ChangedMeanwhile}";
        // Kept with an earlier stack's data, and maybe the only copy of its passwords.
        const string kept = "[ -s .env ] && ! { [ -r .env ] && [ \"$(cat .env)\" = \"$(cat .pdc-env)\" ]; }";
        var refuse = hash is null && !setEnvAside ? $"if {kept}; then exit {EnvWasKept}; fi" : "true";
        var aside = hash is null && setEnvAside
            ? $"if {kept}; then n=.env.old; i=1; while [ -e $n ]; do i=$((i+1)); n=.env.old$i; done; mv .env $n || exit 1; echo \"The earlier .env is kept as $n.\"; fi" : "true";
        var hasEnv = env.Trim().Length > 0;
        var old = Q(replaces ?? "");
        var waiting = Q(replaces + "-before-stack");
        var start = !andStart ? "true" : replaces is null ? "up" : $$"""
            docker rename {{old}} {{waiting}} && docker stop {{waiting}} > /dev/null
            if up; then docker rm {{waiting}} > /dev/null 2>&1 || true; else
              {{Compose(s)}} down > /dev/null 2>&1
              docker rename {{waiting}} {{old}}; docker start {{old}} > /dev/null
              echo "The stack didn't start, so the container is back as it was."; exit 1
            fi
            """;
        var r = await run(RunScript, $$"""
            # pdc-stack deploy {{s.Name}}
            mkdir -p {{Q(s.Folder)}} && cd {{Q(s.Folder)}} || exit 1
            {{check}}
            trap 'rm -f .pdc-compose.yaml .pdc-env' EXIT
            umask 077
            echo {{B64(env)}} | base64 -d > .pdc-env
            umask 022
            echo {{B64(compose)}} | base64 -d > .pdc-compose.yaml
            {{refuse}}
            {{(hasEnv ? "[ -e .env ] || touch .env" : "true")}}
            {{Compose(s, ".pdc-compose.yaml")}} --env-file .pdc-env config -q || exit 1
            {{aside}}
            if [ -s .pdc-env ] || [ -e .env ]; then cat .pdc-env > .env && chmod 600 .env || exit 1; fi
            cat .pdc-compose.yaml > {{Q(s.File)}} || exit 1
            echo "Saved."
            {{(andStart ? Up(s) : "true")}}
            {{start}}
            """, TimeSpan.FromMinutes(20), onLine, ct);
        if (r.Code == ChangedMeanwhile) throw new StackChangedException();
        if (r.Code == EnvWasKept) throw new EnvKeptException(s.Name);
        if (!r.Ok) throw new InvalidOperationException(Why(r));
    }

    /// <summary>action: start, stop, restart, update (fetch newer images, then restart what changed).</summary>
    public async Task ActAsync(DockerStack s, string action, Action<string>? onLine = null, CancellationToken ct = default)
    {
        var c = Compose(s);
        var command = action switch
        {
            // "up" also makes containers that were deleted, which "start" can't.
            "start" when s.File.Length > 0 => $"{Up(s)}\nup",
            "update" when s.File.Length > 0 => $"{Up(s)}\n{c} pull --ignore-buildable && up",
            "start" or "stop" or "restart" => $"{c} {action}",
            _ => throw new ArgumentException(action),
        };
        var r = await run(RunScript, $"# pdc-stack {action} {s.Name}\n{command}\n", TimeSpan.FromMinutes(20), onLine, ct);
        if (!r.Ok) throw new InvalidOperationException(Why(r));
    }

    /// <summary>
    /// Removes the stack's containers. Its data stays unless withData. When it stays, so do its .env
    /// (a database's password is no use without it) and its file, under another name.
    /// </summary>
    public async Task RemoveAsync(DockerStack s, bool withData, Action<string>? onLine = null, CancellationToken ct = default)
    {
        if (!IsName(s.Name)) throw new InvalidOperationException($"PDC won't remove a stack called \"{s.Name}\".");
        var files = !s.IsOurs ? "true"
            : withData ? $"rm -rf {Q($"{Root}/{s.Name}")} 2>/dev/null || sudo rm -rf {Q($"{Root}/{s.Name}")}"
            : s.File.Length > 0 ? $"mv {Q($"{s.Folder}/{s.File}")} {Q($"{s.Folder}/{s.File}.removed")}" : "true";
        var r = await run(RunScript, $"""
            # pdc-stack remove {s.Name}
            {Compose(s)} down --remove-orphans{(withData ? " --volumes" : "")} || exit 1
            {files}
            """, TimeSpan.FromMinutes(5), onLine, ct);
        if (!r.Ok) throw new InvalidOperationException(Why(r));
    }

    /// <summary>Compose's reason, without its log furniture or PDC's temporary file name.</summary>
    internal static string Why(CommandResult r)
    {
        var lines = (r.Output + "\n" + r.Error).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("time=", StringComparison.Ordinal) || l.Contains("level=error") || l.Contains("level=fatal")).ToList();
        var bad = lines.Where(l => Regex.IsMatch(l, "error|failed|invalid|denied|not found|unable|undefined|conflict|back as it was", RegexOptions.IgnoreCase)).TakeLast(3).ToList();
        // Compose says the same thing twice, once with the container's name in front.
        bad = bad.Where((l, i) => !bad.Where((o, j) => j != i && (l.Length > o.Length || (l == o && j < i))).Any(o => l.EndsWith(o, StringComparison.Ordinal))).ToList();
        var text = string.Join("\n", bad.Count > 0 ? bad : lines.TakeLast(2));
        return text.Length == 0 ? r.Last : Regex.Replace(text, @"\S*/\.pdc-compose\.yaml", "the compose file");
    }

    // ---------------------------------------------------------------- logs

    /// <summary>The command that follows a container's or a stack's output, for <see cref="ParseLog"/>.</summary>
    /// <param name="since">Carry on from this line's <see cref="DockerLogLine.Stamp"/> instead of the last few lines.</param>
    public static string FollowContainer(string id, int lines, string? since = null) => $"docker logs -f --timestamps {From(lines, since)} {id} 2>&1";
    public static string FollowStack(string name, int lines, string? since = null) => $"docker compose -p {Q(name)} logs -f --no-color --timestamps {From(lines, since)} 2>&1";
    private static string From(int lines, string? since) => since is null ? $"--tail {lines}" : $"--since {since}";

    [GeneratedRegex(@"^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?Z)\s?(.*)$", RegexOptions.Singleline)] private static partial Regex Stamped();
    [GeneratedRegex(@"\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07]*\x07|\r")] private static partial Regex Escapes();

    /// <summary>One line of either command. Who is empty for a single container.</summary>
    public static DockerLogLine ParseLog(string line, bool stack)
    {
        var who = "";
        if (stack && line.IndexOf(" | ", StringComparison.Ordinal) is > 0 and var i) (who, line) = (line[..i].Trim(), line[(i + 3)..]);
        DateTime? at = null;
        var stamp = "";
        if (Stamped().Match(line) is { Success: true } m && DateTimeOffset.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var t)) (at, stamp, line) = (t.LocalDateTime, m.Groups[1].Value, m.Groups[2].Value);
        line = Escapes().Replace(line, "").TrimEnd();
        return new(at, who, line, Level(line)) { Stamp = stamp };
    }

    [GeneratedRegex(@"\b(error|err|fatal|panic|critical|exception)\b", RegexOptions.IgnoreCase)] private static partial Regex Bad();
    [GeneratedRegex(@"\b(warn|warning|wrn)\b", RegexOptions.IgnoreCase)] private static partial Regex Warn();
    [GeneratedRegex(@"\b(0|no|without) (errors?|warnings?)\b", RegexOptions.IgnoreCase)] private static partial Regex Fine();

    private static LogLevel Level(string s) => Fine().Replace(s, "") is var t && Bad().IsMatch(t) ? LogLevel.Error : Warn().IsMatch(t) ? LogLevel.Warning : LogLevel.Plain;
}

public enum LogLevel { Plain, Warning, Error }

public sealed record DockerLogLine(DateTime? At, string Who, string Text, LogLevel Level)
{
    /// <summary>The time exactly as Docker wrote it.</summary>
    public string Stamp { get; init; } = "";
}

public sealed class StackChangedException() : Exception("The stack's files were changed on the Docker machine since you opened them.");

public sealed class EnvKeptException(string name) : Exception($"An earlier stack called {name} left its .env on the Docker machine, kept with its data. This one has other values and would replace it, so nothing was changed. Use another name to keep both.");
