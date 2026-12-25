using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace WinTracker.E2E;

internal sealed class CheckFailedException(string message) : Exception(message);

internal static class Check
{
    public static void That(bool condition, string message)
    {
        if (!condition) throw new CheckFailedException(message);
    }

    public static T Eventually<T>(Func<T?> read, int seconds, string what) where T : class
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < seconds; Thread.Sleep(300))
            if (read() is { } value) return value;
        throw new CheckFailedException($"{seconds}秒以内に確認できませんでした: {what}");
    }

    public static void Eventually(Func<bool> condition, int seconds, string what) =>
        Eventually(() => condition() ? "" : null, seconds, what);
}

internal sealed record Row(string State, DateTimeOffset Start, DateTimeOffset End, string? Service)
{
    public double Seconds => (End - Start).TotalSeconds;
}

// An isolated copy in the portable layout. The real database and settings are never opened.
internal sealed class TestBundle
{
    public const int CheckpointSeconds = 3;
    private readonly string _output;
    public string Root { get; }
    public string Collector => Path.Combine(Root, "collector", "WinTracker.Collector.exe");
    public string BrowserHost => Path.Combine(Root, "browser-host", "WinTracker.BrowserHost.exe");
    public string Viewer => Path.Combine(Root, "viewer", "WinTracker.Viewer.exe");
    private string Database => Path.Combine(Root, "data", "collector.db");

    public TestBundle(string root, string build, string output)
    {
        Root = root;
        _output = output;
        foreach (string part in new[] { "collector", "browser-host", "viewer", "scripts" })
            if (Directory.Exists(Path.Combine(build, part)))
                Copy(Path.Combine(build, part), Path.Combine(root, part));
        File.WriteAllText(Path.Combine(root, "Run-Collector.cmd"), "@echo off");
        File.WriteAllText(Path.Combine(root, "collector.settings.json"), JsonSerializer.Serialize(new
        {
            sqliteFilePath = "data/collector.db", checkpointIntervalSeconds = CheckpointSeconds,
            enableBrowserTracking = true, storeBrowserHostnames = false, storeWindowTitles = false
        }));
    }

    public Process StartCollector()
    {
        // Drain the output: a full pipe would block the Collector.
        Process process = Launch(Collector, redirect: true);
        process.OutputDataReceived += (_, e) => Log(e.Data);
        process.ErrorDataReceived += (_, e) => Log(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        Check.Eventually(() => CollectorRunning() && File.Exists(Database), 20, "Collectorの起動");
        return process;
    }

    public (int ExitCode, string Output) RunCollector(params string[] arguments) => Run(Collector, arguments);

    public (int ExitCode, string Output) Run(string file, params string[] arguments)
    {
        using Process process = Launch(file, redirect: true, arguments);
        Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill();
            throw new CheckFailedException($"{Path.GetFileName(file)} が60秒以内に終了しませんでした");
        }
        return (process.ExitCode, output.Result + error.Result);
    }

    public Process Launch(string file, bool redirect, params string[] arguments)
    {
        var start = new ProcessStartInfo(file, arguments)
        {
            WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = redirect, RedirectStandardError = redirect
        };
        start.Environment["WINTRACKER_HOME"] = Root; // overrides a user-wide setting that points at real data
        return Process.Start(start)!;
    }

    public static bool CollectorRunning()
    {
        if (!Mutex.TryOpenExisting(@"Local\WinTrackerCollector", out Mutex? mutex)) return false;
        mutex.Dispose();
        return true;
    }

    public void EnsureStopped()
    {
        if (CollectorRunning()) RunCollector("--stop");
    }

    public List<Row> Rows(string exe, string state)
    {
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT state, state_start_utc, state_end_utc, service_id FROM app_events
            WHERE exe_name = $exe COLLATE NOCASE AND state = $state ORDER BY state_start_utc
            """;
        command.Parameters.AddWithValue("$exe", exe);
        command.Parameters.AddWithValue("$state", state);
        using SqliteDataReader reader = command.ExecuteReader();
        var rows = new List<Row>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), DateTimeOffset.Parse(reader.GetString(1)), DateTimeOffset.Parse(reader.GetString(2)),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private void Log(string? line)
    {
        if (line is null) return;
        lock (this) File.AppendAllText(Path.Combine(_output, "collector.log"), line + Environment.NewLine);
    }

    private static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
    }
}
