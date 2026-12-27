using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using FreeSql;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace AwaConnect.Server;

// Only database.json and the incoming setup request use this type. Instance,
// backup and web response types intentionally contain no database credentials.
internal sealed record StorageSettings(string Driver, string Host = "", int Port = 0, string Database = "",
    string User = "", string Password = "", bool Tls = true)
{
    internal bool Local => Driver == "sqlite";
    public override string ToString() => Driver;

    internal void Validate()
    {
        if (Local) return;
        if (Driver is not ("mysql" or "mariadb" or "postgresql") || Port is < 1 or > 65535 ||
            Host is not { Length: >= 1 and <= 253 } || Uri.CheckHostName(Host) == UriHostNameType.Unknown ||
            Host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or ':' or '-')) ||
            Database is not { Length: >= 1 and <= 63 } ||
            Database.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) ||
            User is not { Length: >= 1 and <= 128 } || string.IsNullOrWhiteSpace(User) || User.Any(char.IsControl) ||
            Password is not { Length: >= 1 and <= 512 } || Password.Contains('\0'))
            throw new ArgumentException("数据库配置无效，请检查主机、端口、库名与登录信息");
        if (!Tls && !(IPAddress.TryParse(Host, out var ip) && IPAddress.IsLoopback(ip)))
            throw new ArgumentException("远程数据库连接必须校验 TLS 证书");
    }

    internal Func<DbConnection> Connections(string home, bool pooling)
    {
        Validate();
        if (Local)
        {
            var sqlite = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(home, "registry.sqlite"), Mode = SqliteOpenMode.ReadWrite,
                Pooling = pooling, DefaultTimeout = 5, ForeignKeys = true
            }.ToString();
            return () => new SqliteConnection(sqlite);
        }
        var ca = Tls ? Environment.GetEnvironmentVariable("AWA_DATABASE_CA") : null;
        if (Driver == "postgresql")
        {
            var pg = new NpgsqlConnectionStringBuilder
            {
                Host = Host, Port = Port, Database = Database, Username = User, Password = Password,
                SearchPath = "public", SslMode = Tls ? SslMode.VerifyFull : SslMode.Disable,
                GssEncryptionMode = GssEncryptionMode.Disable, Timeout = 5, CommandTimeout = 8,
                Pooling = pooling, MaxPoolSize = 24, IncludeErrorDetail = false, PersistSecurityInfo = false
            };
            if (!string.IsNullOrEmpty(ca)) pg.RootCertificate = ca;
            string connection = pg.ToString();
            return () => new NpgsqlConnection(connection);
        }
        var mysql = new MySqlConnectionStringBuilder
        {
            Server = Host, Port = (uint)Port, Database = Database, UserID = User, Password = Password,
            SslMode = Tls ? MySqlSslMode.VerifyFull : MySqlSslMode.Disabled,
            ConnectionTimeout = 5, DefaultCommandTimeout = 8, Pooling = pooling, MaximumPoolSize = 24,
            AllowLoadLocalInfile = false, PersistSecurityInfo = false,
            // MySQL 8 caching_sha2_password on a local, explicitly unencrypted connection.
            AllowPublicKeyRetrieval = !Tls
        };
        if (!string.IsNullOrEmpty(ca)) mysql.SslCa = ca;
        string mysqlConnection = mysql.ToString();
        return () => new MySqlConnection(mysqlConnection);
    }
}

internal sealed class DatabaseInUseException : Exception;

internal sealed class CenterDatabase : IDisposable
{
    private readonly Func<DbConnection> connect;
    internal string Driver { get; }
    private IFreeSql Orm { get; }
    private readonly Lock sqliteGate = new();
    internal SiteRow Site => Read(db => db.Select<SiteRow>().Where(s => s.Slot == 1).First())
        ?? throw new InvalidOperationException("缺少中心信息");

    // FreeSql constructs entities from their property metadata. Root the exact
    // models used by the program, and instantiate the providers statically.
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(PersonalAccountRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(PersonalMemberRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(PersonalStopRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(DeviceRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(InviteRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(AuditRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(AccessRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(LabelRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(SiteRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(SchemaTable))]
    internal CenterDatabase(string home, StorageSettings settings, bool pooling = true)
    {
        Driver = settings.Driver;
        connect = settings.Connections(home, pooling);
        Orm = Driver switch
        {
            "sqlite" => new FreeSql.Sqlite.SqliteProvider<IFreeSql>(null, null, connect),
            "postgresql" => new FreeSql.Custom.PostgreSQL.CustomPostgreSQLProvider<IFreeSql>(null, null, connect),
            _ => new FreeSql.MySql.MySqlProvider<IFreeSql>(null, null, connect)
        };
        if (Driver == "postgresql") Orm.SetDbProviderFactory(NpgsqlFactory.Instance);
        Orm.CodeFirst.IsAutoSyncStructure = false;
        Orm.CodeFirst.IsNoneCommandParameter = false;
        Orm.CodeFirst.IsGenerateCommandParameterWithLambda = true;
    }

    internal void CheckEmpty(StorageSettings settings)
    {
        if (settings.Local) return;
        var schema = Driver == "postgresql" ? "public" : settings.Database;
        if (Orm.Select<SchemaTable>().Where(t => t.Schema == schema).Any())
            throw new DatabaseInUseException();
    }

    internal void Initialize(StorageSettings settings, SiteRow site)
    {
        CheckEmpty(settings);
        if (settings.Local) Orm.Ado.ExecuteScalar("PRAGMA journal_mode=WAL");
        // Only provision an empty database. Never let an implicit schema diff
        // rebuild tables or touch unrelated data when the service starts.
        Orm.CodeFirst.SyncStructure<SiteRow>();
        Orm.Insert(site).NoneParameter(false).ExecuteAffrows();
        Orm.CodeFirst.SyncStructure(typeof(DeviceRow), typeof(InviteRow), typeof(AuditRow),
            typeof(AccessRow), typeof(LabelRow), typeof(PersonalAccountRow), typeof(PersonalMemberRow), typeof(PersonalStopRow));
        if (settings.Local) Orm.Ado.ExecuteNonQuery("PRAGMA user_version=2");
    }

    // Only add missing tables on an existing installation, while holding
    // the exclusive service lock. Do not run CodeFirst diffs on user data.
    internal void EnsurePersonal()
    {
        if (!Orm.DbFirst.ExistsTable("personal_account")) Orm.CodeFirst.SyncStructure<PersonalAccountRow>();
        if (!Orm.DbFirst.ExistsTable("personal_members")) Orm.CodeFirst.SyncStructure<PersonalMemberRow>();
        if (!Orm.DbFirst.ExistsTable("personal_stops")) Orm.CodeFirst.SyncStructure<PersonalStopRow>();
    }

    internal int SqliteVersion => Convert.ToInt32(Orm.Ado.ExecuteScalar("PRAGMA user_version"));

    internal void UpgradeSqlite(string fingerprint)
    {
        if (SqliteVersion != 1) return;
        foreach (string table in new[] { "devices", "invites", "audit" })
            if (!Orm.DbFirst.ExistsTable(table)) throw new InvalidOperationException("旧版数据库不完整");
        if (!Orm.DbFirst.ExistsTable("admin_access")) Orm.CodeFirst.SyncStructure<AccessRow>();
        if (!Orm.DbFirst.ExistsTable("device_labels")) Orm.CodeFirst.SyncStructure<LabelRow>();
        if (!Orm.DbFirst.ExistsTable("awa_site")) Orm.CodeFirst.SyncStructure<SiteRow>();
        if (!Orm.Select<SiteRow>().Any()) Orm.Insert(new SiteRow { Fingerprint = fingerprint }).NoneParameter(false).ExecuteAffrows();
        if (Site.Fingerprint != fingerprint) throw new InvalidOperationException("实例指纹不匹配");
        Orm.Ado.ExecuteNonQuery("PRAGMA user_version=2");
    }

    // The SQLite provider constructs commands through a shared prototype
    // connection. Its command list must not be mutated by simultaneous reads.
    // Materialize before returning. Never hold this lock across an await.
    internal T Read<T>(Func<IFreeSql,T> query)
    {
        if (Driver != "sqlite") return query(Orm);
        lock (sqliteGate) return query(Orm);
    }

    // Serialize changes across CLI and web requests using the same database
    // transaction as the protected reads. This also guards the 64-device limit.
    internal T Write<T>(Func<Changes,T> action)
    {
        if (Driver != "sqlite") return InTransaction(action);
        lock (sqliteGate) return InTransaction(action);
    }

    private T InTransaction<T>(Func<Changes,T> action)
    {
        using var connection = connect();
        connection.Open();
        using var tx = connection is SqliteConnection sqlite
            ? (DbTransaction)sqlite.BeginTransaction(deferred: false)
            : connection.BeginTransaction(IsolationLevel.ReadCommitted);
        var changes = new Changes(Orm, tx);
        if (Driver != "sqlite" && changes.Select<SiteRow>().Where(s => s.Slot == 1).ForUpdate().First() == null)
            throw new InvalidOperationException("缺少中心信息");
        var result = action(changes);
        tx.Commit();
        return result;
    }

    internal void Write(Action<Changes> action) => Write(c => { action(c); return 0; });

    internal sealed class Changes(IFreeSql orm, DbTransaction tx)
    {
        internal ISelect<T> Select<T>() where T : class => orm.Select<T>().WithTransaction(tx);
        internal IUpdate<T> Update<T>() where T : class => orm.Update<T>().WithTransaction(tx).NoneParameter(false);
        internal IDelete<T> Delete<T>() where T : class => orm.Delete<T>().WithTransaction(tx);
        internal void Insert<T>(T row) where T : class
        {
            if (orm.Insert(row).WithTransaction(tx).NoneParameter(false).ExecuteAffrows() != 1)
                throw new InvalidOperationException("写入数据库失败");
        }

        internal void Audit(string action, string id = "")
        {
            long now = Wire.Now;
            long next = (Select<AuditRow>().OrderByDescending(x => x.Sequence).First()?.Sequence ?? 0) + 1;
            Insert(new AuditRow { Sequence = next, At = now, Event = action, Subject = id[..Math.Min(id.Length, 12)] });
            long cutoff = now - 604800, oldest = next - 4096;
            Delete<AuditRow>().Where(x => x.Sequence <= oldest || x.At < cutoff).ExecuteAffrows();
        }
    }

    public void Dispose() => Orm.Dispose();
}
