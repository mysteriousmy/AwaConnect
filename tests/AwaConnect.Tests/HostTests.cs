using AwaConnect.Server;
using AwaConnect.UI;
using Xunit;

namespace AwaConnect.Tests;

public sealed class HostTests
{
    private static ListenerInfo Center(string address) => new(123, "1", address, 7443, 7443, 7444);

    [Fact]
    public void CenterProposesOnlyNonLoopbackDevicePorts()
    {
        foreach (string local in new[] { "127.0.0.1", "127.0.0.2", "::1", "::ffff:127.0.0.1" })
            Assert.Empty(ServerFirewall.Ports(Center(local)));
        Assert.Equal(["tcp4:7443", "udp4:7443", "udp4:7444"], ServerFirewall.Ports(Center("0.0.0.0")));
        Assert.Equal(["tcp6:7443:to:fd00__7"], ServerFirewall.Ports(Center("fd00::7") with { Stun = 0, Quic = 0 }));
        Assert.Equal(["tcp4:7443:to:192.168.0.2", "udp4:7444:to:192.168.0.2"],
            ServerFirewall.Ports(Center("::ffff:192.168.0.2") with { Stun = 0 }));
        Assert.Equal(["tcp4:1024", "udp4:65535"], ServerFirewall.Ports(Center("0.0.0.0") with { Device = 1024, Stun = 65535, Quic = 0 }));
    }

    [Fact]
    public void UnsafeOrConflictingListenerMetadataCannotBeApplied()
    {
        var ok = Center("0.0.0.0");
        foreach (var invalid in new[]{Center("host.invalid"),Center("fe80::1%7"),ok with{Device=0},ok with{Stun=1023},
            ok with{Device=65536},ok with{Quic=-1},ok with{Quic=65536},ok with{Quic=ok.Stun}})
            Assert.Throws<CommandError>(() => ServerFirewall.Ports(invalid));
    }

    [Fact]
    public void DualStackProposesEachEnabledListenerForItsActualAddressFamilies()
    {
        string[] expected = System.Net.Sockets.Socket.OSSupportsIPv4
            ? ["tcp4:65535", "tcp6:65535", "udp4:1024", "udp6:1024", "udp4:65535", "udp6:65535"]
            : ["tcp6:65535", "udp6:1024", "udp6:65535"];
        Assert.Equal(expected, ServerFirewall.Ports(Center("::") with { Device = 65535, Stun = 1024, Quic = 65535 }));
        Assert.Equal(["tcp6:1024:to:fd00__7", "udp6:1024:to:fd00__7"],
            ServerFirewall.Ports(Center("fd00::7") with { Device = 1024, Stun = 0, Quic = 1024 }));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(1023)]
    [InlineData(65536)]
    [InlineData(65537)]
    public void PrivilegedAndInvalidPortsAreRejectedForEveryListener(int port)
    {
        var ok = Center("::");
        Assert.Throws<CommandError>(() => ServerFirewall.Ports(ok with { Device = port }));
        Assert.Throws<CommandError>(() => ServerFirewall.Ports(ok with { Stun = port }));
        Assert.Throws<CommandError>(() => ServerFirewall.Ports(ok with { Quic = port }));
    }

    [Fact]
    public void DesktopRechecksRoutesOnlyWhenTheInboundPlanChanges()
    {
        var local = new Access("a", new(1, "instance", "peer", "mapping", 1, "App", "tcp"), "127.0.0.1:22", "127.0.0.1:22", true, "", null);
        var lan = local with { Source = "192.168.1.0/24", Bound = "192.168.1.5:22" };
        int empty = Dashboard.ListenerStamp(new());
        foreach (var access in new[] { local, lan with { Enabled = false }, lan with { Withdrawn = true }, lan with { Bound = null } })
            Assert.Equal(empty, Dashboard.ListenerStamp(new() { Accesses = [access], PingUs = 3200, Name = "Updated" }));
        foreach (var change in new Snapshot[]{new(){Id="another"},new(){DiscoveryPort=44937},new(){UdpPorts=[52000]},
            new(){Personal=new(){TcpPorts=[52100]}},new(){Personal=new(){Transport="tcp"}},
            new(){Accesses=[lan]},new(){PairExchange=new("id","listening",500)}})
            Assert.NotEqual(empty, Dashboard.ListenerStamp(change));
        int inviting = Dashboard.ListenerStamp(new() { PairExchange = new("id", "listening", 500) });
        Assert.Equal(inviting, Dashboard.ListenerStamp(new() { PairExchange = new("id", "incoming", 100) }));
        Assert.Equal(empty, Dashboard.ListenerStamp(new() { PairExchange = new("id", "completed", 0) }));
        int first = Dashboard.ListenerStamp(new() { Accesses = [lan] });
        foreach (var changed in new[]{lan with{Bound="192.168.1.5:23"},lan with{Source="192.168.0.0/16"},
            lan with{Share=lan.Share with{Protocol="udp"}}})
            Assert.NotEqual(first, Dashboard.ListenerStamp(new() { Accesses = [changed] }));
    }
}
