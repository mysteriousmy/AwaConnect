using FreeSql.DataAnnotations;

namespace AwaConnect.Server;

// Explicit names keep existing SQLite registries readable and keep PostgreSQL
// identifiers lower case. Never serialize database entities as API responses.
[Table(Name = "devices")]
internal sealed class DeviceRow
{
    [Column(Name = "id", IsPrimary = true, StringLength = 64, IsNullable = false)] public string Id { get; set; } = "";
    [Column(Name = "name", StringLength = 128, IsNullable = false)] public string Name { get; set; } = "";
    [Column(Name = "state", StringLength = 12, IsNullable = false)] public string State { get; set; } = "";
    [Column(Name = "created")] public long Created { get; set; }
    [Column(Name = "changed")] public long Changed { get; set; }
}

[Table(Name = "invites")]
internal sealed class InviteRow
{
    [Column(Name = "digest", IsPrimary = true, StringLength = 64, IsNullable = false)] public string Digest { get; set; } = "";
    [Column(Name = "expires")] public long Expires { get; set; }
}

[Table(Name = "device_labels")]
internal sealed class LabelRow
{
    [Column(Name = "id", IsPrimary = true, StringLength = 64, IsNullable = false)] public string Id { get; set; } = "";
    [Column(Name = "category", StringLength = 32, IsNullable = false)] public string Category { get; set; } = "";
    [Column(Name = "note", StringLength = 120, IsNullable = false)] public string Note { get; set; } = "";
}

[Table(Name = "audit")]
internal sealed class AuditRow
{
    [Column(Name = "seq", IsPrimary = true)] public long Sequence { get; set; }
    [Column(Name = "at")] public long At { get; set; }
    [Column(Name = "event", StringLength = 32, IsNullable = false)] public string Event { get; set; } = "";
    [Column(Name = "subject", StringLength = 12, IsNullable = false)] public string Subject { get; set; } = "";
}

[Table(Name = "admin_access")]
internal sealed class AccessRow
{
    [Column(Name = "slot", IsPrimary = true)] public int Slot { get; set; } = 1;
    [Column(Name = "code", StringLength = 64, IsNullable = false)] public string Code { get; set; } = "";
    [Column(Name = "until")] public long Until { get; set; }
    [Column(Name = "session", StringLength = 64, IsNullable = false)] public string Session { get; set; } = "";
    [Column(Name = "expires")] public long Expires { get; set; }
}

[Table(Name = "awa_site")]
internal sealed class SiteRow
{
    [Column(Name = "slot", IsPrimary = true)] public int Slot { get; set; } = 1;
    [Column(Name = "version")] public int Version { get; set; } = 2;
    [Column(Name = "fingerprint", StringLength = 64, IsNullable = false)] public string Fingerprint { get; set; } = "";
    [Column(Name = "title", StringLength = 96, IsNullable = false)] public string Title { get; set; } = "AwaConnect";
    [Column(Name = "account", StringLength = 64, IsNullable = false)] public string Account { get; set; } = "";
    [Column(Name = "credential", StringLength = 180, IsNullable = false)] public string Credential { get; set; } = "";
}

// Setup only. Never pass this view to SyncStructure.
[Table(Name = "information_schema.tables", DisableSyncStructure = true)]
internal sealed class SchemaTable
{
    [Column(Name = "table_schema")] public string Schema { get; set; } = "";
}
