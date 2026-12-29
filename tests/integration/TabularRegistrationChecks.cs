using System.Text.Json;
using LegacyAI.AdapterFramework;
using LegacyAI.Contracts;
using LegacyAI.SnapshotPublisher;
using LegacyAI.Tests;
using Microsoft.Data.Sqlite;
using static LegacyAI.Tests.TestSuite;

internal static class TabularRegistrationChecks
{
    public static async Task Run(TestSuite suite, string root)
    {
        await suite.Run("Resolve repairs Companion state without granting access or changing external files", () =>
        {
            var app = Path.Combine(root, "resolve-app");
            Directory.CreateDirectory(app);
            var executable = Path.Combine(app, "Resolve.exe");
            File.Copy(Environment.ProcessPath!, executable);
            var export = Path.Combine(root, "resolve-export.json");
            File.WriteAllText(export, "{");
            var config = Path.Combine(app, "source.json");
            File.WriteAllText(config, JsonSerializer.Serialize(new { exportPath = export }));
            var state = Path.Combine(root, "resolve-state");
            var engine = new RegistrationEngine(state);
            var registration = engine.Create(executable, discover: true);
            var granted = registration.GrantedScopes.ToArray();
            registration = engine.Resolve(registration.Id);
            Check(registration.Status == "AwaitingAuthorization" && registration.LastReadAt is null &&
                registration.GrantedScopes.SequenceEqual(granted) && registration.Resolution?.Status == "authorization_required" &&
                registration.Resolution.Actions.Any(action => action.Target == export && action.RequiresAuthorization && !action.Executed),
                "Resolve lists exact operational read scope, without parsing or authorizing the malformed export.");
            registration = engine.Authorize(registration.Id);
            Check(registration.Status == "NeedsInput" && registration.Resolution is null, "Explicit authorization invalidates the old report and exposes malformed data.");
            registration = engine.Resolve(registration.Id);
            Check(registration.Resolution?.Status == "manual_action_required" &&
                registration.Resolution.Actions.Any(action => action.Target == export && !action.Executed) &&
                File.ReadAllText(export) == "{" && File.Exists(executable),
                "Resolve diagnoses the failure but never edits external data.");
            File.WriteAllText(export, "{\"Assets\":[{\"Name\":\"A\"}]}");
            registration = engine.Resolve(registration.Id);
            Check(registration.Status == "Ready" && registration.Source is not null && registration.Connector is not null &&
                registration.Resolution?.Status == "resolved" && registration.Resolution.Actions.All(action => action.Executed),
                "A repaired source reuses the existing grant and rebuilds Companion connector state.");
            engine = new RegistrationEngine(state);
            Check(engine.Get(registration.Id).Resolution?.Status == "resolved" &&
                engine.Get(registration.Id).Logs.Any(log => log.Operation == "Resolve result"), "Resolution report and logs survive restart.");
            registration = engine.Resume(registration.Id);
            Check(registration.Resolution is null, "Revalidation clears a potentially stale resolution report.");
            var unapproved = new RegistrationEngine(Path.Combine(root, "resolve-unapproved-state"));
            registration = unapproved.Resolve(unapproved.Create(executable).Id);
            Check(registration.Status == "AwaitingAuthorization" && registration.DiscoveryFiles.Count == 0 &&
                registration.GrantedScopes.Count == 0 && registration.Resolution?.Status == "authorization_required",
                "Resolve also respects the initial metadata-discovery permission boundary.");
        });
        await suite.Run("Resolve preserves ambiguous sources and requests new scopes after safe rediscovery", () =>
        {
            var app = Path.Combine(root, "resolve-ambiguous-app");
            Directory.CreateDirectory(app);
            var executable = Path.Combine(app, "App.exe");
            File.Copy(Environment.ProcessPath!, executable);
            var first = Path.Combine(app, "first.json");
            var second = Path.Combine(app, "second.json");
            File.WriteAllText(first, "{");
            File.WriteAllText(second, "{");
            var engine = new RegistrationEngine(Path.Combine(root, "resolve-ambiguous-state"));
            var registration = engine.Resolve(engine.Create(executable, discover: true).Id);
            Check(registration.Status == "NeedsInput" && registration.BlockerCode == "ambiguous_source" &&
                registration.SourcePath is null && registration.GrantedScopes.Count == 1 &&
                registration.Resolution?.Status == "manual_action_required" &&
                registration.Resolution.Actions.Any(action => action.Target == first && !action.Executed && !action.RequiresAuthorization),
                "Resolve never guesses a source and lists the exact candidates requiring user selection.");
            File.Delete(second);
            registration = engine.Resolve(registration.Id);
            Check(registration.Status == "AwaitingAuthorization" && registration.SourcePath == first &&
                registration.GrantedScopes.Count == 1 && registration.LastReadAt is null &&
                registration.Resolution?.Actions.Any(action => action.Target == first && action.RequiresAuthorization) == true,
                "Safe rediscovery can identify one source, but its reads still need exact consent.");
            var unsupported = Path.Combine(root, "source.s3db");
            File.WriteAllText(unsupported, "not a SQLite database");
            registration = engine.SelectSource(registration.Id, unsupported);
            registration = engine.Resolve(registration.Id);
            Check(registration.BlockerCode == "unsupported_source" &&
                registration.Resolution?.Actions.Any(action => action.Target == unsupported && !action.Executed) == true &&
                registration.GrantedScopes.Count == 1 && File.ReadAllText(unsupported) == "not a SQLite database",
                "Unsupported files produce manual export guidance, not automatic rename or read grants.");
            var emptyApp = Path.Combine(root, "resolve-no-source-app");
            Directory.CreateDirectory(emptyApp);
            var emptyExecutable = Path.Combine(emptyApp, "Empty.exe");
            File.Copy(Environment.ProcessPath!, emptyExecutable);
            registration = engine.Resolve(engine.Create(emptyExecutable, discover: true).Id);
            var proposedConfig = Path.Combine(emptyApp, "source.json");
            Check(registration.BlockerCode == "missing_source" &&
                registration.Resolution?.Actions.Any(action => action.Target == proposedConfig && action.RequiresAuthorization && !action.Executed) == true &&
                !File.Exists(proposedConfig), "Resolve names the proposed external configuration file but never creates it.");
        });
        await suite.Run("Non-restaurant SQLite registration and selected tabular reads need no profiles", () =>
        {
            var app = Path.Combine(root, "products-app");
            Directory.CreateDirectory(app);
            var executable = Path.Combine(app, "Products.exe");
            File.Copy(Environment.ProcessPath!, executable);
            var database = Path.Combine(root, "products.db");
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE Products(Id INTEGER, Name TEXT, Quantity REAL, Price REAL, Threshold REAL);
                    INSERT INTO Products VALUES(1,'A',2,3.5,3),(2,'B',12,1.5,2);
                    CREATE TABLE PrivateNotes(Content BLOB);
                    INSERT INTO PrivateNotes VALUES(zeroblob(2000000));
                    """;
                command.ExecuteNonQuery();
            }
            File.WriteAllText(Path.Combine(app, "source.json"), JsonSerializer.Serialize(new { databasePath = database }));
            var engine = new RegistrationEngine(Path.Combine(root, "products-state"));
            var registration = engine.Create(executable, discover: true);
            Throws<AdapterException>(() => engine.Schema(registration.Id));
            registration = engine.Authorize(registration.Id);
            Check(registration.Status == "Ready" && registration.Source!.ApplicationId == registration.Id &&
                registration.Source.Mappings.Count == 0, "No reservation mapping or domain profile is required.");
            var schema = engine.Schema(registration.Id);
            var count = new TabularPlan { Collection = "PrivateNotes", Measures = [new("Count", "count")] };
            Check(TabularAnalysis.Execute("Count notes", schema, count, engine.Tabular(registration.Id, count))
                .Rows.Single()["Count"] == "1", "Row counts do not read unnecessary binary payloads.");
            var plan = new TabularPlan { Collection = "Products", Columns = ["Name", "Quantity"],
                Filters = [new("Quantity", "lt", OtherColumn: "Threshold")] };
            var snapshot = engine.Tabular(registration.Id, plan);
            var result = TabularAnalysis.Execute("Show Quantity below Threshold", schema, plan, snapshot);
            Check(result.Rows.Single()["Name"] == "A" && !snapshot.Rows[0].ContainsKey("Price") &&
                !snapshot.Rows[0].ContainsKey("Content"), "Only selected fields are read, unrelated binary records are not exported.");
            engine = new RegistrationEngine(Path.Combine(root, "products-state"));
            Check(engine.Schema(registration.Id).Collections.ContainsKey("Products"), "Generic registration survives restart.");
            var invalid = plan with { Columns = ["Name];DROP TABLE Products"] };
            Throws<AdapterException>(() => engine.Tabular(registration.Id, invalid));
            Check(engine.Get(registration.Id).Status == "Ready", "An invalid plan must not invalidate an otherwise healthy source.");
        });
        await suite.Run("General SQLite discovery refuses missing WAL sidecars without creating them", () =>
        {
            var app = Path.Combine(root, "wal-app");
            Directory.CreateDirectory(app);
            var executable = Path.Combine(app, "Wal.exe");
            File.Copy(Environment.ProcessPath!, executable);
            var database = Path.Combine(root, "missing-sidecars.db");
            using (var owner = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                owner.Open();
                using var command = owner.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE Records(Id INTEGER); INSERT INTO Records VALUES(1);";
                command.ExecuteNonQuery();
            }
            Check(!File.Exists(database + "-wal") && !File.Exists(database + "-shm"), "The simulated app closed and removed its sidecars.");
            var before = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(database));
            File.WriteAllText(Path.Combine(app, "source.json"), JsonSerializer.Serialize(new { databasePath = database }));
            var engine = new RegistrationEngine(Path.Combine(root, "wal-state"));
            var registration = engine.Authorize(engine.Create(executable, discover: true).Id);
            registration = engine.Resolve(registration.Id);
            Check(registration.Status == "NeedsInput" && registration.Message.Contains("WAL") &&
                registration.Resolution?.Actions.Any(action => action.Target == database + "-shm" && !action.Executed) == true &&
                !File.Exists(database + "-wal") && !File.Exists(database + "-shm") &&
                before.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(database))),
                "Read-only discovery fails explicitly before SQLite can create missing source-side files.");
        });
        await suite.Run("General JSON records preserve nulls and reject nested or oversized selected data", () =>
        {
            var app = Path.Combine(root, "generic-json");
            Directory.CreateDirectory(app);
            var executable = Path.Combine(app, "App.exe");
            File.Copy(Environment.ProcessPath!, executable);
            var export = Path.Combine(root, "generic-export.json");
            File.WriteAllText(export, "{\"Assets\":[{\"Id\":\"a\",\"Quantity\":null,\"Details\":{\"private\":\"nested\"}}]}");
            File.WriteAllText(Path.Combine(app, "source.json"), JsonSerializer.Serialize(new { exportPath = export }));
            var engine = new RegistrationEngine(Path.Combine(root, "generic-json-state"));
            var registration = engine.Authorize(engine.Create(executable, discover: true).Id);
            Check(registration.Status == "Ready", registration.Message);
            var plan = new TabularPlan { Collection = "Assets", Columns = ["Id", "Quantity"] };
            var snapshot = engine.Tabular(registration.Id, plan);
            Check(snapshot.Rows.Single()["Quantity"] is null, "Missing quantities are preserved, not defaulted.");
            Throws<AdapterException>(() => engine.Tabular(registration.Id, plan with { Columns = ["Details"] }));
            Check(engine.Get(registration.Id).Status == "NeedsInput", "A failed source extraction marks previous observations stale.");
            File.WriteAllText(export, "{\"Assets\":[{\"Id\":\"a\"}],\"assets\":[{\"Id\":\"b\"}]}");
            registration = engine.Resume(registration.Id);
            Check(registration.Status == "NeedsInput" && registration.Message.Contains("ambiguous"), "Ambiguous JSON collection names fail explicitly.");
        });
    }
}
