using System.Text.Json;

namespace Pdc.Core.Docker;

/// <summary>An image on the machine. Reference: how to ask for it, or empty for an older version whose name has moved on.</summary>
public sealed record DockerImage(string Id, string Reference, string Name, long Size, DateTimeOffset Created)
{
    /// <summary>What the registry calls exactly this version, one for each place it came from. None when it was built here.</summary>
    public IReadOnlyList<string> Digests { get; init; } = [];

    /// <summary>What to call it when deleting or running it.</summary>
    public string Key => Reference.Length > 0 ? Reference : Id;

    /// <summary>The same image written in full: "nginx" and "docker.io/library/nginx:latest" are one.</summary>
    public static string Full(string name)
    {
        foreach (var p in new[] { "docker.io/", "index.docker.io/", "library/" }) if (name.StartsWith(p, StringComparison.Ordinal)) name = name[p.Length..];
        return name.Contains('@') || name[(name.LastIndexOf('/') + 1)..].Contains(':') ? name : name + ":latest";
    }

    /// <summary>What Docker lists for a container once its image's name has moved on to a newer one.</summary>
    public static bool IsId(string s) => s.StartsWith("sha256:", StringComparison.Ordinal) || (s.Length is >= 12 and <= 64 && s.All(char.IsAsciiHexDigit));

    public static IReadOnlyList<DockerImage> Parse(JsonElement list)
    {
        var all = new List<DockerImage>();
        foreach (var e in list.EnumerateArray())
        {
            List<string> L(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0 && !x.StartsWith("<none>", StringComparison.Ordinal)).ToList() : [];
            var id = e.GetProperty("Id").GetString()!;
            var (size, made) = (e.GetProperty("Size").GetInt64(), DateTimeOffset.FromUnixTimeSeconds(e.GetProperty("Created").GetInt64()));
            var tags = L("RepoTags");
            var digests = L("RepoDigests").Select(d => d.Split('@')[^1]).Distinct().ToList();
            if (tags.Count > 0) all.AddRange(tags.Select(t => new DockerImage(id, t, t, size, made) { Digests = digests }));
            else all.Add(new DockerImage(id, "", L("RepoDigests").FirstOrDefault()?.Split('@')[0] is { } n ? n + " (older version)" : id.Replace("sha256:", "")[..12], size, made));
        }
        return all.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>A named place to keep data. Unnamed: Docker made it up for a container that didn't say where its data goes.</summary>
public sealed record DockerVolume(string Name, string Driver, DateTimeOffset? Created, string Stack, bool Unnamed);

/// <summary>A network. Subnet: its addresses. BuiltIn: comes with Docker and can't be deleted.</summary>
public sealed record DockerNet(string Id, string Name, string Driver, string Subnet, bool Internal, string Stack)
{
    public bool BuiltIn => Name is "bridge" or "host" or "none";
}

/// <summary>Everything on the machine that isn't a container.</summary>
public sealed record DockerThings(IReadOnlyList<DockerImage> Images, IReadOnlyList<DockerVolume> Volumes, IReadOnlyList<DockerNet> Networks)
{
    /// <summary>The same for the same things, to know when to redraw.</summary>
    public string Signature => string.Join(";", Images.Select(i => i.Id + i.Reference)) + "|" + string.Join(";", Volumes.Select(v => v.Name)) + "|" + string.Join(";", Networks.Select(n => n.Id));
}
