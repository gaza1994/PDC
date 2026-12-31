using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Pdc.App.Views;
using Pdc.Core.Api;
using Pdc.Core.Docker;
using Pdc.Core.Mcp;
using Pdc.Core.Models;
using Pdc.Core.Storage;

namespace Pdc.App.Services;

/// <summary>Joins the MCP host to the app: the pipe, the switch, notifications, and PDC's own Docker and host connections.</summary>
public sealed class McpService : IMcpWorld
{
    private readonly AppState _state;
    private readonly McpPipeServer _pipe;
    private readonly DispatcherQueue _ui;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly Notifier _notifier = new();
    private MainWindow? _window;

    public McpHost Host { get; }

    public McpService(AppState state)
    {
        _state = state;
        _ui = DispatcherQueue.GetForCurrentThread();
        Host = new McpHost(this, state.Settings.Mcp, new McpRecord(Path.Combine(PdcPaths.DataDir, "mcp")));
        _pipe = new McpPipeServer(McpPipe.Name(PdcPaths.DataDir), Host, OnUi);
        Host.SettingsChanged += () => { state.Store.Save(state.Settings); _pipe.Listen(Host.Settings.On); };
        Host.Dropped += app => _pipe.Close(app);
        Host.NeedsUser += Call;
        _clock.Tick += (_, _) => DockerUi.Safely(Host.Tick);
    }

    // ---------------------------------------------------------------- the chat box

    private static readonly string KeyTarget = CredentialStore.TargetFor("ask", "api-key");
    private bool? _hasKey;

    /// <summary>Kept here, so a conversation carries on while you look at another page.</summary>
    public AskPdc Chat => field ??= new AskPdc(Host, () => CredentialStore.Read(KeyTarget), () => Model, chats: _chats, server: () => _state.Profile is { } p ? ServerOf(p) : null);
    private readonly AskChats _chats = new(Path.Combine(PdcPaths.DataDir, "mcp", "chats"));
    /// <summary>With the address, so a connection that's pointed at another server doesn't bring its chats along.</summary>
    private static string ServerOf(ServerProfile p) => $"{p.Id}|{p.Host}|{p.Port}".ToLowerInvariant();
    /// <summary>For a connection the user removes.</summary>
    public void ForgetChats(ServerProfile p) => _chats.DeleteFor(ServerOf(p));
    /// <summary>Used from the next message on, in the same chat.</summary>
    public AskModel Model
    {
        get => AskModel.Find(_state.Settings.AskModel);
        set { _state.Settings.AskModel = value.Id; _state.Store.Save(_state.Settings); }
    }
    public bool HasKey => _hasKey ??= CredentialStore.Read(KeyTarget) is { Length: > 0 };
    public void SetKey(string? key)
    {
        if (key is null) CredentialStore.Delete(KeyTarget); else CredentialStore.Save(KeyTarget, "Claude API key", key);
        _hasKey = key is not null;
    }

    /// <summary>Requests to answer and apps to let in.</summary>
    public int NeedsAnswer => Host.Waiting.Count() + Host.Strangers.Count;

    public void Start(MainWindow window)
    {
        _window = window;
        _notifier.Clicked += () => _ui.TryEnqueue(() => DockerUi.Safely(Open));
        _clock.Start();
        _ = Task.Run(() => _chats.Prune(DateTimeOffset.Now));
        _pipe.Listen(Host.Settings.On);
        // Kept in step with PDC, for apps that were connected before an update.
        if (Host.Settings.On) _ = Task.Run(() => { try { PlaceBridge(); } catch (Exception ex) { Log.Write($"MCP: {ex.Message}"); } });
    }

    public void Stop()
    {
        _clock.Stop();
        Host.EndWaiting("PDC was closed.");
        if (Host.Settings.Apps.Count > 0) _state.Store.Save(_state.Settings); // when each app was last used
        _pipe.Dispose();
        _notifier.Dispose();
    }

    /// <summary>A request is for the host it was made on, so it doesn't outlive the connection.</summary>
    public void SignedOut()
    {
        Host.EndWaiting("PDC signed out of the host.");
        Chat.Clear();
    }

    private void Open()
    {
        if (_window is null) return;
        Notifier.BringForward(_window);
        if (_state.Client is not null) _window.Navigate("mcp");
    }

    private void Call(McpEntry? e)
    {
        // The chat box shows its own requests where the user is typing.
        if (_window is null || (e?.App == Host.OwnApp.Name && Notifier.IsInFront(_window))) return;
        var title = e is null ? "An AI app wants to use PDC" : $"{e.App} is asking for something";
        var text = e is null ? "Open MCP in PDC to let it in, or not." : e.Steps.Count > 1 ? $"A job with {e.Steps.Count} steps. Nothing happens until you approve it." : $"{RequestCard.Word(e.Kind)} {e.Steps[0].Title}. Nothing happens until you approve it.";
        if (Notifier.IsInFront(_window)) { if (_window.Showing != "mcp") _state.Info(title, text); }
        else _notifier.Show(_window, title, text);
    }

    /// <summary>Runs something on the window's thread, which is the only one the host is used from.</summary>
    private Task OnUi(Func<Task> work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ui.TryEnqueue(async () => { try { await work(); done.SetResult(); } catch (Exception ex) { done.SetException(ex); } }))
            done.SetException(new OperationCanceledException("PDC is closing."));
        return done.Task;
    }

    // ---------------------------------------------------------------- pdc-mcp.exe

    /// <summary>
    /// Where AI apps should start pdc-mcp.exe from. Not PDC's own folder once it's installed: an app that
    /// has it open there would stop PDC from updating itself.
    /// </summary>
    public static string PlaceBridge()
    {
        // Starting PDC, turning MCP on and connecting an app can all ask for it at the same moment.
        lock (Placing) return Place();
    }

    private static readonly Lock Placing = new();

    private static string Place()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "pdc-mcp.exe");
        if (!File.Exists(beside)) throw new FileNotFoundException("pdc-mcp.exe is missing from PDC's folder. Install PDC again.");
        // A development build isn't one file, so it only works where it is.
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "pdc-mcp.dll"))) return beside;
        var dir = Path.Combine(PdcPaths.DataDir, "mcp");
        var place = Path.Combine(dir, "pdc-mcp.exe");
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.GetFiles(dir, "pdc-mcp.old-*"))
            try { File.Delete(old); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* still open in an app */ }
        var (a, b) = (new FileInfo(beside), new FileInfo(place));
        if (b.Exists && a.Length == b.Length && a.LastWriteTimeUtc == b.LastWriteTimeUtc) return place;
        var fresh = place + ".new";
        File.Copy(beside, fresh, true);
        // One that's running can't be replaced, but it can be moved aside.
        if (b.Exists) File.Move(place, Path.Combine(dir, $"pdc-mcp.old-{DateTime.UtcNow.Ticks}"));
        File.Move(fresh, place, true);
        return place;
    }

    // ---------------------------------------------------------------- what the tools use

    public PveClient? Client => _state.Client;
    public string? SshKey { get { try { return GuestDialogs.DefaultSshKey(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } } }
    public string? DockerMachineIn(int vmid) => _state.Docker.Machines.FirstOrDefault(m => m.VmId == vmid)?.Name;

    public async Task RefreshAsync()
    {
        await _state.RefreshAsync();
        await _state.SyncTasksAsync();
    }

    public Task<(string Private, string Public)> MakeKeyAsync() => DockerSsh.MakeKeyAsync(_state.Tools.SshKeygen);
    public Task<CloudBootOutput> WatchBootAsync(Guest vm, TimeSpan patience, CancellationToken ct) => BootWatcher.WatchAsync(_state.Client!, vm, patience, ct);

    public async Task<CommandResult> SshAsync(DockerMachine m, string privateKey, string command, string? input, TimeSpan patience, Action<string>? onLine, CancellationToken ct)
    {
        // The key is only on disk while the command runs, in a folder only this user can open.
        var ssh = new DockerSsh(m, _state.Tools.Ssh, Path.Combine(PdcPaths.DataDir, "mcp", "ssh"));
        try
        {
            ssh.Prepare(privateKey);
            var r = await ssh.RunAsync(command, input, patience, onLine, ct);
            if (r.Ok) ssh.LearnHostKeys();
            return r;
        }
        finally { ssh.Forget(); }
    }

    public Task<LxcRunResult> RunInLxcAsync(Guest g, string script, TimeSpan patience, Action<string> live, CancellationToken ct) => LxcRun.RunAsync(_state.Client!, g, script, patience, live, ct);

    public IMcpDocker? Docker => _state.Docker is { Session: not null, Stacks: not null, Jobs: not null, Machine: { } m } d ? new Machinery(d, m) : null;

    private sealed class Machinery(DockerService d, DockerMachine m) : IMcpDocker
    {
        private static InvalidOperationException Gone => new("PDC lost its connection to the Docker machine.");
        public string Id => m.Id;
        public string Machine => m.Name;
        public string? Address => m.Address;
        public IReadOnlyList<DockerContainer> Containers => d.Containers;
        public IReadOnlyList<DockerStack> Stacks => d.AllStacks;
        public DockerClient Client => d.Session?.Client ?? throw Gone;
        public DockerStacks Files => d.Stacks ?? throw Gone;
        public async Task RefreshAsync()
        {
            await d.RefreshContainersAsync();
            await d.RefreshStackFilesAsync();
            if (d.Session is null) throw Gone;
        }
        public Task WithContainerAsync(DockerContainer c, string doing, Func<DockerClient, Task> work) => d.WithContainerAsync(c, doing, work);
        public Task WithStackAsync(string name, string action, Func<DockerStacks, Task> work) => d.WithStackAsync(name, action, work);
        public Task ChangeAsync(Func<DockerClient, DockerJobs, Task> work) => d.ChangeAsync(c => work(c, d.Jobs ?? throw Gone));
    }
}
