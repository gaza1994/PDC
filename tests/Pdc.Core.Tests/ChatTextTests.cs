using Pdc.Core.Mcp;

namespace Pdc.Core.Tests;

public sealed class ChatTextTests
{
    private static string Show(IEnumerable<Span> s) => string.Concat(s.Select(x =>
        x.Link is not null && x.Code ? $"<LC:{x.Text}>" : x.Link is not null ? $"<L:{x.Text}>" : x.Code ? $"<C:{x.Text}>" : x.Bold ? $"<B:{x.Text}>" : x.Text));

    private static string Show(string text) => string.Join("\n", ChatText.Read(text).Select(b => b.Kind switch
    {
        BlockKind.Text => $"P {Show(b.Spans)}", BlockKind.Heading => $"H{b.Level} {Show(b.Spans)}", BlockKind.Item => $"I{b.Level} {b.Marker} {Show(b.Spans)}",
        BlockKind.Code => $"C {b.Code}", BlockKind.Line => "--",
        _ => "T " + string.Join(" / ", b.Rows.Select(r => string.Join(" ; ", r.Select(Show)))) + " " + string.Concat(b.Right.Select(r => r ? 'r' : 'l')),
    }));

    [Theory]
    [InlineData("## Disks ##\nAll **fine**.\nReally.\n\nBye", "H2 Disks\nP All <B:fine>.\nReally.\nP Bye")]
    [InlineData("1. **One**\n2) two\n   more `x`\n  - in\n\n***\n#no", "I0 1. <B:One>\nI0 2) two\nmore <C:x>\nI1 \u2022 in\n--\nP #no")]
    [InlineData("**/*.js and 2 ** 3 and a * b\n--rm -f\n-x", "P **/*.js and 2 ** 3 and a * b\n--rm -f\n-x")]
    [InlineData("Run:\n```bash\n# not a heading\n  a | b\n\nend\n```\nDone", "P Run:\nC # not a heading\n  a | b\n\nend\nP Done")]
    [InlineData("- x\n  ```\n  docker ps\n    in\n  ```\n~~~~\n```\n~~~~", "I0 \u2022 x\nC docker ps\n  in\nC ```")]
    [InlineData("```\ncut off", "C cut off")]
    [InlineData("| Disk | Used |\n|:--|--:|\n| `a|b` | 9% |\n| c\\|d |\n| e | f | g |\nafter", "T Disk ; Used / <C:a|b> ; 9% / c|d ;  / e ; f | g lr\nP after")]
    [InlineData("a | b\nnot a table", "P a | b\nnot a table")]
    [InlineData("", "")]
    public void Reads_blocks(string text, string shown) => Assert.Equal(shown, Show(text));

    [Theory]
    [InlineData("It's at http://192.0.2.10:3001.", "It's at <L:http://192.0.2.10:3001>.")]
    [InlineData("(see https://a.test/x_(y)) **http://b.test/**", "(see <L:https://a.test/x_(y)>) <L:http://b.test/>")]
    [InlineData("`http://a.test:81` and `curl http://a.test`", "<LC:http://a.test:81> and <C:curl http://a.test>")]
    // Where a link goes is never hidden behind its name.
    [InlineData("[your bank](https://evil.test/x)", "your bank (<L:https://evil.test/x>)")]
    [InlineData("[https://good.test](https://evil.test)", "https://good.test (<L:https://evil.test>)")]
    // Not web addresses, or made to look like another one.
    [InlineData("[x](javascript:alert) file:///c:/x https://good.test@evil.test/", "[x](javascript:alert) file:///c:/x https://good.test@evil.test/")]
    public void Links_only_plain_web_addresses(string text, string shown) => Assert.Equal(shown, Show(ChatText.Read(text).Single().Spans));

    [Fact]
    public void Copes_with_odd_text_quickly()
    {
        var rnd = new Random(7);
        const string bits = "`*|-#[]()~ \n:1.\\ahttp://";
        for (var i = 0; i < 3000; i++) ChatText.Read(string.Concat(Enumerable.Range(0, 60).Select(_ => bits[rnd.Next(bits.Length)])));
        var took = System.Diagnostics.Stopwatch.StartNew();
        foreach (var s in new[] { "**a", "|", "[a](", "`", "- ", "|-", "http://(" }) ChatText.Read(string.Concat(Enumerable.Repeat(s, 5000)) + "\n" + string.Concat(Enumerable.Repeat(s, 5000)));
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(5), took.Elapsed.ToString());
    }
}
