using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwaConnect.Server;
using Xunit;

namespace AwaConnect.Tests;

public sealed class RegistryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("awa-tests-").FullName;
    private readonly Registry registry;
    private readonly Certificates authority;

    public RegistryTests()
    {
        registry = Make("first");
        authority = new Certificates(registry.Home);
    }

    private Registry Make(string directory) => Registry.Initialize(Path.Combine(root, directory),
        new Instance("https://127.0.0.1:7443", "127.0.0.1", 7443, true, 120));

    private static byte[] Request(ECDsa key)
    {
        var csr = new CertificateRequest("CN=UntrustedName", key, HashAlgorithmName.SHA256);
        csr.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return csr.CreateSigningRequest();
    }

    private static EnrollmentRequest Claim(Invitation invitation, string name = "书房 NAS")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new(invitation.Token, name, Convert.ToBase64String(Request(key)));
    }

    [Fact]
    public void PairApprovalRequiresTwoDistinctCurrentlyApprovedDevices()
    {
        var a = Assert.IsType<EnrollmentResponse>(registry.Enroll(Claim(registry.Invite(), "home"), authority));
        var b = Assert.IsType<EnrollmentResponse>(registry.Enroll(Claim(registry.Invite(), "notebook"), authority));
        Assert.False(registry.BothApproved(a.Id, b.Id));
        Assert.True(registry.Transition(a.Id, "approved"));
        Assert.False(registry.BothApproved(a.Id, b.Id));
        Assert.False(registry.BothApproved(a.Id, a.Id));
        Assert.False(registry.BothApproved(a.Id, new string('0', 64)));
        Assert.False(registry.BothApproved(a.Id, b.Id[..8]));
        Assert.True(registry.Transition(b.Id, "approved"));
        Assert.True(registry.BothApproved(a.Id, b.Id));
        Assert.True(registry.BothApproved(b.Id, a.Id));
        Assert.False(registry.BothApproved(a.Id, new string('0', 64)));
        var third = Assert.IsType<EnrollmentResponse>(registry.Enroll(Claim(registry.Invite(), "phone"), authority));
        Assert.False(registry.BothApproved(a.Id, third.Id));
        Assert.Equal("pending", registry.State(third.Id));
        Assert.Null(registry.State(new string('0', 64)));
        Assert.True(registry.Transition(third.Id, "approved"));
        Assert.True(registry.BothApproved(a.Id, b.Id));
        Assert.True(registry.Transition(b.Id, "revoked"));
        Assert.False(registry.BothApproved(a.Id, b.Id));
        Assert.True(registry.BothApproved(a.Id, third.Id));
    }

    [Fact]
    public async Task AdminCodeIsSingleUseAndLockInvalidatesPendingAndActiveAccess()
    {
        registry.ResetAdmin(false);
        Assert.Throws<InvalidOperationException>(() => registry.AdminCode());
        registry.ResetAdmin(true);
        var previous = registry.AdminCode();
        var code = registry.AdminCode();
        Assert.Null(registry.Login(previous));
        var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => registry.Login(code))));
        var session = Assert.Single(attempts.OfType<AdminSession>());
        Assert.True(registry.Authorized(session.Token));
        Assert.False(registry.Authorized(code));
        var next = registry.AdminCode();
        registry.LockAdmin();
        Assert.Null(registry.Login(next));
        Assert.False(registry.Authorized(session.Token));
        var fresh = Assert.IsType<AdminSession>(registry.Login(registry.AdminCode()));
        registry.LockAdmin(session.Token);
        Assert.True(registry.Authorized(fresh.Token));
        registry.ResetAdmin(true);
        Assert.False(registry.Authorized(fresh.Token));
    }

    [Fact]
    public void OwnerPasswordNeedsProofAndRecoveryRevokesSessions()
    {
        const string password = "第一台家庭服务器的登录口令🔑🖥";
        const string next = "only for this test account";
        Assert.Throws<ArgumentException>(() => Owner.Protect("short"));
        Assert.Throws<ArgumentException>(() => Owner.Validate("网络\n", "owner"));
        Assert.Throws<ArgumentException>(() => Owner.Validate("网络", "root:admin"));
        registry.ResetAdmin(true);
        var codeSession = Assert.IsType<AdminSession>(registry.Login(registry.AdminCode()));
        Assert.True(registry.ChangeOwner(new("家用网络", "owner", password, "", false), codeSession.Token));
        Assert.False(registry.Authorized(codeSession.Token));
        Assert.NotEqual(Owner.Protect(password), registry.Site.Credential);
        Assert.Null(registry.LoginPassword("Owner", password));
        var session = Assert.IsType<AdminSession>(registry.LoginPassword("owner", password));
        Assert.False(registry.ChangeOwner(new("更名", "owner", "", next, false), session.Token));
        Assert.Equal("家用网络", registry.Site.Title);
        var proof = registry.AdminCode();
        Assert.True(registry.ChangeOwner(new("新站点", "user", next, proof, true), session.Token));
        Assert.False(registry.Authorized(session.Token));
        Assert.Null(registry.Login(proof));
        Assert.Null(registry.LoginPassword("owner", password));
        Assert.NotNull(registry.LoginPassword("user", next));
    }

    [Theory]
    [InlineData("mysql", 3306)]
    [InlineData("mariadb", 3306)]
    [InlineData("postgresql", 5432)]
    public void DatabaseConnectionsRequireVerifiedTlsOutsideLoopback(string driver, int port)
    {
        var config = new StorageSettings(driver, "db.example", port, "center", "manager", "a;b=c");
        config.Validate();
        var insecure = config with { Tls = false };
        Assert.Throws<ArgumentException>(insecure.Validate);
        (insecure with { Host = "127.0.0.1" }).Validate();
        Assert.Throws<ArgumentException>((config with { Database = "foo;bar" }).Validate);
        Assert.Throws<ArgumentException>((config with { Host = "db1,db2" }).Validate);
        Assert.DoesNotContain(config.Password, config.ToString());
    }

    [Fact]
    public async Task OperatorNotesSurviveRecoveryWithoutRestoringLoginOrTrust()
    {
        var enrolled = Assert.IsType<EnrollmentResponse>(registry.Enroll(Claim(registry.Invite()), authority));
        Assert.True(registry.Transition(enrolled.Id, "approved"));
        registry.ResetAdmin(true);
        var session = Assert.IsType<AdminSession>(registry.Login(registry.AdminCode()));
        Assert.True(registry.ChangeOwner(new("备份测试", "owner", "a long test password", "", false), session.Token));
        session = Assert.IsType<AdminSession>(registry.LoginPassword("owner", "a long test password"));
        var label = new DeviceLabel(enrolled.Id, "家用", "书房");
        Assert.False(registry.Annotate(label with { Note = "bad\ninput" }));
        Assert.False(registry.Annotate(label with { Group = new string('x', 33) }));
        Assert.True(registry.Annotate(label));
        var folder = Path.Combine(root, "recovery");
        var digest = await registry.BackupAsync(folder, null);
        var restored = await Registry.RestoreAsync(Path.Combine(root, "new"), folder, digest);
        Assert.Equal("备份测试", restored.Site.Title);
        Assert.Empty(restored.Site.Credential);
        Assert.Empty(restored.Site.Account);
        Assert.Equal(label, Assert.Single(restored.Labels()));
        Assert.False(restored.Authorized(session.Token));
        Assert.Equal("pending", restored.State(enrolled.Id));
    }

    [Fact]
    public void AdminOriginAndLimitsAreConstrained()
    {
        Assert.Null(AdminBinding.Parse(0, null, false, 7443));
        Assert.Throws<ArgumentException>(() => AdminBinding.Parse(7443, null, false, 7443));
        Assert.Throws<ArgumentException>(() => AdminBinding.Parse(7450, "http://admin.example", false, 7443));
        Assert.Equal("http://127.0.0.1:7450/", AdminBinding.Parse(7450, null, false, 7443)!.Origin.AbsoluteUri);
        using var exclusive = registry.AcquireServiceLock();
        using var broker = new Broker(registry);
        Assert.Throws<ArgumentException>(() => broker.TrySetLimits(new(200, 0, 65536)));
        Assert.True(broker.TrySetLimits(new(8, 100, 65536)));
        Assert.Equal(8, new Registry(registry.Home).Config.MaxRelays);
        Assert.Equal(100, registry.Config.RelayMbps);
        Assert.Equal(65536, registry.Config.RelayBytes);
    }

    [Fact]
    public async Task ConcurrentEnrollmentConsumesInvitationExactlyOnce()
    {
        var invite = registry.Invite();
        var claims = Enumerable.Range(0, 8).Select(i => Claim(invite, $"laptop-{i}")).ToArray();
        var results = await Task.WhenAll(claims.Select(claim => Task.Run(() => registry.Enroll(claim, authority))));
        var accepted = Assert.Single(results.OfType<EnrollmentResponse>());
        var device = Assert.Single(registry.Devices());
        Assert.Equal(accepted.Id, device.Id);
        Assert.Equal("pending", device.State);
        Assert.Null(registry.Enroll(Claim(invite), authority));
    }

    [Fact]
    public void EmergencyInvalidationOnlyCancelsUnredeemedInvites()
    {
        var device = registry.Enroll(Claim(registry.Invite()), authority);
        Assert.NotNull(device);
        Assert.True(registry.Transition(device.Id, "approved"));
        var first = registry.Invite();
        var second = registry.Invite();
        Assert.Equal(2, registry.CancelInvitations());
        Assert.Equal(0, registry.CancelInvitations());
        Assert.Null(registry.Enroll(Claim(first), authority));
        Assert.Null(registry.Enroll(Claim(second), authority));
        Assert.Equal("approved", registry.State(device.Id));
        Assert.NotNull(registry.Enroll(Claim(registry.Invite()), authority));
        Assert.Equal(2, registry.History().Count(line => line.Event == "cancel_invites" && line.Subject == ""));
    }

    [Fact]
    public void IssuerRequiresProofAndDiscardsRequestedPrivileges()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var invite = registry.Invite();
        var csr = Request(key);
        csr[^1] ^= 0x42;
        Assert.Null(registry.Enroll(new(invite.Token, "a", Convert.ToBase64String(csr)), authority));
        Assert.Empty(registry.Devices());
        csr[^1] ^= 0x42;
        var answer = registry.Enroll(new(invite.Token, "a", Convert.ToBase64String(csr)), authority);
        Assert.NotNull(answer);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo())), answer.Id);
        using var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(answer.Certificate));
        Assert.True(authority.Validate(cert));
        Assert.False(Assert.Single(cert.Extensions.OfType<X509BasicConstraintsExtension>()).CertificateAuthority);
        Assert.Equal("peer.awaconnect.invalid", cert.GetNameInfo(X509NameType.DnsName, false));
        Assert.DoesNotContain("UntrustedName", cert.Subject);
        Assert.False(authority.Validate(authority.Server));
    }

    [Fact]
    public void CrossInstanceIdentityAndInvitationAreRejected()
    {
        var other = Make("other");
        using var ca = new Certificates(other.Home);
        var invite = registry.Invite();
        Assert.Null(other.Enroll(Claim(invite), ca));
        var leaf = registry.Enroll(Claim(invite), authority)!;
        using var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(leaf.Certificate));
        Assert.False(ca.Validate(cert));
        Assert.NotEqual(other.Fingerprint, registry.Fingerprint);
        Assert.Empty(other.Devices());
    }

    [Fact]
    public void RenewalUsesOnlyTheAuthenticatedApprovedKeyAndKeepsItsIdentity()
    {
        var enrollment = registry.Enroll(Claim(registry.Invite()), authority)!;
        using var leaf = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(enrollment.Certificate));
        Assert.Null(registry.Renew(leaf, authority));
        Assert.True(registry.Transition(enrollment.Id, "approved"));
        using var other = new Certificates(Make("other-ca").Home);
        Assert.Null(registry.Renew(leaf, other));
        Assert.Null(registry.Renew(authority.Server, authority));
        var next = registry.Renew(leaf, authority);
        Assert.NotNull(next);
        Assert.Equal(enrollment.Id, next.Id);
        Assert.Equal(enrollment.Issuer, next.Issuer);
        Assert.NotEqual(enrollment.Certificate, next.Certificate);
        Assert.True(next.Expires >= enrollment.Expires);
        using var renewed = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(next.Certificate));
        Assert.True(authority.Validate(renewed));
        Assert.Equal(leaf.PublicKey.ExportSubjectPublicKeyInfo(), renewed.PublicKey.ExportSubjectPublicKeyInfo());
        Assert.True(registry.Transition(enrollment.Id, "revoked"));
        Assert.Null(registry.Renew(leaf, authority));
        Assert.Null(registry.Renew(renewed, authority));
        Assert.Equal("revoked", Assert.Single(registry.Devices()).State);
    }

    [Fact]
    public void RevocationPersistsAndReenrollmentDoesNotConsumeFreshInvitation()
    {
        var input = Claim(registry.Invite());
        var device = registry.Enroll(input, authority)!;
        Assert.False(registry.Transition(device.Id, "revoked"));
        Assert.True(registry.Transition(device.Id, "approved"));
        Assert.False(registry.Transition(device.Id, "denied"));
        Assert.True(registry.Transition(device.Id, "revoked"));
        var invite = registry.Invite();
        Assert.Null(registry.Enroll(input with { Token = invite.Token }, authority));
        var replacement = registry.Enroll(Claim(invite), authority)!;
        Assert.NotEqual(device.Id, replacement.Id);
        var reopened = new Registry(registry.Home);
        Assert.Equal("revoked", reopened.State(device.Id));
        Assert.Equal("pending", reopened.State(replacement.Id));
        Assert.False(reopened.Transition(device.Id, "approved"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" <script>")]
    [InlineData("abc\n")]
    [InlineData("设备\u202eone")]
    [InlineData("A/B")]
    public void InvalidNamesDoNotClaimInvitation(string name)
    {
        var ticket = registry.Invite();
        Assert.Null(registry.Enroll(Claim(ticket, name), authority));
        Assert.NotNull(registry.Enroll(Claim(ticket), authority));
    }

    [Fact]
    public async Task InviteLimitsAndExpirationAreEnforcedWithoutCollectingOtherTickets()
    {
        foreach (int seconds in new[] { -1, 0, 3601, int.MaxValue })
            Assert.Throws<ArgumentException>(() => registry.Invite(seconds));
        Assert.Empty(registry.History());
        long before = Wire.Now;
        var retained = registry.Invite(3600);
        Assert.InRange(retained.Expires, before + 3600, Wire.Now + 3600);
        var expired = registry.Invite(1);
        var attempt = Claim(expired);
        // Expire a real ticket without changing a host clock or relying
        // on the cleanup in Invite() to remove the row.
        var remaining = DateTimeOffset.FromUnixTimeSeconds(expired.Expires) - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining + TimeSpan.FromMilliseconds(20));
        Assert.Null(registry.Enroll(attempt, authority));
        Assert.Empty(registry.Devices());
        Assert.NotNull(registry.Enroll(Claim(retained), authority));
        Assert.Equal(["enroll", "invite", "invite"], registry.History().Select(a => a.Event));
    }

    [Fact]
    public void MalformedClaimsLeaveTheOriginalTicketAvailableAndKeepTheExactAllowedName()
    {
        var name = new string('家', 48);
        var claim = Claim(registry.Invite(), name);
        foreach (var invalid in new[] {
            claim with { Name = name + "1" }, claim with { Name = null! },
            claim with { Token = new string('z', 64) }, claim with { Token = claim.Token[1..] },
            claim with { Csr = null! }, claim with { Csr = new string('a',63) },
            claim with { Csr = new string('!',64) }, claim with { Csr = new string('A',2049) }
        }) Assert.Null(registry.Enroll(invalid, authority));
        Assert.Empty(registry.Devices());
        Assert.Single(registry.History());
        var enrolled = registry.Enroll(claim, authority);
        Assert.NotNull(enrolled);
        var stored = Assert.Single(registry.Devices());
        Assert.Equal((enrolled.Id, name, "pending"), (stored.Id, stored.Name, stored.State));
    }

    [Fact]
    public void TerminalDenialBlocksEveryTransitionAndDoesNotCreateExtraAuditEvents()
    {
        var claim = Claim(registry.Invite());
        var leaf = registry.Enroll(claim, authority)!;
        Assert.True(registry.Transition(leaf.Id, "denied"));
        var reopened = new Registry(registry.Home);
        foreach (string id in new[] { leaf.Id, new string('0',64), "bad" })
            foreach (string state in new[] { "approved", "denied", "revoked", "pending", "other", "" })
                Assert.False(reopened.Transition(id, state));
        using var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(leaf.Certificate));
        Assert.Null(reopened.Renew(cert, authority));
        var fresh = reopened.Invite();
        Assert.Null(reopened.Enroll(claim with { Token = fresh.Token }, authority));
        Assert.Equal("denied", reopened.State(leaf.Id));
        Assert.Equal(["invite", "denied", "enroll", "invite"], reopened.History().Select(a => a.Event));
        Assert.Equal(leaf.Id[..12], reopened.History()[1].Subject);
        var accepted = reopened.Enroll(Claim(fresh), authority)!;
        Assert.True(reopened.Transition(accepted.Id, "approved"));
        Assert.False(reopened.Transition(accepted.Id, "approved"));
        Assert.Single(reopened.History(), x => x.Event == "approved");
    }

    [Fact]
    public void FullRegistryPreservesTicketsForRetryAfterFreeingActiveSlots()
    {
        string Add() => registry.Enroll(Claim(registry.Invite()), authority)!.Id;
        string approved = Add();
        Assert.True(registry.Transition(approved, "approved"));
        string pending = Add();
        for (int i = 2; i < 64; i++) Add();
        Assert.Equal(64, registry.Devices().Length);
        foreach (var (id, state) in new[] { (pending, "denied"), (approved, "revoked") })
        {
            var waitlisted = Claim(registry.Invite());
            Assert.Null(registry.Enroll(waitlisted, authority));
            Assert.True(registry.Transition(id, state));
            Assert.NotNull(registry.Enroll(waitlisted, authority));
            Assert.Equal(64, registry.Devices().Count(x => x.State is "pending" or "approved"));
        }
        Assert.Equal(66, registry.Devices().Length);
        Assert.Equal("revoked", registry.State(approved));
        Assert.Equal("denied", registry.State(pending));
    }

    [Fact]
    public void UnusableInstancesNeverCreatePartialState()
    {
        var data = Path.Combine(root,"invalid");
        var original = registry.Config;
        foreach (var invalid in new[] {
            original with { Endpoint = "http://127.0.0.1" }, original with { Endpoint = "https://local:0" },
            original with { Endpoint = "https://x@local" }, original with { Endpoint = "https://local?q=a" },
            original with { Endpoint = "https://local/path" }, original with { Endpoint = "https://local/#x" },
            original with { Listen = "example.org" }, original with { StunPort = -1 }, original with { StunPort = 65536 },
            original with { LeaseSeconds = 4 }, original with { LeaseSeconds = 301 }
        })
        {
            Assert.Throws<ArgumentException>(() => Registry.Initialize(data, invalid));
            Assert.False(Directory.Exists(data));
        }
        foreach (var valid in new[] { original with { StunPort = 0, LeaseSeconds = 5 },
            original with { StunPort = 65535, LeaseSeconds = 300 } })
        {
            var made = Registry.Initialize(data + valid.StunPort, valid);
            Assert.Equal(valid, new Registry(made.Home).Config);
        }
    }

    [Fact]
    public async Task RecoveryRequiresNewApprovalsAndCannotResurrectTickets()
    {
        var kept = registry.Enroll(Claim(registry.Invite()), authority)!;
        var previouslyRevoked = registry.Enroll(Claim(registry.Invite()), authority)!;
        var lost = registry.Enroll(Claim(registry.Invite()), authority)!;
        var ticket = registry.Invite();
        foreach (var leaf in new[] { kept, previouslyRevoked, lost })
            Assert.True(registry.Transition(leaf.Id, "approved"));
        Assert.True(registry.Transition(previouslyRevoked.Id, "revoked"));
        var output = Path.Combine(root, "backup");
        var digest = await registry.BackupAsync(output, recipient: null);
        Assert.True(registry.Transition(lost.Id, "revoked"));
        Assert.Throws<InvalidOperationException>(() => new Registry(output));
        var payload = Assert.Single(Directory.GetFiles(output));
        Assert.DoesNotContain(ticket.Token, File.ReadAllText(payload));
        var target = Path.Combine(root, "restored");
        var restored = await Registry.RestoreAsync(target, output, digest);
        Assert.Equal(registry.Fingerprint, restored.Fingerprint);
        Assert.Equal(registry.Config, restored.Config);
        Assert.Equal("revoked", restored.State(previouslyRevoked.Id));
        Assert.Equal("pending", restored.State(lost.Id));
        Assert.Equal("pending", restored.State(kept.Id));
        using var ca = new Certificates(target);
        Assert.NotEqual(authority.Server.Thumbprint, ca.Server.Thumbprint);
        Assert.Null(restored.Enroll(Claim(ticket), ca));
        Assert.True(restored.Transition(kept.Id, "approved"));
        Assert.True(restored.Transition(lost.Id, "denied"));
        Assert.False(restored.Transition(previouslyRevoked.Id, "approved"));
        Assert.Equal(kept.Id, Assert.Single(restored.Devices(), d => d.State == "approved").Id);
        Assert.Equal(["denied","approved","restore"], restored.History().Select(item => item.Event));
        using var leafCert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(kept.Certificate));
        Assert.True(ca.Validate(leafCert));
    }

    [Fact]
    public async Task ChangingAddressKeepsSeparateDiscoveryPolicyAndIssuesOnlyANewServerLeaf()
    {
        var source = Registry.Initialize(Path.Combine(root, "original"),
            new Instance("https://old.example:7443", "127.0.0.1", 7123, false, 73) { MaxRelays = 7, RelayMbps = 3 });
        var backup = Path.Combine(root, "relocation");
        var digest = await source.BackupAsync(backup, null);
        var restored = await Registry.RestoreAsync(Path.Combine(root, "moved"), backup, digest,
            endpoint: "https://new.example:8123/", listen: "::1");
        Assert.Equal(source.Config with { Endpoint = "https://new.example:8123", Listen = "::1" }, restored.Config);
        Assert.Equal(source.Fingerprint, restored.Fingerprint);
        foreach (var file in new[] { "control.crt", "devices.crt" })
            Assert.Equal(File.ReadAllBytes(Path.Combine(source.Home, file)), File.ReadAllBytes(Path.Combine(restored.Home, file)));
        using var pair = new Certificates(restored.Home);
        Assert.True(pair.Server.MatchesHostname("new.example"));
        Assert.False(pair.Server.MatchesHostname("old.example"));
        Assert.Equal("https://old.example:7443", new Registry(source.Home).Config.Endpoint);
    }

    [Fact]
    public async Task InvalidMigrationNeverCreatesDestinationOrEnablesDisabledDiscovery()
    {
        var source = Registry.Initialize(Path.Combine(root, "original"),
            new Instance("https://127.0.0.1:7443", "127.0.0.1", 0, true, 55));
        var backup = Path.Combine(root, "relocation");
        var digest = await source.BackupAsync(backup, null);
        var target = Path.Combine(root, "moved");
        foreach (string endpoint in new[] { "http://example.org", "https://example.org:0", "https://name@example.org",
            "https://example.org/a/..", "https://example.org//", "https://example.org?", "https://example.org:\t443",
            "https://example.org#frag", @"https://example.org\path", "https://example.org:" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Registry.RestoreAsync(target, backup, digest, endpoint: endpoint));
            Assert.False(Directory.Exists(target));
        }
        var restored = await Registry.RestoreAsync(target, backup, digest, endpoint: "https://[::1]:9001");
        Assert.Equal(0, restored.Config.StunPort);
        Assert.Equal(9001, restored.Config.Address.Port);
        Assert.Equal(source.Fingerprint, restored.Fingerprint);
    }

    [Fact]
    public async Task RecoverPersonalNetworkRequiresReapprovalAndRetainsPendingStopsOnly()
    {
        const string login = "my-lab";
        const string password = "local-test-only-!789AB";
        registry.ConfigurePersonal(new(login, password));
        LoginReceipt RequestLogin(string name)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return Assert.IsType<LoginReceipt>(registry.PersonalEnroll(
                new(login, password, name, Convert.ToBase64String(Request(key))), authority));
        }
        var owner = RequestLogin("家中电脑");
        var other = RequestLogin("未核对的新设备");
        var id = owner.Membership.Id;
        Assert.False(registry.Transition(other.Membership.Id, "approved"));
        Assert.True(registry.Review(new(id, owner.Code, true, true)));
        var share = new SharedItem(new string('a',32), "远程桌面", "desktop", true, 0, [], []);
        var sync = Assert.IsType<PersonalSync>(registry.Sync(id, new([share], [id], [])));
        Assert.True(sync.Manager);
        Assert.Single(sync.Requests);
        Assert.True(registry.StopShare(new(id, share.Id)));
        var output = Path.Combine(root, "backup");
        var digest = await registry.BackupAsync(output, null);
        var payload = File.ReadAllText(Path.Combine(output, "snapshot.json"));
        Assert.DoesNotContain(password, payload);
        Assert.DoesNotContain(other.Membership.Id, payload);
        Assert.DoesNotContain("pbkdf2", payload);
        using var target = await Registry.RestoreAsync(Path.Combine(root, "restored"), output, digest);
        Assert.Null(target.PersonalAccount);
        Assert.Null(target.State(other.Membership.Id));
        Assert.Null(target.Sync(id, new([], [], [])));
        var overview = target.PersonalOverview();
        Assert.Empty(overview.Members);
        Assert.Empty(overview.Manager);
        Assert.Equal(id, Assert.Single(overview.Restoring));
        Assert.True(target.Transition(id,"approved"));
        var result = Assert.IsType<PersonalSync>(target.Sync(id, new([share], [id], [])));
        Assert.False(result.Manager);
        Assert.Equal(id, Assert.Single(result.Members));
        var stop = Assert.Single(result.Stops);
        Assert.Equal(share.Id, stop.Mapping);
        Assert.Empty(target.Sync(id, new([share with { Enabled = false }], [id], [stop.Reference]))!.Stops);
    }

    [Fact]
    public async Task RestoreRejectsTamperingAndRefusesOverwrite()
    {
        var output = Path.Combine(root, "backup");
        var digest = await registry.BackupAsync(output, recipient: null);
        var ticket = registry.Invite();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Registry.RestoreAsync(registry.Home, output, digest));
        File.AppendAllText(Path.Combine(output, "snapshot.json"), " ");
        var target = Path.Combine(root, "new");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Registry.RestoreAsync(target, output, digest));
        Assert.False(Directory.Exists(target));
        Assert.NotNull(registry.Enroll(Claim(ticket), authority));
    }

    [Fact]
    public void OfflineRenewalKeepsInstanceAndDoesNotReplaceRunningCertificate()
    {
        string fingerprint = registry.Fingerprint;
        using (registry.AcquireServiceLock())
            Assert.Throws<InvalidOperationException>(() => Certificates.RenewServer(registry));
        Assert.True(Certificates.RenewServer(registry) > DateTime.UtcNow.AddDays(360));
        using var next = new Certificates(registry.Home);
        Assert.Equal(fingerprint, registry.Fingerprint);
        Assert.NotEqual(authority.Server.SerialNumber, next.Server.SerialNumber);
        Assert.Equal(Certificates.Id(authority.Server), Certificates.Id(next.Server));
    }

    [Fact]
    public void BindingEncodesPortAndXorAddress()
    {
        var packet = Convert.FromHexString("000100002112A44200112233445566778899AABB");
        Assert.Equal("0101000C2112A44200112233445566778899AABB002000080001A147E112A643",
            Convert.ToHexString(Discovery.Binding(packet, new IPEndPoint(IPAddress.Parse("192.0.2.1"), 32853))));
        Assert.Equal("010100182112A44200112233445566778899AABB002000140002A1470113A9FA00112233445566778899AABA",
            Convert.ToHexString(Discovery.Binding(packet, new IPEndPoint(IPAddress.Parse("2001:db8::1"), 32853))));
    }

    [Fact]
    public void RelayReservesExactlyOneEndpointPerRole()
    {
        using var budget = new RelayBudget(registry.Config);
        var relay = new RelayPair(budget);
        Assert.True(relay.Reserve(true));
        Assert.False(relay.Reserve(true));
        Assert.True(relay.Reserve(false));
        Assert.False(relay.Reserve(false));
        relay.Stop();
        var aborted = new RelayPair(budget);
        aborted.Stop();
        Assert.False(aborted.Reserve(true));
    }

    public void Dispose()
    {
        authority.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}
