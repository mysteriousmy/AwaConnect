namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Attempts(Options options)
    {
        Case("Passive timings and private exports", Passive);
        Case("The most recent flow owns the measurements", LatestFlow);
        Case("Unauthorized and refused are distinct", FailureReasons);
        Case("An empty UDP datagram counts as a reply", DatagramReply);
    }

    private static void Passive()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        foreach (string path in DirectRelay)
        {
            long before = echo.Hits;
            var (service, access, dest) = echo.Link(a, b, path);
            string route = access.Id();
            Check(Latest(a, route) == null && before == echo.Hits);
            const string payload = "LOCAL_ONLY_EXAMPLE_RESPONSE";
            JsonNode current;
            using (Tcp(dest, payload))
            {
                current = Latest(a, route)!;
                Check(current.S("path") == path && !current.B("finished") && current["error"] == null);
                long[] times = [.. new[] { "grantUs", "channelUs", "targetUs", "replyUs" }.Select(k => current.L(k))];
                Check(times.SequenceEqual(times.Order()) && times[0] >= 0);
                Check(echo.Hits == before + 1 && b.Status().A("attempts").Length == 0);
                string plain = current.ToJsonString(), exported = a.Call("diagnose").ToJsonString();
                foreach (var value in new[] { a.Id, b.Id, service.Id(), echo.Address, payload, Host })
                    Check(!plain.Contains(value) && !exported.Contains(value));
                Check(!exported.Contains(route) && !exported.Contains("attempts") && !Read(a.Profile).Contains("replyUs"));
            }
            Until(() => Latest(a, route).B("finished"));
            current["finished"] = true;
            Check(JsonNode.DeepEquals(current, Latest(a, route)));
            a.Call("disable", new { id = route });
            Check(Latest(a, route) == null);
        }
    }

    private static void LatestFlow()
    {
        using var c = new Cluster();
        using var echo = new Echo();
        var (a, b) = c.Pair();
        var (_, access, dest) = echo.Link(a, b, "direct");
        string route = access.Id();
        using var older = Connect(dest, 5);
        Until(() => echo.Hits == 1 && Latest(a, route)?["targetUs"] != null);
        using var newer = Connect(dest, 5);
        Until(() => echo.Hits == 2 && Latest(a, route)?["targetUs"] != null);
        var snapshot = Latest(a, route)!;
        Check(snapshot["replyUs"] == null);
        older.RoundTrip("old"u8);
        older.Close();
        Until(() => a.Sessions.Length == 1);
        Check(JsonNode.DeepEquals(snapshot, Latest(a, route)));
        newer.RoundTrip("new"u8);
        Check(Latest(a, route).L("replyUs") >= snapshot.L("targetUs"));
    }

    private static void FailureReasons()
    {
        using var c = new Cluster();
        using var unused = new Echo();
        var (a, b) = c.Pair();
        var (service, access, dest) = unused.Link(a, b);
        unused.Dispose();
        Check(Rejected(dest));
        var failed = Latest(a, access.Id())!;
        Check(failed.S("error") == "target_refused" && failed["channelUs"] != null &&
            failed["targetUs"] == null && failed["replyUs"] == null);
        b.Call("disable", new { id = service.Id() });
        Check(Rejected(dest));
        var denied = Latest(a, access.Id())!;
        Check(denied.S("error") == "forbidden" && denied.B("finished"));
        foreach (string name in new[] { "grantUs", "path", "channelUs", "targetUs", "replyUs" })
            Check(denied.Has(name) && denied[name] == null);
    }

    private static void DatagramReply()
    {
        using var c = new Cluster();
        using var target = Datagram();
        var (a, b) = c.Pair();
        foreach (string path in DirectRelay.Reverse())
        {
            var service = Share(b, a, target, path, "udp");
            var access = a.Attach(service, path, Address(Host, Port()));
            using var client = Udp(access.S("bound"));
            client.SendAll("request"u8);
            EndPoint remote = target.LocalEndPoint!;
            byte[] data = new byte[1024];
            int size = target.ReceiveFrom(data, ref remote);
            Check(data.AsSpan(0, size).SequenceEqual("request"u8));
            var snapshot = Latest(a, access.Id())!;
            Check(snapshot["targetUs"] != null && snapshot["replyUs"] == null);
            target.SendTo(Array.Empty<byte>(), remote);
            Check(client.ReadBytes(1024).Length == 0);
            Until(() => Latest(a, access.Id())?["replyUs"] != null);
            Check(Latest(a, access.Id()).L("replyUs") >= snapshot.L("targetUs"));
        }
    }
}
