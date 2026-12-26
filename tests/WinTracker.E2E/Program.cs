using System.Diagnostics;
using WinTracker.E2E;

if (args is ["--window", string title])
{
    // The same executable, copied under another name, doubles as the window being recorded.
    TestWindow.Show(title);
    return 0;
}
if (args.Length < 2)
{
    Console.Error.WriteLine("Run scripts/Test-WindowsE2E.ps1 instead of starting this program directly.");
    return 2;
}

Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
string build = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[1]);
string? baseViewer = args.Length > 2 ? Path.GetFullPath(args[2]) : null;
Directory.CreateDirectory(output);

// Stopping or overlapping a Collector that records real usage is never acceptable.
if (Mutex.TryOpenExisting(@"Local\WinTrackerCollector", out Mutex? running))
{
    running.Dispose();
    Console.Error.WriteLine("Collectorが起動中です。Stop-Collector.cmd等で正常停止してから、もう一度実行してください。");
    return 2;
}

// Japanese characters and a space on purpose: the startup task used to break on such paths.
string temporary = Path.Combine(Path.GetTempPath(), "WinTracker-E2E-" + Guid.NewGuid().ToString("N")[..8]);
var bundle = new TestBundle(Path.Combine(temporary, "利用者 テスト"), build, output);
Console.CancelKeyPress += (_, _) =>
{
    // Ctrl+C skips finally blocks. A leftover test Collector would keep the real one from starting.
    bundle.EnsureStopped();
    bundle.Run("schtasks.exe", "/Delete", "/TN", CollectorScenarios.TaskName, "/F");
};
var results = new List<(string Name, string Result, bool Failed)>();
var clock = Stopwatch.StartNew();

await Scenario("記録・DBロック・停止・再起動", () => Task.Run(() => CollectorScenarios.Recording(bundle)));
await Scenario("ブラウザ連携（中継ホスト→Collector→DB）", () => CollectorScenarios.BrowserBridge(bundle));
await Scenario("自動起動（日本語を含むパス）", () => Task.Run(() => CollectorScenarios.StartupTask(bundle)));
await Scenario("Viewerで記録したデータを表示", () => Task.Run(() => ViewerScenarios.RecordedData(bundle, output)));
await Scenario("Viewerの全表示モードと画面比較", () => Task.Run(() => ViewerScenarios.Screens(bundle, baseViewer, output)));

Console.WriteLine($"\n===== 結果（{clock.Elapsed.TotalSeconds:F0}秒） =====");
foreach (var (name, result, failed) in results) Console.WriteLine($"[{(failed ? "NG" : "OK")}] {name}: {result}");
Console.WriteLine($"画像とログ: {output}");
bool anyFailed = results.Any(x => x.Failed);
if (anyFailed) Console.WriteLine($"調査用に一時フォルダを残しています: {temporary}");
else
    try { Directory.Delete(temporary, recursive: true); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.WriteLine($"一時フォルダを削除できませんでした: {temporary}"); }
Console.WriteLine("普段の記録を再開するには、いつものCollectorを起動し直してください。");
return anyFailed ? 1 : 0;

async Task Scenario(string name, Func<Task<string>> action)
{
    Console.WriteLine($"--- {name}");
    try { results.Add((name, await action(), false)); }
    catch (Exception error)
    {
        // Keep going: one failure must not hide the others.
        File.AppendAllText(Path.Combine(output, "errors.log"), $"{name}{Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}");
        results.Add((name, error.Message, true));
    }
    finally { bundle.EnsureStopped(); }
    Console.WriteLine(results[^1].Result);
}
