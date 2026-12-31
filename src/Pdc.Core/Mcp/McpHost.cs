using System.Text;
using System.Text.Json.Nodes;
using Pdc.Core.Api;
using Pdc.Core.Docker;

namespace Pdc.Core.Mcp;

/// <summary>
/// The desk where AI's requests come in, wait for the user and are carried out. It has no locks:
/// the app calls it from one thread only (its window's).
/// </summary>
public sealed class McpHost
{
    public const int MostWaiting = 10;
    private const int MostKept = 3000;

    private readonly IMcpWorld _world;
    private readonly McpRecord _record;
    private readonly McpLook _look;
    private int _lastId;

    public McpHost(IMcpWorld world, McpSettings settings, McpRecord record, TimeProvider? clock = null)
    {
        (_world, Settings, _record, Clock) = (world, settings, record, clock ?? TimeProvider.System);
        (_look, Planner) = (new(world), new(world));
        Entries = record.Load(Now);
        _lastId = Entries.Count > 0 ? Entries[0].Id : 0;
    }

    public McpSettings Settings { get; }
    public McpPlanner Planner { get; init; }
    public TimeProvider Clock { get; }
    public TimeSpan LivesFor { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>How long check_request waits for news, and how long something allowed may take before it's "running".</summary>
    public TimeSpan CheckWait { get; init; } = TimeSpan.FromSeconds(25);
    public TimeSpan RunWait { get; init; } = TimeSpan.FromSeconds(40);

    /// <summary>Newest first.</summary>
    public List<McpEntry> Entries { get; }
    /// <summary>Apps that connected and haven't been answered yet.</summary>
    public List<McpApp> Strangers { get; } = [];
    /// <summary>Apps the user said no to. They aren't asked about again until MCP is turned on again or PDC restarts.</summary>
    private readonly List<McpApp> _refused = [];
    public IEnumerable<McpEntry> Waiting => Entries.Where(e => e.State == EntryState.Waiting);

    /// <summary>Something on the MCP page is different.</summary>
    public event Action? Changed;
    /// <summary>The user is needed: a request, or null when it's an app that wants in.</summary>
    public event Action<McpEntry?>? NeedsUser;
    /// <summary>The settings should be saved.</summary>
    public event Action? SettingsChanged;
    /// <summary>These connections should be closed. Null means all of them.</summary>
    public event Action<McpApp?>? Dropped;

    private DateTimeOffset Now => (Clock ?? TimeProvider.System).GetUtcNow();

    // ---------------------------------------------------------------- the switch and the apps

    public void TurnOn(bool on)
    {
        if (Settings.On == on) return;
        Settings.On = on;
        _refused.Clear();
        if (!on)
        {
            foreach (var e in Waiting.Where(e => e.AppKey != OwnApp.Key).ToList()) End(e, EntryState.Rejected, "MCP was turned off in PDC.");
            Strangers.Clear();
            Dropped?.Invoke(null);
        }
        SettingsChanged?.Invoke();
        Changed?.Invoke();
    }

    /// <summary>PDC's own chat box.</summary>
    public McpApp OwnApp { get; } = new() { Name = "Ask PDC", Allowed = true, Own = true };

    /// <summary>An app says hello. One the user hasn't answered about before is put to them.</summary>
    public McpApp Meet(string name, string program)
    {
        var seen = new McpApp { Name = AiText.Line(name, 60) is { Length: > 0 } n ? n : "An AI app", Program = program };
        // Nobody else can go by the name of PDC's own chat.
        if (seen.Name.Equals(OwnApp.Name, StringComparison.OrdinalIgnoreCase)) seen.Name += " (another app)";
        var known = Settings.Apps.Concat(Strangers).Concat(_refused).FirstOrDefault(a => a.Key == seen.Key);
        if (known is not null) return known;
        // Far more than anyone has: something is making them up.
        if (Strangers.Count >= 5) { seen.Refused = true; return seen; }
        Strangers.Add(seen);
        Changed?.Invoke();
        NeedsUser?.Invoke(null);
        return seen;
    }

    public void Answer(McpApp app, bool letIn)
    {
        Strangers.Remove(app);
        if (letIn) { app.Allowed = true; app.Refused = false; Settings.Apps.Add(app); SettingsChanged?.Invoke(); }
        else { app.Refused = true; _refused.Add(app); }
        Changed?.Invoke();
    }

    /// <summary>Forgets an app. If it comes back, the user is asked again.</summary>
    public void Disconnect(McpApp app)
    {
        app.Allowed = false;
        Settings.Apps.Remove(app);
        foreach (var e in Waiting.Where(e => e.AppKey == app.Key).ToList()) End(e, EntryState.Rejected, "The app was disconnected in PDC.");
        Dropped?.Invoke(app);
        SettingsChanged?.Invoke();
        Changed?.Invoke();
    }

    public void SetPermission(ToolGroup g, Allow a)
    {
        Settings.May.Set(g, a);
        SettingsChanged?.Invoke();
        Changed?.Invoke();
    }

    /// <summary>Ends requests nobody answered in time. The app calls this now and then.</summary>
    public void Tick()
    {
        foreach (var e in Waiting.Where(e => !e.Checking && Now - e.At >= LivesFor).ToList()) End(e, EntryState.Expired, $"Nobody answered within {LivesFor.TotalMinutes:0} minutes.");
    }

    /// <summary>PDC is closing, or signing out.</summary>
    public void EndWaiting(string why) { foreach (var e in Waiting.ToList()) End(e, EntryState.Cancelled, why); }

    /// <summary>The user pressed Stop in the chat box.</summary>
    public void CancelOwn(string why) { foreach (var e in Waiting.Where(e => e.AppKey == OwnApp.Key && !e.Checking).ToList()) End(e, EntryState.Cancelled, why); }

    // ---------------------------------------------------------------- calls

    /// <summary>One tool call from an app. Never throws: what went wrong is the answer.</summary>
    public async Task<(string Text, bool Error)> CallAsync(McpApp app, string tool, JsonObject args, CancellationToken ct = default)
    {
        try
        {
            if (!app.Own && !Settings.On) throw new McpProblem("MCP is turned off in PDC. The user can turn it on in the sidebar.");
            if (app.Refused) throw new McpProblem("The user didn't let this app into PDC. Don't try again unless they ask you to.");
            if (!app.Allowed) throw new McpProblem("PDC is asking the user whether to let this app in. Ask them to look at PDC, then try again once they have.");
            Tick();
            app.LastUsed = Now;
            var t = ToolCatalog.Find(tool) ?? throw new McpProblem($"There's no tool called \"{AiText.Line(tool)}\".");
            ToolArgs.Check(t, args);
            var a = new ToolArgs(args);
            return t.Group switch
            {
                ToolGroup.Requests when tool == "propose_job" => await AskAsync(app, JobSteps(args), AiText.Line(a.Str("title")!, 80), a.Str("reason")!, ct),
                ToolGroup.Requests when tool == "cancel_request" => (Cancel(app, a.Int("request")!.Value), false),
                ToolGroup.Requests => await CheckAsync(app, a.Int("request")!.Value, app.Own ? null : CheckWait, ct),
                ToolGroup.Look => (await LookAsync(app, tool, a, ct), false),
                _ => await AskAsync(app, [(tool, Without(args, "reason"))], null, a.Str("reason")!, ct),
            };
        }
        catch (OperationCanceledException) { return ("PDC stopped waiting for this. If it was already approved, it carries on by itself.", true); }
        catch (Exception ex) { return (Explain(ex), true); }
    }

    /// <summary>What went wrong, without anything secret in it.</summary>
    private static string Explain(Exception ex) => ex switch
    {
        McpProblem p => p.Message,
        PveApiException or HttpRequestException or DockerSetupException or StackChangedException or ComposeException or IOException or InvalidOperationException or TimeoutException => AiText.Tail(AiText.Visible(AiText.Hide(ex.Message)), 2000),
        _ => $"PDC had a problem with that ({ex.GetType().Name}).",
    };

    private static JsonObject Without(JsonObject args, string key) { var o = (JsonObject)args.DeepClone(); o.Remove(key); return o; }

    private static List<(string, JsonObject)> JobSteps(JsonObject args)
    {
        var l = new List<(string, JsonObject)>();
        foreach (var s in args["steps"]!.AsArray())
        {
            string Bad(string why) => $"Step {l.Count + 1}: {why}";
            if (s is not JsonObject o || o["tool"] is not JsonValue v || !v.TryGetValue<string>(out var name) || o["arguments"] is not JsonObject given) throw new McpProblem(Bad("each step needs \"tool\" and \"arguments\"."));
            var t = ToolCatalog.Find(name);
            if (t is null || t.Group is ToolGroup.Requests or ToolGroup.Look or ToolGroup.Logs) throw new McpProblem(Bad($"\"{AiText.Line(name)}\" can't be part of a job."));
            var clean = Without(given, "reason");
            try { ToolArgs.Check(t, clean, inJob: true); } catch (McpProblem ex) { throw new McpProblem(Bad(ex.Message)); }
            l.Add((name, clean));
        }
        return l.Count is > 0 and <= 10 ? l : throw new McpProblem("A job has 1 to 10 steps.");
    }

    private McpEntry NewEntry(McpApp app, EntryState state, string title, string why)
    {
        var e = new McpEntry { Id = ++_lastId, At = Now, App = app.Name, AppKey = app.Key, State = state, Title = title, Why = AiText.Visible(why.Length > 600 ? why[..600] + "…" : why) };
        Entries.Insert(0, e);
        if (Entries.Count > MostKept) Entries.RemoveRange(MostKept, Entries.Count - MostKept);
        return e;
    }

    private async Task<string> LookAsync(McpApp app, string tool, ToolArgs a, CancellationToken ct)
    {
        if (Settings.May.For(ToolGroup.Look) == Allow.Off) throw TurnedOff();
        var (title, text) = await _look.RunAsync(tool, a, ct);
        var e = NewEntry(app, EntryState.Looked, AiText.Line(title), "");
        _record.Write(e);
        Changed?.Invoke();
        return text;
    }

    private static McpProblem TurnedOff() => new("The user has turned this off for AI in PDC, on its MCP page.");

    private async Task<IReadOnlyList<PlannedStep>> PlanAsync(IReadOnlyList<(string Tool, JsonObject Args)> asked, CancellationToken ct)
    {
        if (ToolCatalog.Find(asked[0].Tool)!.Group != ToolGroup.Logs) return await Planner.PlanAsync(asked, ct);
        var (title, read) = await _look.LogAsync(asked[0].Tool, new ToolArgs(asked[0].Args), ct);
        return [new(new(asked[0].Tool, StepKind.Look, AiText.Line(title, 200)) { Rows = [new("Goes to", "The AI, and the company that runs it")], Notes = ["Logs can have passwords in them. PDC takes out the ones it recognises."] }, ToolGroup.Logs, (_, c) => read(c))];
    }

    private async Task<(string, bool)> AskAsync(McpApp app, List<(string Tool, JsonObject Args)> asked, string? title, string why, CancellationToken ct)
    {
        var may = Settings.May.For(asked.Select(x => ToolCatalog.Find(x.Tool)!.Group));
        if (may == Allow.Off) throw TurnedOff();
        if (may == Allow.Ask && Waiting.Count() >= MostWaiting) throw new McpProblem($"{MostWaiting} requests are already waiting for the user. Wait until they've answered some.");
        var steps = await PlanAsync(asked, ct);
        // Planning takes a moment, and the switch, the app or a permission may be different now.
        if ((!app.Own && !Settings.On) || !app.Allowed) throw new McpProblem("MCP was turned off in PDC, or this app was disconnected.");
        may = Settings.May.For(steps.Select(s => s.Group));
        if (may == Allow.Off) throw TurnedOff();
        if (may == Allow.Ask && Waiting.Count() >= MostWaiting) throw new McpProblem($"{MostWaiting} requests are already waiting for the user. Wait until they've answered some.");

        var e = NewEntry(app, may == Allow.Yes ? EntryState.Running : EntryState.Waiting, title ?? steps[0].Show.Title, why);
        e.Asked = asked;
        e.Steps = steps.Select(s => s.Show).ToList();
        if (may == Allow.Yes)
        {
            e.WithoutAsking = true;
            _ = CarryOutAsync(e, steps);
            return await CheckAsync(app, e.Id, app.Own ? null : RunWait, ct);
        }
        Changed?.Invoke();
        NeedsUser?.Invoke(e);
        if (app.Own) return await CheckAsync(app, e.Id, null, ct);
        return ($"Request {e.Id} is waiting for the user's approval in PDC. Nothing has been done yet. Tell them to look at PDC, then use check_request with {e.Id}.", false);
    }

    private McpEntry Own(McpApp app, int id) => Entries.FirstOrDefault(e => e.Id == id && e.State != EntryState.Looked && (e.AppKey == app.Key || (e.AppKey == "" && e.App == app.Name)))
        ?? throw new McpProblem($"You have no request {id}.");

    private string Cancel(McpApp app, int id)
    {
        var e = Own(app, id);
        if (e.State != EntryState.Waiting || e.Checking) throw new McpProblem(e.IsOver ? $"Request {id} is already over." : $"Request {id} has been approved and is being done, so it can't be taken back.");
        End(e, EntryState.Cancelled, "The AI took it back.");
        return $"Request {id} is taken back. Nothing was done.";
    }

    /// <summary>How a request is going. Waits for something to change; without a limit, until it's over.</summary>
    private async Task<(string, bool)> CheckAsync(McpApp app, int id, TimeSpan? limit, CancellationToken ct)
    {
        var e = Own(app, id);
        var was = e.State;
        var until = limit is { } l ? Clock.GetTimestamp() + (long)(l.TotalSeconds * Clock.TimestampFrequency) : long.MaxValue;
        while (!e.IsOver && (limit is null || e.State == was))
        {
            var left = limit is null ? Timeout.InfiniteTimeSpan : Clock.GetElapsedTime(Clock.GetTimestamp(), until);
            if (limit is not null && left <= TimeSpan.Zero) break;
            try { await e.News.Task.WaitAsync(left, Clock, ct); } catch (TimeoutException) { break; }
        }
        return (Describe(e), e.State == EntryState.Failed);
    }

    private static string Describe(McpEntry e) => e.State switch
    {
        EntryState.Waiting => $"Request {e.Id} is still waiting for the user's approval in PDC. Nothing has been done yet.",
        EntryState.Running => $"Request {e.Id} is approved and being done{(e.Steps.Count > 1 ? $", step {e.StepsDone + 1} of {e.Steps.Count}" : "")}{(e.Doing.Length > 0 ? $": {e.Doing}" : "")}. Use check_request to see how it ends.",
        EntryState.Done => $"Request {e.Id} is done.\n{(e.Result.Length > 0 ? e.Result : "What it gave back isn't kept after PDC is closed.")}",
        EntryState.Failed => $"Request {e.Id} failed. {e.Outcome}{(e.Result.Length > 0 ? "\n" + e.Result : "")}",
        EntryState.Rejected => $"Request {e.Id} was rejected, so nothing was done. {(e.Outcome.Length > 0 ? $"Reason: {e.Outcome}" : "The user gave no reason. Ask them what they'd like instead.")}",
        EntryState.Expired => $"Request {e.Id} ended, because {char.ToLowerInvariant(e.Outcome[0])}{e.Outcome[1..]} Nothing was done. Ask the user before trying again.",
        _ => $"Request {e.Id} was taken back. Nothing was done. {e.Outcome}",
    };

    // ---------------------------------------------------------------- the user's answer

    /// <summary>
    /// The user says yes to what they saw. If the same request would now do something else, it isn't
    /// done: the new details are shown and it asks again.
    /// </summary>
    /// <param name="seen">The signature of the steps that were on screen.</param>
    public async Task ApproveAsync(McpEntry e, string seen)
    {
        if (e.State != EntryState.Waiting || e.Checking) return;
        if (seen != Signature(e.Steps)) { e.ChangedSince = true; Changed?.Invoke(); return; }
        e.Checking = true;
        Changed?.Invoke();
        IReadOnlyList<PlannedStep> steps;
        try { steps = await PlanAsync(e.Asked, CancellationToken.None); }
        catch (Exception ex)
        {
            e.Checking = false;
            if (e.State == EntryState.Waiting) End(e, EntryState.Failed, "It can't be done any more. " + Explain(ex));
            return;
        }
        e.Checking = false;
        // Switched off, disconnected or closed while that was going on.
        if (e.State != EntryState.Waiting) return;
        if (Settings.May.For(steps.Select(s => s.Group)) == Allow.Off) { End(e, EntryState.Rejected, "This was turned off for AI in PDC."); return; }
        var now = steps.Select(s => s.Show).ToList();
        e.ChangedSince = Signature(now) != seen;
        e.Steps = now;
        if (e.ChangedSince) { Changed?.Invoke(); return; }
        await CarryOutAsync(e, steps);
    }

    public static string Signature(IEnumerable<ShownStep> steps) => string.Join("\u0003", steps.Select(s => s.Signature));

    public void Reject(McpEntry e, string reason)
    {
        if (e.State == EntryState.Waiting) End(e, EntryState.Rejected, reason.Trim());
    }

    private async Task CarryOutAsync(McpEntry e, IReadOnlyList<PlannedStep> steps)
    {
        e.State = EntryState.Running;
        _record.Write(e); // so it's there even if PDC is closed half way
        News(e);
        var said = new StringBuilder();
        var run = new McpRun(doing => { e.Doing = AiText.Line(doing); Changed?.Invoke(); }, upid => { e.Tasks.Add(upid); Changed?.Invoke(); }, (text, more) => Print(e, text, more));
        foreach (var s in steps)
        {
            try
            {
                var text = await s.Run(run, CancellationToken.None);
                said.Append(steps.Count > 1 ? $"{e.StepsDone + 1}. " : "").Append(text).Append('\n');
                e.StepsDone++;
                e.Doing = "";
                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                var why = Explain(ex);
                if (steps.Count > 1) why = $"Step {e.StepsDone + 1} of {steps.Count} failed: {why}" + (e.StepsDone > 0 ? $" The step{(e.StepsDone > 1 ? "s" : "")} before it {(e.StepsDone > 1 ? "were" : "was")} done and {(e.StepsDone > 1 ? "aren't" : "isn't")} undone: {string.Join(", ", steps.Take(e.StepsDone).Select(x => x.Show.Title))}." : "");
                e.Result = string.Join("\n", new[] { said.ToString().TrimEnd(), (ex as McpProblem)?.Output }.Where(x => !string.IsNullOrEmpty(x)));
                End(e, EntryState.Failed, why);
                try { await _world.RefreshAsync(); } catch { /* the page's own refresh will do it */ }
                return;
            }
        }
        e.Result = said.ToString().TrimEnd();
        End(e, EntryState.Done, "");
    }

    private const int MostPrinted = 60_000;
    private bool _telling;

    private void Print(McpEntry e, string text, bool more)
    {
        while (e.Printed.Count <= e.StepsDone) e.Printed.Add("");
        text = text.ReplaceLineEndings("\n");
        if (more) text = e.Printed[e.StepsDone] + text + "\n";
        // The end is what matters, and from the start of a line.
        if (text.Length > MostPrinted) text = text[^MostPrinted..] is var end && end.IndexOf('\n') is >= 0 and var cut ? end[(cut + 1)..] : end;
        e.Printed[e.StepsDone] = text;
        e.PrintedTimes++;
        if (!_telling) _ = TellSoonAsync();
    }

    /// <summary>A busy command prints faster than anyone can read, so pages hear a few times a second.</summary>
    private async Task TellSoonAsync()
    {
        _telling = true;
        await Task.Delay(200);
        _telling = false;
        Changed?.Invoke();
    }

    private void End(McpEntry e, EntryState state, string outcome)
    {
        (e.State, e.Outcome, e.Finished, e.Doing) = (state, outcome, Now, "");
        _record.Write(e);
        News(e);
    }

    private void News(McpEntry e)
    {
        var t = e.News;
        e.News = new(TaskCreationOptions.RunContinuationsAsynchronously);
        t.TrySetResult();
        Changed?.Invoke();
    }
}
