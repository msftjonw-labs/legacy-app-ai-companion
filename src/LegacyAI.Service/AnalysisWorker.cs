using System.Collections.Concurrent;
using System.Text.Json;
using LegacyAI.AdapterFramework;
using LegacyAI.BusinessRules;
using LegacyAI.Contracts;
using LegacyAI.Inference;

namespace LegacyAI.Service;

public sealed record SourceAnalysis(
    string SourceId, string ApplicationId, string Status, string Message, DateTimeOffset? LastSuccess,
    string? ChangeToken, IReadOnlyList<Recommendation> Recommendations);

public sealed class AnalysisState
{
    private readonly ConcurrentDictionary<string, SourceAnalysis> _sources = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<SourceAnalysis> All => _sources.Values.OrderBy(s => s.SourceId).ToArray();
    public void Set(SourceAnalysis source) => _sources[source.SourceId] = source;
    public SourceAnalysis? Get(string id) => _sources.GetValueOrDefault(id);
    public void Remove(string id) => _sources.TryRemove(id, out _);
}

public sealed class AnalysisWorker(
    SettingsStore settings, AdapterRegistry registry, AnalysisState state,
    IHttpClientFactory clients, ILogger<AnalysisWorker> logger) : BackgroundService
{
    private readonly Dictionary<string, DateTimeOffset> _due = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _configuration = new(StringComparer.OrdinalIgnoreCase);
    private readonly RestaurantRules _rules = new();
    private readonly string[] _modelOrigins = (Environment.GetEnvironmentVariable("LEGACYAI_ALLOWED_MODEL_ORIGINS") ?? "")
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private readonly string _latestPath = Path.Combine(settings.StateDirectory, "latest.json");
    private readonly string _historyPath = Path.Combine(settings.StateDirectory, "history");
    private DateTimeOffset _lastRetention = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(_historyPath);
        if (File.Exists(_latestPath))
        {
            var cached = JsonSerializer.Deserialize<SourceAnalysis[]>(await File.ReadAllTextAsync(_latestPath, stoppingToken), SettingsStore.Json)
                ?? throw new InvalidDataException("Recommendation cache is malformed.");
            foreach (var source in cached)
                state.Set(source with { Status = "stale", Message = "Persisted results; awaiting a fresh source read." });
        }
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            var current = settings.Current;
            var enabled = current.Sources.Where(s => s.Enabled).ToArray();
            foreach (var stale in state.All.Where(s => !enabled.Any(e => e.Id.Equals(s.SourceId, StringComparison.OrdinalIgnoreCase))))
            {
                state.Remove(stale.SourceId);
                _due.Remove(stale.SourceId);
                _configuration.Remove(stale.SourceId);
            }
            // Each source is bounded; separate tasks prevent a slow model/source blocking other applications.
            await Parallel.ForEachAsync(enabled, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stoppingToken },
                async (source, token) => await PollAsync(source, current, token));
            await SaveLatestAsync(stoppingToken);
            if (DateTimeOffset.UtcNow - _lastRetention > TimeSpan.FromMinutes(10))
            {
                var history = Directory.EnumerateFiles(_historyPath, "*.json")
                    .OrderByDescending(File.GetLastWriteTimeUtc).ToArray();
                for (var index = 0; index < history.Length; index++)
                    if (index >= 1000 || File.GetLastWriteTimeUtc(history[index]) < DateTime.UtcNow.AddDays(-current.RetentionDays))
                        File.Delete(history[index]);
                _lastRetention = DateTimeOffset.UtcNow;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task PollAsync(SourceDefinition source, ServiceSettings current, CancellationToken stoppingToken)
    {
        var signature = JsonSerializer.Serialize(new { source, current.Inference, current.WeekStart }, SettingsStore.Json);
        bool configurationChanged;
        lock (_due)
        {
            configurationChanged = _configuration.GetValueOrDefault(source.Id) != signature;
            if (!configurationChanged && _due.GetValueOrDefault(source.Id) > DateTimeOffset.UtcNow) return;
            _due[source.Id] = DateTimeOffset.UtcNow.AddSeconds(source.PollSeconds);
            _configuration[source.Id] = signature;
        }
        var previous = state.Get(source.Id);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await registry.Resolve(source.AdapterType).ReadAsync(source, previous?.ChangeToken, timeout.Token);
            var week = current.WeekStart is null
                ? RestaurantRules.WeekOf(new DateOnly(DateTime.Now.Year, 12, 25))
                : DateOnly.ParseExact(current.WeekStart, "yyyy-MM-dd");
            var deterministic = _rules.Evaluate(result.Snapshot, week, source.TimeZone, source.Rules);
            state.Set(new(source.Id, source.ApplicationId, "healthy", "Read-only source reconciled; optional explanations pending.",
                result.Snapshot.ObservedAt, result.Snapshot.ChangeToken, deterministic));
            var recommendations = new List<Recommendation>(deterministic.Count);
            IInferenceProvider provider = current.Inference.Provider == "mock" ? new MockInferenceProvider() :
                new OpenAICompatibleInferenceProvider(current.Inference, clients.CreateClient("model"), _modelOrigins);
            foreach (var recommendation in deterministic)
            {
                var existing = previous?.Recommendations.FirstOrDefault(r => r.Id == recommendation.Id);
                if (current.Inference.Provider == "mock" && !result.Changed && !configurationChanged && existing?.ExplanationStatus == "available")
                {
                    recommendations.Add(recommendation with
                    {
                        Explanation = existing.Explanation, ExplanationStatus = existing.ExplanationStatus,
                        ExplanationProvider = existing.ExplanationProvider
                    });
                    continue;
                }
                if (recommendation.Findings.Count == 0)
                {
                    recommendations.Add(recommendation with { ExplanationStatus = "not_needed" });
                    continue;
                }
                InferenceResult explanation;
                if (timeout.IsCancellationRequested)
                    explanation = new(null, "unavailable: analysis explanation budget exhausted", current.Inference.Provider);
                else
                {
                    try { explanation = await provider.ExplainAsync(recommendation.Context, recommendation.Findings, timeout.Token); }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                    { explanation = new(null, "unavailable: analysis explanation budget exhausted", current.Inference.Provider); }
                }
                recommendations.Add(recommendation with
                {
                    Explanation = explanation.Explanation, ExplanationStatus = explanation.Status, ExplanationProvider = explanation.Provider
                });
            }
            var analysis = new SourceAnalysis(source.Id, source.ApplicationId, "healthy", "Read-only source reconciled.",
                result.Snapshot.ObservedAt, result.Snapshot.ChangeToken, recommendations);
            state.Set(analysis);
            if (result.Changed || configurationChanged || previous?.Status != "healthy")
            {
                var history = Path.Combine(_historyPath, $"{DateTime.UtcNow:yyyyMMddTHHmmssfffffff}-{source.Id}.json");
                await File.WriteAllTextAsync(history, JsonSerializer.Serialize(analysis, SettingsStore.Json), stoppingToken);
                logger.LogInformation("Analysis updated for source {SourceId}; deterministic findings retained independently of inference.", source.Id);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is AdapterException or IOException or UnauthorizedAccessException or ArgumentException or
                                   InvalidOperationException or OverflowException or OperationCanceledException or System.Net.Http.HttpRequestException or JsonException)
        {
            var code = ex is AdapterException adapter ? adapter.Code : ex.GetType().Name;
            var message = ex is AdapterException actionable ? actionable.Message :
                "Source analysis failed. Check source authorization, mappings, permissions, timeouts, and configuration.";
            state.Set(new(source.Id, source.ApplicationId, "error", message, previous?.LastSuccess,
                previous?.ChangeToken, previous?.Recommendations ?? []));
            logger.LogWarning("Source {SourceId} failed with {Code}; previous results are stale.", source.Id, code);
        }
    }

    private async Task SaveLatestAsync(CancellationToken cancellationToken)
    {
        var temporary = _latestPath + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(state.All, SettingsStore.Json), cancellationToken);
        File.Move(temporary, _latestPath, true);
    }
}
