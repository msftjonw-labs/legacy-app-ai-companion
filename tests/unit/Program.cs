using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LegacyAI.BusinessRules;
using LegacyAI.AdapterFramework;
using LegacyAI.Contracts;
using LegacyAI.Inference;
using LegacyAI.Service;
using LegacyAI.Tests;
using static LegacyAI.Tests.TestSuite;

var suite = new TestSuite();
var rules = new RestaurantRules();
var date = new DateTimeOffset(2026, 12, 25, 18, 0, 0, TimeSpan.FromHours(-8));
var provenance = new Provenance("restaurant", "snapshot", "1", date, "Pacific Standard Time", date, "1", "test-correlation");
SourceSnapshot Snapshot(int covers = 34, int staff = 3, decimal stock = 20) => new("restaurant", "snapshot", date, "stable",
    [new("r1", date, covers, "Steak", provenance)],
    Enumerable.Range(1, staff).Select(i => new StaffShift($"s{i}", date.AddHours(-2), date.AddHours(6), "server", provenance)).ToArray(),
    [new("i1", "Steak", stock, .5m, provenance)]);
Recommendation Slot(SourceSnapshot snapshot) => rules.Evaluate(snapshot, new(2026, 12, 21), "Pacific Standard Time", new()).Single(r => r.Context.StartsAt == date);
await suite.Run("Seed baseline is actual calculated 34 covers and four required", () =>
{
    var slot = Slot(Snapshot());
    Check(slot.Context.Covers == 34 && slot.Context.StaffScheduled == 3 && slot.Context.StaffRequired == 4, "Baseline mismatch.");
    Check(slot.Context.InventoryRisks.Count == 0, "Baseline stock sufficient.");
});
await suite.Run("Eight new guests cause exact staffing and steak shortfalls", () =>
{
    var slot = Slot(Snapshot(42));
    Check(slot.Context.StaffRequired == 5 && slot.Context.StaffRequired - slot.Context.StaffScheduled == 2, "Staffing must derive from covers.");
    Check(slot.Context.InventoryRisks.Single().Shortfall == 1m && slot.Context.InventoryRisks.Single().Required == 21m, "Inventory must derive from covers.");
    Check(slot.Findings.Any(f => f.Code == "capacity_exceeded") && slot.State == "red", "Capacity must be checked.");
});
await suite.Run("Staffing rounds up exactly at ratio boundaries", () =>
{
    Check(Slot(Snapshot(40, 4)).Context.StaffRequired == 4, "Exact ratio.");
    Check(Slot(Snapshot(41, 4)).Context.StaffRequired == 5, "Rounded ratio.");
    Check(Slot(Snapshot(40, 4)).State == "yellow", "No buffer is yellow.");
});
SourceSnapshot Holiday(string status = "approved", string kind = "leave") => Snapshot(42) with
{
    StaffShifts = Enumerable.Range(1, 3).Select(i =>
        new StaffShift($"s{i}", date.AddHours(-2), date.AddHours(6), "server", provenance, $"Server {i}")).ToArray(),
    StaffRequests = [new("request1", "Server 1", kind, status, date.AddHours(-2), date.AddHours(6), provenance,
        kind == "flexible" ? "s1" : null, kind == "flexible" ? date.AddHours(2) : null,
        kind == "flexible" ? date.AddHours(6) : null)]
};
await suite.Run("Approved leave reduces actual coverage while pending and rejected leave do not", () =>
{
    var approved = Slot(Holiday());
    Check(approved.Context.StaffScheduled == 2 && approved.Context.StaffRequired == 5 &&
        approved.Findings.Single(f => f.Code == "staffing_shortfall").Message.StartsWith("3 "), "Approved leave must remove actual coverage.");
    var pending = Slot(Holiday("pending"));
    Check(pending.Context.StaffScheduled == 3 && pending.Findings.Any(f => f.Code == "staffing_pending_requests"), "Pending leave is only a scenario.");
    Check(!Slot(Holiday("rejected")).Findings.Any(f => f.Code == "staffing_pending_requests"), "Rejected leave has no effect.");
    Throws<AdapterException>(() => Slot(Holiday() with { StaffShifts = Snapshot().StaffShifts }));
});
await suite.Run("Flexible changes preserve pending coverage and reject conflicting or mismatched targets", () =>
{
    Check(Slot(Holiday(kind: "flexible")).Context.StaffScheduled == 2, "Approved later shift removes early coverage.");
    Check(Slot(Holiday("pending", "flexible")).Context.StaffScheduled == 3, "Pending timing change must not alter coverage.");
    var snapshot = Holiday(kind: "flexible");
    var request = snapshot.StaffRequests!.Single();
    Throws<AdapterException>(() => Slot(snapshot with { StaffRequests = [request, request with { Id = "duplicate" }] }));
    Throws<AdapterException>(() => Slot(snapshot with { StaffRequests = [request with { Status = "pending", Employee = "Server 2" }] }));
});
await suite.Run("Reservation duration counts overlapping hours but not the end boundary", () =>
{
    var snapshot = Snapshot() with { Reservations = [new("duration", date, 34, "Steak", provenance, date.AddHours(2))] };
    var week = rules.Evaluate(snapshot, new(2026, 12, 21), "Pacific Standard Time", new());
    Check(week.Single(r => r.Context.StartsAt == date.AddHours(1)).Context.Covers == 34 &&
        week.Single(r => r.Context.StartsAt == date.AddHours(2)).Context.Covers == 0, "Use a half-open reservation interval.");
});
await suite.Run("Request normalization changes reconciliation tokens and rejects incomplete flexible requests", () =>
{
    var source = new SourceDefinition { Id = "restaurant", ApplicationId = "restaurant", AdapterType = "http",
        Mappings = new() { ["staffRequests"] = new() { Collection = "Requests", Fields = new()
        {
            ["id"] = "Id", ["employee"] = "Employee", ["kind"] = "Kind", ["status"] = "Status",
            ["startsAt"] = "StartsAt", ["endsAt"] = "EndsAt"
        } } } };
    var row = new Dictionary<string, string?> { ["Id"] = "one", ["Employee"] = "Server 1", ["Kind"] = "leave",
        ["Status"] = "pending", ["StartsAt"] = date.ToString("O"), ["EndsAt"] = date.AddHours(2).ToString("O") };
    var raw = new RawData { ["Requests"] = [row] };
    var first = Normalizer.Normalize(source, "http", raw, null);
    row["Status"] = "approved";
    Check(Normalizer.Normalize(source, "http", raw, first.Snapshot.ChangeToken).Changed, "Status edits must invalidate prior analysis.");
    row["Kind"] = "flexible";
    Throws<AdapterException>(() => Normalizer.Normalize(source, "http", raw, null));
    raw["Requests"] = [];
    Check(Normalizer.Normalize(source, "http", raw, first.Snapshot.ChangeToken).Changed, "Deleted requests must reconcile.");
});
await suite.Run("Non-server roles and partially covering shifts do not count", () =>
{
    var snapshot = Snapshot() with { StaffShifts =
    [
        new("a", date, date.AddMinutes(30), "server", provenance),
        new("b", date, date.AddHours(2), "chef", provenance)
    ] };
    Check(Slot(snapshot).Context.StaffScheduled == 0, "Only full-hour server coverage counts.");
});
await suite.Run("Business hours cover noon through ten pm with seventy weekly slots", () =>
{
    var results = rules.Evaluate(Snapshot(), new(2026, 12, 21), "Pacific Standard Time", new());
    Check(results.Count == 70, "Ten hours by seven days.");
    Check(results[0].Context.StartsAt.Hour == 12 && results[9].Context.StartsAt.Hour == 21 &&
        results[10].Context.StartsAt.Day == 22 && results[10].Context.StartsAt.Hour == 12, "Exact opening and final hour boundaries.");
});
await suite.Run("Dated inventory never supplies another day and changes invalidate reconciliation tokens", () =>
{
    var snapshot = Snapshot(42) with { Inventory = [new("dated", "Steak", 20, .5m, provenance, new(2026, 12, 26))] };
    Check(Slot(snapshot).Findings.Any(f => f.Code == "inventory_unknown"), "Tomorrow's stock is not today's stock.");
    snapshot = snapshot with { Inventory = [snapshot.Inventory.Single() with { Date = new(2026, 12, 25) }] };
    Check(Slot(snapshot).Context.InventoryRisks.Single().Shortfall == 1, "Correct day's exact stock.");
    var source = new SourceDefinition { Id = "dated", ApplicationId = "restaurant", AdapterType = "file",
        Mappings = new() { ["inventory"] = new() { Collection = "Stock", Fields = new()
            { ["id"] = "Id", ["name"] = "Name", ["quantity"] = "Quantity", ["unitsPerCover"] = "Units", ["date"] = "Date" } } } };
    var row = new Dictionary<string, string?> { ["Id"] = "one", ["Name"] = "Steak", ["Quantity"] = "20", ["Units"] = ".5", ["Date"] = "2026-12-25" };
    var raw = new RawData { ["Stock"] = [row] };
    var first = Normalizer.Normalize(source, "file", raw, null);
    row["Date"] = "2026-12-26";
    Check(Normalizer.Normalize(source, "file", raw, first.Snapshot.ChangeToken).Changed, "Date edits invalidate reconciliation.");
    row["Date"] = "tomorrow";
    Throws<AdapterException>(() => Normalizer.Normalize(source, "file", raw, null));
});
await suite.Run("Natural questions resolve explicit ranges and reject unsupported bounds", () =>
{
    var today = new DateOnly(2026, 12, 25);
    var next = QueryScope.Resolve("2026-12-21", "2026-12-27", "staffing next week", today);
    Check(next.Start == new DateOnly(2026, 12, 28) && next.End == new DateOnly(2027, 1, 3), "Next week crosses year boundary.");
    var four = QueryScope.Resolve("2026-12-21", "2026-12-27", "inventory next four weeks", today);
    Check(four.Start == today && four.End == today.AddDays(27), "Exactly twenty-eight days.");
    var explicitDates = QueryScope.Resolve("2026-12-21", null, "stock from 2027-01-02 to 2027-01-04", today);
    Check(explicitDates.Start == new DateOnly(2027, 1, 2) && explicitDates.End == new DateOnly(2027, 1, 4), "Explicit dates override calendar.");
    Throws<ArgumentException>(() => QueryScope.Resolve("2026-12-21", null, "2027-12-25", today));
    Throws<ArgumentException>(() => QueryScope.Resolve("2026-12-21", null, "today and tomorrow", today));
    Check(QueryScope.IncludesTopic("inventory_shortfall", "seafood tomorrow") && !QueryScope.IncludesTopic("staffing_shortfall", "seafood tomorrow"), "Question topic limits findings.");
});
await suite.Run("Missing inventory is explicitly unknown, never assumed sufficient", () =>
{
    Check(Slot(Snapshot() with { Inventory = [] }).Findings.Any(f => f.Code == "inventory_unknown"), "Unknown availability must be explicit.");
});
await suite.Run("Unmapped staffing is unknown rather than invented zero staffing", () =>
{
    var slot = Slot(Snapshot() with { AvailableEntities = ["reservations", "inventory"], StaffShifts = [] });
    Check(slot.Context.StaffObservationStatus == "unknown" && slot.Findings.Any(f => f.Code == "staffing_unknown") &&
        !slot.Findings.Any(f => f.Code == "staffing_shortfall"), "Distinguish unobserved data.");
    Throws<AdapterException>(() => Slot(Snapshot() with { AvailableEntities = ["inventory"] }));
});
await suite.Run("Invalid deterministic threshold rejected", () =>
    Throws<ArgumentOutOfRangeException>(() => rules.Evaluate(Snapshot(), new(2026, 12, 21), "Pacific Standard Time", new() { CoversPerServer = 0 })));
await suite.Run("Stable recommendation identities across reconciliation", () =>
{
    var first = Slot(Snapshot()); var second = Slot(Snapshot());
    Check(first.Id == second.Id && first.Findings.SequenceEqual(second.Findings), "Identity and findings should be stable.");
});
await suite.Run("Evidence references are bounded without truncating authoritative calculations", () =>
{
    var snapshot = Snapshot() with
    {
        Reservations = Enumerable.Range(1, 150).Select(i => new Reservation(i.ToString(), date, 1, "Steak", provenance)).ToArray()
    };
    var slot = Slot(snapshot);
    Check(slot.Context.Covers == 150 && slot.Context.SourceRecordIds?.Count == 100 &&
        slot.Context.SourceRecordIdsTruncated, "Only evidence references, never calculated quantities, are sampled.");
});
await suite.Run("Schema-driven suggestions preserve real column names and never invent missing quantities", () =>
{
    var suggestions = RestaurantMappingSuggestions.Suggest(new Dictionary<string, IReadOnlyList<string>>
    {
        ["ExistingBookings"] = ["reservation_id", "reservation_time", "party_size"],
        ["ExistingStock"] = ["Id", "Name", "Quantity"]
    });
    Check(suggestions["reservations"].Collection == "ExistingBookings" &&
        suggestions["reservations"].Fields["guests"] == "party_size" &&
        !suggestions.ContainsKey("inventory"), "Incomplete inventory cannot invent units-per-cover.");
});
await suite.Run("Mock inference works offline and retains human approval", async () =>
{
    var slot = Slot(Snapshot(42));
    var result = await new MockInferenceProvider().ExplainAsync(slot.Context, slot.Findings, default);
    Check(result.Status == "available" && result.Explanation!.Contains("Human approval"), "Mock result.");
});
async Task<InferenceResult> Explain(HttpMessageHandler handler, string content = "unused", InferenceOptions? options = null, IEnumerable<string>? allowed = null)
{
    _ = content;
    using var client = new HttpClient(handler);
    var provider = new OpenAICompatibleInferenceProvider(options ?? new() { Provider = "openai-compatible", Endpoint = "http://localhost:11434/v1/chat/completions" },
        client, allowed ?? ["http://localhost:11434"]);
    var slot = Slot(Snapshot(42));
    return await provider.ExplainAsync(slot.Context, slot.Findings, default);
}
string Envelope(string explanation) => JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = explanation } } } });
await suite.Run("Structured model explanation accepted without authoritative numeric claims", async () =>
{
    var result = await Explain(new StubHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Envelope("{\"explanation\":\"Review staff coverage manually.\"}")) }));
    Check(result.Status == "available", result.Status);
});
await suite.Run("Model numeric inventions rejected", async () =>
{
    var result = await Explain(new StubHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Envelope("{\"explanation\":\"Hire 99 servers.\"}")) }));
    Check(result.Explanation is null && result.Status.StartsWith("unavailable"), "Reject numeric claims.");
});
await suite.Run("Model outage leaves deterministic findings unchanged", async () =>
{
    var before = Slot(Snapshot(42));
    var result = await Explain(new StubHandler(_ => new(HttpStatusCode.ServiceUnavailable)));
    Check(result.Status.Contains("503") && before.Context.Covers == 42 && before.Findings.Count > 0, "Rules survive failure.");
});
await suite.Run("Model timeout produces unavailable status", async () =>
{
    var result = await Explain(new StubHandler(_ => throw new TaskCanceledException()));
    Check(result.Status.Contains("timeout"), "Timeout status.");
});
await suite.Run("Model malformed and extra structured fields rejected", async () =>
{
    foreach (var response in new[] { "not json", Envelope("{\"explanation\":\"Okay\",\"execute\":true}"), "{\"choices\":[]}", "[]" })
    {
        var result = await Explain(new StubHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(response) }));
        Check(result.Status.StartsWith("unavailable"), "Malformed response should not crash.");
    }
});
await suite.Run("Model response body is bounded", async () =>
{
    var result = await Explain(new StubHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(new string('x', 40000)) }));
    Check(result.Status.Contains("limit"), "Bounded response.");
});
await suite.Run("No external model endpoint authorized by default", async () =>
{
    var handler = new StubHandler(_ => throw new InvalidOperationException("Network must not be used."));
    var result = await Explain(handler, allowed: []);
    Check(result.Status.Contains("not explicitly authorized") && handler.Calls == 0, "Fail closed.");
});
await suite.Run("Model redirects are errors rather than success", async () =>
{
    var result = await Explain(new StubHandler(_ => new(HttpStatusCode.Redirect)));
    Check(result.Status.Contains("302"), "Reject redirect.");
});
await suite.Run("Explicit authorization cannot enable a cloud model endpoint", async () =>
{
    var handler = new StubHandler(_ => throw new InvalidOperationException("Cloud requests must never be attempted."));
    var result = await Explain(handler, options: new() { Endpoint = "https://example.com/v1/chat/completions" }, allowed: ["https://example.com"]);
    Check(result.Status.Contains("not local") && handler.Calls == 0, "Inference must be local even with an explicit cloud origin.");
});
await suite.Run("Local endpoint policy rejects disguised remote hosts and credentials", () =>
{
    foreach (var endpoint in new[] { "https://localhost.example.com/v1/chat/completions", "http://192.168.1.2:39839/v1/chat/completions",
                 "http://user:password@localhost:39839/v1/chat/completions", "http://127.0.0.1:39839/v1/chat/completions?redirect=https://example.com" })
        Check(!LocalInferenceEndpoint.IsLocal(new(endpoint)), "Not a safe local endpoint.");
    Check(LocalInferenceEndpoint.IsLocal(new("http://127.0.0.1:39839/v1/chat/completions")) &&
          LocalInferenceEndpoint.IsLocal(new("http://[::1]:39839/v1/chat/completions")), "Both IP loopback families should work.");
    Throws<ArgumentException>(() => SettingsStore.Validate(new()
    { Inference = new() { Endpoint = "https://example.com/v1/chat/completions" } }));
});
if (args.Contains("--foundry"))
{
    await suite.Run("Real Foundry Local Phi-4-mini produces a validated local explanation", async () =>
    {
        using var client = new HttpClient(LocalInferenceEndpoint.CreateHandler());
        var options = new InferenceOptions
        {
            Model = Environment.GetEnvironmentVariable("LEGACYAI_FOUNDRY_MODEL") ??
                throw new InvalidOperationException("Set LEGACYAI_FOUNDRY_MODEL to the real model ID from foundry model info <alias> --output json."),
            TimeoutSeconds = 30
        };
        var provider = new OpenAICompatibleInferenceProvider(options, client, ["http://127.0.0.1:39839"]);
        var slot = Slot(Snapshot(42));
        var result = await provider.ExplainAsync(slot.Context, slot.Findings, default);
        Check(result.Status == "available" && result.Provider == "foundry-local" && !string.IsNullOrWhiteSpace(result.Explanation), result.Status);
        Console.WriteLine("LOCAL MODEL: " + result.Explanation);
    });
}
await suite.Run("Settings secrets encrypted and durable across restart", async () =>
{
    using var directory = new TemporaryDirectory();
    var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    var store = new SettingsStore(directory.Path, key);
    await store.UpdateAsync(s => s with { Inference = new() { ApiKey = "private-api-key" } }, default);
    var disk = await File.ReadAllBytesAsync(Path.Combine(directory.Path, "settings.enc"));
    Check(!Encoding.UTF8.GetString(disk).Contains("private-api-key"), "Secret must not appear in plaintext.");
    Check(new SettingsStore(directory.Path, key).Current.Inference.ApiKey == "private-api-key", "Key restores settings.");
    Throws<AuthenticationTagMismatchException>(() => new SettingsStore(directory.Path, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
});
await suite.Run("Invalid settings cannot replace persisted valid configuration", async () =>
{
    using var directory = new TemporaryDirectory();
    var store = new SettingsStore(directory.Path, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
    await store.UpdateAsync(s => s with { RetentionDays = 3 }, default);
    await ThrowsAsync<ArgumentException>(() => store.UpdateAsync(s => s with { RetentionDays = 0 }, default));
    Check(store.Current.RetentionDays == 3, "Failed update must not change active settings.");
    Throws<ArgumentException>(() => SettingsStore.ValidateSource(new() { Id = "bad/id", ApplicationId = "restaurant" }));
    Throws<ArgumentException>(() => SettingsStore.Validate(new() { WeekStart = "2026-12-25" }));
});
await GeneralAnalysisChecks.Run(suite);
return suite.Finish();

sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(respond(request));
    }
}
