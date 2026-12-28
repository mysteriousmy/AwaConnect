using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace AwaConnect.Server;

internal sealed partial class Registry : IDisposable
{
    private readonly CenterDatabase database;
    internal string Driver => database.Driver;
    internal SiteRow Site => database.Site;
    public void Dispose() => database.Dispose();
    public string Home { get; }
    private volatile Instance config;
    public Instance Config => config;
    public string Root => Convert.ToBase64String(File.ReadAllBytes(Path.Combine(Home, "control.crt")));
    public string Fingerprint => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(Home, "control.crt"))));

    internal static Uri EndpointOrigin(string endpoint) =>
        WireFormat.Origin(endpoint) ?? throw new ArgumentException("请只填写 HTTPS 主机与端口");

    internal static Uri Validate(Instance settings)
    {
        var uri = EndpointOrigin(settings.Endpoint);
        QuicRelay.ValidatePort(settings.QuicPort, settings);
        if (!System.Net.IPAddress.TryParse(settings.Listen, out _) || settings.StunPort is < 0 or > 65535 ||
            settings.LeaseSeconds is < 5 or > 300)
            throw new ArgumentException("需要 HTTPS 根地址、有效监听 IP 与端口，许可时长范围为 5 至 300 秒");
        if (settings.MaxRelays is < 1 or > 128 || settings.RelayMbps is < 0 or > 100_000 ||
            settings.RelayBytes is < 65_536 or > (1L << 50))
            throw new ArgumentException("中继并发范围为 1 至 128，总带宽为 0 至 100000 Mbps，单条总流量为 64 KiB 至 1 PiB");
        return uri;
    }

    public static Registry Initialize(string home, Instance settings) => Create(home, settings, null);

    public void UpdateLimits(Instance changes)
    {
        using var exclusive = AcquireServiceLock();
        ApplyLimits(changes);
    }

    // Called with the service lock already held by the running broker or offline CLI.
    internal void ApplyLimits(Instance changes) =>
        SaveSettings(Config with { MaxRelays = changes.MaxRelays, RelayMbps = changes.RelayMbps, RelayBytes = changes.RelayBytes });

    internal void ApplyQuicPort(int port) => SaveSettings(Config with { QuicPort = port });

    private void SaveSettings(Instance updated)
    {
        Validate(updated);
        var file = Path.Combine(Home, "instance.json");
        var current = JsonSerializer.Deserialize(File.ReadAllBytes(file), Wire.Context.Instance);
        if (current != Config) throw new InvalidOperationException("实例配置已变化，请重新读取");
        var temporary = Path.Combine(Home, Path.GetRandomFileName());
        PrivateFiles.WriteJson(temporary, updated, Wire.Context.Instance);
        try { File.Move(temporary, file, overwrite: true); }
        finally { File.Delete(temporary); }
        config = updated;
    }

    private static Registry Create(string home, Instance settings, Snapshot? snapshot)
    {
        Validate(settings);
        PrivateFiles.CreateDirectory(home);
        if (Directory.EnumerateFileSystemEntries(home).Any())
            throw new InvalidOperationException("仅可在空目录中初始化实例");
        Populate(home, settings, new StorageSettings("sqlite"), new SiteRow { Title = snapshot?.Title ?? "AwaConnect" }, snapshot);
        return new(home);
    }

    internal static void Populate(string home, Instance settings, StorageSettings storage, SiteRow site, Snapshot? snapshot = null, PersonalAccountRow? personal = null)
    {
        var uri = Validate(settings);
        if (snapshot == null) Certificates.Create(home, uri);
        else
        {
            PrivateFiles.WriteNew(Path.Combine(home, "control.crt"), snapshot.Control);
            PrivateFiles.WriteNew(Path.Combine(home, "control.pk8"), snapshot.ControlKey);
            PrivateFiles.WriteNew(Path.Combine(home, "devices.crt"), snapshot.Issuer);
            PrivateFiles.WriteNew(Path.Combine(home, "devices.pk8"), snapshot.IssuerKey);
            using var root = Certificates.LoadKeypair(home, "control");
            using var devices = Certificates.LoadKeypair(home, "devices");
            if (devices.NotAfter.ToUniversalTime() <= DateTime.UtcNow || Certificates.Id(root) == Certificates.Id(devices))
                throw new InvalidOperationException("备份中的设备签发证书不可用");
            Certificates.WriteServer(home, uri, root);
        }
        if (storage.Local) PrivateFiles.WriteNew(Path.Combine(home, "registry.sqlite"), []);
        else PrivateFiles.WriteJson(Path.Combine(home, "database.json"), storage, Wire.Context.StorageSettings);
        site.Fingerprint = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(home, "control.crt"))));
        using (var db = new CenterDatabase(home, storage, pooling: false))
        {
            db.Initialize(storage, site);
            if (personal != null) db.Write(tx => tx.Insert(personal));
            if (snapshot != null) LoadSnapshot(db, snapshot);
        }
        PrivateFiles.WriteJson(Path.Combine(home, "instance.json"), settings, Wire.Context.Instance);
    }

    public Registry(string home, bool pooling = true)
    {
        var descriptor = Path.Combine(home, "database.json");
        if (!Directory.Exists(home) || !File.Exists(Path.Combine(home, "instance.json")))
            throw new InvalidOperationException("实例不存在或数据不完整，请先初始化或恢复完整备份");
        PrivateFiles.CheckDirectory(home);
        foreach (var name in new[] { "instance.json", "control.crt", "control.pk8", "devices.crt", "devices.pk8",
                                     "https.crt", "https.pk8" })
            PrivateFiles.CheckFile(Path.Combine(home, name));
        PrivateFiles.CheckFile(Path.Combine(home, "service.lock"), writable: true, optional: true);
        PrivateFiles.CheckFile(descriptor, optional: true);
        Home = home;
        config = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(home, "instance.json")), Wire.Context.Instance)
            ?? throw new InvalidOperationException("实例配置不可读");
        Validate(Config);
        StorageSettings storage;
        if (File.Exists(descriptor))
        {
            storage = JsonSerializer.Deserialize(File.ReadAllBytes(descriptor), Wire.Context.StorageSettings)
                ?? throw new InvalidOperationException("无法读取数据源");
            if (storage.Local || File.Exists(Path.Combine(home, "registry.sqlite")))
                throw new InvalidOperationException("数据源冲突");
        }
        else
        {
            storage = new("sqlite");
            PrivateFiles.CheckFile(Path.Combine(home, "registry.sqlite"), writable: true);
            foreach (var name in new[] { "registry.sqlite-wal", "registry.sqlite-shm", "registry.sqlite-journal" })
                PrivateFiles.CheckFile(Path.Combine(home, name), writable: true, optional: true);
        }
        database = new(home, storage, pooling);
        try
        {
            if (storage.Local)
            {
                if (database.SqliteVersion == 1)
                {
                    using var service = AcquireServiceLock();
                    database.UpgradeSqlite(Fingerprint);
                }
                if (database.SqliteVersion != 2) throw new InvalidOperationException("实例版本不兼容");
            }
            var site = Site;
            if (site.Version != 2 || site.Fingerprint != Fingerprint)
                throw new InvalidOperationException("数据源与当前中心身份或版本不匹配");
        }
        catch { database.Dispose(); throw; }
    }

    private static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(secret)));

    public Invitation Invite(int seconds = 600)
    {
        if (seconds is < 1 or > 3600) throw new ArgumentException("邀请时长范围为 1 至 3600 秒");
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        long now = Wire.Now, expires = now + seconds;
        database.Write(db =>
        {
            db.Delete<InviteRow>().Where(i => i.Expires <= now).ExecuteAffrows();
            db.Insert(new InviteRow { Digest = Hash(token), Expires = expires });
            db.Audit("invite");
        });
        return new(1, Config.Endpoint, Root, token, expires);
    }

    public int CancelInvitations() => database.Write(db =>
    {
        long now = Wire.Now;
        int count = db.Delete<InviteRow>().Where(i => i.Expires > now).ExecuteAffrows();
        db.Audit("cancel_invites");
        return count;
    });

    public EnrollmentResponse? Enroll(EnrollmentRequest req, Certificates ca)
    {
        if (!Wire.NameAllowed(req.Name) || !Wire.IsHex(req.Token, 64) || req.Csr is not { Length: >= 64 and <= 2048 })
            return null;
        string digest = Hash(req.Token);
        return database.Write<EnrollmentResponse?>(db =>
        {
            long now = Wire.Now;
            if (!db.Select<InviteRow>().Where(i => i.Digest == digest && i.Expires > now).Any()) return null;
            EnrollmentResponse result;
            try { result = ca.Issue(Convert.FromBase64String(req.Csr)); }
            catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException) { return null; }
            string id = result.Id;
            if (db.Select<DeviceRow>().Where(d => d.Id == id).Any() ||
                db.Select<DeviceRow>().Where(d => d.State == "approved" || d.State == "pending").Count() >= 64)
                return null;
            now = Wire.Now;
            if (db.Delete<InviteRow>().Where(i => i.Digest == digest && i.Expires > now).ExecuteAffrows() != 1)
                return null;
            db.Insert(new DeviceRow { Id = id, Name = req.Name, State = "pending", Created = now, Changed = now });
            db.Audit("enroll", id);
            return result;
        });
    }

    public EnrollmentResponse? Renew(X509Certificate2 authenticated, Certificates ca)
    {
        if (!ca.Validate(authenticated)) return null;
        var id = Certificates.Id(authenticated);
        return database.Write<EnrollmentResponse?>(db =>
        {
            if (!db.Select<DeviceRow>().Where(d => d.Id == id && d.State == "approved").Any() ||
                authenticated.NotAfter.ToUniversalTime() <= DateTime.UtcNow) return null;
            var issued = ca.IssueForKey(authenticated.PublicKey);
            if (issued.Id != id || issued.Expires <= Wire.Now) return null;
            db.Audit("renew", id);
            return issued;
        });
    }

    public bool Transition(string id, string state)
    {
        if (!Wire.IsHex(id, 64) || state is not ("approved" or "denied" or "revoked")) return false;
        string from = state == "revoked" ? "approved" : "pending";
        bool personal = database.Read(db => db.DbFirst.ExistsTable("personal_members"));
        return database.Write(db =>
        {
            if (personal && state == "approved" && db.Select<PersonalMemberRow>().Where(p => p.Id == id && p.Expires > 0).Any())
                return false;
            if (db.Update<DeviceRow>().Set(d => d.State, state).Set(d => d.Changed, Wire.Now)
                .Where(d => d.Id == id && d.State == from).ExecuteAffrows() != 1) return false;
            // Reconfirming an approved device from a snapshot preserves its
            // membership and any stops which were still awaiting a receipt.
            if (personal && state != "approved")
            {
                db.Delete<PersonalMemberRow>().Where(p => p.Id == id).ExecuteAffrows();
                db.Delete<PersonalStopRow>().Where(p => p.Device == id).ExecuteAffrows();
                db.Update<PersonalAccountRow>().Set(a => a.Manager, "").Where(a => a.Manager == id).ExecuteAffrows();
            }
            db.Audit(state, id);
            return true;
        });
    }

    public string? State(string id)
    {
        if (!Wire.IsHex(id, 64)) return null;
        var row = database.Read(db => db.Select<DeviceRow>(id).First());
        return row?.Id == id ? row.State : null;
    }

    // FreeSql's primary-key overload avoids interpreting an expression tree
    // for every grant. Always read both keys together, even on renewals.
    internal bool BothApproved(string first, string second)
    {
        if (first == second || !Wire.IsHex(first, 64) || !Wire.IsHex(second, 64)) return false;
        var rows = database.Read(db => db.Select<DeviceRow>(new[] { first, second }).ToList());
        // Do not rely on result ordering or database collation for authorization.
        return rows is [{ State: "approved" } a, { State: "approved" } b] &&
            (a.Id == first && b.Id == second || a.Id == second && b.Id == first);
    }

    public Device[] Devices(bool approvedOnly = false) => database.Read(db => db.Select<DeviceRow>()
        .WhereIf(approvedOnly, d => d.State == "approved").OrderBy(d => d.Created).OrderBy(d => d.Id)
        .ToList()).Select(d => new Device(d.Id, d.Name, d.State, d.Created, d.Changed)).ToArray();
}
