using System.Net;
using System.Net.Http.Headers;
using LegacyAI.AdapterFramework;
using LegacyAI.Contracts;

namespace LegacyAI.Adapters.Http;

public sealed class HttpAdapter : ILegacyApplicationAdapter, IDisposable
{
    private readonly SourceAuthorization _authorization;
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    public HttpAdapter() : this(new SourceAuthorization([], [])) { }
    public HttpAdapter(SourceAuthorization authorization, HttpClient? client = null)
    {
        _authorization = authorization;
        _ownsClient = client is null;
        _client = client ?? new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
            AutomaticDecompression = DecompressionMethods.None
        }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }
    public string Type => "http";
    public void Dispose() { if (_ownsClient) _client.Dispose(); }

    public async Task<AdapterHealth> ValidateAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        try
        {
            _ = await ReadAsync(source, null, cancellationToken);
            return new(true, "ready", "Authorized GET endpoint and configured mappings are readable.", DateTimeOffset.UtcNow);
        }
        catch (AdapterException ex) { return new(false, ex.Code, ex.Message, DateTimeOffset.UtcNow); }
    }

    public async Task<AdapterCapabilities> DiscoverAsync(SourceDefinition source, CancellationToken cancellationToken) =>
        TransportData.Capabilities(Type, await LoadAsync(source, cancellationToken),
            "Full bounded GET reconciliation. Multi-page reads require the endpoint to provide stable snapshot pagination; no cross-request transaction is implied.");

    public async Task<AdapterReadResult> ReadAsync(SourceDefinition source, string? previousChangeToken, CancellationToken cancellationToken) =>
        Normalizer.Normalize(source, Type, await LoadAsync(source, cancellationToken), previousChangeToken);

    private async Task<RawData> LoadAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        if (!string.Equals(source.AdapterType, Type, StringComparison.OrdinalIgnoreCase))
            throw new AdapterException("configuration", "Select the http adapter type for an HTTP source.");
        _authorization.Validate(source);
        if (source.Http.TimeoutSeconds is < 1 or > 120 || source.Http.MaxPages is < 1 or > 100 ||
            source.Http.FirstPage < 0 || source.Http.FirstPage > int.MaxValue - source.Http.MaxPages ||
            (source.Http.PageParameter is not null && string.IsNullOrWhiteSpace(source.Http.PageParameter)))
            throw new AdapterException("configuration", "HTTP timeout must be 1..120 seconds, maxPages 1..100 and firstPage a nonnegative bounded integer.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(source.Http.TimeoutSeconds));
        try
        {
            var result = new RawData();
            long totalBytes = 0;
            for (var page = 0; page < source.Http.MaxPages; page++)
            {
                var endpoint = PageUri(new Uri(source.Endpoint!), source.Http, page);
                _authorization.ValidateEndpoint(endpoint);
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                if (!string.IsNullOrEmpty(source.BearerToken))
                {
                    if (source.BearerToken.Any(char.IsControl))
                        throw new AdapterException("configuration", "Bearer token contains invalid control characters.");
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", source.BearerToken);
                }
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                // A custom injected client must also have redirects disabled; detecting a changed final URI is a secondary guard.
                if (response.RequestMessage?.RequestUri is { } finalUri && finalUri != endpoint)
                    throw new AdapterException("redirect", "Redirected responses are not accepted. Configure the authorized final endpoint and disable redirects on the HTTP client.");
                if ((int)response.StatusCode is >= 300 and < 400)
                    throw new AdapterException("redirect", "HTTP redirects are disabled. Configure the authorized final endpoint directly.");
                if (!response.IsSuccessStatusCode)
                    throw new AdapterException("http_status", $"GET returned HTTP {(int)response.StatusCode}. Check endpoint access and credentials.");
                if (response.Content.Headers.ContentLength > Normalizer.MaxBytes)
                    throw new AdapterException("size_limit", "HTTP response exceeds the 16 MiB limit.");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                var bytes = await TransportData.ReadBoundedAsync(stream, timeout.Token);
                totalBytes += bytes.Length;
                if (totalBytes > Normalizer.MaxBytes)
                    throw new AdapterException("size_limit", "Complete HTTP reconciliation exceeds the 16 MiB budget. Publish a smaller complete snapshot.");
                var current = TransportData.ParseJson(bytes, source, source.Http.ItemsProperty);
                foreach (var (collection, rows) in current)
                {
                    if (!result.TryGetValue(collection, out var combined))
                    {
                        if (result.Count >= 100) throw new AdapterException("schema_limit", "HTTP snapshot exceeds 100 collections.");
                        result[collection] = combined = [];
                    }
                    if (combined.Count + rows.Count > Normalizer.MaxRows)
                        throw new AdapterException("row_limit", "HTTP reconciliation exceeds 10000 rows per collection; truncation is not accepted.");
                    combined.AddRange(rows);
                }
                if (source.Http.PageParameter is null || current.Values.All(rows => rows.Count == 0)) return result;
            }
            throw new AdapterException("pagination_limit", "No empty page was received within maxPages. Increase the bounded limit or publish a complete snapshot; partial data is not accepted.");
        }
        catch (AdapterException) { throw; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new AdapterException("timeout", "HTTP snapshot exceeded its total timeout. Check endpoint availability or increase the bounded timeout."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or FormatException or InvalidOperationException)
        { throw new AdapterException("http_read", "Cannot read the authorized GET endpoint. Check network access, TLS, credentials and response format."); }
    }

    private static Uri PageUri(Uri endpoint, HttpSourceOptions options, int index)
    {
        if (options.PageParameter is null) return endpoint;
        var query = endpoint.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !Uri.UnescapeDataString(part.Split('=')[0].Replace("+", " ")).Equals(options.PageParameter, StringComparison.Ordinal))
            .ToList();
        query.Add(Uri.EscapeDataString(options.PageParameter) + "=" +
            (options.FirstPage + index).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return new UriBuilder(endpoint) { Query = string.Join("&", query) }.Uri;
    }
}
