using System.Globalization;
using System.Text.Json;
using LegacyAI.AdapterFramework;
using LegacyAI.Contracts;
using Microsoft.Data.Sqlite;

namespace LegacyAI.SnapshotPublisher;

internal static class TabularFileReader
{
    public static RawData Read(string path, string? collection = null, string[]? fields = null)
    {
        if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
            return Json(path, collection, fields);
        Span<byte> header = stackalloc byte[20];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var length = stream.ReadAtLeast(header, header.Length, false);
            var wal = length == header.Length && (header[18] == 2 || header[19] == 2) || File.Exists(path + "-wal");
            if (wal && (!File.Exists(path + "-wal") || !File.Exists(path + "-shm")))
                throw new AdapterException("wal_snapshot_required", "WAL-mode SQLite requires existing readable WAL and SHM sidecars. Use an authorized online-backup snapshot if safe live access is unavailable; never grant source writes.");
        }
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 2 }.ToString());
        connection.Open();
        using (var guard = connection.CreateCommand())
        {
            guard.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF;";
            guard.ExecuteNonQuery();
        }
        using var transaction = connection.BeginTransaction(deferred: true);
        var result = new RawData();
        var tables = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandTimeout = 2;
            command.CommandText = "SELECT name FROM sqlite_master WHERE type IN ('table','view') AND name NOT LIKE 'sqlite_%' ORDER BY name LIMIT 101";
            using var reader = command.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }
        if (tables.Count > 100) throw new AdapterException("schema_limit", "At most 100 application tables/views can be discovered.");
        foreach (var table in tables)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 2;
            command.CommandText = $"SELECT * FROM {Quote(table)} LIMIT 0";
            using var reader = command.ExecuteReader();
            if (reader.FieldCount > 256) throw new AdapterException("schema_limit", "At most 256 columns per collection are supported.");
            result.Schemas.Add(table, Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray());
        }
        if (collection is not null)
        {
            var actual = result.Schemas.Keys.SingleOrDefault(key => key.Equals(collection, StringComparison.OrdinalIgnoreCase)) ??
                throw new AdapterException("analysis_schema_changed", "Selected collection no longer exists. Submit again to rediscover the source.");
            var columns = result.Schemas[actual];
            if (fields is null || fields.Any(field => !columns.Contains(field, StringComparer.OrdinalIgnoreCase)))
                throw new AdapterException("analysis_schema_changed", "Selected fields changed. Submit again to rediscover the source.");
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 2;
            var projection = fields.Length == 0 ? "1" : string.Join(",", fields.Select(Quote));
            command.CommandText = $"SELECT {projection} FROM {Quote(actual)} LIMIT 10001";
            using var reader = command.ExecuteReader();
            var rows = new List<Dictionary<string, string?>>();
            long characters = 0;
            while (reader.Read())
            {
                if (rows.Count >= Normalizer.MaxRows)
                    throw new AdapterException("row_limit", "Selected collection exceeds 10000 rows; truncated analysis is not accepted.");
                var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                for (var index = 0; index < fields.Length; index++)
                {
                    if (reader.GetFieldType(index) == typeof(byte[]))
                        throw new AdapterException("analysis_data", "Binary fields are not supported by tabular analysis.");
                    var value = reader.IsDBNull(index) ? null : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture);
                    if (value?.Length > 1024) throw new AdapterException("analysis_data", "Selected scalar fields must not exceed 1024 characters.");
                    characters += value?.Length ?? 0;
                    if (characters > Normalizer.MaxBytes / 2)
                        throw new AdapterException("size_limit", "Selected snapshot exceeds the 16 MiB text budget.");
                    row.Add(fields[index], value);
                }
                rows.Add(row);
            }
            result[collection] = rows;
        }
        transaction.Commit();
        CheckSize(result);
        return result;
    }

    private static RawData Json(string path, string? collection, string[]? fields)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > Normalizer.MaxBytes) throw new AdapterException("size_limit", "JSON export exceeds 16 MiB.");
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new AdapterException("analysis_data", "JSON export must be an object of named record arrays.");
        var result = new RawData();
        foreach (var entry in document.RootElement.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Array) continue;
            if (result.Schemas.Count >= 100) throw new AdapterException("schema_limit", "At most 100 collections are supported.");
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<Dictionary<string, string?>>();
            foreach (var item in entry.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new AdapterException("analysis_data", "JSON records must be objects.");
                var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (var field in item.EnumerateObject())
                {
                    if (!row.TryAdd(field.Name, null)) throw new AdapterException("analysis_data", "JSON field names are ambiguous ignoring case.");
                    columns.Add(field.Name);
                    if (columns.Count > 256) throw new AdapterException("schema_limit", "At most 256 columns per collection are supported.");
                    if (entry.Name.Equals(collection, StringComparison.OrdinalIgnoreCase) && fields!.Contains(field.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (field.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                            throw new AdapterException("analysis_data", "Selected fields must be scalar values, not nested objects.");
                        var value = field.Value.ValueKind == JsonValueKind.Null ? null : field.Value.ToString();
                        if (value?.Length > 1024) throw new AdapterException("analysis_data", "Selected scalar fields exceed 1024 characters.");
                        row[field.Name] = value;
                    }
                }
                if (entry.Name.Equals(collection, StringComparison.OrdinalIgnoreCase))
                {
                    if (rows.Count >= Normalizer.MaxRows) throw new AdapterException("row_limit", "Selected collection exceeds 10000 rows.");
                    rows.Add(fields!.ToDictionary(field => field, field => row.GetValueOrDefault(field), StringComparer.OrdinalIgnoreCase));
                }
            }
            if (!result.Schemas.TryAdd(entry.Name, columns.ToArray()))
                throw new AdapterException("analysis_data", "JSON collection names are ambiguous ignoring case.");
            if (entry.Name.Equals(collection, StringComparison.OrdinalIgnoreCase)) result[collection!] = rows;
        }
        if (collection is not null && (!result.Schemas.TryGetValue(collection, out var available) ||
            fields!.Any(field => !available.Contains(field, StringComparer.OrdinalIgnoreCase))))
            throw new AdapterException("analysis_schema_changed", "Selected collection/fields changed; submit again to rediscover the source.");
        CheckSize(result);
        return result;
    }

    private static void CheckSize(RawData data)
    {
        if (JsonSerializer.SerializeToUtf8Bytes(data).Length > Normalizer.MaxBytes)
            throw new AdapterException("size_limit", "Selected snapshot exceeds the 16 MiB transport limit.");
    }
    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}
