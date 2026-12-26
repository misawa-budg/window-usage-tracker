using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Xunit;

namespace WinTracker.Collector.Tests;

public sealed class DatabaseBackupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"wintracker-backup-{Guid.NewGuid():N}");
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-20T00:00:00Z");

    public DatabaseBackupTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void BackupIncludesCommittedWalRecordsWhileSourceIsOpen()
    {
        using var source = Open("live.db");
        Execute(source, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE records(id INTEGER PRIMARY KEY); INSERT INTO records VALUES(1);");
        Assert.True(File.Exists(Path.Combine(_root, "live.db-wal")));
        var clock = new Clock();
        var backup = new SqliteDatabaseBackup(Path.Combine(_root, "backups"), clock);
        Assert.True(backup.TryCreate(source));
        Assert.Equal(1L, Count(Snapshot(), "records"));
        Execute(source, "INSERT INTO records VALUES(2);");
        Assert.Equal(1L, Count(Snapshot(), "records"));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True(backup.TryCreate(source));
        Assert.Equal(2L, Count(Snapshot(), "records"));
    }

    [Fact]
    public void CorruptCopyCannotReplaceLastGoodBackup()
    {
        using (var source = Open("live.db"))
        {
            Execute(source, "CREATE TABLE records(id INTEGER PRIMARY KEY); INSERT INTO records VALUES(1);");
            Assert.True(new SqliteDatabaseBackup(Path.Combine(_root, "backups"), new Clock()).TryCreate(source));
        }
        byte[] before = File.ReadAllBytes(Snapshot());
        string sourcePath = Path.Combine(_root, "live.db");
        byte[] broken = File.ReadAllBytes(sourcePath);
        int pageSize = (broken[16] << 8) | broken[17];
        broken[pageSize] = 0; // Damage the table page, leaving the schema readable.
        File.WriteAllBytes(sourcePath, broken);
        using var corrupt = Open("live.db");
        var backup = new SqliteDatabaseBackup(Path.Combine(_root, "backups"), new Clock());
        Assert.False(backup.TryCreate(corrupt));
        Assert.NotNull(backup.LastError);
        Assert.Equal(before, File.ReadAllBytes(Snapshot()));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "backups"), ".backup-*"));
    }

    [Fact]
    public void BackupFailureDoesNotInterruptRecordingOrFinalFlush()
    {
        string blocked = Path.Combine(_root, "not-a-directory");
        File.WriteAllText(blocked, "keep");
        string database = Path.Combine(_root, "live.db");
        using (var writer = new SqliteEventWriter(database, backupDirectory: blocked))
            writer.Write(Event());
        Assert.Equal(1L, Count(database, "app_events"));
        Assert.Equal("keep", File.ReadAllText(blocked));
    }

    [Fact]
    public void RecordingContinuesWhileTheCopyIsRunning()
    {
        using var source = Open("live.db");
        FillLarge(source);
        using var backup = new SqliteDatabaseBackup(Path.Combine(_root, "backups"), new Clock());
        backup.StartIfDue(source);
        int written = 0;
        var slowest = TimeSpan.Zero;
        while (!backup.Running.IsCompleted)
        {
            var watch = Stopwatch.StartNew();
            // Also change a page that was copied early, not only the end of the file.
            Execute(source, "BEGIN; INSERT INTO records(data) VALUES('new'); UPDATE records SET data='changed' WHERE id=1; COMMIT;");
            if (watch.Elapsed > slowest) slowest = watch.Elapsed;
            written++;
            Thread.Sleep(5);
        }
        Assert.Null(backup.LastError);
        Assert.True(written > 10, $"Only {written} writes completed during the copy.");
        Assert.True(slowest < TimeSpan.FromSeconds(2), $"A write waited {slowest}.");
        using var copy = Open(Path.Combine("backups", "collector-backup-2026-10-20.db"));
        Assert.Equal("ok", Scalar(copy, "PRAGMA integrity_check;"));
        Assert.Equal("changed", Scalar(copy, "SELECT data FROM records WHERE id=1;"));
        Assert.InRange((long)Scalar(copy, "SELECT COUNT(*) FROM records WHERE data='new';"), 1, written);
    }

    [Fact]
    public void ShutdownAbandonsTheCopyAndKeepsThePreviousBackup()
    {
        using var source = Open("live.db");
        FillLarge(source);
        string directory = Path.Combine(_root, "backups");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Snapshot(), "previous");
        File.WriteAllText(Path.Combine(directory, ".backup-killed.tmp"), "leftover");
        var backup = new SqliteDatabaseBackup(directory, new Clock());
        backup.StartIfDue(source);
        Assert.True(SpinWait.SpinUntil(() => Directory.GetFiles(directory, ".backup-*")
            .Any(path => !path.EndsWith("killed.tmp")), TimeSpan.FromSeconds(10)));
        var watch = Stopwatch.StartNew();
        backup.Dispose();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"Shutdown waited {watch.Elapsed}.");
        Assert.Equal("previous", File.ReadAllText(Assert.Single(Directory.GetFiles(directory))));
        Execute(source, "INSERT INTO records(data) VALUES('still usable');");
    }

    [Fact]
    public void WriterBacksUpInTheBackgroundAndSavesEverythingOnShutdown()
    {
        string database = Path.Combine(_root, "live.db");
        string directory = Path.Combine(_root, "backups");
        using (var writer = new SqliteEventWriter(database, backupDirectory: directory))
        {
            writer.Write(Event());
            Assert.True(SpinWait.SpinUntil(() => Directory.Exists(directory) &&
                Directory.GetFiles(directory, "*.db").Length == 1, TimeSpan.FromSeconds(10)));
        }
        Assert.Equal(1L, Count(database, "app_events"));
        Assert.Equal(0L, Count(Assert.Single(Directory.GetFiles(directory)), "app_events"));
    }

    [Fact]
    public void HourlyBackupsRetainFourteenDatesAndPreserveManualFiles()
    {
        using var source = Open("live.db");
        Execute(source, "CREATE TABLE records(id INTEGER PRIMARY KEY); INSERT INTO records VALUES(1);");
        var clock = new Clock();
        string directory = Path.Combine(_root, "backups");
        var backup = new SqliteDatabaseBackup(directory, clock);
        Assert.True(backup.TryCreate(source));
        File.WriteAllText(Path.Combine(directory, "collector-recovered.db"), "manual");
        File.WriteAllText(Path.Combine(directory, "collector-backup-manual.db"), "manual");
        Execute(source, "INSERT INTO records VALUES(2);");
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.False(backup.TryCreate(source));
        Assert.Equal(1L, Count(Snapshot(), "records"));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(backup.TryCreate(source));
        Assert.Equal(2L, Count(Snapshot(), "records"));
        for (int day = 0; day < 15; day++)
        {
            clock.Advance(TimeSpan.FromDays(1));
            Assert.True(backup.TryCreate(source));
        }
        Assert.Equal(16, Directory.GetFiles(directory, "*.db").Length); // 14 daily + two manual files.
        Assert.False(File.Exists(Snapshot()));
        Assert.Equal("manual", File.ReadAllText(Path.Combine(directory, "collector-recovered.db")));
        Assert.Equal("manual", File.ReadAllText(Path.Combine(directory, "collector-backup-manual.db")));
    }

    [Fact]
    public void BackupSettingIsOptInAndSurvivesNormalization()
    {
        string path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, "{}");
        Assert.Null(CollectorSettingsLoader.Load(path).SqliteBackupDirectory);
        File.WriteAllText(path, "{\"sqliteBackupDirectory\":\"  data/backups  \"}");
        Assert.Equal("data/backups", CollectorSettingsLoader.Load(path).SqliteBackupDirectory);
    }

    private string Snapshot() => Path.Combine(_root, "backups", "collector-backup-2026-10-20.db");
    private static AppEvent Event() => new(Start, Start.AddSeconds(10), "test.exe", 1, "0x1", "", "Active", "test");

    private SqliteConnection Open(string name)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(_root, name), Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void FillLarge(SqliteConnection connection) => Execute(connection,
        """
        CREATE TABLE records(id INTEGER PRIMARY KEY, data);
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 50000)
        INSERT INTO records(data) SELECT randomblob(1000) FROM n;
        """);

    private static object Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()!;
    }

    private static long Count(string path, string table)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return (long)command.ExecuteScalar()!;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class Clock : TimeProvider
    {
        private TimeSpan _elapsed;
        public override DateTimeOffset GetUtcNow() => Start + _elapsed;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed.Ticks;
        public void Advance(TimeSpan duration) => _elapsed += duration;
    }
}
