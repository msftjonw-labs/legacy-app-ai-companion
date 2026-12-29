using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Xml.Linq;
using LegacyAI.AdapterFramework;
using LegacyAI.Adapters.SqlServer;
using LegacyAI.BusinessRules;
using LegacyAI.Contracts;
using LegacyAI.SnapshotPublisher;
using LegacyAI.Tests;
using Microsoft.Data.SqlClient;
using static LegacyAI.Tests.TestSuite;

internal static class SqlServerChecks
{
    public static async Task Run(TestSuite suite, string root)
    {
        const string testPassword = "fixture-password-not-a-real-credential";
        var config = Path.Combine(root, "sqlserver.config.json");
        void Configure(string server = "localhost", string database = "Restaurant", bool windows = false) =>
            File.WriteAllText(config, JsonSerializer.Serialize(new
            {
                ConnectionStrings = new { Operations = windows
                    ? $"Server={server};Database={database};Integrated Security=true"
                    : $"Server={server};Database={database};User ID=fixture-reader;Password={testPassword};Authentication=Sql Password" }
            }));
        Configure();
        var reference = SqlServerConfiguration.Discover(config).Single();
        var source = new SourceDefinition
        {
            Id = "sql-fixture", ApplicationId = "restaurant", AdapterType = "sqlserver", TimeZone = "UTC",
            SqlServer = reference,
            Mappings = new() { ["reservations"] = new() { Collection = "dbo.Reservations",
                Fields = new() { ["id"] = "Id", ["startsAt"] = "StartsAt", ["guests"] = "Guests" } } }
        };
        var authorization = new SourceAuthorization([root], [], [reference.Scope]);

        await suite.Run("SQL Server requires exact database approval before opening a connection", async () =>
        {
            var opened = 0;
            var denied = new SqlServerAdapter(new SourceAuthorization([root], []), () => { opened++; return new FixtureConnection(); });
            var exception = await ThrowsAsync<AdapterException>(() => denied.DiscoverAsync(source, default));
            Check(exception.Code == "unauthorized_database" && opened == 0, "Directory permission cannot authorize a database.");
            var wrong = source with { SqlServer = reference with { Database = "Other" } };
            exception = await ThrowsAsync<AdapterException>(() => new SqlServerAdapter(authorization).DiscoverAsync(wrong, default));
            Check(exception.Code == "unauthorized_database", "A different database cannot reuse approval.");
            foreach (var changed in new[] { reference with { Database = "restaurant" }, reference with { IntegratedSecurity = true } })
            {
                exception = await ThrowsAsync<AdapterException>(() => new SqlServerAdapter(authorization)
                    .DiscoverAsync(source with { SqlServer = changed }, default));
                Check(exception.Code == "unauthorized_database", "Database casing and authentication changes require exact fresh consent.");
            }
        });
        await suite.Run("SQL Server reads only mapped fields in one bounded snapshot and reconciles deletions", async () =>
        {
            var connection = new FixtureConnection();
            var adapter = new SqlServerAdapter(authorization, () => connection);
            var first = await adapter.ReadAsync(source, null, default);
            Check(first.Snapshot.Reservations.Single().Guests == 8 && connection.Isolation == IsolationLevel.Snapshot &&
                connection.Commits == 1 && connection.Writes == 0, "Actual reader output normalizes within a committed snapshot.");
            var recommendations = new RestaurantRules().Evaluate(first.Snapshot, new DateOnly(2026, 12, 21), source.TimeZone, source.Rules);
            Check(recommendations.Single(item => item.Context.StartsAt == first.Snapshot.Reservations[0].StartsAt).Context.Covers == 8,
                "SQL Server records feed the same reviewed deterministic analysis semantics.");
            Check(connection.Commands.Count == 2 && connection.Commands[1].Contains("SELECT TOP (10001) [Id],[StartsAt],[Guests] FROM [dbo].[Reservations]") &&
                !connection.Commands[1].Contains("Unrelated"), "Only reviewed fields are selected; no unrelated records are queried.");
            var again = await adapter.ReadAsync(source, first.Snapshot.ChangeToken, default);
            Check(!again.Changed, "Unchanged SQL rows have a stable token.");
            connection.Rows.Clear();
            var deletion = await adapter.ReadAsync(source, first.Snapshot.ChangeToken, default);
            Check(deletion.Changed && deletion.Snapshot.Reservations.Count == 0, "Full reconciliation includes deletions.");
            var settings = new SqlConnectionStringBuilder(connection.ConnectionString);
            Check(settings.ApplicationIntent == ApplicationIntent.ReadOnly && settings.Encrypt == SqlConnectionEncryptOption.Mandatory &&
                !settings.TrustServerCertificate && !settings.PersistSecurityInfo && !settings.Enlist && !settings.Pooling,
                "Connections use TLS with certificate validation and no ambient transaction or credential persistence.");
        });
        await suite.Run("SQL Server rejects unmapped columns, oversized rows, schemas and fields", async () =>
        {
            var connection = new FixtureConnection();
            var adapter = new SqlServerAdapter(authorization, () => connection);
            var wrong = source with { Mappings = new() { ["reservations"] = source.Mappings["reservations"] with
                { Fields = new() { ["id"] = "Id", ["startsAt"] = "StartsAt", ["guests"] = "Guests];DELETE" } } } };
            var exception = await ThrowsAsync<AdapterException>(() => adapter.ReadAsync(wrong, null, default));
            Check(exception.Code == "mapping" && connection.Commands.Count == 1, "Unverified identifiers are never queried.");
            connection.Rows = Enumerable.Range(0, Normalizer.MaxRows).Select(index => new object[]
                { index.ToString(), DateTimeOffset.Parse("2026-12-25T18:00:00Z"), 8 }).ToList();
            Check((await adapter.ReadAsync(source, null, default)).Snapshot.Reservations.Count == 10000,
                "The exact 10000-row boundary is accepted without loss.");
            connection.Rows.Add(new object[] { "overflow", DateTimeOffset.Parse("2026-12-25T18:00:00Z"), 8 });
            exception = await ThrowsAsync<AdapterException>(() => adapter.ReadAsync(source, null, default));
            Check(exception.Code == "row_limit", "10001 rows fail instead of truncating.");
            connection.Rows = [new object[] { new string('x', 1025), DateTimeOffset.UtcNow, 8 }];
            exception = await ThrowsAsync<AdapterException>(() => adapter.ReadAsync(source, null, default));
            Check(exception.Code == "invalid_data", "Oversized scalar fields fail before normalization.");
            connection.Schema = Enumerable.Range(0, 101).ToDictionary(index => "dbo.Table" + index,
                _ => new[] { "Id" });
            exception = await ThrowsAsync<AdapterException>(() => adapter.DiscoverAsync(source, default));
            Check(exception.Code == "schema_limit", "101 visible collections fail explicitly.");
            connection.Schema = new() { ["dbo.Reservations"] = Enumerable.Range(0, 257).Select(index => "Column" + index).ToArray() };
            exception = await ThrowsAsync<AdapterException>(() => adapter.DiscoverAsync(source, default));
            Check(exception.Code == "schema_limit", "257 columns fail explicitly.");
        });
        await suite.Run("SQL Server quotes schema identifiers and sanitizes provider failures", async () =>
        {
            var connection = new FixtureConnection { Schema = new() { ["dbo.Res]ervations"] = ["Id", "StartsAt", "Guests"] } };
            var mapped = source with { Mappings = new() { ["reservations"] = source.Mappings["reservations"] with { Collection = "dbo.Res]ervations" } } };
            var adapter = new SqlServerAdapter(authorization, () => connection);
            _ = await adapter.ReadAsync(mapped, null, default);
            Check(connection.Commands.Last().Contains("[dbo].[Res]]ervations]"), "SQL identifiers are bracket-escaped.");
            connection.FailOpen = true;
            var health = await adapter.ValidateAsync(source, default);
            Check(!health.Healthy && health.Status == "sqlserver_read" && !health.Message.Contains(testPassword),
                "Provider failure exposes an actionable error without its sensitive message.");
            connection.FailOpen = false;
            connection.FailScalar = true;
            var scalarFailure = await ThrowsAsync<AdapterException>(() => adapter.ReadAsync(mapped, null, default));
            Check(scalarFailure.Code == "invalid_data" && !scalarFailure.Message.Contains(testPassword),
                "Unrepresentable SQL scalar values fail explicitly without exposing the provider message.");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await ThrowsAsync<OperationCanceledException>(() => adapter.DiscoverAsync(source, cancelled.Token));
        });
        await suite.Run("SQL Server uses discovered identifier casing and rejects case-ambiguous schemas", async () =>
        {
            var connection = new FixtureConnection();
            var adapter = new SqlServerAdapter(authorization, () => connection);
            var differentlyCased = source with { Mappings = new() { ["reservations"] = new()
                { Collection = "DBO.RESERVATIONS", Fields = new() { ["id"] = "ID", ["startsAt"] = "STARTSAT", ["guests"] = "GUESTS" } } } };
            Check((await adapter.ReadAsync(differentlyCased, null, default)).Snapshot.Reservations.Count == 1 &&
                connection.Commands.Last().Contains("[Id],[StartsAt],[Guests] FROM [dbo].[Reservations]"),
                "Queries use actual discovered names even on case-sensitive databases.");
            connection.Schema = new() { ["dbo.Table"] = ["Id"], ["dbo.table"] = ["Id"] };
            var failure = await ThrowsAsync<AdapterException>(() => adapter.DiscoverAsync(source, default));
            Check(failure.Code == "schema", "Case-ambiguous collection names cannot silently merge.");
            connection.Schema = new() { ["dbo.Table"] = ["Id", "ID"] };
            failure = await ThrowsAsync<AdapterException>(() => adapter.DiscoverAsync(source, default));
            Check(failure.Code == "schema", "Case-ambiguous field names cannot silently merge.");
        });
        await suite.Run("SQL Server datetime values use the configured timezone and reject ambiguous local times", async () =>
        {
            var connection = new FixtureConnection { TimestampType = typeof(DateTime),
                Rows = [new object[] { "local", new DateTime(2026, 12, 25, 18, 0, 0), 8 }] };
            var adapter = new SqlServerAdapter(authorization, () => connection);
            var result = await adapter.ReadAsync(source, null, default);
            Check(result.Snapshot.Reservations.Single().StartsAt == DateTimeOffset.Parse("2026-12-25T18:00:00Z"),
                "Offset-less SQL timestamps are interpreted in the configured source timezone.");
            connection.Rows = [new object[] { "ambiguous", new DateTime(2026, 11, 1, 1, 30, 0), 8 }];
            var exception = await ThrowsAsync<AdapterException>(() => adapter.ReadAsync(source with { TimeZone = "Pacific Standard Time" }, null, default));
            Check(exception.Code == "invalid_data", "Ambiguous daylight-saving timestamps require datetimeoffset values.");
        });
        await suite.Run("Real SQL Server provider loads and reports unavailable loopback service without exposing credentials", async () =>
        {
            Configure(server: "tcp:127.0.0.1,1");
            try
            {
                var localReference = SqlServerConfiguration.Discover(config).Single();
                var adapter = new SqlServerAdapter(new SourceAuthorization([root], [], [localReference.Scope]));
                var health = await adapter.ValidateAsync(source with { SqlServer = localReference }, default);
                Check(!health.Healthy && health.Status == "sqlserver_read" && !health.Message.Contains(testPassword),
                    "The actual SqlClient provider handles connection failure with redacted actionable status.");
            }
            finally { Configure(); }
        });
        await suite.Run("SQL Server registration discovers both authentication modes without reading before approval", () =>
        {
            foreach (var windows in new[] { false, true })
            {
                var installed = Path.Combine(root, "sql-app-" + windows);
                Directory.CreateDirectory(installed);
                var executable = Path.Combine(installed, "App.exe");
                File.Copy(Environment.ProcessPath!, executable);
                var localConfig = windows ? executable + ".config" : Path.Combine(installed, "appsettings.json");
                var declared = windows ? @"Server=.\SQLEXPRESS;Database=Restaurant;Integrated Security=true" :
                    $"Server=localhost;Database=Restaurant;User ID=fixture-reader;Password={testPassword}";
                void WriteConfig(string connection)
                {
                    if (windows)
                        new XDocument(new XElement("configuration", new XElement("connectionStrings",
                            new XElement("add", new XAttribute("name", "Operations"), new XAttribute("providerName", "System.Data.SqlClient"),
                                new XAttribute("connectionString", connection))))).Save(localConfig);
                    else File.WriteAllText(localConfig, JsonSerializer.Serialize(new { ConnectionStrings = new { Operations = connection } }));
                }
                WriteConfig(declared);
                var connection = new FixtureConnection();
                var state = Path.Combine(root, "sql-state-" + windows);
                var created = 0;
                RegistrationEngine Engine() => new(state, allowed => new SqlServerAdapter(allowed, () => { created++; return connection; }));
                var engine = Engine();
                var registration = engine.Create(executable, discover: true);
                Check(registration.Status == "AwaitingAuthorization" && registration.Permission?.Kind == "database" &&
                    registration.RequestedScopes.Count == 1 && registration.SqlServer?.IntegratedSecurity == windows &&
                    registration.DiscoveryFiles.Contains(localConfig) && created == 0 && registration.LastReadAt is null,
                    $"Start identifies one exact database without connecting ({windows}; {registration.Status}; {registration.Message}; connections={created}).");
                engine = Engine();
                registration = engine.Resume(registration.Id);
                Check(registration.Status == "AwaitingAuthorization" && created == 0, "Restart/Validate cannot bypass database consent.");
                registration = engine.Resolve(registration.Id);
                Check(created == 0 && registration.Resolution?.Status == "authorization_required" &&
                    registration.Resolution.Actions.Any(action => action.Target == registration.SqlServer!.Scope &&
                        action.RequiresAuthorization && !action.Executed), "Resolve lists exact SQL scope without connecting before consent.");
                registration = engine.Authorize(registration.Id);
                Check(registration.Status == "Ready" && registration.Connector == "reviewed-read-only-sqlserver" &&
                    engine.Snapshot(registration.Id)["dbo.Reservations"].Count == 1, registration.Message);
                var genericSchema = engine.Schema(registration.Id);
                var genericPlan = new TabularPlan { Collection = "dbo.Reservations", Measures = [new("Count", "count")] };
                var genericResult = TabularAnalysis.Execute("Count records", genericSchema, genericPlan, engine.Tabular(registration.Id, genericPlan));
                Check(genericResult.Rows.Single()["Count"] == "1" && connection.Commands.Last().Contains("SELECT TOP (10001) 1 FROM"),
                    "SQL Server general analysis reads row counts without a business entity mapping.");
                Check(new SqlConnectionStringBuilder(connection.ConnectionString).IntegratedSecurity == windows,
                    "Both configured authentication modes reach the database reader.");
                var saved = File.ReadAllText(Path.Combine(state, "registrations.json"));
                Check(!saved.Contains(testPassword) && !JsonSerializer.Serialize(engine.List()).Contains(testPassword),
                    "Credentials never enter persisted registrations, logs, or registration responses.");
                registration = engine.Resolve(registration.Id);
                Check(registration.Resolution?.Status == "resolved", "Already-authorized SQL validation can rebuild Companion connector state.");
                var before = created;
                WriteConfig(declared.Replace("Database=Restaurant", "Database=Changed"));
                var failure = Throws<AdapterException>(() => engine.Snapshot(registration.Id));
                Check(failure.Code == "sqlserver_source_changed" && created == before &&
                    engine.Get(registration.Id).Status == "NeedsInput" && engine.Get(registration.Id).Resolution is null,
                    "Changed targets fail before opening a connection and invalidate stale resolution reports.");
                registration = engine.Resolve(registration.Id);
                Check(registration.Status == "AwaitingAuthorization" && registration.Permission!.Path.Contains("/Changed?") &&
                    created == before && registration.Resolution?.Status == "authorization_required",
                    "Resolve repairs stale Companion source state but a changed database requests fresh exact consent.");
                registration = engine.Authorize(registration.Id);
                Check(registration.Status == "Ready", registration.Message);
                before = created;
                WriteConfig(windows
                    ? $"Server=.\\SQLEXPRESS;Database=Changed;User ID=fixture-reader;Password={testPassword}"
                    : "Server=localhost;Database=Changed;Integrated Security=true");
                Throws<AdapterException>(() => engine.Snapshot(registration.Id));
                registration = engine.Resume(registration.Id);
                Check(registration.Status == "AwaitingAuthorization" && created == before,
                    "Switching authentication modes cannot silently reuse the original approval.");
                Check(engine.Authorize(registration.Id).Status == "Ready", "A changed authentication mode works after explicit approval.");
                WriteConfig(windows
                    ? $"Server=.\\SQLEXPRESS;Database=changed;User ID=fixture-reader;Password={testPassword}"
                    : "Server=localhost;Database=changed;Integrated Security=true");
                registration = engine.Resume(registration.Id);
                Check(registration.Status == "AwaitingAuthorization" && engine.Authorize(registration.Id).Status == "Ready",
                    "A differently cased database receives its own exact grant, rather than looping on the old approval.");
                engine.RemoveAll();
                Check(Engine().List().Count == 0 && File.Exists(localConfig), "Removal clears database approvals without touching app configuration.");
            }
        });
        await suite.Run("SQL Server discovery rejects ambiguous references and unsafe configuration without leaking credentials", () =>
        {
            var installed = Path.Combine(root, "sql-ambiguous-app");
            Directory.CreateDirectory(installed);
            var executable = Path.Combine(installed, "App.exe");
            File.Copy(Environment.ProcessPath!, executable);
            var localConfig = Path.Combine(installed, "source.json");
            File.WriteAllText(localConfig, JsonSerializer.Serialize(new { ConnectionStrings = new
            {
                First = "Server=localhost;Database=One;Integrated Security=true",
                Second = "Server=localhost;Database=Two;Integrated Security=true"
            } }));
            var created = 0;
            var engine = new RegistrationEngine(Path.Combine(root, "sql-ambiguous-state"),
                allowed => { created++; return new SqlServerAdapter(allowed); });
            var registration = engine.Create(executable, discover: true);
            Check(registration.Status == "NeedsInput" && registration.RequestedScopes.Count == 0 && created == 0,
                "Multiple connection strings are not selected or authorized speculatively.");
            File.WriteAllText(localConfig, JsonSerializer.Serialize(new { ConnectionStrings = new
                { First = "Server=localhost;Database=One;Integrated Security=true" } }));
            var secondConfig = Path.Combine(installed, "second.config.json");
            File.WriteAllText(secondConfig, JsonSerializer.Serialize(new { ConnectionStrings = new
                { Second = "Server=localhost;Database=Two;Integrated Security=true" } }));
            registration = engine.Resume(registration.Id);
            Check(registration.Status == "NeedsInput" && registration.Candidates.Count == 2 && created == 0,
                "All associated configuration files are examined before choosing a database.");
            File.Delete(secondConfig);
            File.WriteAllText(localConfig, JsonSerializer.Serialize(new { ConnectionStrings = new
                { Operations = $"Server=localhost;Database=One;UnknownOption={testPassword}" } }));
            registration = engine.Resume(registration.Id);
            Check(registration.Status == "NeedsInput" && !registration.Message.Contains(testPassword), "Malformed credentials/configuration are redacted.");
            var content = File.ReadAllText(localConfig);
            registration = engine.Resolve(registration.Id);
            Check(registration.Resolution?.Status == "manual_action_required" &&
                registration.Resolution.Actions.Any(action => action.Target == localConfig && !action.Executed) &&
                !JsonSerializer.Serialize(registration).Contains(testPassword) && File.ReadAllText(localConfig) == content && created == 0,
                "Resolve lists configuration correction as manual, keeps credentials redacted, and edits nothing.");
            var xml = Path.Combine(installed, "unsafe.config");
            File.WriteAllText(xml, "<!DOCTYPE configuration [<!ENTITY x SYSTEM 'file:///C:/outside'>]><configuration>&x;</configuration>");
            Check(Throws<AdapterException>(() => SqlServerConfiguration.Discover(xml)).Code == "sqlserver_configuration", "XML DTD/external entities are prohibited.");
            Configure(database: "Restaurant;AttachDbFilename=C:\\unapproved.mdf");
            Check(Throws<AdapterException>(() => SqlServerConfiguration.Discover(config)).Code == "sqlserver_configuration",
                "Attached database files cannot bypass file authorization.");
            Configure();
        });

        var liveConfig = Environment.GetEnvironmentVariable("LEGACYAI_TEST_SQLSERVER_CONFIG");
        if (liveConfig is not null && Environment.GetEnvironmentVariable("LEGACYAI_TEST_SQLSERVER_APPROVED") == "true")
            await suite.Run("Live explicitly authorized SQL Server schema and mapped snapshot", async () =>
            {
                var liveReference = SqlServerConfiguration.Discover(liveConfig).Single();
                var liveSource = source with { SqlServer = liveReference };
                var adapter = new SqlServerAdapter(new SourceAuthorization([Path.GetDirectoryName(liveConfig)!], [], [liveReference.Scope]));
                var schema = await adapter.DiscoverAsync(liveSource, default);
                liveSource = liveSource with { Mappings = RestaurantMappingSuggestions.Suggest(schema.Collections).ToDictionary() };
                var result = await adapter.ReadAsync(liveSource, null, default);
                Check(result.Snapshot.AvailableEntities!.Contains("reservations"), "Live schema supports reviewed restaurant mappings.");
            });
        else Console.WriteLine("SKIP: Live SQL Server check needs LEGACYAI_TEST_SQLSERVER_CONFIG and explicit LEGACYAI_TEST_SQLSERVER_APPROVED=true. Provider fixtures are not a real-server test.");
    }

    private sealed class FixtureConnection : DbConnection
    {
        private string connectionString = "";
        private ConnectionState state;
        [AllowNull]
        public override string ConnectionString { get => connectionString; set => connectionString = value ?? ""; }
        public override string Database => "Restaurant";
        public override string DataSource => "fixture";
        public override string ServerVersion => "fixture";
        public override ConnectionState State => state;
        public Dictionary<string, string[]> Schema { get; set; } = new()
            { ["dbo.Reservations"] = ["Id", "StartsAt", "Guests"], ["dbo.Unrelated"] = ["Sensitive"] };
        public List<object[]> Rows { get; set; } = [new object[] { "one", DateTimeOffset.Parse("2026-12-25T18:00:00Z"), 8 }];
        public Type TimestampType { get; set; } = typeof(DateTimeOffset);
        public List<string> Commands { get; } = [];
        public IsolationLevel Isolation { get; private set; }
        public int Commits { get; set; }
        public int Writes { get; set; }
        public bool FailOpen { get; set; }
        public bool FailScalar { get; set; }
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() => state = ConnectionState.Closed;
        public override void Open()
        {
            if (FailOpen) throw new FixtureException("fixture-password-not-a-real-credential");
            state = ConnectionState.Open;
        }
        public override Task OpenAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); Open(); return Task.CompletedTask; }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        { Isolation = isolationLevel; return new FixtureTransaction(this, isolationLevel); }
        protected override DbCommand CreateDbCommand() => new FixtureCommand(this);
    }

    private sealed class FixtureException(string message) : DbException(message);

    private sealed class FixtureTransaction(FixtureConnection connection, IsolationLevel isolation) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => isolation;
        protected override DbConnection DbConnection => connection;
        public override void Commit() => connection.Commits++;
        public override void Rollback() { }
    }

    private sealed class FixtureCommand(FixtureConnection connection) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbTransaction? DbTransaction { get; set; }
        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
        public override void Cancel() { }
        public override int ExecuteNonQuery() { connection.Writes++; throw new InvalidOperationException("Writes are forbidden."); }
        public override object ExecuteScalar() => throw new NotSupportedException();
        public override void Prepare() => throw new NotSupportedException();
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            connection.Commands.Add(CommandText);
            var table = new DataTable();
            if (CommandText.Contains("sys.objects"))
            {
                table.Columns.Add("Schema", typeof(string)); table.Columns.Add("Table", typeof(string)); table.Columns.Add("Column", typeof(string));
                foreach (var entry in connection.Schema)
                {
                    var parts = entry.Key.Split('.', 2);
                    foreach (var field in entry.Value) table.Rows.Add(parts[0], parts[1], field);
                }
            }
            else
            {
                Check(CommandText.StartsWith("SELECT TOP (10001)") &&
                    connection.Schema.Keys.Any(key =>
                    {
                        var parts = key.Split('.', 2);
                        return CommandText.EndsWith($"FROM [{parts[0].Replace("]", "]]")}].[{parts[1].Replace("]", "]]")}]");
                    }), "Only verified schema-qualified SELECT queries are executed.");
                table.Columns.Add("Id", typeof(string)); table.Columns.Add("StartsAt", connection.TimestampType); table.Columns.Add("Guests", typeof(int));
                foreach (var row in connection.Rows) table.Rows.Add(row);
            }
            return new FixtureReader(table.CreateDataReader(), connection.FailScalar);
        }
    }

    private sealed class FixtureReader(DbDataReader reader, bool failScalar) : DbDataReader
    {
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
        {
            var value = reader.GetString(ordinal);
            if (buffer is null) return value.Length;
            var count = Math.Min(length, value.Length - (int)dataOffset);
            value.CopyTo((int)dataOffset, buffer, bufferOffset, count);
            return count;
        }
        public override object this[int ordinal] => reader[ordinal];
        public override object this[string name] => reader[name];
        public override int Depth => reader.Depth;
        public override int FieldCount => reader.FieldCount;
        public override bool HasRows => reader.HasRows;
        public override bool IsClosed => reader.IsClosed;
        public override int RecordsAffected => reader.RecordsAffected;
        public override bool GetBoolean(int ordinal) => reader.GetBoolean(ordinal);
        public override byte GetByte(int ordinal) => reader.GetByte(ordinal);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
            reader.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
        public override char GetChar(int ordinal) => reader.GetChar(ordinal);
        public override string GetDataTypeName(int ordinal) => reader.GetDataTypeName(ordinal);
        public override DateTime GetDateTime(int ordinal) => reader.GetDateTime(ordinal);
        public override decimal GetDecimal(int ordinal) => reader.GetDecimal(ordinal);
        public override double GetDouble(int ordinal) => reader.GetDouble(ordinal);
        public override System.Collections.IEnumerator GetEnumerator() => ((System.Collections.IEnumerable)reader).GetEnumerator();
        public override Type GetFieldType(int ordinal) => reader.GetFieldType(ordinal);
        public override float GetFloat(int ordinal) => reader.GetFloat(ordinal);
        public override Guid GetGuid(int ordinal) => reader.GetGuid(ordinal);
        public override short GetInt16(int ordinal) => reader.GetInt16(ordinal);
        public override int GetInt32(int ordinal) => reader.GetInt32(ordinal);
        public override long GetInt64(int ordinal) => reader.GetInt64(ordinal);
        public override string GetName(int ordinal) => reader.GetName(ordinal);
        public override int GetOrdinal(string name) => reader.GetOrdinal(name);
        public override string GetString(int ordinal) => reader.GetString(ordinal);
        public override object GetValue(int ordinal) => failScalar
            ? throw new OverflowException("fixture-password-not-a-real-credential") : reader.GetValue(ordinal);
        public override int GetValues(object[] values) => reader.GetValues(values);
        public override bool IsDBNull(int ordinal) => reader.IsDBNull(ordinal);
        public override bool NextResult() => reader.NextResult();
        public override bool Read() => reader.Read();
        public override void Close() => reader.Close();
        protected override void Dispose(bool disposing) { if (disposing) reader.Dispose(); base.Dispose(disposing); }
    }
}
