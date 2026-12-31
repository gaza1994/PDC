using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pdc.Core.Mcp;

/// <summary>A line of a saved chat. Entry: the request, as it was when the chat was last saved. Printed: what its commands printed.</summary>
public sealed record SavedLine(SaidBy By, string Text, McpEntry? Entry = null, List<string>? Printed = null);

/// <summary>A whole chat, with what Claude was sent word for word, because it can only carry on from exactly that.</summary>
public sealed class SavedChat
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTimeOffset Used { get; set; }
    public string System { get; set; } = "";
    public JsonElement Tools { get; set; }
    public List<JsonElement> History { get; set; } = [];
    public List<SavedLine> Lines { get; set; } = [];
    public bool DropThinking { get; set; }
}

public sealed record ChatInfo(string Id, string Title, DateTimeOffset Used);

/// <summary>
/// The chats kept on this PC: a file each, encrypted for this Windows account, because they hold
/// addresses and command output. They go after 30 days, and only the newest 20 of a server stay.
/// </summary>
public sealed class AskChats(string folder)
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(30);
    public const int Most = 20;

    private static readonly byte[] Purpose = "PDC chats"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() }, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static string NewId() => Guid.NewGuid().ToString("N");

    // The server is in the name, so its chats can be found without opening the others.
    private static string Mark(string server) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(server)))[..16];
    private string PathOf(string server, string id) => Path.Combine(folder, $"{Mark(server)}-{id}.chat");

    /// <summary>Newest first.</summary>
    public List<ChatInfo> List(string server, DateTimeOffset now)
    {
        Prune(now);
        var all = new List<ChatInfo>();
        foreach (var f in Files($"{Mark(server)}-*.chat"))
            if (Open(f.FullName) is { } c) all.Add(new(c.Id, c.Title, c.Used));
        return [.. all.OrderByDescending(c => c.Used)];
    }

    public SavedChat? Load(string server, string id) => Open(PathOf(server, id));

    /// <exception cref="IOException">It couldn't be written.</exception>
    public void Save(string server, SavedChat c)
    {
        Directory.CreateDirectory(folder);
        var path = PathOf(server, c.Id);
        var safe = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(c, Json), Purpose, DataProtectionScope.CurrentUser);
        // Through a second file, so closing half way can't lose what was there.
        File.WriteAllBytes(path + ".new", safe);
        File.Move(path + ".new", path, true);
        foreach (var old in Files($"{Mark(server)}-*.chat").Where(f => f.FullName != Path.GetFullPath(path)).OrderByDescending(f => f.LastWriteTimeUtc).Skip(Most - 1)) Remove(old);
    }

    /// <summary>False if it's still there.</summary>
    public bool Delete(string server, string id) => Remove(new FileInfo(PathOf(server, id)));

    /// <summary>Every chat of one server.</summary>
    public bool DeleteFor(string server) => Files($"{Mark(server)}-*").Aggregate(true, (ok, f) => Remove(f) && ok);

    /// <summary>Every chat of every server.</summary>
    public bool DeleteAll() => Files("*").Aggregate(true, (ok, f) => Remove(f) && ok);

    /// <summary>Takes out what's too old, and what was left when a save was cut off.</summary>
    public void Prune(DateTimeOffset now)
    {
        foreach (var f in Files("*").Where(f => now - f.LastWriteTimeUtc > Keep || (f.Extension == ".new" && now - f.LastWriteTimeUtc > TimeSpan.FromMinutes(5)))) Remove(f);
    }

    private List<FileInfo> Files(string pattern)
    {
        try { return Directory.Exists(folder) ? [.. new DirectoryInfo(folder).GetFiles(pattern)] : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool Remove(FileInfo f)
    {
        try { f.Delete(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex is DirectoryNotFoundException; }
    }

    /// <summary>Null if it's gone, damaged, or from another Windows account.</summary>
    private static SavedChat? Open(string path)
    {
        try { return JsonSerializer.Deserialize<SavedChat>(ProtectedData.Unprotect(File.ReadAllBytes(path), Purpose, DataProtectionScope.CurrentUser), Json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException) { return null; }
    }
}
