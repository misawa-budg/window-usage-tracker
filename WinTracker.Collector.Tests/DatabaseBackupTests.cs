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
        var backup = new SqliteDatabaseBackup(Path.Combine(_root, "backups"), new Clock());
        Assert.True(backup.TryCreate(source));
        Assert.Equal(1L, Count(Snapshot(), "records"));
        Execute(source, "INSERT INTO records VALUES(2);");
        Assert.Equal(1L, Count(Snapshot(), "records"));
        Assert.True(backup.TryCreate(source, force: true));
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
    public void NormalShutdownBacksUpBufferedRecords()
    {
        string directory = Path.Combine(_root, "backups");
        using (var writer = new SqliteEventWriter(Path.Combine(_root, "live.db"), backupDirectory: directory))
        {
            Assert.Equal(0L, Count(Assert.Single(Directory.GetFiles(directory, "*.db")), "app_events"));
            writer.Write(Event());
        }
        Assert.Equal(1L, Count(Assert.Single(Directory.GetFiles(directory, "*.db")), "app_events"));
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
