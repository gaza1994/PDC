using Pdc.Core.Docker;

namespace Pdc.Core.Tests;

public class ComposeHintsTests
{
    private const string File = "services:\n  web:\n    image: nginx\n    ¦\n  db:\n    image: postgres\nvolumes:\n  data:\nnetworks:\n  lan:\n";

    /// <summary>Suggestions where ¦ is.</summary>
    private static (string Typed, List<string> Hints) At(string text, bool asked = false)
    {
        var at = text.IndexOf('¦');
        text = text.Remove(at, 1).Replace('\n', '\r'); // as the text box gives it
        var (start, hints) = ComposeHints.For(text, at, ["DB_PASSWORD", "TZ"], ["redis:7", "nginx:1"], asked);
        return (text[start..at], hints.Select(h => h.Text).ToList());
    }

    private static List<string> In(string typed) => At(File.Replace("¦", typed)).Hints;

    [Theory]
    [InlineData("re¦", "restart: ")]
    [InlineData("restart: ¦", "unless-stopped")]
    [InlineData("restart: al¦", "always")]
    [InlineData("image: re¦", "redis:7")]
    [InlineData("depends_on:\n      - ¦", "db")]
    [InlineData("depends_on:\n    - ¦", "db")]
    [InlineData("volumes:\n      - da¦", "data:/")]
    [InlineData("networks:\n      - ¦", "lan")]
    [InlineData("network_mode: se¦", "service:db")]
    [InlineData("environment:\n      A: $¦", "${DB_PASSWORD}")]
    [InlineData("environment:\n      A: ${T¦", "${TZ}")]
    [InlineData("environment:\n      A: ${T¦}", "${TZ}")]
    [InlineData("environment:\n      T¦", "TZ: ${TZ}")]
    [InlineData("environment:\n      - T¦", "TZ=${TZ}")]
    [InlineData("healthcheck:\n      in¦", "interval: ")]
    public void Suggests_what_fits_there(string typed, string first) => Assert.Equal(first, In(typed)[0]);

    [Theory]
    [InlineData("¦")]              // nothing typed yet
    [InlineData("ima¦")]           // it has one already
    [InlineData("# re¦")]          // a comment
    [InlineData("re¦start")]       // the middle of a word
    [InlineData("privileged: true¦")]
    public void Stays_quiet_otherwise(string typed) => Assert.Empty(In(typed));

    [Fact]
    public void Lists_everything_when_asked()
    {
        var all = At(File, asked: true).Hints;
        Assert.Contains("ports:", all);
        Assert.DoesNotContain("image: ", all);
        Assert.Equal(["services:"], At("se¦").Hints.Take(1));
        Assert.Empty(At("services:\n  w¦").Hints); // a name of your own
    }

    [Fact]
    public void Says_how_much_was_typed() => Assert.Equal("${T", At(File.Replace("¦", "x: ${T¦")).Typed);

    [Fact]
    public void Env_values_can_be_listed_renamed_and_merged()
    {
        var e = new EnvFile("# mine\nA=1\nexport B='two words'\nA=3\n");
        Assert.Equal([("A", "3"), ("B", "two words")], e.Values);
        Assert.Equal("# mine\nA=1\nexport C='two words'\nA=3\n", e.Rename("B", "C").Text);
        var m = new EnvFile("X=1\nY=2\n").Merge(new EnvFile("# theirs\r\nY=\"new one\"\r\nZ=a$b\r\n"));
        Assert.Equal([("X", "1"), ("Y", "new one"), ("Z", "a$b")], m.Values);
        Assert.Equal("# theirs\nZ=1\n", new EnvFile("").Merge(new EnvFile("# theirs\nZ=1")).Text);
    }

    [Fact]
    public void Knows_which_env_values_no_container_gets()
    {
        var f = new StackFiles(ComposeFile.Parse("services:\n  web:\n    image: a:${TAG} # ${OLD}\n"), new EnvFile("TAG=1\nOLD=2\nNEW=3\nCOMPOSE_PROFILES=x\n"));
        Assert.Equal(["OLD", "NEW"], f.Unused());
        f = f.Give("web", "NEW");
        Assert.Equal(["OLD"], f.Unused());
        Assert.Contains("NEW: ${NEW}", f.Compose.Text);
        var had = new StackFiles(ComposeFile.Parse("services:\n  web:\n    image: a\n    environment:\n      - TZ=UTC # here\n"), new EnvFile("TZ=Europe/London\n")).Give("web", "TZ");
        Assert.Contains("- TZ=${TZ} # here", had.Compose.Text);
        foreach (var how in new[] { "env_file: .env", "env_file: [.env]", "env_file:\n      - other.txt\n      - ./.env" })
            Assert.Empty((f with { Compose = ComposeFile.Parse($"services:\n  web:\n    image: a\n    {how}\n") }).Unused());
    }

    [Fact]
    public async Task A_renamed_service_makes_room_before_the_new_one_starts()
    {
        var sent = "";
        var stacks = new DockerStacks((_, input, _, _, _) => { sent = input ?? ""; return Task.FromResult(new CommandResult(0, "", "")); });
        await stacks.DeployAsync(new DockerStack("kuma", "/opt/stacks/kuma", "compose.yaml", []), "services:\n  server:\n    image: a\n", "", new string('0', 64));
        int At(string s) => sent.IndexOf(s, StringComparison.Ordinal);
        Assert.True(At("--policy missing") is > 0 and var pull && pull < At("-before-deploy\" || back") && At("docker stop $ran") < At("up -d") && At("up -d") < At("docker rm $gone"), sent);
        Assert.DoesNotContain("--remove-orphans", sent);
        Assert.Contains("'{{index .Config.Labels \"com.docker.compose.service\"}}'", sent);
        Assert.DoesNotContain("\r", sent);
    }
}
