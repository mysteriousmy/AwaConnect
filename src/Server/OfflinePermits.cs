using System.Security.Cryptography;
using System.Text;

namespace AwaConnect.Server;

internal sealed partial class Broker
{
    // This key signs only short-lived, service-scoped offline statements. It is
    // authenticated by the existing mTLS control socket and is never a CA key.
    private readonly ECDsa offlineSigner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string permitInstance = registry.Fingerprint;
    private string? offlinePublicKey;
    private string OfflinePublicKey => offlinePublicKey ??=
        Convert.ToBase64String(offlineSigner.ExportSubjectPublicKeyInfo());

    private void IssuePermit(Control owner, Signal request)
    {
        // Only the device actually publishing the mapping can offer a permit.
        // Sharing a directory or trusting a peer is insufficient.
        if (!Wire.IsHex(request.Peer, 64) || request.Peer == owner.Id ||
            !Wire.IsHex(request.Mapping, 32) || request.Revision is not (> 0 and <= int.MaxValue) ||
            request.Protocol is not ("tcp" or "udp" or "ip") || request.Days is not (1 or 7 or 30) ||
            !ValidCandidates(request.Candidates) || !ValidCandidates(request.Tcp) ||
            !clients.TryGetValue(request.Peer!, out var peer) || !peer.Extended || peer.Expired ||
            !registry.BothApproved(owner.Id, peer.Id)) return;
        if (Environment.TickCount64 - owner.AuthorizationPeriod >= 60_000)
        {
            owner.Authorizations = 0;
            owner.AuthorizationPeriod = Environment.TickCount64;
        }
        if (++owner.Authorizations > 4096) return;
        long now = Wire.Now;
        var until = Math.Min(now + request.Days.Value * 86400L,
            Math.Min(owner.CertificateExpires, peer.CertificateExpires));
        if (request.Until is > 0) until = Math.Min(until, request.Until.Value);
        if (until <= now) return;
        var statement = FormattableString.Invariant($"awa-offline-v1|{permitInstance}|{owner.Id}|{peer.Id}|{request.Mapping}|{request.Revision}|{request.Protocol}|{now}|{until}");
        var proof = new Signal("permit")
        {
            Proof = statement,
            Signature = Convert.ToBase64String(offlineSigner.SignData(Encoding.ASCII.GetBytes(statement),
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
        };
        owner.Send(proof);
        peer.Send(proof with { Candidates = CompleteCandidates(owner, request.Candidates), Tcp = request.Tcp });
    }
}
