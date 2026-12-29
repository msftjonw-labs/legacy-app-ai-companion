using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LegacyAI.AdapterFramework;
using LegacyAI.Adapters.SqlServer;
using LegacyAI.BusinessRules;
using LegacyAI.Contracts;
using Microsoft.Data.Sqlite;

namespace LegacyAI.SnapshotPublisher;

public sealed class RegistrationEngine
{
    private readonly string file;
    private readonly object gate = new();
    private readonly Dictionary<string, AppRegistration> registrations;
    private readonly Func<SourceAuthorization, SqlServerAdapter> sqlServerFactory;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public RegistrationEngine(string state, Func<SourceAuthorization, SqlServerAdapter>? sqlServerFactory = null)
    {
        this.sqlServerFactory = sqlServerFactory ?? (authorization => new SqlServerAdapter(authorization));
        Directory.CreateDirectory(state);
        file = Path.Combine(state, "registrations.json");
        registrations = File.Exists(file)
            ? JsonSerializer.Deserialize<Dictionary<string, AppRegistration>>(File.ReadAllText(file), Json)
                ?? throw new InvalidDataException("Registration state is empty.")
            : new();
    }

    public IReadOnlyList<AppRegistration> List()
    {
        lock (gate) return registrations.Values.OrderBy(r => r.DisplayName).ToArray();
    }

    public AppRegistration Get(string id)
    {
        lock (gate) return registrations.GetValueOrDefault(id) ?? throw new KeyNotFoundException("Registration not found.");
    }

    public void Remove(string id)
    {
        lock (gate)
        {
            var remaining = new Dictionary<string, AppRegistration>(registrations);
            if (!remaining.Remove(id)) throw new KeyNotFoundException("Registration not found.");
            Persist(remaining);
            registrations.Remove(id);
        }
    }

    public void RemoveAll()
    {
        lock (gate)
        {
            Persist(new Dictionary<string, AppRegistration>());
            registrations.Clear();
        }
    }

    public AppRegistration Create(string input, string? sourcePath = null, bool discover = false)
    {
        var full = SafePath(input);
        var scope = Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(full)! : full;
        var source = sourcePath is null ? null : SafePath(sourcePath);
        if (source is not null && !DatabaseExtension(source) && !Path.GetExtension(source).Equals(".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Provide a SQLite database or JSON operational export path.");
        var directoryPermission = new RegistrationPermission(scope, "directory",
            "Read application metadata and associated configuration, at most two directory levels. No application files will be modified.");
        var registration = new AppRegistration
        {
            Id = Guid.NewGuid().ToString("N"), InputPath = full,
            SourcePath = source, Permission = directoryPermission,
            RequestedScopes = source is null ? [] : [directoryPermission, new(source, "file",
                "Read this operational source and, for SQLite, its existing WAL/SHM sidecars. Permission does not authorize database writes.")],
            Message = source is null ? "Authorize scoped discovery to continue." : "Approve the application directory and supplied data source together to continue."
        };
        if (discover)
            registration = registration with { DiscoveryOnlyScope = true, GrantedScopes = [directoryPermission],
                Permission = null, RequestedScopes = [] };
        lock (gate)
        {
            EnsureUnique(full);
            registration = Log(registration, "Start", "Application path supplied: " + full);
            return discover ? Discover(Log(registration, "Discovery consent",
                "Start permitted bounded application metadata/configuration discovery only; operational data requires separate approval.")) : Save(registration);
        }
    }

    public AppRegistration Authorize(string id)
    {
        lock (gate)
        {
            var registration = Get(id);
            var permission = registration.Permission ?? throw new ArgumentException("No permission is pending.");
            var granted = registration.GrantedScopes.ToList();
            var requested = registration.RequestedScopes.Count > 0 ? registration.RequestedScopes : [permission];
            foreach (var scope in requested)
                if (!granted.Any(p => p.Kind == scope.Kind && p.Path.Equals(scope.Path,
                    scope.Kind == "database" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)))
                    granted.Add(scope with { RequiresWindowsAccess = false });
            return Discover(Log(registration with { GrantedScopes = granted, Permission = null, RequestedScopes = [] },
                "Authorization", "Read-only scopes approved: " + string.Join("; ", requested.Select(p => $"{p.Kind}: {p.Path}"))));
        }
    }

    public AppRegistration Resume(string id)
    {
        lock (gate) return Discover(Log(Get(id), "Validate", "Discovery and source validation requested."));
    }

    public AppRegistration Resolve(string id)
    {
        lock (gate)
        {
            var previous = Get(id);
            var registration = Discover(Log(previous with { Source = null, Connector = null },
                "Resolve", "Cleared cached Companion connector state and retried discovery using existing grants only. No external changes or new permissions."));
            var actions = new List<RegistrationResolutionAction>
            {
                new("Companion registration " + id, "Clear cached connector state and retry already-authorized discovery/validation.", false, true)
            };
            if (registration.Permission is not null)
                foreach (var scope in registration.RequestedScopes.Count > 0 ? registration.RequestedScopes : [registration.Permission])
                    actions.Add(new(scope.Path, scope.Reason, true, false));
            if (registration.Status == "NeedsInput")
            {
                var operation = registration.BlockerCode switch
                {
                    "ambiguous_source" => "Select the correct source in Logs. No candidate was guessed or granted access.",
                    "missing_source" => "Declare one supported source in local configuration, or supply its path in Logs. Changes to external configuration are manual.",
                    "ambiguous_application" => "Provide one exact application executable path. No executable was guessed.",
                    "unsupported_source" => "Produce a consistent SQLite .db/.sqlite/.sqlite3 snapshot or named JSON record-array export; do not rename/copy a live database.",
                    "wal_snapshot_required" => "Have the application owner arrange existing readable WAL and SHM sidecars, or produce an online-backup snapshot. Do not grant Companion source writes.",
                    "sqlserver_configuration" or "sqlserver_source_changed" => "Manually review the declared SQL Server provider and server/database configuration. Attached files and unsupported authentication cannot be repaired by Companion.",
                    "sqlserver_credentials" => "Have the database administrator configure a dedicated SELECT-only login or Windows identity locally. Never enter credentials in Companion.",
                    "sqlserver_read" or "sqlserver_timeout" => "Have the database administrator check connectivity, authentication, trusted TLS, SELECT permissions and existing snapshot isolation. Companion changes no database settings.",
                    "schema" or "schema_limit" or "empty_schema" => "Provide an unambiguous bounded schema, scoped read-only database principal, or structured export. Schema/view changes are manual.",
                    "row_limit" or "size_limit" => "Provide a bounded complete view/export. Companion will not silently truncate calculations.",
                    "invalid_data" or "analysis_data" => "Have the source owner provide supported scalar fields or a corrected structured export. Source records are not edited.",
                    _ => "Review the recorded failure and correct the source/configuration manually, or supply a supported alternative source in Logs."
                };
                var targets = registration.BlockerCode switch
                {
                    "sqlserver_configuration" or "sqlserver_source_changed" =>
                        registration.DiscoveryFiles.Where(path => !path.Equals(registration.Executable, StringComparison.OrdinalIgnoreCase)).ToArray(),
                    "missing_source" => [Path.Combine(Path.GetDirectoryName(registration.Executable ?? registration.InputPath)!, "source.json")],
                    "ambiguous_source" => registration.Candidates.ToArray(),
                    _ => new[] { registration.SqlServer?.Scope ?? registration.SourcePath ?? registration.InputPath }
                };
                if (targets.Length == 0) targets = [registration.InputPath];
                foreach (var target in targets) actions.Add(new(target, operation,
                    registration.BlockerCode is not ("ambiguous_source" or "ambiguous_application"), false));
                if (registration.BlockerCode == "wal_snapshot_required" && registration.SourcePath is not null)
                    foreach (var suffix in new[] { "-wal", "-shm" })
                        actions.Add(new(registration.SourcePath + suffix, "Application owner must provide existing readable sidecar or choose a consistent snapshot. Companion does not create or modify it.", true, false));
            }
            var summary = registration.Status == "Ready"
                ? "Pairing validated after retry. Only Companion state was repaired; external files, database settings and permissions are unchanged."
                : registration.Permission is not null
                    ? "Repair stopped at the authorization boundary. Review the exact scopes below; Resolve granted nothing."
                    : "Pairing remains blocked. Review the failure and manual steps below; no external repair was executed.";
            return Save(Log(registration with { Resolution = new(
                registration.Status == "Ready" ? "resolved" : registration.Permission is not null ? "authorization_required" : "manual_action_required",
                summary, actions) }, "Resolve result", summary));
        }
    }

    public AppRegistration SelectSource(string id, string path)
    {
        lock (gate)
        {
            var registration = Get(id);
            var source = SafePath(path);
            return Discover(Log(registration with { SourcePath = source, SqlServer = null, Permission = null, RequestedScopes = [], Source = null, Connector = null, LastReadAt = null },
                "Source selection", "Alternative source supplied: " + source));
        }
    }
    public AppRegistration SelectApplication(string id, string path)
    {
        lock (gate)
        {
            var registration = Get(id);
            var executable = SafePath(path);
            if (!Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Select a Windows application executable.");
            EnsureUnique(executable, id);
            var scopes = registration.GrantedScopes.Where(p => p.Kind == "directory" &&
                (executable.StartsWith(p.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
            return Discover(registration with { InputPath = executable, Executable = null, SourcePath = null,
                Source = null, SqlServer = null, Connector = null, Permission = null, RequestedScopes = [], DiscoveryFiles = [], LastReadAt = null, GrantedScopes = scopes, Candidates = [] });
        }
    }

    private AppRegistration Discover(AppRegistration registration)
    {
        registration = registration with { BlockerCode = null, Resolution = null };
        var accessPath = registration.InputPath;
        var accessKind = "file";
        try
        {
            if (!Allowed(registration.InputPath, registration))
                return Save(registration with { Status = "AwaitingAuthorization", Permission = new(
                    Path.GetExtension(registration.InputPath).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                        ? Path.GetDirectoryName(registration.InputPath)! : registration.InputPath,
                    "directory", "Read metadata and associated configuration within this application directory."),
                    Message = "Authorize the installation directory before discovery." });
            RejectLinks(registration.InputPath);
            var attributes = File.GetAttributes(registration.InputPath);
            if (!attributes.HasFlag(FileAttributes.Directory) && !Path.GetExtension(registration.InputPath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Provide an installed application directory or a Windows executable, not a data file.");
            var root = attributes.HasFlag(FileAttributes.Directory) ? registration.InputPath : Path.GetDirectoryName(registration.InputPath)!;
            var executables = attributes.HasFlag(FileAttributes.Directory)
                ? Directory.EnumerateFiles(root, "*.exe").Take(21).ToArray() : [registration.InputPath];
            var executable = executables.FirstOrDefault(p => Path.GetFileName(p).Equals("RestaurantLegacyApp.exe", StringComparison.OrdinalIgnoreCase));
            if (executable is null && executables.Length == 1) executable = executables[0];
            if (executable is null)
                return Save(registration with { Status = "NeedsInput", BlockerCode = "ambiguous_application", Message = "Select one application executable; the directory did not identify one unambiguous application." });
            EnsureUnique(executable, registration.Id);
            RejectLinks(executable);
            registration = registration with { DiscoveryFiles = registration.DiscoveryFiles.Append(executable)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
            var metadata = FileVersionInfo.GetVersionInfo(executable);
            registration = registration with { Executable = executable, DisplayName =
                Path.GetFileName(executable).Equals("RestaurantLegacyApp.exe", StringComparison.OrdinalIgnoreCase) ? "Restaurant Back Office" :
                string.IsNullOrWhiteSpace(metadata.ProductName) || metadata.ProductName.Contains(".NET", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetFileNameWithoutExtension(executable) : metadata.ProductName };
            registration = Log(registration, "Discovery", "Application identified: " + executable);
            accessPath = root;
            accessKind = "directory";
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sqlCandidates = new List<SqlServerReference>();
            if (registration.SourcePath is null || registration.SqlServer is not null)
            foreach (var path in AssociatedFiles(root, 0))
            {
                if (DatabaseExtension(path)) candidates.Add(path);
                var json = Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);
                var configuration = !registration.DiscoveryOnlyScope || IsDiscoveryConfiguration(path);
                var sqlConfiguration = json && configuration ||
                    path.Equals(executable + ".config", StringComparison.OrdinalIgnoreCase);
                if (sqlConfiguration)
                {
                    registration = registration with { DiscoveryFiles = registration.DiscoveryFiles.Append(path)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
                    sqlCandidates.AddRange(SqlServerConfiguration.Discover(path));
                }
                if (registration.DiscoveryOnlyScope && json && !configuration &&
                    !path.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) &&
                    !path.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)) candidates.Add(path);
                if (json && configuration && new FileInfo(path).Length <= 65536)
                {
                    registration = registration with { DiscoveryFiles = registration.DiscoveryFiles.Append(path)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
                    using var config = JsonDocument.Parse(File.ReadAllText(path));
                    if (config.RootElement.ValueKind != JsonValueKind.Object) continue;
                    foreach (var property in config.RootElement.EnumerateObject())
                        if (property.Name is "databasePath" or "dataSource" or "exportPath" && property.Value.ValueKind == JsonValueKind.String)
                        {
                            var value = property.Value.GetString()!;
                            if (value.Length > 0 && value.Length < 1024)
                                candidates.Add(SafePath(Path.IsPathFullyQualified(value) ? value : Path.Combine(root, value)));
                        }
                }
            }
            if (sqlCandidates.Count > 0 || registration.SqlServer is not null)
                return DiscoverSqlServer(registration, sqlCandidates, candidates);
            if (candidates.Count == 0 && Path.GetFileName(executable).Equals("RestaurantLegacyApp.exe", StringComparison.OrdinalIgnoreCase))
                candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RestaurantLegacyApp", "restaurant.db"));
            registration = registration with { Candidates = candidates.Take(20).ToList() };
            var sourcePath = registration.SourcePath ?? (candidates.Count == 1 ? candidates.Single() : null);
            if (sourcePath is null)
                return Save(registration with { Status = "NeedsInput", BlockerCode = candidates.Count == 0 ? "missing_source" : "ambiguous_source", Message = candidates.Count == 0
                    ? "Application identified. Supply an approved database or JSON export path; no supported source reference was found."
                    : "Multiple sources were found. Select the correct source; discovery will not guess." });
            accessPath = sourcePath;
            accessKind = "file";
            registration = registration with { SourcePath = sourcePath };
            if (!DatabaseExtension(sourcePath) && !Path.GetExtension(sourcePath).Equals(".json", StringComparison.OrdinalIgnoreCase))
                throw new AdapterException("unsupported_source", "Provide SQLite .db/.sqlite/.sqlite3 or a named JSON record-array export. Other file formats are unsupported.");
            registration = Log(registration, "Discovery", "Operational source identified: " + sourcePath);
            var dataScopes = DataScopes(sourcePath);
            if (!DataAllowed(sourcePath, registration))
                return Save(registration with { Status = "AwaitingAuthorization", Permission = new(sourcePath, "file",
                    "Read this operational source and, for SQLite, its existing WAL/SHM sidecars. Permission does not authorize database writes."),
                    RequestedScopes = registration.DiscoveryOnlyScope ? dataScopes : registration.RequestedScopes,
                    Message = "Application identified; its referenced data source needs your authorization." });
            RejectLinks(sourcePath);
            registration = Log(registration, "Schema", "Discovering authorized tabular schema; no application profile required.");
            var data = TabularFileReader.Read(sourcePath);
            return Complete(registration, data, DatabaseExtension(sourcePath) ? "sqlite" : "json");
        }
        catch (UnauthorizedAccessException exception)
        {
            Trace.TraceWarning("Registration awaits Windows access: {0}", exception.GetType().Name);
            return Save(registration with { Status = "AwaitingAuthorization", BlockerCode = "windows_access", Permission = new(accessPath, accessKind,
                "Windows denied read access. Grant the bridge identity access through supported Windows permissions, then Resume. Web consent alone cannot override Windows ACLs.", true),
                RequestedScopes = [],
                Message = "Progress saved; waiting for Windows authorization." });
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 3 or 8 or 23 ||
            exception.SqliteErrorCode == 14 && File.Exists(accessPath))
        {
            Trace.TraceWarning("Registration awaits SQLite source access: {0}", exception.SqliteErrorCode);
            return Save(registration with { Status = "AwaitingAuthorization", BlockerCode = "sqlite_access", Permission = new(accessPath, "file",
                "Arrange supported read access to the database and existing WAL/SHM state, then Resume. If safe read-only access is unavailable, select a vendor export instead; never grant the service source writes.", true),
                RequestedScopes = [],
                Message = "Progress saved; SQLite source authorization requires attention." });
        }
        catch (Exception exception) when (exception is IOException or JsonException or SqliteException or AdapterException or ArgumentException)
        {
            Trace.TraceWarning("Registration requires correction: {0}", exception.GetType().Name);
            return Save(registration with { Status = "NeedsInput", BlockerCode = exception is AdapterException adapter ? adapter.Code :
                exception is JsonException ? "invalid_data" : "source_read", Message = "Discovery/validation failed: " + exception.Message });
        }
    }

    private AppRegistration DiscoverSqlServer(AppRegistration registration, List<SqlServerReference> candidates, HashSet<string> files)
    {
        var reference = registration.SqlServer is null ? null :
            candidates.SingleOrDefault(candidate => candidate.ConfigurationPath == registration.SqlServer.ConfigurationPath &&
                candidate.ConnectionName == registration.SqlServer.ConnectionName);
        reference ??= candidates.Count == 1 && files.Count == 0 ? candidates[0] : null;
        if (reference is null)
            return Save(registration with { Status = "NeedsInput", BlockerCode = "ambiguous_source", Source = null, Connector = null, Permission = null, RequestedScopes = [],
                Candidates = files.Concat(candidates.Select(candidate => candidate.Scope)).Take(20).ToList(),
                Message = "No unambiguous SQL Server reference was found. Configure one declared connection string, or select a supported file export in Logs; no database connection was attempted." });
        registration = Log(registration with { SqlServer = reference, SourcePath = reference.ConfigurationPath,
            Source = null, Connector = null, Permission = null, RequestedScopes = [], Candidates = [reference.Scope] },
            "Discovery", "SQL Server database identified: " + reference.Scope);
        if (!SqlAllowed(registration))
        {
            var permission = new RegistrationPermission(reference.Scope, "database",
                "Read bounded selected records from this SQL Server/database. " +
                (reference.IntegratedSecurity ? "Use the host bridge's Windows identity. " : "Use the login declared in local configuration; credentials remain on the host. ") +
                "Requires SELECT permission, trusted TLS, and existing snapshot isolation. No database writes or permission changes.");
            return Save(registration with { Status = "AwaitingAuthorization", Permission = permission, RequestedScopes = [permission],
                Message = "Application identified; approve its exact SQL Server/database before any connection or schema read." });
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var adapter = SqlAdapter(registration);
            var definition = SqlDefinition(registration);
            var schema = adapter.DiscoverAsync(definition, timeout.Token).GetAwaiter().GetResult();
            var data = new RawData();
            foreach (var collection in schema.Collections) data.Schemas[collection.Key] = collection.Value;
            return Complete(registration, data, "sqlserver");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new AdapterException("sqlserver_timeout", "SQL Server registration exceeded its 20-second budget. Review connectivity and query performance, then Validate.");
        }
    }

    private AppRegistration Complete(AppRegistration registration, RawData data, string connector)
    {
        var mappings = BuildMappings(data);
        if (data.Schemas.Count == 0 || !data.Schemas.Values.Any(columns => columns.Count > 0))
            return Save(registration with { Status = "NeedsInput", BlockerCode = "empty_schema", Source = null, Connector = null,
                Message = "Source is readable but has no discoverable tabular schema. Provide a structured source with named fields." });
        var source = new SourceDefinition
        {
            Id = registration.Id, ApplicationId = registration.Id, DisplayName = registration.DisplayName ?? "Application",
            AdapterType = "http", MappingVersion = "tabular-v1", Enabled = true, Mappings = mappings
        };
        return Save(registration with { Status = "Ready", Permission = null, RequestedScopes = [], Source = source,
            LastReadAt = DateTimeOffset.UtcNow,
            Connector = "reviewed-read-only-" + connector,
            Message = "Authorized tabular schema discovered. Ready for general read-only analysis; field meanings are not assumed." });
    }

    public TabularSchema Schema(string id)
    {
        lock (gate)
        {
            var registration = Authorized(id);
            try
            {
                RawData data;
                if (registration.SqlServer is null) data = TabularFileReader.Read(registration.SourcePath!);
                else
                {
                    var schema = SqlAdapter(registration).DiscoverAsync(SqlDefinition(registration), default).GetAwaiter().GetResult();
                    data = new RawData();
                    foreach (var entry in schema.Collections) data.Schemas.Add(entry.Key, entry.Value);
                }
                Save(Log(registration, "Schema", "Authorized tabular schema read; no application profile required."));
                return new(id, data.Schemas);
            }
            catch (Exception exception) when (exception is AdapterException or IOException or UnauthorizedAccessException or SqliteException or JsonException)
            {
                Save(Log(registration with { Status = "NeedsInput", Resolution = null, BlockerCode = exception is AdapterException failure ? failure.Code : "source_read",
                    Message = "Schema read failed; review access and source configuration." },
                    "Schema failure", exception is AdapterException adapter ? adapter.Message : "Source schema could not be read."));
                throw;
            }
        }
    }

    public TabularSnapshot Tabular(string id, TabularPlan plan)
    {
        lock (gate)
        {
            var registration = Authorized(id);
            var schema = Schema(id);
            var fields = TabularAnalysis.Validate(plan, schema.Collections);
            if (!string.IsNullOrWhiteSpace(plan.Clarification))
                throw new AdapterException("analysis_plan", "Clarification plans must not read operational records.");
            try
            {
                RawData data;
                if (registration.SqlServer is null)
                    data = TabularFileReader.Read(registration.SourcePath!, plan.Collection, fields);
                else
                {
                    var definition = SqlDefinition(registration) with { Mappings = new() { ["tabular"] = new()
                    { Collection = plan.Collection, Fields = fields.ToDictionary(field => field, field => field) } } };
                    data = SqlAdapter(registration).ReadTabularAsync(definition, default).GetAwaiter().GetResult();
                }
                var observed = DateTimeOffset.UtcNow;
                Save(Log(registration with { LastReadAt = observed }, "Read",
                    "Authorized selected tabular fields read for a validated analysis plan. Record contents are not logged."));
                return new(id, observed, data[plan.Collection]);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or JsonException or AdapterException)
            {
                Save(Log(registration with { Status = "NeedsInput", Resolution = null, BlockerCode = exception is AdapterException failure ? failure.Code : "source_read",
                    Message = "Selected source read failed; previous observations are stale." },
                    "Read failure", exception is AdapterException adapter ? adapter.Message : "Selected source could not be read."));
                throw;
            }
        }
    }

    private AppRegistration Authorized(string id)
    {
        var registration = Get(id);
        if (registration.Status != "Ready" || registration.SourcePath is null ||
            !(registration.SqlServer is null ? DataAllowed(registration.SourcePath, registration) : SqlAllowed(registration)))
            throw new AdapterException("unauthorized_source", "Registration is not ready or source access is not authorized.");
        RejectLinks(registration.SourcePath);
        if (registration.SqlServer is null && DatabaseExtension(registration.SourcePath))
            foreach (var suffix in new[] { "-wal", "-shm" })
                if (File.Exists(registration.SourcePath + suffix)) RejectLinks(registration.SourcePath + suffix);
        return registration;
    }

    public RawData Snapshot(string id)
    {
        lock (gate)
        {
            var registration = Get(id);
            if (registration.Status != "Ready" || registration.SourcePath is null ||
                !(registration.SqlServer is null ? DataAllowed(registration.SourcePath, registration) : SqlAllowed(registration)))
                throw new InvalidOperationException("Registration is not ready or source access is not authorized.");
            try
            {
                RejectLinks(registration.SourcePath);
                var data = registration.SqlServer is null ? Read(registration.SourcePath) :
                    SqlAdapter(registration).ReadRawAsync(SqlDefinition(registration) with { Mappings = registration.Source!.Mappings }, default)
                        .GetAwaiter().GetResult();
                _ = Normalizer.Normalize(registration.Source!, "host-bridge", data, null);
                Save(Log(registration with { LastReadAt = DateTimeOffset.UtcNow }, "Read", "Authorized source snapshot read and normalized."));
                return data;
            }
            catch (UnauthorizedAccessException exception)
            {
                Trace.TraceWarning("Registered source awaits renewed Windows access: {0}", exception.GetType().Name);
                Save(registration with { Status = "AwaitingAuthorization", Resolution = null, BlockerCode = "windows_access",
                    Permission = new(registration.SourcePath, "file",
                    "Restore Windows read access for the bridge identity, then Resume.", true), Message = "Source access changed; previous observations are stale." });
                throw;
            }
            catch (Exception exception) when (exception is IOException or SqliteException or AdapterException or JsonException or ArgumentException)
            {
                Trace.TraceWarning("Registered source failed: {0}", exception.GetType().Name);
                Save(registration with { Status = "NeedsInput", Resolution = null,
                    BlockerCode = exception is AdapterException failure ? failure.Code : "source_read",
                    Message = "Source read failed; previous observations are stale. " + exception.Message });
                throw;
            }
        }
    }

    private static bool SqlAllowed(AppRegistration registration) => registration.SqlServer is not null &&
        registration.GrantedScopes.Any(scope => scope.Kind == "database" &&
            scope.Path.Equals(registration.SqlServer.Scope, StringComparison.Ordinal));

    private SqlServerAdapter SqlAdapter(AppRegistration registration) => sqlServerFactory(new SourceAuthorization(
        registration.GrantedScopes.Where(scope => scope.Kind == "directory").Select(scope => scope.Path), [],
        registration.GrantedScopes.Where(scope => scope.Kind == "database").Select(scope => scope.Path)));

    private static SourceDefinition SqlDefinition(AppRegistration registration) => new()
    {
        Id = registration.Id, ApplicationId = "restaurant", AdapterType = "sqlserver",
        SqlServer = registration.SqlServer, MappingVersion = "reviewed-restaurant-v2"
    };

    private AppRegistration Save(AppRegistration registration)
    {
        registration = registration with { UpdatedAt = DateTimeOffset.UtcNow };
        registration = Log(registration, registration.Status, registration.Message);
        registrations[registration.Id] = registration;
        Persist(registrations);
        return registration;
    }

    private void Persist(IReadOnlyDictionary<string, AppRegistration> state)
    {
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(state, Json));
        File.Move(temporary, file, true);
    }

    private static AppRegistration Log(AppRegistration registration, string operation, string message) =>
        registration with { Logs = registration.Logs.Append(new(DateTimeOffset.UtcNow, operation, message)).TakeLast(100).ToList() };

    private void EnsureUnique(string path, string? id = null)
    {
        var executable = Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase);
        var duplicate = registrations.Values.FirstOrDefault(r => r.Id != id &&
            (path.Equals(r.InputPath, StringComparison.OrdinalIgnoreCase) ||
             path.Equals(r.Executable, StringComparison.OrdinalIgnoreCase) ||
             executable && !Path.GetExtension(r.InputPath).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                 Path.GetDirectoryName(path)!.Equals(r.InputPath, StringComparison.OrdinalIgnoreCase) &&
                 (r.Executable is null || path.Equals(r.Executable, StringComparison.OrdinalIgnoreCase)) ||
             !executable && (r.Executable is not null || Path.GetExtension(r.InputPath).Equals(".exe", StringComparison.OrdinalIgnoreCase)) &&
                 path.Equals(Path.GetDirectoryName(r.Executable ?? r.InputPath), StringComparison.OrdinalIgnoreCase)));
        if (duplicate is not null)
            throw new ArgumentException($"This application is already registered ({duplicate.DisplayName ?? duplicate.InputPath}). Use Validate or Refresh for the existing registration.");
    }

    private static string SafePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024 || !Path.IsPathFullyQualified(value) || value.StartsWith(@"\\") || value.Contains('\0'))
            throw new ArgumentException("Provide one local application/source path.");
        var full = Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar);
        if (full.Equals(Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
            full[2..].Contains(':'))
            throw new ArgumentException("Drive roots and alternate data streams are not permitted discovery scopes.");
        return full;
    }

    private static bool Allowed(string path, AppRegistration registration) =>
        registration.GrantedScopes.Any(p => p.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ||
            p.Kind == "directory" && path.StartsWith(p.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) &&
                Path.GetRelativePath(p.Path, path).Split('\\').Length <= 2);

    private static bool DataAllowed(string path, AppRegistration registration) =>
        registration.DiscoveryOnlyScope
            ? DataScopes(path).All(scope => registration.GrantedScopes.Any(granted =>
                granted.Kind == "file" && granted.Path.Equals(scope.Path, StringComparison.OrdinalIgnoreCase)))
            : Allowed(path, registration);

    private static List<RegistrationPermission> DataScopes(string path)
    {
        var scopes = new List<RegistrationPermission> { new(path, "file", "Read bounded selected operational records using the read-only connector. No source writes.") };
        if (DatabaseExtension(path))
            foreach (var suffix in new[] { "-wal", "-shm" })
                scopes.Add(new(path + suffix, "file", "Read this SQLite sidecar if present, including if the application creates it later. No source writes."));
        return scopes;
    }

    private static bool IsDiscoveryConfiguration(string path) =>
        Path.GetFileName(path).Equals("restaurant-data.json", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(path).Equals("source.json", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(path).Equals("appsettings.json", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(path).EndsWith(".config.json", StringComparison.OrdinalIgnoreCase);

    private static void RejectLinks(string path)
    {
        var cursor = path;
        while (!string.IsNullOrEmpty(cursor))
        {
            if (File.GetAttributes(cursor).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Reparse-point paths are not supported. Select the real authorized directory.");
            cursor = Path.GetDirectoryName(cursor);
        }
    }

    private static IEnumerable<string> AssociatedFiles(string root, int depth)
    {
        var entries = Directory.EnumerateFileSystemEntries(root).Where(p => Directory.Exists(p) ||
            Path.GetExtension(p).ToLowerInvariant() is ".json" or ".db" or ".sqlite" or ".sqlite3" or ".config" or ".ini" or ".xml").Take(201).ToArray();
        if (entries.Length > 200) throw new IOException("Associated directory exceeds the bounded discovery limit; select a narrower directory.");
        foreach (var path in entries)
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                if (depth < 1)
                    foreach (var child in AssociatedFiles(path, depth + 1)) yield return child;
            }
            else yield return path;
        }
    }

    private static bool DatabaseExtension(string path) => Path.GetExtension(path).ToLowerInvariant() is ".db" or ".sqlite" or ".sqlite3";

    private static RawData Read(string path)
    {
        if (!DatabaseExtension(path))
        {
            if (!Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
                throw new IOException("No reviewed reader supports this source. Provide SQLite or a JSON operational export.");
            if (new FileInfo(path).Length > Normalizer.MaxBytes) throw new IOException("Export exceeds the source size limit.");
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new IOException("Operational export must be an object of named record arrays.");
            var raw = new RawData();
            foreach (var collection in json.RootElement.EnumerateObject())
            {
                if (collection.Value.ValueKind != JsonValueKind.Array) continue;
                var rows = new List<Dictionary<string, string?>>();
                foreach (var row in collection.Value.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object) throw new IOException("Operational export rows must be objects.");
                    if (rows.Count >= Normalizer.MaxRows) throw new IOException("Export collection exceeds the row limit.");
                    rows.Add(row.EnumerateObject().ToDictionary(p => p.Name,
                        p => p.Value.ValueKind == JsonValueKind.Null ? null : p.Value.ToString(), StringComparer.OrdinalIgnoreCase));
                }
                raw[collection.Name] = rows;
                raw.Schemas[collection.Name] = rows.SelectMany(r => r.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            return Project(raw);
        }
        foreach (var suffix in new[] { "-wal", "-shm" })
            if (File.Exists(path + suffix)) RejectLinks(path + suffix);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 1 }.ToString());
        connection.Open();
        using var guard = connection.CreateCommand();
        guard.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF;";
        guard.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var schema = connection.CreateCommand();
        schema.Transaction = transaction;
        schema.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name LIMIT 101";
        var tables = new List<string>();
        using (var reader = schema.ExecuteReader()) while (reader.Read()) tables.Add(reader.GetString(0));
        if (tables.Count > 100) throw new IOException("Source has too many tables for bounded discovery.");
        var result = new RawData();
        foreach (var table in tables)
        {
            using var columns = connection.CreateCommand();
            columns.Transaction = transaction;
            columns.CommandText = "SELECT * FROM \"" + table.Replace("\"", "\"\"") + "\" LIMIT 0";
            using var reader = columns.ExecuteReader();
            if (reader.FieldCount > 256) throw new IOException("Source table has too many columns.");
            result.Schemas[table] = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        }
        var mappings = BuildMappings(result);
        var selected = mappings.Values.Select(m => m.Collection).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected.Contains("InventoryItems") && tables.Contains("InventoryAvailability"))
        {
            if (!new[] { "Id", "Name", "Quantity", "UnitsPerCover" }.All(c => result.Schemas["InventoryItems"].Contains(c, StringComparer.OrdinalIgnoreCase)) ||
                !new[] { "ItemId", "Date", "Quantity" }.All(c => result.Schemas["InventoryAvailability"].Contains(c, StringComparer.OrdinalIgnoreCase)))
                throw new IOException("Dated inventory requires a reviewed compatible availability schema.");
            selected.Add("InventoryAvailability");
        }
        foreach (var table in tables.Where(selected.Contains))
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var fields = table == "InventoryAvailability" ? ["ItemId", "Date", "Quantity"] :
                mappings.Values.Where(m => m.Collection == table).SelectMany(m => m.Fields.Values).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            command.CommandText = "SELECT " + string.Join(",", fields.Select(f => "\"" + f.Replace("\"", "\"\"") + "\"")) +
                " FROM \"" + table.Replace("\"", "\"\"") + "\" LIMIT 10001";
            using var reader = command.ExecuteReader();
            if (reader.FieldCount > 256) throw new IOException("Source table has too many columns.");
            var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            result.Schemas[table] = names;
            var rows = new List<Dictionary<string, string?>>();
            while (reader.Read())
            {
                if (rows.Count >= Normalizer.MaxRows) throw new IOException("Source collection exceeds the complete-snapshot row limit.");
                var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                for (var index = 0; index < names.Length; index++)
                    row[names[index]] = reader.IsDBNull(index) ? null : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture);
                rows.Add(row);
            }
            result[table] = rows;
        }
        if (result.TryGetValue("InventoryAvailability", out var availability) && availability.Count > 0 &&
            result.TryGetValue("InventoryItems", out var inventory))
        {
            result["InventoryItems"] = availability.Select(a =>
            {
                var matches = inventory.Where(i => i["Id"] == a["ItemId"]).ToArray();
                if (matches.Length != 1) throw new IOException("Dated inventory references a missing or ambiguous ingredient.");
                var item = matches[0];
                return new Dictionary<string, string?>(item, StringComparer.OrdinalIgnoreCase)
                { ["Id"] = item["Id"] + ":" + a["Date"], ["Date"] = a["Date"], ["Quantity"] = a["Quantity"] };
            }).ToList();
            result.Schemas["InventoryItems"] = ["Id", "Name", "Quantity", "UnitsPerCover", "Date"];
        }
        result.Remove("InventoryAvailability");
        transaction.Commit();
        return Project(result);
    }

    private static RawData Project(RawData data)
    {
        var result = new RawData();
        foreach (var mapping in BuildMappings(data).Values)
        {
            var fields = mapping.Fields.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
            result[mapping.Collection] = data.GetValueOrDefault(mapping.Collection, []).Select(row =>
                row.Where(p => fields.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase)).ToList();
            result.Schemas[mapping.Collection] = data.Schemas[mapping.Collection];
        }
        if (JsonSerializer.SerializeToUtf8Bytes(result).Length > Normalizer.MaxBytes) throw new IOException("Complete mapped snapshot exceeds the size limit.");
        return result;
    }
    private static Dictionary<string, EntityMapping> BuildMappings(RawData data)
    {
        var mappings = RestaurantMappingSuggestions.Suggest(data.Schemas).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        void Optional(string group, string field, string column)
        {
            if (mappings.TryGetValue(group, out var mapping) && data.Schemas[mapping.Collection].Contains(column, StringComparer.OrdinalIgnoreCase))
                mapping.Fields[field] = column;
        }
        Optional("reservations", "endsAt", "EndsAt");
        Optional("staffShifts", "employee", "Employee");
        Optional("inventory", "date", "Date");
        var requestCollections = data.Schemas.Keys.Where(key => key.Equals("StaffRequests", StringComparison.OrdinalIgnoreCase) ||
            key.EndsWith(".StaffRequests", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (requestCollections.Length == 1)
        {
            var collection = requestCollections[0];
            var fields = data.Schemas[collection];
            var names = new[] { "Id", "Employee", "Kind", "Status", "StartsAt", "EndsAt", "ShiftId", "ProposedStart", "ProposedEnd" };
            if (names.All(n => fields.Contains(n, StringComparer.OrdinalIgnoreCase)))
                mappings["staffRequests"] = new() { Collection = collection,
                    Fields = names.ToDictionary(n => char.ToLowerInvariant(n[0]) + n[1..], n => n) };
        }
        return mappings;
    }
}
