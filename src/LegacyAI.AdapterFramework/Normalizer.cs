using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using LegacyAI.Contracts;

namespace LegacyAI.AdapterFramework;

public sealed class RawData : Dictionary<string, List<Dictionary<string, string?>>>
{
    public Dictionary<string, IReadOnlyList<string>> Schemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset? PublishedAt { get; set; }
    public RawData() : base(StringComparer.OrdinalIgnoreCase) { }
}

public static class Normalizer
{
    public const int MaxRows = 10000;
    public const int MaxBytes = 16 * 1024 * 1024;
    private static readonly Dictionary<string, string[]> Required = new(StringComparer.OrdinalIgnoreCase)
    {
        ["reservations"] = ["id", "startsAt", "guests"],
        ["staffShifts"] = ["id", "startsAt", "endsAt", "role"],
        ["inventory"] = ["id", "name", "quantity", "unitsPerCover"],
        ["staffRequests"] = ["id", "employee", "kind", "status", "startsAt", "endsAt"]
    };

    public static void ValidateMappings(SourceDefinition source)
    {
        if (source.Mappings is null || source.Mappings.Count == 0)
            throw new AdapterException("mapping", "Discover the source and configure at least one entity mapping.");
        var entities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entity, mapping) in source.Mappings)
        {
            if (!entities.Add(entity) || !Required.TryGetValue(entity, out var required) ||
                mapping is null || mapping.Fields is null || string.IsNullOrWhiteSpace(mapping.Collection))
                throw new AdapterException("mapping", "Map supported operational entities to an existing collection.");
            if (mapping.Fields.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != mapping.Fields.Count)
                throw new AdapterException("mapping", "Canonical field names must be unique, ignoring case.");
            foreach (var field in required)
                if (!mapping.Fields.Any(pair => pair.Key.Equals(field, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(pair.Value)))
                    throw new AdapterException("mapping", $"Entity {entity} requires a mapping for {field}.");
        }
    }

    public static AdapterReadResult Normalize(SourceDefinition source, string adapterType, RawData data, string? previousToken)
    {
        ValidateMappings(source);
        var observed = DateTimeOffset.UtcNow;
        var correlation = Guid.NewGuid().ToString("N");
        var reservations = new List<Reservation>();
        var shifts = new List<StaffShift>();
        var inventory = new List<InventoryItem>();
        var requests = new List<StaffRequest>();
        foreach (var (entity, mapping) in source.Mappings)
        {
            if (!data.TryGetValue(mapping.Collection, out var rows))
                throw new AdapterException("mapping", $"Mapped collection for {entity} was not found. Discover the source and review mappings.");
            if (rows.Count > MaxRows) throw new AdapterException("row_limit", "Collection exceeds 10000 rows. Publish a bounded complete operational snapshot; truncated reconciliation is not accepted.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                string? Field(string name, bool optional = false)
                {
                    var column = mapping.Fields.FirstOrDefault(x => x.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
                    var value = column is null ? null : row.GetValueOrDefault(column);
                    if (value?.Length > 1024)
                        throw new AdapterException("invalid_data", $"Entity {entity} contains an oversized mapped {name} field (maximum 1024 characters).");
                    if (!optional && string.IsNullOrWhiteSpace(value))
                        throw new AdapterException("invalid_data", $"Entity {entity} has a missing or empty mapped {name} field.");
                    return value;
                }
                var id = Field("id")!;
                if (id.Length > 128)
                    throw new AdapterException("invalid_data", "Source IDs must be at most 128 characters.");
                if (!ids.Add(id)) throw new AdapterException("invalid_data", $"Entity {entity} contains duplicate IDs.");
                Provenance Origin(DateTimeOffset? eventTime) => new(source.ApplicationId, source.Id, id, eventTime,
                    source.TimeZone, observed, source.MappingVersion, correlation);
                if (entity.Equals("reservations", StringComparison.OrdinalIgnoreCase))
                {
                    var starts = Timestamp(Field("startsAt")!);
                    if (!int.TryParse(Field("guests"), NumberStyles.None, CultureInfo.InvariantCulture, out var guests) || guests is <= 0 or > 100000)
                        throw new AdapterException("invalid_data", "Reservation guests must be a positive integer no greater than 100000.");
                    var endText = Field("endsAt", true);
                    var ends = string.IsNullOrWhiteSpace(endText) ? (DateTimeOffset?)null : Timestamp(endText);
                    if (ends <= starts) throw new AdapterException("invalid_data", "Reservation endsAt must follow startsAt.");
                    reservations.Add(new(id, starts, guests, Field("menuItem", true), Origin(starts), ends));
                }
                else if (entity.Equals("staffShifts", StringComparison.OrdinalIgnoreCase))
                {
                    var starts = Timestamp(Field("startsAt")!);
                    var ends = Timestamp(Field("endsAt")!);
                    if (ends <= starts) throw new AdapterException("invalid_data", "Shift endsAt must be after startsAt, including next-day midnight.");
                    shifts.Add(new(id, starts, ends, Field("role")!, Origin(starts), Field("employee", true)));
                }
                else if (entity.Equals("staffRequests", StringComparison.OrdinalIgnoreCase))
                {
                    var starts = Timestamp(Field("startsAt")!);
                    var ends = Timestamp(Field("endsAt")!);
                    var kind = Field("kind")!.ToLowerInvariant();
                    var status = Field("status")!.ToLowerInvariant();
                    if (ends <= starts || kind is not ("leave" or "flexible") ||
                        status is not ("pending" or "approved" or "rejected"))
                        throw new AdapterException("invalid_data", "Staff requests require valid intervals, leave/flexible kind and pending/approved/rejected status.");
                    var proposedStart = Field("proposedStart", true);
                    var proposedEnd = Field("proposedEnd", true);
                    var changeStart = string.IsNullOrWhiteSpace(proposedStart) ? (DateTimeOffset?)null : Timestamp(proposedStart);
                    var changeEnd = string.IsNullOrWhiteSpace(proposedEnd) ? (DateTimeOffset?)null : Timestamp(proposedEnd);
                    var shiftId = Field("shiftId", true);
                    if (kind == "flexible" && (string.IsNullOrWhiteSpace(shiftId) ||
                        changeStart is null || changeEnd is null || changeEnd <= changeStart))
                        throw new AdapterException("invalid_data", "Flexible requests require a shift ID and a valid proposed interval.");
                    requests.Add(new(id, Field("employee")!, kind, status, starts, ends, Origin(starts),
                        shiftId, changeStart, changeEnd));
                }
                else
                {
                    var quantity = Number(Field("quantity")!);
                    var units = Number(Field("unitsPerCover")!);
                    if (quantity is < 0 or > 1000000000m || units is < 0 or > 1000000000m)
                        throw new AdapterException("invalid_data", "Inventory quantity and unitsPerCover must be explicit nonnegative values no greater than 1000000000.");
                    var dateText = Field("date", true);
                    var inventoryDate = string.IsNullOrWhiteSpace(dateText) ? (DateOnly?)null :
                        DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                            ? day : throw new AdapterException("invalid_data", "Inventory date must be yyyy-MM-dd.");
                    inventory.Add(new(id, Field("name")!, quantity, units, Origin(null), inventoryDate));
                }
            }
        }
        reservations.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        shifts.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        inventory.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        requests.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new
        {
            source.ApplicationId, source.Id, source.MappingVersion, source.TimeZone,
            AvailableEntities = source.Mappings.Keys.Order(StringComparer.OrdinalIgnoreCase),
            Reservations = reservations.Select(r => new { r.Id, StartsAt = r.StartsAt.ToUniversalTime(), r.Guests, r.MenuItem, r.EndsAt }),
            Shifts = shifts.Select(s => new { s.Id, StartsAt = s.StartsAt.ToUniversalTime(), EndsAt = s.EndsAt.ToUniversalTime(), s.Role, s.Employee }),
            Requests = requests.Select(r => new { r.Id, r.Employee, r.Kind, r.Status, r.StartsAt, r.EndsAt, r.ShiftId, r.ProposedStart, r.ProposedEnd }),
            Inventory = inventory.Select(i => new
            {
                i.Id, i.Name, i.Date,
                Quantity = i.Quantity.ToString("G29", CultureInfo.InvariantCulture),
                UnitsPerCover = i.UnitsPerCover.ToString("G29", CultureInfo.InvariantCulture)
            })
        });
        var token = Convert.ToHexString(SHA256.HashData(canonical));
        return new(new(source.ApplicationId, source.Id, data.PublishedAt ?? observed, token, reservations, shifts, inventory,
            AvailableEntities: source.Mappings.Keys.ToArray(), StaffRequests: requests), token != previousToken);
    }

    private static decimal Number(string value) =>
        decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            ? number : throw new AdapterException("invalid_data", "Mapped quantities must be explicit invariant decimal numbers.");

    private static DateTimeOffset Timestamp(string value)
    {
        if (!Regex.IsMatch(value, @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant) ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
            throw new AdapterException("invalid_data", "Timestamps must be ISO 8601 with seconds and an explicit Z or numeric offset.");
        return timestamp;
    }
}
