using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pdc.Core.Mcp;

/// <summary>What AI asked for and looked at, kept for 90 days, one JSON object per line. Never the output of anything.</summary>
public sealed class McpRecord(string folder)
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() }, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    public static readonly TimeSpan Keep = TimeSpan.FromDays(90);
    private string File => Path.Combine(folder, "record.jsonl");

    /// <summary>Newest first. Drops what's too old, and lines that can't be read.</summary>
    public List<McpEntry> Load(DateTimeOffset now)
    {
        var byId = new Dictionary<int, McpEntry>();
        try
        {
            if (!System.IO.File.Exists(File)) return [];
            var lines = 0;
            foreach (var line in System.IO.File.ReadLines(File))
            {
                lines++;
                try { if (JsonSerializer.Deserialize<McpEntry>(line, Json) is { } e && now - e.At < Keep) byId[e.Id] = e; }
                catch (JsonException) { /* cut off half way */ }
            }
            foreach (var e in byId.Values.Where(e => !e.IsOver)) { e.State = EntryState.Failed; e.Outcome = "PDC was closed while this was being done. Look in Activity to see how far it got."; }
            // Rewritten through a second file, so closing half way can't lose the lot.
            if (lines > byId.Count + 200)
            {
                System.IO.File.WriteAllLines(File + ".new", byId.Values.OrderBy(e => e.Id).Select(e => JsonSerializer.Serialize(e, Json)));
                System.IO.File.Move(File + ".new", File, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* starts empty */ }
        return [.. byId.Values.OrderByDescending(e => e.Id)];
    }

    /// <summary>A copy without anything that shouldn't be written to disk.</summary>
    public static McpEntry Safe(McpEntry e) => new()
    {
        Id = e.Id, At = e.At, Finished = e.Finished, App = e.App, AppKey = e.AppKey, Title = AiText.Hide(e.Title), Why = AiText.Hide(e.Why), State = e.State, StepsDone = e.StepsDone,
        Outcome = AiText.Hide(e.Outcome), WithoutAsking = e.WithoutAsking, Tasks = e.Tasks, Steps = e.Steps.Select(s => s.ForRecord()).ToList(),
    };

    /// <summary>Writes how things stand. A later line for the same number replaces this one.</summary>
    public void Write(McpEntry e)
    {
        var safe = Safe(e);
        try
        {
            Directory.CreateDirectory(folder);
            System.IO.File.AppendAllText(File, JsonSerializer.Serialize(safe, Json) + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a full disk mustn't stop the work half way */ }
    }
}
