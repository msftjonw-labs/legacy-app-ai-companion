namespace LegacyAI.Contracts;

public static class ContractVersion
{
    public const int Current = 1;
}

public sealed record Provenance(
    string ApplicationId, string AdapterId, string SourceId, DateTimeOffset? EventTimestamp,
    string TimeZone, DateTimeOffset ObservedAt, string MappingVersion, string CorrelationId,
    int SchemaVersion = ContractVersion.Current);

public sealed record Reservation(string Id, DateTimeOffset StartsAt, int Guests, string? MenuItem, Provenance Provenance,
    DateTimeOffset? EndsAt = null);
public sealed record StaffShift(string Id, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Role, Provenance Provenance,
    string? Employee = null);
public sealed record StaffRequest(string Id, string Employee, string Kind, string Status,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, Provenance Provenance, string? ShiftId = null,
    DateTimeOffset? ProposedStart = null, DateTimeOffset? ProposedEnd = null);
public sealed record InventoryItem(string Id, string Name, decimal Quantity, decimal UnitsPerCover, Provenance Provenance,
    DateOnly? Date = null);
public sealed record SourceSnapshot(
    string ApplicationId, string AdapterId, DateTimeOffset ObservedAt, string ChangeToken,
    IReadOnlyList<Reservation> Reservations, IReadOnlyList<StaffShift> StaffShifts,
    IReadOnlyList<InventoryItem> Inventory, int SchemaVersion = ContractVersion.Current,
    IReadOnlyList<string>? AvailableEntities = null, IReadOnlyList<StaffRequest>? StaffRequests = null);

public sealed record InventoryRisk(string Item, decimal Required, decimal Available, decimal Shortfall);
public sealed record TimeSlotContext(
    string ApplicationId, DateTimeOffset StartsAt, string TimeZone, int Reservations, int Covers,
    int StaffScheduled, int StaffRequired, int SeatingCapacity, IReadOnlyList<InventoryRisk> InventoryRisks,
    DateTimeOffset ObservedAt, string CorrelationId, int SchemaVersion = ContractVersion.Current,
    string AdapterId = "", string MappingVersion = "1", IReadOnlyList<string>? SourceRecordIds = null,
    string StaffObservationStatus = "observed", string InventoryObservationStatus = "observed",
    string Origin = "calculated", bool SourceRecordIdsTruncated = false);
public sealed record RuleFinding(string Code, string Severity, string Message, string Evidence, string Origin = "deterministic");
public sealed record Recommendation(
    string Id, TimeSlotContext Context, IReadOnlyList<RuleFinding> Findings,
    string State, string? Explanation, string ExplanationStatus, string ExplanationProvider,
    DateTimeOffset GeneratedAt, int SchemaVersion = ContractVersion.Current);

public sealed record RuleOptions
{
    public int CoversPerServer { get; init; } = 10;
    public int SeatingCapacity { get; init; } = 40;
    public int OpeningHour { get; init; } = 12;
    public int ClosingHour { get; init; } = 22;
}

public sealed record EntityMapping
{
    public string Collection { get; init; } = "";
    public Dictionary<string, string> Fields { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record SourceDefinition
{
    public int Version { get; init; } = ContractVersion.Current;
    public string Id { get; init; } = "";
    public string ApplicationId { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string AdapterType { get; init; } = "sqlite";
    public string? Path { get; init; }
    public string? Endpoint { get; init; }
    public string? BearerToken { get; init; }
    public string TimeZone { get; init; } = "Pacific Standard Time";
    public string MappingVersion { get; init; } = "1";
    public int PollSeconds { get; init; } = 5;
    public bool Enabled { get; init; }
    public Dictionary<string, EntityMapping> Mappings { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HttpSourceOptions Http { get; init; } = new();
    public SqlServerReference? SqlServer { get; init; }
    public RuleOptions Rules { get; init; } = new();
}

public sealed record SqlServerReference(
    string Server, string Database, string ConfigurationPath, string ConnectionName, bool IntegratedSecurity)
{
    public string Scope => $"sqlserver://{Uri.EscapeDataString(Server)}/{Uri.EscapeDataString(Database)}?authentication={(IntegratedSecurity ? "windows" : "sql-login")}";
}

public sealed record HttpSourceOptions
{
    public string? ItemsProperty { get; init; }
    public string? PageParameter { get; init; }
    public int FirstPage { get; init; } = 1;
    public int MaxPages { get; init; } = 10;
    public int TimeoutSeconds { get; init; } = 10;
}

public sealed record InferenceOptions
{
    public string Provider { get; init; } = "foundry-local";
    public string? Endpoint { get; init; } = "http://127.0.0.1:39839/v1/chat/completions";
    public string Model { get; init; } = "Phi-4-mini-instruct-generic-gpu:5";
    public string? ApiKey { get; init; }
    public int TimeoutSeconds { get; init; } = 10;
    public int MaxTokens { get; init; } = 256;
}

public sealed record ServiceSettings
{
    public int Version { get; init; } = ContractVersion.Current;
    public List<SourceDefinition> Sources { get; init; } = [];
    public InferenceOptions Inference { get; init; } = new();
    public int RetentionDays { get; init; } = 7;
    public string? WeekStart { get; init; }
}

public sealed record AdapterCapabilities(
    string AdapterType, IReadOnlyDictionary<string, IReadOnlyList<string>> Collections,
    IReadOnlyDictionary<string, EntityMapping> SuggestedMappings, string Consistency);
public sealed record AdapterHealth(bool Healthy, string Status, string Message, DateTimeOffset CheckedAt);
public sealed record AdapterReadResult(SourceSnapshot Snapshot, bool Changed);
public sealed record InferenceResult(string? Explanation, string Status, string Provider);

public interface ILegacyApplicationAdapter
{
    string Type { get; }
    Task<AdapterHealth> ValidateAsync(SourceDefinition source, CancellationToken cancellationToken);
    Task<AdapterCapabilities> DiscoverAsync(SourceDefinition source, CancellationToken cancellationToken);
    Task<AdapterReadResult> ReadAsync(SourceDefinition source, string? previousChangeToken, CancellationToken cancellationToken);
}

public interface IInferenceProvider
{
    Task<InferenceResult> ExplainAsync(TimeSlotContext context, IReadOnlyList<RuleFinding> findings, CancellationToken cancellationToken);
}

public sealed class AdapterException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
