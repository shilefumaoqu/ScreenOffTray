# 测试入口

在仓库根目录运行。脚本输出写入被忽略的 `checks/`，不会随安装包发布。

- `python tests/RepositoryLayoutTests.py`：检查三个实体源码目录、工程引用、入口路径和共享源码归属，不启动程序。
- `pwsh.exe -NoProfile -ExecutionPolicy RemoteSigned -File tests/BuildEncodingTests.ps1`：在默认打包入口使用的 PowerShell 7 下，检查实际工程读取语句的 UTF-8 解码及图标路径；不下载、构建或安装。
- `pwsh.exe -NoProfile -ExecutionPolicy RemoteSigned -File tests/BuildDependencyTests.ps1`：使用本地 ZIP 夹具检查实际依赖加载函数的二进制请求头、冷缓存解压、缓存复用及错误哈希阻断；不联网、不执行下载工具。
- `pwsh.exe -NoProfile -ExecutionPolicy RemoteSigned -File tests/ReleaseVersionConsistencyTests.ps1`：核对程序、设置窗口、帮助、安装器、构建脚本和 README 的公开版本字段一致。
- `tests/AudioSessionLifetimeTests.ps1` 用模拟音频和媒体状态检查会话回收、静音证据、按需读取及身份消歧。
- `tests/SettingsPipeTests.ps1` 用独立假进程检查重复状态合并、命令回执和断线重连。
- `tests/OptimizationChainTests.ps1` 检查输入识别、定时器节拍、请求协调和设置事务。加 `-View` 可检查托盘联动与状态快照，两组均使用假平台。
- `tests/DpiPreparationIntegrationTests.ps1` 使用模拟平台检查显示准备、单轮监视器枚举和独立复检。不要为普通回归开启真实设备探测。
- `tests/TrayFocusedTests.ps1` 检查双语托盘布局、高对比度切换、操作权限和图标缓存。
- `node tests/TemplateHostTests.js` 使用 Node 内置模块模拟 DOM 和 WebView 消息，检查正式模板的草稿、白名单保存、图标增量更新及进度刷新。实际布局还需看渲染结果。
- `pwsh -NoProfile -File tests/WindowLayoutTests.ps1`：在私有非输入桌面上创建测试窗口并验证位置、大小和窗口状态恢复。
- `tests/StartupTests.ps1`：初始化确认协议，使用假启动器。
- `tests/WpfSettingsProbe.ps1 -LayoutTests -Runs 1`：正式 WPF 控件、私有非输入桌面、假后台。
- `tests/WpfSettingsProbe.ps1 -CompileOnly`：仅编译隔离 WPF 测试程序。
- `tests/WpfUiContractSmoke.ps1`：在当前桌面进程内点击 PR #28 候选控件，核对尺寸、输入规范化、关闭确认、快捷键、语言切换和窄窗口；使用假数据，不访问正式设置、显示或驱动。
- `tests/WpfBackdropCapture.cs`：真实桌面的双背景玻璃实拍宿主。会显示临时置顶测试窗口，仅在用户允许、桌面空闲时运行；使用假后台，不执行正式关屏或写设置。编译与运行边界见 [原生玻璃验证](../support/docs/原生玻璃验证.md)，不能用私有桌面离屏截图替代。
- `tests/InstallerReleaseVersionTests.ps1`：安装器版本门禁的纯文本/数值检查。
- `tests/InAppUpdateTests.ps1` 默认使用假 HTTP、设置和安装协作者，覆盖下载校验、进度刷新、取消与重试。加 `-Live` 会查询并下载官方安装包，核对后删除，不运行它。
- `$env:SCREENOFF_UPDATE_FIXTURE='1'; ./tests/WpfSettingsProbe.ps1 -PipeFixture -Runs 1`：真实设置 UI 与假后台交换下载、取消、重试和保存草稿后更新命令。窗口在私有非输入桌面，不操作正式程序。

其他驱动准备、资源观察与原型脚本按需使用，执行前阅读脚本及文档中的验证边界。它们不是默认回归入口，不能批量运行所有脚本。

`OptimizationIsolation.ps1` 只在隔离编译副本中插入音频计数。`OptimizationResourceRun.ps1` 采样的 `audioFullReads` 是完整读取次数（含重试），`audioEvidenceSamples` 是快速证据采样次数，`audioNotifications` 与兼容字段 `audioReads` 都是收到的变化通知数。`SummarizeOptimizationResources.py` 汇总旧 CSV 时将缺失的读取次数保留为 `null`。组合测试每 15 秒主动请求显示复检，和正式托盘的触发条件不同。后台 CPU 不含设置进程，进程合计也不含 WebView2 浏览器子进程。

旧 WinForms 设置页、静态猫及专用测试已退出当前源码树。历史源码及当时适用的测试入口保留在 `v0.1.9`、`v0.2.0` 等历史 Tag 中；需要复现时检出对应版本，不能把旧界面结果算作当前 WPF 验证。
