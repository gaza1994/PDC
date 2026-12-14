using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pdc.Core.Api;

namespace Pdc.Core.Terminal;

/// <summary>
/// Everything pdc-term needs to open one API terminal: where, as whom, and what to type first.
/// Handed over a current-user-only named pipe, never on the command line.
/// </summary>
public sealed record TermSession
{
    public required string BaseUrl { get; init; }          // https://host:8006
    public required string ApiPath { get; init; }          // nodes/pve1/termproxy, nodes/pve1/lxc/101/termproxy, ...
    public required string Title { get; init; }
    public string? Ticket { get; init; }                   // PVEAuthCookie value (ticket login)
    public string? Csrf { get; init; }
    public string? TokenAuth { get; init; }                // "user@realm!id=secret" (API token login)
    public string? PinnedFingerprint { get; init; }
    public string? InitialInput { get; init; }             // typed once the shell is up, e.g. "exec pct enter 101\r"
    public int InitialInputDelayMs { get; init; }          // wait this long after connecting before typing it (serial ports attach late)

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>
/// The termproxy wire protocol used by the PVE web UI's xterm.js console:
/// login line "user:ticket\n", answer "OK"; then input "0:&lt;utf8 bytes&gt;:&lt;data&gt;",
/// resize "1:&lt;cols&gt;:&lt;rows&gt;:", keep-alive "2". Output arrives as raw terminal bytes.
/// </summary>
public static class TermProtocol
{
    public const string Ping = "2";
    public static string Input(string text) => $"0:{Encoding.UTF8.GetByteCount(text)}:{text}";
    public static string Resize(int cols, int rows) => $"1:{cols}:{rows}:";
    public static string Login(string user, string ticket) => $"{user}:{ticket}\n";

    public static string ToWebSocketBase(string baseUrl) =>
        baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss://" + baseUrl[8..]
        : baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "ws://" + baseUrl[7..]
        : baseUrl;

    /// <summary>nodes/x/termproxy →nodes/x/vncwebsocket?port=..&amp;vncticket=..</summary>
    public static string WebSocketPath(string apiPath, int port, string vncTicket)
    {
        const string suffix = "termproxy";
        if (!apiPath.EndsWith(suffix, StringComparison.Ordinal)) throw new ArgumentException("Not a termproxy path.", nameof(apiPath));
        return $"{apiPath[..^suffix.Length]}vncwebsocket?port={port}&vncticket={Uri.EscapeDataString(vncTicket)}";
    }
}

/// <summary>A live API terminal: POST termproxy, then a websocket to vncwebsocket.</summary>
public sealed class TermProxyConnection : IAsyncDisposable
{
    private readonly ClientWebSocket _ws;
    private readonly HttpClient _http;
    private readonly TermSession _session;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    /// <summary>Output that arrived together with the "OK" answer.</summary>
    public ReadOnlyMemory<byte> InitialOutput { get; }

    /// <summary>The node's task for this terminal; it stops when the shell exits.</summary>
    public string? Upid { get; }

    private TermProxyConnection(ClientWebSocket ws, HttpClient http, TermSession session, string? upid, ReadOnlyMemory<byte> initial)
    {
        _ws = ws;
        _http = http;
        _session = session;
        Upid = upid;
        InitialOutput = initial;
    }

    public static async Task<TermProxyConnection> ConnectAsync(TermSession s, CancellationToken ct = default)
    {
        var pinning = new CertificatePinning(s.PinnedFingerprint);

        // 1. Ask the node for a terminal. Its answer holds the port and a one-time ticket.
        var http = new HttpClient(pinning.CreateHandler()) { BaseAddress = new Uri($"{s.BaseUrl}/api2/json/"), Timeout = TimeSpan.FromSeconds(20) };
        using var req = new HttpRequestMessage(HttpMethod.Post, s.ApiPath) { Content = new FormUrlEncodedContent([]) };
        AddAuth(req.Headers, s, isWrite: true);
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new PveApiException(resp.StatusCode, $"{(int)resp.StatusCode} {resp.ReasonPhrase}: could not open a terminal ({s.ApiPath}).", body);
        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");
        var port = data.GetProperty("port").ValueKind == JsonValueKind.String
            ? int.Parse(data.GetProperty("port").GetString()!) : data.GetProperty("port").GetInt32();
        var vncTicket = data.GetProperty("ticket").GetString()!;
        var user = data.GetProperty("user").GetString()!;
        var upid = data.TryGetProperty("upid", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;

        // 2. Open the websocket. Same auth as the REST call; subprotocol "binary" like the web UI.
        var ws = new ClientWebSocket();
        try
        {
            ws.Options.AddSubProtocol("binary");
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            ws.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                pinning.Validate(cert as System.Security.Cryptography.X509Certificates.X509Certificate2
                                 ?? (cert is null ? null : new System.Security.Cryptography.X509Certificates.X509Certificate2(cert)), errors);
            if (s.TokenAuth is not null) ws.Options.SetRequestHeader("Authorization", $"PVEAPIToken={s.TokenAuth}");
            else if (s.Ticket is not null) ws.Options.SetRequestHeader("Cookie", $"PVEAuthCookie={Uri.EscapeDataString(s.Ticket)}");

            var wsUri = new Uri(TermProtocol.ToWebSocketBase(s.BaseUrl) + "/api2/json/" + TermProtocol.WebSocketPath(s.ApiPath, port, vncTicket));
            await ws.ConnectAsync(wsUri, ct);

            // 3. Log in to the terminal and wait for "OK".
            await ws.SendAsync(Encoding.UTF8.GetBytes(TermProtocol.Login(user, vncTicket)), WebSocketMessageType.Text, true, ct);
            var buf = new byte[16 * 1024];
            var first = await ws.ReceiveAsync(buf, ct);
            if (first.MessageType == WebSocketMessageType.Close || first.Count < 2 || buf[0] != (byte)'O' || buf[1] != (byte)'K')
                throw new IOException("The node refused the terminal login: " + Encoding.UTF8.GetString(buf, 0, first.Count).Trim());
            return new TermProxyConnection(ws, http, s, upid, buf.AsMemory(2, first.Count - 2).ToArray());
        }
        catch
        {
            ws.Dispose();
            http.Dispose();
            throw;
        }
    }

    internal static void AddAuth(HttpRequestHeaders h, TermSession s, bool isWrite)
    {
        if (s.TokenAuth is not null) h.Authorization = new AuthenticationHeaderValue("PVEAPIToken", s.TokenAuth);
        else if (s.Ticket is not null)
        {
            h.Add("Cookie", $"PVEAuthCookie={Uri.EscapeDataString(s.Ticket)}");
            if (isWrite && s.Csrf is not null) h.Add("CSRFPreventionToken", s.Csrf);
        }
        else throw new InvalidOperationException("The terminal session has no credentials.");
    }

    /// <summary>
    /// Whether the node's terminal task is still running. The proxy on port 8006 only notices a
    /// finished shell when something is next sent through it, so this is how a tab learns its
    /// shell has gone without waiting for a keystroke. Null when it can't tell.
    /// </summary>
    /// <summary>Why the last <see cref="IsShellRunningAsync"/> returned null, for the log.</summary>
    public string? LastStatusError { get; private set; }

    public async Task<bool?> IsShellRunningAsync(CancellationToken ct = default)
    {
        LastStatusError = null;
        if (Upid is null) { LastStatusError = "termproxy gave no task id"; return null; }
        var parts = Upid.Split(':');
        if (parts.Length < 2) { LastStatusError = "bad task id " + Upid; return null; }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"nodes/{parts[1]}/tasks/{Uri.EscapeDataString(Upid)}/status");
            AddAuth(req.Headers, _session, isWrite: false);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) { LastStatusError = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}"; return null; }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return doc.RootElement.GetProperty("data").GetProperty("status").GetString() == "running";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastStatusError = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    public Task SendInputAsync(string text, CancellationToken ct = default) => SendTextAsync(TermProtocol.Input(text), ct);
    public Task ResizeAsync(int cols, int rows, CancellationToken ct = default) => SendTextAsync(TermProtocol.Resize(cols, rows), ct);
    public Task PingAsync(CancellationToken ct = default) => SendTextAsync(TermProtocol.Ping, ct);

    private async Task SendTextAsync(string msg, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try { await _ws.SendAsync(Encoding.UTF8.GetBytes(msg), WebSocketMessageType.Text, true, ct); }
        finally { _sendLock.Release(); }
    }

    /// <summary>Reads terminal output. Returns 0 when the session has ended.</summary>
    public async Task<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (true)
        {
            ValueWebSocketReceiveResult r;
            try
            {
                r = await _ws.ReceiveAsync(buffer, ct);
            }
            catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
            {
                // termproxy drops the connection without a close frame when the shell exits: a normal end.
                return 0;
            }
            if (r.MessageType == WebSocketMessageType.Close) return 0;
            if (r.Count > 0) return r.Count;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // Open: we're hanging up. CloseReceived: the node hung up; answer so the close completes cleanly.
            if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
        catch { /* already gone */ }
        _ws.Dispose();
        _http.Dispose();
        _sendLock.Dispose();
    }
}
