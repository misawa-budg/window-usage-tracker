using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

// Copies the live database in small steps on a background thread, so recording never waits
// for the whole copy or its validation. A failed backup must never stop recording.
internal sealed class SqliteDatabaseBackup(string directory, TimeProvider? clock = null) : IDisposable
{
    private const string Prefix = "collector-backup-";
    private const int PagesPerStep = 256; // 1 MB with the default page size.
    private static readonly TimeSpan PauseBetweenSteps = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly CancellationTokenSource _stop = new();
    private long? _lastAttempt;
    private TimeSpan _retryAfter = TimeSpan.FromHours(1);

    internal string? LastError { get; private set; }
    internal Task Running { get; private set; } = Task.CompletedTask;

    // The source must stay open until Dispose returns.
    public void StartIfDue(SqliteConnection source)
    {
        if (Running.IsCompleted && IsDue())
            Running = Task.Run(() => TryCreate(source));
    }

    // Abandons an unfinished copy; the previous backup stays and the next start makes a new one.
    public void Dispose()
    {
        _stop.Cancel();
        Task.WhenAny(Running).Wait(); // Shutdown must complete even if the copy failed unexpectedly.
        _stop.Dispose();
    }

    private bool IsDue() => _lastAttempt is not { } last || _clock.GetElapsedTime(last) >= _retryAfter;

    public bool TryCreate(SqliteConnection source)
    {
        if (!IsDue()) return false;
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
            // Left behind when the process was killed during a copy.
            foreach (string leftover in Directory.EnumerateFiles(root, ".backup-*.tmp")) File.Delete(leftover);
            temporaryPath = Path.Combine(root, $".backup-{Guid.NewGuid():N}.tmp");
            using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = temporaryPath, Pooling = false
            }.ToString()))
            {
                destination.Open();
                using var command = destination.CreateCommand();
                // The last step would otherwise flush the copy to disk while holding the source.
                command.CommandText = "PRAGMA synchronous=OFF;";
                command.ExecuteNonQuery();
                Copy(source, destination);
                using var interrupt = _stop.Token.Register(() => raw.sqlite3_interrupt(destination.Handle));
                command.CommandText = "PRAGMA integrity_check;";
                using var result = command.ExecuteReader();
                if (!result.Read() || result.GetString(0) != "ok" || result.Read())
                    throw new IOException("Backup integrity check failed; previous backups were preserved.");
            }
            using (var file = new FileStream(temporaryPath, FileMode.Open, FileAccess.ReadWrite))
                file.Flush(flushToDisk: true);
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

    // Uses the recording connection itself: SQLite then carries its writes over to the copy.
    // Writes from any other connection would restart the copy from the beginning every time.
    private void Copy(SqliteConnection source, SqliteConnection destination)
    {
        using sqlite3_backup backup = raw.sqlite3_backup_init(destination.Handle, "main", source.Handle, "main");
        if (backup.IsInvalid) throw new IOException("The backup copy could not be started.");
        long lastProgress = TimeProvider.System.GetTimestamp();
        while (true)
        {
            _stop.Token.ThrowIfCancellationRequested();
            int result = raw.sqlite3_backup_step(backup, PagesPerStep);
            if (result == raw.SQLITE_DONE) return;
            if (result == raw.SQLITE_OK) lastProgress = TimeProvider.System.GetTimestamp();
            else if (result is not (raw.SQLITE_BUSY or raw.SQLITE_LOCKED) ||
                TimeProvider.System.GetElapsedTime(lastProgress) > LockTimeout)
                throw new SqliteException($"Backup copy failed: {raw.sqlite3_errstr(result).utf8_to_string()}", result);
            _stop.Token.WaitHandle.WaitOne(PauseBetweenSteps);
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
