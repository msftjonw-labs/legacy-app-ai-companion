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
    Check(registration.Status == "AwaitingAuthorization" && registration.GrantedScopes.Count == 0 &&
        registration.Permission?.Path == appDirectory, "Path alone grants no read authority.");
    registration = engine.Resume(registration.Id);
    Check(registration.Permission is not null && registration.Status == "AwaitingAuthorization", "Resume cannot bypass initial consent.");
    registration = engine.Authorize(registration.Id);
    Check(registration.Status == "AwaitingAuthorization" && registration.Permission?.Path == database && registration.Source is null, "Referenced source outside installation requires exact consent.");
    engine = new RegistrationEngine(state);
    registration = engine.Authorize(registration.Id);
    Check(registration.Status == "Ready" && registration.Source?.Mappings.ContainsKey("staffRequests") == true &&
        registration.Connector == "reviewed-read-only-sqlite", registration.Message);
    var snapshot = engine.Snapshot(registration.Id);
    Check(snapshot.ContainsKey("Reservations") && !snapshot.ContainsKey("InventoryAvailability") &&
        !snapshot.ContainsKey("UnrelatedAudit") && engine.Get(registration.Id).LastReadAt is not null && Schema() == registrationSchema,
        "Unrelated large collections are neither read nor disclosed; registration is nonmutating.");
    Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(database))) == registrationHash, "Registration never modifies database bytes.");
    var reservation = AddReservation(start, 1);
    Check(engine.Snapshot(registration.Id)["Reservations"].Any(r => r["Id"] == reservation.ToString()), "Changes made while AI is stopped reconcile.");
    DeleteReservation(reservation);
    Throws<ArgumentException>(() => engine.Create(@"C:\"));
    Throws<ArgumentException>(() => engine.Create(database + ":stream"));
    Throws<ArgumentException>(() => engine.Create("relative.exe"));
    var secondExecutable = Path.Combine(appDirectory, "OtherApp.exe");
    File.Copy(Environment.ProcessPath!, secondExecutable);
    registration = engine.SelectApplication(registration.Id, secondExecutable);
    Check(registration.Id == engine.Get(registration.Id).Id && registration.Status == "AwaitingAuthorization" &&
        registration.Permission?.Path == database, "Selecting the executable preserves the job, but renews source consent.");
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
    File.WriteAllText(export, content);
    Check(engine.Resume(registration.Id).Status == "Ready" && engine.Snapshot(registration.Id)["Reservations"].Count == 1, "Repair resumes the same registration.");
});
return suite.Finish();
