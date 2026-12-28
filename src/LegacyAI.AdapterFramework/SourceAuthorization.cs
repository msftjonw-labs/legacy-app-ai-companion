using LegacyAI.Contracts;

namespace LegacyAI.AdapterFramework;

public sealed class SourceAuthorization
{
    private readonly string[] _roots;
    private readonly HashSet<string> _origins;
    private readonly HashSet<string> _sqlDatabases;

    public SourceAuthorization(IEnumerable<string> allowedRoots, IEnumerable<string> allowedHttpOrigins,
        IEnumerable<string>? allowedSqlDatabases = null)
    {
        _sqlDatabases = new(allowedSqlDatabases ?? [], StringComparer.Ordinal);
        _roots = allowedRoots.Select(root =>
        {
            if (string.IsNullOrWhiteSpace(root) || !System.IO.Path.IsPathFullyQualified(root))
                throw new ArgumentException("Allowed data roots must be explicit absolute directory paths.");
            return System.IO.Path.GetFullPath(root);
        }).ToArray();
        _origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var origin in allowedHttpOrigins)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || !IsHttp(uri) ||
                uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new ArgumentException("Allowed HTTP origins must contain only an HTTP(S) scheme, host and optional port.");
            _origins.Add(uri.GetLeftPart(UriPartial.Authority));
        }
    }

    public void Validate(SourceDefinition source)
    {
        if (source.Version != ContractVersion.Current || string.IsNullOrWhiteSpace(source.Id) ||
            string.IsNullOrWhiteSpace(source.ApplicationId) || string.IsNullOrWhiteSpace(source.MappingVersion) ||
            source.Mappings is null || source.Http is null || source.Mappings.Values.Any(mapping => mapping is null || mapping.Fields is null))
            throw new AdapterException("configuration", "Set supported version, source ID, application ID and mapping version.");
        if (source.PollSeconds < 1 || source.PollSeconds > 86400)
            throw new AdapterException("configuration", "Polling must be between 1 and 86400 seconds.");
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(source.TimeZone); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        { throw new AdapterException("timezone", "Configure a valid system timezone ID."); }
        if (string.Equals(source.AdapterType, "http", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(source.Endpoint, UriKind.Absolute, out var endpoint))
                throw new AdapterException("endpoint", "Configure an absolute authorized HTTP(S) endpoint.");
            ValidateEndpoint(endpoint);
        }
        else if (string.Equals(source.AdapterType, "file", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(source.AdapterType, "sqlite", StringComparison.OrdinalIgnoreCase))
        {
            ValidatePath(source.Path);
        }
        else if (string.Equals(source.AdapterType, "sqlserver", StringComparison.OrdinalIgnoreCase))
        {
            if (source.SqlServer is null || !_sqlDatabases.Contains(source.SqlServer.Scope))
                throw new AdapterException("unauthorized_database", "Approve the exact SQL Server/database before connecting.");
            ValidatePath(source.SqlServer.ConfigurationPath);
        }
        else throw new AdapterException("unsupported_adapter", "Use sqlite, sqlserver, file or http with an explicitly authorized integration surface.");
    }

    public void ValidateEndpoint(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || !IsHttp(endpoint) || endpoint.UserInfo.Length != 0 ||
            endpoint.Fragment.Length != 0 || !_origins.Contains(endpoint.GetLeftPart(UriPartial.Authority)))
            throw new AdapterException("unauthorized_endpoint", "Endpoint must match an explicitly allowed HTTP(S) origin and contain no URL credentials or fragment. Redirects are not supported.");
    }

    public void ValidatePath(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path) ||
                path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                (OperatingSystem.IsWindows() && path.IndexOf(':', 2) >= 0))
                throw new AdapterException("unauthorized_path", "Configure a fully qualified regular file path inside an explicitly authorized data root.");
            var full = System.IO.Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!_roots.Any(root => full.StartsWith(System.IO.Path.TrimEndingDirectorySeparator(root) +
                    System.IO.Path.DirectorySeparatorChar, comparison)))
                throw new AdapterException("unauthorized_path", "Source is outside the explicitly configured data roots.");
            for (var current = full; !string.IsNullOrEmpty(current); current = System.IO.Path.GetDirectoryName(current))
                if ((System.IO.File.Exists(current) || Directory.Exists(current)) &&
                    (System.IO.File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new AdapterException("unauthorized_path", "Reparse points and symbolic links are not allowed in source paths. Publish a snapshot in a regular authorized directory.");
        }
        catch (AdapterException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { throw new AdapterException("unauthorized_path", "Source path cannot be safely authorized. Check the configured root and directory permissions."); }
    }

    private static bool IsHttp(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
}
