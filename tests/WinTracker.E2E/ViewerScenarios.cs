using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Exceptions;
using FlaUI.UIA3;

namespace WinTracker.E2E;

internal static class ViewerScenarios
{
    private static readonly (string Name, string Label)[] Ranges = [("today", "今日"), ("week", "直近7日")];
    private static readonly (string Name, string Label)[] Modes =
        [("services", "サービス別（最前面）"), ("running", "状態をまとめる"), ("states", "状態別に見る")];

    private static readonly string[] TimeAxis = ["00:00", "06:00", "12:00", "18:00", "24:00"];

    public static string RecordedData(TestBundle bundle, string output)
    {
        using Process collector = bundle.StartCollector();
        using (var app = new TestWindow("WinTrackerE2E-Viewed"))
        {
            app.Focus();
            Thread.Sleep(TestBundle.CheckpointSeconds * 2000 + 1000);
        }
        using var viewer = new ViewerWindow(bundle, bundle.Viewer);
        Check.That(viewer.Text("CollectorStatusTextBlock") == "Collector 起動中", "Collectorの起動が画面に反映されていません");
        Check.Eventually(() => viewer.AllText().Contains("WinTrackerE2E-Viewed"), 10, "記録したアプリの画面表示");
        using (Bitmap image = viewer.Capture()) image.Save(Path.Combine(output, "recorded.png"), ImageFormat.Png);
        Check.That(bundle.RunCollector("--stop").ExitCode == 0, "Collectorを正常停止できませんでした");
        Check.Eventually(() => viewer.Text("CollectorStatusTextBlock") == "Collector 未検出", 10, "Collectorの停止が画面に反映されること");
        return "記録したアプリとCollectorの状態を表示";
    }

    public static string Screens(TestBundle bundle, string? baseViewer, string output)
    {
        string seeded = bundle.RunCollector("seed", "1week", "services", "--demo", "--replace").Output;
        Check.That(seeded.Contains("seed completed"), $"デモデータを作成できませんでした: {seeded}");
        Dictionary<string, Bitmap> current = CaptureAll(bundle, bundle.Viewer, "current", output);
        Check.That(current.Values.Select(Pixels).Select(Convert.ToHexString).Distinct().Count() == current.Count,
            "期間や表示方法を切り替えても画面が変わらない組み合わせがあります");
        if (baseViewer is null) return $"{current.Count}画面を撮影（比較なし）";

        Dictionary<string, Bitmap> baseline = CaptureAll(bundle, baseViewer, "base", output);
        var changed = new List<string>();
        foreach ((string name, Bitmap image) in current)
            if (SaveDifference(baseline[name], image, Path.Combine(output, $"diff-{name}.png")) is > 0 and int count)
                changed.Add($"{name}={count}px");
        // An intended UI change is legitimate, so a difference asks for a look instead of failing.
        return changed.Count == 0 ? $"{current.Count}画面が比較元と一致（描画ごとのわずかな色の揺れは除く）"
            : $"要確認: 比較元と差があります（{string.Join(", ", changed)}）。diff-*.png の赤い部分を見てください";
    }

    private static Dictionary<string, Bitmap> CaptureAll(TestBundle bundle, string exe, string prefix, string output)
    {
        var images = new Dictionary<string, Bitmap>();
        using var viewer = new ViewerWindow(bundle, exe, "--demo");
        foreach (var range in Ranges)
        {
            viewer.Choose("RangeComboBox", range.Label);
            foreach (var mode in Modes)
            {
                viewer.Choose("AppDisplayModeComboBox", mode.Label);
                Check.That(viewer.Text("StatusTextBlock").StartsWith("DEMO"), $"読み込みに失敗: {viewer.Text("StatusTextBlock")}");
                int totals = viewer.AllText().Count(x => Regex.IsMatch(x, @"^\d{2}:\d{2}$") && !TimeAxis.Contains(x));
                Check.That(totals >= 2, $"{range.Label}・{mode.Label} に行が表示されていません");
                string name = $"{range.Name}-{mode.Name}";
                images[name] = viewer.Capture();
                images[name].Save(Path.Combine(output, $"{prefix}-{name}.png"), ImageFormat.Png);
            }
        }
        return images;
    }

    internal static byte[] Pixels(Bitmap image)
    {
        BitmapData data = image.LockBits(new(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[data.Stride * image.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { image.UnlockBits(data); }
    }

    internal static int SaveDifference(Bitmap before, Bitmap after, string path)
    {
        Check.That(before.Size == after.Size, $"画面サイズが異なります: {before.Size} / {after.Size}");
        byte[] left = Pixels(before), right = Pixels(after);
        int count = 0;
        for (int i = 0; i < right.Length; i += 4)
        {
            // The same Viewer already varies by up to 5 of 255 between runs, at bar edges and rounded corners.
            bool same = Enumerable.Range(i, 3).All(x => Math.Abs(left[x] - right[x]) <= 8);
            if (!same) count++;
            (right[i], right[i + 1], right[i + 2], right[i + 3]) = same
                ? ((byte)(right[i] / 3), (byte)(right[i + 1] / 3), (byte)(right[i + 2] / 3), (byte)255) : ((byte)0, (byte)0, (byte)255, (byte)255);
        }
        if (count == 0) return 0;
        using var difference = new Bitmap(after.Width, after.Height, PixelFormat.Format32bppArgb);
        BitmapData data = difference.LockBits(new(0, 0, after.Width, after.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(right, 0, data.Scan0, right.Length);
        difference.UnlockBits(data);
        difference.Save(path, ImageFormat.Png);
        return count;
    }
}

internal sealed class ViewerWindow : IDisposable
{
    private readonly UIA3Automation _automation = new();
    private readonly Process _process;
    private readonly AutomationElement _window;
    private readonly IntPtr _handle;

    public ViewerWindow(TestBundle bundle, string exe, params string[] arguments)
    {
        _process = bundle.Launch(exe, redirect: false, arguments);
        try
        {
            Check.Eventually(() =>
            {
                Check.That(!_process.HasExited, "Viewerが起動直後に終了しました");
                _process.Refresh();
                return _process.MainWindowHandle != IntPtr.Zero;
            }, 40, "Viewerのウィンドウ表示");
            _handle = _process.MainWindowHandle;
            _window = _automation.FromHandle(_handle);
            // Scale with the display so that the app section stays inside the captured area.
            using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero))
                NativeWindow.Place(_handle, (int)(1300 * screen.DpiX / 96),
                    Math.Min((int)(900 * screen.DpiY / 96), Screen.PrimaryScreen!.Bounds.Height));
            NativeWindow.Focus(_handle, "Viewer");
            WaitUntilLoaded();
        }
        catch { Dispose(); throw; }
    }

    public string Text(string automationId) => Find(automationId).Name;

    public List<string> AllText() =>
        _window.FindAllDescendants(x => x.ByControlType(ControlType.Text)).Select(x => x.Name).ToList();

    public void Choose(string automationId, string label)
    {
        var combo = Find(automationId).Patterns.ExpandCollapse.Pattern;
        combo.Expand();
        AutomationElement item = Check.Eventually(() => _window.FindFirstDescendant(x => x.ByControlType(ControlType.ListItem).And(x.ByName(label))),
            10, $"選択肢「{label}」");
        try { item.Patterns.SelectionItem.Pattern.Select(); }
        catch (ElementNotEnabledException) { } // Selected, but the reload disabled the combo box before WinUI collapsed it.
        if (combo.ExpandCollapseState.Value != ExpandCollapseState.Collapsed) combo.Collapse();
        WaitUntilLoaded();
    }

    // Waits for animations to settle, and hides the update time, the only text that differs between runs.
    public Bitmap Capture()
    {
        Cursor.Position = new(Screen.PrimaryScreen!.Bounds.Right - 1, Screen.PrimaryScreen.Bounds.Bottom - 1);
        Bitmap image = NativeWindow.CaptureClient(_handle);
        for (int attempt = 0; attempt < 10; attempt++)
        {
            Thread.Sleep(400);
            Bitmap next = NativeWindow.CaptureClient(_handle);
            bool settled = image.Size == next.Size && ViewerScenarios.Pixels(image).AsSpan().SequenceEqual(ViewerScenarios.Pixels(next));
            image.Dispose();
            image = next;
            if (settled) break;
        }
        Check.That(ViewerScenarios.Pixels(image).Distinct().Count() > 8, "撮影した画面が空白です");
        Rectangle status = Find("StatusTextBlock").BoundingRectangle;
        Point origin = NativeWindow.ClientOrigin(_handle);
        status.Offset(-origin.X, -origin.Y);
        status.Inflate(40, 2);
        using Graphics graphics = Graphics.FromImage(image);
        graphics.FillRectangle(Brushes.Black, status);
        return image;
    }

    public void Dispose()
    {
        if (!_process.HasExited) { _process.Kill(); _process.WaitForExit(5000); }
        _process.Dispose();
        _automation.Dispose();
    }

    private AutomationElement Find(string automationId) =>
        Check.Eventually(() =>
        {
            try { return _window.FindFirstDescendant(x => x.ByAutomationId(automationId)); }
            catch (Exception error) when (error is TimeoutException or ElementNotAvailableException) { return null; } // busy while starting
        }, 10, $"画面の要素 {automationId}");

    private void WaitUntilLoaded()
    {
        Thread.Sleep(300);
        Check.Eventually(() => Text("StatusTextBlock") is var text && !text.Contains("読み込み中") && text.Length > 0, 30, "Viewerの読み込み完了");
    }
}
