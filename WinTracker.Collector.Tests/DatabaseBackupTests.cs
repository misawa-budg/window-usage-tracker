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
        var backup = new SqliteDatabaseBackup(Live, Path.Combine(_root, "backups"), clock);
        Assert.True(backup.TryCreate());
        Assert.Equal(1L, Count(Snapshot(), "records"));
        Execute(source, "INSERT INTO records VALUES(2);");
        Assert.Equal(1L, Count(Snapshot(), "records"));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True(backup.TryCreate());
        Assert.Equal(2L, Count(Snapshot(), "records"));
    }

    [Fact]
    public void CorruptCopyCannotReplaceLastGoodBackup()
    {
        using (var source = Open("live.db"))
        {
            Execute(source, "CREATE TABLE records(id INTEGER PRIMARY KEY); INSERT INTO records VALUES(1);");
            Assert.True(new SqliteDatabaseBackup(Live, Path.Combine(_root, "backups"), new Clock()).TryCreate());
        }
        byte[] before = File.ReadAllBytes(Snapshot());
        string sourcePath = Path.Combine(_root, "live.db");
        byte[] broken = File.ReadAllBytes(sourcePath);
        int pageSize = (broken[16] << 8) | broken[17];
        broken[pageSize] = 0; // Damage the table page, leaving the schema readable.
        File.WriteAllBytes(sourcePath, broken);
        using var corrupt = Open("live.db");
        var backup = new SqliteDatabaseBackup(Live, Path.Combine(_root, "backups"), new Clock());
        Assert.False(backup.TryCreate());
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
    public async Task StalledBackupDiskDelaysNeitherRecordingNorShutdown()
    {
        using (var source = Open("live.db")) FillLarge(source);
        string directory = Path.Combine(_root, "backups");
        using var stalled = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var backup = new SqliteDatabaseBackup(Live, directory, new Clock())
        {
            StepCompleted = () => { stalled.Set(); resume.Wait(); }
        };
        backup.StartIfDue();
        Assert.True(stalled.Wait(TimeSpan.FromSeconds(10)));

        var watch = Stopwatch.StartNew();
        using (var writer = new SqliteEventWriter(Live))
        {
            writer.Write(Event());
            writer.Flush();
            Assert.Equal(1L, Count(Live, "app_events"));
            writer.Write(Event() with { ExeName = "last.exe" });
        }
        backup.Dispose();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Recording or shutdown waited {watch.Elapsed}.");
        Assert.False(backup.Running.IsCompleted);
        Assert.Equal(2L, Count(Live, "app_events"));

        resume.Set();
        await backup.Running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public void CopyIsAConsistentSnapshotWhileRecordingContinues()
    {
        using var source = Open("live.db");
        FillLarge(source);
        int steps = 0;
        using var backup = new SqliteDatabaseBackup(Live, Path.Combine(_root, "backups"), new Clock())
        {
            StepCompleted = () =>
            {
                // Changes a page that is already copied and adds one that is not.
                Execute(source, "BEGIN; INSERT INTO records(data) VALUES('new'); UPDATE records SET data='changed' WHERE id=1; COMMIT;");
                steps++;
            }
        };
        Assert.True(backup.TryCreate(), backup.LastError);
        Assert.InRange(steps, 10, 1000); // Restarting after every write would never finish.
        Assert.Equal(50000L + steps, Count(Live, "records"));
        Assert.Equal(50000L, Count(Snapshot(), "records"));
        using var copy = Open(Path.Combine("backups", "collector-backup-2026-10-20.db"));
        Assert.Equal("ok", Scalar(copy, "PRAGMA integrity_check;"));
        Assert.Equal("delete", Scalar(copy, "PRAGMA journal_mode;"));
        Assert.NotEqual("changed", Scalar(copy, "SELECT data FROM records WHERE id=1;"));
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
        File.WriteAllText(Path.Combine(directory, ".backup-killed.tmp-journal"), "leftover");
        var backup = new SqliteDatabaseBackup(Live, directory, new Clock());
        backup.StartIfDue();
        Assert.True(SpinWait.SpinUntil(() => Directory.GetFiles(directory, ".backup-*")
            .Any(path => !path.Contains("killed")), TimeSpan.FromSeconds(10)));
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
        Assert.False(File.Exists(database + "-wal")); // Nothing is left outside the file after a normal stop.
        using (var saved = Open("live.db")) Assert.Equal("wal", Scalar(saved, "PRAGMA journal_mode;"));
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
        var backup = new SqliteDatabaseBackup(Live, directory, clock);
        Assert.True(backup.TryCreate());
        File.WriteAllText(Path.Combine(directory, "collector-recovered.db"), "manual");
        File.WriteAllText(Path.Combine(directory, "collector-backup-manual.db"), "manual");
        Execute(source, "INSERT INTO records VALUES(2);");
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.False(backup.TryCreate());
        Assert.Equal(1L, Count(Snapshot(), "records"));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(backup.TryCreate());
        Assert.Equal(2L, Count(Snapshot(), "records"));
        for (int day = 0; day < 15; day++)
        {
            clock.Advance(TimeSpan.FromDays(1));
            Assert.True(backup.TryCreate());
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

    private string Live => Path.Combine(_root, "live.db");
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
