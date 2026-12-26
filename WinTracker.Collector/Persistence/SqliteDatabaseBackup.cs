using System.Globalization;
using Microsoft.Data.Sqlite;

// Runs on the writer thread between transactions, so backup cannot compete with
// this Collector's inserts. A failed backup must never stop recording.
internal sealed class SqliteDatabaseBackup(string directory, TimeProvider? clock = null)
{
    private const string Prefix = "collector-backup-";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long? _lastAttempt;
    private TimeSpan _retryAfter = TimeSpan.FromHours(1);

    internal string? LastError { get; private set; }

    public bool TryCreate(SqliteConnection source, bool force = false)
    {
        if (!force && _lastAttempt is { } last && _clock.GetElapsedTime(last) < _retryAfter)
            return false;
        _lastAttempt = _clock.GetTimestamp();
        string? temporaryPath = null;
        try
        {
            string root = Path.GetFullPath(directory);
            string date = _clock.GetLocalNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string target = Path.Combine(root, $"{Prefix}{date}.db");
            if (string.Equals(Path.GetFullPath(source.DataSource), target, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Backup destination must differ from the recording database.");
            Directory.CreateDirectory(root);
            temporaryPath = Path.Combine(root, $".backup-{Guid.NewGuid():N}.tmp");
            using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = temporaryPath, Pooling = false
            }.ToString()))
            {
                destination.Open();
                source.BackupDatabase(destination);
                using var check = destination.CreateCommand();
                check.CommandText = "PRAGMA integrity_check;";
                using var result = check.ExecuteReader();
                if (!result.Read() || result.GetString(0) != "ok" || result.Read())
                    throw new IOException("Backup integrity check failed; previous backups were preserved.");
            }
            // Only replace today's completed snapshot after the new copy passes validation.
            File.Move(temporaryPath, target, overwrite: true);
            temporaryPath = null;
            Prune(root);
            _retryAfter = TimeSpan.FromHours(1);
            LastError = null;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or SqliteException or ArgumentException or NotSupportedException)
        {
            _retryAfter = TimeSpan.FromMinutes(5);
            LastError = error.Message;
            Console.Error.WriteLine($"Database backup failed; recording continues: {error.Message}");
            return false;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static void Prune(string root)
    {
        // Only manage our exact daily filenames; leave manual recovery copies alone.
        var snapshots = Directory.EnumerateFiles(root, $"{Prefix}*.db")
            .Where(path => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path)[Prefix.Length..],
                "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
            .Skip(14);
        foreach (string path in snapshots) File.Delete(path);
    }
}
