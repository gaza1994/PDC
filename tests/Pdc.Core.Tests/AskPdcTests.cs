using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Pdc.Core.Mcp;

namespace Pdc.Core.Tests;

public sealed partial class McpTests
{
    /// <summary>Stands in for the Claude API: gives the next answer and keeps what it was sent.</summary>
    private sealed class FakeClaude(params (HttpStatusCode Code, string Body)[] answers) : HttpMessageHandler
    {
        public List<JsonObject> Sent = [];
        public List<string?> Keys = [];
        public List<string> Betas = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Sent.Add(JsonNode.Parse(await r.Content!.ReadAsStringAsync(ct))!.AsObject());
            Keys.Add($"{r.RequestUri!.Host} {r.Headers.Authorization}");
            Betas.Add(r.Headers.TryGetValues("anthropic-beta", out var betas) ? string.Join(",", betas) : "");
            var (code, body) = answers[Sent.Count - 1];
            return new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static (HttpStatusCode, string) Says(string stop, params string[] blocks) => (HttpStatusCode.OK,
        $$"""{"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-6","content":[{{string.Join(",", blocks)}}],"stop_reason":"{{stop}}","stop_sequence":null,"stop_details":null,"container":null,"context_management":null,"usage":{"input_tokens":1,"output_tokens":1,"cache_creation":null,"cache_creation_input_tokens":0,"cache_read_input_tokens":0,"inference_geo":null,"iterations":null,"output_tokens_details":null,"server_tool_use":null,"service_tier":"standard","speed":null} }""");
    private const string Thinking = """{"type":"thinking","thinking":"","signature":"c2lnbmF0dXJl"}""";
    private static string Text(string t) => $$"""{"type":"text","text":"{{t}}","citations":null}""";
    private static string Use(string id, string tool, string input) => $$"""{"type":"tool_use","id":"{{id}}","name":"{{tool}}","input":{{input}} }""";

    [Fact]
    public async Task The_chat_asks_like_any_app_and_passes_the_answer_back()
    {
        var w = new World();
        var h = Host(w, new McpSettings()); // the MCP switch is for other apps
        var claude = new FakeClaude(
            Says("tool_use", Thinking, Text("I'll have a look."), Use("t1", "list_guests", "{}"), Use("t2", "stop_guest", """{"guest":"web","reason":"You asked"}""")),
            Says("end_turn", Text("It's stopped.")));
        var chat = new AskPdc(h, () => "sk-test", () => AskModel.Find("claude-opus-5-6"), new HttpClient(claude));
        h.NeedsUser += e => { Assert.Equal(0, w.Writes); _ = Yes(h, e!); };
        await chat.SendAsync("Stop web");

        Assert.Equal([SaidBy.User, SaidBy.Claude, SaidBy.Tool, SaidBy.Tool, SaidBy.Claude], chat.Lines.Select(l => l.By));
        Assert.Equal("stopped", w.WebStatus);
        Assert.Equal((EntryState.Looked, EntryState.Done), (chat.Lines[2].Entry!.State, chat.Lines[3].Entry!.State));
        Assert.All(claude.Keys, k => Assert.Equal("api.anthropic.com Bearer sk-test", k));
        var (a, b) = (claude.Sent[0], claude.Sent[1]);
        Assert.Equal("claude-opus-5-6", (string)a["model"]!);
        Assert.Equal("default", (string)a["fallbacks"]!);
        Assert.DoesNotContain(a["tools"]!.AsArray(), t => (string)t!["name"]! == "check_request");
        Assert.Equal("object", (string)a["tools"]![0]!["input_schema"]!["type"]!);
        // What Claude said goes back exactly as it came, with both answers in one message after it.
        var said = b["messages"]![1]!["content"]!.AsArray();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Thinking), said[0]));
        Assert.Equal(4, said.Count);
        var results = b["messages"]![2]!["content"]!.AsArray();
        Assert.Equal(["t1", "t2"], results.Select(r => (string)r!["tool_use_id"]!));
        Assert.Contains("is done", results[1]!["content"]!.ToString());
    }

    [Fact]
    public async Task The_chat_doesnt_run_a_message_that_was_cut_off()
    {
        var w = new World();
        var h = Host(w);
        h.SetPermission(ToolGroup.Change, Allow.Yes);
        var claude = new FakeClaude(
            Says("schema_enforcement_failed", Use("t0", "stop_guest", """{"guest":"web","reason":"r"}""")),
            Says("max_tokens", Use("t1", "stop_guest", """{"guest":"web","reason":"r"}""")), Says("end_turn", Text("Sorry.")));
        var chat = new AskPdc(h, () => "k", () => AskModel.All[0], new HttpClient(claude));
        await chat.SendAsync("x");
        Assert.Equal((0, 3), (w.Writes, claude.Sent.Count));
        Assert.Single(claude.Sent[1]["messages"]!.AsArray()); // the first one was thrown away
        Assert.True((bool)claude.Sent[2]["messages"]![2]!["content"]![0]!["is_error"]!);
    }

    [Fact]
    public async Task Stopping_the_chat_takes_its_request_back()
    {
        var w = new World();
        var h = Host(w);
        var claude = new FakeClaude(Says("tool_use", Use("t1", "stop_guest", """{"guest":"web","reason":"r"}""")), Says("end_turn", Text("OK.")));
        var chat = new AskPdc(h, () => "k", () => AskModel.All[0], new HttpClient(claude));
        var asked = new TaskCompletionSource();
        h.NeedsUser += _ => asked.TrySetResult();
        var sending = chat.SendAsync("x");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(chat.Busy);
        chat.Stop();
        await sending;
        Assert.Equal((false, 0, EntryState.Cancelled), (chat.Busy, w.Writes, h.Entries[0].State));
        // Every call has its answer, so the conversation can go on.
        await chat.SendAsync("carry on");
        Assert.Equal("t1", (string)claude.Sent[1]["messages"]![2]!["content"]![0]!["tool_use_id"]!);
        Assert.Equal(SaidBy.Claude, chat.Lines[^1].By);
    }

    [Fact]
    public async Task The_model_can_be_changed_partway_through_a_chat()
    {
        const string mark = """{"type":"fallback","from":{"model":"claude-opus-5-6"},"to":{"model":"claude-opus-4-8"},"trigger":{"type":"refusal","category":"cyber"}}""";
        var use = AskModel.Find("claude-opus-5-6");
        var claude = new FakeClaude(Says("end_turn", mark, Text("One.")), Says("end_turn", Text("Two.")), Says("refusal"));
        var chat = new AskPdc(Host(new World()), () => "k", () => use, new HttpClient(claude));
        await chat.SendAsync("a");
        use = AskModel.Find(null);
        await chat.SendAsync("b");
        await chat.SendAsync("c");
        Assert.Equal(["claude-opus-5-6", "claude-haiku-5-5", "claude-haiku-5-5"], claude.Sent.Select(s => (string)s["model"]!));
        // Haiku has nothing to fall back to, but the mark in the chat still needs the beta.
        Assert.Equal([true, false, false], claude.Sent.Select(s => s.ContainsKey("fallbacks")));
        Assert.All(claude.Betas, b => Assert.Contains("server-side-fallback-2026-07-01", b));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(mark), claude.Sent[1]["messages"]![1]!["content"]![0]));
        Assert.Contains("Claude Haiku 5.5 can't help", chat.Lines[^1].Text);
    }

    [Theory]
    [InlineData(null, "claude-haiku-5-5")]
    [InlineData("claude-sonnet-5-6", "claude-sonnet-5-6")]
    [InlineData("claude-retired-1", "claude-haiku-5-5")]
    public void An_unknown_model_falls_back_to_the_default(string? saved, string used) => Assert.Equal(used, AskModel.Find(saved).Id);

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "authentication_error", "invalid x-api-key", "didn't accept the API key")]
    [InlineData(HttpStatusCode.BadRequest, "invalid_request_error", "Your credit balance is too low", "no credit left")]
    [InlineData((HttpStatusCode)529, "overloaded_error", "Overloaded", "busy")]
    public async Task The_chat_explains_what_went_wrong(HttpStatusCode code, string type, string message, string shown)
    {
        var claude = new FakeClaude((code, $$$"""{"type":"error","error":{"type":"{{{type}}}","message":"{{{message}}}"}}"""), Says("refusal"));
        var chat = new AskPdc(Host(new World()), () => "k", () => AskModel.All[0], new HttpClient(claude));
        await chat.SendAsync("x");
        Assert.Equal(SaidBy.Problem, chat.Lines[^1].By);
        Assert.Contains(shown, chat.Lines[^1].Text);
        await chat.SendAsync("again");
        Assert.Contains("can't help with that", chat.Lines[^1].Text);
    }
}
