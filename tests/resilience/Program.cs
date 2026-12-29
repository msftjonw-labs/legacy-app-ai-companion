using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using LegacyAI.AdapterFramework;
using LegacyAI.Contracts;
using LegacyAI.Service;
using LegacyAI.Tests;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static LegacyAI.Tests.TestSuite;

using var directory = new TemporaryDirectory();
var data = Path.Combine(directory.Path, "data");
Directory.CreateDirectory(data);
var sourcePath = Path.Combine(data, "restaurant.json");
var adminKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
Environment.SetEnvironmentVariable("LEGACYAI_ADMIN_KEY", adminKey);
Environment.SetEnvironmentVariable("LEGACYAI_CONFIG_KEY", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
Environment.SetEnvironmentVariable("LEGACYAI_STATE", Path.Combine(directory.Path, "state"));
Environment.SetEnvironmentVariable("LEGACYAI_ALLOWED_ROOTS", data);
Environment.SetEnvironmentVariable("LEGACYAI_ALLOWED_HTTP_ORIGINS", "http://localhost:11337");
Environment.SetEnvironmentVariable("LEGACYAI_ALLOWED_MODEL_ORIGINS", "http://127.0.0.1:1");
var fixtureDate = "2026-12-25T18:00:00-08:00";
async Task WriteSource(int covers)
{
    var temporary = sourcePath + ".tmp";
    await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new
    {
        Reservations = new[] { new { Id = "1", StartsAt = fixtureDate, Guests = covers, MenuItem = "Steak" } },
        StaffShifts = Enumerable.Range(1, 3).Select(i => new { Id = i.ToString(), StartsAt = "2026-12-25T16:00:00-08:00", EndsAt = "2026-12-26T00:00:00-08:00", Role = "server" }),
        InventoryItems = new[] { new { Id = "1", Name = "Steak", Quantity = 20, UnitsPerCover = .5m } }
    }));
    File.Move(temporary, sourcePath, true);
}
SourceDefinition Source(string id = "restaurant") => new()
{
    Id = id, ApplicationId = id, AdapterType = "file", Path = sourcePath, PollSeconds = 2, Enabled = true,
    Mappings = new()
    {
        ["reservations"] = new() { Collection = "Reservations", Fields = new() { ["id"] = "Id", ["startsAt"] = "StartsAt", ["guests"] = "Guests", ["menuItem"] = "MenuItem" } },
        ["staffShifts"] = new() { Collection = "StaffShifts", Fields = new() { ["id"] = "Id", ["startsAt"] = "StartsAt", ["endsAt"] = "EndsAt", ["role"] = "Role" } },
        ["inventory"] = new() { Collection = "InventoryItems", Fields = new() { ["id"] = "Id", ["name"] = "Name", ["quantity"] = "Quantity", ["unitsPerCover"] = "UnitsPerCover" } }
    }
};
var serveFixture = args.Contains("--serve");
WebApplication Build() => ServiceApplication.Build(
    ["--urls", "http://127.0.0.1:0", "--contentRoot", AppContext.BaseDirectory, "--Logging:LogLevel:Default", "Warning"],
    services =>
    {
        if (!serveFixture) services.Replace(ServiceDescriptor.Singleton<IServer, InProcessServer>());
        services.AddSingleton<ILegacyApplicationAdapter, LegacyAI.Adapters.File.FileAdapter>();
        services.AddSingleton<ILegacyApplicationAdapter>(provider =>
            new LegacyAI.Adapters.Http.HttpAdapter(provider.GetRequiredService<SourceAuthorization>()));
    });
HttpClient Client(WebApplication application)
{
    var server = (InProcessServer)application.Services.GetRequiredService<IServer>();
    var client = new HttpClient(server, disposeHandler: false) { BaseAddress = new Uri("http://127.0.0.1") };
    client.DefaultRequestHeaders.Add("X-LegacyAI-Key", adminKey);
    return client;
}
async Task<IReadOnlyList<SourceAnalysis>> WaitFor(HttpClient client, Func<IReadOnlyList<SourceAnalysis>, bool> predicate)
{
    var until = DateTime.UtcNow.AddSeconds(15);
    do
    {
        var result = await client.GetFromJsonAsync<List<SourceAnalysis>>("/api/recommendations", SettingsStore.Json) ?? [];
        if (predicate(result)) return result;
        await Task.Delay(150);
    } while (DateTime.UtcNow < until);
    throw new InvalidOperationException("Timed out waiting for expected source analysis.");
}
Recommendation Active(SourceAnalysis analysis) => analysis.Recommendations.Single(r => r.Context.StartsAt.ToString("yyyy-MM-ddTHH:mm") == "2026-12-25T18:00");
await WriteSource(34);
var suite = new TestSuite();
var app = Build();
if (serveFixture)
{
    await app.Services.GetRequiredService<SettingsStore>().UpdateAsync(s => s with
    {
        WeekStart = "2026-12-21", Sources = [Source()]
    }, default);
    try
    {
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        Console.WriteLine("TEMPORARY FILE-ADAPTER TEST FIXTURE ONLY (not a SQLite/Windows-container demo). " + address);
        Console.WriteLine("Temporary administrator key: " + adminKey);
        await app.WaitForShutdownAsync();
    }
    finally { await app.DisposeAsync(); }
    return 0;
}
await app.StartAsync();
var client = Client(app);
try
{
    await suite.Run("Real ASP.NET pipeline authentication and static dashboard (in-process; no network-binding claim)", async () =>
    {
        using var anonymous = new HttpClient((InProcessServer)app.Services.GetRequiredService<IServer>(), disposeHandler: false) { BaseAddress = client.BaseAddress };
        Check((await anonymous.GetAsync("/api/config")).StatusCode == HttpStatusCode.Unauthorized, "API must be authenticated.");
        Check(client.BaseAddress!.Host == "127.0.0.1", "Host binding must be loopback.");
        var dashboard = await anonymous.GetStringAsync("/");
        Check(dashboard.Contains("Authorized source setup"), "Actual dashboard should be served.");
        Check((await anonymous.GetAsync("/health/ready")).IsSuccessStatusCode, "Readiness endpoint.");
    });
    await suite.Run("Wizard discover, preview and authorized source enable", async () =>
    {
        var definition = Source();
        using var discovery = await client.PostAsJsonAsync("/api/sources/discover", definition, SettingsStore.Json);
        Check(discovery.IsSuccessStatusCode, await discovery.Content.ReadAsStringAsync());
        var capabilities = await discovery.Content.ReadFromJsonAsync<AdapterCapabilities>(SettingsStore.Json);
        Check(capabilities?.SuggestedMappings["reservations"].Fields["guests"] == "Guests", "Suggestions must use inspected source columns.");
        using var preview = await client.PostAsJsonAsync("/api/sources/preview", definition, SettingsStore.Json);
        Check(preview.IsSuccessStatusCode && (await preview.Content.ReadAsStringAsync()).Contains("\"guests\":34"), "Normalized preview.");
        (await client.PutAsJsonAsync("/api/calendar", new { date = "2026-12-25" })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync("/api/retention", new { days = 3 })).EnsureSuccessStatusCode();
        using var invalidRetention = await client.PutAsJsonAsync("/api/retention", new { days = 0 });
        Check(invalidRetention.StatusCode == HttpStatusCode.BadRequest, "Retention bounds must be enforced.");
        (await client.PutAsJsonAsync("/api/sources/restaurant", definition, SettingsStore.Json)).EnsureSuccessStatusCode();
        var results = await WaitFor(client, s => s.Count == 1 && s[0].Status == "healthy" && s[0].Recommendations.Count > 0);
        Check(Active(results[0]).Context.Covers == 34, "Observed baseline.");
    });
    await suite.Run("Atomic reservation change updates actual dashboard API with exact shortfall", async () =>
    {
        await WriteSource(42);
        var results = await WaitFor(client, s => s.Count > 0 && s[0].Recommendations.Count > 0 && Active(s[0]).Context.Covers == 42);
        var slot = Active(results[0]);
        Check(slot.Context.StaffRequired == 5 && slot.Context.StaffScheduled == 3 && slot.Context.InventoryRisks.Single().Shortfall == 1, "Derived actual evidence.");
    });
    await suite.Run("Multiple independent applications share one service", async () =>
    {
        (await client.PutAsJsonAsync("/api/sources/second-app", Source("second-app"), SettingsStore.Json)).EnsureSuccessStatusCode();
        var results = await WaitFor(client, s => s.Count == 2 && s.All(a => a.Status == "healthy" && a.Recommendations.Count == 70));
        Check(results.Select(s => s.ApplicationId).Distinct().Count() == 2, "Independent identity.");
    });
    await suite.Run("Unauthorized path and unsupported surface rejected with actionable errors", async () =>
    {
        using var denied = await client.PostAsJsonAsync("/api/sources/preview", Source() with { Path = Path.Combine(directory.Path, "outside.json") }, SettingsStore.Json);
        Check(denied.StatusCode == HttpStatusCode.BadRequest, "Unauthorized path.");
        using var unsupported = await client.PostAsJsonAsync("/api/sources/discover", Source() with { AdapterType = "process-memory" }, SettingsStore.Json);
        Check(unsupported.StatusCode == HttpStatusCode.BadRequest && (await unsupported.Content.ReadAsStringAsync()).Contains("unsupported_adapter"), "Unsupported surface.");
        using var cloud = await client.PutAsJsonAsync("/api/inference", new InferenceOptions
        { Endpoint = "https://example.com/v1/chat/completions" }, SettingsStore.Json);
        Check(cloud.StatusCode == HttpStatusCode.BadRequest, "Public model URLs must be rejected, never used as a fallback.");
    });
    await suite.Run("Malformed data preserves stale evidence and recovers on valid replacement", async () =>
    {
        await File.WriteAllTextAsync(sourcePath, "{\"Reservations\":[");
        var errors = await WaitFor(client, s => s.Count == 2 && s.All(a => a.Status == "error"));
        Check(errors.All(s => Active(s).Context.Covers == 42), "Preserve last known evidence as stale.");
        await WriteSource(42);
        await WaitFor(client, s => s.Count == 2 && s.All(a => a.Status == "healthy"));
    });
    await suite.Run("Disabled model endpoint does not remove deterministic findings", async () =>
    {
        (await client.PutAsJsonAsync("/api/inference", new InferenceOptions
        { Provider = "openai-compatible", Endpoint = "http://127.0.0.1:1/v1/chat/completions", TimeoutSeconds = 1 }, SettingsStore.Json)).EnsureSuccessStatusCode();
        var results = await WaitFor(client, s => s.Count == 2 && s.All(a => a.Recommendations.Count > 0 && Active(a).ExplanationStatus.StartsWith("unavailable")));
        Check(results.All(s => Active(s).Findings.Any(f => f.Code == "staffing_shortfall")), "Rules must remain authoritative.");
    });
    await suite.Run("Service outage and restart reconcile missed source changes and retain settings", async () =>
    {
        await app.StopAsync(); await app.DisposeAsync(); client.Dispose();
        await WriteSource(50);
        Check(File.Exists(sourcePath), "Source writer remains operational without service.");
        app = Build(); await app.StartAsync(); client = Client(app);
        var results = await WaitFor(client, s => s.Count == 2 && s.All(a => a.Status == "healthy" && a.Recommendations.Count > 0 && Active(a).Context.Covers == 50));
        Check(results.All(s => Active(s).Context.InventoryRisks.Single().Shortfall == 5), "Full reconciliation after downtime.");
        Check((await client.GetStringAsync("/api/config")).Contains("\"provider\":\"openai-compatible\""), "Settings persist.");
    });
    await suite.Run("Key-free companion startup accepts local requests and rejects cross-site permission requests", async () =>
    {
        var previousAdmin = Environment.GetEnvironmentVariable("LEGACYAI_ADMIN_KEY");
        var previousEndpoint = Environment.GetEnvironmentVariable("LEGACYAI_DATA_ENDPOINT");
        var previousData = Environment.GetEnvironmentVariable("LEGACYAI_DATA_KEY");
        Environment.SetEnvironmentVariable("LEGACYAI_ADMIN_KEY", null);
        Environment.SetEnvironmentVariable("LEGACYAI_DATA_ENDPOINT", "http://127.0.0.1:5091/snapshot");
        Environment.SetEnvironmentVariable("LEGACYAI_DATA_KEY", adminKey);
        try
        {
            await using var local = IntegratedApplication.Build(
                ["--contentRoot", AppContext.BaseDirectory, "--Logging:LogLevel:Default", "Warning"],
                services =>
                {
                    services.Replace(ServiceDescriptor.Singleton<IServer, InProcessServer>());
                    services.RemoveAll<IHostedService>();
                    services.Replace(ServiceDescriptor.Singleton<IAnalysisPlanner, GeneralFixturePlanner>());
                    services.Replace(ServiceDescriptor.Singleton<ITabularSource, GeneralFixtureSource>());
                });
            await local.StartAsync();
            try
            {
                using var anonymous = new HttpClient((InProcessServer)local.Services.GetRequiredService<IServer>(), disposeHandler: false)
                    { BaseAddress = new Uri("http://127.0.0.1") };
                Check((await anonymous.GetAsync("/api/analysis/capabilities")).IsSuccessStatusCode, "No administrator key or authentication header should be needed.");
                var companion = await anonymous.GetStringAsync("/companion/index.html");
                Check(companion.Contains("<h2>Ask a question</h2>") && companion.Contains("Registered application") &&
                    companion.Contains("Ask your question") && companion.Contains(">Submit</button>") && companion.Contains("<div id=\"answer\" hidden><h3>Answer</h3>") &&
                    companion.Contains("<h2>App registration</h2>") && companion.Contains("id=\"registrations\" hidden") &&
                    companion.Contains(">Logs</button>") && companion.Contains("id=\"registration-logs\" hidden") &&
                    companion.Contains(">Start</button>") && !companion.Contains(">Validate</button>") && !companion.Contains("id=\"resume\"") &&
                    !companion.Contains("id=\"approval-application\"") && companion.Contains(">Refresh</button>") &&
                    companion.Contains("id=\"remove-dialog\"") && companion.Contains("id=\"remove-target\" required") &&
                    companion.Contains("<button id=\"remove-confirm\" type=\"submit\">Remove</button><button id=\"remove-cancel\" type=\"button\">Cancel</button>") &&
                    companion.Contains("<dialog id=\"approval-dialog\" aria-labelledby=\"approval-title\">") &&
                    companion.Contains("id=\"approval-scopes\"") && companion.Contains("id=\"approval-error\" role=\"alert\"") &&
                    companion.Contains("id=\"approval-close\" type=\"button\">Close</button>") &&
                    !companion.Contains("id=\"source-path\"") && companion.Contains("Clicking Start permits read-only metadata") &&
                    companion.IndexOf("id=\"refresh\"", StringComparison.Ordinal) < companion.IndexOf("id=\"remove\"", StringComparison.Ordinal) &&
                    companion.IndexOf("id=\"application\"", StringComparison.Ordinal) < companion.IndexOf("id=\"refresh\"", StringComparison.Ordinal) &&
                    companion.Contains("title=\"Create a registration") && companion.Contains("title=\"Reload saved registrations"),
                    "Companion should serve the simplified general operation-analysis interface.");
                Check(!companion.Contains("Local service") && !companion.Contains("id=\"key\"") && !companion.Contains("type=\"date\"") &&
                    !companion.Contains("Daily inventory") && !companion.Contains("Risks and evidence") && !companion.Contains("RestaurantLegacyApp.exe") &&
                    !companion.Contains("The legacy app stays independent.") && !companion.Contains("Operation analysis") && !companion.Contains("Analysis result"),
                    "Service controls, calendar inputs and restaurant-specific interface fields should be absent.");
                Check(companion.IndexOf("id=\"logs\"", StringComparison.Ordinal) > companion.IndexOf("<dialog id=\"approval-dialog\"", StringComparison.Ordinal) &&
                    companion.IndexOf("id=\"registration-logs\"", StringComparison.Ordinal) > companion.IndexOf("<dialog id=\"approval-dialog\"", StringComparison.Ordinal) &&
                    companion.IndexOf("id=\"approval-authorize\"", StringComparison.Ordinal) < companion.IndexOf("id=\"approval-resolve\"", StringComparison.Ordinal) &&
                    companion.IndexOf("id=\"approval-resolve\"", StringComparison.Ordinal) < companion.IndexOf("id=\"logs\"", StringComparison.Ordinal) &&
                    companion.IndexOf("id=\"logs\"", StringComparison.Ordinal) < companion.IndexOf("id=\"approval-close\"", StringComparison.Ordinal),
                    "Logs and log content belong inside the app-registration popup, not the main page.");
                using var sameOrigin = new HttpRequestMessage(HttpMethod.Get, "/api/analysis/capabilities");
                sameOrigin.Headers.Add("Origin", "http://127.0.0.1");
                Check((await anonymous.SendAsync(sameOrigin)).IsSuccessStatusCode, "Same-origin browser requests should work.");
                var generic = await anonymous.PostAsJsonAsync("/api/analysis", new
                {
                    version = 1, applicationId = "general", registrationId = "12345678901234567890123456789012",
                    query = "Count rows in Assets"
                });
                Check(generic.IsSuccessStatusCode, "Generic API accepts non-restaurant questions without a date.");
                var genericResult = await generic.Content.ReadFromJsonAsync<TabularResult>();
                Check(genericResult?.Rows.Single()["Count"] == "2" && genericResult.Status == "completed",
                    "Actual API returns deterministic generic results with evidence, not restaurant alerts.");
                generic = await anonymous.PostAsJsonAsync("/api/analysis", new
                {
                    version = 1, applicationId = "general", registrationId = "12345678901234567890123456789012",
                    query = "Unknown meaning"
                });
                genericResult = await generic.Content.ReadFromJsonAsync<TabularResult>();
                Check(genericResult?.Status == "clarification_required" && genericResult.ObservedAt is null,
                    "Generic API exposes clarification distinctly from completed analysis.");
                foreach (var origin in new[] { "https://example.com", "null" })
                {
                    using var foreign = new HttpRequestMessage(HttpMethod.Post, "/api/registrations/083e4eead7a642c18be0573e6391227b/authorize");
                    foreign.Headers.Add("Origin", origin);
                    Check((await anonymous.SendAsync(foreign)).StatusCode == HttpStatusCode.Forbidden, "Foreign or opaque origins must not authorize source access.");
                }
                using var foreignResolve = new HttpRequestMessage(HttpMethod.Post, "/api/registrations/083e4eead7a642c18be0573e6391227b/resolve");
                foreignResolve.Headers.Add("Origin", "https://example.com");
                Check((await anonymous.SendAsync(foreignResolve)).StatusCode == HttpStatusCode.Forbidden, "Foreign pages must not trigger resolution reads or state repairs.");
                using var invalidResolve = await anonymous.PostAsJsonAsync("/api/registrations/not-an-id/resolve", new { });
                Check(invalidResolve.StatusCode == HttpStatusCode.BadRequest, "Resolve rejects invalid IDs before contacting the bridge.");
                using var crossSite = new HttpRequestMessage(HttpMethod.Get, "/api/registrations");
                crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
                Check((await anonymous.SendAsync(crossSite)).StatusCode == HttpStatusCode.Forbidden, "Cross-site fetches must be rejected even without Origin.");
                foreach (var route in new[] { "/api/registrations", "/api/registrations/083e4eead7a642c18be0573e6391227b" })
                {
                    using var foreignDelete = new HttpRequestMessage(HttpMethod.Delete, route);
                    foreignDelete.Headers.Add("Origin", "https://example.com");
                    Check((await anonymous.SendAsync(foreignDelete)).StatusCode == HttpStatusCode.Forbidden,
                        "Cross-origin requests must not remove one or all registrations.");
                }
                using var invalidDelete = await anonymous.DeleteAsync("/api/registrations/not-a-registration-id");
                Check(invalidDelete.StatusCode == HttpStatusCode.BadRequest, "Removal rejects malformed IDs before contacting the bridge.");
            }
            finally { await local.StopAsync(); }
        }
        finally
        {
            Environment.SetEnvironmentVariable("LEGACYAI_ADMIN_KEY", previousAdmin);
            Environment.SetEnvironmentVariable("LEGACYAI_DATA_ENDPOINT", previousEndpoint);
            Environment.SetEnvironmentVariable("LEGACYAI_DATA_KEY", previousData);
        }
    });
}
finally
{
    client.Dispose();
    await app.StopAsync(); await app.DisposeAsync();
}
return suite.Finish();

sealed class GeneralFixturePlanner : IAnalysisPlanner
{
    public bool Ready => true;
    public Task<TabularPlan> PlanAsync(string question, TabularSchema schema, CancellationToken token) => Task.FromResult(
        question == "Unknown meaning" ? new TabularPlan { Clarification = "Which field meaning should be used?" } :
            new TabularPlan { Collection = "Assets", Measures = [new("Count", "count")] });
}
sealed class GeneralFixtureSource : ITabularSource
{
    public Task<TabularSchema> SchemaAsync(string id, CancellationToken token) => Task.FromResult(
        new TabularSchema(id, new Dictionary<string, IReadOnlyList<string>> { ["Assets"] = new[] { "Id" } }));
    public Task<TabularSnapshot> TabularAsync(string id, TabularPlan plan, CancellationToken token) => Task.FromResult(
        new TabularSnapshot(id, DateTimeOffset.UtcNow, [new() { ["Id"] = "a" }, new() { ["Id"] = "b" }]));
}
