using System.Text;
using Pdc.Core.Docker;

namespace Pdc.Core.Tests;

public class DockerTests
{
    private const string Boot =
        "[   10.1] cloud-init[512]: ci-info: +++++Net device info+++++\r\n" +
        "[   10.2] cloud-init[512]: ci-info: | Device |  Up  |   Address    |      Mask     | Scope  |     Hw-Address    |\r\n" +
        "[   10.3] cloud-init[512]: ci-info: | ens18  | True | 192.168.1.45 | 255.255.255.0 | global | bc:24:11:00:00:01 |\r\n" +
        "[   10.4] cloud-init[512]: ci-info: | ens18  | True | fe80::1/64   |       .       |  link  | bc:24:11:00:00:01 |\r\n" +
        "[   10.5] cloud-init[512]: ci-info: |   lo   | True |  127.0.0.1   |   255.0.0.0   |  host  |         .         |\r\n" +
        "\u001b[0;32m  OK  \u001b[0m Started something.\r\n" +
        "-----BEGIN SSH HOST KEY KEYS-----\r\n" +
        "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIExample root@docker\r\n";

    [Fact]
    public void Boot_output_gives_the_address_and_host_key()
    {
        var b = new CloudBootOutput();
        foreach (var x in Encoding.UTF8.GetBytes(Boot)) b.Saw([x]); // one byte at a time: nothing may be read half-finished
        Assert.Equal("192.168.1.45", b.Ipv4);
        Assert.Equal(["ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIExample"], b.HostKeys);
        Assert.Equal("192.168.1.45 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIExample\n", b.KnownHosts("192.168.1.45"));
    }

    [Fact]
    public void Half_a_host_key_or_an_interface_that_is_down_is_ignored()
    {
        var b = new CloudBootOutput();
        b.Saw("ci-info: | ens18 | False | 192.168.1.45 | . | . | . |\r\nssh-ed25519 AAAAC3Nza"u8);
        Assert.Null(b.Ipv4);
        Assert.Empty(b.HostKeys);
    }

    [Fact]
    public async Task Log_frames_are_split_into_output_and_errors()
    {
        byte[] data = [1, 0, 0, 0, 0, 0, 0, 3, .. "hi\n"u8, 2, 0, 0, 0, 0, 0, 0, 4, .. "bad\n"u8];
        var got = new List<(bool, string)>();
        await foreach (var f in DockerLogFrames.ReadAsync(new MemoryStream(data), TestContext.Current.CancellationToken)) got.Add(f);
        Assert.Equal([(false, "hi\n"), (true, "bad\n")], got);
    }
}
