using System.Text;
using Pdc.Core.Terminal;

namespace Pdc.Core.Tests;

public class LogoutWatchTests
{
    private DateTime _t = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    private LogoutWatch New() => new(() => _t);
    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void Logout_then_quiet_nudges_then_gives_up()
    {
        var w = New();
        w.Saw(B("exit\r\n\u001b[?2004l\r"));
        w.Saw(B("logout\r\n"));
        Assert.Equal(LogoutWatch.Step.None, w.Check());
        _t += TimeSpan.FromMilliseconds(450);
        Assert.Equal(LogoutWatch.Step.Nudge, w.Check());
        Assert.Equal(LogoutWatch.Step.None, w.Check()); // only one nudge
        _t += TimeSpan.FromSeconds(2.1);
        Assert.Equal(LogoutWatch.Step.GiveUp, w.Check());
    }

    [Fact]
    public void Marker_split_across_chunks_is_found()
    {
        var w = New();
        w.Saw(B("lo")); w.Saw(B("go")); w.Saw(B("ut\r")); w.Saw(B("\n"));
        _t += TimeSpan.FromSeconds(1);
        Assert.Equal(LogoutWatch.Step.Nudge, w.Check());
    }

    [Fact]
    public void Prompt_after_logout_means_session_is_still_alive()
    {
        var w = New();
        w.Saw(B("logout\r\n"));            // e.g. leaving su -
        w.Saw(B("root@pve:~# "));
        _t += TimeSpan.FromSeconds(5);
        Assert.Equal(LogoutWatch.Step.None, w.Check());
    }

    [Fact]
    public void Ordinary_output_never_triggers()
    {
        var w = New();
        w.Saw(B("echo logout\r\nlogout is a word\r\n"));
        _t += TimeSpan.FromSeconds(10);
        Assert.Equal(LogoutWatch.Step.None, w.Check());
    }
}
