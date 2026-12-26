using System.Text.Json;
using LegacyAI.Contracts;

namespace LegacyAI.AdapterFramework;

public static class TransportData
{
    public static RawData ParseJson(ReadOnlyMemory<byte> bytes, SourceDefinition source, string? itemsProperty = null)
    {
        try
        {
            if (bytes.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) bytes = bytes[3..];
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            var result = new RawData();
            if (itemsProperty is not null || root.ValueKind == JsonValueKind.Array)
            {
                if (source.Mappings.Count != 1)
                    throw new AdapterException("mapping", "An array or ItemsProperty response requires exactly one entity mapping.");
                if (itemsProperty is not null && (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(itemsProperty, out root)))
                    throw new AdapterException("mapping", "Configured ItemsProperty was not found in the JSON object.");
                result.Add(source.Mappings.Single().Value.Collection, Rows(root));
            }
            else
            {
                if (root.ValueKind != JsonValueKind.Object)
                    throw new AdapterException("invalid_data", "JSON must be an object of collection arrays or a mapped array.");
                foreach (var property in root.EnumerateObject())
                {
                    if (result.Count >= 100) throw new AdapterException("schema_limit", "JSON contains more than 100 collections.");
                    result.Add(property.Name, Rows(property.Value));
                }
            }
            return result;
        }
        catch (AdapterException) { throw; }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        { throw new AdapterException("invalid_data", "JSON is incomplete, malformed, contains duplicate collections or unsupported nested field values. Publish a complete snapshot."); }
    }

    private static List<Dictionary<string, string?>> Rows(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array) throw new AdapterException("invalid_data", "Each JSON collection must be an array.");
        var rows = new List<Dictionary<string, string?>>();
        foreach (var item in array.EnumerateArray())
        {
            if (rows.Count >= Normalizer.MaxRows) throw new AdapterException("row_limit", "Collection exceeds 10000 rows; publish a bounded complete snapshot.");
            if (item.ValueKind != JsonValueKind.Object) throw new AdapterException("invalid_data", "Collection rows must be objects.");
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in item.EnumerateObject())
            {
                if (row.Count >= 256) throw new AdapterException("schema_limit", "A row contains more than 256 columns.");
                if (!row.TryAdd(property.Name, property.Value.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.GetRawText(),
                    _ => throw new AdapterException("invalid_data", "Mapped row fields must be scalar JSON values.")
                })) throw new AdapterException("invalid_data", "Duplicate JSON fields are not supported.");
            }
            rows.Add(row);
        }
        return rows;
    }

    public static AdapterCapabilities Capabilities(string type, RawData data, string consistency) =>
        new(type, data.ToDictionary(p => p.Key,
            p => data.Schemas.TryGetValue(p.Key, out var columns) ? columns :
                (IReadOnlyList<string>)p.Value.SelectMany(row => row.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Take(256).ToArray()),
            new Dictionary<string, EntityMapping>(), consistency);

    public static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + count > Normalizer.MaxBytes)
                throw new AdapterException("size_limit", "Source exceeds the 16 MiB response limit. Publish a smaller complete snapshot.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
}
