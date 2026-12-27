namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static void Personal(Options options)
    {
        void Test(string name, Action<string, Agent, Agent> body) => Case(name, () =>
        {
            using var scope = new Scope();
            var (root, a, b) = Independent(scope, "desk", "home");
            body(root, a, b);
        });
        Test("Single scan needs approval before QUIC", ApproveScan);
        Case("Additional independent phones and selective removal", AdditionalPhones);
        Case("Independent legacy pairing and last removal", LegacyPairing);
        Case("Reverse invitations between independent groups", ReverseInvitations);
        Test("Cancel and reject do not install trust", CancelScan);
        Test("Replacement invalidates pending request", ReplaceOffer);
        Test("Contact survives short catalogs", ContactLifetime);
        Test("Independent restart and signed update", SignedUpdate);
        Test("Independent and center profiles survive switches", SeparateProfiles);
        Test("Stale reset and foreign files", ResetGuards);
        Test("CLI network switch and reset", CliSwitch);
        Test("Interrupted reset is idempotent", InterruptedReset);
        Case("Center identity and flow isolation", CenterSwitch);
        Case("Offline grant and revalidation", CenterOutage);
        Case("Invalid cache loses approval", CacheIntegrity);
        Case("Offline UDP authorization", OfflineUdp);
        Case("Account projection restricts membership and reviews", AccountProjection);
        Case("Account transfer during live stream", LiveTransfer);
        Case("Personal login and queued stop receipts", AccountReceipts);
        Test("Manual fallback for older offers", ManualFallback);
    }

    private static (JsonNode Offer, JsonNode Sent) RequestScan(Agent a, Agent b)
    {
        var offer = b.Call("pairExport", new { days = 7, autoReply = true });
        Check(b.Status()["pairExchange"].S("phase") == "listening");
        var sent = ScanRequest(a, offer);
        Until(() => a.Status()["pairExchange"].S("phase") == "waiting");
        var incoming = b.Status().At("pairExchange");
        Check(incoming.S("phase") == "incoming" && incoming.S("ticket") == offer.S("ticket"));
        Check(incoming.S("fingerprint") == sent.S("fingerprint"));
        foreach (var device in new[] { a, b })
        {
            var status = device.Status();
            Check(status.A("devices").Length == 0 && !status["personal"].B("pair") && !status.B("direct"));
            Check(!status.ToJsonString().Contains("awapair1."));
            Check(!Read(device.Profile).Contains(sent.S("fingerprint")));
            Check(!device.Call("diagnose").ToJsonString().Contains("pairExchange"));
        }
        return (offer, sent);
    }

    private static void ApproveScan(string root, Agent a, Agent b)
    {
        var (offer, sent) = RequestScan(a, b);
        b.Error("pairFinish", new { ticket = offer["ticket"], fingerprint = new string('0', 64) });
        a.Error("pairFinish", new { ticket = sent["ticket"], fingerprint = sent["fingerprint"] });
        ConfirmPair(b, offer, sent);
        Until(() => a.Status().B("direct") && b.Status().B("direct"));
        foreach (var device in new[] { a, b })
        {
            var status = device.Status();
            Check(!status.Has("pairExchange") && status.A("services").Length == 0);
            Check(status["personal"].L("pairUntil") == offer.L("until"));
        }
        b.Error("pairFinish", new { ticket = offer["ticket"], fingerprint = sent["fingerprint"] });
        Check(a.Discover(b).Length == 0 && Contact(b).B("quicOpen"));
        using var echo = new Echo();
        using var stream = Tcp(echo.Link(a, b, "direct", Address(Host, Port())).Dest, "one-scan");
        Check(a.Sessions[0].B("offline"));
    }

    private static void CancelScan(string root, Agent a, Agent b)
    {
        var (offer, sent) = RequestScan(a, b);
        b.Call("pairCancel", new { ticket = offer["ticket"], reject = true });
        Until(() => a.Status()["pairExchange"].S("phase") == "declined");
        Check(!b.Status()["personal"].B("inviting"));
        a.Error("pairFinish", new { ticket = sent["ticket"], fingerprint = sent["fingerprint"], manual = true });
        var (next, request) = RequestScan(a, b);
        b.Error("pairFinish", new { ticket = offer["ticket"], fingerprint = sent["fingerprint"] });
        a.Call("pairCancel", new { ticket = request["ticket"] });
        Until(() => b.Status()["pairExchange"].S("phase") == "listening");
        b.Call("pairCancel", new { ticket = next["ticket"] });
        foreach (var node in new[] { a, b })
            Check(!node.Status().Has("pairExchange") && node.Status().A("devices").Length == 0);
    }

    private static void ManualFallback(string root, Agent a, Agent b)
    {
        var offer = b.Call("pairExport", new { days = 1 });
        Check(!offer.Has("ticket"));
        var sent = ScanRequest(a, offer);
        Until(() => a.Status()["pairExchange"].S("phase") == "unreachable", 34);
        Check(a.Status().A("devices").Length == 0);
        var reply = a.Call("pairFinish", new { ticket = sent["ticket"], fingerprint = sent["fingerprint"], manual = true });
        Check(reply.S("fingerprint") == sent.S("fingerprint"));
        b.Call("pairImport", new { document = reply["document"], fingerprint = reply["fingerprint"] });
        Until(() => a.Status().B("direct") && b.Status().B("direct"));
        Check(a.Discover(b).Length == 0);
    }

    private static void ReplaceOffer(string root, Agent a, Agent b)
    {
        var (first, sent) = RequestScan(a, b);
        var fresh = b.Call("pairExport", new { days = 1, autoReply = true });
        Until(() => a.Status()["pairExchange"].S("phase") == "declined");
        foreach (var ticket in new[] { first["ticket"], fresh["ticket"] })
            b.Error("pairFinish", new { ticket, fingerprint = sent["fingerprint"] });
        b.Error("pairCancel", new { ticket = first["ticket"] });
        Check(b.Status()["pairExchange"].S("phase") == "listening");
        Check(a.Status().A("devices").Length == 0 && b.Status().A("devices").Length == 0);
        sent = ScanRequest(a, fresh);
        Until(() => a.Status()["pairExchange"].S("phase") == "waiting");
        ConfirmPair(b, fresh, sent);
        Until(() => a.Status().B("direct") && b.Status().B("direct"));
        Check(a.Status()["personal"].L("pairUntil") == fresh.L("until"));
    }

    private static void ContactLifetime(string root, Agent a, Agent b)
    {
        PairFiles(root, a, b);
        Check(a.Status().A("devices")[0]["contact"] == null && a.Discover(b).Length == 0);
        Until(() => a.Sessions.Length == 0 && b.Sessions.Length == 0);
        foreach (var node in new[] { a, b })
        {
            var snapshot = node.Status();
            Check(!snapshot.A("devices")[0].B("online"));
            var totals = snapshot.At("totals");
            Check(totals.L("direct") == 0 && totals.L("relay") == 0, "Catalog requests must not inflate application flow counters");
            var contact = Contact(node);
            Check(contact.B("quicOpen") && contact.S("path") == "direct" && contact.S("carrier") == "quic" && contact.L("at") > 0);
            Check(!Read(node.Profile).Contains("quicOpen") && !node.Call("diagnose").ToJsonString().Contains("quicOpen"));
        }
        b.Stop();
        Until(() => !Contact(a).B("quicOpen"));
        Check(Contact(a).L("at") > 0);
        b.Start();
        Check(b.Status().A("devices")[0]["contact"] == null);
    }

    private static void SignedUpdate(string root, Agent a, Agent b)
    {
        PairFiles(root, a, b);
        using var echo = new Echo();
        var (service, _, dest) = echo.Link(a, b, "direct", Address(Host, Port()));
        using (Tcp(dest, "paired")) Check(a.Sessions[0].B("offline"));
        long initial = a.Status()["personal"].L("pairUntil");
        b.Restart();
        var update = b.Call("pairExport", new { peer = a.Id });
        string fingerprint = update.S("fingerprint"), document = update.S("document");
        a.Error("pairImport", new { document = document + "1", fingerprint });
        a.Call("pairImport", new { document, fingerprint });
        Check(a.Status()["personal"].L("pairUntil") == initial);
        a.Restart();
        using (var stream = Tcp(dest, "rejoined"))
        {
            b.Call("disable", new { id = service.Id() });
            Check(stream.Closed());
        }
        Check(Rejected(dest) && echo.Hits == 2);
    }

    private static void SeparateProfiles(string root, Agent a, Agent b)
    {
        PairFiles(root, a, b);
        Check(a.Status().S("networkKind") == "independent");
        var alt = ChangeNetwork(a, "center");
        Check(!alt["personal"].B("pair") && alt.A("devices").Length == 0);
        Check(a.Error("pairExport", new { days = 1 }) == "wrong_network");
        var changed = ChangeNetwork(a, "independent");
        Check(changed.Id() == a.Id && changed["personal"].B("pair"));
        string sentinel = a.FileAt("private-note.txt");
        File.WriteAllText(sentinel, "keep");
        var fresh = ChangeNetwork(a, null);
        Check(fresh.Id() != a.Id && fresh.Id() != alt.Id() && !fresh.B("networkSeparated"));
        Check(fresh.A("devices").Length == 0 && !fresh["personal"].B("pair") && fresh["center"] == null);
        Check(Directory.GetFileSystemEntries(a.Home, "alternate-*").Length == 0);
        foreach (string name in new[] { "networks-v1", "reset-v1.pending", "offline-v1.cache", "quic-ports.json" })
            Check(!Path.Exists(a.FileAt(name)));
        Check(Read(sentinel) == "keep");
        a.Restart();
        Check(a.Status().Id() == fresh.Id());
    }

    private static void ResetGuards(string root, Agent a, Agent b)
    {
        var old = a.Status();
        a.Call("paths", new { personal = true });
        Check(a.Error("reset", new { fingerprint = a.Id, ifMatch = old["configTag"] }) == "config_changed");
        var ifMatch = a.Status()["configTag"];
        Check(a.Error("reset", new { fingerprint = b.Id, ifMatch }) == "config_changed");
        string victim = Combine(root, "other");
        File.WriteAllText(victim, "keep");
        File.CreateSymbolicLink(a.FileAt("alternate-profile.json"), victim);
        Check(a.Error("reset", new { fingerprint = a.Id, ifMatch }) == "unsafe_path");
        Check(a.Status().Id() == a.Id && Read(victim) == "keep" && !File.Exists(a.FileAt("reset-v1.pending")));
    }

    private static void CliSwitch(string root, Agent a, Agent b)
    {
        void Switch(Agent node, params string[] command)
        {
            var before = node.Status();
            var reply = node.Run([.. command, "--fingerprint", before.Id(), "--if-match", before.S("configTag")]);
            Check(!reply.B("pending") && node.Status().Id() == reply.Id());
            node.Id = reply.Id();
        }
        string center = a.Id;
        foreach (var node in new[] { a, b }) Switch(node, "switch-network", "--network", "independent");
        PairFiles(root, a, b);
        string direct = a.Id;
        Switch(a, "switch-network", "--network", "center");
        Check(a.Id == center && !a.Status()["personal"].B("pair"));
        Switch(a, "switch-network", "--network", "independent");
        Check(a.Id == direct && a.Status()["personal"].B("pair"));
        Switch(a, "reset");
        Check(a.Id != center && a.Id != direct && !a.Status().B("networkSeparated"));
    }

    private static void InterruptedReset(string root, Agent a, Agent b)
    {
        var other = ChangeNetwork(a, "independent");
        a.Stop();
        string marker = a.FileAt("reset-v1.pending");
        void RestoreMarker()
        {
            File.WriteAllText(marker, JsonSerializer.Serialize(new { erase_local_device = other.Id(), primary = a.Id, alternate = other.Id() }));
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(marker, (UnixFileMode)0x180);
        }
        RestoreMarker();
        File.Delete(a.Profile);
        a.Start();
        string fresh = a.Status().Id();
        Check(fresh != a.Id && fresh != other.Id() && !File.Exists(marker));
        a.Stop();
        RestoreMarker();
        a.Start();
        Check(a.Status().Id() == fresh && !File.Exists(marker));
    }
}
