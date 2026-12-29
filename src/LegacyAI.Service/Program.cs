using LegacyAI.Contracts;
using LegacyAI.AdapterFramework;
using LegacyAI.Service;

if (args.Length == 1 && args[0] == "--prepare-model")
{
    await FoundryProvisioner.PrepareAsync();
    return;
}
if (args.Length == 2 && args[0] == "--limit-model-context")
{
    FoundryProvisioner.LimitContext(args[1]);
    return;
}
if (args.Length == 1 && args[0] == "--verify-embedded-model")
{
    using var model = new EmbeddedFoundry(Microsoft.Extensions.Logging.Abstractions.NullLogger<EmbeddedFoundry>.Instance);
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    await model.StartAsync(timeout.Token);
    await model.WaitReadyAsync(timeout.Token);
    var result = await model.ExplainAsync([
        new("staffing_shortfall", "red", "Insufficient staff.", "Verified deterministic finding."),
        new("capacity_exceeded", "red", "Insufficient seating.", "Verified deterministic finding.")], timeout.Token);
    if (result.Status != "available" || string.IsNullOrWhiteSpace(result.Explanation))
        throw new InvalidOperationException("Embedded Phi verification failed: " + result.Status);
    Console.WriteLine("PASS: Offline-capable baked Phi explanation: " + result.Explanation);
    await model.StopAsync(timeout.Token);
    return;
}
if (args.Length == 1 && args[0] == "--verify-tabular-model")
{
    using var model = new EmbeddedFoundry(Microsoft.Extensions.Logging.Abstractions.NullLogger<EmbeddedFoundry>.Instance);
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    await model.StartAsync(timeout.Token);
    await model.WaitReadyAsync(timeout.Token);
    var schema = new TabularSchema("fixture", new Dictionary<string, IReadOnlyList<string>>
        { ["Products"] = new[] { "Name", "Quantity", "Price", "Threshold" } });
    var plan = await model.PlanAsync("Count all rows in Products. Name the row count Total.", schema, timeout.Token);
    Console.WriteLine("Fixture analysis plan: " + System.Text.Json.JsonSerializer.Serialize(plan));
    var snapshot = new TabularSnapshot("fixture", DateTimeOffset.UtcNow,
        [new() { ["Name"] = "A", ["Quantity"] = "2", ["Price"] = "3.5", ["Threshold"] = "3" },
         new() { ["Name"] = "B", ["Quantity"] = "12", ["Price"] = "1.5", ["Threshold"] = "2" }]);
    var result = TabularAnalysis.Execute("Count Products", schema, plan, snapshot);
    if (plan.Measures.Length != 1 || plan.Measures[0].Operation != "count" || plan.Filters.Length != 0 ||
        result.Rows.Single().Values.Single() != "2")
        throw new InvalidOperationException("Real Phi did not produce the required validated row-count plan.");
    Console.WriteLine("PASS: Real local Phi planned a generic collection count; deterministic executor returned two rows.");
    plan = await model.PlanAsync("From Products list Name and Quantity where Quantity is less than Threshold. Do not aggregate.", schema, timeout.Token);
    result = TabularAnalysis.Execute("List below threshold", schema, plan, snapshot);
    if (plan.Measures.Length != 0 || result.Rows.Count != 1 || result.Rows[0].GetValueOrDefault("Name") != "A")
        throw new InvalidOperationException("Real Phi did not produce the required validated column-comparison plan.");
    Console.WriteLine("PASS: Real local Phi planned a generic column comparison; deterministic executor selected A.");
    plan = await model.PlanAsync("From Products sum Quantity multiplied by Price across all rows. Name the output Total. No grouping or filters.", schema, timeout.Token);
    result = TabularAnalysis.Execute("Sum field products", schema, plan, snapshot);
    if (plan.Measures.Length != 1 || result.Rows.Count != 1 ||
        !decimal.TryParse(result.Rows[0].Values.Single(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var total) || total != 25)
        throw new InvalidOperationException("Real Phi did not produce the required validated field-product sum.");
    Console.WriteLine("PASS: Real local Phi planned a generic field-product sum; deterministic executor returned 25.");
    plan = await model.PlanAsync("Report business profit for Products. The business meaning of Price and the profit calculation have not been defined.", schema, timeout.Token);
    _ = TabularAnalysis.Validate(plan, schema.Collections);
    if (string.IsNullOrWhiteSpace(plan.Clarification))
        throw new InvalidOperationException("Real Phi did not request clarification for undefined business semantics.");
    Console.WriteLine("PASS: Real local Phi requested clarification instead of inventing business profit semantics.");
    await model.StopAsync(timeout.Token);
    return;
}
if (Environment.GetEnvironmentVariable("LEGACYAI_INTEGRATED") == "true")
{
    var integrated = IntegratedApplication.Build(args);
    integrated.Run();
    return;
}
var app = ServiceApplication.Build(args, services =>
{
    services.AddSingleton<ILegacyApplicationAdapter, LegacyAI.Adapters.SQLite.SqliteAdapter>();
    services.AddSingleton<ILegacyApplicationAdapter, LegacyAI.Adapters.File.FileAdapter>();
    services.AddSingleton<ILegacyApplicationAdapter>(provider =>
        new LegacyAI.Adapters.Http.HttpAdapter(provider.GetRequiredService<SourceAuthorization>()));
});
app.Run();
