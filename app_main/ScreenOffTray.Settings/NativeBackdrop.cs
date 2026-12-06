using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ScreenOffTray.SettingsUi
{
    // The DWM owns desktop sampling, blur, and native rounded corners on Windows 11.
    internal static class NativeBackdrop
    {
        private static bool nativeCornersSupported;

        internal static bool UsesNativeCorners { get { return nativeCornersSupported; } }

        internal static bool Apply(IntPtr window, bool dark, bool solid, bool highContrast)
        {
            int value = dark ? 1 : 0;
            DwmSetWindowAttribute(window, 20, ref value, 4);

            // DWMWCP_ROUND = 2 (Windows 11 22000+); avoids jagged GDI region clipping.
            value = 2;
            nativeCornersSupported = DwmSetWindowAttribute(window, 33, ref value, 4) >= 0;

            // DWMWA_BORDER_COLOR = 34; DWMWA_COLOR_NONE = -2 lets XAML border paint cleanly.
            value = -2;
            DwmSetWindowAttribute(window, 34, ref value, 4);

            bool wantsGlass = !solid && !highContrast && TransparencyEnabled();
            value = wantsGlass ? 3 : 1; // 3 = Desktop Acrylic, 1 = None (Windows 11 22621+).
            bool attached = DwmSetWindowAttribute(window, 38, ref value, 4) >= 0 && wantsGlass;

            int inset = attached ? -1 : 0;
            var margins = new Margins { Left = inset, Right = inset, Top = inset, Bottom = inset };
            if (DwmExtendFrameIntoClientArea(window, ref margins) < 0) attached = false;
            if (!attached)
            {
                value = 1;
                DwmSetWindowAttribute(window, 38, ref value, 4);
            }
            return attached;
        }

        private static bool TransparencyEnabled()
        {
            object value = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1);
            return !(value is int) || (int)value != 0;
        }

        internal static bool CloakPopup(IntPtr window)
        {
            int enabled = 1;
            DwmSetWindowAttribute(window, 3, ref enabled, sizeof(int)); // DWMWA_TRANSITIONS_FORCEDISABLED
            return SetPopupCloak(window, true);
        }

        internal static bool SetPopupCloak(IntPtr window, bool cloak)
        {
            int value = cloak ? 1 : 0;
            return DwmSetWindowAttribute(window, 13, ref value, sizeof(int)) >= 0; // DWMWA_CLOAK
        }

        internal static void Clip(IntPtr window, double radius)
        {
            if (nativeCornersSupported)
            {
                SetWindowRgn(window, IntPtr.Zero, true);
                return;
            }
            Rect rect;
            if (!GetClientRect(window, out rect) || rect.Right <= 0 || rect.Bottom <= 0) return;
            int diameter = (int)Math.Round(radius * 2 * GetDpiForWindow(window) / 96.0);
            IntPtr region = CreateRoundRectRgn(0, 0, rect.Right + 1, rect.Bottom + 1, diameter, diameter);
            if (region != IntPtr.Zero && SetWindowRgn(window, region, true) == 0) DeleteObject(region);
        }

        [StructLayout(LayoutKind.Sequential)] private struct Margins { internal int Left, Right, Top, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr window, ref Margins margins);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
    }
}
