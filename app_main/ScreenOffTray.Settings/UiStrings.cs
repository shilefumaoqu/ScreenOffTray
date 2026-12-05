using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows;

namespace ScreenOffTray.SettingsUi
{
    internal static class UiStrings
    {
        private static readonly string ShortVersion = ReadVersion();

        internal static string VersionTag { get { return "v" + ShortVersion; } }

        internal static string AboutVersionText(bool english)
        {
            return english
                ? "Version " + ShortVersion + " · Windows 64-bit"
                : "版本 " + ShortVersion + " · Windows 64 位";
        }

        internal static void Apply(ResourceDictionary resources, bool english)
        {
            var map = english ? English : Chinese;
            foreach (var pair in map)
            {
                resources[pair.Key] = pair.Value;
            }
            resources["Str_VersionTag"] = VersionTag;
            resources["Str_AboutVersion"] = AboutVersionText(english);
        }

        private static string ReadVersion()
        {
            try
            {
                var attrs = typeof(UiStrings).Assembly.GetCustomAttributes(typeof(AssemblyFileVersionAttribute), false);
                if (attrs != null && attrs.Length > 0)
                {
                    var attr = (AssemblyFileVersionAttribute)attrs[0];
                    if (!String.IsNullOrEmpty(attr.Version))
                    {
                        string[] parts = attr.Version.Split('.');
                        if (parts.Length >= 3) return parts[0] + "." + parts[1] + "." + parts[2];
                        return attr.Version;
                    }
                }
            }
            catch { }
            return "0.3.1";
        }

        private static readonly Dictionary<string, string> Chinese = new Dictionary<string, string>
        {
            { "Str_WindowTitle", "ScreenOffTray · 设置" },
            { "Str_NavGeneral", "常规" },
            { "Str_NavPlayback", "播放保护" },
            { "Str_NavAppearance", "外观" },
            { "Str_NavAbout", "关于" },
            { "Str_BtnCheck", "检查" },
            { "Str_TipCheck", "重新检查屏幕连接与恢复状态" },
            { "Str_TipMinimize", "最小化" },
            { "Str_TipClose", "关闭设置 (Esc)" },
            { "Str_MigrationTitle", "发现不同的旧关闭时间" },
            { "Str_MigrationBody", "请选择要保留的值，程序不会自行覆盖你的设置。" },
            { "Str_BtnApply", "应用" },
            { "Str_NoticeTitle", "需要重新匹配屏幕" },
            { "Str_BtnCancelPrepare", "取消修复" },
            { "Str_BtnDisplaySettings", "系统显示设置" },
            { "Str_BtnPrepare", "一键修复" },
            { "Str_DiagHeader", "查看技术详情" },
            { "Str_SecOff", "关屏设置" },
            { "Str_LblIdleOff", "空闲自动关屏" },
            { "Str_SubIdleOff", "超过设定时间没动键盘或鼠标，自动熄屏" },
            { "Str_UnitMin", "分钟" },
            { "Str_LblHotkey", "一键关屏快捷键" },
            { "Str_SubHotkey", "点一下输入框再按想用的组合键，随时一键黑屏" },
            { "Str_TipHotkey", "点击后直接按新的键盘组合键" },
            { "Str_BtnResetHotkey", "恢复默认" },
            { "Str_SecSystem", "运行方式" },
            { "Str_LblStartup", "开机启动" },
            { "Str_SubStartup", "进入桌面后自动在右下角托盘安静运行" },
            { "Str_LblUpdates", "自动检查更新" },
            { "Str_SubUpdates", "有新版本时只在右下角提醒，绝不擅自更新或重启" },
            { "Str_SecPlaying", "正在发声" },
            { "Str_LblCurrentPlaying", "当前正在播放的软件" },
            { "Str_BtnRefresh", "刷新" },
            { "Str_PlaybackEmptyTitle", "当前没有软件在播放声音" },
            { "Str_PlaybackEmptySub", "有软件发声时会自动出现在这里，可一键加入白名单" },
            { "Str_SubWhitelist", "下列软件放视频或音乐时不会自动关屏（修改立即生效）" },
            { "Str_SearchHint", "筛选应用或路径…" },
            { "Str_WhitelistEmpty", "白名单为空，可在上方将正在播放的软件加入" },
            { "Str_SecLimit", "超时兜底" },
            { "Str_LblLimit", "长时间无人操作时依然关屏" },
            { "Str_SubLimit", "例如睡着忘关剧，到点依然会自动关屏保护屏幕" },
            { "Str_SecQuickStyle", "风格速选" },
            { "Str_SwatchLightGlass", "浅色磨砂" },
            { "Str_SwatchDarkGlass", "深色磨砂" },
            { "Str_SwatchLightSolid", "极简纯白" },
            { "Str_SwatchDarkSolid", "极简纯黑" },
            { "Str_SecCustomStyle", "详细偏好" },
            { "Str_LblColorMode", "色彩模式" },
            { "Str_SubColorMode", "跟随系统深浅色，或固定为纯白 / 纯黑" },
            { "Str_OptSystem", "跟随系统" },
            { "Str_OptLight", "浅色" },
            { "Str_OptDark", "深色" },
            { "Str_LblMaterial", "窗口材质" },
            { "Str_SubMaterial", "通透磨砂玻璃，或无背景干扰的纯粹实色" },
            { "Str_OptGlass", "磨砂玻璃" },
            { "Str_OptSolid", "纯粹实色" },
            { "Str_LblLang", "界面语言" },
            { "Str_SubLang", "切换后整个界面立即生效" },
            { "Str_AboutTagline", "只让显示器熄屏省电、防烧屏，下载、挂机和后台任务照常运行。" },
            { "Str_BtnCheckUpdate", "检查更新" },
            { "Str_BtnCancelUpdate", "取消下载" },
            { "Str_BtnManualUpdate", "手动下载" },
            { "Str_SecRules", "防误触与唤醒机制" },
            { "Str_RuleGuardTitle", "刚关屏 3 秒内防误碰" },
            { "Str_RuleGuardSub", "刚关屏时不小心碰到鼠标或键盘，屏幕不会立刻亮起，也不会误点软件" },
            { "Str_RuleWakeTitle", "亮屏那一下不会误操作" },
            { "Str_RuleWakeSub", "第一次按键或点鼠标只用来唤醒屏幕，松开后再操作才会传给软件" },
            { "Str_SecData", "数据与帮助" },
            { "Str_DataLocalTitle", "配置保存在本机" },
            { "Str_DataLocalSub", "所有偏好仅存在这台电脑上，关掉设置窗口后几乎不占内存" },
            { "Str_BadgeLocal", "本地" },
            { "Str_HelpTitle", "使用说明" },
            { "Str_HelpSub", "查看完整帮助文档与常见问题" },
            { "Str_BtnOpen", "打开" },
            { "Str_UnsavedHint", "有未保存的更改" },
            { "Str_BtnDiscard", "放弃" },
            { "Str_BtnSave", "保存并生效" }
        };

        private static readonly Dictionary<string, string> English = new Dictionary<string, string>
        {
            { "Str_WindowTitle", "ScreenOffTray · Settings" },
            { "Str_NavGeneral", "General" },
            { "Str_NavPlayback", "Playback" },
            { "Str_NavAppearance", "Appearance" },
            { "Str_NavAbout", "About" },
            { "Str_BtnCheck", "Check" },
            { "Str_TipCheck", "Recheck screen connection and recovery state" },
            { "Str_TipMinimize", "Minimize" },
            { "Str_TipClose", "Close Settings (Esc)" },
            { "Str_MigrationTitle", "Different previous timeouts found" },
            { "Str_MigrationBody", "Choose the value to keep. Existing settings are never overwritten automatically." },
            { "Str_BtnApply", "Apply" },
            { "Str_NoticeTitle", "Screen setup needs a quick sync" },
            { "Str_BtnCancelPrepare", "Cancel" },
            { "Str_BtnDisplaySettings", "Display settings" },
            { "Str_BtnPrepare", "Fix now" },
            { "Str_DiagHeader", "Technical details" },
            { "Str_SecOff", "Screen-off" },
            { "Str_LblIdleOff", "Idle screen-off" },
            { "Str_SubIdleOff", "Turn off the monitor after no mouse or keyboard activity" },
            { "Str_UnitMin", "min" },
            { "Str_LblHotkey", "Screen-off shortcut" },
            { "Str_SubHotkey", "Click the box and press any key combo to turn off anytime" },
            { "Str_TipHotkey", "Focus the box, then press a new keyboard shortcut" },
            { "Str_BtnResetHotkey", "Default" },
            { "Str_SecSystem", "Behavior" },
            { "Str_LblStartup", "Start with Windows" },
            { "Str_SubStartup", "Launch quietly in the system tray after sign-in" },
            { "Str_LblUpdates", "Check for updates" },
            { "Str_SubUpdates", "Show a gentle tray notice when available; never auto-install" },
            { "Str_SecPlaying", "Now Playing" },
            { "Str_LblCurrentPlaying", "Apps currently playing audio" },
            { "Str_BtnRefresh", "Refresh" },
            { "Str_PlaybackEmptyTitle", "No apps playing audio" },
            { "Str_PlaybackEmptySub", "Apps appear here when they play sound so you can allowlist them" },
            { "Str_SubWhitelist", "Apps below keep the screen awake while playing. Saves instantly." },
            { "Str_SearchHint", "Filter apps or paths…" },
            { "Str_WhitelistEmpty", "Allowlist is empty. Add any active app above." },
            { "Str_SecLimit", "Safety timeout" },
            { "Str_LblLimit", "Still turn off after long inactivity" },
            { "Str_SubLimit", "If nobody touches the PC for too long, turn off anyway to protect OLED" },
            { "Str_SecQuickStyle", "Quick Presets" },
            { "Str_SwatchLightGlass", "Light Glass" },
            { "Str_SwatchDarkGlass", "Dark Glass" },
            { "Str_SwatchLightSolid", "Pure White" },
            { "Str_SwatchDarkSolid", "Pure Black" },
            { "Str_SecCustomStyle", "Fine-tune" },
            { "Str_LblColorMode", "Color mode" },
            { "Str_SubColorMode", "Match Windows theme or pin Light / Dark" },
            { "Str_OptSystem", "System" },
            { "Str_OptLight", "Light" },
            { "Str_OptDark", "Dark" },
            { "Str_LblMaterial", "Window material" },
            { "Str_SubMaterial", "Translucent frosted glass or distraction-free solid" },
            { "Str_OptGlass", "Frosted Glass" },
            { "Str_OptSolid", "Pure Solid" },
            { "Str_LblLang", "Language" },
            { "Str_SubLang", "Applies across the entire interface right away" },
            { "Str_AboutTagline", "Turns off your monitor to save power and prevent burn-in while tasks keep running." },
            { "Str_BtnCheckUpdate", "Check updates" },
            { "Str_BtnCancelUpdate", "Cancel" },
            { "Str_BtnManualUpdate", "Manual download" },
            { "Str_SecRules", "Anti-Accidental Touch & Waking" },
            { "Str_RuleGuardTitle", "3-second bump guard" },
            { "Str_RuleGuardSub", "Bumping the desk or mouse right after turning off won't wake or click anything" },
            { "Str_RuleWakeTitle", "First press wakes safely" },
            { "Str_RuleWakeSub", "Your first key or click only turns the screen on; release and press again to interact" },
            { "Str_SecData", "Data & Help" },
            { "Str_DataLocalTitle", "Saved only on this PC" },
            { "Str_DataLocalSub", "Settings stay local; closing Settings immediately frees its memory" },
            { "Str_BadgeLocal", "Local" },
            { "Str_HelpTitle", "User guide" },
            { "Str_HelpSub", "Open the full local help page and FAQ" },
            { "Str_BtnOpen", "Open" },
            { "Str_UnsavedHint", "You have unsaved changes" },
            { "Str_BtnDiscard", "Discard" },
            { "Str_BtnSave", "Save changes" }
        };
    }
}
