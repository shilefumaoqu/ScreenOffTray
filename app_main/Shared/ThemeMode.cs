using System;

namespace ScreenOffTray.Shared
{
    internal static class ThemeMode
    {
        internal const string ColorSystem = "system";
        internal const string ColorLight = "light";
        internal const string ColorDark = "dark";

        internal const string MaterialGlass = "glass";
        internal const string MaterialSolid = "solid";

        internal static string Normalize(string value)
        {
            string color = GetColor(value);
            string material = GetMaterial(value);
            return Combine(color, material);
        }

        internal static string GetColor(string value)
        {
            string mode = (value ?? ColorSystem).Trim().ToLowerInvariant();
            if (mode == "dark" || mode == "black" || mode == "dark-glass" || mode == "dark-solid" || mode == "solid-dark")
                return ColorDark;
            if (mode == "light" || mode == "geometry" || mode == "warm" || mode == "light-glass" || mode == "light-solid" || mode == "solid-light")
                return ColorLight;
            return ColorSystem;
        }

        internal static string GetMaterial(string value)
        {
            string mode = (value ?? ColorSystem).Trim().ToLowerInvariant();
            if (mode == "solid" || mode == "system-solid" || mode == "light-solid" || mode == "dark-solid" ||
                mode == "solid-system" || mode == "solid-light" || mode == "solid-dark")
                return MaterialSolid;
            return MaterialGlass;
        }

        internal static string Combine(string color, string material)
        {
            string c = (color ?? ColorSystem).Trim().ToLowerInvariant();
            if (c != ColorLight && c != ColorDark) c = ColorSystem;
            string m = (material ?? MaterialGlass).Trim().ToLowerInvariant();
            if (m == MaterialSolid) return c + "-solid";
            return c;
        }
    }
}
