namespace AwaConnect.Lab;

internal static partial class Lab
{
    private static Agent Fresh(Scope scope, string root, string name, string[]? args = null, string? exe = null)
    {
        var agent = scope.Own(new Agent(Combine(root, name), exe ?? Rust, args ?? ["--advertise", Host]));
        agent.Init(name);
        agent.Start();
        return agent;
    }
    private static (string Root, Agent A, Agent B) Independent(Scope scope, string left = "Desk", string right = "Home")
    {
        string root = scope.Own(new Temp()).Folder;
        return (root, Fresh(scope, root, left), Fresh(scope, root, right));
    }
    private static void PairFiles(string root, Agent a, Agent b, int transferMs = 0)
    {
        string offer = Combine(root, "home.awapair"), reply = Combine(root, "desk.awapair");
        string fp = b.Run("pair-export", "--out", offer, "--days", "7").S("fingerprint");
        var info = a.Run("pair-inspect", "--file", offer);
        Check(info.Id() == b.Id && info.S("fingerprint") == fp);
        Check(a.Fails("pair-import", "--file", offer, "--fingerprint", new string('0', 64), "--out", reply) == "pair_mismatch");
        var response = a.Run("pair-import", "--file", offer, "--fingerprint", fp, "--out", reply);
        string proof = response.S("fingerprint");
        if (transferMs > 0) Pause(transferMs / 1000d);
        b.Run("pair-import", "--file", reply, "--fingerprint", proof);
        b.Fails("pair-import", "--file", reply, "--fingerprint", proof);
        Until(() => a.Status().B("direct") && b.Status().B("direct"));
        Check(b.Status().A("services").Length == 0);
        Check(b.Status()["personal"].L("pairUntil") == info.L("until"));
    }
    private static JsonNode ScanRequest(Agent a, JsonNode offer) =>
        a.Call("pairSend", new { document = offer["document"], fingerprint = offer["fingerprint"] });
    private static void ConfirmPair(Agent b, JsonNode offer, JsonNode sent) =>
        b.Call("pairFinish", new { ticket = offer["ticket"], fingerprint = sent["fingerprint"] });
    private static JsonNode Contact(Agent node) => node.Status().A("devices")[0]["contact"] ?? new JsonObject();
}
