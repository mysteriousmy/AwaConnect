namespace AwaConnect.Lab;

// Reuse the same isolated NAT topology for the standalone NativeAOT QUIC experiment.
internal static partial class Lab
{
    private static void QuicProbe(Options options)
    {
        string mode = options.Next();
        options.End();
        int first = mode switch
        {
            "preserve" => 41001,
            "rewrite" => 42001,
            "dependent" => 43001,
            _ => throw new LabError("Expected preserve, rewrite or dependent")
        };
        Isolated();
        using var scope = new Scope();
        const int port = 3478;
        int a = Network(scope, 1, mode, port), b = Network(scope, 2, mode, port);
        using var server = Datagram(CenterIp, port);
        Process Start(int pid, int index)
        {
            var child = scope.Own(Process.Start(StartInfo(["nsenter", "-n", "-t", pid.ToString(), "./QuicProbe", index.ToString()]))!);
            scope.Defer(() => Terminate(child));
            return child;
        }
        Process[] peers = [Start(a, 1), Start(b, 2)];
        var addresses = Reflect(server, null, true).Select(endpoint => endpoint.ToString()).Order().ToArray();
        string[] expected = [$"192.0.2.2:{first}", $"198.51.100.2:{first + 1}"];
        Check(addresses.SequenceEqual(expected));
        for (int i = 0; i < 2; i++)
        {
            var line = peers[i].StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult();
            Check(line == expected[i], "Peer observed the wrong external address");
        }
        for (int i = 0; i < 2; i++)
        {
            peers[i].StandardInput.WriteLine(expected[1 - i]);
            peers[i].StandardInput.Flush();
        }
        bool dependent = mode == "dependent";
        foreach (var peer in peers)
        {
            Check(peer.WaitForExit(20000), "Probe timeout");
            string output = peer.StandardOutput.ReadToEnd();
            Check(peer.ExitCode == (dependent ? 10 : 0) && output.Contains(dependent ? "NO_DIRECT_PATH" : "NAT_OK listener="));
        }
        Print(new { mode, addresses, results = peers.Select(p => p.ExitCode).ToArray() });
    }
}
