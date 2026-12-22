using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using ScreenOffTray.Ui;

internal static class TrayFocusedTests
{
    private static T Field<T>(object target, string name) { return (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target); }
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    [STAThread]
    private static void Main()
    {
        foreach (bool english in new[] { false, true }) {
            using (var menu = TrayMenu.Create(new UiText(english ? "en" : "zh"), () => {}, () => {}, () => {}, () => {}, n => {}, () => {})) {
                var cases = new Dictionary<TrayStatus, string[]> {
                    { TrayStatus.Ready, english
                        ? new[] { "Auto off · 10 minutes", "Playback protection limit reached" }
                        : new[] { "自动关屏 · 10 分钟", "播放保护已到上限" } },
                    { TrayStatus.Paused, english
                        ? new[] { "Auto off paused", "Auto paused: app requests display" }
                        : new[] { "自动关屏已暂停", "自动暂停 · 应用要求亮屏" } },
                    { TrayStatus.Playing, english
                        ? new[] { "Whitelisted audio playing · auto off paused", "VLC Media Player playing · auto off paused", new string('W', 500) }
                        : new[] { "白名单音频 正在播放 · 自动关屏已暂停", "VLC Media Player 正在播放 · 自动关屏已暂停", new string('宽', 500) } },
                    { TrayStatus.Warning, english
                        ? new[] { "Verifying display conditions…", "Exiting · cancelling setup", "Display off unavailable", "Removing the virtual display…", "Settings unavailable · display off disabled", "Migrating settings / awaiting choice", "Checking displays…", "Display scene changed · screen-off paused", "Multi-display preflight failed · open Settings for details", "Display off disabled", "Preparing", "Switching off", "Another display has taken over · screen-off paused", "Verifying original display", "Display layout changed · checking", "Display off", "Restoring", "Exiting · release wake input", "Release wake input", "Exit incomplete · retry Exit", "Exiting", "Recovery exit unconfirmed · display off disabled", "Finishing recovery guard", "Auto paused: audio state unavailable", "Whitelist unavailable. Auto off is paused", "Auto paused: display state unavailable" }
                        : new[] { "正在核验显示条件…", "退出中 · 正在取消准备", "关屏不可用", "正在摘除虚拟屏…", "设置无法读取 · 关屏已停用", "正在迁移设置 · 等待选择", "正在核验显示…", "显示场景变化 · 关屏暂停", "多屏预检未通过 · 查看设置详情", "关屏未启用", "准备关屏", "正在关屏", "其他显示已接管 · 关屏暂停", "正在确认原显示", "显示布局已变化 · 正在核验", "屏幕已关闭", "正在恢复显示", "退出中 · 等待松开键鼠", "等待键鼠松开", "退出未完成 · 再点退出重试", "正在退出", "恢复进程退出未确认 · 关屏停用", "正在释放恢复保护", "自动暂停 · 无法读取音频状态", "白名单读取失败，自动关屏已暂停", "自动暂停 · 无法读取亮屏状态" } }
                };
                var pixels = menu.GetType().GetMethod("Px", BindingFlags.Instance | BindingFlags.NonPublic);
                Func<int, int> px = value => (int)pixels.Invoke(menu, new object[] { value });
                foreach (var state in cases)
                foreach (string heading in state.Value)
                foreach (bool dark in new[] { false, true }) {
                    string description = state.Key == TrayStatus.Ready
                        ? (english ? "Turns off after 10 minutes without input" : "超过 10 分钟没动键鼠会自动关屏")
                        : "";
                    menu.Update(heading, state.Key == TrayStatus.Paused, true, true, true, false);
                    menu.SetDetails(description, "", 2, 10, state.Key, true, null, null, dark);
                    var status = Field<ToolStripLabel>(menu, "status");
                    int titleHeight = Field<int>(menu, "titleHeight"), detailHeight = Field<int>(menu, "detailHeight");
                    Check(titleHeight > 0 && titleHeight + detailHeight < status.Height, "status geometry");
                    int badgeWidth = (int)menu.GetType().GetMethod("BadgeWidth", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(menu, null);
                    int titleWidth = status.Width - px(42) - badgeWidth - px(8);
                    var titleFont = Field<Font>(menu, "titleFont");
                    var smallFont = Field<Font>(menu, "smallFont");
                    var flags = TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
                    if (heading.Length < 100)
                        Check(TextRenderer.MeasureText(heading, titleFont, new Size(titleWidth, Int32.MaxValue), flags).Height <= titleHeight, "ordinary heading fits: " + heading);
                    if (description.Length > 0)
                        Check(TextRenderer.MeasureText(description, smallFont, new Size(status.Width - px(42), Int32.MaxValue), flags).Height <= detailHeight, "ordinary description fits");
                    Check(status.ToolTipText.Contains(heading) && status.ToolTipText.Contains(description), "full tooltip");
                    using (var bitmap = new Bitmap(status.Width, status.Height))
                    using (var graphics = Graphics.FromImage(bitmap))
                        menu.Menu.Renderer.DrawLabelBackground(new ToolStripItemRenderEventArgs(graphics, status));
                }
                menu.SetDetails("", "", 0, 10, TrayStatus.Ready, true, "Example", null, false);
                Check(menu.QuickAllow.Available, "allowlist action available with a fallback icon");
                menu.SetDetails("", "", 0, 10, TrayStatus.Ready, true, null, null, false);
                Check(!menu.QuickAllow.Available, "old row hidden");
                var playback = Field<ToolStripLabel>(menu, "playback");
                Check(!playback.Available, "no empty playback row");
                string activity = english ? "Playback activity · Cloudy, Chrome" : "播放活动 · Cloudy、Chrome";
                menu.SetDetails("", "", 0, 10, TrayStatus.Ready, false, null, null, false, activity);
                Check(playback.Available && playback.AccessibleName == activity && !menu.QuickAllow.Available,
                    "reading playback is independent of editing the allowlist");
                menu.SetDetails("", "", 0, 10, TrayStatus.Ready, true, "Cloudy", null, false, activity);
                Size editableSize = menu.Menu.GetPreferredSize(Size.Empty);
                string allowText = menu.QuickAllow.Text;
                Check(menu.QuickAllow.Available && menu.QuickAllow.Enabled, "quick allow can be used with settings closed");
                menu.SetDetails("", "", 0, 10, TrayStatus.Ready, false, "Cloudy", null, false, activity);
                Check(menu.QuickAllow.Available && !menu.QuickAllow.Enabled && menu.QuickAllow.Text == allowText &&
                    menu.Menu.GetPreferredSize(Size.Empty) == editableSize,
                    "opening settings preserves the quick-allow row and menu size while disabling writes");
                menu.SetDetails("", "", 0, 10, TrayStatus.Ready, true, "Cloudy", null, false, activity);
                Check(menu.QuickAllow.Available && menu.QuickAllow.Enabled, "closing settings re-enables the same row");
                menu.SetDetails("", "", 0, 10, TrayStatus.Ready, false, null, null, false);
                Check(!playback.Available, "playback row disappears when there are no sources");
                var contrast = menu.GetType().GetMethod("ApplyHighContrast", BindingFlags.Instance | BindingFlags.NonPublic);
                var row = (ToolStripMenuItem)menu.Menu.Items["presetKeys"];
                contrast.Invoke(menu, new object[] { true });
                Check(row.Available && !menu.Menu.Items["presets"].Available && !row.Enabled && menu.Menu.Region == null,
                    "high contrast switches to a disabled native submenu while editing is blocked");
                menu.SetDetails("", "", 0, 5, TrayStatus.Ready, true, null, null, true);
                Check(row.Enabled && ((ToolStripMenuItem)row.DropDownItems[2]).Checked,
                    "native submenu follows the active timeout and editing permission");
                contrast.Invoke(menu, new object[] { false });
                Check(!row.Available && menu.Menu.Items["presets"].Available &&
                    Field<Panel>(menu, "presetPanel").Enabled, "normal preset buttons return without relaunching");
                menu.Update("ready", false, true, true, true, false);
                menu.Update("ready", false, true, true, true, false);
                menu.Update("ready", false, false, true, true, false);
                Check(!menu.Immediate.Enabled && menu.Pause.Enabled, "unchanged status does not hide a permission change");
            }
        }
        using (var notifyIcon = new NotifyIcon()) {
            using (var menu = TrayMenu.Create(new UiText("en"), () => {}, () => {}, () => {}, () => {}, n => {}, () => {})) {
                menu.Attach(notifyIcon, () => {});
                Check(Object.ReferenceEquals(notifyIcon.ContextMenuStrip, menu.Menu), "Windows owns the right-click popup");
            }
            Check(notifyIcon.ContextMenuStrip == null, "disposing the popup removes its tray attachment");
        }
        using (var started = new ManualResetEvent(false))
        using (var release = new ManualResetEvent(false))
        using (var done = new ManualResetEvent(false))
        using (var cache = new ApplicationIconCache((path, size) => { started.Set(); release.WaitOne(); return new Bitmap(size, size); })) {
            cache.Changed += (s, e) => done.Set();
            Check(cache.GetOrQueue(@"C:\app.exe", 16) == null, "initial fallback");
            Check(started.WaitOne(5000), "background extraction started");
            Check(cache.GetOrQueue(@"C:\app.exe", 16) == null, "fallback while pending");
            release.Set(); Check(done.WaitOne(5000), "completion");
            Check(cache.GetOrQueue(@"C:\app.exe", 16) != null, "cached image");
        }
        using (var done = new ManualResetEvent(false))
        using (var cache = new ApplicationIconCache()) {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            cache.Changed += (s, e) => done.Set();
            cache.GetOrQueue(path, 16);
            Check(done.WaitOne(5000), "real icon read completed");
            Check(cache.GetOrQueue(path, 16) != null, "executable icon was read");
        }
        using (var menu = TrayMenu.Create(new UiText("en"), () => {}, () => {}, () => {}, () => {}, n => {}, () => {})) {
            var field = menu.GetType().GetField("appIcons", BindingFlags.Instance | BindingFlags.NonPublic);
            ((ApplicationIconCache)field.GetValue(menu)).Dispose();
            var cache = new ApplicationIconCache((path, size) => null);
            field.SetValue(menu, cache);
            for (int i = 0; i < 256; i++) cache.GetOrQueue(@"C:\fixture-" + i + ".exe", 16);
            Check(cache.IsFull, "both positive and negative icon lookups count against the bound");
            menu.GetType().GetMethod("ResetFullIconCache", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(menu, null);
            var renewed = (ApplicationIconCache)field.GetValue(menu);
            Check(!Object.ReferenceEquals(renewed, cache) && !renewed.IsFull, "closing a menu with a full cache lets new icons load");
        }
        Console.WriteLine("132 bilingual tray layout cases, playback and popup attachment checks, and asynchronous icon cache passed");
    }
}
