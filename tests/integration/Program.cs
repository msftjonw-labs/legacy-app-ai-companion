using System.Security.Cryptography;
using LegacyAI.AdapterFramework;
using LegacyAI.Adapters.SQLite;
using LegacyAI.BusinessRules;
using LegacyAI.Contracts;
using LegacyAI.Tests;
using Microsoft.Data.Sqlite;
using LegacyAI.SnapshotPublisher;
using System.Text.Json;
using static LegacyAI.Tests.TestSuite;

var suite = new TestSuite();
using var directory = new TemporaryDirectory();
var database = Path.Combine(directory.Path, "restaurant.db");
var start = new DateTimeOffset(2026, 12, 25, 18, 0, 0, TimeSpan.FromHours(-8));
object? Execute(string sql, params (string Name, object Value)[] parameters)
{
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
    return command.ExecuteScalar();
}
long AddReservation(DateTimeOffset at, int guests) => Convert.ToInt64(Execute(
    "INSERT INTO Reservations(StartsAt,Guests,MenuItem) VALUES($s,$g,'Steak'); SELECT last_insert_rowid();",
    ("$s", at.ToString("O")), ("$g", guests)));
void DeleteReservation(long id) => Execute("DELETE FROM Reservations WHERE Id=$id", ("$id", id));
string Integrity() => Convert.ToString(Execute("PRAGMA integrity_check"))!;
Execute("""
    PRAGMA journal_mode=WAL;
    CREATE TABLE Reservations(Id INTEGER PRIMARY KEY, StartsAt TEXT NOT NULL, Guests INTEGER NOT NULL, MenuItem TEXT NOT NULL, EndsAt TEXT);
    CREATE TABLE StaffShifts(Id INTEGER PRIMARY KEY, StartsAt TEXT NOT NULL, EndsAt TEXT NOT NULL, Role TEXT NOT NULL, Employee TEXT NOT NULL);
    CREATE TABLE InventoryItems(Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, Quantity REAL NOT NULL, UnitsPerCover REAL NOT NULL);
    CREATE TABLE StaffRequests(Id INTEGER PRIMARY KEY, Employee TEXT NOT NULL, Kind TEXT NOT NULL, Status TEXT NOT NULL,
        StartsAt TEXT NOT NULL, EndsAt TEXT NOT NULL, ShiftId INTEGER, ProposedStart TEXT, ProposedEnd TEXT);
    INSERT INTO Reservations(StartsAt,Guests,MenuItem) VALUES($s,18,'Steak'),($s,16,'Steak');
    INSERT INTO StaffShifts(StartsAt,EndsAt,Role,Employee) VALUES($b,$e,'Server','Server 1'),($b,$e,'Server','Server 2'),($b,$e,'Server','Server 3');
    INSERT INTO InventoryItems(Name,Quantity,UnitsPerCover) VALUES('Steak',20,0.5);
    """, ("$s", start.ToString("O")), ("$b", start.AddHours(-2).ToString("O")), ("$e", start.AddHours(6).ToString("O")));
var adapter = new SqliteAdapter(new SourceAuthorization([directory.Path], []));
var source = new SourceDefinition
{
    Id = "restaurant", ApplicationId = "restaurant", AdapterType = "sqlite", Path = database,
    Mappings = new()
    {
        ["reservations"] = new() { Collection = "Reservations", Fields = new() { ["id"] = "Id", ["startsAt"] = "StartsAt", ["guests"] = "Guests", ["menuItem"] = "MenuItem" } },
        ["staffShifts"] = new() { Collection = "StaffShifts", Fields = new() { ["id"] = "Id", ["startsAt"] = "StartsAt", ["endsAt"] = "EndsAt", ["role"] = "Role" } },
        ["inventory"] = new() { Collection = "InventoryItems", Fields = new() { ["id"] = "Id", ["name"] = "Name", ["quantity"] = "Quantity", ["unitsPerCover"] = "UnitsPerCover" } }
    }
};
var rules = new RestaurantRules();
string Schema()
{
    using var connection = new SqliteConnection(SqliteAdapter.ReadOnlyConnectionString(database));
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT group_concat(sql, char(10)) FROM (SELECT sql FROM sqlite_master WHERE sql IS NOT NULL ORDER BY name)";
    return (string)command.ExecuteScalar()!;
}
async Task<AdapterReadResult> Read(string? token = null, SqliteAdapter? reader = null)
{
    // The production route publishes a clean online-backup snapshot, not a copied live main file.
    var snapshot = Path.Combine(directory.Path, "published.db");
    var temporary = snapshot + ".tmp";
    using (var read = new SqliteConnection(SqliteAdapter.ReadOnlyConnectionString(database)))
    using (var write = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temporary, Pooling = false }.ToString()))
    {
        read.Open(); write.Open(); read.BackupDatabase(write);
        using var journal = write.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode=DELETE;";
        Check(string.Equals(Convert.ToString(journal.ExecuteScalar()), "delete", StringComparison.OrdinalIgnoreCase), "Published snapshot must not require WAL sidecars.");
    }
    File.Move(temporary, snapshot, true);
    return await (reader ?? adapter).ReadAsync(source with { Path = snapshot }, token, default);
}
Recommendation Active(SourceSnapshot snapshot) => rules.Evaluate(snapshot, new(2026, 12, 21), "Pacific Standard Time", new())
    .Single(r => r.Context.StartsAt == start);
var originalSchema = Schema();
await suite.Run("Real SQLite fixture rows normalize to deterministic baseline", async () =>
{
    var read = await Read();
    var slot = Active(read.Snapshot);
    Check(slot.Context.Covers == 34 && slot.Context.StaffScheduled == 3 && slot.Context.StaffRequired == 4, "Actual seeded source numbers.");
    var again = await Read(read.Snapshot.ChangeToken);
    Check(!again.Changed, "Unchanged snapshot must be idempotent.");
});
await suite.Run("Read-only SQLite mode rejects INSERT UPDATE DELETE DDL and preserves source schema", () =>
{
    using var connection = new SqliteConnection(SqliteAdapter.ReadOnlyConnectionString(database));
    connection.Open();
    foreach (var sql in new[]
    {
        "INSERT INTO Reservations(StartsAt,Guests,MenuItem) VALUES('2026-12-25T18:00:00-08:00',8,'Steak')",
        "UPDATE InventoryItems SET Quantity=0", "DELETE FROM Reservations", "CREATE TABLE Unexpected(Id INT)"
    })
    {
        using var command = connection.CreateCommand(); command.CommandText = sql;
        var exception = Throws<SqliteException>(() => command.ExecuteNonQuery());
        Check(exception.SqliteErrorCode == 8, "Actual SQLite must reject as read-only.");
    }
    Check(Schema() == originalSchema && Integrity() == "ok", "Source unchanged by rejected writes.");
});
await suite.Run("New persisted reservation changes recommendation to exact 42-cover evidence", async () =>
{
    var before = await Read();
    var id = AddReservation(start, 8);
    Check(Convert.ToInt64(Execute("SELECT Guests FROM Reservations WHERE Id=$id", ("$id", id))) == 8, "Reservation persists.");
    var after = await Read(before.Snapshot.ChangeToken);
    var slot = Active(after.Snapshot);
    Check(after.Changed && slot.Context.Covers == 42 && slot.Context.StaffRequired == 5 && slot.Context.StaffScheduled == 3 &&
        slot.Context.InventoryRisks.Single().Shortfall == 1, "Changed actual seeded evidence.");
});
await suite.Run("Fresh adapter reconciles missed updates and deletions after downtime", async () =>
{
    var before = await Read();
    var id = AddReservation(start, 10);
    var restarted = new SqliteAdapter(new SourceAuthorization([directory.Path], []));
    var after = await Read(before.Snapshot.ChangeToken, restarted);
    Check(after.Changed && Active(after.Snapshot).Context.Covers == 52, "Missed inserts reconciled.");
    DeleteReservation(id);
    var deleted = await Read(after.Snapshot.ChangeToken);
    Check(deleted.Changed && Active(deleted.Snapshot).Context.Covers == 42, "Deletions reconciled.");
});
await suite.Run("Unsupported mappings and malformed source values are actionable", async () =>
{
    var bad = source with { Mappings = new() { ["reservations"] = new() { Collection = "NoSuchTable", Fields = new() { ["id"] = "Id", ["startsAt"] = "StartsAt", ["guests"] = "Guests" } } } };
    var ex = await ThrowsAsync<AdapterException>(() => adapter.ReadAsync(bad, null, default));
    Check(!string.IsNullOrWhiteSpace(ex.Code), "Actionable adapter error.");
});
await suite.Run("AI reads preserve source schema and integrity", () =>
{
    Check(Schema() == originalSchema, "No schema changes.");
    Check(Integrity() == "ok", "Source integrity survives reads.");
});
await suite.Run("Registration prompts, preserves progress, discovers a sidecar and assembles a read-only connector", () =>
{
    var appDirectory = Path.Combine(directory.Path, "registered-app");
    Directory.CreateDirectory(appDirectory);
    var executable = Path.Combine(appDirectory, "RestaurantLegacyApp.exe");
    File.Copy(Environment.ProcessPath!, executable);
    File.WriteAllText(Path.Combine(appDirectory, "restaurant-data.json"), JsonSerializer.Serialize(new { databasePath = database }));
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE UnrelatedAudit(Notes TEXT); WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<10001) INSERT INTO UnrelatedAudit SELECT 'not required for analysis' FROM n";
        command.ExecuteNonQuery();
    }
    var registrationSchema = Schema();
    var registrationHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(database)));
    var state = Path.Combine(directory.Path, "registration-state");
    var engine = new RegistrationEngine(state);
    var registration = engine.Create(executable);
    Check(Throws<ArgumentException>(() => engine.Create(executable.ToUpperInvariant())).Message.Contains("already registered"),
        "Case-insensitive duplicate registration must report the existing application.");
    Throws<ArgumentException>(() => engine.Create(Path.Combine(appDirectory, ".", "RestaurantLegacyApp.exe")));
    Throws<ArgumentException>(() => engine.Create(appDirectory));
    Check(engine.List().Count == 1 && engine.Get(registration.Id).GrantedScopes.Count == 0,
        "Duplicate attempts must not create jobs or grant authority.");
    Check(registration.Status == "AwaitingAuthorization" && registration.GrantedScopes.Count == 0 &&
        registration.Permission?.Path == appDirectory, "Path alone grants no read authority.");
    registration = engine.Resume(registration.Id);
    Check(registration.Permission is not null && registration.Status == "AwaitingAuthorization", "Resume cannot bypass initial consent.");
    registration = engine.Authorize(registration.Id);
    Check(registration.Status == "AwaitingAuthorization" && registration.Permission?.Path == database && registration.Source is null, "Referenced source outside installation requires exact consent.");
    engine = new RegistrationEngine(state);
    Check(engine.Get(registration.Id).Logs.Any(log => log.Operation == "Authorization" && log.Message.Contains(appDirectory)) &&
        engine.Get(registration.Id).Logs.Any(log => log.Operation == "Discovery" && log.Message.Contains(database)),
        "Authorization and discovered source history survive a bridge restart.");
    registration = engine.Authorize(registration.Id);
    Check(registration.Status == "Ready" && registration.Source?.Mappings.ContainsKey("staffRequests") == true &&
        registration.Connector == "reviewed-read-only-sqlite", registration.Message);
    var snapshot = engine.Snapshot(registration.Id);
    Check(snapshot.ContainsKey("Reservations") && !snapshot.ContainsKey("InventoryAvailability") &&
        !snapshot.ContainsKey("UnrelatedAudit") && engine.Get(registration.Id).LastReadAt is not null && Schema() == registrationSchema,
        "Unrelated large collections are neither read nor disclosed; registration is nonmutating.");
    Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(database))) == registrationHash, "Registration never modifies database bytes.");
    Check(engine.Get(registration.Id).Logs.Any(log => log.Operation == "Read") &&
        engine.Get(registration.Id).Logs.All(log => !log.Message.Contains("not required for analysis")),
        "Source-read operations are reviewable without exposing record contents.");
    var reservation = AddReservation(start, 1);
    Check(engine.Snapshot(registration.Id)["Reservations"].Any(r => r["Id"] == reservation.ToString()), "Changes made while AI is stopped reconcile.");
    DeleteReservation(reservation);
    Throws<ArgumentException>(() => engine.Create(@"C:\"));
    Throws<ArgumentException>(() => engine.Create(database + ":stream"));
    Throws<ArgumentException>(() => engine.Create("relative.exe"));
    var secondExecutable = Path.Combine(appDirectory, "OtherApp.exe");
    File.Copy(Environment.ProcessPath!, secondExecutable);
    var other = engine.Create(secondExecutable);
    Throws<ArgumentException>(() => engine.SelectApplication(other.Id, executable));
    Check(engine.Get(other.Id).InputPath == secondExecutable, "A rejected selection preserves the existing registration.");
    var thirdExecutable = Path.Combine(appDirectory, "ThirdApp.exe");
    File.Copy(Environment.ProcessPath!, thirdExecutable);
    registration = engine.SelectApplication(registration.Id, thirdExecutable);
    Check(registration.Id == engine.Get(registration.Id).Id && registration.Status == "AwaitingAuthorization" &&
        registration.Permission?.Path == database, "Selecting the executable preserves the job, but renews source consent.");
});
await suite.Run("One approval grants only the supplied application directory and exact external data source", () =>
{
    var installed = Path.Combine(directory.Path, "combined-app");
    Directory.CreateDirectory(installed);
    var executable = Path.Combine(installed, "App.exe");
    File.Copy(Environment.ProcessPath!, executable);
    var export = Path.Combine(directory.Path, "combined-data.json");
    File.WriteAllText(export, JsonSerializer.Serialize(new RawData { ["Reservations"] =
        [new() { ["Id"] = "one", ["StartsAt"] = start.ToString("O"), ["Guests"] = "2" }] }));
    var state = Path.Combine(directory.Path, "combined-state");
    var engine = new RegistrationEngine(state);
    var registration = engine.Create(executable, export);
    Check(registration.RequestedScopes.Count == 2 && registration.RequestedScopes[0].Path == installed &&
        registration.RequestedScopes[1].Path == export && registration.GrantedScopes.Count == 0 && registration.LastReadAt is null,
        "Both exact scopes are presented without reading either source.");
    engine = new RegistrationEngine(state);
    registration = engine.Resume(registration.Id);
    Check(registration.Status == "AwaitingAuthorization" && registration.RequestedScopes.Count == 2 &&
        registration.GrantedScopes.Count == 0 && registration.LastReadAt is null, "Restart and validation cannot bypass combined consent.");
    registration = engine.Authorize(registration.Id);
    Check(registration.Status == "Ready" && registration.Permission is null && registration.RequestedScopes.Count == 0 &&
        registration.GrantedScopes.Count == 2 && engine.Snapshot(registration.Id)["Reservations"].Count == 1,
        "A single approval grants both exact scopes and validates the supplied external source.");
    Check(new RegistrationEngine(state).Get(registration.Id).GrantedScopes.Select(p => p.Path).SequenceEqual(new[] { installed, export }),
        "Combined consent persists without broadening access to the source directory.");
    var otherExecutable = Path.Combine(installed, "Other.exe");
    File.Copy(Environment.ProcessPath!, otherExecutable);
    var missing = engine.Create(otherExecutable, Path.Combine(directory.Path, "missing-combined.json"));
    missing = engine.Authorize(missing.Id);
    Check(missing.Status == "NeedsInput" && missing.LastReadAt is null && missing.Permission is null,
        "A missing supplied source is an explicit failure, not a fallback or another consent step.");
    Throws<ArgumentException>(() => engine.Create(Path.Combine(installed, "Invalid.exe"), "relative.json"));
    Throws<ArgumentException>(() => engine.Create(Path.Combine(installed, "Invalid.exe"), Path.Combine(directory.Path, "data.txt")));
    var pending = engine.Create(Path.Combine(installed, "Pending.exe"), export);
    pending = engine.SelectSource(pending.Id, Path.Combine(directory.Path, "replacement.json"));
    Check(pending.RequestedScopes.Count == 0 && pending.GrantedScopes.Count == 0,
        "Changing the source cannot retain a stale bundled consent request.");
});
await suite.Run("Start discovers referenced SQLite files but one explicit approval is required for operational reads", () =>
{
    using var owner = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
    owner.Open();
    using (var observation = owner.CreateCommand())
    {
        observation.CommandText = "SELECT COUNT(*) FROM Reservations";
        observation.ExecuteScalar();
    }
    Check(File.Exists(database + "-wal") && File.Exists(database + "-shm"), "The simulated app keeps its own WAL sidecars available.");
    var installed = Path.Combine(directory.Path, "automatic-app");
    Directory.CreateDirectory(installed);
    var executable = Path.Combine(installed, "RestaurantLegacyApp.exe");
    File.Copy(Environment.ProcessPath!, executable);
    var config = Path.Combine(installed, "restaurant-data.json");
    File.WriteAllText(config, JsonSerializer.Serialize(new { databasePath = database }));
    File.WriteAllText(Path.Combine(installed, "RestaurantLegacyApp.deps.json"), "{");
    File.WriteAllText(Path.Combine(installed, "RestaurantLegacyApp.runtimeconfig.json"), "{");
    string DatabaseHash()
    {
        using var stream = new FileStream(database, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    var hash = DatabaseHash();
    var state = Path.Combine(directory.Path, "automatic-state");
    var engine = new RegistrationEngine(state);
    var registration = engine.Create(executable, discover: true);
    Check(registration.DiscoveryOnlyScope && registration.Status == "AwaitingAuthorization" &&
        registration.SourcePath == database && registration.LastReadAt is null && registration.Source is null &&
        registration.GrantedScopes.Count == 1 && registration.GrantedScopes[0].Kind == "directory",
        "Start permits metadata/configuration discovery but grants no operational file access.");
    Check(registration.DiscoveryFiles.SequenceEqual(new[] { executable, config }) &&
        registration.RequestedScopes.Select(p => p.Path).SequenceEqual(new[] { database, database + "-wal", database + "-shm" }),
        "The popup can list metadata files already read and every operational SQLite path before consent.");
    Throws<InvalidOperationException>(() => engine.Snapshot(registration.Id));
    engine = new RegistrationEngine(state);
    registration = engine.Resume(registration.Id);
    Check(registration.LastReadAt is null && registration.RequestedScopes.Count == 3, "Restart and validation do not grant data access.");
    registration = engine.Authorize(registration.Id);
    Check(registration.Status == "Ready" && registration.Permission is null && registration.RequestedScopes.Count == 0 &&
        registration.GrantedScopes.Count(p => p.Kind == "file") == 3 && engine.Snapshot(registration.Id).ContainsKey("Reservations"),
        "Authorize all grants exactly the listed operational files and reaches Ready.");
    Check(DatabaseHash() == hash, "Discovery and analysis do not change the database.");
});
await suite.Run("Metadata discovery does not read adjacent JSON operational exports before approval", () =>
{
    var installed = Path.Combine(directory.Path, "automatic-json-app");
    Directory.CreateDirectory(installed);
    var executable = Path.Combine(installed, "App.exe");
    File.Copy(Environment.ProcessPath!, executable);
    var export = Path.Combine(installed, "data.json");
    File.WriteAllText(export, "{");
    File.WriteAllText(Path.Combine(installed, "source.json"), JsonSerializer.Serialize(new { exportPath = export }));
    var engine = new RegistrationEngine(Path.Combine(directory.Path, "automatic-json-state"));
    var registration = engine.Create(executable, discover: true);
    Check(registration.Status == "AwaitingAuthorization" && registration.RequestedScopes.Single().Path == export &&
        !registration.DiscoveryFiles.Contains(export) && registration.LastReadAt is null,
        "An adjacent malformed export is discovered by path but not parsed under directory discovery consent.");
    registration = engine.Resume(registration.Id);
    Check(registration.Status == "AwaitingAuthorization" && registration.GrantedScopes.Count == 1,
        "Directory consent cannot silently grant data access inside the same directory.");
    registration = engine.Authorize(registration.Id);
    Check(registration.Status == "NeedsInput" && registration.Message.Contains("Discovery/validation failed"),
        "The malformed export is read only after Authorize all and fails explicitly.");
    File.WriteAllText(export, JsonSerializer.Serialize(new RawData { ["Reservations"] =
        [new() { ["Id"] = "one", ["StartsAt"] = start.ToString("O"), ["Guests"] = "2" }] }));
    Check(engine.Resume(registration.Id).Status == "Ready", "Repair reuses only the approved file scope.");
});
await suite.Run("Ambiguous automatic sources require selection and are never all authorized speculatively", () =>
{
    var installed = Path.Combine(directory.Path, "automatic-ambiguous-app");
    Directory.CreateDirectory(installed);
    var executable = Path.Combine(installed, "App.exe");
    File.Copy(Environment.ProcessPath!, executable);
    File.WriteAllText(Path.Combine(installed, "one.json"), "{");
    File.WriteAllText(Path.Combine(installed, "two.json"), "{");
    var engine = new RegistrationEngine(Path.Combine(directory.Path, "automatic-ambiguous-state"));
    var registration = engine.Create(executable, discover: true);
    Check(registration.Status == "NeedsInput" && registration.SourcePath is null && registration.LastReadAt is null &&
        registration.GrantedScopes.Count == 1 && registration.Candidates.Count == 2,
        "Discovery does not read or grant every candidate when the required source is ambiguous.");
});
await suite.Run("Concurrent duplicate starts create one persistent registration and logs remain bounded", () =>
{
    var state = Path.Combine(directory.Path, "duplicate-state");
    var engine = new RegistrationEngine(state);
    var executable = Path.Combine(directory.Path, "ConcurrentApp.exe");
    var rejected = 0;
    Parallel.For(0, 8, _ =>
    {
        try { engine.Create(executable); }
        catch (ArgumentException exception) when (exception.Message.Contains("already registered"))
        { Interlocked.Increment(ref rejected); }
    });
    Check(engine.List().Count == 1 && rejected == 7, "The uniqueness check and save must be atomic.");
    engine = new RegistrationEngine(state);
    Throws<ArgumentException>(() => engine.Create(executable));
    var registration = engine.List().Single();
    for (var index = 0; index < 60; index++) registration = engine.Resume(registration.Id);
    Check(registration.Logs.Count == 100 && registration.Status == "AwaitingAuthorization" &&
        registration.GrantedScopes.Count == 0 && registration.Logs.Any(log => log.Operation == "Validate"),
        "Repeated validation retains bounded history without reading an unauthorized application.");
    var directoryEngine = new RegistrationEngine(Path.Combine(directory.Path, "directory-duplicate-state"));
    directoryEngine.Create(Path.Combine(directory.Path, "directory-app"));
    Throws<ArgumentException>(() => directoryEngine.Create(Path.Combine(directory.Path, "directory-app", "App.exe")));
});
await suite.Run("Removing one or all registrations persists, revokes saved scopes, and leaves external files untouched", () =>
{
    var appDirectory = Path.Combine(directory.Path, "removal-app");
    Directory.CreateDirectory(appDirectory);
    var executable = Path.Combine(appDirectory, "App.exe");
    File.Copy(Environment.ProcessPath!, executable);
    var export = Path.Combine(appDirectory, "data.json");
    File.WriteAllText(export, JsonSerializer.Serialize(new RawData { ["Reservations"] =
        [new() { ["Id"] = "one", ["StartsAt"] = start.ToString("O"), ["Guests"] = "2" }] }));
    File.WriteAllText(Path.Combine(appDirectory, "source.json"), JsonSerializer.Serialize(new { exportPath = export }));
    var dataHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(export)));
    var executableHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable)));
    var state = Path.Combine(directory.Path, "removal-state");
    var engine = new RegistrationEngine(state);
    var ready = engine.Authorize(engine.Create(executable).Id);
    Check(ready.Status == "Ready" && ready.GrantedScopes.Count > 0, ready.Message);
    var pending = engine.Create(Path.Combine(appDirectory, "OtherApp.exe"));
    engine.Remove(ready.Id);
    Throws<KeyNotFoundException>(() => engine.Snapshot(ready.Id));
    engine = new RegistrationEngine(state);
    Check(engine.List().Single().Id == pending.Id && engine.Get(pending.Id).Logs.Count == pending.Logs.Count,
        "Removing one registration persists without changing the other pending registration.");
    var persisted = File.ReadAllText(Path.Combine(state, "registrations.json"));
    Throws<KeyNotFoundException>(() => engine.Remove(ready.Id));
    Check(File.ReadAllText(Path.Combine(state, "registrations.json")) == persisted, "Removing a missing ID must not change saved state.");
    var replacement = engine.Create(executable);
    Check(replacement.Id != ready.Id && replacement.GrantedScopes.Count == 0 && replacement.Status == "AwaitingAuthorization",
        "Registering the removed application starts fresh, without reusing its permissions.");
    engine.RemoveAll();
    engine = new RegistrationEngine(state);
    Check(engine.List().Count == 0, "All includes pending registrations and survives restart.");
    engine.RemoveAll();
    Check(engine.List().Count == 0 && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(export))) == dataHash &&
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable))) == executableHash,
        "Repeated remove-all is safe and neither source data nor the executable is deleted or modified.");
});
await suite.Run("Malformed registered JSON marks prior observations stale and resumes after repair", () =>
{
    var appDirectory = Path.Combine(directory.Path, "export-app");
    Directory.CreateDirectory(appDirectory);
    var executable = Path.Combine(appDirectory, "ExportApp.exe");
    File.Copy(Environment.ProcessPath!, executable);
    var export = Path.Combine(appDirectory, "data.json");
    var content = JsonSerializer.Serialize(new RawData { ["Reservations"] =
        [new() { ["Id"] = "one", ["StartsAt"] = start.ToString("O"), ["Guests"] = "2" }] });
    File.WriteAllText(export, content);
    File.WriteAllText(Path.Combine(appDirectory, "source.json"), JsonSerializer.Serialize(new { exportPath = export }));
    var engine = new RegistrationEngine(Path.Combine(directory.Path, "export-state"));
    var registration = engine.Authorize(engine.Create(executable).Id);
    Check(registration.Status == "Ready", registration.Message);
    var observed = registration.LastReadAt;
    File.WriteAllText(export, "{");
    Throws<JsonException>(() => engine.Snapshot(registration.Id));
    Check(engine.Get(registration.Id).Status == "NeedsInput" && engine.Get(registration.Id).LastReadAt == observed,
        "A failed read preserves previous observation time without claiming fresh connectivity.");
    Check(new RegistrationEngine(Path.Combine(directory.Path, "export-state")).Get(registration.Id).Logs
        .Any(log => log.Message.Contains("Source read failed")), "Failed source reads are saved for Logs review.");
    File.WriteAllText(export, content);
    Check(engine.Resume(registration.Id).Status == "Ready" && engine.Snapshot(registration.Id)["Reservations"].Count == 1, "Repair resumes the same registration.");
});
await SqlServerChecks.Run(suite, directory.Path);
await TabularRegistrationChecks.Run(suite, directory.Path);
return suite.Finish();
