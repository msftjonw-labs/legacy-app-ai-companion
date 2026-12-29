namespace LegacyAI.Contracts;

public sealed record TabularSchema(string RegistrationId,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Collections);
public sealed record TabularFilter(string Column, string Operation, string? Value = null, string? OtherColumn = null);
public sealed record TabularMeasure(string Name, string Operation, string? Column = null, string? FactorColumn = null);
public sealed record TabularPlan
{
    public string Collection { get; init; } = "";
    public string[] Columns { get; init; } = [];
    public TabularFilter[] Filters { get; init; } = [];
    public TabularMeasure[] Measures { get; init; } = [];
    public string[] GroupBy { get; init; } = [];
    public string? OrderBy { get; init; }
    public bool Descending { get; init; }
    public int Limit { get; init; } = 50;
    public string? Clarification { get; init; }
}
public sealed record TabularSnapshot(string RegistrationId, DateTimeOffset ObservedAt,
    IReadOnlyList<Dictionary<string, string?>> Rows);
public sealed record TabularResult(string RegistrationId, string Query, string Status,
    string? Clarification, DateTimeOffset GeneratedAt, DateTimeOffset? ObservedAt, TabularPlan Plan,
    int SourceRows, int MatchingRows, bool DisplayTruncated,
    IReadOnlyList<Dictionary<string, string?>> Rows, string Evidence);
