using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace HddLib.App;

/// <summary>
/// ウィンドウのタイトルバーを暗い色にする（Windows 10 20H1 以降の DWMWA_USE_IMMERSIVE_DARK_MODE）。
/// AstroPhotoChecker と同じ。アプリのすべてのウィンドウに適用する。
/// </summary>
public static class DarkTitleBar
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;   // Windows 10 1809〜1909

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>すべてのウィンドウで、ハンドルができたら暗いタイトルバーにする。</summary>
    public static void Register()
        => EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => Apply((Window)s)));

    public static void Apply(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        int on = 1;
        if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref on, sizeof(int));
    }
}
