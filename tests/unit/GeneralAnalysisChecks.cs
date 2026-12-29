using LegacyAI.AdapterFramework;
using LegacyAI.Contracts;
using LegacyAI.Service;
using LegacyAI.Tests;
using static LegacyAI.Tests.TestSuite;

internal static class GeneralAnalysisChecks
{
    public static async Task Run(TestSuite suite)
    {
        const string id = "12345678901234567890123456789012";
        var schema = new TabularSchema(id, new Dictionary<string, IReadOnlyList<string>>
            { ["Products"] = new[] { "Name", "Quantity", "Price", "Threshold", "Category" } });
        var snapshot = new TabularSnapshot(id, DateTimeOffset.UtcNow,
        [
            new() { ["Name"] = "A", ["Quantity"] = "2", ["Price"] = "3.5", ["Threshold"] = "3", ["Category"] = "Food" },
            new() { ["Name"] = "B", ["Quantity"] = "12", ["Price"] = "1.5", ["Threshold"] = "2", ["Category"] = "Food" },
            new() { ["Name"] = "C", ["Quantity"] = "0", ["Price"] = "4", ["Threshold"] = "1", ["Category"] = "Other" }
        ]);
        await suite.Run("General analysis calculates inventory-like data without application profiles", () =>
        {
            var plan = new TabularPlan { Collection = "Products", Measures =
                [new("RecordedValue", "sum", "Quantity", "Price"), new("Records", "count")], GroupBy = ["Category"] };
            var result = TabularAnalysis.Execute("Sum Quantity times Price by Category", schema, plan, snapshot);
            Check(result.MatchingRows == 3 && result.Rows[0]["RecordedValue"] == "25.0" &&
                result.Rows[0]["Records"] == "2" && result.Rows[1]["RecordedValue"] == "0", "Grouped calculations use observed records.");
            plan = new() { Collection = "Products", Columns = ["Name", "Quantity"],
                Filters = [new("Quantity", "lt", OtherColumn: "Threshold")] };
            result = TabularAnalysis.Execute("List Quantity below Threshold", schema, plan, snapshot);
            Check(result.Rows.Select(row => row["Name"]).SequenceEqual(new[] { "A", "C" }), "Column comparisons need no domain profile.");
            result = TabularAnalysis.Execute("Sort Quantity descending", schema,
                plan with { Filters = [], OrderBy = "Quantity", Descending = true }, snapshot);
            Check(result.Rows.Select(row => row["Name"]).SequenceEqual(new[] { "B", "A", "C" }), "Numeric fields sort by value, not lexical order.");
            var dates = new TabularSchema(id, new Dictionary<string, IReadOnlyList<string>> { ["Events"] = new[] { "Date" } });
            result = TabularAnalysis.Execute("Dates before December 26", dates,
                new() { Collection = "Events", Columns = ["Date"], Filters = [new("Date", "lt", "2026-12-26")] },
                new(id, snapshot.ObservedAt, [new() { ["Date"] = "2026-12-25" }, new() { ["Date"] = "2026-12-27" }]));
            Check(result.Rows.Single()["Date"] == "2026-12-25", "Explicit ISO date bounds are executable without domain profiles.");
        });
        await suite.Run("General analysis rejects unsupported plans, invented fields and missing quantities", () =>
        {
            var invalid = new[]
            {
                new TabularPlan { Collection = "Other", Columns = ["Name"] },
                new TabularPlan { Collection = "Products", Columns = ["Invented"] },
                new TabularPlan { Collection = "Products", Measures = [new("Forecast", "forecast", "Quantity")] },
                new TabularPlan { Collection = "Products", Columns = ["Name"], Limit = 101 },
                new TabularPlan { Collection = "Products", Columns = ["Name"], Filters = [new("Quantity", "lt")] },
                new TabularPlan { Collection = "Products", Columns = ["Name"], Clarification = "Which price?" }
            };
            foreach (var plan in invalid) Check(Throws<AdapterException>(() => TabularAnalysis.Validate(plan, schema.Collections)).Code == "analysis_plan",
                "Invalid operations fail before reading.");
            var sum = new TabularPlan { Collection = "Products", Measures = [new("Total", "sum", "Quantity")] };
            var missing = snapshot with { Rows = [new() { ["Quantity"] = null }] };
            Check(Throws<AdapterException>(() => TabularAnalysis.Execute("sum", schema, sum, missing)).Code == "analysis_data",
                "Null quantities never become zero.");
            var overflow = snapshot with { Rows = [new() { ["Quantity"] = decimal.MaxValue.ToString(), ["Price"] = "2" }] };
            Check(Throws<AdapterException>(() => TabularAnalysis.Execute("value", schema,
                sum with { Measures = [new("Total", "sum", "Quantity", "Price")] }, overflow)).Code == "analysis_data", "Overflow is explicit.");
        });
        await suite.Run("General analysis uses full data before display limits and handles empty aggregates", () =>
        {
            var plan = new TabularPlan { Collection = "Products", Columns = ["Name"], Limit = 1 };
            var result = TabularAnalysis.Execute("list", schema, plan, snapshot);
            Check(result.SourceRows == 3 && result.MatchingRows == 3 && result.Rows.Count == 1 && result.DisplayTruncated,
                "Display truncation never masquerades as complete source analysis.");
            var empty = snapshot with { Rows = [] };
            plan = new() { Collection = "Products", Measures = [new("Count", "count"), new("Sum", "sum", "Quantity")] };
            result = TabularAnalysis.Execute("count", schema, plan, empty);
            Check(result.Rows.Single()["Count"] == "0" && result.Rows.Single()["Sum"] is null, "Empty sums are unknown, not fabricated zero.");
            Check(Throws<AdapterException>(() => TabularAnalysis.Execute("list", schema, plan,
                snapshot with { RegistrationId = "other" })).Code == "analysis_snapshot", "Source identity is checked.");
        });
        await suite.Run("General planner requires strict JSON and clarifications do not read records", async () =>
        {
            foreach (var text in new[] { "SELECT * FROM Products", "{\"sql\":\"DELETE FROM Products\"}", "null" })
                Check(Throws<AdapterException>(() => TabularAnalysis.ParsePlan(text)).Code == "analysis_plan", "Unconstrained model output is rejected.");
            var source = new Source(schema, snapshot);
            var plan = TabularAnalysis.ParsePlan("{\"clarification\":\"Does Price mean selling price or purchase cost?\"}");
            var result = await new GeneralAnalysisService(source, new Planner(plan)).AnalyzeAsync(id, "What is inventory value?", default);
            Check(result.Status == "clarification_required" && source.Reads == 0 && result.ObservedAt is null,
                "Unknown semantics ask for clarification without an operational read.");
            plan = new() { Collection = "Products", Measures = [new("Count", "count")] };
            result = await new GeneralAnalysisService(source, new Planner(plan)).AnalyzeAsync(id, "Count products", default);
            Check(result.Status == "completed" && result.Rows.Single()["Count"] == "3" && source.Reads == 1,
                "Validated plans calculate from the selected authorized source.");
        });
    }
    private sealed class Planner(TabularPlan plan) : IAnalysisPlanner
    {
        public bool Ready => true;
        public Task<TabularPlan> PlanAsync(string question, TabularSchema schema, CancellationToken token) => Task.FromResult(plan);
    }
    private sealed class Source(TabularSchema schema, TabularSnapshot snapshot) : ITabularSource
    {
        public int Reads { get; private set; }
        public Task<TabularSchema> SchemaAsync(string id, CancellationToken token) => Task.FromResult(schema);
        public Task<TabularSnapshot> TabularAsync(string id, TabularPlan plan, CancellationToken token) { Reads++; return Task.FromResult(snapshot); }
    }
}
