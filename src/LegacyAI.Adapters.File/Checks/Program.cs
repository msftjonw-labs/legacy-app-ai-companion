using System.Net;
using System.Text;
using LegacyAI.AdapterFramework;
using LegacyAI.Adapters.File;
using LegacyAI.Adapters.Http;
using LegacyAI.Contracts;

internal static class AdapterChecks
{
    private static int _checks;
    private static void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        _checks++;
    }
    private static async Task Fails(Func<Task> action, string code)
    {
        try { await action(); throw new Exception("Expected " + code); }
        catch (AdapterException ex) { Check(ex.Code == code, code + ": " + ex.Code); }
    }
    private static SourceDefinition Source(string type, string? path = null) => new()
    {
        Id = "source", ApplicationId = "app", AdapterType = type, Path = path,
        Endpoint = "http://localhost:19876/data?filter=all&page=999",
        TimeZone = "UTC",
        Mappings = new() { ["reservations"] = new() { Collection = "items",
            Fields = new() { ["id"] = "Id", ["startsAt"] = "Starts", ["guests"] = "Guests" } } }
    };
    public static async Task Main()
    {
        var root = System.IO.Path.Combine(AppContext.BaseDirectory, "adapter-check-data");
        Directory.CreateDirectory(root);
        var path = System.IO.Path.Combine(root, "data.csv");
        var authorization = new SourceAuthorization([root], ["http://localhost:19876"]);
        try
        {
            authorization.Validate(Source("file", path));
            await Fails(() => { authorization.Validate(Source("file", System.IO.Path.GetFullPath("outside.csv"))); return Task.CompletedTask; }, "unauthorized_path");
            await Fails(() => { authorization.ValidateEndpoint(new Uri("http://user:secret@localhost:19876/data")); return Task.CompletedTask; }, "unauthorized_endpoint");
            await Fails(() => { authorization.ValidateEndpoint(new Uri("http://localhost:19877/data")); return Task.CompletedTask; }, "unauthorized_endpoint");
            var inventorySource = Source("file", path) with
            {
                Mappings = new() { ["inventory"] = new() { Collection = "items",
                    Fields = new() { ["id"] = "id", ["name"] = "name", ["quantity"] = "quantity", ["unitsPerCover"] = "units" } } }
            };
            RawData Json(string json) => TransportData.ParseJson(Encoding.UTF8.GetBytes(json), inventorySource);
            var inventory = Normalizer.Normalize(inventorySource, "file",
                Json("{\"items\":[{\"id\":\"2\",\"name\":\"B\",\"quantity\":2,\"units\":1},{\"id\":\"1\",\"name\":\"A\",\"quantity\":1.0,\"units\":1}]}"), null);
            var equivalent = Normalizer.Normalize(inventorySource, "file",
                Json("{\"items\":[{\"id\":\"1\",\"name\":\"A\",\"quantity\":1.000,\"units\":1},{\"id\":\"2\",\"name\":\"B\",\"quantity\":2,\"units\":1}]}"), inventory.Snapshot.ChangeToken);
            Check(!equivalent.Changed, "Canonical token ignores row order and decimal scale");
            Check(inventory.Snapshot.Inventory[0].Provenance.EventTimestamp is null, "Unknown inventory event timestamp");
            await Fails(() => { Normalizer.Normalize(inventorySource, "file",
                Json("{\"items\":[{\"id\":\"1\",\"name\":\"A\",\"quantity\":\"bad\",\"units\":1}]}"), null); return Task.CompletedTask; }, "invalid_data");
            await Fails(() => { Normalizer.Normalize(inventorySource, "file",
                Json("{\"items\":[{\"id\":\"1\",\"name\":\"A\",\"units\":1}]}"), null); return Task.CompletedTask; }, "invalid_data");
            await Fails(() => { Normalizer.Normalize(inventorySource, "file",
                Json("{\"items\":[{\"id\":\"1\",\"name\":\"A\",\"quantity\":1,\"units\":1},{\"id\":\"1\",\"name\":\"A\",\"quantity\":1,\"units\":1}]}"), null); return Task.CompletedTask; }, "invalid_data");
            await Fails(() =>
            {
                Normalizer.Normalize(inventorySource, "file", new RawData
                {
                    ["items"] = Enumerable.Range(0, Normalizer.MaxRows + 1).Select(_ => new Dictionary<string, string?>()).ToList()
                }, null);
                return Task.CompletedTask;
            }, "row_limit");
            await Fails(() =>
            {
                Normalizer.Normalize(Source("file", path), "file", new RawData
                {
                    ["items"] = [new() { ["Id"] = "1", ["Starts"] = "2026-12-25T18:00:00Z\n", ["Guests"] = "8" }]
                }, null);
                return Task.CompletedTask;
            }, "invalid_data");
            await System.IO.File.WriteAllTextAsync(path, "Id,Starts,Guests\r\n1,2026-12-25T18:00:00-08:00,8\r\n");
            System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
            var publicationTime = System.IO.File.GetLastWriteTimeUtc(path);
            var file = new FileAdapter(authorization);
            var initial = await file.ReadAsync(Source("file", path), null, default);
            Check(initial.Snapshot.Reservations.Single().Guests == 8 && initial.Changed, "CSV normalization");
            Check(initial.Snapshot.ObservedAt == new DateTimeOffset(publicationTime), "Snapshot uses publication freshness");
            Check(initial.Snapshot.Reservations[0].Provenance.ObservedAt > initial.Snapshot.ObservedAt, "Provenance retains ingestion time");
            var again = await file.ReadAsync(Source("file", path), initial.Snapshot.ChangeToken, default);
            Check(!again.Changed, "Token excludes observed time and correlation");
            await System.IO.File.WriteAllTextAsync(path, "Id,Starts,Guests\r\n");
            var emptySchema = await file.DiscoverAsync(Source("file", path), default);
            Check(emptySchema.Collections["items"].Count == 3, "Header-only schema");
            var deleted = await file.ReadAsync(Source("file", path), initial.Snapshot.ChangeToken, default);
            Check(deleted.Changed && deleted.Snapshot.Reservations.Count == 0, "Full reconciliation deletion");
            await System.IO.File.WriteAllTextAsync(path, "Id,Starts,Guests\n1,2026-12-25T18:00:00,8\n");
            await Fails(async () => { await file.ReadAsync(Source("file", path), null, default); }, "invalid_data");
            await System.IO.File.WriteAllTextAsync(path, "Id,Starts,Guests\n\"1,2026-12-25T18:00:00Z,8");
            Check(!(await file.ValidateAsync(Source("file", path), default)).Healthy, "Malformed CSV health");
            var handler = new Handler();
            using var client = new HttpClient(handler);
            using var http = new HttpAdapter(authorization, client);
            var paged = Source("http") with { Http = new() { PageParameter = "page", FirstPage = 1, MaxPages = 2 } };
            handler.Reply = request =>
            {
                Check(request.Method == HttpMethod.Get, "GET only");
                Check(request.RequestUri!.Query.Contains("filter=all"), "Preserve query");
                var json = request.RequestUri.Query.Contains("page=1") ? "{\"items\":[{\"Id\":\"1\",\"Starts\":\"2026-12-25T18:00:00Z\",\"Guests\":8}]}" : "{\"items\":[]}";
                return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            };
            var fetched = await http.ReadAsync(paged, null, default);
            Check(fetched.Snapshot.Reservations.Count == 1, "Paging normalization");
            await Fails(async () => { await http.ReadAsync(paged with { Http = paged.Http with { MaxPages = 1 } }, null, default); }, "pagination_limit");
            handler.Reply = _ => new(HttpStatusCode.Redirect);
            await Fails(async () => { await http.ReadAsync(paged, null, default); }, "redirect");
            handler.Reply = _ => new(HttpStatusCode.Unauthorized);
            var httpHealth = await http.ValidateAsync(paged with { BearerToken = "secret-credential" }, default);
            Check(!httpHealth.Healthy && !httpHealth.Message.Contains("secret-credential"), "HTTP error health redacts credentials");
            var health = await new FileAdapter().ValidateAsync(Source("file", path), default);
            Check(!health.Healthy && health.Status == "unauthorized_path", "Default denies all");
            Check(!(await file.ValidateAsync(Source("file", path) with { Mappings = null! }, default)).Healthy, "Malformed configuration health");
            Console.WriteLine($"PASS {_checks} focused adapter checks (file, HTTP handler, authorization, normalization).");
        }
        finally
        {
            System.IO.File.Delete(path);
            Directory.Delete(root);
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Reply { get; set; } = _ => new(HttpStatusCode.OK);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Reply(request));
    }
}
