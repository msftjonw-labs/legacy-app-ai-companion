using LegacyAI.AdapterFramework;
using LegacyAI.Contracts;

namespace LegacyAI.Service;

public interface IAnalysisPlanner
{
    bool Ready { get; }
    Task<TabularPlan> PlanAsync(string question, TabularSchema schema, CancellationToken token);
}

public interface ITabularSource
{
    Task<TabularSchema> SchemaAsync(string id, CancellationToken token);
    Task<TabularSnapshot> TabularAsync(string id, TabularPlan plan, CancellationToken token);
}

public sealed class GeneralAnalysisService(ITabularSource source, IAnalysisPlanner planner)
{
    public async Task<TabularResult> AnalyzeAsync(string id, string question, CancellationToken token)
    {
        if (!Guid.TryParseExact(id, "N", out _) || string.IsNullOrWhiteSpace(question) || question.Length > 1000)
            throw new ArgumentException("Select a valid registration and enter a question of at most 1000 characters.");
        var schema = await source.SchemaAsync(id, token);
        if (schema.RegistrationId != id)
            throw new AdapterException("analysis_snapshot", "Schema belongs to a different registration.");
        var plan = await planner.PlanAsync(question, schema, token);
        _ = TabularAnalysis.Validate(plan, schema.Collections);
        if (!string.IsNullOrWhiteSpace(plan.Clarification))
            return new(id, question, "clarification_required", plan.Clarification, DateTimeOffset.UtcNow, null,
                plan, 0, 0, false, [], "Only schema discovery was requested; no selected record snapshot was fetched. Supply the missing meaning in your next question.");
        var snapshot = await source.TabularAsync(id, plan, token);
        return TabularAnalysis.Execute(question, schema, plan, snapshot);
    }
}
