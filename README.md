<div align="center">
  <img src="support/docs/images/guide/v0.3.2/logo.png" width="72" height="72" alt="ScreenOffTray 标志">
  <h1>ScreenOffTray</h1>
  <p><strong>关掉显示器，让后台任务继续。</strong></p>
  <p>Windows 托盘关屏工具：用快捷键或空闲计时关屏，让下载、计算等任务继续运行。</p>
  <p>正式版 <a href="https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.6">v0.3.6</a>（2026-12-22） · Windows 10 22H2 / Windows 11 x64 · .NET Framework 4.8 · <a href="LICENSE">MIT</a></p>
  <p><a href="https://github.com/shilefumaoqu/ScreenOffTray/releases/download/v0.3.6/ScreenOffTray-0.3.6-Setup-x64.exe"><img src="support/docs/images/guide/v0.3.2/download.png" width="219" height="44" alt="下载 ScreenOffTray v0.3.6 Windows x64 安装包"></a></p>
  <p>简体中文 · <a href="README_EN.md">English</a></p>
  <p><a href="#features">界面预览</a> · <a href="#quick-start">安装与升级</a> · <a href="#settings">配置说明</a> · <a href="#version-notes">更新日志</a> · <a href="#repo-map">目录说明</a></p>
</div>

<p align="center"><a href="support/docs/images/guide/v0.3.2/general-full-v032.png"><img src="support/docs/images/guide/v0.3.2/hero.png" width="1070" alt="ScreenOffTray 常规设置界面"></a></p>

<a id="features"></a>

## 界面预览

<table>
  <tr>
    <td width="50%" valign="top">
      <p><strong>空闲关屏</strong></p>
      <a href="support/docs/images/guide/v0.3.2/general-full-v032.png"><img src="support/docs/images/guide/v0.3.2/grid/idle.png" alt="常规设置中的空闲关屏时间"></a>
      <p>默认空闲 10 分钟关屏；图中调整为 11 分钟。</p>
    </td>
    <td width="50%" valign="top">
      <p><strong>播放保护</strong></p>
      <a href="support/docs/images/guide/v0.3.2/playback-full-v032.png"><img src="support/docs/images/guide/v0.3.2/grid/playback.png" alt="播放保护的 60 分钟上限"></a>
      <p>名单里的程序播放音频时暂缓自动关屏，默认保护上限 60 分钟。</p>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <p><strong>快捷键关屏</strong></p>
      <a href="support/docs/images/guide/v0.3.2/general-full-v032.png"><img src="support/docs/images/guide/v0.3.2/grid/shortcut.png" alt="常规设置中的关屏快捷键 Ctrl+Alt+F10"></a>
      <p>按 Ctrl+Alt+F10 立即关屏；快捷键可修改。</p>
    </td>
    <td width="50%" valign="top">
      <p><strong>按键亮屏</strong></p>
      <a href="support/docs/images/guide/v0.3.2/about-full-v032.png"><img src="support/docs/images/guide/v0.3.2/grid/wake.png" alt="关于页的防误触和按键亮屏说明"></a>
      <p>保护期后，第一次实体按键或鼠标点击只负责亮屏。<a href="#wake-up">了解限制</a></p>
    </td>
  </tr>
</table>

截图来自 v0.3.2 的实际设置窗口，使用隔离演示数据。「按键亮屏」图是关于页的说明，不是实机关屏证据。设置共有常规、播放保护、外观、关于四页。[实际色彩与桌面毛玻璃实拍及验证边界](support/docs/原生玻璃验证.md)。

<a id="quick-start"></a>

## 安装与升级

支持单块实体屏，以及通过只读显示检查的多块独立扩展屏，唤醒时优先恢复原布局。[显示配置与已知限制](support/docs/验证与限制.md)。程序不会锁屏、睡眠、休眠或关闭电脑。

1. [下载 v0.3.6 Windows x64 安装包](https://github.com/shilefumaoqu/ScreenOffTray/releases/download/v0.3.6/ScreenOffTray-0.3.6-Setup-x64.exe)，运行并确认管理员权限。安装包可离线使用，不下载 .NET Framework 4.8；首次安装可选择目录。
2. 首次安装结束时选「完成并配置」。程序自动检查关屏和恢复布局；仅在单屏确认缺少所需虚拟分辨率时提示「一键准备」，准备后自动复检。无法核验时会说明原因，关屏保持暂停。
3. 从托盘打开设置，按需调整后点击「保存」。按 `Ctrl+Alt+F10` 或选择托盘菜单的「立即关屏」可手动关屏。关闭设置窗口后后台继续运行；从托盘菜单选择「退出」可退出程序。

插拔显示器或更改分辨率、方向、缩放后，程序等待显示稳定并重新进行只读检查，通过后重新计时；手动暂停继续生效。

- **v0.2.6–v0.3.1**：在「关于 → 检查更新」下载，校验后点击「保存并重启更新」。
- **v0.2.5 及更早**：下载安装包，先从托盘正常退出旧版，再运行安装程序。

升级沿用原目录并保留设置，安装器拒绝覆盖运行中的程序。日常使用无需管理员权限；安装器和主程序目前未签名，虚拟显示驱动保留上游签名。

**用户数据。** 关屏时间、快捷键、外观和播放白名单保存在 `%LOCALAPPDATA%\ScreenOffTray` 子目录里的 `user.config`。日志和显示恢复快照位于 `%LOCALAPPDATA%\ScreenOffTray\运行记录`。手动升级时，请保留 `user.config` 及其所在目录。

<a id="settings"></a>

## 配置说明

右键托盘图标打开设置。普通设置点击「保存」生效，关闭窗口或点击「取消」会放弃普通草稿；设置窗口打开时仍可能自动关屏，可在托盘菜单暂停或恢复。

- **常规**：设置空闲分钟数及快捷键，默认分别为 10 分钟和 `Ctrl+Alt+F10`；还可设置开机启动和更新选项。
- **播放保护**：添加播放程序后，该程序播放音频时暂缓自动关屏。名单增删立即保存，按程序完整路径匹配。保护上限默认 60 分钟，从上次实体输入起算，也可关闭；到期后仍须满足普通空闲条件。手动关屏不受保护限制。
- **外观**：选择跟随系统、浅色或深色，以及玻璃或实色材质；可切换简体中文和 English。普通设置随「保存」应用。
- **关于**：查看防误触说明、离线更新日志及检查更新。

白名单程序都停止播放或连续确认无声约 5 秒后，重新计满空闲时间。短暂无声或音频状态暂时读不到时，继续保持播放保护。未加入名单的程序、静音视频或系统保亮请求本身不阻挡自动关屏；播放器暂停状态并非都能识别，新安装的名单为空。程序不会撤销其他应用的系统请求。

<a id="wake-up"></a>

### 如何亮屏

关屏后等待 3 秒保护期，先松开仍按住的键或鼠标按钮，再按一次实体键盘或鼠标按钮。第一次按下与松开只负责亮屏，下一次输入才正常传给软件。鼠标移动、滚轮和 Windows 标记为注入的模拟输入不会唤醒；未标记的内核虚拟 HID 不在识别保证内。需要保护桌面隐私时，请使用 Windows 锁屏。

程序使用虚拟显示驱动维持桌面运行；部分混合显卡电脑的独显直连自动切换影响仍未验证。详见[验证与限制](support/docs/验证与限制.md)，隔离截图不代表实机长期稳定性。

<a id="version-notes"></a>

## 更新日志

### v0.3.6（2026-12-22）

- 减少亮屏待机检查和重复的媒体查询，降低后台 CPU 和内存开销。关屏、唤醒和恢复期间保留原有检查频率。
- 设置窗口分开显示生效的关屏时间和未保存的修改。后台刷新或保存失败时，保留正在编辑的内容。
- 播放保护列表只在该页可见时刷新。保存白名单期间避免重复提交或误关窗口。

[本版完整说明](https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.6)

### v0.3.5

- 安装程序改用磨砂卡片界面：安装、进度和完成三步共用一套样式，浅色磨砂与原生圆角保留。
- 「关于」页的「数据与帮助」新增项目主页入口。
- 修复静音读数过期时可能丢失已恢复的白名单音源；自动关屏提交前再复核一次播放保护。

[本版完整说明](https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.5)

### v0.3.4

- 设置打开和关闭时，托盘右键菜单使用相同布局，播放程序保持可见。修复偶尔出现的空白窗口，并加快打开托盘菜单和设置页。
- 白名单程序连续确认无声约 5 秒后，重新开始完整的空闲倒计时。
- 源码加入新版安装界面预览模板。正式安装包继续使用现有的安装和升级流程。

[本版完整说明](https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.4)

### v0.3.3

- 常规页的闲时自动下载选项更紧凑，说明文字更清楚；外观预览随当前主题和材质变化。
- 关于页更新日志保留清楚的键盘焦点，并尊重系统减弱动画设置。
- 本版基于已合并 PR #33。界面截图仍来自 v0.3.2 实际设置窗口。

[本版完整说明](https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.3) · [历史版本](https://github.com/shilefumaoqu/ScreenOffTray/releases) · [反馈问题](https://github.com/shilefumaoqu/ScreenOffTray/issues)

### v0.3.2

- 设置改为四页，设置窗口在前台时也可关屏；托盘菜单可查看状态、调整时长及暂停或恢复自动关屏。
- 关于页支持离线查看更新日志；空闲自动下载默认关闭，开启后下载并校验仍需确认安装。
- 首次安装可选目录，升级沿用原目录；修复显示恢复后设置内容空白的问题。

自动检查更新默认开启。软件内下载要求官方 Release 的精确安装包名称、HTTPS 地址、长度和 SHA256；缺少校验信息时仅提供手动下载。更新不会强杀进程、自动重启 Windows 或通过更新入口安装驱动；安全退出超时或安装未完成时会说明恢复步骤。

[本版完整说明](https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.2) · [历史版本](https://github.com/shilefumaoqu/ScreenOffTray/releases) · [反馈问题](https://github.com/shilefumaoqu/ScreenOffTray/issues)

<a id="repo-map"></a>

## 文件和目录

| 名称 | 用途 |
| --- | --- |
| [app_main/](app_main/) | 托盘功能和设置界面。 |
| [app_request/](app_request/) | 命令行入口和进程间通信。 |
| [app_tools/](app_tools/) | 共用的 Windows 工具。 |
| [support/](support/) | 文档、资源、第三方组件和打包脚本。 |
| [tests/](tests/) | 测试代码和测试工具。 |
| [README.md](README.md) | 中文项目说明。 |
| [README_EN.md](README_EN.md) | 英文项目说明。 |
| [RELEASE_NOTES.md](RELEASE_NOTES.md) | 各版本的更新说明。 |
| [LICENSE](LICENSE) | 项目的开源许可证。 |
| [.gitignore](.gitignore) | Git 默认忽略的文件和目录。 |
| [.gitattributes](.gitattributes) | Git 对文件的处理规则。 |

项目使用 .NET Framework 4.8 / C# 5，后台为 WinForms，设置窗口为独立 WPF 进程。[构建与验证](support/docs/构建与验证.md) · [版本验证](support/docs/版本验证.md) · [目录结构](support/docs/目录结构.md)。源码打包需要 PowerShell 7，入口是 [打包安装版.cmd](support/packaging/打包安装版.cmd)。

源码及自有资源采用 [MIT 许可](LICENSE)。虚拟显示驱动来自 [Virtual Display Driver 25.7.23](https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/tag/25.7.23)，保留原始签名及其 [MIT 许可](support/vendor/Licenses/Virtual-Display-Driver-MIT.txt)；安装包不含 VDD Control、DevCon 或音频驱动。反馈时请附系统版本、实体屏数量和错误原因，并先遮去日志中的个人路径及设备信息。
