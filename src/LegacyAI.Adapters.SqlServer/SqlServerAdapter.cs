using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using LegacyAI.AdapterFramework;
using LegacyAI.Contracts;
using Microsoft.Data.SqlClient;

namespace LegacyAI.Adapters.SqlServer;

public sealed class SqlServerAdapter(SourceAuthorization authorization, Func<DbConnection>? connectionFactory = null)
    : ILegacyApplicationAdapter
{
    public string Type => "sqlserver";

    public async Task<AdapterHealth> ValidateAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        try
        {
            _ = await ReadAsync(source, null, cancellationToken);
            return new(true, "ready", "Authorized SQL Server snapshot is readable.", DateTimeOffset.UtcNow);
        }
        catch (AdapterException exception)
        { return new(false, exception.Code, exception.Message, DateTimeOffset.UtcNow); }
    }

    public async Task<AdapterCapabilities> DiscoverAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = Budget(cancellationToken);
            await using var connection = await OpenAsync(source, timeout.Token);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token);
            var schema = await SchemaAsync(connection, transaction, timeout.Token);
            return new(Type, schema, new Dictionary<string, EntityMapping>(),
                "One SQL Server SNAPSHOT transaction; database snapshot isolation must already be enabled. Read-only database permissions are required. Complete reconciliation is bounded to 10000 rows per entity and 16 MiB.");
        }
        catch (DbException) { throw ReadError(); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new AdapterException("sqlserver_timeout", "SQL Server extraction exceeded its 20-second budget. Review server availability and query performance."); }
    }

    public async Task<AdapterReadResult> ReadAsync(SourceDefinition source, string? previousChangeToken, CancellationToken cancellationToken) =>
        Normalizer.Normalize(source, Type, await ReadRawAsync(source, cancellationToken), previousChangeToken);

    public Task<RawData> ReadRawAsync(SourceDefinition source, CancellationToken cancellationToken) =>
        ReadRawAsync(source, cancellationToken, false);

    public Task<RawData> ReadTabularAsync(SourceDefinition source, CancellationToken cancellationToken) =>
        ReadRawAsync(source, cancellationToken, true);

    private async Task<RawData> ReadRawAsync(SourceDefinition source, CancellationToken cancellationToken, bool tabular)
    {
        try
        {
            if (!tabular) Normalizer.ValidateMappings(source);
            using var timeout = Budget(cancellationToken);
            await using var connection = await OpenAsync(source, timeout.Token);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token);
            var schema = await SchemaAsync(connection, transaction, timeout.Token);
            var data = new RawData();
            long totalCharacters = 0;
            foreach (var group in source.Mappings.Values.GroupBy(mapping => mapping.Collection, StringComparer.OrdinalIgnoreCase))
            {
                if (!schema.TryGetValue(group.Key, out var columns))
                    throw new AdapterException("mapping", "Mapped SQL Server table/view was not found. Review schema-qualified collection mappings.");
                var fields = group.SelectMany(mapping => mapping.Fields.Values).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (fields.Any(field => !columns.Contains(field, StringComparer.OrdinalIgnoreCase)))
                    throw new AdapterException("mapping", "Mapped SQL Server column was not found. Review field mappings.");
                fields = fields.Select(field => columns.Single(column => column.Equals(field, StringComparison.OrdinalIgnoreCase))).ToArray();
                var collection = schema.Keys.Single(key => key.Equals(group.Key, StringComparison.OrdinalIgnoreCase));
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandTimeout = 5;
                var separator = collection.IndexOf('.');
                var projection = fields.Length == 0 ? "1" : string.Join(",", fields.Select(Quote));
                command.CommandText = $"SELECT TOP ({Normalizer.MaxRows + 1}) {projection} FROM {Quote(collection[..separator])}.{Quote(collection[(separator + 1)..])}";
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, timeout.Token);
                var rows = new List<Dictionary<string, string?>>();
                while (await reader.ReadAsync(timeout.Token))
                {
                    if (rows.Count >= Normalizer.MaxRows)
                        throw new AdapterException("row_limit", "SQL Server collection exceeds 10000 rows. Publish a bounded complete operational snapshot; truncation is not accepted.");
                    var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    for (var index = 0; index < fields.Length; index++)
                    {
                        var value = Scalar(reader, index, source.TimeZone);
                        totalCharacters += value?.Length ?? 0;
                        if (totalCharacters > Normalizer.MaxBytes / 2)
                            throw new AdapterException("size_limit", "Mapped SQL Server data exceeds the 16 MiB text budget.");
                        row.Add(fields[index], value);
                    }
                    rows.Add(row);
                }
                data[group.Key] = rows;
                data.Schemas[group.Key] = columns;
            }
            if (JsonSerializer.SerializeToUtf8Bytes(data).Length > Normalizer.MaxBytes)
                throw new AdapterException("size_limit", "Complete mapped SQL Server snapshot exceeds the 16 MiB transport limit.");
            await transaction.CommitAsync(timeout.Token);
            return data;
        }
        catch (DbException) { throw ReadError(); }
        catch (Exception exception) when (exception is OverflowException or InvalidCastException or FormatException)
        { throw new AdapterException("invalid_data", "Mapped SQL Server values cannot be represented as supported scalar fields. Review source types and mappings."); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new AdapterException("sqlserver_timeout", "SQL Server extraction exceeded its 20-second budget. Review server availability and query performance."); }
    }

    private async Task<DbConnection> OpenAsync(SourceDefinition source, CancellationToken token)
    {
        if (!source.AdapterType.Equals(Type, StringComparison.OrdinalIgnoreCase))
            throw new AdapterException("configuration", "Select the sqlserver adapter type.");
        authorization.Validate(source);
        var connectionString = SqlServerConfiguration.ConnectionString(source.SqlServer!);
        var connection = connectionFactory?.Invoke() ?? new SqlConnection();
        try
        {
            connection.ConnectionString = connectionString;
            await connection.OpenAsync(token);
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> SchemaAsync(
        DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 5;
        command.CommandText = """
            SELECT s.name, o.name, c.name
            FROM (SELECT TOP (101) object_id, schema_id, name FROM sys.objects
                  WHERE type IN ('U','V') AND is_ms_shipped = 0 ORDER BY schema_id, name) o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.columns c ON c.object_id = o.object_id
            ORDER BY s.name, o.name, c.column_id
            """;
        var schema = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var owner = reader.GetString(0);
            var table = reader.GetString(1);
            if (owner.Contains('.') || table.Contains('.'))
                throw new AdapterException("schema", "SQL Server schema/table names containing dots are unsupported; expose a reviewed view with an unambiguous name.");
            var collection = owner + "." + table;
            if (!schema.TryGetValue(collection, out var existing))
            {
                if (schema.Count >= 100)
                    throw new AdapterException("schema_limit", "SQL Server discovery supports at most 100 visible tables/views. Use a scoped read-only database principal.");
                existing = new List<string>();
                schema.Add(collection, existing);
                names.Add(collection, collection);
            }
            else if (names[collection] != collection)
                throw new AdapterException("schema", "SQL Server collection names must be unambiguous ignoring case. Expose reviewed views with unique names.");
            var columns = (List<string>)existing;
            if (columns.Count >= 256)
                throw new AdapterException("schema_limit", "SQL Server discovery supports at most 256 columns per table/view.");
            var column = reader.GetString(2);
            if (columns.Contains(column, StringComparer.OrdinalIgnoreCase))
                throw new AdapterException("schema", "SQL Server column names must be unambiguous ignoring case. Expose a reviewed view with unique column names.");
            columns.Add(column);
        }
        return schema;
    }

    private static string? Scalar(DbDataReader reader, int index, string timeZone)
    {
        if (reader.IsDBNull(index)) return null;
        var type = reader.GetFieldType(index);
        if (type == typeof(byte[]))
            throw new AdapterException("invalid_data", "Mapped SQL Server fields must be scalar text, numbers, or dates, not binary data.");
        if (type == typeof(string))
        {
            if (reader.GetChars(index, 0, null, 0, 0) > 1024)
                throw new AdapterException("invalid_data", "Mapped SQL Server text exceeds the 1024-character field limit.");
            return reader.GetString(index);
        }
        var value = reader.GetValue(index);
        if (value is DateTimeOffset offset) return offset.ToString("O", CultureInfo.InvariantCulture);
        if (value is DateTime date)
        {
            if (reader.GetDataTypeName(index).Equals("date", StringComparison.OrdinalIgnoreCase))
                return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
            date = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(date) || zone.IsAmbiguousTime(date))
                throw new AdapterException("invalid_data", "SQL Server local timestamp is invalid or ambiguous in the configured timezone. Expose datetimeoffset values.");
            return new DateTimeOffset(date, zone.GetUtcOffset(date)).ToString("O", CultureInfo.InvariantCulture);
        }
        return Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static string Quote(string value) => "[" + value.Replace("]", "]]") + "]";
    private static CancellationTokenSource Budget(CancellationToken token)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        return timeout;
    }
    private static AdapterException ReadError() => new("sqlserver_read",
        "Cannot read SQL Server. Check the bridge identity or locally configured SQL login, SELECT permissions, trusted TLS certificate, connectivity, and ALLOW_SNAPSHOT_ISOLATION. The companion never changes database permissions or isolation settings.");
}
