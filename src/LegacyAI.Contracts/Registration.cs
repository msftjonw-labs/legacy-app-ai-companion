namespace LegacyAI.Contracts;

public sealed record RegistrationPermission(string Path, string Kind, string Reason, bool RequiresWindowsAccess = false);
public sealed record RegistrationLog(DateTimeOffset Timestamp, string Operation, string Message);
public sealed record AppRegistration
{
    public string Id { get; init; } = "";
    public string InputPath { get; init; } = "";
    public string? Executable { get; init; }
    public string? DisplayName { get; init; }
    public string Status { get; init; } = "AwaitingAuthorization";
    public string Message { get; init; } = "";
    public RegistrationPermission? Permission { get; init; }
    public List<RegistrationPermission> RequestedScopes { get; init; } = [];
    public bool DiscoveryOnlyScope { get; init; }
    public List<string> DiscoveryFiles { get; init; } = [];
    public List<RegistrationPermission> GrantedScopes { get; init; } = [];
    public List<string> Candidates { get; init; } = [];
    public List<RegistrationLog> Logs { get; init; } = [];
    public string? SourcePath { get; init; }
    public SqlServerReference? SqlServer { get; init; }
    public string? Connector { get; init; }
    public SourceDefinition? Source { get; init; }
    public DateTimeOffset? LastReadAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}
