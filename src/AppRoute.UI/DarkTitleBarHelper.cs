using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AppRoute.UI;

internal static class DarkTitleBarHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;

    // COLORREF is 0x00BBGGRR:
    // Dark #0B0F17 -> 0x00170F0B
    private const int DarkCaptionColorRef = (0x17 << 16) | (0x0F << 8) | 0x0B;
    // Light #F1F5F9 -> 0x00F9F5F1
    private const int LightCaptionColorRef = (0xF9 << 16) | (0xF5 << 8) | 0xF1;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void Apply(Window window) => Apply(window, ThemeManager.IsDarkEffective);

    public static void Apply(Window window, bool isDark)
    {
        void ApplyHandle()
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;
                var darkVal = isDark ? 1 : 0;
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkVal, sizeof(int));
                var color = isDark ? DarkCaptionColorRef : LightCaptionColorRef;
                _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref color, sizeof(int));
            }
            catch
            {
                // Best-effort on older Windows versions.
            }
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            ApplyHandle();
        else
            window.SourceInitialized += (_, _) => Apply(window, ThemeManager.IsDarkEffective);
    }
}
