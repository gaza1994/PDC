using System.Text.RegularExpressions;
using Pdc.Core.Docker;

namespace Pdc.Core.Mcp;

public sealed partial class McpPlanner
{
    private async Task<IMcpDocker> DockerAsync()
    {
        var d = _look.Docker;
        await d.RefreshAsync();
        return d;
    }

    private async Task<PlannedStep> DockerPowerAsync(string tool, ToolArgs a)
    {
        var d = await DockerAsync();
        var (action, stack) = (tool.Split('_')[0], a.Str("kind") == "stack");
        var kind = action switch { "start" => StepKind.Start, "stop" => StepKind.Stop, _ => StepKind.Change };
        var group = action == "start" ? ToolGroup.Create : ToolGroup.Change;
        var done = action switch { "start" => "started", "stop" => "stopped", _ => "restarted" };
        var pre = action == "restart" ? "restart of " : "";
        if (stack)
        {
            var s = McpLook.Stack(d, a.Str("name")!);
            if (action != "start" && s.Running == 0) throw new McpProblem($"Nothing in {s.Name} is running.");
            return new(new(tool, kind, $"{pre}stack {s.Name}") { Rows = [Row("Containers", s.Containers.Count > 0 ? string.Join(", ", s.Containers.Select(c => c.Name)) : "Made from its compose file", true)] }, group, async (run, ct) =>
            {
                await _look.Docker.WithStackAsync(s.Name, action, x => x.ActAsync(s, action, l => run.Say(AiText.Line(l)), ct));
                return $"Stack {s.Name} is {done}.";
            });
        }
        var c = McpLook.Container(d, a.Str("name")!);
        if (action == "start" == c.IsRunning) throw new McpProblem(c.IsRunning ? $"{c.Name} is already running." : $"{c.Name} isn't running.");
        return new(new(tool, kind, $"{pre}Docker container {c.Name}") { Rows = [Row("Image", c.Image, true)] }, group, async (run, ct) =>
        {
            run.Say($"{c.Name}: {action}");
            await _look.Docker.WithContainerAsync(c, action, x => x.ActAsync(c.Id, action, ct));
            return $"{c.Name} is {done}.";
        });
    }

    private async Task<PlannedStep> DeleteDockerAsync(ToolArgs a, CancellationToken ct)
    {
        var d = await DockerAsync();
        var (kind, name, data) = (a.Str("kind")!, a.Str("name")!, a.Bool("with_data") ?? false);
        if (kind != "stack" && a.Has("with_data")) throw new McpProblem("\"with_data\" is only for a stack.");
        PlannedStep Step(string title, IReadOnlyList<ShownRow> rows, IReadOnlyList<string> warnings, Func<McpRun, CancellationToken, Task> work) =>
            new(new("delete_docker", StepKind.Delete, title) { Rows = rows, Warnings = warnings }, ToolGroup.Delete, async (run, c) => { run.Say($"Deleting {title}"); await work(run, c); return $"{char.ToUpperInvariant(title[0])}{title[1..]} is deleted."; });

        if (kind == "container")
        {
            var c = McpLook.Container(d, name);
            var (warn, kept) = (new List<string>(), c.Volumes.Count > 0 ? string.Join(", ", c.Volumes) : "None");
            if (c.IsRunning) warn.Add("It's running. It's stopped straight away.");
            if (c.Stack.Length > 0) warn.Add($"It belongs to the stack {c.Stack}, which makes it again the next time it starts.");
            warn.Add("Anything saved inside the container itself is lost.");
            return Step($"Docker container {c.Name}", [Row("Image", c.Image, true), Row("Volumes kept", kept, true)], warn, (_, x) => _look.Docker.WithContainerAsync(c, "delete", k => k.RemoveAsync(c.Id, x)));
        }
        if (kind == "stack")
        {
            var s = McpLook.Stack(d, name);
            var volumes = s.Containers.SelectMany(c => c.Volumes).Distinct().ToList();
            return Step($"stack {s.Name}",
                [
                    Row("Containers deleted", s.Containers.Count > 0 ? string.Join(", ", s.Containers.Select(c => c.Name)) : "None", true),
                    Row(data ? "Volumes deleted" : "Volumes kept", volumes.Count > 0 ? string.Join(", ", volumes) : "None", a.Has("with_data")),
                    Row("Its files", !s.IsOurs ? "Left where they are" : data ? "Compose file and .env deleted" : "Compose file and .env kept on the machine", a.Has("with_data")),
                ],
                data ? ["Its data goes too. This can't be undone.", .. volumes.Count > 0 ? new[] { "Volumes that were made outside the stack are kept." } : []] : [],
                (run, x) => _look.Docker.WithStackAsync(s.Name, "remove", f => f.RemoveAsync(s, data, l => run.Say(AiText.Line(l)), x)));
        }
        var t = await d.Client.ThingsAsync(ct);
        string Users(Func<DockerContainer, bool> uses) => string.Join(", ", d.Containers.Where(uses).Select(c => c.Name));
        if (kind == "image")
        {
            var full = DockerImage.Full(name);
            var i = t.Images.FirstOrDefault(i => i.Name == name || (i.Reference.Length > 0 && DockerImage.Full(i.Reference) == full)) ?? throw new McpProblem($"There's no image called \"{AiText.Line(name)}\".");
            if (Users(c => c.ImageId == i.Id) is { Length: > 0 } by) throw new McpProblem($"{i.Name} is used by {by}.");
            return Step($"image {i.Name}", [Row("Size", McpLook.Gb(i.Size), true)], [], (_, x) => _look.Docker.ChangeAsync((c, _) => c.RemoveImageAsync(i.Key, x)));
        }
        if (kind == "volume")
        {
            var v = t.Volumes.FirstOrDefault(v => v.Name == name) ?? throw new McpProblem($"There's no volume called \"{AiText.Line(name)}\".");
            if (Users(c => c.Volumes.Contains(v.Name)) is { Length: > 0 } by) throw new McpProblem($"{v.Name} is used by {by}.");
            return Step($"volume {v.Name}", [Row("From stack", v.Stack.Length > 0 ? v.Stack : "None", true)], ["The data in it is lost. This can't be undone."], (_, x) => _look.Docker.ChangeAsync((c, _) => c.RemoveVolumeAsync(v.Name, x)));
        }
        var n = t.Networks.FirstOrDefault(n => n.Name == name) ?? throw new McpProblem($"There's no network called \"{AiText.Line(name)}\".");
        if (n.BuiltIn) throw new McpProblem($"{n.Name} comes with Docker and can't be deleted.");
        if (Users(c => c.Networks.Contains(n.Name)) is { Length: > 0 } who) throw new McpProblem($"{n.Name} is used by {who}.");
        return Step($"network {n.Name}", [Row("Addresses", n.Subnet.Length > 0 ? n.Subnet : "Not known", true)], [], (_, x) => _look.Docker.ChangeAsync((c, _) => c.RemoveNetworkAsync(n.Id, x)));
    }

    // ---------------------------------------------------------------- deploy and run

    /// <summary>
    /// Things in a compose file or a docker run that reach outside the container. A help to the reader
    /// and not a guard: there are other ways to write them, which is why the whole file is always shown.
    /// </summary>
    internal static IReadOnlyList<string> Reach(string text)
    {
        var l = new List<string>();
        void If(string pattern, string say) { if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.Multiline)) l.Add(say); }
        If(@"privileged[""']?\s*[:=]\s*[""']?(true|yes|on)|--privileged(?!=false)", "Asks for full access to the Docker machine (privileged).");
        If(@"docker\.sock", "Can control Docker itself (docker.sock), which is as good as full access to the Docker machine.");
        If(@"network_mode[""']?\s*:\s*[""']?host|--net(work)?[ =]host", "Uses the Docker machine's own network.");
        If(@"\bpid[""']?\s*:\s*[""']?host|--pid[ =]host", "Can see every program on the Docker machine.");
        If(@"cap_add|--cap-add", "Asks for extra rights (cap_add).");
        If(@"^\s*[""']?devices[""']?\s*:|--device", "Uses the Docker machine's hardware directly.");
        If(@"(^\s*-\s*[""']?|source[""']?\s*:\s*[""']?|--?v(olume)?[ =][""']?)/(?!opt/stacks)[^\s:""']*", "Uses folders of the Docker machine, not only its own volumes.");
        return l;
    }

    private async Task<PlannedStep> DeployAsync(ToolArgs a, CancellationToken ct)
    {
        var d = await DockerAsync();
        var (name, compose, env) = (a.Str("stack")!, a.Raw("compose")!, a.Raw("env"));
        if (!DockerStacks.IsName(name)) throw new McpProblem("A stack's name has small letters, numbers, - and _, and starts with a letter or number.");
        if (compose.Length > 200_000) throw new McpProblem("That compose file is too long.");
        try { if (ComposeFile.Parse(compose).Services.Count == 0) throw new McpProblem("The compose file has no services."); }
        catch (ComposeException ex) { throw new McpProblem($"The compose file can't be read{(ex.Line > 0 ? $" (line {ex.Line})" : "")}: {ex.Message}"); }

        var old = d.Stacks.FirstOrDefault(s => s.Name == name);
        StackSource? src = null;
        var (real, texts) = (compose, new List<ShownText>());
        if (old is not null)
        {
            if (old.File.Length == 0) throw new McpProblem($"PDC can't find the compose file of {name}, so it can't change it. Pick another name for a new stack.");
            src = await d.Files.ReadAsync(old, ct);
            if (a.Str("version") != src.Hash) throw new McpProblem(a.Has("version") ? $"{name} has changed since you read it. Read it again with get_stack." : $"There's already a stack called {name}. To change it, read it with get_stack first and pass its version. For a new one, pick another name.");
            var now = HiddenCompose.From(src.Compose);
            real = now.Restore(compose);
            var diff = AiText.Difference(AiText.Visible(now.Text), AiText.Visible(compose));
            texts.Add(new("What changes in the compose file", diff.Length > 0 ? diff : "Nothing", Private: true));
        }
        else if (HiddenCompose.HasMarks(compose)) throw new McpProblem("This is a new stack, so there's nothing for \"(hidden)\" to stand for. Use a real value, or a placeholder the user can change.");
        texts.Add(new(old is null ? "The compose file" : "The whole compose file", AiText.Visible(compose), Private: true));
        if (env is not null)
        {
            if (env.Contains(AiText.Hidden, StringComparison.Ordinal) || HiddenCompose.HasMarks(env)) throw new McpProblem("Values in .env can't be \"(hidden)\". Leave out \"env\" to keep the file that's there.");
            texts.Add(new("The .env file", env.Trim().Length > 0 ? AiText.Visible(env) : "(empty)", Private: true));
        }
        var warnings = Reach(compose).ToList();
        if (src is not null && env is not null && McpLook.EnvNames(src.Env).Except(McpLook.EnvNames(env)).ToList() is { Count: > 0 } lost) warnings.Add($"Takes these out of .env: {string.Join(", ", lost)}.");
        var file = ComposeFile.Parse(compose);
        return new(new("deploy_stack", old is null ? StepKind.Create : StepKind.Change, $"Docker stack {name}")
        {
            Texts = texts, Warnings = warnings,
            Rows =
            [
                Row("Images", string.Join(", ", file.Services.Select(s => s.Image.Length > 0 ? AiText.Line(s.Image) : $"{s.Name} (built on the machine)").Distinct()), true),
                Row(".env", env is not null ? src is null || src.Env.Trim().Length == 0 ? "Set, shown below" : "Replaced, shown below" : src is { Env.Length: > 0 } ? "Kept as it is" : "None", env is not null),
                .. real != compose ? new[] { Row("Secrets", "The (hidden) ones keep the values they have now", false) } : [], Row("Starts", "Straight away", false),
            ],
        }, ToolGroup.Run, async (run, c) =>
        {
            var s = old ?? new DockerStack(name, $"{DockerStacks.Root}/{name}", "compose.yaml", []);
            try { await _look.Docker.WithStackAsync(name, "deploy", f => f.DeployAsync(s, real, env ?? src?.Env ?? "", src?.Hash, l => run.Say(AiText.Line(l)), ct: c)); }
            catch (EnvKeptException) { throw new McpProblem($"An earlier stack called {name} left its .env on the Docker machine, with other values. The user can deploy it in PDC and choose which to use, or you can pick another name."); }
            catch (StackChangedException) { throw new McpProblem($"{name} was changed on the Docker machine meanwhile. Read it again with get_stack."); }
            var up = _look.Docker.Stacks.FirstOrDefault(x => x.Name == name);
            return $"Stack {name} is deployed. {(up is null ? "" : $"{up.Running} of {up.Containers.Count} containers are running. Published ports: {(up.Containers.SelectMany(x => x.Ports).ToList() is { Count: > 0 } p ? string.Join(", ", p.Select(x => x.ToString()).Distinct()) : "none")}.")}";
        });
    }

    private async Task<PlannedStep> RunContainerAsync(ToolArgs a)
    {
        var d = await DockerAsync();
        var command = a.Raw("command")!.Trim();
        ContainerForm form;
        try
        {
            var (draft, missed) = DockerRun.Parse(command);
            if (missed.Count > 0) throw new McpProblem($"PDC can't do this part of the command: {string.Join("; ", missed)}. Leave it out, or use deploy_stack.");
            form = ContainerForm.From(draft);
        }
        catch (Exception ex) when (ex is ComposeException or FormatException or ArgumentException or InvalidOperationException) { throw new McpProblem($"That docker run command can't be read: {ex.Message}"); }
        var taken = d.Containers.Where(c => c.IsRunning).SelectMany(c => c.Ports.Where(p => p.IsTcp).Select(p => (p.Public, c.Name))).GroupBy(x => x.Public).ToDictionary(g => g.Key, g => g.First().Name);
        if (form.Problems(taken) is { Count: > 0 } wrong) throw new McpProblem(string.Join(". ", wrong) + ".");
        if (form.Name.Length > 0 && d.Containers.Any(c => c.Name == form.Name)) throw new McpProblem($"There's already a container called {form.Name}.");
        static string Pairs(IEnumerable<(string A, string B)> l, string sep) => string.Join("\n", l.Select(x => x.A.Length > 0 ? $"{x.A}{sep}{x.B}" : x.B)) is { Length: > 0 } s ? AiText.Visible(s) : "None";
        return new(new("run_docker_container", StepKind.Create, $"Docker container {(form.Name.Length > 0 ? form.Name : "from " + AiText.Line(form.Image))}")
        {
            Texts = [new("The command", AiText.Visible(command), Private: true)], Warnings = Reach(command),
            Rows =
            [
                Row("Name", form.Name.Length > 0 ? form.Name : "Docker makes one up", form.Name.Length > 0), Row("Image", AiText.Visible(form.Image), true), Row("Restarts", form.Restart.Length > 0 ? form.Restart : "no", form.Restart.Length > 0),
                Row("Ports", Pairs(form.Ports, " to "), true), Row("Storage", Pairs(form.Volumes, " at "), true),
                new("Settings", Pairs(form.Settings, "="), Private: true), Row("Network", form.Network.Length > 0 ? AiText.Visible(form.Network) : "Docker's default", form.Network.Length > 0),
            ],
        }, ToolGroup.Run, async (run, ct) =>
        {
            await _look.Docker.ChangeAsync((_, jobs) => jobs.StartNewAsync(form, l => run.Say(AiText.Line(l)), ct));
            var c = _look.Docker.Containers.FirstOrDefault(c => c.Name == form.Name);
            return $"The container is started.{(c is null ? "" : $" {c.Name}: {c.Status}.")}";
        });
    }
}
