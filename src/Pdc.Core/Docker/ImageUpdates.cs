namespace Pdc.Core.Docker;

/// <summary>What a registry said an image's name means. For: the version on the machine at the time. Digest is empty when it wouldn't say.</summary>
public sealed record ImageCheck(DateTimeOffset At, string For, string Digest);

/// <summary>
/// Finds images with a newer version, by comparing digests. Nothing is downloaded, and each image is
/// asked about twice a day at most, because registries limit how often you may ask.
/// </summary>
public static class ImageUpdates
{
    public static readonly TimeSpan Fresh = TimeSpan.FromHours(12);

    /// <summary>Not for images built on the machine, or pinned to one exact version.</summary>
    public static bool CanCheck(DockerImage i) => i.Reference.Length > 0 && !i.Reference.Contains('@') && i.Digests.Count > 0;

    public static bool IsNewer(DockerImage i, IReadOnlyDictionary<string, ImageCheck> checks) =>
        CanCheck(i) && checks.TryGetValue(i.Reference, out var c) && c.For == i.Id && c.Digest.Length > 0 && !i.Digests.Contains(c.Digest);

    /// <summary>Asks about the images that are due. Returns why some couldn't be asked about, or null.</summary>
    /// <param name="ask">Reference to digest. Throws with the registry's reason.</param>
    public static async Task<string?> CheckAsync(IReadOnlyList<DockerImage> images, IDictionary<string, ImageCheck> checks, bool all, DateTimeOffset now, Func<string, Task<string>> ask)
    {
        foreach (var gone in checks.Keys.Where(k => images.All(i => i.Reference != k)).ToList()) checks.Remove(gone);
        var closed = new Dictionary<string, string>(); // registries that don't answer, and why
        foreach (var i in images.Where(CanCheck))
        {
            var host = Registries.Of(i.Reference);
            if (closed.ContainsKey(host)) continue;
            if (!all && checks.TryGetValue(i.Reference, out var had) && had.For == i.Id && now - had.At < Fresh) continue;
            try { checks[i.Reference] = new(now, i.Id, await ask(i.Reference)); }
            catch (InvalidOperationException ex) when (IsAboutTheImage(ex.Message)) { checks[i.Reference] = new(now, i.Id, ""); }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { closed[host] = ex.Message; }
        }
        return closed.Count == 0 ? null : string.Join("\n", closed.Select(c => $"{c.Key}: {c.Value}"));
    }

    /// <summary>Private, or gone from its registry. Anything else (too many questions, not reachable) would fail for that registry's other images too.</summary>
    private static bool IsAboutTheImage(string why)
    {
        bool Has(params string[] any) => any.Any(a => why.Contains(a, StringComparison.OrdinalIgnoreCase));
        return !Has("toomanyrequests", "too many requests", "no such host", "timeout", "dial tcp") && Has("denied", "unauthorized", "authentication required", "not found", "manifest unknown", "no basic auth");
    }
}
