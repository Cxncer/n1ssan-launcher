using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace n1ssan_launcher
{
    internal static class WindowGlassEffects
    {
        // Both launcher windows use AllowsTransparency=True, so WPF draws the
        // rounded 30px glass surface itself with per-pixel alpha. DWM blur,
        // acrylic accents, and DWM corner rounding all fill the rectangular
        // window, so on a layered window they paint a square tint that pokes
        // out past the rounded corners. Keep only the dark mode and the
        // invisible outline; the glass look comes from the window content.
        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaBorderColor = 34;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(
            IntPtr hwnd, int attribute, ref int value, int size);

        public static void Apply(Window window)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            try
            {
                int darkMode = 1;
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode,
                    ref darkMode, sizeof(int));

                // Suppress the default light DWM outline that appears as a silver rim.
                // DWMWA_COLOR_NONE lets the rounded glass surface meet the desktop cleanly.
                int borderColor = unchecked((int)0xFFFFFFFE);
                DwmSetWindowAttribute(hwnd, DwmwaBorderColor,
                    ref borderColor, sizeof(int));
            }
            catch
            {
                // Native visual effects are optional and must never block startup.
            }
        }
    }
}
