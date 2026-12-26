using System.Globalization;
using LegacyAI.AdapterFramework;
using LegacyAI.Contracts;
using Microsoft.Data.Sqlite;

namespace LegacyAI.Adapters.SQLite;

public sealed class SqliteAdapter : ILegacyApplicationAdapter
{
    private readonly SourceAuthorization _authorization;
    public SqliteAdapter() : this(new SourceAuthorization([], [])) { }
    public SqliteAdapter(SourceAuthorization authorization) => _authorization = authorization;
    public string Type => "sqlite";

    public static string ReadOnlyConnectionString(string path) => new SqliteConnectionStringBuilder
    {
        DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private,
        Pooling = false, DefaultTimeout = 2
    }.ToString();

    public async Task<AdapterHealth> ValidateAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        try
        {
            _ = await ReadAsync(source, null, cancellationToken);
            return new(true, "ready", "Read-only consistent SQLite snapshot is readable.", DateTimeOffset.UtcNow);
        }
        catch (AdapterException ex) { return new(false, ex.Code, ex.Message, DateTimeOffset.UtcNow); }
    }

    public async Task<AdapterCapabilities> DiscoverAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenAsync(source, cancellationToken);
            await using var transaction = connection.BeginTransaction(deferred: true);
            var schema = await SchemaAsync(connection, transaction, cancellationToken);
            return new(Type, schema, new Dictionary<string, EntityMapping>(),
                "Read-only transaction provides one SQLite snapshot. Full reconciliation <=10000 rows per entity; no reliable incremental timestamp assumed. Prefer atomically published online-backup snapshots for live WAL databases.");
        }
        catch (AdapterException) { throw; }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        { throw ReadError(); }
    }

    public async Task<AdapterReadResult> ReadAsync(SourceDefinition source, string? previousChangeToken, CancellationToken cancellationToken)
    {
        try
        {
            Normalizer.ValidateMappings(source);
            await using var connection = await OpenAsync(source, cancellationToken);
            await using var transaction = connection.BeginTransaction(deferred: true);
            var schema = await SchemaAsync(connection, transaction, cancellationToken);
            var publishedAt = System.IO.File.GetLastWriteTimeUtc(source.Path!);
            if (System.IO.File.Exists(source.Path! + "-wal"))
            {
                var walPublishedAt = System.IO.File.GetLastWriteTimeUtc(source.Path! + "-wal");
                if (walPublishedAt > publishedAt) publishedAt = walPublishedAt;
            }
            var data = new RawData { PublishedAt = new DateTimeOffset(publishedAt) };
            long totalCharacters = 0;
            foreach (var group in source.Mappings.Values.GroupBy(mapping => mapping.Collection, StringComparer.OrdinalIgnoreCase))
            {
                if (!schema.TryGetValue(group.Key, out var columns))
                    throw new AdapterException("mapping", "Mapped SQLite table was not found. Discover tables and review the collection mapping.");
                var fields = group.SelectMany(mapping => mapping.Fields.Values).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (fields.Any(field => !columns.Contains(field, StringComparer.OrdinalIgnoreCase)))
                    throw new AdapterException("mapping", "Mapped SQLite column was not found. Discover columns and review field mappings.");
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandTimeout = 2;
                command.CommandText = $"SELECT {string.Join(",", fields.Select(Quote))} FROM {Quote(group.Key)} LIMIT {Normalizer.MaxRows + 1}";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var rows = new List<Dictionary<string, string?>>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (rows.Count >= Normalizer.MaxRows)
                        throw new AdapterException("row_limit", "SQLite table exceeds 10000 rows. Publish a bounded complete operational snapshot; truncated reconciliation is not accepted.");
                    var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    for (var index = 0; index < fields.Length; index++)
                    {
                        if (reader.GetFieldType(index) == typeof(byte[]))
                            throw new AdapterException("invalid_data", "Mapped SQLite fields must be scalar text or numbers, not blobs.");
                        var value = reader.IsDBNull(index) ? null : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture);
                        totalCharacters += value?.Length ?? 0;
                        if (totalCharacters > Normalizer.MaxBytes / 2)
                            throw new AdapterException("size_limit", "Mapped SQLite data exceeds the 16 MiB in-memory text budget.");
                        row.Add(fields[index], value);
                    }
                    rows.Add(row);
                }
                data.Add(group.Key, rows);
            }
            return Normalizer.Normalize(source, Type, data, previousChangeToken);
        }
        catch (AdapterException) { throw; }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        { throw ReadError(); }
    }

    private async Task<SqliteConnection> OpenAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        if (!string.Equals(source.AdapterType, Type, StringComparison.OrdinalIgnoreCase))
            throw new AdapterException("configuration", "Select the sqlite adapter type for a SQLite source.");
        _authorization.Validate(source);
        _authorization.ValidatePath(source.Path! + "-wal");
        _authorization.ValidatePath(source.Path! + "-shm");
        var walExists = System.IO.File.Exists(source.Path! + "-wal");
        var shmExists = System.IO.File.Exists(source.Path! + "-shm");
        var header = new byte[20];
        await using (var stream = new FileStream(source.Path!, FileMode.Open, FileAccess.Read,
                         FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous))
        {
            var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken);
            var walMode = read == header.Length && (header[18] == 2 || header[19] == 2);
            if ((walMode || walExists) && (!walExists || !shmExists))
                throw new AdapterException("wal_snapshot_required", "WAL-mode database requires existing readable WAL and SHM files. Do not copy the live database or grant source write access. Use the authorized host online-backup publisher and mount its atomically published SQLite snapshot read-only.");
        }
        var connection = new SqliteConnection(ReadOnlyConnectionString(source.Path!));
        try
        {
            await connection.OpenAsync(cancellationToken);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF;";
            command.CommandTimeout = 2;
            await command.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> SchemaAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        var tables = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandTimeout = 2;
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name LIMIT 101";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) tables.Add(reader.GetString(0));
        }
        if (tables.Count > 100) throw new AdapterException("schema_limit", "SQLite discovery supports at most 100 application tables. Publish a scoped snapshot.");
        var schema = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in tables)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 2;
            command.CommandText = $"PRAGMA table_info({Quote(table)})";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var columns = new List<string>();
            while (await reader.ReadAsync(cancellationToken))
            {
                if (columns.Count >= 256) throw new AdapterException("schema_limit", "SQLite discovery supports at most 256 columns per table.");
                columns.Add(reader.GetString(1));
            }
            schema.Add(table, columns);
        }
        return schema;
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
    private static AdapterException ReadError() => new("sqlite_read",
        "Cannot read SQLite without source writes. Check read permission, existing WAL/SHM access and locks; retry briefly. If live access needs writable SHM, use the host online-backup publisher and atomically published read-only snapshot. Never copy a live SQLite main file.");
}
