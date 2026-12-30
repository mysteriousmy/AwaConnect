using System.Text.Json;
using AwaConnect.UI;
using Xunit;

namespace AwaConnect.Tests;

public class SubnetAddressTests
{
    [Theory]
    [InlineData("192.168.1.0/24", "10.230.1.0/24", "192.168.1.20", "10.230.1.20")]
    [InlineData("172.16.0.0/16", "10.230.0.0/16", "172.16.128.255", "10.230.128.255")]
    [InlineData("192.168.2.0/23", "10.240.6.0/23", "192.168.3.0", "10.240.7.0")]
    [InlineData("192.168.1.128/26", "10.240.1.64/26", "192.168.1.140", "10.240.1.76")]
    [InlineData("192.168.1.20/31", "10.230.1.42/31", "192.168.1.21", "10.230.1.43")]
    [InlineData("192.168.1.20/32", "10.230.1.8/32", "192.168.1.20", "10.230.1.8")]
    public void KeepsHostOffset(string subnet, string alias, string target, string expected)
    {
        Assert.Equal(expected, SubnetAddress.LocalIp(subnet, alias, target));
        Assert.Equal(target, SubnetAddress.LocalIp(alias, subnet, expected));
        Assert.NotNull(SubnetAddress.LocalIp(subnet, alias, SubnetAddress.Example(subnet)));
    }

    [Theory]
    [InlineData("192.168.1.0")]
    [InlineData("192.168.1.255")]
    [InlineData("192.168.2.20")]
    [InlineData("192.168.1.020")]
    [InlineData("::ffff:192.168.1.20")]
    [InlineData("192.168.1.20:80")]
    public void DoesNotSuggestAnUnroutableHost(string input) =>
        Assert.Null(SubnetAddress.LocalIp("192.168.1.0/24", "10.230.1.0/24", input));

    private static AdapterRequest Request(string alias)
    {
        var net = new NetworkSpec("10.90.2.1","10.90.3.2","192.168.1.0/24",true);
        var plan = new NetworkPlan(new('1',32),new('a',64),new('b',64),1,false,net,alias);
        string[] args = ["adapter","--socket","/tmp/net.sock","--pid","1","--id",plan.Id,
            "--device",plan.Device,"--peer",plan.Peer,"--revision","1","--host",net.Host,
            "--subnet",net.Subnet!,"--alias",alias,"--client",net.Client];
        return new(plan,args,1420,net.Client,net.Host,false);
    }

    [Theory]
    [InlineData("192.168.1.0/24")]
    [InlineData("10.90.2.0/24")]
    [InlineData("10.90.3.0/24")]
    [InlineData("10.240.1.20/24")]
    [InlineData("10.240.1.0/25")]
    [InlineData("8.8.8.0/24")]
    [InlineData("0.0.0.0/0")]
    [InlineData("fd00::/24")]
    public void InvalidAliasCannotBeApprovedEvenWithMatchingArguments(string alias) =>
        Assert.False(Request(alias).Valid());

    [Fact]
    public void WindowsLoaderWarningKeepsTheRoutePlanReadableAndIsOptional()
    {
        var request = Request("10.230.1.0/24") with { RequiresWindowsUpdate = true };
        var info = AgentJson.Default.AdapterRequest;
        var json = JsonSerializer.SerializeToNode(request, info)!.AsObject();
        Assert.True(json["requiresWindowsUpdate"]!.GetValue<bool>());
        var flagged = json.Deserialize(info)!;
        Assert.True(flagged.Valid());
        Assert.True(flagged.RequiresWindowsUpdate);
        Assert.Equal(request.Args, flagged.Args);
        Assert.True(json.Remove("requiresWindowsUpdate"));
        var legacy = json.Deserialize(info)!;
        Assert.False(legacy.RequiresWindowsUpdate);
        Assert.True(legacy.Valid());
    }

    [Fact]
    public void ApprovalCoversEveryLocalRoute()
    {
        var first = Request("10.230.1.0/24");
        Assert.True(first.Valid());
        Assert.False((first with { Plan=first.Plan with {Alias="10.240.1.0/24"} }).Valid());
        AdapterRequest Group(string alias)
        {
            var next = first.Plan with {Id=new('2',32), Peer=new('c',64), Alias=alias,
                Network=first.Plan.Network with {Host="10.90.4.1"}};
            var spec = $"{next.Id}:{next.Peer}:1:C:10.90.4.1:10.90.3.2:192.168.1.0/24@{alias}";
            return first with { Links=[next], Args=[..first.Args,"--link",spec] };
        }
        Assert.True(Group("10.231.1.0/24").Valid());
        Assert.False(Group("10.230.1.0/24").Valid());
        Assert.False(Group("10.90.2.0/24").Valid());
    }
}
