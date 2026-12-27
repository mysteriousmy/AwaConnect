namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Shape(int pid, double delay, double loss)
    {
        if (delay > 0 || loss > 0)
            InNet(pid, ["tc", "qdisc", "replace", "dev", "lan", "root", "netem", "delay", $"{delay}ms", "loss", $"{loss}%"]);
    }

    private static void Forward(int pid) => InNet(pid, ["sh", "-ec", "echo 1 > /proc/sys/net/ipv4/ip_forward"]);

    private static void EnableNat(int gateway, int n, string mode, string wan, int port)
    {
        Forward(gateway);
        string policy = "iifname \"inner\" oifname \"outer\" accept";
        string rules = "oifname \"outer\" masquerade";
        if (mode is "rewrite" or "collision" or "restart")
            rules = $"oifname \"outer\" ip protocol udp snat to {wan}.2:{42000 + n}\n" + rules;
        if (mode == "dependent")
            rules = $"oifname \"outer\" udp dport {port} snat to {wan}.2:{43000 + n}\n" +
                $"oifname \"outer\" ip protocol udp snat to {wan}.2:{44000 + n}\n" + rules;
        if (mode is "blocked" or "disabled")
            policy = $"iifname \"inner\" oifname \"outer\" ip daddr {CenterIp} tcp dport {port} accept";
        Nft(gateway, $$"""
            table ip fixture {
                chain input { type filter hook input priority filter; policy drop; }
                chain forward {
                    type filter hook forward priority filter; policy drop;
                    ct state established,related accept
                    {{policy}}
                }
                chain post {
                    type nat hook postrouting priority srcnat; policy accept;
                    {{rules}}
                }
            }
            """);
    }

    private static void Wire(int owner, string name, int peer, string device, string localIp, string peerIp)
    {
        Ip(owner, "link", "add", name, "type", "veth", "peer", "name", device, "netns", peer.ToString());
        Bind(owner, name, localIp);
        Bind(peer, device, peerIp);
    }

    private sealed record Gateway(int Pid, string Wan, int Port);

    private static int Network(Scope scope, int n, string mode, int port, double delay = 0, double loss = 0,
        Dictionary<int, Gateway>? gateways = null)
    {
        int host = Machine(scope);
        string wan = n == 1 ? "192.0.2" : "198.51.100";
        if (mode == "public" || mode == "single" && n == 1)
        {
            Wire(0, "wan" + n, host, "lan", wan + ".1", wan + ".2");
            Ip(host, "route", "add", "default", "via", wan + ".1");
        }
        else
        {
            int gateway = Machine(scope);
            if (gateways != null) gateways[n] = new(gateway, wan, port);
            Wire(0, "wan" + n, gateway, "outer", wan + ".1", wan + ".2");
            Ip(gateway, "route", "add", "default", "via", wan + ".1");
            EnableNat(gateway, n, mode.Replace("stacked-", ""), wan, port);
            if (mode is "stacked" or "stacked-dependent")
            {
                int home = Machine(scope);
                string carrier = "100.64." + n;
                Wire(gateway, "inner", home, "outer", carrier + ".1", carrier + ".2");
                Ip(home, "route", "add", "default", "via", carrier + ".1");
                EnableNat(home, n, "dual", carrier, port);
                gateway = home;
            }
            int subnet = mode == "overlap" ? 1 : n;
            Wire(gateway, "inner", host, "lan", $"10.{subnet}.0.1", $"10.{subnet}.0.2");
            Ip(host, "route", "add", "default", "via", $"10.{subnet}.0.1");
        }
        Shape(host, delay, loss);
        return host;
    }

    private static void CutUdp(int pid, bool cut)
    {
        if (cut)
            Nft(pid, """
                table ip outage {
                    chain output {
                        type filter hook output priority filter; policy accept;
                        oifname "lan" ip protocol udp drop
                    }
                }
                """);
        else InNet(pid, ["nft", "delete", "table", "ip", "outage"]);
    }
}
