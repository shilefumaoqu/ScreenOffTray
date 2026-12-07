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
            return (english ? "Version " : "版本 ") + ShortVersion;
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
            return "0.3.5";
        }

        private static readonly Dictionary<string, string> Chinese = new Dictionary<string, string>
        {
            { "Str_WindowTitle", "ScreenOffTray" },
            { "Str_NavGeneral", "常规" },
            { "Str_NavPlayback", "播放保护" },
            { "Str_NavAppearance", "外观" },
            { "Str_NavAbout", "关于" },
            { "Str_BtnCheck", "检查" },
            { "Str_BtnRecheck", "重新检查" },
            { "Str_A11yMinutesDown", "减少空闲关屏分钟数" },
            { "Str_A11yMinutesUp", "增加空闲关屏分钟数" },
            { "Str_A11yLimitSwitch", "启用超时兜底" },
            { "Str_A11yLimitDown", "减少超时兜底分钟数" },
            { "Str_A11yLimitUp", "增加超时兜底分钟数" },
            { "Str_CloseConfirmTitle", "还有未保存的更改" },
            { "Str_CloseConfirmBody", "关闭设置会放弃这些更改。要返回继续编辑吗？" },
            { "Str_BtnContinueEditing", "继续编辑" },
            { "Str_BtnDiscardAndClose", "放弃并关闭" },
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
            { "Str_SubIdleOff", "无键鼠操作后自动熄屏" },
            { "Str_UnitMin", "分钟" },
            { "Str_LblHotkey", "一键关屏快捷键" },
            { "Str_SubHotkey", "点击输入框按下组合键即可修改" },
            { "Str_TipHotkey", "点击后直接按新的键盘组合键" },
            { "Str_BtnResetHotkey", "恢复默认" },
            { "Str_SecSystem", "运行方式" },
            { "Str_LblStartup", "开机启动" },
            { "Str_SubStartup", "登录桌面后自动在托盘运行" },
            { "Str_LblUpdates", "自动检查更新" },
            { "Str_SubUpdates", "启动后检查，运行中每 24 小时再查，发现新版时提醒" },
            { "Str_ReleaseHistory", "更新日志" },
            { "Str_SecPlaying", "播放活动" },
            { "Str_LblCurrentPlaying", "当前有播放活动的软件" },
            { "Str_BtnRefresh", "刷新" },
            { "Str_PlaybackEmptyTitle", "当前没有软件在播放声音" },
            { "Str_PlaybackEmptySub", "有软件发声时会自动出现在这里，可一键加入白名单" },
            { "Str_SubWhitelist", "下列软件放视频或音乐时不会自动关屏（修改立即生效）" },
            { "Str_SearchHint", "筛选应用或路径…" },
            { "Str_WhitelistEmpty", "白名单为空，可在上方将正在播放的软件加入" },
            { "Str_WhitelistNoResults", "没有匹配的应用，试试其他名称或路径" },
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
            { "Str_LblIdleUpdates", "空闲时自动下载更新" },
            { "Str_SubIdleUpdates", "启用自动检查后，空闲时下载并校验，安装时再确认" },
            { "Str_BtnCheckUpdate", "检查更新" },
            { "Str_BtnCancelUpdate", "取消下载" },
            { "Str_BtnManualUpdate", "手动下载" },
            { "Str_SecRules", "防误触说明" },
            { "Str_RuleGuardTitle", "3 秒防误碰" },
            { "Str_RuleGuardSub", "关屏 3 秒内碰到键鼠不会亮屏" },
            { "Str_RuleWakeTitle", "首次按键仅亮屏" },
            { "Str_RuleWakeSub", "唤醒时不会误触软件，松开后再操作" },
            { "Str_SecData", "数据与帮助" },
            { "Str_DataLocalTitle", "配置保存在本机" },
            { "Str_DataLocalSub", "仅保存在本地，关闭设置即释放内存" },
            { "Str_BadgeLocal", "本地" },
            { "Str_HelpTitle", "使用说明" },
            { "Str_HelpSub", "查看完整帮助文档与常见问题" },
            { "Str_ProjectHomepage", "项目主页" },
            { "Str_BtnOpen", "打开" },
            { "Str_UnsavedHint", "有未保存的更改" },
            { "Str_BtnDiscard", "放弃" },
            { "Str_BtnSave", "保存并生效" }
        };

        private static readonly Dictionary<string, string> English = new Dictionary<string, string>
        {
            { "Str_WindowTitle", "ScreenOffTray" },
            { "Str_NavGeneral", "General" },
            { "Str_NavPlayback", "Playback" },
            { "Str_NavAppearance", "Appearance" },
            { "Str_NavAbout", "About" },
            { "Str_BtnCheck", "Check" },
            { "Str_BtnRecheck", "Check again" },
            { "Str_A11yMinutesDown", "Decrease idle screen-off minutes" },
            { "Str_A11yMinutesUp", "Increase idle screen-off minutes" },
            { "Str_A11yLimitSwitch", "Enable safety timeout" },
            { "Str_A11yLimitDown", "Decrease safety timeout minutes" },
            { "Str_A11yLimitUp", "Increase safety timeout minutes" },
            { "Str_CloseConfirmTitle", "Unsaved changes" },
            { "Str_CloseConfirmBody", "Closing Settings will discard these changes. Keep editing?" },
            { "Str_BtnContinueEditing", "Keep editing" },
            { "Str_BtnDiscardAndClose", "Discard and close" },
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
            { "Str_SubUpdates", "Check on startup and every 24 hours while running. Show a reminder for new versions." },
            { "Str_ReleaseHistory", "Release history" },
            { "Str_SecPlaying", "Playback activity" },
            { "Str_LblCurrentPlaying", "Apps with playback activity" },
            { "Str_BtnRefresh", "Refresh" },
            { "Str_PlaybackEmptyTitle", "No apps playing audio" },
            { "Str_PlaybackEmptySub", "Apps appear here when they play sound so you can allowlist them" },
            { "Str_SubWhitelist", "Apps below keep the screen awake while playing. Saves instantly." },
            { "Str_SearchHint", "Filter apps or paths…" },
            { "Str_WhitelistEmpty", "Allowlist is empty. Add any active app above." },
            { "Str_WhitelistNoResults", "No matches. Try another name or path." },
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
            { "Str_LblIdleUpdates", "Download updates when idle" },
            { "Str_SubIdleUpdates", "Requires automatic checks. Downloads and verifies in the background. Installation asks for approval." },
            { "Str_BtnCheckUpdate", "Check updates" },
            { "Str_BtnCancelUpdate", "Cancel" },
            { "Str_BtnManualUpdate", "Manual download" },
            { "Str_SecRules", "Wake & Guard" },
            { "Str_RuleGuardTitle", "3-second guard" },
            { "Str_RuleGuardSub", "Bumping mouse or keys within 3s won't wake the screen" },
            { "Str_RuleWakeTitle", "First press wakes only" },
            { "Str_RuleWakeSub", "Waking never clicks active apps; release then interact" },
            { "Str_SecData", "Data & Help" },
            { "Str_DataLocalTitle", "Saved only on this PC" },
            { "Str_DataLocalSub", "Stored on this PC; closing Settings frees its memory" },
            { "Str_BadgeLocal", "Local" },
            { "Str_HelpTitle", "User guide" },
            { "Str_HelpSub", "Open the full local help page and FAQ" },
            { "Str_ProjectHomepage", "Project homepage" },
            { "Str_BtnOpen", "Open" },
            { "Str_UnsavedHint", "You have unsaved changes" },
            { "Str_BtnDiscard", "Discard" },
            { "Str_BtnSave", "Save changes" }
        };
    }
}
