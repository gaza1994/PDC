using System.Text.Json.Serialization;

namespace Pdc.Core.Mcp;

/// <summary>Something the AI should be told, in these words.</summary>
/// <param name="output">What a script printed. Only the AI gets it: it isn't kept in the record.</param>
public sealed class McpProblem(string message, string? output = null) : Exception(message)
{
    public string? Output => output;
}

public enum StepKind { Look, Create, Start, Change, Stop, Delete, Run }

/// <summary>One setting in a request. Before: what it is now, for a change. Chosen: PDC filled it in. Private: not kept in the record.</summary>
public sealed record ShownRow(string Label, string Value, string? Before = null, bool Chosen = false, bool Private = false);

/// <summary>A script or a file, shown word for word.</summary>
public sealed record ShownText(string Label, string Text, bool Private = false);

/// <summary>What one step will do, written by PDC from the real request.</summary>
public sealed record ShownStep(string Tool, StepKind Kind, string Title)
{
    public IReadOnlyList<ShownRow> Rows { get; init; } = [];
    public IReadOnlyList<ShownText> Texts { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>Good to know, but may be different a minute later, so a change here doesn't ask again.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
    /// <summary>The guest it's about, to link to its page.</summary>
    public int? VmId { get; init; }

    [JsonIgnore]
    public string Signature => string.Join("\u0001", [Tool, Kind.ToString(), Title, .. Rows.Select(r => $"{r.Label}\u0002{r.Value}\u0002{r.Before}"), .. Texts.Select(t => $"{t.Label}\u0002{t.Text}"), .. Warnings]);

    /// <summary>Without anything that shouldn't be written to disk.</summary>
    public ShownStep ForRecord() => this with
    {
        Rows = Rows.Select(r => r.Private ? r with { Value = AiText.Hidden, Before = r.Before is null ? null : AiText.Hidden } : r with { Value = AiText.Hide(r.Value), Before = r.Before is null ? null : AiText.Hide(r.Before) }).ToList(),
        Texts = Texts.Select(t => t with { Text = t.Private ? "(not kept, because it can have secrets in it)" : AiText.Hide(t.Text) }).ToList(),
    };
}

public enum EntryState { Looked, Waiting, Running, Done, Failed, Rejected, Expired, Cancelled }

/// <summary>One line of the feed: something looked at, or a request and how it went.</summary>
public sealed class McpEntry
{
    public int Id { get; set; }
    public DateTimeOffset At { get; set; }
    public DateTimeOffset? Finished { get; set; }
    public string App { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>The AI's reason, in its words.</summary>
    public string Why { get; set; } = "";
    public EntryState State { get; set; }
    public List<ShownStep> Steps { get; set; } = [];
    /// <summary>How many steps are done, and what the one being done is up to.</summary>
    public int StepsDone { get; set; }
    /// <summary>How it ended: the error, the reason for rejecting, or who said yes.</summary>
    public string Outcome { get; set; } = "";
    /// <summary>Done without asking, because the user allows that kind.</summary>
    public bool WithoutAsking { get; set; }
    public List<string> Tasks { get; set; } = [];

    /// <summary>Which app it was. The name alone could be another app's.</summary>
    public string AppKey { get; set; } = "";
    [JsonIgnore] public string Doing { get; set; } = "";
    /// <summary>What the AI gets back. Only kept while PDC is open, because it can have anything in it.</summary>
    [JsonIgnore] public string Result { get; set; } = "";
    /// <summary>
    /// What each step's commands have printed, by step. Shown to the user, and kept with a chat, but never in the
    /// record. Use <see cref="Output"/>, which leaves out secrets.
    /// </summary>
    [JsonIgnore] public List<string> Printed { get; set; } = [];
    public string Output(int step) => step < Printed.Count ? AiText.Hide(Printed[step]) : "";
    [JsonIgnore] public int PrintedTimes { get; internal set; }

    /// <summary>The details were different when the user approved, so they're asked again.</summary>
    [JsonIgnore] public bool ChangedSince { get; set; }
    [JsonIgnore] internal List<(string Tool, System.Text.Json.Nodes.JsonObject Args)> Asked { get; set; } = [];
    [JsonIgnore] internal TaskCompletionSource News { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>PDC is making sure nothing has changed since it was asked.</summary>
    [JsonIgnore] public bool Checking { get; internal set; }

    [JsonIgnore] public bool IsOver => State is not (EntryState.Waiting or EntryState.Running);
    [JsonIgnore] public StepKind Kind => Steps.Count == 0 ? StepKind.Look : Steps.Any(s => s.Kind == StepKind.Delete) ? StepKind.Delete : Steps[0].Kind;
}

public enum Allow { Off, Ask, Yes }

/// <summary>What AI may do. Nothing sharp can be set to go ahead by itself.</summary>
public sealed class McpPermissions
{
    public Allow Look { get; set; } = Allow.Yes;
    public Allow Logs { get; set; } = Allow.Ask;
    public Allow Create { get; set; } = Allow.Ask;
    public Allow Change { get; set; } = Allow.Ask;
    public Allow Delete { get; set; } = Allow.Ask;
    public Allow Run { get; set; } = Allow.Ask;

    public static IReadOnlyList<Allow> Choices(ToolGroup g) => g switch
    {
        ToolGroup.Look => [Allow.Yes, Allow.Off],
        ToolGroup.Delete or ToolGroup.Run => [Allow.Ask, Allow.Off],
        _ => [Allow.Yes, Allow.Ask, Allow.Off],
    };

    /// <summary>Whatever the settings file says, never more than the choices for that group.</summary>
    public Allow For(ToolGroup g)
    {
        var a = g switch { ToolGroup.Look => Look, ToolGroup.Logs => Logs, ToolGroup.Create => Create, ToolGroup.Change => Change, ToolGroup.Delete => Delete, ToolGroup.Run => Run, _ => Allow.Yes };
        return g is ToolGroup.Requests || Choices(g).Contains(a) ? a : g == ToolGroup.Look ? Allow.Off : Allow.Ask;
    }

    public void Set(ToolGroup g, Allow a)
    {
        if (!Choices(g).Contains(a)) return;
        switch (g)
        {
            case ToolGroup.Look: Look = a; break;
            case ToolGroup.Logs: Logs = a; break;
            case ToolGroup.Create: Create = a; break;
            case ToolGroup.Change: Change = a; break;
            case ToolGroup.Delete: Delete = a; break;
            case ToolGroup.Run: Run = a; break;
        }
    }

    /// <summary>For several at once: the strictest.</summary>
    public Allow For(IEnumerable<ToolGroup> groups) => groups.Select(For).DefaultIfEmpty(Allow.Ask).Min();
}

/// <summary>An AI app the user has met.</summary>
public sealed class McpApp
{
    public string Name { get; set; } = "";
    /// <summary>The program that started pdc-mcp.exe.</summary>
    public string Program { get; set; } = "";
    public bool Allowed { get; set; }
    public DateTimeOffset? LastUsed { get; set; }
    /// <summary>PDC's own chat box. It's let in by having a key, not by the switch.</summary>
    [JsonIgnore] public bool Own { get; set; }
    [JsonIgnore] public bool Refused { get; set; }
    [JsonIgnore] public int Connections { get; set; }
    /// <summary>Without version numbers in folder names, so an app that updates itself is still the same app.</summary>
    [JsonIgnore] public string Key => $"{Name}|{System.Text.RegularExpressions.Regex.Replace(Program, @"\d+(\.\d+)+", "*")}".ToLowerInvariant();
}

/// <summary>The MCP part of PDC's settings.</summary>
public sealed class McpSettings
{
    public bool On { get; set; }
    /// <summary>They've read what turning it on means.</summary>
    public bool Told { get; set; }
    public McpPermissions May { get; set; } = new();
    public List<McpApp> Apps { get; set; } = [];
}
