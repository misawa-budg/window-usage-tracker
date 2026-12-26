using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

// Runs on a background thread with its own connection. In WAL mode a reader does not block the
// writer, so a slow or stalled backup disk cannot delay recording. A failed backup must never stop it.
internal sealed class SqliteDatabaseBackup(string databasePath, string directory, TimeProvider? clock = null) : IDisposable
{
    private const string Prefix = "collector-backup-";
    private const int PagesPerStep = 256; // 1 MB with the default page size.
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(1);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly CancellationTokenSource _stop = new();
    private long? _lastAttempt;
    private TimeSpan _retryAfter = TimeSpan.FromHours(1);

    internal string? LastError { get; private set; }
    internal Task Running { get; private set; } = Task.CompletedTask;
    internal Action? StepCompleted { get; init; } // For tests: simulates a stalled disk.

    public void StartIfDue()
    {
        if (Running.IsCompleted && IsDue())
            Running = Task.Run(TryCreate);
    }

    // Abandons an unfinished copy; the previous backup stays and the next start makes a new one.
    public void Dispose()
    {
        _stop.Cancel();
        // Do not wait for a stalled disk. The next backup removes what is left behind.
        Task.WhenAny(Running).Wait(ShutdownTimeout);
    }

    private bool IsDue() => _lastAttempt is not { } last || _clock.GetElapsedTime(last) >= _retryAfter;

    public bool TryCreate()
    {
        if (!IsDue()) return false;
        _lastAttempt = _clock.GetTimestamp();
        string? temporaryPath = null;
        try
        {
            string root = Path.GetFullPath(directory);
            string date = _clock.GetLocalNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string target = Path.Combine(root, $"{Prefix}{date}.db");
            if (string.Equals(Path.GetFullPath(databasePath), target, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Backup destination must differ from the recording database.");
            Directory.CreateDirectory(root);
            // Left behind when the process ended during a copy.
            foreach (string leftover in Directory.EnumerateFiles(root, ".backup-*.tmp*")) File.Delete(leftover);
            temporaryPath = Path.Combine(root, $".backup-{Guid.NewGuid():N}.tmp");
            using (var destination = Open(temporaryPath, SqliteOpenMode.ReadWriteCreate))
            {
                using (var source = Open(Path.GetFullPath(databasePath), SqliteOpenMode.ReadWrite))
                    Copy(source, destination);
                using var interrupt = _stop.Token.Register(() => raw.sqlite3_interrupt(destination.Handle));
                // The copy inherits WAL mode. Make it a single self-contained file again.
                if (Scalar(destination, "PRAGMA journal_mode=DELETE;") != "delete")
                    throw new IOException("The backup copy could not be finalized.");
                using var command = destination.CreateCommand();
                command.CommandText = "PRAGMA integrity_check;";
                using var result = command.ExecuteReader();
                if (!result.Read() || result.GetString(0) != "ok" || result.Read())
                    throw new IOException("Backup integrity check failed; previous backups were preserved.");
            }
            _stop.Token.ThrowIfCancellationRequested();
            // Only replace today's completed snapshot after the new copy passes validation.
            File.Move(temporaryPath, target, overwrite: true);
            temporaryPath = null;
            Prune(root);
            _retryAfter = TimeSpan.FromHours(1);
            LastError = null;
            return true;
        }
        catch (Exception) when (_stop.IsCancellationRequested) { return false; }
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

    private void Copy(SqliteConnection source, SqliteConnection destination)
    {
        // Without WAL, reading the whole database would lock out the recording connection.
        if (Scalar(source, "PRAGMA journal_mode=WAL;") != "wal")
            throw new IOException("Backups need WAL mode, which could not be enabled for the database.");
        // One read transaction gives every step the same snapshot while recording continues.
        using var snapshot = source.BeginTransaction(deferred: true);
        Scalar(source, "SELECT COUNT(*) FROM sqlite_master;", snapshot);
        using sqlite3_backup backup = raw.sqlite3_backup_init(destination.Handle, "main", source.Handle, "main");
        if (backup.IsInvalid) throw new IOException("The backup copy could not be started.");
        while (true)
        {
            _stop.Token.ThrowIfCancellationRequested();
            int result = raw.sqlite3_backup_step(backup, PagesPerStep);
            if (result == raw.SQLITE_DONE) return;
            if (result != raw.SQLITE_OK)
                throw new SqliteException($"Backup copy failed: {raw.sqlite3_errstr(result).utf8_to_string()}", result);
            StepCompleted?.Invoke();
        }
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Cache = SqliteCacheMode.Private, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static string? Scalar(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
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
