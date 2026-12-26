using System.Text;
using LegacyAI.AdapterFramework;
using LegacyAI.Contracts;

namespace LegacyAI.Adapters.File;

public sealed class FileAdapter : ILegacyApplicationAdapter
{
    private readonly SourceAuthorization _authorization;
    public FileAdapter() : this(new SourceAuthorization([], [])) { }
    public FileAdapter(SourceAuthorization authorization) => _authorization = authorization;
    public string Type => "file";

    public async Task<AdapterHealth> ValidateAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        try
        {
            _ = await ReadAsync(source, null, cancellationToken);
            return new(true, "ready", "Authorized complete file snapshot is readable.", DateTimeOffset.UtcNow);
        }
        catch (AdapterException ex) { return new(false, ex.Code, ex.Message, DateTimeOffset.UtcNow); }
    }

    public async Task<AdapterCapabilities> DiscoverAsync(SourceDefinition source, CancellationToken cancellationToken) =>
        TransportData.Capabilities(Type, await LoadAsync(source, cancellationToken),
            "Two identical bounded reads, 50 ms apart; use atomic replacement for producer-level consistency. No reliable timestamp: full reconciliation.");

    public async Task<AdapterReadResult> ReadAsync(SourceDefinition source, string? previousChangeToken, CancellationToken cancellationToken) =>
        Normalizer.Normalize(source, Type, await LoadAsync(source, cancellationToken), previousChangeToken);

    private async Task<RawData> LoadAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        try
        {
            if (!string.Equals(source.AdapterType, Type, StringComparison.OrdinalIgnoreCase))
                throw new AdapterException("configuration", "Select the file adapter type for a file source.");
            _authorization.Validate(source);
            var first = await ProbeAsync(source.Path!, cancellationToken);
            await Task.Delay(50, cancellationToken);
            var second = await ProbeAsync(source.Path!, cancellationToken);
            if (!first.Bytes.AsSpan().SequenceEqual(second.Bytes))
                throw new AdapterException("unstable_file", "File changed during extraction. Retry after the producer completes writing; prefer atomic snapshot replacement.");
            var data = System.IO.Path.GetExtension(source.Path!).ToLowerInvariant() switch
            {
                ".json" => TransportData.ParseJson(second.Bytes, source),
                ".csv" => ParseCsv(second.Bytes, source),
                _ => throw new AdapterException("unsupported_file", "Use a UTF-8 .json or .csv snapshot.")
            };
            data.PublishedAt = second.PublishedAt;
            return data;
        }
        catch (AdapterException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        { throw new AdapterException("file_read", "Cannot read a stable UTF-8 source snapshot. Check permissions, file availability and atomic publication."); }
    }

    private async Task<(byte[] Bytes, DateTimeOffset PublishedAt)> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        _authorization.ValidatePath(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > Normalizer.MaxBytes) throw new AdapterException("size_limit", "File exceeds the 16 MiB limit.");
        var publishedAt = System.IO.File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        var bytes = await TransportData.ReadBoundedAsync(stream, cancellationToken);
        if (publishedAt != System.IO.File.GetLastWriteTimeUtc(stream.SafeFileHandle))
            throw new AdapterException("unstable_file", "File metadata changed during extraction. Retry after atomic snapshot publication.");
        return (bytes, new DateTimeOffset(publishedAt));
    }

    private static RawData ParseCsv(byte[] bytes, SourceDefinition source)
    {
        if (source.Mappings.Count != 1)
            throw new AdapterException("mapping", "CSV requires exactly one entity mapping; Collection is the logical name of this file.");
        var text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        var records = new List<string[]>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var afterQuote = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else { quoted = false; afterQuote = true; }
                }
                else field.Append(c);
            }
            else if (c == '"' && field.Length == 0 && !afterQuote) quoted = true;
            else if (c == ',' || c == '\r' || c == '\n')
            {
                fields.Add(field.ToString()); field.Clear(); afterQuote = false;
                if (fields.Count > 256) throw new AdapterException("schema_limit", "CSV exceeds 256 columns.");
                if (c != ',')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    records.Add(fields.ToArray()); fields.Clear();
                    if (records.Count > Normalizer.MaxRows + 1) throw new AdapterException("row_limit", "CSV exceeds 10000 data rows.");
                }
            }
            else
            {
                if (afterQuote || c == '"') throw new AdapterException("invalid_data", "CSV has malformed quoting; publish a complete RFC 4180-style snapshot.");
                field.Append(c);
            }
        }
        if (quoted) throw new AdapterException("invalid_data", "CSV ends inside a quoted field; wait for a complete snapshot.");
        if (field.Length > 0 || fields.Count > 0 || afterQuote)
        { fields.Add(field.ToString()); records.Add(fields.ToArray()); }
        if (records.Count == 0 || records[0].Length > 256 || records[0].Any(string.IsNullOrWhiteSpace) ||
            records[0].Distinct(StringComparer.OrdinalIgnoreCase).Count() != records[0].Length)
            throw new AdapterException("invalid_data", "CSV requires unique nonempty column headers.");
        if (records.Count > Normalizer.MaxRows + 1) throw new AdapterException("row_limit", "CSV exceeds 10000 data rows.");
        var rows = new List<Dictionary<string, string?>>();
        foreach (var record in records.Skip(1))
        {
            if (record.Length != records[0].Length) throw new AdapterException("invalid_data", "CSV row width differs from its header; wait for a complete snapshot.");
            rows.Add(records[0].Select((name, index) => (name, value: (string?)record[index]))
                .ToDictionary(p => p.name, p => p.value, StringComparer.OrdinalIgnoreCase));
        }
        var collection = source.Mappings.Single().Value.Collection;
        var result = new RawData { [collection] = rows };
        result.Schemas[collection] = records[0];
        return result;
    }
}
