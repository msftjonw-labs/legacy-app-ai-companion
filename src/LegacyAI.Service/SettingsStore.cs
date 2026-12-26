using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using LegacyAI.Contracts;
using LegacyAI.Inference;

namespace LegacyAI.Service;

public sealed class SettingsStore
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _path;
    private readonly byte[] _key;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ServiceSettings _current;
    public string StateDirectory { get; }
    public ServiceSettings Current => Volatile.Read(ref _current);

    public SettingsStore(string stateDirectory, string encryptionKey)
    {
        StateDirectory = Path.GetFullPath(stateDirectory);
        Directory.CreateDirectory(StateDirectory);
        _path = Path.Combine(StateDirectory, "settings.enc");
        _key = Convert.FromBase64String(encryptionKey);
        if (_key.Length != 32) throw new InvalidOperationException("LEGACYAI_CONFIG_KEY must be a base64-encoded 32-byte key.");
        _current = File.Exists(_path) ? Load() : new();
        Validate(_current);
    }

    private ServiceSettings Load()
    {
        var bytes = File.ReadAllBytes(_path);
        if (bytes.Length < 29 || bytes[0] != ContractVersion.Current)
            throw new InvalidDataException("Encrypted settings version or length is invalid. Restore settings and the original config key.");
        var clear = new byte[bytes.Length - 29];
        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(bytes.AsSpan(1, 12), bytes.AsSpan(29), bytes.AsSpan(13, 16), clear);
        return JsonSerializer.Deserialize<ServiceSettings>(clear, Json) ?? throw new InvalidDataException("Settings are empty.");
    }

    public async Task UpdateAsync(Func<ServiceSettings, ServiceSettings> update, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var next = update(Current);
            Validate(next);
            var clear = JsonSerializer.SerializeToUtf8Bytes(next, Json);
            var bytes = new byte[29 + clear.Length];
            bytes[0] = ContractVersion.Current;
            RandomNumberGenerator.Fill(bytes.AsSpan(1, 12));
            using var aes = new AesGcm(_key, 16);
            aes.Encrypt(bytes.AsSpan(1, 12), clear, bytes.AsSpan(29), bytes.AsSpan(13, 16));
            var temporary = _path + ".tmp";
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            File.Move(temporary, _path, true);
            Volatile.Write(ref _current, next);
        }
        finally { _gate.Release(); }
    }

    public static void ValidateSource(SourceDefinition source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.DisplayName is null || source.MappingVersion is null || source.Mappings is null ||
            source.Rules is null || source.Http is null || source.TimeZone is null || source.AdapterType is null ||
            source.Mappings.Any(m => m.Value is null || m.Value.Collection is null || m.Value.Fields is null ||
                m.Value.Fields.Any(f => f.Value is null)))
            throw new ArgumentException("Source configuration contains null required fields.");
        if (source.Version != ContractVersion.Current || !ValidId(source.Id) || !ValidId(source.ApplicationId))
            throw new ArgumentException("Version must be 1; source and application IDs must be 1..64 ASCII letters, digits, underscores or hyphens.");
        if (source.PollSeconds is < 2 or > 3600 || source.DisplayName.Length > 120 || source.MappingVersion.Length is < 1 or > 64)
            throw new ArgumentException("Polling must be 2..3600 seconds. Display name and mapping version must be bounded.");
        if (source.Rules.CoversPerServer is < 1 or > 1000 || source.Rules.SeatingCapacity is < 1 or > 100000)
            throw new ArgumentException("Invalid positive staffing ratio or seating capacity.");
        _ = TimeZoneInfo.FindSystemTimeZoneById(source.TimeZone);
        if (source.Mappings.Count > 4 || source.Mappings.Values.Any(m => m.Collection.Length > 128 ||
            m.Fields.Count > 16 || m.Fields.Any(f => f.Key.Length > 64 || f.Value.Length > 128)))
            throw new ArgumentException("Mapping size exceeds supported limits.");
        if (source.Http.MaxPages is < 1 or > 100 || source.Http.TimeoutSeconds is < 1 or > 30 ||
            source.Http.FirstPage < 0 || source.BearerToken?.Length > 4096)
            throw new ArgumentException("HTTP page, timeout, or credential limits exceeded.");
    }

    public static void Validate(ServiceSettings settings)
    {
        if (settings.Sources is null || settings.Inference is null || settings.Inference.Model is null)
            throw new ArgumentException("Settings require sources and inference configuration.");
        if (settings.Version != ContractVersion.Current || settings.Sources.Count > 16 ||
            settings.Sources.Select(s => s.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != settings.Sources.Count)
            throw new ArgumentException("Version must be 1; at most 16 uniquely named sources are supported.");
        if (settings.RetentionDays is < 1 or > 90) throw new ArgumentException("Retention must be 1..90 days.");
        foreach (var source in settings.Sources) ValidateSource(source);
        if (settings.WeekStart is not null && (!DateOnly.TryParseExact(settings.WeekStart, "yyyy-MM-dd", out var date) || date.DayOfWeek != DayOfWeek.Monday))
            throw new ArgumentException("Calendar week must be a Monday in yyyy-MM-dd format.");
        var inference = settings.Inference;
        if (inference.Provider is not ("mock" or "foundry-local" or "openai-compatible") || inference.TimeoutSeconds is < 1 or > 30 ||
            inference.MaxTokens is < 32 or > 1024 || inference.Model.Length is < 1 or > 128 || inference.ApiKey?.Length > 4096)
            throw new ArgumentException("Invalid inference provider, model, timeout, token limit or credential.");
        if (inference.Provider != "mock" &&
            (!Uri.TryCreate(inference.Endpoint, UriKind.Absolute, out var endpoint) || !LocalInferenceEndpoint.IsLocal(endpoint)))
            throw new ArgumentException("Inference is local-only. Configure a loopback Foundry Local endpoint, not a cloud or LAN URL.");
    }

    private static bool ValidId(string value) => Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);
}
