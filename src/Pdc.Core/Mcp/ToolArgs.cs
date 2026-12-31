using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pdc.Core.Mcp;

/// <summary>A tool's arguments, checked against its schema first.</summary>
public sealed class ToolArgs(JsonObject args)
{
    public string? Str(string k) => args[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0 ? s.Trim() : null;
    /// <summary>As it came, for scripts and files.</summary>
    public string? Raw(string k) => args[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s.ReplaceLineEndings("\n") : null;
    public bool Has(string k) => args[k] is not null;
    public int? Int(string k) => args[k] is { } n && AsInt(n) is { } i ? (int)i : null;
    public bool? Bool(string k) => args[k] is JsonValue v ? v.TryGetValue<bool>(out var b) ? b : v.TryGetValue<string>(out var s) && bool.TryParse(s, out b) ? b : null : null;

    private static long? AsInt(JsonNode n) => n.GetValueKind() switch
    {
        JsonValueKind.Number when double.TryParse(n.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d == Math.Floor(d) && Math.Abs(d) < 1e15 => (long)d,
        JsonValueKind.String when long.TryParse(n.GetValue<string>(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) => l,
        _ => null,
    };

    /// <summary>Says what's wrong with the arguments, in words the AI can act on.</summary>
    /// <param name="inJob">A job's step has no reason of its own.</param>
    public static void Check(McpTool tool, JsonObject args, bool inJob = false)
    {
        var props = tool.Schema["properties"]!.AsObject();
        foreach (var k in args.Select(x => x.Key))
            if (props[k] is null) throw new McpProblem($"{tool.Name} has no \"{AiText.Line(k)}\". It takes: {string.Join(", ", props.Select(x => x.Key))}.");
        foreach (var r in tool.Schema["required"]!.AsArray().Select(r => r!.GetValue<string>()))
            if (!(inJob && r == "reason") && (args[r] is null || (args[r] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length == 0)))
                throw new McpProblem($"{tool.Name} needs \"{r}\".");
        foreach (var (k, value) in args)
        {
            var p = props[k]!.AsObject();
            if (value is null) continue;
            var kind = value.GetValueKind();
            switch ((string?)p["type"])
            {
                case "string" when kind != JsonValueKind.String: throw new McpProblem($"\"{k}\" should be text.");
                case "string" when p["enum"] is JsonArray choices && !choices.Any(c => c!.GetValue<string>() == value.GetValue<string>()):
                    throw new McpProblem($"\"{k}\" has to be one of: {string.Join(", ", choices.Select(c => c!.GetValue<string>()))}.");
                case "boolean" when new ToolArgs(args).Bool(k) is null: throw new McpProblem($"\"{k}\" should be true or false.");
                case "integer":
                    if (AsInt(value) is not { } n) throw new McpProblem($"\"{k}\" should be a whole number.");
                    if (n < (int)p["minimum"]! || n > (int)p["maximum"]!) throw new McpProblem($"\"{k}\" has to be from {p["minimum"]} to {p["maximum"]}.");
                    break;
                case "array" when kind != JsonValueKind.Array: throw new McpProblem($"\"{k}\" should be a list.");
                case "object" when kind != JsonValueKind.Object: throw new McpProblem($"\"{k}\" should be an object.");
            }
        }
    }
}
