using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace WinTracker.E2E;

// A plain window whose process name we choose, so no real application has to be opened.
internal sealed class TestWindow : IDisposable
{
    private readonly Process _process;
    private readonly IntPtr _handle;
    public string ExeName { get; }

    public TestWindow(string name)
    {
        ExeName = name + ".exe";
        string host = Environment.ProcessPath!;
        string copy = Path.Combine(AppContext.BaseDirectory, ExeName);
        File.Copy(host, copy, overwrite: true);
        _process = Process.Start(new ProcessStartInfo(copy, ["--window", name]) { UseShellExecute = false, CreateNoWindow = true })!;
        Check.Eventually(() => { _process.Refresh(); return _process.MainWindowHandle != IntPtr.Zero; }, 20, $"{ExeName} のウィンドウ表示");
        _handle = _process.MainWindowHandle;
    }

    public static void Show(string title)
    {
        var form = new Form { Text = title, StartPosition = FormStartPosition.Manual, Location = new(80, 80), Size = new(420, 220) };
        form.Controls.Add(new Label { Text = "WinTracker E2Eテスト中です。\n終わるまで操作しないでください。", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter });
        Application.Run(form);
    }

    public void Focus() => NativeWindow.Focus(_handle, ExeName);
    public void Minimize() => NativeWindow.ShowWindow(_handle, 6);

    public void Dispose()
    {
        if (!_process.HasExited) { _process.Kill(); _process.WaitForExit(5000); }
        _process.Dispose();
    }
}

internal static class NativeWindow
{
    public static void Focus(IntPtr handle, string name)
    {
        int attempt = 0;
        Check.Eventually(() =>
        {
            if (GetForegroundWindow() == handle) return true;
            // Windows lets a process take the foreground only right after input. A zero-distance mouse move
            // is harmless; a bare Alt is the fallback because it can open the current window's menu.
            if (++attempt <= 5) mouse_event(1, 0, 0, 0, UIntPtr.Zero);
            else
            {
                keybd_event(0x12, 0, 0, UIntPtr.Zero);
                keybd_event(0x12, 0, 2, UIntPtr.Zero);
            }
            if (IsIconic(handle)) ShowWindow(handle, 9);
            SetForegroundWindow(handle);
            Thread.Sleep(200);
            return GetForegroundWindow() == handle;
        }, 10, $"{name} を前面に表示（実行中に他のウィンドウを操作していないか確認してください）");
    }

    // Only this window is copied, so other windows and notifications never appear in the images.
    public static Bitmap CaptureClient(IntPtr handle)
    {
        GetClientRect(handle, out Rect size);
        var image = new Bitmap(size.Right, size.Bottom, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using Graphics graphics = Graphics.FromImage(image);
        IntPtr target = graphics.GetHdc();
        try { Check.That(PrintWindow(handle, target, 3), "画面を取得できませんでした"); } // client only | full content
        finally { graphics.ReleaseHdc(target); }
        return image;
    }

    public static Point ClientOrigin(IntPtr handle)
    {
        var point = new Point();
        ClientToScreen(handle, ref point);
        return point;
    }

    public static void Place(IntPtr handle, int width, int height) => SetWindowPos(handle, IntPtr.Zero, 0, 0, width, height, 0x0004);

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr handle, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int x, int y, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr handle, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr handle, ref Point point);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr handle, IntPtr target, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
}
