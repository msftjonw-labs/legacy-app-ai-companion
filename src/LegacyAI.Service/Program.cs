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
