using System.Text.Json;

namespace Pdc.Core.Api;

/// <summary>
/// Untyped helpers for the many simple list/edit endpoints: rows come back as string dictionaries
/// (nested objects and arrays as their JSON text), which the app's generic list and form views use.
/// </summary>
public sealed partial class PveClient
{
    public static Dictionary<string, string> Flatten(JsonElement e)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (e.ValueKind != JsonValueKind.Object) return d;
        foreach (var p in e.EnumerateObject())
        {
            d[p.Name] = p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString() ?? "",
                JsonValueKind.True => "1",
                JsonValueKind.False => "0",
                JsonValueKind.Null or JsonValueKind.Undefined => "",
                _ => p.Value.GetRawText(),
            };
        }
        return d;
    }

    /// <summary>A list endpoint as rows. A non-array answer gives no rows.</summary>
    public async Task<IReadOnlyList<Dictionary<string, string>>> GetRowsAsync(string path, IDictionary<string, string?>? query = null, CancellationToken ct = default)
    {
        var data = await GetAsync(path, query, ct);
        if (data.ValueKind != JsonValueKind.Array) return [];
        return data.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Object
            ? Flatten(e)
            : new Dictionary<string, string> { ["value"] = e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.GetRawText() }).ToList();
    }

    /// <summary>An object endpoint as one dictionary.</summary>
    public async Task<Dictionary<string, string>> GetObjectAsync(string path, IDictionary<string, string?>? query = null, CancellationToken ct = default)
        => Flatten(await GetAsync(path, query, ct));

    /// <summary>A text endpoint (or anything) as a string.</summary>
    public async Task<string> GetTextAsync(string path, IDictionary<string, string?>? query = null, CancellationToken ct = default)
    {
        var data = await GetAsync(path, query, ct);
        return data.ValueKind == JsonValueKind.String ? data.GetString() ?? "" : data.ValueKind == JsonValueKind.Undefined ? "" : data.GetRawText();
    }

    /// <summary>POST/PUT/DELETE that may start a task: returns the UPID, or "" when it finished at once.</summary>
    public async Task<string> PostTaskAsync(string path, IDictionary<string, string?>? form = null, CancellationToken ct = default) => Upid(await PostAsync(path, form, ct));
    public async Task<string> PutTaskAsync(string path, IDictionary<string, string?>? form = null, CancellationToken ct = default) => Upid(await PutAsync(path, form, ct));
    public async Task<string> DeleteTaskAsync(string path, IDictionary<string, string?>? query = null, CancellationToken ct = default) => Upid(await DeleteAsync(path, query, ct));

    /// <summary>Path segment escaping for ids such as "vm:100" or volume ids.</summary>
    public static string Seg(string s) => Uri.EscapeDataString(s);
}
