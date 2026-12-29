using System.Security.Cryptography;
using System.Text;
using LegacyAI.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LegacyAI.SnapshotPublisher;

public static class HostBridge
{
    public static WebApplication Build(string state, string origin, string key)
    {
        if (key.Length < 32) throw new ArgumentException("Bridge key must be strong.");
        var uri = new Uri(origin);
        if (uri.Scheme != "http" || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || !System.Net.IPAddress.TryParse(uri.Host, out var address) ||
            !(System.Net.IPAddress.IsLoopback(address) || address.GetAddressBytes() is [192, 168, _, _] or [10, _, _, _] ||
                address.GetAddressBytes() is [172, >= 16 and <= 31, _, _]) || uri.AbsolutePath != "/")
            throw new ArgumentException("Bind the bridge only to one numeric private/loopback HTTP origin.");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.WebHost.UseUrls(origin);
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16384);
        builder.Services.AddSingleton(new RegistrationEngine(state));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString())),
                SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + key))))
            { context.Response.StatusCode = 401; return; }
            try { await next(); }
            catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException or LegacyAI.Contracts.AdapterException)
            {
                app.Logger.LogWarning("Bridge request failed: {Type}", exception.GetType().Name);
                context.Response.StatusCode = exception is KeyNotFoundException ? 404 : exception is ArgumentException ? 400 : 503;
                await context.Response.WriteAsJsonAsync(new { error = exception.Message });
            }
        });
        app.MapGet("/health", () => new { status = "ready", component = "authorized-host-bridge" });
        app.MapGet("/registrations", (RegistrationEngine engine) => engine.List());
        app.MapGet("/registrations/{id}", (string id, RegistrationEngine engine) => engine.Get(id));
        app.MapPost("/registrations", (PathRequest request, RegistrationEngine engine) => engine.Create(request.Path, request.SourcePath, request.Discover));
        app.MapDelete("/registrations", (RegistrationEngine engine) =>
        {
            engine.RemoveAll();
            app.Logger.LogInformation("All application registrations removed. External applications and data are unchanged.");
            return Results.NoContent();
        });
        app.MapDelete("/registrations/{id}", (string id, RegistrationEngine engine) =>
        {
            engine.Remove(id);
            app.Logger.LogInformation("Application registration {Id} removed. External applications and data are unchanged.", id);
            return Results.NoContent();
        });
        app.MapPost("/registrations/{id}/authorize", (string id, RegistrationEngine engine) => engine.Authorize(id));
        app.MapPost("/registrations/{id}/resume", (string id, RegistrationEngine engine) => engine.Resume(id));
        app.MapPost("/registrations/{id}/resolve", (string id, RegistrationEngine engine) => engine.Resolve(id));
        app.MapPost("/registrations/{id}/source", (string id, PathRequest request, RegistrationEngine engine) => engine.SelectSource(id, request.Path));
        app.MapPost("/registrations/{id}/application", (string id, PathRequest request, RegistrationEngine engine) => engine.SelectApplication(id, request.Path));
        app.MapGet("/snapshot", (string id, RegistrationEngine engine) => engine.Snapshot(id));
        app.MapGet("/registrations/{id}/schema", (string id, RegistrationEngine engine) => engine.Schema(id));
        app.MapPost("/registrations/{id}/tabular", (string id, TabularPlan plan, RegistrationEngine engine) => engine.Tabular(id, plan));
        return app;
    }

    public static async Task RunAsync()
    {
        var app = Build(Environment.GetEnvironmentVariable("LEGACYAI_BRIDGE_STATE") ?? throw new InvalidOperationException("Bridge state is required."),
            Environment.GetEnvironmentVariable("LEGACYAI_BRIDGE_URL") ?? throw new InvalidOperationException("Bridge origin is required."),
            Environment.GetEnvironmentVariable("LEGACYAI_DATA_KEY") ?? throw new InvalidOperationException("Bridge key is required."));
        await app.RunAsync();
    }
    public sealed record PathRequest(string Path, string? SourcePath = null, bool Discover = false);
}
