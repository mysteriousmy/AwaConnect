using System.Security.Cryptography;
using System.Text.Json;

namespace AwaConnect.Server;

internal sealed record AuditItem(long At, string Event, string Subject);

internal sealed partial class Registry
{
    // Never create another runnable instance in the backup directory. A versioned
    // logical export includes neither bearer secrets nor resumable grants.
    private const int SnapshotLimit = 32 * 1024 * 1024;
    internal sealed record Snapshot(int Version, long Created, Instance Config, Device[] Devices,
        byte[] Control, byte[] ControlKey, byte[] Issuer, byte[] IssuerKey) : IDisposable
    {
        public string? Title { get; init; }
        public DeviceLabel[]? Labels { get; init; }
        public string[]? Personal { get; init; }
        public StopRequest[]? Stops { get; init; }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(ControlKey);
            CryptographicOperations.ZeroMemory(IssuerKey);
        }
    }

    internal FileStream AcquireServiceLock() => LockHome(Home);

    internal static FileStream LockHome(string home)
    {
        var options = new FileStreamOptions { Access = FileAccess.ReadWrite, Mode = FileMode.OpenOrCreate, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFiles.Owner;
        try { return new FileStream(Path.Combine(home, "service.lock"), options); }
        catch (IOException e) { throw new InvalidOperationException("实例正在运行或无法锁定目录", e); }
    }

    public async Task<string> BackupAsync(string destination, string? recipient, string age = "/usr/bin/age")
    {
        PrivateFiles.CreateDirectory(destination);
        if (Directory.EnumerateFileSystemEntries(destination).Any())
            throw new InvalidOperationException("备份目录必须为空");
        byte[] Read(string name) => File.ReadAllBytes(Path.Combine(Home, name));
        // Hold the same database transaction lock as registration and approval.
        // A pending personal applicant must never become an ordinary invitation
        // that can be approved without the device's code after recovery.
        var hasPersonal = database.Read(db => db.DbFirst.ExistsTable("personal_members"));
        using var image = database.Write(db =>
        {
            var people = hasPersonal ? db.Select<PersonalMemberRow>().ToList() : [];
            var pending = people.Where(m => m.Expires > 0).Select(m => m.Id).ToHashSet();
            var members = people.Where(m => m.Expires == 0).Select(m => m.Id).ToArray();
            var stops = hasPersonal ? db.Select<PersonalStopRow>().ToList()
                .Select(s => new StopRequest(s.Reference, s.Device, s.Mapping, s.Requested)).ToArray() : [];
            var devices = db.Select<DeviceRow>().OrderBy(d => d.Created).OrderBy(d => d.Id).ToList()
                .Where(d => !pending.Contains(d.Id)).Select(d => new Device(d.Id, d.Name, d.State, d.Created, d.Changed)).ToArray();
            return new Snapshot(members.Length > 0 ? 2 : 1, Wire.Now, Config, devices,
                Read("control.crt"), Read("control.pk8"), Read("devices.crt"), Read("devices.pk8"))
            {
                Labels = db.Select<LabelRow>().OrderBy(l => l.Id).ToList().Where(l => !pending.Contains(l.Id))
                    .Select(l => new DeviceLabel(l.Id, l.Category, l.Note)).ToArray(),
                Title = db.Select<SiteRow>().Where(s => s.Slot == 1).First().Title,
                Personal = members.Length > 0 ? members : null,
                Stops = stops.Length > 0 ? stops : null
            };
        });
        var bytes = JsonSerializer.SerializeToUtf8Bytes(image, Wire.Context.Snapshot);
        try
        {
            if (bytes.Length > SnapshotLimit) throw new InvalidOperationException("备份超出当前格式的大小限制");
            var output = recipient == null ? bytes : await Age.TransformAsync(age, recipient, bytes, decrypt: false);
            PrivateFiles.WriteNew(Path.Combine(destination, recipient == null ? "snapshot.json" : "snapshot.age"), output);
            return Convert.ToHexStringLower(SHA256.HashData(output));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static async Task<Registry> RestoreAsync(string home, string source, string expectedDigest,
        string? identity = null, string age = "/usr/bin/age", string? endpoint = null, string? listen = null,
        int? stunPort = null)
    {
        PrivateFiles.CheckDirectory(source);
        var file = new FileInfo(Path.Combine(source, identity == null ? "snapshot.json" : "snapshot.age"));
        PrivateFiles.CheckFile(file.FullName);
        if (!Wire.IsHex(expectedDigest, 64) || !file.Exists || file.LinkTarget != null ||
            file.Length is < 1 or > Age.EnvelopeLimit)
            throw new InvalidOperationException("需要备份目录与独立保存的 SHA-256 摘要");
        var bytes = File.ReadAllBytes(file.FullName);
        try
        {
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != expectedDigest)
                throw new InvalidOperationException("备份校验不一致，未执行恢复");
            if (identity != null)
                bytes = await Age.TransformAsync(age, identity, bytes, decrypt: true);
            if (bytes.Length > SnapshotLimit) throw new InvalidOperationException("备份超出当前格式的大小限制");
            using var image = JsonSerializer.Deserialize(bytes, Wire.Context.Snapshot);
            if (image is not { Version: 1 or 2, Config: not null, Devices: not null,
                    Control: { Length: > 0 }, ControlKey: { Length: > 0 },
                    Issuer: { Length: > 0 }, IssuerKey: { Length: > 0 } })
                throw new InvalidOperationException("备份格式不兼容");
            if (image.Title != null) Owner.ValidateTitle(image.Title);
            var original = Validate(image.Config);
            var target = endpoint == null ? original : EndpointOrigin(endpoint);
            // A shared TCP/UDP port follows the new endpoint. A dedicated or
            // disabled UDP port remains unchanged unless explicitly overridden.
            var updated = image.Config with
            {
                Endpoint = endpoint == null ? image.Config.Endpoint : target.AbsoluteUri.TrimEnd('/'),
                Listen = listen ?? image.Config.Listen,
                StunPort = stunPort ?? (image.Config.StunPort == original.Port ? target.Port : image.Config.StunPort)
            };
            return Create(home, updated, image);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void LoadSnapshot(CenterDatabase database, Snapshot snapshot) => database.Write(db =>
    {
        foreach (var item in snapshot.Devices)
        {
            if (!Wire.IsHex(item.Id, 64) || !Wire.NameAllowed(item.Name) ||
                item.State is not ("approved" or "pending" or "denied" or "revoked"))
                throw new InvalidOperationException("备份中存在无效设备");
            db.Insert(new DeviceRow
            {
                Id = item.Id, Name = item.Name, State = item.State == "approved" ? "pending" : item.State,
                Created = item.Created, Changed = Wire.Now
            });
        }
        var members = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in snapshot.Personal ?? [])
        {
            if (snapshot.Version < 2 || !Wire.IsHex(id,64) || !members.Add(id) || members.Count > 64 ||
                !snapshot.Devices.Any(d => d.Id == id && d.State is "approved" or "pending"))
                throw new InvalidOperationException("个人设备备份无效");
            // No reusable account credential, manager role or personal challenge.
            // An administrator must verify each original device fingerprint.
            db.Insert(new PersonalMemberRow { Id = id });
        }
        foreach (var s in snapshot.Stops ?? [])
        {
            if (s == null || !members.Contains(s.Device) || !Wire.IsHex(s.Mapping,32) || !Wire.IsHex(s.Reference,32) ||
                s.Requested <= 0 || s.Requested > snapshot.Created)
                throw new InvalidOperationException("待停止的共享记录无效");
            db.Insert(new PersonalStopRow { Reference = s.Reference, Device = s.Device, Mapping = s.Mapping, Requested = s.Requested });
        }
        foreach (var label in snapshot.Labels ?? [])
            if (label is null || !PutLabel(db, label)) throw new InvalidOperationException("设备备注无效");
        db.Audit("restore");
    });

    public AuditItem[] History(int limit = 4096)
    {
        long cutoff = Wire.Now - 604800;
        return database.Read(db => db.Select<AuditRow>().Where(row => row.At >= cutoff)
            .OrderByDescending(row => row.Sequence).Limit(Math.Clamp(limit, 1, 4096))
            .ToList()).Select(row => new AuditItem(row.At, row.Event, row.Subject)).ToArray();
    }
}
