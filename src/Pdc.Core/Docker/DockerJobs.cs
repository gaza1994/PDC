namespace Pdc.Core.Docker;

/// <summary>Jobs left to the machine's own docker command, because they fetch images and say how far they are.</summary>
public sealed class DockerJobs(Func<string, string?, TimeSpan, Action<string>?, CancellationToken, Task<CommandResult>> run)
{
    private static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";

    private async Task RunAsync(string script, Action<string>? onLine, CancellationToken ct)
    {
        var r = await run(DockerStacks.RunScript, script, TimeSpan.FromMinutes(30), onLine, ct);
        if (!r.Ok) throw new InvalidOperationException(DockerStacks.Why(r));
    }

    /// <param name="missing">Only when the machine doesn't have it.</param>
    public Task PullAsync(string image, bool missing, Action<string>? onLine = null, CancellationToken ct = default)
    {
        if (!ContainerForm.IsImage(image)) throw new InvalidOperationException($"\"{image}\" isn't an image's name.");
        return RunAsync($"# pdc-job pull {image}\n{(missing ? $"docker image inspect {Q(image)} > /dev/null 2>&1 || " : "")}docker pull {Q(image)}\n", onLine, ct);
    }

    /// <summary>Makes and starts a container. One that can't start is deleted again.</summary>
    public Task StartNewAsync(ContainerForm form, Action<string>? onLine = null, CancellationToken ct = default)
    {
        if (form.Problems(new Dictionary<int, string>()) is { Count: > 0 } p) throw new InvalidOperationException(p[0] + ".");
        return RunAsync($"""
            # pdc-job run {form.Image}
            docker image inspect {Q(form.Image)} > /dev/null 2>&1 || docker pull {Q(form.Image)} || exit 1
            id=$(docker create {string.Join(' ', form.Args().Select(Q))} 2>&1) || {"{"} echo "$id"; exit 1; {"}"}
            id=$(echo "$id" | tail -n 1)
            docker start "$id" > /dev/null || {"{"} docker rm -f "$id" > /dev/null; exit 1; {"}"}
            echo "Started."

            """, onLine, ct);
    }
}
