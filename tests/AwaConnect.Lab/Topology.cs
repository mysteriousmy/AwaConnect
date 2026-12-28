namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Shape(int pid, double delay, double loss)
    {
        if (delay > 0 || loss > 0)
            InNet(pid, ["tc", "qdisc", "replace", "dev", "lan", "root", "netem", "delay", $"{delay}ms", "loss", $"{loss}%"]);
    }

    private static void Forward(int pid) => InNet(pid, ["sh", "-ec", "echo 1 > /proc/sys/net/ipv4/ip_forward"]);

    private static bool PunchTcp(string mode) => mode is "stacked-tcp" or "stacked-random-tcp" or "stacked-no-udp";

    private static bool NativeV6(string mode) => mode is "stacked-v6" or "stacked-v6-filtered" or "stacked-rewrite-v6" or "stacked-dependent-v6";

    // The broker has only an IPv4 address. Route a native /64 to the end
    // hosts through the two actual gateways, without a second host NIC.
    private static void RouteV6(int host, int home, int carrier, int n, bool blocked)
    {
        void Address6(int pid, string dev, string prefix, int index) =>
            Ip(pid, "-6", "addr", "add", $"{prefix}{index}/64", "dev", dev, "nodad");
        string outer = $"2001:db8:{n}:1::", middle = $"2001:db8:{n}:2::", local = $"2001:db8:{n}:3::";
        foreach (int pid in new[] { 0, carrier, home })
            InNet(pid, ["sh", "-ec", "echo 1 > /proc/sys/net/ipv6/conf/all/forwarding"]);
        Address6(0, "wan" + n, outer, 1);
        Address6(carrier, "outer", outer, 2);
        Address6(carrier, "inner", middle, 1);
        Address6(home, "outer", middle, 2);
        Address6(home, "inner", local, 1);
        Address6(host, "lan", local, 2);
        Ip(0, "-6", "route", "add", local + "/64", "via", outer + "2");
        Ip(carrier, "-6", "route", "add", local + "/64", "via", middle + "2");
        Ip(carrier, "-6", "route", "add", "default", "via", outer + "1");
        Ip(home, "-6", "route", "add", "default", "via", middle + "1");
        Ip(host, "-6", "route", "add", "default", "via", local + "1");
        // Forwarded packets need working link-local neighbour discovery
        // on each hop. Do not count IPv6 DAD as an application timeout.
        foreach (int pid in new[] { 0, carrier, home, host })
            Until(() => InNet(pid, ["ip", "-6", "addr", "show", "tentative"]).Value == "", 5);
        Nft(home, $$"""
            table ip6 native {
                chain forward {
                    type filter hook forward priority filter; policy drop;
                    {{(blocked ? "" : "ct state established,related accept")}}
                    iifname "inner" oifname "outer" accept
                }
            }
            """);
    }

    private static void EnableNat(int gateway, int n, string mode, string wan, int port, bool reserved = false,
        int sharing = 0)
    {
        Forward(gateway);
        string policy = "iifname \"inner\" oifname \"outer\" accept";
        string rules = "oifname \"outer\" masquerade";
        if (mode is "rewrite" or "collision" or "restart" or "rewrite-v6")
            rules = $"oifname \"outer\" ip protocol udp snat to {wan}.2:{42000 + n}\n" + rules;
        if (mode is "dependent" or "dependent-v6")
            rules = $"oifname \"outer\" udp dport {port} snat to {wan}.2:{43000 + n}\n" +
                $"oifname \"outer\" ip protocol udp snat to {wan}.2:{44000 + n}\n" + rules;
        if (mode is "random" or "random-tcp" or "tcp" or "v6" or "v6-filtered")
        {
            // Disjoint pools make a lucky port match impossible. The private
            // host is never told the address chosen for a flow to its peer.
            rules = $"oifname \"outer\" ip daddr {CenterIp} ip protocol udp snat to {wan}.2:40000-45999 fully-random\n" +
                $"oifname \"outer\" ip protocol udp snat to {wan}.2:46000-51999 fully-random\n" +
                (mode == "random-tcp" ? $"oifname \"outer\" ip protocol tcp snat to {wan}.2:52000-59999 fully-random\n" : "") + rules;
        }
        if (mode == "no-udp")
            policy = "iifname \"inner\" oifname \"outer\" ip protocol tcp accept";
        if (sharing != 0)
        {
            // Model a subscriber with a bounded allocation on one carrier
            // gateway. The peer and center share a pool, but conntrack
            // filters by the remote IP and port. Clients never see the pool.
            Check(privateNetwork && mode == "stacked" && sharing is 512 or 1024 or 2048 or 4096 or 16384);
            rules = $"oifname \"outer\" ip protocol udp snat to {wan}.2:40000-{39999 + sharing} fully-random\n" + rules;
        }
        if (mode is "blocked" or "disabled")
            policy = $"iifname \"inner\" oifname \"outer\" ip daddr {CenterIp} tcp dport {port} accept";
        // Model an operator-approved mapping on the receiving side. This
        // tests routing through a lease, not whether an ISP offers one.
        // Only the other lab peer can use this single test socket.
        string inbound = "";
        if (reserved)
        {
            Check(privateNetwork && n == 2 && mode == "random" && wan is "100.64.2" or "198.51.100");
            string inside = wan == "100.64.2" ? "10.2.0.2" : "100.64.2.2";
            inbound = $$"""
                chain pre {
                    type nat hook prerouting priority dstnat; policy accept;
                    iifname "outer" ip saddr 192.0.2.2 ip daddr {{wan}}.2 udp dport 41002 dnat to {{inside}}:41002
                }
                """;
            policy += $"\n iifname \"outer\" ip saddr 192.0.2.2 ip daddr {inside} udp dport 41002 ct status dnat accept";
            rules = $"oifname \"outer\" ip saddr {inside} udp sport 41002 snat to {wan}.2:41002\n" + rules;
        }
        Nft(gateway, $$"""
            table ip fixture {
                {{inbound}}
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
        Dictionary<int, Gateway>? gateways = null, bool randomHome = false, string? lease = null,
        int sharing = 0)
    {
        int host = Machine(scope);
        if (mode == "public-dependent") mode = n == 1 ? "public" : "dependent";
        if (mode == "one-dependent") mode = n == 1 ? "dual" : "dependent";
        string wan = n == 1 ? "192.0.2" : "198.51.100";
        if (mode is "public" or "public-v6" || mode == "single" && n == 1)
        {
            Wire(0, "wan" + n, host, "lan", wan + ".1", wan + ".2");
            Ip(host, "route", "add", "default", "via", wan + ".1");
            if (mode == "public-v6")
            {
                string prefix = $"2001:db8:{n}:1::";
                Ip(0, "-6", "addr", "add", prefix + "1/64", "dev", "wan" + n, "nodad");
                Ip(host, "-6", "addr", "add", prefix + "2/64", "dev", "lan", "nodad");
                Ip(host, "-6", "route", "add", "default", "via", prefix + "1");
            }
        }
        else
        {
            int gateway = Machine(scope);
            if (gateways != null) gateways[n] = new(gateway, wan, port);
            Wire(0, "wan" + n, gateway, "outer", wan + ".1", wan + ".2");
            Ip(gateway, "route", "add", "default", "via", wan + ".1");
            EnableNat(gateway, n, mode.Replace("stacked-", ""), wan, port, lease is "carrier" or "both", sharing);
            int outer = gateway;
            if (mode == "stacked" || mode.StartsWith("stacked-", StringComparison.Ordinal))
            {
                int home = Machine(scope);
                string carrier = "100.64." + n;
                Wire(gateway, "inner", home, "outer", carrier + ".1", carrier + ".2");
                Ip(home, "route", "add", "default", "via", carrier + ".1");
                EnableNat(home, n, randomHome ? "random" : "dual", carrier, port, lease is "home" or "both");
                gateway = home;
            }
            int subnet = mode == "overlap" ? 1 : n;
            Wire(gateway, "inner", host, "lan", $"10.{subnet}.0.1", $"10.{subnet}.0.2");
            Ip(host, "route", "add", "default", "via", $"10.{subnet}.0.1");
            if (NativeV6(mode)) RouteV6(host, gateway, outer, n, mode == "stacked-v6-filtered");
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
