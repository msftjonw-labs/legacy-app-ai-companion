using System.Globalization;
using LegacyAI.Contracts;

namespace LegacyAI.AdapterFramework;

public static class TabularAnalysis
{
    public static TabularPlan ParsePlan(string text)
    {
        if (text.Length > 8192) throw new AdapterException("analysis_plan", "Local model plan exceeds its response limit.");
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<TabularPlan>(text,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
                { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow }) ??
                throw new AdapterException("analysis_plan", "Local model returned an empty plan.");
        }
        catch (System.Text.Json.JsonException exception)
        { throw new AdapterException("analysis_plan", "Local model did not produce a valid constrained JSON plan. Retry or clarify the question; no data query was executed.", exception); }
    }

    public static string[] Validate(TabularPlan plan, IReadOnlyDictionary<string, IReadOnlyList<string>> schema)
    {
        if (plan.Collection is null || plan.Columns is null || plan.Filters is null || plan.Measures is null || plan.GroupBy is null ||
            plan.Limit is < 1 or > 100 || plan.Columns.Length > 16 || plan.Filters.Length > 8 ||
            plan.Measures.Length > 8 || plan.GroupBy.Length > 3 || plan.Clarification?.Length > 500)
            throw new AdapterException("analysis_plan", "Analysis plan exceeds supported bounds or contains missing fields.");
        if (!string.IsNullOrWhiteSpace(plan.Clarification))
        {
            if (plan.Collection.Length > 0 || plan.Columns.Length > 0 || plan.Filters.Length > 0 ||
                plan.Measures.Length > 0 || plan.GroupBy.Length > 0 || plan.OrderBy is not null)
                throw new AdapterException("analysis_plan", "A clarification must not also request data operations.");
            return [];
        }
        if (!schema.TryGetValue(plan.Collection, out var columns) || columns.Count == 0 ||
            columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Count)
            throw new AdapterException("analysis_plan", "Select one existing unambiguous collection. Cross-collection joins are not supported.");
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Field(string? name)
        {
            if (name is null || !columns.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new AdapterException("analysis_plan", "The plan references a column absent from the authorized schema.");
            selected.Add(name);
        }
        foreach (var column in plan.Columns.Concat(plan.GroupBy)) Field(column);
        foreach (var filter in plan.Filters)
        {
            if (filter is null || filter.Operation is not ("eq" or "ne" or "lt" or "le" or "gt" or "ge" or "contains" or "isNull" or "notNull"))
                throw new AdapterException("analysis_plan", "Unsupported filter operation.");
            Field(filter.Column);
            if (filter.Operation is "isNull" or "notNull")
            {
                if (filter.Value is not null || filter.OtherColumn is not null)
                    throw new AdapterException("analysis_plan", "Null filters do not accept a value.");
            }
            else
            {
                if ((filter.Value is null) == (filter.OtherColumn is null) || filter.Value?.Length > 1024)
                    throw new AdapterException("analysis_plan", "Filters require exactly one literal or column operand.");
                if (filter.OtherColumn is not null) Field(filter.OtherColumn);
            }
        }
        var outputs = new HashSet<string>(plan.GroupBy, StringComparer.OrdinalIgnoreCase);
        foreach (var measure in plan.Measures)
        {
            if (measure is null || string.IsNullOrWhiteSpace(measure.Name) || measure.Name.Length > 64 || !outputs.Add(measure.Name) ||
                measure.Operation is not ("count" or "sum" or "average" or "min" or "max"))
                throw new AdapterException("analysis_plan", "Measures require unique bounded names and a supported aggregate.");
            if (measure.Operation == "count")
            {
                if (measure.Column is not null || measure.FactorColumn is not null)
                    throw new AdapterException("analysis_plan", "Count counts rows and accepts no field operands.");
            }
            else { Field(measure.Column); if (measure.FactorColumn is not null) Field(measure.FactorColumn); }
        }
        if (plan.Measures.Length > 0 && plan.Columns.Length > 0 || plan.Measures.Length == 0 && plan.GroupBy.Length > 0 ||
            plan.Measures.Length == 0 && plan.Columns.Length == 0)
            throw new AdapterException("analysis_plan", "Choose either selected rows or aggregates with optional grouping.");
        if (plan.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Columns.Length ||
            plan.GroupBy.Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.GroupBy.Length)
            throw new AdapterException("analysis_plan", "Output columns must be unique.");
        if (plan.OrderBy is not null)
        {
            if (!(plan.Measures.Length > 0 ? outputs : new HashSet<string>(plan.Columns, StringComparer.OrdinalIgnoreCase)).Contains(plan.OrderBy))
                throw new AdapterException("analysis_plan", "Order by a selected output field.");
        }
        return selected.ToArray();
    }

    public static TabularResult Execute(string query, TabularSchema schema, TabularPlan plan, TabularSnapshot snapshot)
    {
        _ = Validate(plan, schema.Collections);
        if (schema.RegistrationId != snapshot.RegistrationId || snapshot.Rows.Count > Normalizer.MaxRows)
            throw new AdapterException("analysis_snapshot", "Source identity or complete snapshot row limit is invalid.");
        var matches = snapshot.Rows.Where(row => plan.Filters.All(filter => Matches(row, filter))).ToArray();
        var output = new List<Dictionary<string, string?>>();
        if (plan.Measures.Length == 0)
            output.AddRange(matches.Select(row => plan.Columns.ToDictionary(column => column, column => Value(row, column))));
        else
        {
            var groups = matches.GroupBy(row => System.Text.Json.JsonSerializer.Serialize(plan.GroupBy.Select(column => Value(row, column)).ToArray())).ToArray();
            if (plan.GroupBy.Length == 0 && groups.Length == 0)
                output.Add(Aggregate([], plan));
            foreach (var group in groups)
            {
                var row = Aggregate(group.ToArray(), plan);
                foreach (var column in plan.GroupBy) row[column] = Value(group.First(), column);
                output.Add(row);
            }
        }
        if (plan.OrderBy is not null)
        {
            var numeric = plan.Measures.Any(measure => measure.Name.Equals(plan.OrderBy, StringComparison.OrdinalIgnoreCase)) ||
                output.Where(row => Value(row, plan.OrderBy) is not null).All(row =>
                    decimal.TryParse(Value(row, plan.OrderBy), NumberStyles.Float, CultureInfo.InvariantCulture, out _));
            output.Sort((left, right) =>
            {
                var comparison = Compare(Value(left, plan.OrderBy), Value(right, plan.OrderBy), numeric);
                return plan.Descending ? -comparison : comparison;
            });
        }
        return new(schema.RegistrationId, query, "completed", null, DateTimeOffset.UtcNow, snapshot.ObservedAt, plan,
            snapshot.Rows.Count, matches.Length, output.Count > plan.Limit, output.Take(plan.Limit).ToArray(),
            $"Calculated from one complete authorized snapshot of {plan.Collection}. Filters are ANDed; count counts rows. Numeric aggregates reject missing/non-numeric values. No domain meanings, units, currency, or causal conclusions are inferred.");
    }

    private static Dictionary<string, string?> Aggregate(IReadOnlyList<Dictionary<string, string?>> rows, TabularPlan plan)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var measure in plan.Measures)
            {
                if (measure.Operation == "count") { result[measure.Name] = rows.Count.ToString(CultureInfo.InvariantCulture); continue; }
                var values = rows.Select(row => Number(Value(row, measure.Column!)) *
                    (measure.FactorColumn is null ? 1 : Number(Value(row, measure.FactorColumn)))).ToArray();
                decimal? value = values.Length == 0 ? null : measure.Operation switch
                {
                    "sum" => values.Sum(), "average" => values.Average(), "min" => values.Min(), "max" => values.Max(),
                    _ => throw new AdapterException("analysis_plan", "Unsupported aggregate.")
                };
                result[measure.Name] = value?.ToString(CultureInfo.InvariantCulture);
            }
            return result;
        }
        catch (OverflowException) { throw new AdapterException("analysis_data", "Numeric calculation exceeded decimal limits; no result was produced."); }
    }

    private static bool Matches(Dictionary<string, string?> row, TabularFilter filter)
    {
        var left = Value(row, filter.Column);
        if (filter.Operation == "isNull") return left is null;
        if (filter.Operation == "notNull") return left is not null;
        var right = filter.OtherColumn is null ? filter.Value : Value(row, filter.OtherColumn);
        if (left is null || right is null) return false;
        if (filter.Operation == "contains") return left.Contains(right, StringComparison.OrdinalIgnoreCase);
        var compared = Compare(left, right, filter.Operation is "lt" or "le" or "gt" or "ge");
        return filter.Operation switch { "eq" => compared == 0, "ne" => compared != 0, "lt" => compared < 0,
            "le" => compared <= 0, "gt" => compared > 0, "ge" => compared >= 0, _ => false };
    }

    private static int Compare(string? left, string? right, bool numeric)
    {
        if (left is null || right is null) return left is null ? right is null ? 0 : -1 : 1;
        if (numeric)
        {
            if (decimal.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) &&
                decimal.TryParse(right, NumberStyles.Float, CultureInfo.InvariantCulture, out var b)) return a.CompareTo(b);
            if (DateTimeOffset.TryParseExact(left, ["O", "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ssK"], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var first) &&
                DateTimeOffset.TryParseExact(right, ["O", "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ssK"], CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var second)) return first.CompareTo(second);
            throw new AdapterException("analysis_data", "Ordered filters require numeric or ISO date operands; field meanings are not guessed.");
        }
        return StringComparer.OrdinalIgnoreCase.Compare(left, right);
    }
    private static decimal Number(string? value) => decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
        ? number : throw new AdapterException("analysis_data", "Numeric measures require observed numeric values; missing values are not treated as zero.");
    private static string? Value(Dictionary<string, string?> row, string column)
    {
        var matches = row.Where(pair => pair.Key.Equals(column, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Value :
            throw new AdapterException("analysis_data", "A selected field is missing or ambiguous; no result was produced.");
    }
}
