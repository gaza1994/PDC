using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Pdc.Core.Api;
using Pdc.Core.Models;
using Pdc.Core.Terminal;

namespace Pdc.Core.Tests;

public class TermProtocolTests
{
    [Fact]
    public void Input_counts_utf8_bytes_not_chars() =>
        Assert.Equal("0:4:é\r\n", TermProtocol.Input("é\r\n")); // é is 2 bytes

    [Fact]
    public void Resize_and_login_lines()
    {
        Assert.Equal("1:120:40:", TermProtocol.Resize(120, 40));
        Assert.Equal("root@pam:PVEVNC:abc\n", TermProtocol.Login("root@pam", "PVEVNC:abc"));
    }

    [Fact]
    public void Websocket_path_swaps_termproxy_for_vncwebsocket()
    {
        Assert.Equal("nodes/pve1/lxc/101/vncwebsocket?port=5900&vncticket=PVEVNC%3Aa%2Bb",
            TermProtocol.WebSocketPath("nodes/pve1/lxc/101/termproxy", 5900, "PVEVNC:a+b"));
        Assert.Equal("wss://pve:8006", TermProtocol.ToWebSocketBase("https://pve:8006"));
    }

    [Fact]
    public async Task Client_builds_session_with_ticket_and_root_flag()
    {
        var h = new FakeHandler();
        h.On("POST", "/api2/json/access/ticket", """{"data":{"ticket":"PVE:root@pam:T","CSRFPreventionToken":"C","username":"root@pam"}}""");
        var c = new PveClient(new ServerProfile { Host = "pve", PinnedCertFingerprint = "AA:BB" }, h);
        await c.LoginAsync("pw");
        Assert.True(c.HasRootShell);
        var s = await c.CreateTermSessionAsync("nodes/pve1/termproxy", "pve1", "exec pct enter 101\r");
        Assert.Equal("PVE:root@pam:T", s.Ticket);
        Assert.Equal("C", s.Csrf);
        Assert.Null(s.TokenAuth);
        Assert.Equal("AA:BB", s.PinnedFingerprint);
    }

    [Fact]
    public void Api_token_never_counts_as_root_shell()
    {
        var c = new PveClient(new ServerProfile { Host = "pve", User = "root@pam!pdc", AuthMode = AuthMode.ApiToken }, new FakeHandler());
        c.UseApiToken("secret");
        Assert.False(c.HasRootShell);
    }

    [Fact]
    public async Task Handoff_round_trips_over_named_pipe()
    {
        var sent = new TermSession { BaseUrl = "https://pve:8006", ApiPath = "nodes/a/termproxy", Title = "a", Ticket = "T", InitialInput = "x\r" };
        var name = TermHandoff.Offer(sent);
        var got = await TermHandoff.ReceiveAsync(name);
        Assert.Equal(sent, got);
    }
}

/// <summary>End to end against a fake node that speaks the web UI's termproxy protocol.</summary>
public class TermProxyConnectionTests
{
    [Fact]
    public async Task Connects_logs_in_types_and_resizes()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();

        var received = new List<string>();
        string? cookie = null, csrf = null;
        var server = Task.Run(async () =>
        {
            // 1. POST termproxy
            var post = await listener.GetContextAsync();
            Assert.Equal("POST", post.Request.HttpMethod);
            Assert.EndsWith("/api2/json/nodes/pve1/termproxy", post.Request.Url!.AbsolutePath);
            cookie = post.Request.Headers["Cookie"];
            csrf = post.Request.Headers["CSRFPreventionToken"];
            var body = Encoding.UTF8.GetBytes("""{"data":{"port":"5901","ticket":"PVEVNC:xyz","user":"root@pam","upid":"UPID:x"}}""");
            post.Response.ContentType = "application/json";
            await post.Response.OutputStream.WriteAsync(body);
            post.Response.Close();

            // 2. websocket
            var wsCtx = await listener.GetContextAsync();
            Assert.Contains("vncwebsocket?port=5901&vncticket=PVEVNC%3Axyz", wsCtx.Request.RawUrl);
            var accepted = await wsCtx.AcceptWebSocketAsync("binary");
            var ws = accepted.WebSocket;
            var buf = new byte[4096];
            var r = await ws.ReceiveAsync(buf, default);
            received.Add(Encoding.UTF8.GetString(buf, 0, r.Count));          // login line
            await ws.SendAsync("OKroot@pve:~# "u8.ToArray(), WebSocketMessageType.Binary, true, default);
            for (var i = 0; i < 2; i++)
            {
                r = await ws.ReceiveAsync(buf, default);
                received.Add(Encoding.UTF8.GetString(buf, 0, r.Count));
            }
            await ws.SendAsync("hello\r\n"u8.ToArray(), WebSocketMessageType.Binary, true, default);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", default);
        });

        var session = new TermSession
        {
            BaseUrl = $"http://localhost:{port}", ApiPath = "nodes/pve1/termproxy", Title = "pve1",
            Ticket = "PVE:root@pam:T", Csrf = "C",
        };
        await using (var conn = await TermProxyConnection.ConnectAsync(session))
        {
            Assert.Equal("root@pve:~# ", Encoding.UTF8.GetString(conn.InitialOutput.Span));
            await conn.ResizeAsync(100, 30);
            await conn.SendInputAsync("ls\r");
            var buf = new byte[1024];
            var n = await conn.ReceiveAsync(buf);
            Assert.Equal("hello\r\n", Encoding.UTF8.GetString(buf, 0, n));
            Assert.Equal(0, await conn.ReceiveAsync(buf)); // closed
        }
        await server;

        Assert.Equal("PVEAuthCookie=PVE%3Aroot%40pam%3AT", cookie);
        Assert.Equal("C", csrf);
        Assert.Equal(["root@pam:PVEVNC:xyz\n", "1:100:30:", "0:3:ls\r"], received);
    }

    [Fact]
    public async Task Node_hanging_up_without_close_frame_is_a_normal_end()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var server = Task.Run(async () =>
        {
            var post = await listener.GetContextAsync();
            var body = Encoding.UTF8.GetBytes("""{"data":{"port":5901,"ticket":"T","user":"root@pam"}}""");
            await post.Response.OutputStream.WriteAsync(body);
            post.Response.Close();
            var wsCtx = await listener.GetContextAsync();
            var ws = (await wsCtx.AcceptWebSocketAsync("binary")).WebSocket;
            var buf = new byte[1024];
            await ws.ReceiveAsync(buf, default);
            await ws.SendAsync("OK"u8.ToArray(), WebSocketMessageType.Binary, true, default);
            await ws.SendAsync("exit\r\n"u8.ToArray(), WebSocketMessageType.Binary, true, default);
            await Task.Delay(100);
            wsCtx.Response.Abort(); // like termproxy when the shell exits: no close frame
        });

        var session = new TermSession { BaseUrl = $"http://localhost:{port}", ApiPath = "nodes/pve1/termproxy", Title = "t", Ticket = "T" };
        await using var conn = await TermProxyConnection.ConnectAsync(session);
        var buf = new byte[1024];
        Assert.Equal("exit\r\n", Encoding.UTF8.GetString(buf, 0, await conn.ReceiveAsync(buf)));
        Assert.Equal(0, await conn.ReceiveAsync(buf));
        await server;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }
}
