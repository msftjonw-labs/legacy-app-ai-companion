using System.Globalization;
using LegacyAI.Contracts;

namespace LegacyAI.BusinessRules;

public sealed class RestaurantRules
{
    public IReadOnlyList<Recommendation> Evaluate(SourceSnapshot snapshot, DateOnly monday, string timeZone, RuleOptions options)
    {
        if (options.CoversPerServer is < 1 or > 1000 || options.SeatingCapacity is < 1 or > 100000)
            throw new ArgumentOutOfRangeException(nameof(options), "Staffing ratio and seating capacity must be positive bounded quantities.");
        if (options.OpeningHour < 0 || options.ClosingHour > 24 || options.OpeningHour >= options.ClosingHour)
            throw new ArgumentOutOfRangeException(nameof(options), "Business hours must be a valid same-day interval.");
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        bool Available(string entity) => snapshot.AvailableEntities is null || snapshot.AvailableEntities.Contains(entity, StringComparer.OrdinalIgnoreCase);
        if (!Available("reservations"))
            throw new AdapterException("unsupported_schema", "Restaurant analysis requires an authorized reservations mapping. Configure it or supply a supported operational export.");
        var staffKnown = Available("staffShifts");
        var requests = snapshot.StaffRequests ?? [];
        if (staffKnown && requests.Any(r => r.Status != "rejected") &&
            snapshot.StaffShifts.Any(s => string.IsNullOrWhiteSpace(s.Employee)))
            throw new AdapterException("invalid_data", "Staff-request analysis requires employee identity on every mapped scheduled shift.");
        var effectiveShifts = snapshot.StaffShifts.ToArray();
        foreach (var request in requests.Where(r => r.Kind == "flexible" && r.Status != "rejected"))
            if (request.ProposedStart is null || request.ProposedEnd is null || request.ProposedEnd <= request.ProposedStart ||
                !effectiveShifts.Any(s => s.Id == request.ShiftId &&
                    string.Equals(s.Employee, request.Employee, StringComparison.OrdinalIgnoreCase)))
                throw new AdapterException("invalid_data", "Flexible requests must identify the employee's shift and a valid proposed interval.");
        foreach (var group in requests.Where(r => r.Kind == "flexible" && r.Status == "approved").GroupBy(r => r.ShiftId))
        {
            if (group.Count() != 1) throw new AdapterException("invalid_data", "Multiple approved changes target the same shift; resolve the conflicting requests.");
            var request = group.Single();
            var index = Array.FindIndex(effectiveShifts, s => s.Id == request.ShiftId &&
                string.Equals(s.Employee, request.Employee, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || request.ProposedStart is null || request.ProposedEnd is null)
                throw new AdapterException("invalid_data", "Approved flexible request does not identify an employee's existing shift.");
            effectiveShifts[index] = effectiveShifts[index] with { StartsAt = request.ProposedStart.Value, EndsAt = request.ProposedEnd.Value };
        }
        var results = new List<Recommendation>();
        for (var day = 0; day < 7; day++)
        for (var hour = options.OpeningHour; hour < options.ClosingHour; hour++)
        {
            var local = monday.AddDays(day).ToDateTime(TimeOnly.MinValue).AddHours(hour);
            if (zone.IsInvalidTime(local))
                throw new ArgumentException("Selected calendar contains an invalid local time.");
            var start = new DateTimeOffset(local, zone.GetUtcOffset(local));
            var reservations = snapshot.Reservations.Where(r => r.EndsAt is { } end
                ? r.StartsAt < start.AddHours(1) && end > start
                : r.StartsAt >= start && r.StartsAt < start.AddHours(1)).ToArray();
            var covers = checked(reservations.Sum(r => r.Guests));
            bool Affected(StaffShift shift, StaffRequest request) =>
                string.Equals(shift.Employee, request.Employee, StringComparison.OrdinalIgnoreCase) &&
                request.StartsAt < start.AddHours(1) && request.EndsAt > start;
            var shifts = effectiveShifts.Where(s => s.Role.Equals("server", StringComparison.OrdinalIgnoreCase) &&
                s.StartsAt <= start && s.EndsAt >= start.AddHours(1) &&
                !requests.Any(r => r.Kind == "leave" && r.Status == "approved" && Affected(s, r))).ToArray();
            var staff = shifts.Length;
            var required = (int)Math.Ceiling((decimal)covers / options.CoversPerServer);
            var inventory = snapshot.Inventory.Where(i => i.Date is null || i.Date == DateOnly.FromDateTime(local)).ToArray();
            var inventoryKnown = Available("inventory") && inventory.Length > 0;
            var risks = inventory.Select(i => new InventoryRisk(i.Name, covers * i.UnitsPerCover, i.Quantity,
                    Math.Max(0, covers * i.UnitsPerCover - i.Quantity)))
                .Where(i => i.Shortfall > 0).ToArray();
            var correlation = Guid.NewGuid().ToString("N");
            var sourceIds = reservations.Select(r => "reservations:" + r.Id)
                .Concat(shifts.Select(s => "staffShifts:" + s.Id))
                .Concat(requests.Where(r => r.StartsAt < start.AddHours(1) && r.EndsAt > start).Select(r => "staffRequests:" + r.Id))
                .Concat(covers > 0 ? inventory.Select(i => "inventory:" + i.Id) : [])
                .Take(101).ToArray();
            var context = new TimeSlotContext(snapshot.ApplicationId, start, timeZone, reservations.Length, covers,
                staff, required, options.SeatingCapacity, risks, snapshot.ObservedAt, correlation,
                AdapterId: snapshot.AdapterId,
                MappingVersion: snapshot.Reservations.FirstOrDefault()?.Provenance.MappingVersion ?? "unknown",
                SourceRecordIds: sourceIds.Take(100).ToArray(),
                StaffObservationStatus: staffKnown ? "observed" : "unknown",
                InventoryObservationStatus: inventoryKnown ? "observed" : "unknown",
                SourceRecordIdsTruncated: sourceIds.Length > 100);
            var findings = new List<RuleFinding>();
            if (covers > 0 && !inventoryKnown)
                findings.Add(new("inventory_unknown", "yellow", "Inventory availability is unknown.",
                    "No normalized inventory records are available; missing stock is not assumed to be sufficient."));
            if (covers > 0 && !staffKnown)
                findings.Add(new("staffing_unknown", "yellow", "Scheduled staffing is unknown.",
                    "No staffShifts mapping is configured. Missing staffing data is not assumed to be zero scheduled staff."));
            if (staffKnown && staff < required)
                findings.Add(new("staffing_shortfall", "red", $"{required - staff} additional server(s) needed.",
                    $"{covers} covers; {staff} servers scheduled; {required} required at one per {options.CoversPerServer} covers."));
            var potentiallyUnavailable = shifts.Where(s => requests.Any(r => r.Status == "pending" &&
                (r.Kind == "leave" && Affected(s, r) ||
                 r.Kind == "flexible" && r.ShiftId == s.Id && Affected(s, r) &&
                 (r.ProposedStart > start || r.ProposedEnd < start.AddHours(1))))).ToArray();
            if (staffKnown && potentiallyUnavailable.Length > 0 && staff - potentiallyUnavailable.Length < required)
                findings.Add(new("staffing_pending_requests", "yellow", "Pending staff requests could reduce coverage.",
                    $"{staff} currently available; {potentiallyUnavailable.Length} could become unavailable if pending requests are approved; {required} required. Pending requests are not approved leave."));
            if (covers > options.SeatingCapacity)
                findings.Add(new("capacity_exceeded", "red", "Reservations exceed seating capacity.",
                    $"{covers} covers against {options.SeatingCapacity} seats."));
            foreach (var risk in risks)
                findings.Add(new("inventory_shortfall", "red", $"{risk.Item} may be insufficient.",
                    FormattableString.Invariant($"{risk.Required} units needed; {risk.Available} available; shortfall {risk.Shortfall}.")));
            if (staffKnown && covers > 0 && staff == required && required > 0)
                findings.Add(new("staffing_no_buffer", "yellow", "Staffing meets the minimum with no buffer.",
                    $"{staff} servers scheduled; {required} required."));
            results.Add(new($"{snapshot.AdapterId}:{start.ToString("O", CultureInfo.InvariantCulture)}", context, findings,
                findings.Any(f => f.Severity == "red") ? "red" : findings.Count > 0 ? "yellow" : "green",
                null, "not_requested", "none", DateTimeOffset.UtcNow));
        }
        return results;
    }

    public static DateOnly WeekOf(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
}
