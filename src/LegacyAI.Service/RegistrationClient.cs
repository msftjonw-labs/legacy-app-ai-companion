using System.Net.Http.Headers;
using System.Net.Http.Json;
using LegacyAI.Contracts;

namespace LegacyAI.Service;

public sealed class RegistrationClient : IDisposable, ITabularSource
{
    private readonly HttpClient client;
    private readonly string dataKey;
    public Uri Origin { get; }
    public RegistrationClient(string endpoint, string key)
    {
        Origin = new Uri(new Uri(endpoint).GetLeftPart(UriPartial.Authority) + "/");
        var address = System.Net.IPAddress.Parse(Origin.Host);
        var bytes = address.GetAddressBytes();
        if (Origin.Scheme != "http" || Origin.UserInfo.Length > 0 || !System.Net.IPAddress.IsLoopback(address) &&
            !(bytes is [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _]))
            throw new ArgumentException("Registration bridge must use a numeric private local origin.");
        if (key.Length < 32) throw new ArgumentException("Registration bridge key must be strong.");
        dataKey = key;
        client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = Origin, Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 16 * 1024 * 1024 };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }
    public async Task<T> GetAsync<T>(string route, CancellationToken token)
    {
        using var response = await client.GetAsync(route, token);
        await CheckAsync(response, token);
        return await response.Content.ReadFromJsonAsync<T>(token) ?? throw new InvalidDataException("Empty registration response.");
    }
    public async Task<AppRegistration> PostAsync(string route, object? body, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync(route, body ?? new { }, token);
        await CheckAsync(response, token);
        return await response.Content.ReadFromJsonAsync<AppRegistration>(token) ?? throw new InvalidDataException("Empty registration response.");
    }
    public async Task DeleteAsync(string route, CancellationToken token)
    {
        using var response = await client.DeleteAsync(route, token);
        await CheckAsync(response, token);
    }
    public async Task<TabularSnapshot> TabularAsync(string id, TabularPlan plan, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync("registrations/" + id + "/tabular", plan, token);
        await CheckAsync(response, token);
        return await response.Content.ReadFromJsonAsync<TabularSnapshot>(token) ?? throw new InvalidDataException("Empty tabular snapshot response.");
    }
    public Task<TabularSchema> SchemaAsync(string id, CancellationToken token) =>
        GetAsync<TabularSchema>("registrations/" + id + "/schema", token);
    public async Task<SourceDefinition> SourceAsync(string id, CancellationToken token)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Select a valid registration.");
        var registration = await GetAsync<AppRegistration>("registrations/" + id, token);
        if (registration.Status != "Ready" || registration.Source is null)
            throw new ArgumentException("Registration is not ready: " + registration.Message);
        return registration.Source with { Endpoint = new Uri(Origin, "snapshot?id=" + id).AbsoluteUri, BearerToken = dataKey };
    }
    public void Dispose() => client.Dispose();
    private static async Task CheckAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        var text = await response.Content.ReadAsStringAsync(token);
        string? message = null;
        if (text.Length > 0)
        {
            try { message = System.Text.Json.JsonSerializer.Deserialize<BridgeFailure>(text, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))?.Error; }
            catch (System.Text.Json.JsonException exception) { throw new InvalidDataException("Invalid host bridge error response.", exception); }
        }
        message ??= "Host bridge returned HTTP " + (int)response.StatusCode + ".";
        if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.NotFound)
            throw new ArgumentException(message);
        throw new HttpRequestException(message, null, response.StatusCode);
    }
    private sealed record BridgeFailure(string? Error);
}
