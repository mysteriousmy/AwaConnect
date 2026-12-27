using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using FreeSql.DataAnnotations;

namespace AwaConnect.Server;

// A self-hosted personal network has a single owner. Device enrollment is
// separate from the administrator login and never issues an admin session.
[Table(Name = "personal_account")]
internal sealed class PersonalAccountRow
{
    [Column(Name = "slot", IsPrimary = true)] public int Slot { get; set; } = 1;
    [Column(Name = "login", StringLength = 64, IsNullable = false)] public string Login { get; set; } = "";
    [Column(Name = "credential", StringLength = 180, IsNullable = false)] public string Credential { get; set; } = "";
    [Column(Name = "manager", StringLength = 64, IsNullable = false)] public string Manager { get; set; } = "";
}

[Table(Name = "personal_members")]
internal sealed class PersonalMemberRow
{
    [Column(Name = "id", IsPrimary = true, StringLength = 64, IsNullable = false)] public string Id { get; set; } = "";
    [Column(Name = "challenge", StringLength = 64, IsNullable = false)] public string Challenge { get; set; } = "";
    [Column(Name = "expires")] public long Expires { get; set; }
    [Column(Name = "failures")] public int Failures { get; set; }
    [Column(Name = "reported")] public long Reported { get; set; }
    [Column(Name = "summary", StringLength = -2, IsNullable = false)] public string Summary { get; set; } = "";
}

// This queue can only reduce privileges. The agent must confirm a stop
// with a fresh snapshot before the center marks the operation complete.
[Table(Name = "personal_stops")]
internal sealed class PersonalStopRow
{
    [Column(Name = "reference", IsPrimary = true, StringLength = 32, IsNullable = false)] public string Reference { get; set; } = "";
    [Column(Name = "device", StringLength = 64, IsNullable = false)] public string Device { get; set; } = "";
    [Column(Name = "mapping", StringLength = 32, IsNullable = false)] public string Mapping { get; set; } = "";
    [Column(Name = "requested")] public long Requested { get; set; }
}

internal sealed record PersonalAccount(string Account, string Password, bool Enabled = true);
internal sealed record PersonalLogin(string Account, string Password, string Name, string Csr);
internal sealed record LoginReceipt(EnrollmentResponse Membership, string Code, long Expires);
internal sealed record CenterCard(string Title, string Endpoint, string Root, string Instance);
internal sealed record DeviceReview(string Id, string Code, bool Approve, bool Manager = false);
internal sealed record ManagerChange(string Id);
internal sealed record TransferCode(string Code, long Expires);
internal sealed record TransferProof(string Code);
internal sealed record TransferReceipt(string Id, string Account);
internal sealed record JoinRequest(string Id, string Name, long Expires);
internal sealed record SharedItem(string Id, string Name, string Kind, bool Enabled, long Expires,
    string[] Allow, OfflineAccess[] Offline);
internal sealed record OfflineAccess(string Peer, int Days, long Until);
internal sealed record SharedReport(SharedItem[] Items, string[] Members, string[] Acknowledged);
internal sealed record ShareStop(string Device, string Mapping);
internal sealed record StopRequest(string Reference, string Device, string Mapping, long Requested);
internal sealed record PersonalSync(string[] Members, bool Manager, JoinRequest[] Requests, StopRequest[] Stops);
internal sealed record ShareSummary(string Id, long At, SharedItem[] Items, string[] Members, string VirtualIp);
internal sealed record PersonalView(string Account, bool Enabled, string Manager, string[] Members, JoinRequest[] Requests,
    ShareSummary[] Reports, StopRequest[] Stops, CenterCard Card, string[] Restoring);

internal sealed partial class Registry
{
    internal CenterCard Card => new(Site.Title, Config.Endpoint, Root, Fingerprint);
    internal PersonalAccountRow? PersonalAccount => database.Read(db => db.Select<PersonalAccountRow>().Where(a => a.Slot == 1).First());
    internal void PreparePersonal() => database.EnsurePersonal();

    internal static PersonalAccountRow MakeAccount(PersonalAccount input, SiteRow site)
    {
        Owner.Validate(site.Title, input.Account);
        if (string.Equals(site.Account, input.Account, StringComparison.OrdinalIgnoreCase) ||
            Owner.Verify(input.Password, site.Credential))
            throw new ArgumentException("请给设备设置独立的账号和密码");
        return new PersonalAccountRow { Login = input.Account, Credential = Owner.Protect(input.Password) };
    }

    internal void ConfigurePersonal(PersonalAccount input)
    {
        var site = Site;
        var account = input.Enabled ? MakeAccount(input, site) : null;
        database.Write(db =>
        {
            var current = db.Select<SiteRow>().Where(s => s.Slot == 1).First();
            if (current.Account != site.Account || current.Credential != site.Credential) throw new ArgumentException();
            var old = db.Select<PersonalAccountRow>().Where(a => a.Slot == 1).First();
            if (old == null)
            {
                if (account == null) throw new ArgumentException();
                db.Insert(account);
            }
            else
            {
                var login = account?.Login ?? old.Login;
                var credential = account?.Credential ?? "";
                db.Update<PersonalAccountRow>().Set(a => a.Login, login).Set(a => a.Credential, credential)
                    .Where(a => a.Slot == 1).ExecuteAffrows();
                // Password rotation invalidates outstanding requests, but never
                // disables an approved device without an explicit revocation.
                foreach (var request in db.Select<PersonalMemberRow>().Where(p => p.Expires > 0).ToList())
                    ExpireRequest(db, request.Id);
            }
            db.Audit(account == null ? "personal_lock" : "personal_account");
        });
    }

    // Optional upgrade of an already-approved manual enrollment. An admin
    // chooses the exact device, and the same device consents over its existing
    // mTLS control identity. Nothing is sent to it until the owner types the
    // short-lived code locally. No replacement key or certificate is issued.
    private sealed record Transfer(string Digest, string AccountEpoch, long Expires, int Failures);
    private readonly Dictionary<string, Transfer> transfers = new(StringComparer.Ordinal);

    internal TransferCode? StartTransfer(string id)
    {
        if (!Wire.IsHex(id,64)) return null;
        lock (transfers)
        {
            foreach (var key in transfers.Where(x => x.Value.Expires <= Wire.Now).Select(x => x.Key).ToArray())
                transfers.Remove(key);
            var epoch = database.Write(db =>
            {
                var account = db.Select<PersonalAccountRow>().Where(a => a.Slot == 1).First();
                if (account == null || account.Credential.Length == 0 ||
                    !db.Select<DeviceRow>().Where(d => d.Id == id && d.State == "approved").Any() ||
                    db.Select<PersonalMemberRow>().Where(m => m.Id == id).Any()) return null;
                db.Audit("personal_transfer",id);
                return Hash(account.Credential);
            });
            if (epoch == null || transfers.Count >= 64 && !transfers.ContainsKey(id)) return null;
            var code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
            var expires = Wire.Now + 600;
            transfers[id] = new(Hash(id + code), epoch, expires, 0);
            return new(code, expires);
        }
    }

    internal TransferReceipt? ConfirmTransfer(string id, string code)
    {
        lock (transfers)
        {
            if (!transfers.TryGetValue(id, out var attempt) || attempt.Expires <= Wire.Now || attempt.Failures >= 5)
                return null;
            if (code is not {Length:8} || !code.All(char.IsAsciiDigit) ||
                !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(attempt.Digest),Convert.FromHexString(Hash(id + code))))
            {
                transfers[id] = attempt with { Failures = attempt.Failures + 1 };
                return null;
            }
            return database.Write<TransferReceipt?>(db =>
            {
                var account = db.Select<PersonalAccountRow>().Where(a => a.Slot == 1).First();
                if (account == null || attempt.AccountEpoch != Hash(account.Credential) ||
                    !db.Select<DeviceRow>().Where(d => d.Id == id && d.State == "approved").Any())
                    return null;
                // The response may be lost. Only the same certified key may
                // recover its receipt while the original code is still valid.
                var existing = db.Select<PersonalMemberRow>().Where(m => m.Id == id).First();
                if (existing == null)
                {
                    db.Insert(new PersonalMemberRow { Id = id });
                    db.Audit("personal_transferred",id);
                }
                else if (existing.Expires != 0) return null;
                return new(id,account.Login);
            });
        }
    }

    internal LoginReceipt? PersonalEnroll(PersonalLogin input, Certificates issuer)
    {
        if (!Wire.NameAllowed(input.Name) || input.Csr is not { Length: >= 64 and <= 2048 }) return null;
        var account = PersonalAccount;
        if (account == null || !Owner.Verify(input.Password, account.Credential) || input.Account != account.Login) return null;
        EnrollmentResponse cert;
        try { cert = issuer.Issue(Convert.FromBase64String(input.Csr)); }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException) { return null; }
        string id = cert.Id;
        string code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
        return database.Write<LoginReceipt?>(db =>
        {
            var current = db.Select<PersonalAccountRow>().Where(a => a.Slot == 1).First();
            if (current?.Credential != account.Credential || current.Login != account.Login) return null;
            long now = Wire.Now;
            foreach (var expired in db.Select<PersonalMemberRow>().Where(p => p.Expires > 0 && p.Expires <= now).ToList())
                ExpireRequest(db, expired.Id);
            var existing = db.Select<DeviceRow>().Where(d => d.Id == id).First();
            if (existing != null)
            {
                // A failed HTTP response may leave an unclaimed request.
                // A revoked, denied or already approved key cannot re-enroll.
                if (existing.State != "pending" || !db.Select<PersonalMemberRow>().Where(p => p.Id == id && p.Expires > 0).Any())
                    return null;
                ExpireRequest(db, id);
            }
            if (db.Select<DeviceRow>().Where(d => d.State == "approved" || d.State == "pending").Count() >= 64 ||
                db.Select<PersonalMemberRow>().Where(p => p.Expires > 0).Count() >= 8) return null;
            long expires = now + 600;
            db.Insert(new DeviceRow { Id = id, Name = input.Name, State = "pending", Created = now, Changed = now });
            db.Insert(new PersonalMemberRow { Id = id, Challenge = Hash(id + code), Expires = expires });
            db.Audit("personal_join", id);
            return new(cert, code, expires);
        });
    }

    private static void ExpireRequest(CenterDatabase.Changes db, string id)
    {
        if (db.Delete<DeviceRow>().Where(d => d.Id == id && d.State == "pending").ExecuteAffrows() == 1)
            db.Delete<PersonalMemberRow>().Where(p => p.Id == id && p.Expires > 0).ExecuteAffrows();
    }

    private static bool IsManager(CenterDatabase.Changes db, string id) =>
        db.Select<PersonalAccountRow>().Where(a => a.Slot == 1 && a.Manager == id).Any() &&
        db.Select<DeviceRow>().Where(d => d.Id == id && d.State == "approved").Any();

    internal bool Review(DeviceReview review, string? manager = null)
    {
        if (!Wire.IsHex(review.Id, 64) || manager == review.Id || manager != null && review.Manager) return false;
        var id = review.Id;
        return database.Write(db =>
        {
            if (manager != null && !IsManager(db, manager)) return false;
            var row = db.Select<PersonalMemberRow>().Where(p => p.Id == id).First();
            if (row == null || row.Expires == 0 || !db.Select<DeviceRow>().Where(d => d.Id == id && d.State == "pending").Any())
                return false;
            if (row.Expires <= Wire.Now || row.Failures >= 5)
            {
                ExpireRequest(db, id);
                return false;
            }
            if (review.Approve && (review.Code is not { Length: 8 } || !review.Code.All(char.IsAsciiDigit) ||
                !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(row.Challenge), Convert.FromHexString(Hash(id + review.Code)))))
            {
                db.Update<PersonalMemberRow>().Set(p => p.Failures, row.Failures + 1).Where(p => p.Id == id).ExecuteAffrows();
                db.Audit("personal_mismatch", id);
                return false;
            }
            string next = review.Approve ? "approved" : "denied";
            db.Update<DeviceRow>().Set(d => d.State, next).Set(d => d.Changed, Wire.Now).Where(d => d.Id == id).ExecuteAffrows();
            if (review.Approve)
            {
                db.Update<PersonalMemberRow>().Set(p => p.Challenge, "").Set(p => p.Expires, 0L).Where(p => p.Id == id).ExecuteAffrows();
                if (review.Manager)
                    db.Update<PersonalAccountRow>().Set(a => a.Manager, id).Where(a => a.Slot == 1).ExecuteAffrows();
            }
            else db.Delete<PersonalMemberRow>().Where(p => p.Id == id).ExecuteAffrows();
            db.Audit(review.Approve ? "personal_approved" : "personal_denied", id);
            return true;
        });
    }

    internal bool SetManager(string id)
    {
        if (id.Length > 0 && !Wire.IsHex(id, 64)) return false;
        return database.Write(db =>
        {
            if (id.Length > 0 && (!db.Select<DeviceRow>().Where(d => d.Id == id && d.State == "approved").Any() ||
                !db.Select<PersonalMemberRow>().Where(p => p.Id == id && p.Expires == 0).Any())) return false;
            if (!db.Select<PersonalAccountRow>().Where(a => a.Slot == 1).Any()) return false;
            db.Update<PersonalAccountRow>().Set(a => a.Manager, id).Where(a => a.Slot == 1).ExecuteAffrows();
            db.Audit("personal_manager", id);
            return true;
        });
    }

    // Same deterministic /32 allocation as mesh::address. This is a reserved
    // address, not evidence of a running OS adapter or an access grant.
    private static string MeshAddress(string instance, string id)
    {
        var net = SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(instance));
        var host = SHA256.HashData(System.Text.Encoding.ASCII.GetBytes($"awa-ip1/{instance}/{id}"));
        return FormattableString.Invariant($"10.{64 + net[0] % 96}.{host[0]}.{1 + host[1] % 254}");
    }

    private static ShareSummary Summary(PersonalMemberRow member, string instance)
    {
        var last = member.Summary.Length == 0 ? null : JsonSerializer.Deserialize(member.Summary, Wire.Context.SharedReport);
        return new(member.Id, member.Reported, last?.Items ?? [], last?.Members ?? [], MeshAddress(instance, member.Id));
    }

    internal PersonalView PersonalOverview()
    {
        var account = PersonalAccount;
        var devices = Devices().ToDictionary(d => d.Id);
        var rows = database.Read(db => db.Select<PersonalMemberRow>().ToList());
        var requests = rows.Where(m => m.Expires > Wire.Now && devices.GetValueOrDefault(m.Id)?.State == "pending")
            .Select(m => new JoinRequest(m.Id, devices[m.Id].Name, m.Expires)).ToArray();
        var members = rows.Where(m => m.Expires == 0 && devices.GetValueOrDefault(m.Id)?.State == "approved").ToArray();
        var stops = database.Read(db => db.Select<PersonalStopRow>().ToList())
            .Select(s => new StopRequest(s.Reference, s.Device, s.Mapping, s.Requested)).ToArray();
        string manager = account?.Manager ?? "";
        var restoring = rows.Where(m => m.Expires == 0 && devices.GetValueOrDefault(m.Id)?.State == "pending")
            .Select(m => m.Id).ToArray();
        var card = Card;
        return new(account?.Login ?? "", account?.Credential.Length > 0, members.Any(m => m.Id == manager) ? manager : "",
            members.Select(x => x.Id).ToArray(), requests, members.Select(m => Summary(m, card.Instance)).ToArray(), stops, card, restoring);
    }

    internal bool StopShare(ShareStop input)
    {
        if (!Wire.IsHex(input.Device, 64) || !Wire.IsHex(input.Mapping, 32)) return false;
        return database.Write(db =>
        {
            var row = db.Select<PersonalMemberRow>().Where(x => x.Id == input.Device && x.Expires == 0).First();
            if (row == null || !db.Select<DeviceRow>().Where(d => d.Id == input.Device && d.State == "approved").Any() ||
                !Summary(row, Fingerprint).Items.Any(x => x.Id == input.Mapping && x.Enabled)) return false;
            if (db.Select<PersonalStopRow>().Where(x => x.Device == input.Device && x.Mapping == input.Mapping).Any()) return true;
            db.Insert(new PersonalStopRow
            {
                Reference = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
                Device = input.Device, Mapping = input.Mapping, Requested = Wire.Now
            });
            db.Audit("stop_requested", input.Device);
            return true;
        });
    }

    private static bool Valid(SharedReport report) =>
        report.Items is { Length: <= 256 } && report.Members is { Length: <= 64 } &&
        report.Members.All(id => Wire.IsHex(id, 64)) &&
        report.Acknowledged is { Length: <= 256 } && report.Acknowledged.All(id => Wire.IsHex(id, 32)) &&
        report.Items.All(item => item != null && Wire.IsHex(item.Id, 32) && Wire.NameAllowed(item.Name) &&
            item.Kind is "tcp" or "udp" or "ip" or "stream" or "desktop" or "mesh" or "nas" or "lan" &&
            item.Allow is { Length: <= 64 } && item.Allow.All(id => Wire.IsHex(id, 64)) &&
            item.Offline is { Length: <= 64 } && item.Offline.All(o => o != null && item.Allow.Contains(o.Peer) &&
                o.Days is 1 or 7 or 30 && o.Until >= 0 && o.Until <= Wire.Now + 30 * 86400L + 10));

    private sealed record MemberStatus(string Id, long Expires);

    internal PersonalSync? Sync(string id, SharedReport report)
    {
        if (!Valid(report)) return null;
        var serialized = JsonSerializer.Serialize(report with { Acknowledged = [] }, Wire.Context.SharedReport);
        var last = database.Read(db => db.Select<PersonalMemberRow>().Where(p => p.Id == id).First());
        if (last == null || last.Expires != 0) return null;
        if (last.Summary != serialized || last.Reported < Wire.Now - 120 || report.Acknowledged.Length > 0)
        {
            if (!database.Write(db =>
            {
                if (!db.Select<DeviceRow>().Where(d => d.Id == id && d.State == "approved").Any()) return false;
                db.Update<PersonalMemberRow>().Set(p => p.Reported, Wire.Now).Set(p => p.Summary, serialized)
                    .Where(p => p.Id == id).ExecuteAffrows();
                if (report.Acknowledged.Length > 0)
                {
                    foreach (var task in db.Select<PersonalStopRow>().Where(s => s.Device == id).ToList())
                        if (report.Acknowledged.Contains(task.Reference) && !report.Items.Any(i => i.Id == task.Mapping && i.Enabled))
                        {
                            db.Delete<PersonalStopRow>().Where(s => s.Reference == task.Reference).ExecuteAffrows();
                            db.Audit("stop_confirmed", id);
                        }
                }
                return true;
            })) return null;
        }
        // Return the least data needed by this device. A phone polling its
        // directory should not deserialize every other member's application list.
        return database.Read<PersonalSync?>(db =>
        {
            var active = db.Select<DeviceRow>().Where(d => d.State == "approved" || d.State == "pending")
                .ToList().ToDictionary(d => d.Id);
            // A positional projection avoids Expression.Bind on trimmed property accessors.
            var personal = db.Select<PersonalMemberRow>().ToList(r => new MemberStatus(r.Id, r.Expires));
            var members = personal.Where(p => p.Expires == 0 && active.GetValueOrDefault(p.Id)?.State == "approved")
                .Select(p => p.Id).ToArray();
            if (!members.Contains(id)) return null;
            bool manager = db.Select<PersonalAccountRow>().Where(a => a.Slot == 1 && a.Manager == id).Any();
            var requests = manager ? personal.Where(p => p.Expires > Wire.Now && active.GetValueOrDefault(p.Id)?.State == "pending")
                .Select(p => new JoinRequest(p.Id, active[p.Id].Name, p.Expires)).ToArray() : [];
            var stops = db.Select<PersonalStopRow>().Where(s => s.Device == id).ToList()
                .Select(s => new StopRequest(s.Reference, s.Device, s.Mapping, s.Requested)).ToArray();
            return new(members, manager, requests, stops);
        });
    }
}
