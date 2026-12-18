using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AppRoute.UI;

internal static class DarkTitleBarHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;

    // #0B0F17 in COLORREF (0x00BBGGRR)
    private const int CaptionColorRef = (0x17 << 16) | (0x0F << 8) | 0x0B;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void Apply(Window window)
    {
        void ApplyHandle()
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;
                var dark = 1;
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
                var color = CaptionColorRef;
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
            window.SourceInitialized += (_, _) => ApplyHandle();
    }
}
