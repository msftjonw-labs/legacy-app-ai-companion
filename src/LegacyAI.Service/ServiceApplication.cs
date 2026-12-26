using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using LegacyAI.AdapterFramework;
using LegacyAI.BusinessRules;
using LegacyAI.Contracts;
using LegacyAI.Inference;
using LegacyAI.Service;

namespace LegacyAI.Service;

public static class ServiceApplication
{
    public static WebApplication Build(string[] args, Action<IServiceCollection> registerAdapters)
    {
        var builder = WebApplication.CreateBuilder(args);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) &&
            !args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase)))
            builder.WebHost.UseUrls("http://127.0.0.1:5080");
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 131072);
        var adminKey = Environment.GetEnvironmentVariable("LEGACYAI_ADMIN_KEY");
        if (string.IsNullOrEmpty(adminKey) || adminKey.Length < 24)
            throw new InvalidOperationException("Set LEGACYAI_ADMIN_KEY to a random secret of at least 24 characters.");
        var configKey = Environment.GetEnvironmentVariable("LEGACYAI_CONFIG_KEY") ??
            throw new InvalidOperationException("Set LEGACYAI_CONFIG_KEY to a persistent base64-encoded random 32-byte key.");
        var roots = (Environment.GetEnvironmentVariable("LEGACYAI_ALLOWED_ROOTS") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var origins = (Environment.GetEnvironmentVariable("LEGACYAI_ALLOWED_HTTP_ORIGINS") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var modelOrigins = (Environment.GetEnvironmentVariable("LEGACYAI_ALLOWED_MODEL_ORIGINS") ?? "http://127.0.0.1:39839;http://localhost:39839")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var authorization = new SourceAuthorization(roots, origins);
        builder.Services.AddSingleton(authorization);
        builder.Services.AddSingleton(new SettingsStore(Environment.GetEnvironmentVariable("LEGACYAI_STATE") ?? Path.Combine(AppContext.BaseDirectory, "state"), configKey));
        registerAdapters(builder.Services);
        builder.Services.AddSingleton<AdapterRegistry>();
        builder.Services.AddSingleton<AnalysisState>();
        builder.Services.AddHostedService<AnalysisWorker>();
        builder.Services.AddHttpClient("model").ConfigurePrimaryHttpMessageHandler(LocalInferenceEndpoint.CreateHandler);
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddConcurrencyLimiter("api", options => { options.PermitLimit = 8; options.QueueLimit = 0; });
        });
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.CacheControl = "no-store";
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                var provided = context.Request.Headers["X-LegacyAI-Key"].ToString();
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(provided)), SHA256.HashData(Encoding.UTF8.GetBytes(adminKey))))
                {
                    context.Response.StatusCode = 401;
                    await context.Response.WriteAsJsonAsync(new { error = "Authentication required. Provide X-LegacyAI-Key." });
                    return;
                }
            }
            try { await next(); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or AdapterException or TimeZoneNotFoundException or InvalidTimeZoneException or JsonException or BadHttpRequestException)
            {
                var code = ex is AdapterException adapter ? adapter.Code : "invalid_request";
                app.Logger.LogWarning("API validation failed with {Code}.", code);
                context.Response.StatusCode = 400;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = code,
                    message = ex is AdapterException actionable ? actionable.Message : "Invalid configuration or request. Check field values, mappings, timezone and authorized source."
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                app.Logger.LogError("Persistence/access failed with {ErrorType}. Check configured paths and permissions.", ex.GetType().Name);
                context.Response.StatusCode = 503;
                await context.Response.WriteAsJsonAsync(new { error = "Persistence/access failed. Check configured paths and permissions; changes were not confirmed." });
            }
        });
        app.UseRateLimiter();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/health/ready", (SettingsStore _) => Results.Ok(new { status = "ready", sourceHealth = "/api/status" }));
        var api = app.MapGroup("/api").RequireRateLimiting("api");
        api.MapGet("/config", (SettingsStore settings) => new
        {
            settings.Current.Version,
            settings.Current.WeekStart,
            settings.Current.RetentionDays,
            sources = settings.Current.Sources.Select(s => new { definition = s with { BearerToken = null }, hasCredential = !string.IsNullOrEmpty(s.BearerToken) }),
            inference = settings.Current.Inference with { ApiKey = null },
            hasInferenceCredential = !string.IsNullOrEmpty(settings.Current.Inference.ApiKey),
            authorizedRoots = roots,
            authorizedHttpOrigins = origins,
            authorizedModelOrigins = modelOrigins
        });
        api.MapGet("/status", (AnalysisState state) => state.All.Select(s => new
        {
            s.SourceId,
            s.ApplicationId,
            s.Status,
            s.Message,
            s.LastSuccess,
            ageSeconds = s.LastSuccess is null ? (double?)null : (DateTimeOffset.UtcNow - s.LastSuccess.Value).TotalSeconds
        }));
        api.MapGet("/recommendations", (AnalysisState state) => state.All);
        api.MapPost("/sources/discover", async (SourceDefinition source, AdapterRegistry registry, CancellationToken token) =>
        {
            SettingsStore.ValidateSource(source);
            var capabilities = await registry.Resolve(source.AdapterType).DiscoverAsync(source, token);
            return capabilities with { SuggestedMappings = RestaurantMappingSuggestions.Suggest(capabilities.Collections) };
        });
        api.MapPost("/sources/test", async (SourceDefinition source, AdapterRegistry registry, CancellationToken token) =>
        {
            SettingsStore.ValidateSource(source);
            return await registry.Resolve(source.AdapterType).ValidateAsync(source, token);
        });
        api.MapPost("/sources/preview", async (SourceDefinition source, AdapterRegistry registry, CancellationToken token) =>
        {
            SettingsStore.ValidateSource(source);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await registry.Resolve(source.AdapterType).ReadAsync(source, null, timeout.Token);
            return new
            {
                result.Snapshot.ApplicationId,
                result.Snapshot.ObservedAt,
                reservations = result.Snapshot.Reservations.Take(5),
                staffShifts = result.Snapshot.StaffShifts.Take(5),
                inventory = result.Snapshot.Inventory.Take(5),
                counts = new { reservations = result.Snapshot.Reservations.Count, staffShifts = result.Snapshot.StaffShifts.Count, inventory = result.Snapshot.Inventory.Count }
            };
        });
        api.MapPut("/sources/{id}", async (string id, SourceDefinition source, SettingsStore settings, AdapterRegistry registry, CancellationToken token) =>
        {
            if (!string.Equals(id, source.Id, StringComparison.Ordinal)) throw new ArgumentException("Source ID mismatch.");
            SettingsStore.ValidateSource(source);
            _ = registry.Resolve(source.AdapterType);
            authorization.Validate(source);
            await settings.UpdateAsync(current =>
            {
                var existing = current.Sources.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                var saved = source with
                {
                    BearerToken = source.BearerToken ??
                    (source.Endpoint == existing?.Endpoint && source.AdapterType == existing?.AdapterType ? existing?.BearerToken : null)
                };
                return current with { Sources = [.. current.Sources.Where(s => !s.Id.Equals(id, StringComparison.OrdinalIgnoreCase)), saved] };
            }, token);
            app.Logger.LogInformation("Source configuration saved for {SourceId}; enabled={Enabled}.", source.Id, source.Enabled);
            return Results.Ok(new { status = "saved" });
        });
        api.MapDelete("/sources/{id}", async (string id, SettingsStore settings, CancellationToken token) =>
        {
            await settings.UpdateAsync(current => current with
            { Sources = current.Sources.Where(s => !s.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList() }, token);
            app.Logger.LogInformation("Source configuration removed.");
            return Results.NoContent();
        });
        api.MapPut("/inference", async (InferenceOptions inference, SettingsStore settings, CancellationToken token) =>
        {
            if (inference.Provider != "mock")
            {
                if (!Uri.TryCreate(inference.Endpoint, UriKind.Absolute, out var uri) || !LocalInferenceEndpoint.IsLocal(uri) ||
                    !modelOrigins.Any(origin =>
                        new Uri(origin).GetLeftPart(UriPartial.Authority).Equals(uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("Only local inference is permitted. Explicitly authorize the local endpoint with LEGACYAI_ALLOWED_MODEL_ORIGINS.");
            }
            await settings.UpdateAsync(current => current with
            {
                Inference = inference with
                {
                    ApiKey = inference.ApiKey ??
                (inference.Endpoint == current.Inference.Endpoint ? current.Inference.ApiKey : null)
                }
            }, token);
            app.Logger.LogInformation("Inference configuration saved; provider {Provider}.", inference.Provider);
            return Results.Ok(new { status = "saved" });
        });
        api.MapPut("/calendar", async (CalendarRequest request, SettingsStore settings, CancellationToken token) =>
        {
            var monday = RestaurantRules.WeekOf(DateOnly.ParseExact(request.Date, "yyyy-MM-dd"));
            await settings.UpdateAsync(current => current with { WeekStart = monday.ToString("yyyy-MM-dd") }, token);
            return Results.Ok(new { weekStart = monday.ToString("yyyy-MM-dd") });
        });
        api.MapPut("/retention", async (RetentionRequest request, SettingsStore settings, CancellationToken token) =>
        {
            await settings.UpdateAsync(current => current with { RetentionDays = request.Days }, token);
            app.Logger.LogInformation("Recommendation history retention updated to {Days} days.", request.Days);
            return Results.Ok(new { retentionDays = request.Days });
        });
        api.MapFallback(() => Results.NotFound(new { error = "Unknown API endpoint." }));
        app.MapFallbackToFile("index.html");
        return app;
    }
}

public sealed record CalendarRequest(string Date);
public sealed record RetentionRequest(int Days);
