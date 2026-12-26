using Microsoft.Data.Sqlite;

if (args.Length == 1 && args[0] == "--bridge")
{
    await LegacyAI.SnapshotPublisher.HostBridge.RunAsync();
    return 0;
}
if (args.Length == 0 || args.Contains("--help"))
{
    Console.WriteLine("LegacyAI optional snapshot publisher --source <live.db> --output <published.db> [--interval 5] [--once]");
    return 0;
}
string Value(string key)
{
    var index = Array.IndexOf(args, key);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : throw new ArgumentException($"Missing {key} value.");
}
try
{
    var source = Path.GetFullPath(Value("--source"));
    var output = Path.GetFullPath(Value("--output"));
    if (source.Equals(output, StringComparison.OrdinalIgnoreCase) || !File.Exists(source))
        throw new ArgumentException("Source must exist and output must be a different file in a dedicated export directory.");
    var seconds = args.Contains("--interval") ? int.Parse(Value("--interval"), System.Globalization.CultureInfo.InvariantCulture) : 5;
    if (seconds is < 2 or > 3600) throw new ArgumentException("Interval must be 2..3600 seconds.");
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    do
    {
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var read = new SqliteConnection(new SqliteConnectionStringBuilder
                   { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 1 }.ToString()))
            using (var write = new SqliteConnection(new SqliteConnectionStringBuilder
                   { DataSource = temporary, Pooling = false }.ToString()))
            {
                read.Open();
                using var queryOnly = read.CreateCommand();
                queryOnly.CommandText = "PRAGMA query_only=ON;";
                queryOnly.ExecuteNonQuery();
                write.Open();
                // SQLite's online backup API includes committed WAL pages; a raw file copy does not.
                read.BackupDatabase(write);
                using var journal = write.CreateCommand();
                journal.CommandText = "PRAGMA journal_mode=DELETE;";
                if (!string.Equals(Convert.ToString(journal.ExecuteScalar()), "delete", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Cannot finalize a self-contained snapshot without WAL sidecars.");
                using var integrity = write.CreateCommand();
                integrity.CommandText = "PRAGMA integrity_check;";
                if (!Equals(integrity.ExecuteScalar(), "ok"))
                    throw new InvalidDataException("SQLite snapshot integrity check failed.");
            }
            File.Move(temporary, output, true);
            Console.WriteLine($"{DateTimeOffset.UtcNow:O} Published committed SQLite snapshot.");
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine($"{DateTimeOffset.UtcNow:O} Snapshot failed ({ex.GetType().Name}); previous snapshot retained. Check authorized paths, locks and WAL/SHM read permissions.");
            if (args.Contains("--once")) return 1;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        if (args.Contains("--once")) break;
        try { await Task.Delay(TimeSpan.FromSeconds(seconds), cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
    } while (!cancellation.IsCancellationRequested);
    return 0;
}
catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
