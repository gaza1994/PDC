using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Pdc.Core.Mcp;

namespace Pdc.Core.Tests;

public sealed partial class McpTests
{
    private string ChatDir => Path.Combine(_dir, "chats");
    private AskPdc Kept(McpHost h, FakeClaude c, Func<DateTimeOffset>? now = null, string server = "home") =>
        new(h, () => "k", () => AskModel.All[0], new HttpClient(c), new AskChats(ChatDir), () => server, now);

    [Fact]
    public async Task A_chat_carries_on_after_PDC_was_closed()
    {
        var at = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var w = new World();
        var h = Host(w);
        var claude = new FakeClaude(Says("tool_use", Thinking, Text("I\\u0027ll \\u003clook\\u003e."), Use("t1", "stop_guest", """{"guest":"web","reason":"r"}""")), Says("end_turn", Text("Stopped.")), Says("end_turn", Text("Yes.")));
        h.NeedsUser += e => _ = Yes(h, e!);
        var first = Kept(h, claude, () => at);
        await first.SendAsync("Stop web\nplease, my password=hunter2");
        first.Lines[2].Entry!.Printed = ["stopping"];
        await first.SendAsync("sure?");

        at = at.AddDays(2);
        var again = new FakeClaude(Says("end_turn", Text("Hello.")), Says("end_turn", Text("Bye.")));
        var h2 = Host(w);
        var second = Kept(h2, again, () => at);
        var saved = Assert.Single(second.Saved);
        Assert.Equal((first.Id, "Stop web please, my password=(hidden)"), (saved.Id, saved.Title));
        Assert.True(second.Open(saved.Id));
        Assert.Equal(first.Lines.Select(l => (l.By, l.Text)), second.Lines.Select(l => (l.By, l.Text)));
        Assert.Equal(EntryState.Done, second.Lines[2].Entry!.State);
        Assert.Equal("stopping", second.Lines[2].Entry!.Output(0));
        await second.SendAsync("and now?");
        await second.SendAsync("ok");

        // Everything from before goes back just as it was, or Claude's thinking wouldn't count.
        var (old, now) = (claude.Sent[2], again.Sent[0]);
        Assert.Equal(old["system"]!.ToJsonString(), now["system"]!.ToJsonString());
        Assert.Equal(old["tools"]!.ToJsonString(), now["tools"]!.ToJsonString());
        var (was, sent) = (old["messages"]!.AsArray(), now["messages"]!.AsArray());
        Assert.Equal(was.Count + 2, sent.Count);
        for (var i = 0; i < was.Count; i++) Assert.Equal(was[i]!.ToJsonString(), sent[i]!.ToJsonString());
        // Claude hears once that time has passed.
        var said = sent[sent.Count - 1]!["content"]!.AsArray();
        Assert.Contains("last used 2026-12-01 09:00", (string)said[0]!["text"]!);
        Assert.Equal("and now?", (string)said[1]!["text"]!);
        Assert.Equal("ok", (string)again.Sent[1]["messages"]!.AsArray().Last()!["content"]!);
        Assert.Equal(first.Id, Assert.Single(second.Saved).Id);
    }

    [Fact]
    public async Task A_chat_cut_off_by_closing_PDC_can_go_on_and_asks_nothing()
    {
        var w = new World();
        var h = Host(w);
        var asked = new TaskCompletionSource();
        h.NeedsUser += _ => asked.TrySetResult();
        var cut = Kept(h, new FakeClaude(Says("tool_use", Use("t1", "list_guests", "{}"), Use("t2", "stop_guest", """{"guest":"web","reason":"r"}"""))));
        _ = cut.SendAsync("Stop web");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // As if PDC was closed there: a new host that only has the record.
        var claude = new FakeClaude(Says("end_turn", Text("I'll look.")));
        var h2 = Host(w);
        var chat = Kept(h2, claude);
        Assert.True(chat.Open(cut.Id!));
        Assert.All(chat.Lines, l => Assert.True(l.Entry?.IsOver ?? true));
        Assert.Empty(h2.Waiting);
        await chat.SendAsync("carry on");
        var results = claude.Sent[0]["messages"]![2]!["content"]!.AsArray();
        Assert.Equal(["t1", "t2"], results.Select(r => (string)r!["tool_use_id"]!));
        Assert.All(results, r => Assert.Contains("PDC was closed", r!["content"]!.ToString()));
        Assert.Equal(0, w.Writes);
    }

    [Fact]
    public async Task A_chat_stays_with_its_server_and_can_be_deleted()
    {
        var h = Host(new World());
        FakeClaude Two() => new(Says("end_turn", Text("1")), Says("end_turn", Text("2")));
        var home = Kept(h, Two());
        var work = Kept(h, Two(), server: "work");
        await home.SendAsync("a");
        var a = home.Id!;
        home.Clear();
        Assert.Null(home.Id);
        await home.SendAsync("b");
        await work.SendAsync("w");
        Assert.Equal(["b", "a"], home.Saved.Select(s => s.Title));
        Assert.Equal("w", Assert.Single(work.Saved).Title);
        Assert.False(work.Open(a));

        Assert.True(home.Delete(a));
        Assert.Equal("2", home.Lines[^1].Text); // another chat was deleted, not this one
        Assert.True(home.Delete(home.Id!));
        Assert.Empty(home.Lines);
        Assert.Empty(home.Saved);
        Assert.True(work.DeleteAll());
        Assert.Empty(Directory.GetFiles(ChatDir));
        await work.SendAsync("new");
        Assert.Single(work.Saved);
    }

    [Fact]
    public async Task A_chat_deleted_while_it_works_isnt_saved_again()
    {
        var h = Host(new World());
        var asked = new TaskCompletionSource();
        h.NeedsUser += _ => asked.TrySetResult();
        var chat = Kept(h, new FakeClaude(Says("tool_use", Use("t1", "stop_guest", """{"guest":"web","reason":"r"}"""))));
        var sending = chat.SendAsync("x");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Single(chat.Saved);
        Assert.True(chat.DeleteAll());
        await sending;
        Assert.Equal((0, null, 0), (chat.Lines.Count, chat.Id, Directory.GetFiles(ChatDir).Length));
    }

    [Fact]
    public async Task An_open_chat_hears_when_it_has_been_left_for_long()
    {
        var at = DateTimeOffset.UtcNow;
        var claude = new FakeClaude(Says("end_turn", Text("1")), Says("end_turn", Text("2")), Says("end_turn", Text("3")));
        var chat = Kept(Host(new World()), claude, () => at);
        await chat.SendAsync("a");
        at = at.AddMinutes(50);
        await chat.SendAsync("b");
        at = at.AddHours(3);
        await chat.SendAsync("c");
        Assert.Equal("b", (string)claude.Sent[1]["messages"]![2]!["content"]!);
        Assert.Contains("Note from PDC", (string)claude.Sent[2]["messages"]![4]!["content"]![0]!["text"]!);
    }

    [Fact]
    public async Task A_chat_whose_thinking_is_refused_goes_on_without_it()
    {
        var claude = new FakeClaude((HttpStatusCode.BadRequest, """{"type":"error","error":{"type":"invalid_request_error","message":"messages.1.content.0: The block is bound to a different conversation."}}"""), Says("end_turn", Text("1")), Says("end_turn", Text("2")));
        var h = Host(new World());
        var chat = Kept(h, claude);
        await chat.SendAsync("a");
        Assert.Equal([SaidBy.User, SaidBy.Claude], chat.Lines.Select(l => l.By));
        Assert.Null(claude.Sent[0]["thinking"]);
        Assert.Equal("drop_block", (string)claude.Sent[1]["thinking"]!["block_binding"]!["prefix_mismatch_behavior"]!);
        Assert.Contains("thinking-binding-controls-2026-08-01", claude.Betas[1]);
        // It stays that way for this chat only.
        var again = Kept(h, new FakeClaude(Says("end_turn", Text("3"))));
        Assert.True(again.Open(chat.Id!));
        await chat.SendAsync("b");
        Assert.NotNull(claude.Sent[2]["thinking"]);
    }

    [Fact]
    public void Saved_chats_are_encrypted_and_dont_pile_up()
    {
        var chats = new AskChats(ChatDir);
        var now = DateTimeOffset.UtcNow;
        SavedChat Chat(int i) => new() { Id = $"c{i:00}", Title = "secret title", Used = now.AddMinutes(i), System = "s", Tools = System.Text.Json.JsonSerializer.SerializeToElement(Array.Empty<int>()) };
        string PathOf(string id) => Directory.GetFiles(ChatDir, $"*-{id}.chat").Single();
        for (var i = 0; i < 25; i++) { chats.Save("home", Chat(i)); File.SetLastWriteTimeUtc(PathOf($"c{i:00}"), now.UtcDateTime.AddMinutes(i - 60)); }
        chats.Save("work", Chat(1));
        var all = chats.List("home", now);
        Assert.Equal((AskChats.Most, "c24", "c05"), (all.Count, all[0].Id, all[^1].Id));
        Assert.All(Directory.GetFiles(ChatDir), f => Assert.DoesNotContain("secret title", Encoding.UTF8.GetString(File.ReadAllBytes(f))));

        File.WriteAllText(PathOf("c24"), "damaged");
        Assert.Null(chats.Load("home", "c24"));
        File.SetLastWriteTimeUtc(PathOf("c23"), now.UtcDateTime.AddDays(-31));
        Assert.Equal("c22", chats.List("home", now)[0].Id);
        Assert.Empty(Directory.GetFiles(ChatDir, "*-c23.chat"));
        Assert.True(chats.DeleteFor("home"));
        Assert.Single(chats.List("work", now));
    }
}
