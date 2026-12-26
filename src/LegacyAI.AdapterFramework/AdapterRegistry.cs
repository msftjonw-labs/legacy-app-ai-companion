using LegacyAI.Contracts;

namespace LegacyAI.AdapterFramework;

public sealed class AdapterRegistry(IEnumerable<ILegacyApplicationAdapter> adapters)
{
    private readonly Dictionary<string, ILegacyApplicationAdapter> _adapters =
        adapters.ToDictionary(a => a.Type, StringComparer.OrdinalIgnoreCase);

    public ILegacyApplicationAdapter Resolve(string type) =>
        _adapters.TryGetValue(type, out var adapter) ? adapter :
        throw new AdapterException("unsupported_adapter", "Unsupported integration surface. Export SQLite, CSV/JSON, or an existing read-only HTTP endpoint.");
}
