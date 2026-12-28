namespace AwaConnect.Lab;

internal static partial class Lab
{
    // Consume one --app result per line. The caller specifies the denominator
    // before running the batch so a crashed process cannot shrink the sample.
    private static void TraversalStats(Options options)
    {
        int expected = options.Int("--expected", 0);
        options.End();
        Check(expected is > 0 and <= 100000, "Specify --expected with the number of trials");
        int quic = 0, tcp = 0, mixed = 0, relay = 0, failed = 0;
        int captured = 0, reciprocal = 0, wildcard = 0, first = 0;
        int peakEdges = 0, peakTargets = 0, peakChecks = 0;
        long checks = 0;
        int[] successByRetry = new int[5];
        (int, int, int, bool, bool, bool, bool, bool, bool)? handoff = null;
        (bool, bool, bool, bool, bool, bool)? alternate = null;
        List<double> all = [], direct = [];
        (string, string, bool, bool, int?, int?, int?, int?, bool, string?, bool, bool)? group = null;
        while (Console.ReadLine() is { } line)
        {
            Check(all.Count < expected, "More trials than expected");
            var row = Parse(line);
            Check(row["observations"]?["shape"] == null,
                "A capture with delivery suppressed is not an application trial. Use mapping_replay.");
            string provider = row.Opt("provider") ?? "center";
            string path = row.S("path");
            bool qr = row.On("qr");
            Check(row.On("app") || (qr && path == "failed"), "Expected an application trial");
            var settings = (provider, row.S("scenario"), row.On("both"), qr,
                qr ? null : row[provider == "center" ? "limit" : "retries"]?.GetValue<int>(),
                row["sharing"]?.GetValue<int>(), row["loss"]?.GetValue<int>(),
                row["extraDelay"]?.GetValue<int>(), row.On("tcpPunch"), row.Opt("transport"),
                row.On("singleObserver"), row.On("randomHome"));
            group ??= settings;
            Check(settings == group, "Use separate batches for each scenario, network, transport and retry policy");
            var observer = (row.On("sharedObserver"), row.On("blockSecondary"), row.On("switchObserver"),
                row.On("oldObserver"), row.On("oldPeer"), row.On("oldServer"));
            alternate ??= observer;
            Check(alternate == observer, "Do not mix alternate observer setups");
            int streamSeconds = row["streamSeconds"]?.GetValue<int>() ?? 0;
            var interaction = (row["transferMs"]?.GetValue<int>() ?? 0, row["openDelay"]?.GetValue<int>() ?? 0,
                streamSeconds, row.On("updates"), row.On("existingShare"), row.On("together"), row.On("reopen"), row.On("reuse"), row.On("customPeer"));
            handoff ??= interaction;
            Check(handoff == interaction, "Address exchange, user delay and stream trials must be grouped separately");
            bool helper = provider == "helper";
            var expectedCounts = path == "failed" ? (0, 0) : (1, helper ? 2 : 1);
            Check((row.I("tcpOpens"), row.I("udpDatagrams")) == expectedCounts,
                "Unexpected delivery count");
            long elapsed = row.L("elapsedMs");
            Check(elapsed >= 0);
            all.Add(elapsed);
            switch (path)
            {
                case "direct":
                    Check(!helper || row.On("afterStop"), "Peer did not survive helper exit");
                    Check(!row.On("reopen") || row.On("reopened"), "Reopening the catalog failed");
                    Check(!row.On("reuse") || row.On("reused"), "Could not reuse the authenticated path");
                    if (streamSeconds > 0)
                    {
                        var media = row.At("media");
                        Check(row.S("carrier") == "quic" && media.On("blockedNewFlows") && media.I("seconds") == streamSeconds);
                        var metrics = media.At("metrics");
                        Check(metrics.I("frames") == 120 * streamSeconds && metrics.I("received") > 0 &&
                            metrics.I("audio") > 0 && metrics.I("control") > 0, "Missing media or control packets");
                    }
                    switch (row.S("carrier"))
                    {
                        case "quic": quic++; break;
                        case "tcp": tcp++; break;
                        case "mixed": mixed++; break;
                        default: throw new LabError("Unknown direct transport");
                    }
                    if (BeforeSecondPool(row)) first++;
                    // Files have no broker retries. Their synthetic retryIndex
                    // must not count as a successful first coordination.
                    if (provider is "center" or "helper" && row.Opt("carrier") == "quic" &&
                        row["outbound"]?["retryIndex"]?.GetValue<int>() is int index)
                    {
                        Check(index >= 0 && index < successByRetry.Length);
                        successByRetry[index]++;
                    }
                    direct.Add(elapsed);
                    break;
                case "relay":
                    Check(provider == "center");
                    relay++;
                    break;
                case "failed": failed++; break;
                default: throw new LabError("Unknown application path");
            }
            if (row["observations"] is { } frozen)
            {
                captured++;
                Check(frozen.I("reciprocal") >= 0 && frozen.I("reciprocal") <=
                    Math.Min(frozen.I("aEdges"), frozen.I("bEdges")));
                if (frozen.I("reciprocal") > 0) reciprocal++;
                if (frozen.B("oneSidedUpperBound")) wildcard++;
                peakEdges = Math.Max(peakEdges, Math.Max(frozen.I("aEdges"), frozen.I("bEdges")));
                peakTargets = Math.Max(peakTargets, Math.Max(frozen.I("aTargets"), frozen.I("bTargets")));
                peakChecks = Math.Max(peakChecks, Math.Max(frozen.I("aSent"), frozen.I("bSent")));
                checks += (long)frozen.I("aSent") + frozen.I("bSent");
            }
        }
        Check(all.Count == expected, $"Received {all.Count} of {expected} trials");
        // Wilson interval for this batch only. It does not estimate field coverage.
        const double z = 1.9599639845;
        double n = all.Count, p = direct.Count / n;
        double mid = p + z * z / (2 * n);
        double half = z * Math.Sqrt((p * (1 - p) + z * z / (4 * n)) / n);
        double Percent(double term) => Math.Round(Math.Clamp(100 * term / (1 + z * z / n), 0, 100),
            1, MidpointRounding.AwayFromZero);
        Console.WriteLine(Fields(new
        {
            trials = all.Count, quic, tcp, mixed, relay, failed, direct = direct.Count,
            percent = Math.Round(100 * p, 1, MidpointRounding.AwayFromZero),
            wilson95 = new[] { Percent(mid - half), Percent(mid + half) },
            directMedianMs = Percentile(direct, 50), directP95Ms = Percentile(direct, 95),
            allMedianMs = Percentile(all, 50), allP95Ms = Percentile(all, 95),
            first, captured, reciprocal, wildcard,
            quicByRetry = successByRetry.Sum() > 0 ? successByRetry : null,
            perEndpoint = captured == 0 ? null : new
            {
                peakEdges, peakTargets, peakChecks,
                meanChecks = Math.Round(checks / (2.0 * captured), 1)
            }
        }).ToJsonString());

        // The reverse side may win the handshake. The trace for a retried
        // request describes only its latest attempt, never the first one.
        static bool BeforeSecondPool(JsonNode row)
        {
            var a = row["outbound"];
            var b = row["inbound"];
            return row.Opt("carrier") == "quic" && a?["retryIndex"]?.GetValue<int>() == 0 &&
                (a.Opt("hit") == "round1" || b.Opt("hit") == "round1" ||
                    (a["rounds"] is JsonArray { Count: 2 } && b?["rounds"] is JsonArray { Count: <= 2 }));
        }
    }
}
