using System;
using System.Windows;
using System.Windows.Media;

namespace ScreenOffTray.SettingsUi
{
    internal static class ThemePalette
    {
        internal static void Apply(ResourceDictionary resources, bool dark, bool solid, bool usesBackdrop, bool highContrast)
        {
            if (highContrast)
            {
                ApplyHighContrast(resources);
                return;
            }

            if (solid)
            {
                if (dark) ApplyDarkSolid(resources);
                else ApplyLightSolid(resources);
            }
            else
            {
                if (dark) ApplyDarkGlass(resources, usesBackdrop);
                else ApplyLightGlass(resources, usesBackdrop);
            }
            resources["AccentSoftForeground"] = resources["Accent"];
        }

        private static void ApplyLightGlass(ResourceDictionary r, bool backdrop)
        {
            r["Text1"] = Brush("#EB111318");
            r["Text2"] = Brush("#A8111318");
            r["Text3"] = Brush("#70111318");
            r["Accent"] = Brush("#3B66D4");
            r["AccentHover"] = Brush("#2F55BA");
            r["AccentSoft"] = Brush("#1F3B66D4");
            r["AccentForeground"] = Brush("#FFFFFFFF");
            r["Success"] = Brush("#1F9D55");
            r["SuccessSurface"] = Brush("#1F1F9D55");
            r["Warning"] = Brush("#D97706");
            r["WarningSurface"] = Brush("#22D97706");
            r["Danger"] = Brush("#DC2626");
            r["DangerSurface"] = Brush("#1CDC2626");
            r["Stroke"] = Brush("#170F172A");
            r["StrokeStrong"] = Brush("#290F172A");
            r["CardBackground"] = Brush(backdrop ? "#B2FFFFFF" : "#FFFFFFFF");
            r["FillControl"] = Brush(backdrop ? "#CCFFFFFF" : "#FFF3F4F6");
            r["FillHover"] = Brush("#0E0F172A");
            r["FillSelected"] = Brush("#F5FFFFFF");
            r["SidebarBackground"] = Brush(backdrop ? "#8FEEF1F7" : "#FFF1F3F7");
            r["FooterBackground"] = Brush(backdrop ? "#E6F6F8FC" : "#FFF6F8FC");
            r["TooltipBackground"] = Brush("#F2181A20");
            r["TooltipForeground"] = Brush("#FFF5F6F8");
            r["ScrimBackground"] = Brush("#66000000");
            r["WindowShellBackground"] = Gradient(backdrop ? "#B8F7F8FB" : "#FFF7F8FB", backdrop ? "#B2EFF2F8" : "#FFF0F3F8");
            r["WindowShellBorder"] = EdgeBrush(false, false);
        }

        private static void ApplyDarkGlass(ResourceDictionary r, bool backdrop)
        {
            r["Text1"] = Brush("#F2F3F4F6");
            r["Text2"] = Brush("#A8F3F4F6");
            r["Text3"] = Brush("#6EF3F4F6");
            r["Accent"] = Brush("#6B93FF");
            r["AccentHover"] = Brush("#82A4FF");
            r["AccentSoft"] = Brush("#296B93FF");
            r["AccentForeground"] = Brush("#FF0B1020");
            r["Success"] = Brush("#34D399");
            r["SuccessSurface"] = Brush("#2434D399");
            r["Warning"] = Brush("#FBBF24");
            r["WarningSurface"] = Brush("#26FBBF24");
            r["Danger"] = Brush("#F87171");
            r["DangerSurface"] = Brush("#28F87171");
            r["Stroke"] = Brush("#18FFFFFF");
            r["StrokeStrong"] = Brush("#2BFFFFFF");
            r["CardBackground"] = Brush(backdrop ? "#0FFFFFFF" : "#FF1C1E26");
            r["FillControl"] = Brush(backdrop ? "#14FFFFFF" : "#FF242731");
            r["FillHover"] = Brush("#17FFFFFF");
            r["FillSelected"] = Brush("#24FFFFFF");
            r["SidebarBackground"] = Brush(backdrop ? "#8A12141A" : "#FF15171E");
            r["FooterBackground"] = Brush(backdrop ? "#EA15171E" : "#FF15171E");
            r["TooltipBackground"] = Brush("#F5F3F4F6");
            r["TooltipForeground"] = Brush("#FF111318");
            r["ScrimBackground"] = Brush("#99000000");
            r["WindowShellBackground"] = Gradient(backdrop ? "#BD17191F" : "#FF17191F", backdrop ? "#B812141A" : "#FF12141A");
            r["WindowShellBorder"] = EdgeBrush(true, false);
        }

        private static void ApplyLightSolid(ResourceDictionary r)
        {
            r["Text1"] = Brush("#FF0D0F12");
            r["Text2"] = Brush("#FF555B66");
            r["Text3"] = Brush("#FF8B92A0");
            r["Accent"] = Brush("#FF3B66D4");
            r["AccentHover"] = Brush("#FF2F55BA");
            r["AccentSoft"] = Brush("#1C3B66D4");
            r["AccentForeground"] = Brush("#FFFFFFFF");
            r["Success"] = Brush("#FF1F9D55");
            r["SuccessSurface"] = Brush("#FFEEF9F2");
            r["Warning"] = Brush("#FFD97706");
            r["WarningSurface"] = Brush("#FFFFF7E6");
            r["Danger"] = Brush("#FFDC2626");
            r["DangerSurface"] = Brush("#FFFFEFEF");
            r["Stroke"] = Brush("#FFE6E8ED");
            r["StrokeStrong"] = Brush("#FFCBD0DA");
            r["CardBackground"] = Brush("#FFFFFFFF");
            r["FillControl"] = Brush("#FFF3F4F6");
            r["FillHover"] = Brush("#FFEAECEF");
            r["FillSelected"] = Brush("#FFFFFFFF");
            r["SidebarBackground"] = Brush("#FFF7F8FA");
            r["FooterBackground"] = Brush("#FFFAFAFB");
            r["TooltipBackground"] = Brush("#FF111318");
            r["TooltipForeground"] = Brush("#FFFFFFFF");
            r["ScrimBackground"] = Brush("#66000000");
            r["WindowShellBackground"] = Brush("#FFFFFFFF");
            r["WindowShellBorder"] = EdgeBrush(false, true);
        }

        private static void ApplyDarkSolid(ResourceDictionary r)
        {
            r["Text1"] = Brush("#FFF5F6F8");
            r["Text2"] = Brush("#FF9CA3AF");
            r["Text3"] = Brush("#FF646B7A");
            r["Accent"] = Brush("#FF6B93FF");
            r["AccentHover"] = Brush("#FF82A4FF");
            r["AccentSoft"] = Brush("#296B93FF");
            r["AccentForeground"] = Brush("#FF0B1020");
            r["Success"] = Brush("#FF34D399");
            r["SuccessSurface"] = Brush("#2234D399");
            r["Warning"] = Brush("#FFFBBF24");
            r["WarningSurface"] = Brush("#24FBBF24");
            r["Danger"] = Brush("#FFF87171");
            r["DangerSurface"] = Brush("#26F87171");
            r["Stroke"] = Brush("#FF22252E");
            r["StrokeStrong"] = Brush("#FF343946");
            r["CardBackground"] = Brush("#FF13151B");
            r["FillControl"] = Brush("#FF1B1E26");
            r["FillHover"] = Brush("#FF242834");
            r["FillSelected"] = Brush("#FF262B37");
            r["SidebarBackground"] = Brush("#FF101217");
            r["FooterBackground"] = Brush("#FF0E1014");
            r["TooltipBackground"] = Brush("#FFF5F6F8");
            r["TooltipForeground"] = Brush("#FF0A0B0E");
            r["ScrimBackground"] = Brush("#99000000");
            r["WindowShellBackground"] = Brush("#FF0A0B0E");
            r["WindowShellBorder"] = EdgeBrush(true, true);
        }

        private static void ApplyHighContrast(ResourceDictionary r)
        {
            r["Text1"] = SystemColors.WindowTextBrush;
            r["Text2"] = SystemColors.WindowTextBrush;
            r["Text3"] = SystemColors.GrayTextBrush;
            r["Accent"] = SystemColors.HighlightBrush;
            r["AccentHover"] = SystemColors.HighlightBrush;
            r["AccentSoft"] = SystemColors.HighlightBrush;
            r["AccentSoftForeground"] = SystemColors.HighlightTextBrush;
            r["AccentForeground"] = SystemColors.HighlightTextBrush;
            r["Success"] = SystemColors.WindowTextBrush;
            r["SuccessSurface"] = SystemColors.WindowBrush;
            r["Warning"] = SystemColors.HighlightBrush;
            r["WarningSurface"] = SystemColors.WindowBrush;
            r["Danger"] = SystemColors.HighlightBrush;
            r["DangerSurface"] = SystemColors.WindowBrush;
            r["Stroke"] = SystemColors.WindowTextBrush;
            r["StrokeStrong"] = SystemColors.WindowTextBrush;
            r["CardBackground"] = SystemColors.WindowBrush;
            r["FillControl"] = SystemColors.ControlBrush;
            r["FillHover"] = SystemColors.ControlBrush;
            r["FillSelected"] = SystemColors.ControlBrush;
            r["SidebarBackground"] = SystemColors.WindowBrush;
            r["FooterBackground"] = SystemColors.WindowBrush;
            r["TooltipBackground"] = SystemColors.InfoBrush;
            r["TooltipForeground"] = SystemColors.InfoTextBrush;
            r["ScrimBackground"] = SystemColors.WindowBrush;
            r["WindowShellBackground"] = SystemColors.WindowBrush;
            r["WindowShellBorder"] = SystemColors.WindowTextBrush;
        }

        internal static Color FallbackWindowColor(bool dark, bool solid)
        {
            if (solid) return ParseColor(dark ? "#FF0A0B0E" : "#FFFFFFFF");
            return ParseColor(dark ? "#FF17191F" : "#FFF7F8FB");
        }

        private static SolidColorBrush Brush(string hex)
        {
            var brush = new SolidColorBrush(ParseColor(hex));
            brush.Freeze();
            return brush;
        }

        private static Color ParseColor(string hex)
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }

        private static LinearGradientBrush Gradient(string from, string to)
        {
            var brush = new LinearGradientBrush(ParseColor(from), ParseColor(to), 90);
            brush.Freeze();
            return brush;
        }

        private static Brush EdgeBrush(bool dark, bool solid)
        {
            if (solid) return Brush(dark ? "#FF22252D" : "#FFE5E7EB");
            var brush = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
            brush.GradientStops.Add(new GradientStop(ParseColor(dark ? "#29FFFFFF" : "#96FFFFFF"), 0));
            brush.GradientStops.Add(new GradientStop(ParseColor(dark ? "#18FFFFFF" : "#30FFFFFF"), 0.35));
            brush.GradientStops.Add(new GradientStop(ParseColor(dark ? "#12FFFFFF" : "#140F172A"), 0.75));
            brush.GradientStops.Add(new GradientStop(ParseColor(dark ? "#1EFFFFFF" : "#220F172A"), 1));
            brush.Freeze();
            return brush;
        }
    }
}
