<div align="center">
  <img src="support/docs/images/guide/v0.3.2/logo.png" width="72" height="72" alt="ScreenOffTray logo">
  <h1>ScreenOffTray</h1>
  <p><strong>Turn off your display while your work continues.</strong></p>
  <p>A Windows tray utility that turns off the display by shortcut or idle timer while downloads and other work keep running.</p>
  <p>Published release <a href="https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.6">v0.3.6</a> (2026-12-22) · Windows 10 22H2 / Windows 11 x64 · .NET Framework 4.8 · <a href="LICENSE">MIT</a></p>
  <p><a href="https://github.com/shilefumaoqu/ScreenOffTray/releases/download/v0.3.6/ScreenOffTray-0.3.6-Setup-x64.exe"><strong>Download ScreenOffTray v0.3.6 for Windows x64</strong></a></p>
  <p><a href="README.md">简体中文</a> · English</p>
  <p><a href="#features">Screenshots</a> · <a href="#quick-start">Install and upgrade</a> · <a href="#settings">Settings</a> · <a href="#version-notes">Changelog</a> · <a href="#repo-map">Repository guide</a></p>
</div>

<p align="center"><a href="support/docs/images/guide/v0.3.2/general-full-v032.png"><img src="support/docs/images/guide/v0.3.2/hero.png" width="1070" alt="ScreenOffTray General settings"></a></p>

<a id="features"></a>

## Screenshots

<table>
  <tr>
    <td width="50%" valign="top">
      <p><strong>Idle display-off</strong></p>
      <a href="support/docs/images/guide/v0.3.2/general-full-v032.png"><img src="support/docs/images/guide/v0.3.2/grid/idle.png" alt="Idle timeout in General settings"></a>
      <p>The default is 10 minutes; the image shows 11.</p>
    </td>
    <td width="50%" valign="top">
      <p><strong>Playback protection</strong></p>
      <a href="support/docs/images/guide/v0.3.2/playback-full-v032.png"><img src="support/docs/images/guide/v0.3.2/grid/playback.png" alt="Playback protection's 60-minute cap"></a>
      <p>Listed apps playing audio delay automatic display-off, up to 60 minutes by default.</p>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <p><strong>Shortcut</strong></p>
      <a href="support/docs/images/guide/v0.3.2/general-full-v032.png"><img src="support/docs/images/guide/v0.3.2/grid/shortcut.png" alt="Display-off shortcut Ctrl+Alt+F10 in General settings"></a>
      <p>Press Ctrl+Alt+F10 to turn off now; the shortcut can be changed.</p>
    </td>
    <td width="50%" valign="top">
      <p><strong>Wake by input</strong></p>
      <a href="support/docs/images/guide/v0.3.2/about-full-v032.png"><img src="support/docs/images/guide/v0.3.2/grid/wake.png" alt="About page explanation of wake input protection"></a>
      <p>After the guard period, the first physical key or mouse click only wakes the screen. <a href="#wake-up">See limits</a></p>
    </td>
  </tr>
</table>

These screenshots show the actual v0.3.2 Settings window with isolated demonstration data. The four-page screenshots show the Simplified Chinese interface. The wake image is an explanation from About, not evidence of a physical display turning off. The pages are General, Playback protection, Appearance and About. See [actual colors, desktop Acrylic photographs and validation limits](support/docs/原生玻璃验证.md).

<a id="quick-start"></a>

## Install and upgrade

Supports one physical display and multiple independent extended displays that pass read-only display validation. The original layout is restored when available. See [display configurations and known limits](support/docs/验证与限制.md). The app does not lock, sleep, hibernate or shut down the computer.

1. [Download the v0.3.6 Windows x64 installer](https://github.com/shilefumaoqu/ScreenOffTray/releases/download/v0.3.6/ScreenOffTray-0.3.6-Setup-x64.exe), run it and approve the administrator prompt. Setup works offline and does not download .NET Framework 4.8; first-time setup allows choosing a folder.
2. At the end of first installation, select “完成并配置” (Finish and configure). The app checks the display-off and recovery layouts. Only when a single display is confirmed to need a virtual resolution does Settings offer Prepare; the app checks again after preparation. If verification fails, the reason is shown and display-off stays paused.
3. Open Settings from the tray and select Save after making changes. Press `Ctrl+Alt+F10` or choose Turn off now in the tray menu. Closing Settings leaves the app running; select Exit from the tray menu to quit.

After a display is connected or removed, or its resolution, orientation or scale changes, the app waits for the display to settle and repeats the read-only check. The idle timer restarts after it passes; a manual pause stays in effect.

- **v0.2.6–v0.3.1:** use About → Check for updates, download, then select Save and restart to update after verification.
- **v0.2.5 and earlier:** download the installer, exit the old version normally from the tray, then run Setup.

Upgrades reuse the installation folder and preserve settings; Setup refuses to overwrite a running app. Everyday use needs no administrator rights. The installer and application are unsigned; the virtual display driver retains its upstream signature.

**User data.** The idle timeout, shortcut, appearance and playback allowlist are saved in `user.config` in a subfolder of `%LOCALAPPDATA%\ScreenOffTray`. Logs and display recovery snapshots are in `%LOCALAPPDATA%\ScreenOffTray\运行记录`. Keep `user.config` and its containing folder when upgrading manually.

<a id="settings"></a>

## Settings

Right-click the tray icon to open Settings. Save applies ordinary changes; Cancel or closing the window discards the ordinary draft. Automatic display-off can occur while Settings is open; pause or resume it from the tray menu.

- **General:** set the idle timeout and shortcut, initially 10 minutes and `Ctrl+Alt+F10`; startup and update options are also here.
- **Playback protection:** add an app to delay automatic display-off while it plays audio. List changes save immediately and match the full executable path. The default 60-minute cap starts at the last physical input and can be disabled; after it expires, the normal idle condition must still be met. Manual display-off bypasses protection.
- **Appearance:** choose system, light or dark colors and glass or solid material; switch between Simplified Chinese and English. Ordinary changes are applied with Save.
- **About:** see the wake-input explanation, offline changelog and update check.

The full idle timer restarts when all allowlisted apps stop playing or remain confirmed silent for about five seconds. Short pauses and temporary gaps in audio readings keep playback protection active. Unlisted apps, silent video and system display requests do not block it by themselves; paused-player detection is not guaranteed for every player. The initial list is empty, and the app does not clear other applications' system requests.

<a id="wake-up"></a>

### Wake the display

Wait for the 3-second guard after display-off, release any held key or mouse button, then press a physical key or mouse button. The first press and release only wake the display; the next input reaches the app normally. Mouse movement, scrolling and input marked as injected by Windows do not wake it. Unmarked kernel-level virtual HID is outside the identification guarantee. Use Windows Lock when you need to protect desktop privacy.

A virtual display driver keeps the desktop running. Effects on automatic discrete-GPU direct-display switching on some hybrid-GPU computers remain unverified. See [validation and limitations](support/docs/验证与限制.md); isolated screenshots do not establish real-hardware or long-term stability.

<a id="version-notes"></a>

## Changelog

### v0.3.6 (2026-12-22)

- Reduce idle checks while the display is on and skip redundant media queries to lower background CPU and memory use. Keep the existing polling rate during display-off, wake and recovery.
- Show the active display-off timeout separately from unsaved edits. Keep edits when background state refreshes or saving fails.
- Refresh the playback list only while its page is visible. Prevent duplicate submissions and accidental window closure while saving the allowlist.

[Full release notes](https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.6)

### v0.3.5

- Setup now uses the frosted-card layout for the install, progress and completion screens, keeping the light frosted surface and native rounded corners.
- About adds a project homepage entry under Data and help.
- Keep resumed allowlisted audio visible when silence readings expire, and recheck playback protection right before committing an automatic display-off.

[Full release notes](https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.5)

### v0.3.4

- The tray menu keeps the same layout and playing-app list whether Settings is open or closed. Fixed an occasional blank popup and improved tray menu and Settings opening times.
- After about five seconds of confirmed silence across allowlisted apps, the full idle timer starts again.
- The source includes an installer redesign preview. The release uses the existing setup wizard and upgrade flow.

[Full release notes](https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.4)

### v0.3.3

- The idle download option on General is more compact, with clearer supporting text. Appearance previews follow the selected theme and material.
- The About changelog keeps keyboard focus visible and respects the system reduced-motion setting.
- Based on merged PR #33. Screenshots remain actual v0.3.2 Settings captures.

[Full release notes](https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.3) · [Earlier releases](https://github.com/shilefumaoqu/ScreenOffTray/releases) · [Report an issue](https://github.com/shilefumaoqu/ScreenOffTray/issues)

### v0.3.2

- Settings has four pages and can remain in the foreground during display-off. The tray menu shows status, adjusts the timeout and pauses or resumes automatic display-off.
- About includes an offline changelog. Idle downloads are off by default; even when enabled, installation requires confirmation after download and verification.
- First-time setup offers a folder choice; upgrades reuse the existing folder. A fix addresses blank Settings content after display recovery.

Automatic update checks are enabled by default. In-app downloads require the exact official Release asset name, HTTPS URL, length and SHA256; missing verification data leaves manual download available. The updater does not force-kill processes, automatically restart Windows or install drivers; it shows recovery steps if safe exit times out or installation does not complete.

[Full release notes](https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v0.3.2) · [Earlier releases](https://github.com/shilefumaoqu/ScreenOffTray/releases) · [Report an issue](https://github.com/shilefumaoqu/ScreenOffTray/issues)

<a id="repo-map"></a>

## Files and folders

| Name | Purpose |
| --- | --- |
| [app_main/](app_main/) | Tray features and the settings window. |
| [app_request/](app_request/) | Command-line entry points and communication between processes. |
| [app_tools/](app_tools/) | Shared Windows helpers. |
| [support/](support/) | Documentation, resources, third-party components and packaging scripts. |
| [tests/](tests/) | Tests and test tools. |
| [README.md](README.md) | Project overview in Chinese. |
| [README_EN.md](README_EN.md) | Project overview in English. |
| [RELEASE_NOTES.md](RELEASE_NOTES.md) | Release notes. |
| [LICENSE](LICENSE) | Project license. |
| [.gitignore](.gitignore) | Files and directories Git ignores by default. |
| [.gitattributes](.gitattributes) | Rules for how Git handles files. |

Built with .NET Framework 4.8 / C# 5, with a WinForms background app and a separate WPF Settings process. [Build and verification](support/docs/构建与验证.md) · [Version validation](support/docs/版本验证.md) · [Repository layout](support/docs/目录结构.md). To build the installer from source, use PowerShell 7 and run [打包安装版.cmd](support/packaging/打包安装版.cmd).

Project source and original assets use the [MIT License](LICENSE). The virtual display driver is [Virtual Display Driver 25.7.23](https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/tag/25.7.23), retaining its original signature and [MIT license](support/vendor/Licenses/Virtual-Display-Driver-MIT.txt). VDD Control, DevCon and audio drivers are not bundled. When reporting an issue, include the Windows version, number of physical displays and error reason; remove personal paths and device information from logs first.
