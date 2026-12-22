# ScreenOffTray 0.3.6

## 简体中文

- 减少亮屏待机时的定时检查，播放状态明确时跳过重复的媒体查询，降低后台 CPU 和内存开销。关屏、唤醒和恢复期间保留原有检查频率。
- 设置窗口分开显示当前生效的关屏时间和未保存的修改。后台状态刷新时保留正在编辑的选项，保存失败后可以带着原来的修改重试。
- 只在播放保护页可见时刷新列表，应用图标就绪后单独更新。白名单保存期间避免重复提交或误关窗口。
- 更新下载进度按阶段和整数百分比刷新，减少重复绘制。托盘菜单打开时重新读取系统高对比度设置。

升级提示：建议沿用原安装目录。如果安装目录中的 ScreenOffTray.exe 已丢失，安装器可能无法识别较新版本。请先核对已安装版本，避免用旧包覆盖。

## English

- Reduce timer checks while the display is on and skip redundant media queries when playback status is clear. This reduces background CPU and memory use while preserving the polling rate during display-off, wake and recovery.
- Settings distinguishes the active display-off timeout from unsaved changes. Edits survive background refreshes and remain available for retry if saving fails.
- Refresh playback lists only while the Playback protection page is visible. App icons update individually as they load. Pending allowlist changes are protected against duplicate submissions and accidental window closure.
- Refresh download progress when the stage or whole percentage changes. The tray menu checks the system high contrast setting each time it opens.

Upgrade note: Keep the existing installation folder to preserve settings. If ScreenOffTray.exe is missing, setup may not detect a newer installation. Check the installed version before proceeding to avoid a downgrade.

---

# ScreenOffTray 0.3.5

## 简体中文

- 安装程序全面升级为三步磨砂卡片界面（安装 / 进度 / 完成与异常），优化了三页排版与底部留白，启动即请求管理员权限，首屏绘制完成后居中显示以消除空白期。
- 安装前自动检测旧程序运行状态并给出清晰中文提示；静默安装异常时自动从安装日志提取真实中文原因并提供「查看日志」入口；装完通过桌面资源管理器令牌降权，以普通用户权限启动托盘。
- 覆盖升级支持自由更改安装目录（自动同步驱动文件、更新自启路径并按白名单清理旧目录程序文件；应用内静默更新保持原目录并加固配置文件只读锁）。
- 「关于」页的「数据与帮助」新增项目主页入口，可直接打开 GitHub 仓库。
- 修复静音读数过期时可能丢失已恢复的白名单音源；自动关屏在最终提交前再复核一次播放保护。

## English

- Setup is redesigned as a three-step frosted-card wizard (install, progress, completion/error) with balanced spacing, upfront UAC elevation, and off-screen pre-render to eliminate initial blank flashes.
- Preflight checks detect a running ScreenOffTray instance before setup starts; failures extract readable error details from the setup log with a direct View Log button; after installation, the tray app launches de-elevated as the standard desktop user.
- Interactive upgrades can now choose a new installation folder (copying driver files, updating the matching startup entry, and cleaning allowlisted files from the previous folder), while in-app silent updates keep the registered folder and lock `installer.exe.config`.
- About adds a project homepage entry under Data and help that opens the GitHub repository.
- Keep resumed allowlisted audio visible when silence readings expire, and recheck playback protection right before committing an automatic display-off.

---

# ScreenOffTray 0.3.4

## 简体中文

- 右键托盘时，设置打开和关闭都使用同一套菜单，播放程序保持可见。修复偶尔弹出空白窗口的问题，并加快托盘菜单和设置页打开速度。
- 白名单程序持续确认无声约 5 秒后，重新开始完整的空闲倒计时。短暂无声或音频状态暂时读不到时，继续保留播放保护。
- 源码加入新版安装界面预览模板（[#36](https://github.com/shilefumaoqu/ScreenOffTray/pull/36)）。本版安装包沿用现有的安装向导与升级流程。

## English

- Right-clicking the tray icon shows the same menu whether Settings is open or closed, with playing apps visible. Fixed an occasional blank popup and improved tray menu and Settings opening times.
- After about five seconds of confirmed silence across allowlisted apps, the full idle timer starts again. Short pauses and temporary gaps in audio readings keep playback protection active.
- The source includes a preview template for the redesigned installer ([#36](https://github.com/shilefumaoqu/ScreenOffTray/pull/36)). This release uses the existing setup wizard and upgrade flow.

---

# ScreenOffTray 0.3.3

## 简体中文

- 「常规」页在关闭自动检查更新后收起空闲下载选项，重新开启时保留原来的选择。
- 「外观」页用窗口缩略图展示四种风格，并标出跟随系统时正在使用的风格。
- 修复「关于」页检查更新时卡片跳动、部分键盘焦点框被裁切的问题。系统启用减弱动画时，按钮和主题卡片保持原位。

## English

- General folds away idle downloads when automatic checks are off and remembers the selection when checks are turned back on.
- Appearance shows four window previews and marks the theme currently in use when following the system.
- About keeps the cards steady during update checks. Keyboard focus rings stay visible, and buttons and theme previews stay in place when reduced motion is enabled.

---

# ScreenOffTray 0.3.2

## 简体中文

- **设置与托盘。** 四页设置保留 Windows 原生磨砂玻璃。右键托盘打开菜单，点击外部收起。状态会同步，长文字可换行，加入白名单时显示对应应用图标。
- **关于与更新日志。** 左边是「更新日志」，最右边是「检查更新」。展开或收起版本历史时，顶部卡片和按钮保持原位。更新日志可离线查看。
- **可选的空闲下载。** 保留自动检查和新版本通知。空闲自动下载默认关闭，可在设置中开启；下载并校验后，由用户确认安装。
- **关屏与安装。** 设置窗口在前台也可关屏。修复了显示恢复后设置只剩毛玻璃背景的问题。首次安装可选目录，升级沿用已安装目录。

## English

- **Settings and tray.** Four settings pages retain the native Windows frosted backdrop. Right-click the tray icon to open the menu, and click outside to dismiss it. The menu tracks runtime status, wraps long text and shows the app icon for the allowlist action.
- **About and changelog.** Changelog is to the left of Check for updates. The header and its buttons stay in place when the offline version history expands or collapses.
- **Optional idle downloads.** Automatic checks and new-version notices are available. Idle downloads are off by default. After download and verification, users confirm installation.
- **Screen-off and setup.** Settings can stay in the foreground during screen-off. Settings refreshes its web view after display recovery to address blank content. First-time setup offers an installation location, and upgrades reuse it.

---

# ScreenOffTray 0.3.1

## 简体中文

- **唤醒后窗口回位。** 原实体屏布局核验通过后，程序把仍在运行的窗口放回原屏幕、位置和大小，并尽量恢复最大化状态。用户唤醒后开始操作时，尚未执行的回位会取消，已经移动的窗口位置会保留。
- **显示切换后能继续。** 远程或其他虚拟屏接管期间暂停关屏。实体屏重新出现后，程序只读复检当前布局。核验通过后重新开始空闲计时，手动暂停继续生效。Windows 暂时查不到显示状态时会在限定时间内重试。
- **需要时才补分辨率。** 正常显示检查自动进行。单屏确实缺少所需虚拟分辨率时才显示「一键准备」。对可写配置补齐模式后，程序会自动复检。受保护的配置由配置所有者处理。
- **可从 0.3.0 软件内升级。** 在「关于 → 检查更新」下载并校验安装包，再点击「保存并重启更新」。普通升级保留设置并复用现有可用驱动。

实机验证覆盖单屏只读预检和虚拟模式读取。隔离测试覆盖缺模式写入、驱动重载和窗口回位的输入保护。本轮跳过了实机双屏窗口回位。详见 [PR #26](https://github.com/shilefumaoqu/ScreenOffTray/pull/26) 和 [验证记录](support/docs/版本验证.md)。

## English

- **Restore windows after wake.** After the original physical layout is verified, ScreenOffTray returns existing windows to their original displays, positions and sizes, including supported maximized windows. New user input cancels moves that have not started, and manually moved windows stay where the user left them.
- **Resume after display changes.** Screen-off pauses while a remote or virtual output owns the desktop. The app verifies the returning physical layout read-only before restarting the idle timer. A manual pause remains in effect. Transient Windows display query failures receive bounded retries.
- **Add missing resolutions on demand.** Routine checks run automatically. A verified single-display setup shows Prepare only when the required virtual resolution is missing. The app rechecks after the resolution is added to a writable configuration. Protected configurations remain under their owner’s control.
- **Update from 0.3.0 in the app.** Open About → Check for updates. Download and verify the installer, then choose Save and restart to update. Routine upgrades retain settings and reuse a working driver.

Live checks covered single-display preflight and read-only virtual mode enumeration. Isolated fixtures covered missing-mode writes, device reload and cancellation of pending window moves. Live dual-display window restoration was skipped. See [PR #26](https://github.com/shilefumaoqu/ScreenOffTray/pull/26) and the [validation notes](support/docs/版本验证.md).

---

# ScreenOffTray 0.3.0

- 通过核验的多块独立扩展屏可一起定时或手动关屏。唤醒后优先恢复原布局。拔掉部分原屏时，连续两次确认同一组剩余原屏稳定至少两秒后结束恢复，并保留完整布局记录。
- 符合条件的新单屏配置可自动准备。需要补充虚拟模式时仍会请用户确认。独立扩展屏通过只读预检后即可使用。远程或未知输出出现时暂停，原屏稳定恢复后重新计时。
- 原屏恢复后，即使漏收唤醒键的松开事件，设置也能解除等待。首次实体输入仍只亮屏。左下和右侧的显示检查入口同步启用。
- 支持较大的 Windows 显示查询，减少重复查询和分配。可键入空闲分钟数，双击托盘图标打开设置。普通升级保留设置并复用已有驱动。

Validated extended displays can turn off together and return to their original layout on wake. When a display is unplugged, the recovery guard confirms the same surviving original displays for at least two seconds and retains the full snapshot. Supported single-display setups can prepare automatically. The first input still wakes the display, and both Settings check buttons share the same availability. See the [validation notes](support/docs/版本验证.md) for the tested configurations.

---

# ScreenOffTray 0.2.12

- 修复 0.2.11 在 Windows 补齐目标显示模式之前就取消关屏的问题。恢复守护仍优先使用切屏后核实的恢复凭据。
- 普通升级核对旧程序及恢复守护是否退出、安装文件是否正常。新版启动后检查驱动和显示条件，现有驱动和设置随升级保留。
- 更新提示明确区分文件是否已替换、程序是否已启动，以及关屏是否可用。

Fixed a screen-off regression caused by validating a mode Windows assigns only during the switch. Routine upgrades preserve the existing driver and settings, and the new version checks display readiness after launch. Update messages report installation, launch, and screen-off availability separately.

# ScreenOffTray 0.2.11

- 熄屏巡检遇到读取异常时，约 5 秒后补查。只有核实仍是本次关屏占用的显示布局，才重新允许实体键鼠唤醒。
- 恢复守护优先使用已发布的精确回读凭据。精确凭据失配时保留当前显示布局。
- 退出远程或虚拟显示场景后，原实体屏通过稳定性复检才在托盘提示恢复并重新计时。已设置的手动暂停继续生效。

If a screen-off health check fails, ScreenOffTray performs a bounded recheck so physical wake can recover. The recovery watchdog honors the verified layout, and the tray only announces recovery after the original physical display is stable and verified.

# ScreenOffTray 0.2.10

- 已完成显示准备的用户，在关屏、唤醒或远程屏切换导致显示场景变化时，只在托盘显示状态和通知；不再自动打开完整设置窗口。
- 原显示场景恢复并通过稳定性核验后，关屏自动重新启用，空闲计时重新开始。首次准备、旧设置迁移和设置读取失败仍保留必要的引导窗口。
- 安全门禁、实体输入恢复、关屏、显示适配、驱动和播放保护规则未修改。
- After initial display preparation, screen-off, wake and remote-display transitions report through the tray without opening the full Settings window. The original scene still revalidates and restarts timing automatically. Required first-setup and migration guidance remains.

安装包 SHA256：`7B3DBD0FB265DA70EC554855F63864E3E7C02B3D9141A43F44F2E586A31E45CF`。已验证解包内容、程序版本和驱动哈希。

# ScreenOffTray 0.2.9 / Candidate baseline

- 关屏门禁跟随已准备的显示场景。出现额外活动输出、显示配置变化或读数不明时，暂停自动、快捷键和意外重关。恢复原场景并通过稳定性复检后重新开始空闲计时，保留手动暂停。
- Screen-off is suspended outside the prepared display scene. Once the original scene is stable and verified again, the idle timer restarts. Manual pause stays in effect.

# ScreenOffTray 0.2.8

- 改进快捷键稳定性。设置窗口留在后台时仍可用，关屏请求被拦下时提示原因。
- 托盘设置可在关屏和恢复期间打开。关屏后定期只读复查，确认实体屏意外恢复输出时保留提示窗。安全恢复后满 30 秒无人操作，且通过安全检查，才尝试重新关屏一次。
- Improved hotkey reliability and access to Settings during screen-off and recovery. An unexpected display output notice stays open, and a safe retry can follow 30 seconds without physical input.
- 单实体屏实机候选通过实体快捷键、关屏状态下设置窗口呈现、意外亮屏提示及自动重关验证。见[验证记录](support/docs/版本验证.md)。

# ScreenOffTray 0.2.7

- Rust 接管 Windows 播放器状态读取。音频轮询仍为 5 秒，播放保护、暂停过滤和读取失败后的音频判断沿用原规则。
- 使用安装包同一份 DLL 做五分钟隔离测量。28 个样本均低于 20 MB 私有驻留，峰值 19.16 MB。正式后台占用和实机升级仍待验收。
- 0.2.6 可从“关于 → 检查更新”下载安装。升级和程序回退使用既有驱动的只读核验，保留设置。

Rust now reads Windows media session states. The five-second poll interval, playback protection, pause filtering, and audio fallback remain in place. A five-minute isolated run using the packaged DLL stayed below 20 MB of private resident memory across 28 samples, peaking at 19.16 MB. The installed background process and live upgrade have yet to be verified. Version 0.2.6 can upgrade from About → Check for updates.

# ScreenOffTray 0.2.6

新增应用内更新：在“关于”页下载新版，显示进度并支持取消、重试和手动下载。软件核对官方 Release 的精确安装包名称、HTTPS 地址、大小与 SHA256，校验后由用户点击“保存并重启更新”，保存当前设置草稿、正常退出，再请求 Windows 安装权限。没有常驻更新服务。

更新入口仅支持已登记安装，只读核验并复用原有驱动，不转入首次驱动安装；不会强杀产品或其他软件，也不会自动重启 Windows。安装失败只在旧版本文件完整一致时重开旧版。失效缓存包可重新检查下载，安全退出超时会明确提示恢复方法。

**从 0.2.5 及更早版本升级到 0.2.6，仍需手动下载安装一次；应用内更新用于之后的新版本。** 保留原生玻璃、主题、设置路径、AppId、AssemblyVersion、关屏与恢复规则。旧版本继续独立保留。

已完成隔离下载与控制器用例、中英文 UI 协议检查、实际 GitHub 下载与哈希校验及代码审查。未覆盖安装本机正式程序，真实 UAC、文件替换与安装后完整运行未计作通过；见 [版本验证](support/docs/版本验证.md)。

Adds in-app updates with download progress, cancellation, retry and manual fallback. Official Release asset names, HTTPS URLs, size and SHA256 are verified. “Save and restart to update” explicitly saves the current settings draft, exits normally and asks Windows for installation approval. No resident update service is added.

The update path requires a registered installation and reuses its driver after read-only verification. It cannot enter first-time driver installation, force-close applications or automatically reboot Windows. Failures restart the old version only when its files still match. Rejected cached packages allow a fresh check; safe-exit timeouts explain manual recovery.

**Users on 0.2.5 or earlier must manually install 0.2.6 once to gain the updater for future versions.** Native glass, themes, settings paths, AppId, AssemblyVersion and display-off/recovery rules are preserved. Previous releases remain available. Isolated tests, actual GitHub download/hash checks and code review were completed; real UAC, file replacement and post-install operation were not tested on the host.

---

# ScreenOffTray 0.2.5

提高文件、界面、安装器和公开 Release 版本到 0.2.5，解决已运行本地 0.2.4 的用户无法通过同版本号发现后续玻璃修复的问题。更新检查仍比较版本，不把同号包误认为更新；现有 0.2.4 可发现独立 0.2.5 并打开安装包下载。

沿用已通过审查与实拍的原生 Desktop Acrylic、主题和界面；玻璃及业务运行逻辑没有新增改动。AppId、AssemblyVersion、设置路径、驱动、显示准备、关屏、输入恢复及播放保护保持不变。保留 0.2.4 及历史包，不自动覆盖安装。

This patch advances the file, UI, installer and public Release versions to 0.2.5. Users already running a local 0.2.4 build can now discover the later glass fix as a strictly newer version and open its Setup download. The update checker continues comparing versions; it does not treat a same-version package as an update.

The reviewed and photographed Desktop Acrylic implementation is unchanged. AppId, AssemblyVersion, settings paths, drivers, display preparation, display-off, input recovery and playback protection remain unchanged. Version 0.2.4 and older packages stay independent. No automatic installation is performed.

---

# ScreenOffTray 0.2.4

设置窗口接入真正的 Windows Desktop Acrylic 背景模糊，替代接近实色的表面。保持同一浅色窗口，在外部蓝、橙背景上完成真实桌面实拍：色调随背景变化，背后的文字和黑白纹理明显柔化，窗口自己的文字保持清楚。保留跟随系统／浅色／深色、Pane 风格控件与高光，不包含参考壁纸。系统不支持原生材质、关闭透明效果或高对比度时明确回退实色，不将其算作玻璃通过。

79 项隔离检查通过，并补齐 DPI 裁切时序与窗口关闭处理。驱动、显示准备、关屏、输入恢复、播放保护、快捷键和设置格式未改。应用更新仍是打开可信 Setup 下载，不自动覆盖安装。本机未安装该候选。实拍和验证边界见 [原生玻璃验证](support/docs/原生玻璃验证.md)。原生 Acrylic 参数由 Windows 决定，与 Pane 自定义合成并非逐像素一致；深色双背景、跨 DPI 实机与 Windows 10 回退呈现尚未实机复验。历史版本保持独立。

Settings now uses real Windows Desktop Acrylic blur instead of a near-opaque surface. The same Light window was moved across separate blue and orange desktop backgrounds: tint changes, underlying text and black/white edges soften, and foreground text remains clear. System / Light / Dark, Pane-inspired controls and highlights remain; no reference wallpaper is included. Unsupported systems, disabled transparency and high contrast use an explicitly solid fallback, which is not counted as glass acceptance.

Seventy-nine isolated checks passed, including deferred DPI clipping. Drivers, display preparation, display-off, input recovery, playback protection, hotkeys and settings formats are unchanged. Updating opens a trusted Setup download and never installs automatically. This candidate was not installed on the build machine. See [validation scope](support/docs/原生玻璃验证.md) for actual photographs and limitations. Windows controls the Acrylic parameters; this is not pixel-identical to Pane's custom compositor. Dark dual-background, real cross-DPI and Windows 10 fallback presentation remain unverified. Previous releases stay independent.

---
# ScreenOffTray 0.2.3

本版修复两个设置问题。发现稳定新版本后，“检查更新”按钮会明确变为“下载安装包”，优先打开同一 GitHub Release 中名称和 URL 均已核验的 Setup；仍不会自动下载、安装或退出。外观改为 Pane 的“跟随系统／浅色／深色”，暖白不再作为产品主题；旧 `geometry`、`warm` 自动迁移为浅色，旧 `black` 迁移为深色。驱动、显示准备、关屏、输入恢复、播放保护和快捷键规则未修改。`v0.2.2`、`v0.2.1`、`v0.2.0` 与历史安装包保持独立。

This release fixes two Settings issues. When a stable update is found, Check for updates now becomes Download installer and opens the exact matching GitHub Setup asset after URL validation; the app still does not download, install or exit automatically. Appearance now follows Pane's Use system theme / Light / Dark choices. Warm white is no longer a product theme; legacy geometry and warm values migrate to Light, while legacy black maps to Dark. Drivers, display preparation, display-off, input recovery, playback protection and hotkey rules are unchanged. Releases remain independent.

---

# ScreenOffTray 0.2.2

本版修复从源码重新打包时的兼容问题：Windows PowerShell 5.1 现在显式按 UTF-8 读取工程文件，避免中文资源路径被系统 ANSI 编码误读；解包验证工具固定到已核验的 innounp 2.71.3 GitHub 附件和 SHA256，解决上游同名附件替换造成的冷下载失败。已使用根目录默认入口、全新依赖缓存完成三工程构建和最终 14 个产品文件解包比对。运行逻辑、驱动、显示准备、关屏、输入恢复和播放保护均与 0.2.1 相同。`v0.2.1`、`v0.2.0`、`v0.1.9` 与历史安装包保持独立。

This release fixes source-build compatibility. Windows PowerShell 5.1 now reads project files explicitly as UTF-8, preventing Chinese resource paths from being misread under the system ANSI code page. The extraction verifier is pinned to the verified innounp 2.71.3 GitHub asset and SHA256, resolving a cold-download failure caused when upstream replaced a same-named asset. The root default entry built all three projects with a fresh dependency cache and verified all 14 extracted product files. Runtime logic, drivers, display preparation, display-off, input recovery and playback protection are unchanged from 0.2.1. Releases remain independent.

---

# ScreenOffTray 0.2.1

设置界面保留 Pane 风格的三页布局，移除误照搬的橙蓝绿黄几何壁纸，也删除窗口外围的演示底图、外边距和投影；只保留磨砂玻璃窗口本体与圆角透明边。顶层窗口、侧栏和页脚改用不透明雾面材质，消除 WPF 透明窗口在部分显卡上的内容重影，卡片仍保留窗口内部的轻微层次。外观选项调整为浅色、暖白、黑色，默认浅色。安装向导同步采用 Inno Setup 7.1.0 的现代动态向导、浅/深色雾面背景、玻璃卡片和双层月亮标识，并保留系统原生高 DPI、键盘及升级核验流程。显示准备、关屏、输入恢复、播放保护、白名单、快捷键、语言和开机启动逻辑未改。`v0.2.0`、`v0.1.9` 与历史安装包保持独立。

Settings keeps the three-page Pane-inspired layout while removing the sampled orange, blue, green and yellow geometry wallpaper. It also removes the display-only backdrop, outer margin and shadow, leaving only the rounded frosted-glass window itself. Opaque misted surfaces are used for the top-level window, sidebar and footer to eliminate transparent-window ghosting on affected GPUs while cards keep their internal depth. Its appearances are now Light, Warm white and Black, with Light as the default. Setup uses Inno Setup 7.1.0's modern dynamic wizard with matching light and dark misted backgrounds, glass cards and the layered-moon mark while retaining native high-DPI, keyboard and upgrade-verification behavior. Display preparation, display-off, input recovery, playback protection, allowlist, hotkey, language and startup logic are unchanged. `v0.2.0`, `v0.1.9` and older releases remain independent.

---

# ScreenOffTray 0.2.0

设置界面迁移为独立的 WPF 进程，采用 Pane 风格的三页布局与几何、暖白、黑色三种外观，默认几何。保留原有显示准备、关屏、输入恢复、播放保护、白名单、快捷键、语言和开机启动流程；设置主题随其他设置一起持久化。旧版 `v0.1.9` 与历史安装包保持独立。

Settings now runs in a separate WPF process with three Pane-styled pages and Geometry, Warm white and Black appearances. Existing display preparation, display-off, input recovery, playback protection, allowlist, hotkey, language and startup behavior is retained. The selected appearance is saved with the other settings; older releases remain available.

---

# 0.1.9.13 本地候选 / Local candidate

每次“一键准备”重新识别当前屏幕，仅对已核实的独立 MttVDD 按需匹配缩放；已一致不重复写入。调整完成后再开始原有只读稳定验证，失败沿用原布局恢复责任。设置窗口固定 7:5，常规最小 980×700 逻辑像素，屏幕不足时收紧；保留薄荷色和静态猫。驱动、实体输入/关屏/恢复决策及设置字段不变，无新增运行依赖。验证与交付记录见 `docs/0.1.9.13-接入与交付.md`；本地候选不等于已安装或公开发布。

Every explicit preparation rechecks current displays and matches only the verified independent MttVDD scale when needed. Matching values are not rewritten. Adjustment finishes before the existing read-only settling check; failures retain original-layout recovery ownership. Settings keeps a 7:5 client ratio, normally at least 980×700 logical pixels, bounded by the monitor work area. Mint colors and static cats remain. Driver, input/display/recovery rules and setting fields are unchanged, with no new runtime dependency. This is a local candidate, not an installed or public release.

# 0.1.9.10 本地候选 / Local candidate

音频端点只初始化枚举一次，后续沿用通知更新会话列表；读取周期和播放保护行为不变。升级新增只读驱动核验，保留现有设备与设置。本版已完成两小时隔离观察、专门审查与安装包解包核验；20 MB 目标未达，显示查询未全程通过，实际升级仍未执行；不代表已发布或已安装。

Audio sessions are initialized once and maintained through notifications. Polling and playback decisions are preserved. Application upgrades verify existing drivers without reinstalling them. The isolated resource run, code review and package extraction are complete; the 20 MB target was not met and display queries did not all succeed. This is not a public release or installed acceptance result.

# ScreenOffTray 0.1.9.5 · 本地候选 / Local candidate

设置窗口按确认参考图采用薄荷渐变头部、静态小猫、睡眠小猫与书本台灯场景、等高圆角卡片、分组图标和页脚花纹。插画从参考图裁成透明资源，所有控件仍可操作。保留现有双栏、窄窗堆叠、固定页脚、播放保护、快捷键和全部设置项；状态“检查”在就绪后仍可使用。驱动、播放判断、显示准备和关屏/输入决策均未改变。

Settings now follows the approved reference with a mint gradient header, static cats, a books-and-lamp scene, equal-height rounded cards, section icons and footer botanicals. Reference artwork is embedded as transparent resources while every control stays interactive. Existing two-column, narrow stacking, fixed footer, playback protection, shortcut and all settings remain. Driver, playback, preparation and display/input decisions are unchanged.

历史候选 0.1.9.4：

按用户的内存取舍，将设置页小猫改为已有预览的静态坐姿。保留布局和薄荷色；移除动画计时器、动作图加载、鼠标/键盘摸猫交互及缩放时的动画暂停接线。只内嵌一张静态图。驱动、播放判断、显示准备和关屏/输入决策均未改变。本候选不自动覆盖安装或上传 GitHub。

Settings now uses the existing neutral-pose preview as a static cat. The layout and mint theme remain. Animation timers, sprite-sheet loading, petting input and animation resize hooks are removed. Only one static image is embedded. Driver, playback decisions, preparation and display/input logic are unchanged. No automatic installation or GitHub upload is performed.

历史发行说明：

# ScreenOffTray v0.1.9 · 预发布 / Pre-release

相对公开的0.1.4，本版加入音频白名单播放保护、单行名单管理、独立薄荷设置窗口、首次显示准备引导及可互动猫猫。

- 右键保留小菜单；设置按C稿分为基本设置和播放保护，窄工作区改为单列。
- 猫猫会伸懒腰、舔爪、歪头、轻拍，点击避免紧邻重复，空闲时偶尔动作；最小化或隐藏后停播。
- 软件图标读取实际可执行文件。分钟输入、缩放和长内容滚动得到定向修正。
- 名单内软件播放音频时保护，默认连续无实体输入60分钟后不再阻挡关屏；静音视频不在保证内。
- 升级前请从托盘正常退出，安装器保留设置。更新源仍留空，不自动下载安装。
- 驱动及已验收关屏、3秒保护、首次输入消费逻辑未因本轮UI接入修改。

相对0.1.8，安装包5.22 MiB，展开产品文件3.35 MiB；体积增长来自内嵌猫动作素材。

定向原生UI和动画检查、专门代码审查、干净构建及最终解包核验已执行。可见设置关闭曾偶发超时，后续旧二进制及当前源码复验正常，**根因仍未定位，不能宣称已消除**。本版未做干净系统安装或长期运行验证；未重跑已验收关屏矩阵。实体多屏、远程虚拟屏准备及混合显卡自动独显直连仍有限制。详见[验证说明](support/docs/版本验证.md)。

Compared with public 0.1.4, this pre-release adds audio allowlist playback protection, compact list management, a separate mint Settings window, first-run display preparation and an interactive cat. C-layout columns stack on narrow workspaces. The cat varies click responses and occasional idle actions; hidden/minimized windows stop animation.

Exit the old version normally before upgrading; settings are retained. The update source is still blank. The UI integration does not change the driver or accepted display/input decisions. The installer is 5.22 MiB and its product payload is 3.35 MiB.

Targeted UI/animation checks, dedicated code review, clean build and extracted-package verification were completed. A visible Settings close probe previously timed out; subsequent checks passed, but the cause remains unknown. Clean-system installation, long-term stability, physical DPI switching and all hardware configurations are not verified. This remains a pre-release.
