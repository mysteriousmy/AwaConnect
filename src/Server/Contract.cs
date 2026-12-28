using System.Text.Json;
using System.Text.Json.Serialization;

namespace AwaConnect.Server;

internal sealed record Instance(string Endpoint, string Listen, int StunPort, bool Relay, int LeaseSeconds)
{
    // These defaults also apply to earlier instance files and snapshots.
    public int MaxRelays { get; init; } = 128;
    public int RelayMbps { get; init; }
    public long RelayBytes { get; init; } = 64L * 1024 * 1024 * 1024;
    // Missing in old descriptors and backups. Only new installations opt in by default.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int QuicPort { get; init; }
    [JsonIgnore] internal Uri Address => new(Endpoint);
}

internal sealed record Invitation(int Version, string Endpoint, string Root, string Token, long Expires);
internal sealed record EnrollmentRequest(string Token, string Name, string Csr);
internal sealed record EnrollmentResponse(string Id, string Issuer, string Certificate, long Expires);
internal sealed record Device(string Id, string Name, string State, long Created, long Changed);
internal sealed record Member(string Id, string Name, bool Online);
internal sealed record Failure(string Code);
internal sealed record Signal(string Op)
{
    public string? Sid { get; init; }
    public string? Peer { get; init; }
    public string? Mapping { get; init; }
    public long? Revision { get; init; }
    public string? Protocol { get; init; }
    public string? Mode { get; init; }
    public string[]? Candidates { get; init; }
    public string[]? Tcp { get; init; }
    public string? Proof { get; init; }
    public string? Signature { get; init; }
    public int? Days { get; init; }
    public string? Carrier { get; init; }
    public int? QuicPort { get; init; }
    public string? Code { get; init; }
    public long? Until { get; init; }
    public string? Nonce { get; init; }
    public int? StunPort { get; init; }
    public int? StunAltPort { get; init; }
    public int? Traversal { get; init; }
    public int? RetryAfterMs { get; init; }
    public int? Round { get; init; }
    public string[]? Nonces { get; init; }
    public ushort[]? Ports { get; init; }
    public string? NatProfile { get; init; }
    public bool? Relay { get; init; }
    public Member[]? Devices { get; init; }
}

internal static class Wire
{
    public const string Version = "awaconnect.v1";
    public static ServerJson Context => ServerJson.Default;
    public static JsonSerializerOptions Json => Context.Options;

    // HTTP onboarding, the control socket, and saved configuration must
    // interpret the same input identically. v1 extensions require negotiation.
    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        var wire = Json;
        options.DefaultIgnoreCondition = wire.DefaultIgnoreCondition;
        options.MaxDepth = wire.MaxDepth;
        options.PropertyNameCaseInsensitive = wire.PropertyNameCaseInsensitive;
        options.PropertyNamingPolicy = wire.PropertyNamingPolicy;
        options.AllowDuplicateProperties = wire.AllowDuplicateProperties;
        options.NumberHandling = wire.NumberHandling;
        options.UnmappedMemberHandling = wire.UnmappedMemberHandling;
        options.RespectNullableAnnotations = wire.RespectNullableAnnotations;
        options.RespectRequiredConstructorParameters = wire.RespectRequiredConstructorParameters;
        return options;
    }
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public static bool IsHex(string? text, int digits) => WireFormat.IsHex(text, digits);
    public static bool NameAllowed(string? name) => WireFormat.NameAllowed(name);
}

internal sealed record ServerInfo(Instance Config, string Fingerprint, DateTime HttpsExpires);
internal sealed record CancellationCount(int Canceled);

// Keep the strict wire options in the generated context so its Signal writer
// is eligible for fast-path serialization in both CoreCLR and NativeAOT.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, NumberHandling = JsonNumberHandling.Strict,
    PropertyNameCaseInsensitive = false, MaxDepth = 8, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ListenerInfo))]
[JsonSerializable(typeof(FirewallStatus))]
[JsonSerializable(typeof(PersonalLogin))]
[JsonSerializable(typeof(PersonalAccount))]
[JsonSerializable(typeof(LoginReceipt))]
[JsonSerializable(typeof(CenterCard))]
[JsonSerializable(typeof(DeviceReview))]
[JsonSerializable(typeof(ManagerChange))]
[JsonSerializable(typeof(TransferCode))]
[JsonSerializable(typeof(TransferProof))]
[JsonSerializable(typeof(TransferReceipt))]
[JsonSerializable(typeof(SharedReport))]
[JsonSerializable(typeof(ShareStop))]
[JsonSerializable(typeof(PersonalSync))]
[JsonSerializable(typeof(PersonalView))]
[JsonSerializable(typeof(EnrollmentRequest))]
[JsonSerializable(typeof(EnrollmentResponse))]
[JsonSerializable(typeof(Signal), GenerationMode = JsonSourceGenerationMode.Metadata | JsonSourceGenerationMode.Serialization)]
[JsonSerializable(typeof(Member[]), GenerationMode = JsonSourceGenerationMode.Metadata | JsonSourceGenerationMode.Serialization)]
[JsonSerializable(typeof(Invitation))]
[JsonSerializable(typeof(Failure))]
[JsonSerializable(typeof(Registry.Snapshot))]
[JsonSerializable(typeof(AuditItem[]))]
[JsonSerializable(typeof(Device[]))]
[JsonSerializable(typeof(Instance))]
[JsonSerializable(typeof(ServerInfo))]
[JsonSerializable(typeof(CancellationCount))]
[JsonSerializable(typeof(Installation))]
[JsonSerializable(typeof(StorageTest))]
[JsonSerializable(typeof(OwnerChange))]
[JsonSerializable(typeof(SiteInfo))]
[JsonSerializable(typeof(StorageSettings))]
[JsonSerializable(typeof(AdminLogin))]
[JsonSerializable(typeof(AdminSession))]
[JsonSerializable(typeof(DeviceChange))]
[JsonSerializable(typeof(NewInvite))]
[JsonSerializable(typeof(RelayLimits))]
[JsonSerializable(typeof(QuicChange))]
[JsonSerializable(typeof(StopRelay))]
[JsonSerializable(typeof(AdminView))]
[JsonSerializable(typeof(DeviceLabel))]
internal partial class ServerJson : JsonSerializerContext;
