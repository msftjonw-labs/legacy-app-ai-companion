using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using LegacyAI.Contracts;
using Microsoft.Data.SqlClient;

namespace LegacyAI.Adapters.SqlServer;

public static class SqlServerConfiguration
{
    public static IReadOnlyList<SqlServerReference> Discover(string path) =>
        Read(path).Select(entry => Reference(path, entry.Name, entry.Connection)).Where(reference => reference is not null)
            .Cast<SqlServerReference>().ToArray();

    public static string ConnectionString(SqlServerReference reference)
    {
        var entry = Read(reference.ConfigurationPath).SingleOrDefault(entry => entry.Name == reference.ConnectionName);
        if (entry.Connection is null || Reference(reference.ConfigurationPath, entry.Name, entry.Connection) != reference)
            throw new AdapterException("sqlserver_source_changed", "SQL Server configuration changed. Validate the application and approve its new database scope before reading.");
        var original = entry.Connection;
        if (!original.IntegratedSecurity && (string.IsNullOrWhiteSpace(original.UserID) || string.IsNullOrEmpty(original.Password)))
            throw new AdapterException("sqlserver_credentials", "Configure a dedicated read-only SQL Server login locally, or use Windows integrated authentication. Never enter credentials into the companion or chat.");
        return new SqlConnectionStringBuilder
        {
            DataSource = original.DataSource,
            InitialCatalog = original.InitialCatalog,
            IntegratedSecurity = original.IntegratedSecurity,
            UserID = original.IntegratedSecurity ? "" : original.UserID,
            Password = original.IntegratedSecurity ? "" : original.Password,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = false,
            PersistSecurityInfo = false,
            ApplicationIntent = ApplicationIntent.ReadOnly,
            Pooling = false,
            Enlist = false,
            ConnectTimeout = 5
        }.ConnectionString;
    }

    private static SqlServerReference? Reference(string path, string name, SqlConnectionStringBuilder connection)
    {
        if (string.IsNullOrWhiteSpace(connection.InitialCatalog)) return null;
        if (string.IsNullOrWhiteSpace(connection.DataSource) || connection.DataSource.Length > 256 ||
            connection.InitialCatalog.Length > 128 || name.Length is < 1 or > 128 ||
            connection.AttachDBFilename.Length > 0 || connection.UserInstance || connection.FailoverPartner.Length > 0 ||
            connection.Authentication is not (SqlAuthenticationMethod.NotSpecified or SqlAuthenticationMethod.SqlPassword) ||
            connection.Authentication == SqlAuthenticationMethod.SqlPassword && connection.IntegratedSecurity)
            throw new AdapterException("sqlserver_configuration", "Configure one SQL Server/database using Windows integrated authentication or a SQL login. Attached files, user instances, failover partners, and other authentication methods are unsupported.");
        return new(connection.DataSource, connection.InitialCatalog, path, name, connection.IntegratedSecurity);
    }

    private static List<(string Name, SqlConnectionStringBuilder Connection)> Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 65536)
                throw new AdapterException("sqlserver_configuration", "SQL Server configuration exceeds the 64 KiB discovery limit.");
            var entries = new List<(string, SqlConnectionStringBuilder)>();
            if (Path.GetExtension(path).Equals(".config", StringComparison.OrdinalIgnoreCase))
            {
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536 });
                var document = XDocument.Load(reader);
                foreach (var entry in document.Root?.Element("connectionStrings")?.Elements("add") ?? [])
                {
                    var provider = (string?)entry.Attribute("providerName");
                    if (provider is not null && provider is not ("System.Data.SqlClient" or "Microsoft.Data.SqlClient")) continue;
                    Add((string?)entry.Attribute("name"), (string?)entry.Attribute("connectionString"));
                }
            }
            else
            {
                using var document = JsonDocument.Parse(stream);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return entries;
                foreach (var property in document.RootElement.EnumerateObject())
                    if (property.Name.Equals("connectionStrings", StringComparison.OrdinalIgnoreCase) &&
                        property.Value.ValueKind == JsonValueKind.Object)
                        foreach (var entry in property.Value.EnumerateObject())
                        {
                            if (entry.Value.ValueKind != JsonValueKind.String)
                                throw new AdapterException("sqlserver_configuration", "ConnectionStrings must contain named connection-string values.");
                            Add(entry.Name, entry.Value.GetString());
                        }
            }
            return entries;

            void Add(string? name, string? value)
            {
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value) || entries.Any(entry => entry.Item1 == name))
                    throw new AdapterException("sqlserver_configuration", "SQL Server connection strings require unique nonempty names and values.");
                entries.Add((name, new(value)));
            }
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or XmlException or InvalidOperationException)
        {
            throw new AdapterException("sqlserver_configuration", "Cannot parse declared SQL Server connection strings. Review the local configuration; credentials and configuration contents are not displayed.");
        }
    }
}
