using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace ScreenOffTray.Installer
{
    internal static class InstallerProgram
    {
        private const string AppName = "ScreenOffTray";
        private const string InnoResource = "InnoSetup.exe";
        private const string WebViewCoreResource = "Microsoft.Web.WebView2.Core.dll";
        private const string WebViewWpfResource = "Microsoft.Web.WebView2.Wpf.dll";
        private const string WebViewLoaderResource = "WebView2Loader.dll";
        private const string ProgressPrefix = "SCREENOFFTRAY_PROGRESS=";
        private const string NativeLaunchSuppressionArgument = "/SOTNONATIVELAUNCH=1";
        private const string ResumeFirstInstallArgument = "/RESUMEFIRSTINSTALL=1";
        private const string RestartExitCodeArgument = "/RESTARTEXITCODE=3010";
        private const string ProductUninstallKey =
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{F8732557-3873-4D44-ABF7-D267AF16E126}_is1";
        private const int InnoLaunchFailure = 2;
        private const int CancelledExitCode = 2;
        private const int PayloadPreparationFailure = 13;
        internal const int NativeProcessFailure = 31;
        private const int ElevationCancelled = 1223;
        internal const int RebootRequired = 3010;
        private const int MaximumDriverReceiptLength = 65536;
        private const int MaximumFailureLogBytes = 256 * 1024;
        private const string RunningAppTitle = "请先退出 ScreenOffTray";
        private const string RunningAppLogText = "ScreenOffTray 当前正在运行";
        private const string RunningAppRetry = "请先右键任务栏托盘图标退出，待图标消失后再点重试。";
        private const string PayloadFailureMessage = "安装包组件校验未通过，文件可能下载不完整，请重新下载后再试。";
        private const string EngineFailureMessage = "未能启动内置安装引擎，可能被安全软件拦截，请重试。";
        private const string EngineFailureWithLogMessage = "未能启动内置安装引擎，可能被安全软件拦截，请重试或查看日志。";
        private const string FinishLaunchFailureMessage = "文件已安装完成，但暂时无法自动打开程序。可点击重试，或从开始菜单手动启动。";

        private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
        private const uint LoadLibrarySearchSystem32 = 0x00000800;
        private const uint LoadLibrarySearchUserDirs = 0x00000400;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint TokenAssignPrimary = 0x0001;
        private const uint TokenDuplicate = 0x0002;
        private const uint TokenQuery = 0x0008;
        private const uint TokenAdjustPrivileges = 0x0020;
        private const uint TokenAdjustDefault = 0x0080;
        private const uint TokenAdjustSessionId = 0x0100;
        private const uint SePrivilegeEnabled = 0x0002;
        private const int SwcDesktop = 8;
        private const int SwfoNeedDispatch = 1;
        private const int SwShowNormal = 1;
        private const uint WaitTimeout = 258;

        private static Assembly webViewCore;
        private static Assembly webViewWpf;

        [STAThread]
        private static void Main(string[] args)
        {
            Environment.ExitCode = Run(args ?? new string[0]);
        }

        private static int Run(string[] args)
        {
            if (!IsElevated())
            {
                ShowLauncherError("此安装程序需要管理员授权。请从资源管理器重新打开安装包。");
                return InnoLaunchFailure;
            }
            return args.Length != 0 ? RunExplicitCommandLine() : RunInteractiveInstaller();
        }

        private static int RunExplicitCommandLine()
        {
            string commandLine = ReadExplicitArguments(Environment.CommandLine);
            return RunInnoSetup(AddInnoLaunchSuppression(commandLine)).ExitCode;
        }

        private static int RunInteractiveInstaller()
        {
            string registeredDirectory = null;
            bool isUpgrade = false;
            try
            {
                isUpgrade = TryReadRegisteredDirectory(
                    out registeredDirectory);
            }
            catch
            {
                return RunNativeFallback(false, false);
            }
            if (isUpgrade && IsFirstInstallResumePending())
                return RunNativeFallback(true, true);

            string defaultDirectory;
            try
            {
                defaultDirectory = isUpgrade && !String.IsNullOrEmpty(registeredDirectory)
                    ? NormalizeDirectory(registeredDirectory)
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName);
            }
            catch
            {
                return RunNativeFallback(isUpgrade, false);
            }

            WebViewResources resources;
            try
            {
                resources = LoadWebViewResources();
            }
            catch
            {
                return RunNativeFallback(isUpgrade, false);
            }

            using (resources)
            {
                InstallerWindow window;
                try
                {
                    window = new InstallerWindow(resources.ProfileDirectory, defaultDirectory, isUpgrade,
                        (directory, report) => InstallFromShell(directory, registeredDirectory, report),
                        directory => FinishInstall(directory, isUpgrade, !isUpgrade));
                }
                catch
                {
                    resources.Dispose();
                    return RunNativeFallback(isUpgrade, false);
                }

                try
                {
                    var application = new System.Windows.Application
                    {
                        ShutdownMode = ShutdownMode.OnMainWindowClose
                    };
                    application.Run(window);
                    if (window.RequiresFallback)
                    {
                        resources.Dispose();
                        return RunNativeFallback(isUpgrade, false);
                    }
                    return window.InstallResult == null ? CancelledExitCode : window.InstallResult.ExitCode;
                }
                catch (Exception ex)
                {
                    ShowLauncherError("安装界面无法继续运行。\r\n\r\n" + ex.Message);
                    return InnoLaunchFailure;
                }
            }
        }

        private static int RunNativeFallback(
            bool isUpgrade,
            bool resumeFirstInstall)
        {
            string arguments = AddInnoLaunchSuppression(BuildNativeArguments(resumeFirstInstall));
            SetupResult result = RunInnoSetup(arguments);
            if (result.LauncherError)
                ShowLauncherError(result.Message);
            if (result.ExitCode != 0)
                return result.ExitCode;
            string error;
            try
            {
                string registeredDirectory;
                error = TryReadRegisteredDirectory(out registeredDirectory)
                    ? FinishInstall(registeredDirectory, true, !isUpgrade || resumeFirstInstall)
                    : "无法读取已安装程序的目录。";
            }
            catch (Exception ex)
            {
                error = "无法核实或启动新版程序。" + ex.Message;
            }
            if (error == null)
                return 0;
            ShowLauncherError(error + "\r\n若需查看原生安装日志，请在其运行账户的临时目录（%TEMP%）查找 Setup Log 日志。");
            return InnoLaunchFailure;
        }

        private static string BuildNativeArguments(bool resumeFirstInstall)
        {
            var arguments = new List<string>
            {
                "/NORESTART",
                RestartExitCodeArgument
            };
            if (resumeFirstInstall)
                arguments.Add(ResumeFirstInstallArgument);
            return JoinArguments(arguments);
        }

        private static SetupResult InstallFromShell(
            string directory,
            string previousDirectory,
            Action<int, string> report)
        {
            if (report != null)
                report(-1, "正在检查运行环境…");

            string normalized = NormalizeDirectory(directory);
            bool isUpgrade = previousDirectory != null;
            string registered;
            bool hasRegisteredDirectory = TryReadRegisteredDirectory(out registered);
            if (hasRegisteredDirectory != isUpgrade ||
                (isUpgrade && !SamePath(previousDirectory, registered)))
                return new SetupResult(7, error: "已登记的安装目录发生变化，请退出后重新运行安装程序。");

            if (IsInstalledAppRunning(normalized, registered))
                return new SetupResult(7, error: RunningAppRetry, title: RunningAppTitle);

            string logPath = TryCreateProgressLog();
            SetupResult result;
            string arguments = AddInnoLaunchSuppression(
                JoinArguments(BuildSilentArguments(normalized, logPath)));
            using (var stop = new CancellationTokenSource())
            {
                Thread monitor = null;
                if (report != null && logPath != null)
                {
                    CancellationToken cancellation = stop.Token;
                    monitor = new Thread(() => MonitorProgressLog(
                        logPath, percent => report(percent, ProgressPhase(percent, isUpgrade)), cancellation))
                    {
                        IsBackground = true,
                        Name = "ScreenOffTray installer progress"
                    };
                    monitor.Start();
                }

                try
                {
                    if (report != null)
                        report(-1, "正在校验安装包完整性…");
                    result = RunInnoSetup(arguments, logPath);
                }
                finally
                {
                    stop.Cancel();
                    if (monitor != null)
                        monitor.Join(2000);
                }
            }

            if (report != null)
            {
                if (result.ExitCode == 0)
                    report(100, "安装完成");
                else if (result.ExitCode == RebootRequired)
                    report(100, result.Message);
            }
            return result;
        }

        private static bool IsInstalledAppRunning(string directory, string registeredDirectory)
        {
            try
            {
                Mutex mutex;
                if (Mutex.TryOpenExisting(@"Local\ScreenOffTray", MutexRights.Synchronize, out mutex))
                {
                    mutex.Dispose();
                    return true;
                }
            }
            catch (UnauthorizedAccessException)
            {
                // The mutex exists, but another account owns it.
                return true;
            }

            int installerId;
            int currentSessionId;
            using (var installer = Process.GetCurrentProcess())
            {
                installerId = installer.Id;
                currentSessionId = installer.SessionId;
            }

            foreach (string processName in new[] { AppName, AppName + ".Settings" })
            {
                string executableName = processName + ".exe";
                string targetPath = Path.Combine(directory, executableName);
                string registeredPath = registeredDirectory == null ? null : Path.Combine(registeredDirectory, executableName);
                bool running = false;
                foreach (Process process in Process.GetProcessesByName(processName))
                {
                    using (process)
                    {
                        if (running || process.Id == installerId)
                            continue;

                        string imagePath = TryGetProcessImagePath(process, currentSessionId);
                        running = imagePath != null &&
                            (String.Equals(imagePath, targetPath, StringComparison.OrdinalIgnoreCase) ||
                             String.Equals(imagePath, registeredPath, StringComparison.OrdinalIgnoreCase));
                    }
                }
                if (running)
                    return true;
            }
            return false;
        }

        private static string TryGetProcessImagePath(Process process, int currentSessionId)
        {
            try
            {
                if (process.SessionId != currentSessionId)
                    return null;
            }
            catch (InvalidOperationException) { return null; }
            catch (Win32Exception) { return null; }

            var imagePath = new StringBuilder(32768);
            int length = imagePath.Capacity;
            IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)process.Id);
            if (handle == IntPtr.Zero)
                return null;
            try
            {
                return QueryFullProcessImageName(handle, 0, imagePath, ref length) ? imagePath.ToString() : null;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        private static List<string> BuildSilentArguments(string directory, string logPath)
        {
            var arguments = new List<string>
            {
                "/VERYSILENT",
                "/SUPPRESSMSGBOXES",
                "/NORESTART",
                RestartExitCodeArgument,
                "/DIR=" + NormalizeDirectory(directory)
            };
            if (!String.IsNullOrEmpty(logPath))
                arguments.Add("/LOG=" + logPath);
            return arguments;
        }

        private static SetupResult RunInnoSetup(string arguments, string logPath = null)
        {
            ProtectedPayload payload;
            try
            {
                payload = ExtractInnoSetup();
            }
            catch (Exception)
            {
                return new SetupResult(PayloadPreparationFailure, logPath, PayloadFailureMessage);
            }

            using (payload)
            {
                try
                {
                    var start = new ProcessStartInfo(payload.ExecutablePath, arguments)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = payload.DirectoryPath
                    };
                    using (Process setup = Process.Start(start))
                    {
                        if (setup == null)
                            return new SetupResult(NativeProcessFailure, logPath, EngineFailureMessage);
                        setup.WaitForExit();
                        return new SetupResult(setup.ExitCode, logPath);
                    }
                }
                catch (Exception)
                {
                    return new SetupResult(NativeProcessFailure, logPath, EngineFailureMessage);
                }
            }
        }

        internal sealed class SetupResult
        {
            internal const string RebootMessage = "不会自动重启电脑。请手动重启后再次运行安装包完成检查。";
            private const string LogAction = "，请点击“查看日志”排查或重试。";
            private const string PostInstallFailure = "虚拟显示驱动或收尾核验未通过";
            private const string PostInstallLogAction = "，请点击“查看日志”排查原因。";
            internal readonly int ExitCode;
            internal readonly bool LauncherError;
            internal readonly string Message;
            internal readonly string Title;
            internal readonly string LogPath;
            internal bool HasLog { get { return LogPath != null; } }
            internal string NativeMessage
            {
                get
                {
                    return Message == RunningAppRetry
                        ? "请先右键任务栏托盘图标退出，待图标消失后重新运行安装包。"
                        : Message.Replace(LogAction, "，请重新运行安装包。")
                            .Replace(PostInstallLogAction, "，请重新运行安装包。");
                }
            }

            internal SetupResult(int exitCode, string logPath = null, string error = null, string title = null)
            {
                ExitCode = exitCode;
                LauncherError = error != null;
                LogPath = exitCode == ElevationCancelled ? null : TryGetInstallLogPath(logPath, GetInstallerLogRoot());
                Title = title;
                if (exitCode == 0)
                    Message = "安装已完成。请从开始菜单打开 ScreenOffTray。";
                else if (exitCode == RebootRequired)
                    Message = RebootMessage;
                else if (exitCode == ElevationCancelled)
                    Message = "你取消了管理员权限确认，系统文件未被修改。";
                else
                {
                    string reason = error ?? TryExtractInnoFailureReason(LogPath);
                    if (reason == RunningAppRetry)
                        Title = RunningAppTitle;
                    if (reason == EngineFailureMessage && HasLog)
                        Message = EngineFailureWithLogMessage;
                    else if (reason != null)
                        Message = reason;
                    else if (exitCode == NativeProcessFailure && !HasLog)
                        Message = EngineFailureMessage;
                    else if (exitCode == 7)
                        Message = "旧程序、设置窗口或恢复守护仍在运行，文件尚未替换。请从托盘退出后重试。";
                    else if (exitCode == 5)
                        Message = PostInstallFailure + (HasLog ? PostInstallLogAction : "，请重试。");
                    else
                        Message = "安装未能完成（错误码 " + exitCode + "）" + (HasLog ? LogAction : "，请重试。");
                }
            }
        }

        private static string TryExtractInnoFailureReason(string logPath)
        {
            if (logPath == null)
                return null;
            try
            {
                using (var file = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    // Inno writes its log as UTF-8. Scan the tail, where failed setup records the reason.
                    file.Position = Math.Max(0, file.Length - MaximumFailureLogBytes);
                    bool startsMidLog = file.Position != 0;
                    var buffer = new byte[MaximumFailureLogBytes];
                    int read = 0;
                    while (read < buffer.Length)
                    {
                        int count = file.Read(buffer, read, buffer.Length - read);
                        if (count == 0)
                            break;
                        read += count;
                    }

                    using (var lines = new StringReader(Encoding.UTF8.GetString(buffer, 0, read)))
                    {
                        if (startsMidLog)
                            lines.ReadLine();

                        string reason = null;
                        bool readingMessage = false;
                        string line;
                        while ((line = lines.ReadLine()) != null)
                        {
                            Match record = Regex.Match(line,
                                @"^\uFEFF?(?:\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(?:\.\d+)?[ \t]+)?(?<event>\S.*)$");
                            string message;
                            if (record.Success)
                            {
                                Match marker = Regex.Match(record.Groups["event"].Value,
                                    @"^(?:(?:Defaulting to \w+ for suppressed )?Message box(?: \([^)]*\))?|Defaulting to Abort|Exception message|(?:RaiseException|PrepareToInstall)(?:\(\))?(?: (?:failed|error|returned(?: an error)?|raised an exception))?)[ \t]*(?:[:：][ \t]*(?<message>.*)|$)",
                                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                                readingMessage = marker.Success;
                                message = marker.Groups["message"].Value.Trim();
                            }
                            else if (readingMessage && line.Length > 0 && Char.IsWhiteSpace(line[0]))
                                message = line.Trim();
                            else
                            {
                                if (line.Length > 0)
                                    readingMessage = false;
                                continue;
                            }

                            if (!readingMessage || !Regex.IsMatch(message, @"[\u3400-\u9fff]"))
                                continue;
                            if (message.Contains(RunningAppLogText))
                                return RunningAppRetry;

                            reason = message;
                            readingMessage = false;
                        }
                        if (reason == null)
                            return null;

                        const int maximumPromptLength = 240;
                        reason = Regex.Replace(reason, @"\s+", " ").Trim();
                        if (reason.Length <= maximumPromptLength)
                            return reason;

                        int prefixLength = maximumPromptLength - 1;
                        if (Char.IsHighSurrogate(reason[prefixLength - 1]))
                            prefixLength--;
                        return reason.Substring(0, prefixLength).TrimEnd() + "…";
                    }
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static WebViewResources LoadWebViewResources()
        {
            string profileRoot = Path.GetTempPath();
            string root = GetInstallerWorkRoot("Native");
            string staging = CreateStagingDirectory(root);

            string loaderPath = Path.Combine(staging, WebViewLoaderResource);
            string profileDirectory = null;
            FileStream loaderLock = null;
            IntPtr loader = IntPtr.Zero;
            IntPtr cookie = IntPtr.Zero;
            try
            {
                byte[] expectedLoader = StageUserFile(
                    WebViewLoaderResource,
                    loaderPath);
                loaderLock = new FileStream(
                    loaderPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                AssertFileHash(loaderLock, expectedLoader);

                if (!SetDefaultDllDirectories(LoadLibrarySearchUserDirs | LoadLibrarySearchSystem32))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                cookie = AddDllDirectory(staging);
                if (cookie == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                loader = LoadLibraryEx(
                    loaderPath,
                    IntPtr.Zero,
                    LoadLibrarySearchDllLoadDir | LoadLibrarySearchSystem32);
                if (loader == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                webViewCore = Assembly.Load(ReadResource(WebViewCoreResource, 64 * 1024 * 1024));
                AppDomain.CurrentDomain.AssemblyResolve += ResolveWebViewAssembly;
                webViewWpf = Assembly.Load(ReadResource(WebViewWpfResource, 64 * 1024 * 1024));
                if (webViewCore.GetName().Name != "Microsoft.Web.WebView2.Core" ||
                    webViewWpf.GetName().Name != "Microsoft.Web.WebView2.Wpf")
                    throw new BadImageFormatException("Unexpected WebView2 assembly identity");

                RejectReparsePoints(profileRoot);
                profileDirectory = Path.Combine(profileRoot, Guid.NewGuid().ToString("N"));
                DirectoryInfo profile = Directory.CreateDirectory(profileDirectory);
                RejectReparsePoints(profileDirectory);
                DirectorySecurity profileSecurity = profile.GetAccessControl();
                profileSecurity.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier("S-1-15-2-1"), FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                profile.SetAccessControl(profileSecurity);

                return new WebViewResources(staging, profileDirectory, profileRoot, loader, cookie, loaderLock);
            }
            catch
            {
                if (loader != IntPtr.Zero)
                    FreeLibrary(loader);
                if (cookie != IntPtr.Zero)
                    RemoveDllDirectory(cookie);
                if (loaderLock != null)
                    loaderLock.Dispose();
                TryDeleteOwnedDirectory(profileDirectory, profileRoot);
                TryDeleteOwnedDirectory(staging, root);
                throw;
            }
        }

        internal static string GetMachineWebViewRuntime()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft", "EdgeWebView", "Application");
            string selected = null;
            var newest = new Version(0, 0);
            foreach (string folder in Directory.GetDirectories(root))
            {
                Version version;
                if (!Version.TryParse(Path.GetFileName(folder), out version) || version <= newest ||
                    !File.Exists(Path.Combine(folder, "msedgewebview2.exe")))
                    continue;
                RejectReparsePoints(folder);
                if ((File.GetAttributes(Path.Combine(folder, "msedgewebview2.exe")) & FileAttributes.ReparsePoint) != 0)
                    continue;
                selected = folder;
                newest = version;
            }
            if (selected == null)
                throw new DirectoryNotFoundException("未找到系统级 WebView2 运行时。");
            return selected;
        }

        private static Assembly ResolveWebViewAssembly(object sender, ResolveEventArgs args)
        {
            string simpleName = new AssemblyName(args.Name).Name;
            if (String.Equals(simpleName, "Microsoft.Web.WebView2.Core", StringComparison.OrdinalIgnoreCase))
                return webViewCore;
            if (String.Equals(simpleName, "Microsoft.Web.WebView2.Wpf", StringComparison.OrdinalIgnoreCase))
                return webViewWpf;
            return null;
        }

        private static void ShutdownWebViewResources(
            string staging,
            IntPtr loader,
            IntPtr cookie,
            FileStream loaderLock)
        {
            AppDomain.CurrentDomain.AssemblyResolve -= ResolveWebViewAssembly;
            webViewCore = null;
            webViewWpf = null;
            if (loader != IntPtr.Zero)
                FreeLibrary(loader);
            if (cookie != IntPtr.Zero)
                RemoveDllDirectory(cookie);
            if (loaderLock != null)
                loaderLock.Dispose();

            TryDeleteOwnedDirectory(staging, GetInstallerWorkRoot("Native"));
        }

        private static string GetInstallerWorkRoot(string name)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "ScreenOffTray.Installer", name);
        }

        private static string CreateStagingDirectory(string root, bool allowRead = false)
        {
            DirectorySecurity security = BuildDirectorySecurity(allowRead);
            EnsureDirectory(root, security);
            string staging = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging, security);
            RejectReparsePoints(staging);
            return staging;
        }

        private static byte[] StageUserFile(string resourceName, string destination)
        {
            byte[] bytes = ReadResource(resourceName, 64 * 1024 * 1024);
            using (var file = new FileStream(
                destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes, 0, bytes.Length);
                file.Flush();
            }
            return bytes;
        }

        private static ProtectedPayload ExtractInnoSetup()
        {
            byte[] bytes = ReadResource(InnoResource, 256 * 1024 * 1024);
            if (bytes.Length < 65536 || bytes[0] != (byte)'M' || bytes[1] != (byte)'Z')
                throw new BadImageFormatException("Embedded Inno Setup is not a valid executable.");

            string root = GetInstallerWorkRoot("Staging");
            string staging = CreateStagingDirectory(root);
            string path = Path.Combine(staging, StagedSetupFileName());
            try
            {
                var fileSecurity = BuildFileSecurity();
                using (var file = new FileStream(
                    path,
                    FileMode.CreateNew,
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    FileShare.None,
                    65536,
                    FileOptions.WriteThrough,
                    fileSecurity))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush();
                }
                // Open the read lock first, then verify through that same handle:
                // the payload cannot be swapped between the hash check and launch.
                var heldOpen = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    AssertFileHash(heldOpen, bytes);
                    return new ProtectedPayload(staging, path, root, heldOpen);
                }
                catch
                {
                    heldOpen.Dispose();
                    throw;
                }
            }
            catch
            {
                TryDeleteOwnedDirectory(staging, root);
                throw;
            }
        }

        private static string StagedSetupFileName()
        {
            try
            {
                Version version = new Version(FileVersionInfo.GetVersionInfo(
                    Assembly.GetExecutingAssembly().Location).FileVersion);
                return String.Format(
                    "{0}-{1}.{2}.{3}-Setup-x64.exe",
                    AppName, version.Major, version.Minor, version.Build);
            }
            catch
            {
                return InnoResource;
            }
        }

        internal static string GetInstallerLogRoot()
        {
            return GetInstallerWorkRoot("Logs");
        }

        internal static string TryGetInstallLogPath(string logPath, string logRoot)
        {
            if (String.IsNullOrEmpty(logPath))
                return null;
            try
            {
                string root = Path.GetFullPath(logRoot).TrimEnd(Path.DirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                string fullPath = Path.GetFullPath(logPath);
                if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                    fullPath.IndexOf(':', root.Length) >= 0 ||
                    !String.Equals(Path.GetExtension(fullPath), ".log", StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(fullPath))
                    return null;

                RejectReparsePoints(Path.GetDirectoryName(fullPath));
                return (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) == 0 ? fullPath : null;
            }
            catch
            {
                return null;
            }
        }

        private static string TryCreateProgressLog()
        {
            try
            {
                string requestRoot = CreateStagingDirectory(GetInstallerLogRoot(), allowRead: true);
                return Path.Combine(requestRoot, "install.log");
            }
            catch
            {
                // Progress is optional; installation must still run without it.
                return null;
            }
        }

        private static void MonitorProgressLog(
            string path,
            Action<int> report,
            CancellationToken stop)
        {
            long offset = 0;
            var pending = new List<byte>();
            while (!stop.IsCancellationRequested)
            {
                Thread.Sleep(120);
                if (!stop.IsCancellationRequested)
                    ReadProgress(path, ref offset, pending, report, false);
            }
            ReadProgress(path, ref offset, pending, report, true);
        }

        private static void ReadProgress(
            string path,
            ref long offset,
            List<byte> pending,
            Action<int> report,
            bool final)
        {
            try
            {
                if (!File.Exists(path))
                    return;
                using (var file = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (file.Length < offset)
                    {
                        offset = 0;
                        pending.Clear();
                    }
                    file.Position = offset;
                    var buffer = new byte[4096];
                    int read;
                    while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        offset += read;
                        for (int index = 0; index < read; index++)
                        {
                            if (buffer[index] == (byte)'\n')
                            {
                                string line = Encoding.UTF8.GetString(pending.ToArray()).TrimEnd('\r');
                                pending.Clear();
                                ReportProgressLine(line, report);
                            }
                            else
                            {
                                pending.Add(buffer[index]);
                                if (pending.Count > 65536)
                                    pending.Clear();
                            }
                        }
                    }
                    if (final && pending.Count != 0)
                    {
                        string line = Encoding.UTF8.GetString(pending.ToArray()).TrimEnd('\r');
                        pending.Clear();
                        ReportProgressLine(line, report);
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static void ReportProgressLine(string line, Action<int> report)
        {
            if (report == null || String.IsNullOrEmpty(line))
                return;
            int marker = line.LastIndexOf(ProgressPrefix, StringComparison.Ordinal);
            if (marker < 0)
                return;
            if (marker > 0 && !Char.IsWhiteSpace(line[marker - 1]) && line[marker - 1] != '-')
                return;
            string tail = line.Substring(marker + ProgressPrefix.Length).Trim();
            int percent;
            if (!Int32.TryParse(tail, out percent) || percent < 1 || percent > 100)
                return;
            report(percent);
        }

        private static string ProgressPhase(int percent, bool isUpgrade)
        {
            if (percent < 95)
                return isUpgrade ? "正在更新主程序与设置界面…" : "正在写入主程序与设置界面…";
            if (percent < 100)
                return isUpgrade ? "正在核验新版程序文件…" : "正在配置虚拟显示驱动（可能需要数秒）…";
            return "安装完成";
        }

        private static bool TryReadRegisteredDirectory(out string directory)
        {
            directory = null;
            using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey key = root.OpenSubKey(ProductUninstallKey, false))
            {
                if (key == null)
                    return false;
                directory = key.GetValue("Inno Setup: App Path") as string;
                if (String.IsNullOrWhiteSpace(directory))
                    throw new IOException("The registered installation directory is missing.");
                directory = NormalizeDirectory(directory);
                return true;
            }
        }

        private static bool IsFirstInstallResumePending()
        {
            try
            {
                string root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "ScreenOffTray",
                    "DriverSetup");
                string path = Path.Combine(root, "receipt.json");
                RejectReparsePoints(root);
                if (!File.Exists(path) ||
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                    !HasOnlyAdministratorWrites(root, true) ||
                    !HasOnlyAdministratorWrites(path, false))
                    return false;

                string json;
                using (var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length <= 0 ||
                        stream.Length > MaximumDriverReceiptLength)
                        return false;
                    var bytes = new byte[(int)stream.Length];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read <= 0)
                            return false;
                        offset += read;
                    }
                    json = Encoding.UTF8.GetString(bytes);
                }

                return MatchesPendingDriverReceipt(json);
            }
            catch
            {
                return false;
            }
        }

        private static bool MatchesPendingDriverReceipt(string json)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(json))
                    return false;
                var serializer = new JavaScriptSerializer
                {
                    MaxJsonLength = MaximumDriverReceiptLength
                };
                DriverReceiptState receipt =
                    serializer.Deserialize<DriverReceiptState>(json);
                return receipt != null &&
                    String.Equals(
                        receipt.Schema,
                        "ScreenOffTray.DriverSetup/1",
                        StringComparison.Ordinal) &&
                    receipt.Owned &&
                    receipt.NeedsReboot &&
                    String.Equals(
                        receipt.Phase,
                        "reboot-pending",
                        StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        private static bool HasOnlyAdministratorWrites(
            string path,
            bool directory)
        {
            try
            {
                FileSystemSecurity security = directory
                    ? (FileSystemSecurity)new DirectoryInfo(path).GetAccessControl()
                    : new FileInfo(path).GetAccessControl();
                const FileSystemRights writeRights =
                    FileSystemRights.WriteData |
                    FileSystemRights.AppendData |
                    FileSystemRights.CreateFiles |
                    FileSystemRights.CreateDirectories |
                    FileSystemRights.Delete |
                    FileSystemRights.DeleteSubdirectoriesAndFiles |
                    FileSystemRights.WriteAttributes |
                    FileSystemRights.WriteExtendedAttributes |
                    FileSystemRights.ChangePermissions |
                    FileSystemRights.TakeOwnership;
                var administrators =
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var system =
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var owner = security.GetOwner(
                    typeof(SecurityIdentifier)) as SecurityIdentifier;
                if (owner == null ||
                    (!owner.Equals(administrators) && !owner.Equals(system)))
                    return false;
                foreach (FileSystemAccessRule rule in security.GetAccessRules(
                    true,
                    true,
                    typeof(SecurityIdentifier)))
                {
                    if (rule.AccessControlType != AccessControlType.Allow ||
                        (rule.FileSystemRights & writeRights) == 0)
                        continue;
                    var sid = rule.IdentityReference as SecurityIdentifier;
                    if (sid == null ||
                        (!sid.Equals(administrators) && !sid.Equals(system)))
                        return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string FinishInstall(
            string selectedDirectory,
            bool requireRegisteredDirectory,
            bool launchSetup)
        {
            string directory;
            try
            {
                directory = NormalizeDirectory(selectedDirectory);
                if (requireRegisteredDirectory)
                {
                    string registered;
                    if (!TryReadRegisteredDirectory(out registered) ||
                        !SamePath(directory, registered))
                        return "所选目录与安装完成后的登记目录不一致，未自动启动新版程序。";
                }
                if (!FinishInstalledFiles(directory))
                    return "新版程序文件版本未全部核实，未自动启动。请查看安装日志。";
            }
            catch (Exception ex)
            {
                return "无法核实新版程序文件。" + ex.Message;
            }

            string arguments = "--launch-verified" + (launchSetup ? " --setup" : "");
            int result;
            try
            {
                result = StartProcessAsDesktopUser(
                    Path.Combine(directory, "ScreenOffTray.exe"), arguments, directory, 20000);
                if (result == 0 || result == 10)
                    return null;
            }
            catch (Win32Exception ex)
            {
                result = ex.NativeErrorCode;
            }
            return FinishLaunchFailureMessage + "（错误码 " + result + "）";
        }

        private static bool FinishInstalledFiles(string directory)
        {
            string launcherVersion = FileVersionInfo.GetVersionInfo(
                Assembly.GetExecutingAssembly().Location).FileVersion;
            var expected = new Version(launcherVersion);
            foreach (string name in new[] { "ScreenOffTray.exe", "ScreenOffTray.Settings.exe", "ScreenOffTray.DriverSetup.exe" })
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(Path.Combine(directory, name));
                Version actual;
                if (!Version.TryParse(info.FileVersion, out actual) ||
                    !SameVersion(actual, expected))
                    return false;
            }
            return true;
        }

        internal static int StartProcessAsDesktopUser(
            string executable, string arguments, string directory, uint waitMilliseconds = 0)
        {
            IntPtr shellWindow = GetShellWindow();
            uint shellPid;
            if (shellWindow == IntPtr.Zero || GetWindowThreadProcessId(shellWindow, out shellPid) == 0)
                throw new Win32Exception(1168, "未找到桌面资源管理器。");

            IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, shellPid);
            if (process == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            IntPtr token = IntPtr.Zero;
            ProcessInformation info;
            try
            {
                var shellImage = new StringBuilder(32768);
                int length = shellImage.Capacity;
                if (!QueryFullProcessImageName(process, 0, shellImage, ref length))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (!SamePath(shellImage.ToString(),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")))
                    throw new Win32Exception(1168, "桌面 Shell 不是 Windows 资源管理器。");

                if (!OpenProcessToken(process, TokenQuery | TokenDuplicate, out token))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                EnsureDesktopTokenIsUnelevated(token);
                try
                {
                    info = CreateProcessWithDesktopToken(token, executable, arguments, directory);
                }
                catch (Win32Exception ex)
                {
                    bool verifiedTray = String.Equals(Path.GetFileName(executable), "ScreenOffTray.exe",
                        StringComparison.OrdinalIgnoreCase) &&
                        (arguments == "--launch-verified" || arguments == "--launch-verified --setup");
                    if (waitMilliseconds != 0 && !verifiedTray)
                        throw;
                    return StartThroughDesktopExplorer(shellPid, executable, arguments, directory, verifiedTray, ex);
                }
            }
            finally
            {
                if (token != IntPtr.Zero)
                    CloseHandle(token);
                CloseHandle(process);
            }

            CloseHandle(info.Thread);
            try
            {
                if (waitMilliseconds == 0)
                    return 0;
                uint wait = WaitForSingleObject(info.Process, waitMilliseconds);
                if (wait == WaitTimeout)
                    return 11;
                uint exitCode;
                if (wait != 0 || !GetExitCodeProcess(info.Process, out exitCode))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return unchecked((int)exitCode);
            }
            finally
            {
                CloseHandle(info.Process);
            }
        }

        private static void EnsureDesktopTokenIsUnelevated(IntPtr token)
        {
            var elevation = new TokenElevation();
            int returned;
            if (!GetTokenInformation(token, TokenElevationClass, ref elevation,
                Marshal.SizeOf(typeof(TokenElevation)), out returned))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (elevation.TokenIsElevated != 0)
                throw new Win32Exception(5, "桌面资源管理器正在以管理员权限运行。");
        }

        private static ProcessInformation CreateProcessWithDesktopToken(
            IntPtr token, string executable, string arguments, string directory)
        {
            IntPtr primary = IntPtr.Zero;
            IntPtr current = IntPtr.Zero;
            try
            {
                if (!DuplicateTokenEx(token, TokenAssignPrimary | TokenDuplicate | TokenQuery |
                        TokenAdjustDefault | TokenAdjustSessionId,
                        IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primary))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out current))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                Luid privilege;
                if (!LookupPrivilegeValue(null, "SeImpersonatePrivilege", out privilege))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                var commandLine = new StringBuilder(QuoteArgument(executable) +
                    (String.IsNullOrEmpty(arguments) ? "" : " " + arguments));
                var startup = new StartupInfo {
                    Size = Marshal.SizeOf(typeof(StartupInfo)),
                    Desktop = @"winsta0\default"
                };
                var enabled = new TokenPrivileges { Count = 1, Luid = privilege, Attributes = SePrivilegeEnabled };
                TokenPrivileges previous;
                uint returned;
                bool adjusted = AdjustTokenPrivileges(current, false, ref enabled,
                    Marshal.SizeOf(typeof(TokenPrivileges)), out previous, out returned);
                // A successful call can still return ERROR_NOT_ALL_ASSIGNED.
                int error = Marshal.GetLastWin32Error();
                if (!adjusted || error != 0)
                    throw new Win32Exception(error);
                try
                {
                    ProcessInformation info;
                    if (!CreateProcessWithTokenW(primary, 0, executable, commandLine,
                        0, IntPtr.Zero, directory, ref startup, out info))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    return info;
                }
                finally
                {
                    if (previous.Count != 0)
                        RestoreTokenPrivileges(current, false, ref previous, 0, IntPtr.Zero, IntPtr.Zero);
                }
            }
            finally
            {
                if (primary != IntPtr.Zero)
                    CloseHandle(primary);
                if (current != IntPtr.Zero)
                    CloseHandle(current);
            }
        }

        private static int StartThroughDesktopExplorer(uint shellPid, string executable, string arguments,
            string directory, bool verifiedTray, Win32Exception tokenError)
        {
            try
            {
                object shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true));
                object windows = shell.GetType().InvokeMember("Windows", BindingFlags.InvokeMethod, null, shell, null);
                object[] findArguments = { 0, null, SwcDesktop, 0, SwfoNeedDispatch };
                var byRef = new ParameterModifier(findArguments.Length);
                byRef[0] = byRef[1] = byRef[3] = true;
                object desktop = windows.GetType().InvokeMember("FindWindowSW", BindingFlags.InvokeMethod,
                    null, windows, findArguments, new[] { byRef }, null, null);
                uint desktopPid;
                if (desktop == null ||
                    GetWindowThreadProcessId(new IntPtr((int)findArguments[3]), out desktopPid) == 0 ||
                    desktopPid != shellPid)
                    throw new Win32Exception(1168, "未找到已核验的桌面资源管理器。");

                // Document is IShellFolderViewDual, and Application comes from that desktop view.
                object view = desktop.GetType().InvokeMember("Document", BindingFlags.GetProperty, null, desktop, null);
                object application = view.GetType().InvokeMember("Application", BindingFlags.GetProperty, null, view, null);
                if (verifiedTray && DesktopTrayMutexExists())
                    throw new Win32Exception(183, "托盘互斥锁在启动前已存在。");
                application.GetType().InvokeMember("ShellExecute", BindingFlags.InvokeMethod, null, application,
                    new object[] { executable, arguments, directory, "open", SwShowNormal });

                if (!verifiedTray)
                    return 0;

                var timer = Stopwatch.StartNew();
                int remaining;
                while ((remaining = 10000 - (int)timer.ElapsedMilliseconds) > 0)
                {
                    if (DesktopTrayMutexExists())
                        return 0;
                    Thread.Sleep(Math.Min(100, remaining));
                }
                throw new Win32Exception((int)WaitTimeout, "未检测到托盘进程启动。");
            }
            catch (UnauthorizedAccessException)
            {
                throw new Win32Exception(5);
            }
            catch (COMException ex)
            {
                throw DesktopExplorerError(ex, tokenError);
            }
            catch (TargetInvocationException ex)
            {
                throw DesktopExplorerError(ex.InnerException ?? ex, tokenError);
            }
            catch (MissingMemberException)
            {
                throw tokenError;
            }
        }

        private static Win32Exception DesktopExplorerError(Exception error, Win32Exception tokenError)
        {
            int hresult = error.HResult;
            return (hresult & unchecked((int)0xffff0000)) == unchecked((int)0x80070000)
                ? new Win32Exception(hresult & 0xffff)
                : tokenError;
        }

        private static bool DesktopTrayMutexExists()
        {
            Mutex mutex;
            if (!Mutex.TryOpenExisting(@"Local\ScreenOffTray", MutexRights.Synchronize, out mutex))
                return false;
            mutex.Dispose();
            return true;
        }

        private static bool SameVersion(Version left, Version right)
        {
            return left != null && right != null &&
                left.Major == right.Major &&
                left.Minor == right.Minor &&
                Math.Max(0, left.Build) == Math.Max(0, right.Build) &&
                Math.Max(0, left.Revision) == Math.Max(0, right.Revision);
        }

        private static bool IsElevated()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeDirectory(string path)
        {
            if (String.IsNullOrWhiteSpace(path))
                throw new InvalidDataException("Installation directory is empty.");
            string normalized = Path.GetFullPath(path);
            string volumeRoot = Path.GetPathRoot(normalized);
            if (!String.Equals(normalized, volumeRoot, StringComparison.OrdinalIgnoreCase))
                normalized = normalized.TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (normalized.IndexOf('"') >= 0 ||
                normalized.IndexOf('\0') >= 0 ||
                normalized.IndexOf('\r') >= 0 ||
                normalized.IndexOf('\n') >= 0)
                throw new InvalidDataException("Installation directory contains an invalid character.");
            return normalized;
        }

        private static bool SamePath(string left, string right)
        {
            return String.Equals(
                NormalizeDirectory(left).TrimEnd('\\'),
                NormalizeDirectory(right).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }

        private static void RejectReparsePoints(string path)
        {
            string full = Path.GetFullPath(path);
            for (DirectoryInfo current = new DirectoryInfo(full);
                current != null;
                current = current.Parent)
            {
                if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Installer paths cannot use reparse points.");
            }
        }

        private static DirectorySecurity BuildDirectorySecurity(bool allowRead)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            const InheritanceFlags inheritance =
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.SetOwner(administrators);
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
            if (allowRead)
                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
                    FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
            return security;
        }

        private static FileSecurity BuildFileSecurity()
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            security.SetOwner(administrators);
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, AccessControlType.Allow));
            return security;
        }

        private static void EnsureDirectory(string path, DirectorySecurity security)
        {
            if (!Directory.Exists(path))
            {
                RejectReparsePoints(Path.GetDirectoryName(Path.GetFullPath(path)));
                Directory.CreateDirectory(path, security);
            }
            else
            {
                RejectReparsePoints(path);
                Directory.SetAccessControl(path, security);
            }
            RejectReparsePoints(path);
        }

        private static void TryDeleteOwnedDirectory(string path, string expectedRoot)
        {
            try
            {
                string full = Path.GetFullPath(path).TrimEnd('\\');
                string root = Path.GetFullPath(expectedRoot).TrimEnd('\\');
                if (!full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    return;
                Guid leaf;
                if (!Guid.TryParseExact(Path.GetFileName(full), "N", out leaf))
                    return;
                if (Directory.Exists(full))
                {
                    RejectReparsePoints(full);
                    Directory.Delete(full, true);
                }
            }
            catch
            {
            }
        }

        private static byte[] ReadResource(string name, int maximumLength)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (stream == null || stream.Length <= 0 || stream.Length > maximumLength)
                    throw new InvalidDataException("Missing or invalid installer resource: " + name);
                var bytes = new byte[(int)stream.Length];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int read = stream.Read(bytes, offset, bytes.Length - offset);
                    if (read <= 0)
                        throw new EndOfStreamException("Truncated installer resource: " + name);
                    offset += read;
                }
                return bytes;
            }
        }


        private static void AssertFileHash(Stream file, byte[] expected)
        {
            byte[] actual;
            file.Position = 0;
            using (SHA256 sha = SHA256.Create())
                actual = sha.ComputeHash(file);
            using (SHA256 sha = SHA256.Create())
            {
                if (!BytesEqual(actual, sha.ComputeHash(expected)))
                    throw new InvalidDataException("Staged installer payload changed.");
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index])
                    return false;
            return true;
        }

        private static string JoinArguments(IEnumerable<string> arguments)
        {
            var text = new StringBuilder();
            foreach (string argument in arguments)
            {
                if (text.Length != 0)
                    text.Append(' ');
                text.Append(QuoteArgument(argument));
            }
            return text.ToString();
        }

        private static string AddInnoLaunchSuppression(string arguments)
        {
            // Inno takes the first matching value when expanding {param:...}.
            return NativeLaunchSuppressionArgument + " " + arguments;
        }

        private static string ReadExplicitArguments(string commandLine)
        {
            string command = commandLine.TrimStart(' ', '\t');
            bool quoted = false;
            int end = 0;
            for (; end < command.Length; end++)
            {
                char current = command[end];
                if (current == '"')
                    quoted = !quoted;
                else if (!quoted && (current == ' ' || current == '\t'))
                    break;
            }
            return command.Substring(end).TrimStart(' ', '\t');
        }

        internal static string QuoteArgument(string value)
        {
            if (value == null)
                return "\"\"";
            if (value.Length != 0 &&
                value.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
                return value;

            var quoted = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char character in value)
            {
                if (character == '\\')
                {
                    backslashes++;
                }
                else if (character == '"')
                {
                    quoted.Append('\\', backslashes * 2 + 1);
                    quoted.Append('"');
                    backslashes = 0;
                }
                else
                {
                    quoted.Append('\\', backslashes);
                    quoted.Append(character);
                    backslashes = 0;
                }
            }
            quoted.Append('\\', backslashes * 2);
            quoted.Append('"');
            return quoted.ToString();
        }

        private static void ShowLauncherError(string message)
        {
            try
            {
                System.Windows.MessageBox.Show(
                    message,
                    AppName,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
            }
        }

        private sealed class WebViewResources : IDisposable
        {
            private readonly string staging;
            private readonly string profileRoot;
            private readonly IntPtr loader;
            private readonly IntPtr cookie;
            private readonly FileStream loaderLock;
            private bool disposed;

            internal WebViewResources(
                string staging,
                string profileDirectory,
                string profileRoot,
                IntPtr loader,
                IntPtr cookie,
                FileStream loaderLock)
            {
                this.staging = staging;
                ProfileDirectory = profileDirectory;
                this.profileRoot = profileRoot;
                this.loader = loader;
                this.cookie = cookie;
                this.loaderLock = loaderLock;
            }

            internal string ProfileDirectory { get; private set; }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                ShutdownWebViewResources(staging, loader, cookie, loaderLock);
                TryDeleteOwnedDirectory(ProfileDirectory, profileRoot);
            }
        }

        private sealed class DriverReceiptState
        {
            public string Schema { get; set; }
            public string Phase { get; set; }
            public bool Owned { get; set; }
            public bool NeedsReboot { get; set; }
        }

        private sealed class ProtectedPayload : IDisposable
        {
            private readonly string root;
            private readonly FileStream heldOpen;
            private bool disposed;

            internal ProtectedPayload(
                string directory,
                string executable,
                string root,
                FileStream heldOpen)
            {
                DirectoryPath = directory;
                ExecutablePath = executable;
                this.root = root;
                this.heldOpen = heldOpen;
            }

            internal string DirectoryPath { get; private set; }
            internal string ExecutablePath { get; private set; }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                heldOpen.Dispose();

                TryDeleteOwnedDirectory(DirectoryPath, root);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenElevation
        {
            internal int TokenIsElevated;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            internal int Size;
            internal string Reserved;
            internal string Desktop;
            internal string Title;
            internal int X;
            internal int Y;
            internal int XSize;
            internal int YSize;
            internal int XCountChars;
            internal int YCountChars;
            internal int FillAttribute;
            internal int Flags;
            internal short ShowWindow;
            internal short Reserved2;
            internal IntPtr Reserved2Pointer;
            internal IntPtr StandardInput;
            internal IntPtr StandardOutput;
            internal IntPtr StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            internal IntPtr Process;
            internal IntPtr Thread;
            internal uint ProcessId;
            internal uint ThreadId;
        }

        private const int SecurityImpersonation = 2;
        private const int TokenPrimary = 1;
        private const int TokenElevationClass = 20;

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            internal uint LowPart;
            internal int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenPrivileges
        {
            internal uint Count;
            internal Luid Luid;
            internal uint Attributes;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDefaultDllDirectories(uint directoryFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr AddDllDirectory(string newDirectory);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool RemoveDllDirectory(IntPtr cookie);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(
            string fileName,
            IntPtr file,
            uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr module);

        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(
            uint desiredAccess,
            bool inheritHandle,
            uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(
            IntPtr process,
            uint flags,
            StringBuilder executablePath,
            ref int size);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(
            IntPtr process,
            uint desiredAccess,
            out IntPtr token);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool LookupPrivilegeValue(string systemName, string name, out Luid luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAllPrivileges,
            ref TokenPrivileges newState, int bufferLength, out TokenPrivileges previousState, out uint returnLength);

        [DllImport("advapi32.dll", EntryPoint = "AdjustTokenPrivileges", SetLastError = true)]
        private static extern bool RestoreTokenPrivileges(IntPtr token, bool disableAllPrivileges,
            ref TokenPrivileges newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(
            IntPtr existingToken,
            uint desiredAccess,
            IntPtr tokenAttributes,
            int impersonationLevel,
            int tokenType,
            out IntPtr newToken);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            IntPtr token,
            int informationClass,
            ref TokenElevation information,
            int informationLength,
            out int returnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessWithTokenW(
            IntPtr token,
            uint logonFlags,
            string applicationName,
            StringBuilder commandLine,
            uint creationFlags,
            IntPtr environment,
            string currentDirectory,
            ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    }
}
