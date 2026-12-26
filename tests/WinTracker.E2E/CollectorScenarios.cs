using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WinTracker.Shared.Browser;

namespace WinTracker.E2E;

internal static class CollectorScenarios
{
    private const string App = "WinTrackerE2E-Editor";
    public const string TaskName = "WinTracker.E2E";
    private static readonly TimeSpan TwoCheckpoints = TimeSpan.FromSeconds(TestBundle.CheckpointSeconds * 2 + 1);

    public static string Recording(TestBundle bundle)
    {
        using Process collector = bundle.StartCollector();
        using var editor = new TestWindow(App);
        editor.Focus();
        Thread.Sleep(TwoCheckpoints * 2);
        List<Row> active = bundle.Rows(editor.ExeName, "Active");
        Check.That(active.Sum(x => x.Seconds) >= TwoCheckpoints.TotalSeconds, "最前面の時間が記録されていません");
        Check.That(active[^1].Seconds > TestBundle.CheckpointSeconds * 2, "状態が変わらないのに、保存のたびに行が分かれています");

        using (SqliteConnection blocker = bundle.Open())
        using (SqliteCommand command = blocker.CreateCommand())
        {
            command.CommandText = "BEGIN EXCLUSIVE;";
            command.ExecuteNonQuery();
            Thread.Sleep(TwoCheckpoints);
            Check.That(!collector.HasExited, "DBのロック中にCollectorが終了しました");
            command.CommandText = "ROLLBACK;";
            command.ExecuteNonQuery();
        }
        Thread.Sleep(TwoCheckpoints);
        // A failed save may start one new row, but the time itself must stay continuous.
        List<Row> after = bundle.Rows(editor.ExeName, "Active").Where(x => x.Start >= active[^1].Start).ToList();
        double recorded = after.Sum(x => x.Seconds), elapsed = (after[^1].End - after[0].Start).TotalSeconds;
        Check.That(Math.Abs(recorded - elapsed) < 0.1 && recorded > active[^1].Seconds + TwoCheckpoints.TotalSeconds,
            "DBのロック中の時間が欠けています");

        using var other = new TestWindow("WinTrackerE2E-Other");
        other.Focus();
        editor.Minimize();
        Thread.Sleep(TwoCheckpoints);
        Check.That(bundle.Rows(editor.ExeName, "Minimized").Count > 0, "最小化が記録されていません");
        Check.That(bundle.Rows(other.ExeName, "Active").Count > 0, "切り替え先のアプリが記録されていません");

        Check.That(bundle.RunCollector().Output.Contains("already running"), "Collectorの二重起動が拒否されませんでした");
        Check.That(bundle.RunCollector("--stop").ExitCode == 0, "Collectorを正常停止できませんでした");
        Check.That(collector.WaitForExit(10_000) && collector.ExitCode == 0, "Collectorの終了コードが0ではありません");
        int rows = bundle.Rows(other.ExeName, "Active").Count;
        using Process restarted = bundle.StartCollector();
        Thread.Sleep(TwoCheckpoints);
        Check.That(bundle.Rows(other.ExeName, "Active").Count > rows, "再起動後に記録が再開していません");
        return $"最前面{recorded:F0}秒を{after.Count}行で記録（途中でDBをロック）";
    }

    // The browser itself is not started: a window named msedge.exe stands in for it, and this test
    // plays the extension's side of native messaging. Browser profiles and registrations stay untouched.
    public static async Task<string> BrowserBridge(TestBundle bundle)
    {
        using Process collector = bundle.StartCollector();
        using var edge = new TestWindow("msedge");
        edge.Focus();
        var start = new ProcessStartInfo(bundle.BrowserHost, [$"chrome-extension://{new string('a', 32)}/"])
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        using Process host = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try
        {
            Stream input = host.StandardInput.BaseStream, output = host.StandardOutput.BaseStream;
            await BrowserWire.WriteAsync(input, new("hello", Browser: "edge"), timeout.Token);
            while (!bundle.Rows("msedge.exe", "Active").Any(x => x.Service == "youtube"))
            {
                BrowserMessage message = await BrowserWire.ReadAsync(output, timeout.Token).WaitAsync(timeout.Token)
                    ?? throw new CheckFailedException("ブラウザ中継が切断されました");
                if (message.Kind != "probe") continue;
                Check.That(message.StoreBrowserHostnames == false, "ホスト名保存の設定が正しく伝わっていません");
                await BrowserWire.WriteAsync(input, new("sample", RequestId: message.RequestId, Focused: true, ServiceId: "youtube"), timeout.Token);
                await Task.Delay(TwoCheckpoints, timeout.Token);
            }
        }
        catch (OperationCanceledException) { throw new CheckFailedException("40秒以内にサービスが記録されませんでした"); }
        finally { if (!host.HasExited) host.Kill(); }
        return "youtubeとして記録";
    }

    public static string StartupTask(TestBundle bundle)
    {
        if (Enum.GetValues<EnvironmentVariableTarget>().Any(x => Environment.GetEnvironmentVariable("WINTRACKER_HOME", x) is { Length: > 0 }))
            return "対象外（WINTRACKER_HOMEが設定されており、実データに書き込むおそれがあるため実行しません）";
        string script = Path.Combine(bundle.Root, "scripts", "Register-CollectorStartupTask.ps1");
        PowerShell(bundle, script, "-CollectorExePath", bundle.Collector, "-TaskName", TaskName);
        try
        {
            var started = bundle.Run("schtasks.exe", "/Run", "/TN", TaskName);
            Check.That(started.ExitCode == 0, started.Output);
            Check.Eventually(TestBundle.CollectorRunning, 20, "登録したタスクからのCollector起動");
            Thread.Sleep(2000);
            Check.That(bundle.RunCollector("--stop").ExitCode == 0, "タスクから起動したCollectorを停止できませんでした");
        }
        finally { PowerShell(bundle, Path.Combine(bundle.Root, "scripts", "Unregister-CollectorStartupTask.ps1"), "-TaskName", TaskName); }
        return "タスクの登録・起動・停止・解除";
    }

    private static void PowerShell(TestBundle bundle, string script, params string[] arguments)
    {
        var (exitCode, output) = bundle.Run("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, .. arguments]);
        Check.That(exitCode == 0, output.Trim());
    }
}
