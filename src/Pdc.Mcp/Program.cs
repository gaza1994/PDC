using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Pdc.Core.Mcp;

// Standard output belongs to the MCP connection: nothing else may be written there.
var dataDir = Environment.GetEnvironmentVariable("PDC_DATA_DIR") is { Length: > 0 } custom
    ? custom : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PDC");
await using var pdc = new PdcLink(McpPipe.Name(dataDir));

var version = typeof(PdcLink).Assembly.GetName().Version?.ToString(3) ?? "0";
var options = new McpServerOptions
{
    ServerInfo = new Implementation { Name = "pdc", Title = "PDC", Version = version },
    ServerInstructions = ToolCatalog.Instructions,
    Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
    Handlers = new McpServerHandlers
    {
        ListToolsHandler = (request, ct) =>
        {
            pdc.Introduce(request.Server.ClientInfo); // so PDC can show the app as soon as it's set up
            return ValueTask.FromResult(new ListToolsResult { Tools = [.. ToolCatalog.All.Select(Describe)] });
        },
        CallToolHandler = async (request, ct) =>
        {
            pdc.Introduce(request.Server.ClientInfo);
            var arguments = new JsonObject();
            foreach (var (k, v) in request.Params?.Arguments ?? new Dictionary<string, JsonElement>()) arguments[k] = JsonNode.Parse(v.GetRawText());
            var (text, error) = await pdc.CallAsync(request.Params?.Name ?? "", arguments, ct);
            return new CallToolResult { Content = [new TextContentBlock { Text = text }], IsError = error };
        },
    },
};
await using var server = McpServer.Create(new StdioServerTransport(options), options);
await server.RunAsync();

static Tool Describe(McpTool t)
{
    using var schema = JsonDocument.Parse(t.Schema.ToJsonString());
    return new Tool
    {
        Name = t.Name, Description = t.Description, InputSchema = schema.RootElement.Clone(),
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = t.Group is ToolGroup.Look or ToolGroup.Logs || t.Name == "check_request",
            DestructiveHint = t.Group is ToolGroup.Delete or ToolGroup.Run or ToolGroup.Change || t.Name == "propose_job",
            OpenWorldHint = false,
        },
    };
}

/// <summary>The pipe to PDC. Opened when needed and again after PDC restarts.</summary>
internal sealed class PdcLink(string pipeName) : IAsyncDisposable
{
    private const string Closed = "PDC isn't open, or its MCP switch is off. Ask the user to open PDC, sign in, and turn on MCP in the sidebar. Then try again.";

    private readonly SemaphoreSlim _opening = new(1, 1);
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly Dictionary<long, TaskCompletionSource<JsonObject>> _waiting = [];
    private NamedPipeClientStream? _pipe;
    private JsonObject? _who;
    private long _id;

    public void Introduce(Implementation? app)
    {
        if (_who is not null) return;
        _who = new JsonObject { ["app"] = app?.Title ?? app?.Name ?? "An AI app", ["version"] = app?.Version ?? "" };
        _ = Task.Run(async () => { try { await OpenAsync(CancellationToken.None); } catch { /* PDC is closed: tried again when a tool is used */ } });
    }

    private async Task<NamedPipeClientStream> OpenAsync(CancellationToken ct)
    {
        await _opening.WaitAsync(ct);
        try
        {
            if (_pipe is { IsConnected: true } open) return open;
            // CurrentUserOnly also checks that the program answering belongs to this Windows user.
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(1500, ct);
                await McpPipe.WriteAsync(pipe, (JsonObject)_who!.DeepClone(), ct);
            }
            catch { await pipe.DisposeAsync(); throw; }
            _pipe = pipe;
            _ = ListenAsync(pipe);
            return pipe;
        }
        finally { _opening.Release(); }
    }

    private async Task ListenAsync(NamedPipeClientStream pipe)
    {
        try
        {
            var reader = new McpPipe.Reader(pipe);
            while (await McpPipe.ReadAsync(reader) is { } m)
            {
                TaskCompletionSource<JsonObject>? t;
                lock (_waiting) if (!_waiting.Remove((long?)m["id"] ?? 0, out t)) continue;
                t.TrySetResult(m);
            }
        }
        catch { /* gone */ }
        await pipe.DisposeAsync();
        lock (_waiting)
        {
            foreach (var t in _waiting.Values) t.TrySetException(new IOException("closed"));
            _waiting.Clear();
        }
    }

    public async Task<(string Text, bool Error)> CallAsync(string tool, JsonObject arguments, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _id);
        var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var pipe = await OpenAsync(ct);
            lock (_waiting) _waiting[id] = answer;
            await _writing.WaitAsync(ct);
            try { await McpPipe.WriteAsync(pipe, new JsonObject { ["id"] = id, ["tool"] = tool, ["arguments"] = arguments }, ct); }
            finally { _writing.Release(); }
            var m = await answer.Task.WaitAsync(ct);
            return ((string?)m["text"] ?? "", (bool?)m["error"] ?? false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return (answer.Task.IsFaulted ? "PDC closed, or its MCP switch was turned off, before it answered. " + Closed : Closed, true);
        }
        finally { lock (_waiting) _waiting.Remove(id); }
    }

    public async ValueTask DisposeAsync() { if (_pipe is { } p) await p.DisposeAsync(); }
}
