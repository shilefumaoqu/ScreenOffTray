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
using System.Threading;
using System.Threading.Tasks;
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
        private const int UacCancelled = 1223;
        private const int MaximumDriverReceiptLength = 65536;

        private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
        private const uint LoadLibrarySearchSystem32 = 0x00000800;
        private const uint LoadLibrarySearchUserDirs = 0x00000400;
        private const uint ProcessQueryInformation = 0x0400;
        private const uint TokenAssignPrimary = 0x0001;
        private const uint TokenDuplicate = 0x0002;
        private const uint TokenQuery = 0x0008;
        private const uint TokenAllAccess = 0x000F01FF;

        private static Assembly webViewCore;
        private static Assembly webViewWpf;

        [STAThread]
        private static void Main(string[] args)
        {
            Environment.ExitCode = Run(args ?? new string[0]);
        }

        private static int Run(string[] args)
        {
            if (args.Length != 0)
                return RunExplicitCommandLine();

            if (IsElevated())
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
                }
                return RunNativeFallback(
                    isUpgrade,
                    isUpgrade && IsFirstInstallResumePending());
            }

            return RunInteractiveInstaller();
        }

        private static int RunExplicitCommandLine()
        {
            string commandLine = ReadExplicitArguments(Environment.CommandLine);
            if (IsElevated())
                return RunInnoSetup(commandLine);

            return RunInnoSetupElevated(commandLine);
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
            }
            if (isUpgrade && IsFirstInstallResumePending())
                return RunNativeFallback(true, true);
            if (IsElevated())
                return RunNativeFallback(isUpgrade, false);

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

            string profileDirectory;
            WebViewResources resources;
            try
            {
                profileDirectory = PrepareWebViewProfile();
                resources = LoadWebViewResources();
            }
            catch
            {
                return RunNativeFallback(isUpgrade, false);
            }

            using (resources)
            {
                InstallerWindow window;
                string lastInstalledDirectory = defaultDirectory;
                int lastExitCode = CancelledExitCode;
                try
                {
                    Func<string, Action<int, string>, Task<int>> install =
                        delegate(string selectedDirectory, Action<int, string> report)
                        {
                            lastInstalledDirectory = selectedDirectory;
                            return Task.Run(delegate
                            {
                                int result = InstallFromShell(selectedDirectory, isUpgrade, report);
                                lastExitCode = result;
                                if (result == 0)
                                    lastInstalledDirectory = selectedDirectory;
                                return result;
                            });
                        };
                    Func<string, string> finish =
                        delegate(string completionMessage)
                        {
                            if (lastExitCode != 0)
                                return "安装尚未确认完成，请查看安装日志。";
                            return FinishInstall(
                                lastInstalledDirectory,
                                isUpgrade,
                                !isUpgrade);
                        };

                    window = new InstallerWindow(profileDirectory, defaultDirectory, isUpgrade, install, finish);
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
                    return lastExitCode;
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
            if (IsElevated())
                return RunInnoSetup(BuildNativeArguments(resumeFirstInstall));

            int exitCode = RunInnoSetupElevated(
                BuildNativeArguments(resumeFirstInstall));
            if (exitCode != 0)
                return exitCode;

            string registeredDirectory;
            try
            {
                if (!TryReadRegisteredDirectory(out registeredDirectory))
                    return InnoLaunchFailure;
            }
            catch
            {
                return InnoLaunchFailure;
            }
            return FinishInstall(
                registeredDirectory,
                true,
                !isUpgrade || resumeFirstInstall) == null
                ? 0
                : InnoLaunchFailure;
        }

        private static string BuildNativeArguments(bool resumeFirstInstall)
        {
            var arguments = new List<string>
            {
                RestartExitCodeArgument
            };
            if (resumeFirstInstall)
                arguments.Add(ResumeFirstInstallArgument);
            return JoinArguments(arguments);
        }

        private static int InstallFromShell(
            string directory,
            bool isUpgrade,
            Action<int, string> report)
        {
            string normalized = NormalizeDirectory(directory);
            if (isUpgrade)
            {
                string registered;
                if (!TryReadRegisteredDirectory(out registered) ||
                    !SamePath(normalized, NormalizeDirectory(registered)))
                    return 7;
            }

            if (report != null)
                report(-1, "正在等待 Windows 安装确认…");

            string logPath = TryCreateProgressLog();
            var stop = new ManualResetEvent(false);
            Thread monitor = null;
            if (report != null && logPath != null)
            {
                monitor = new Thread(
                    new ThreadStart(delegate { MonitorProgressLog(logPath, report, stop); }))
                {
                    IsBackground = true,
                    Name = "ScreenOffTray installer progress"
                };
                monitor.Start();
            }

            int exitCode;
            try
            {
                exitCode = IsElevated()
                    ? RunSilentInstall(normalized, logPath)
                    : RunInnoSetupElevated(
                        JoinArguments(BuildSilentArguments(normalized, logPath)));
            }
            finally
            {
                stop.Set();
                if (monitor != null)
                    monitor.Join(2000);
            }
            stop.Dispose();

            if (report != null)
            {
                if (exitCode == 0)
                    report(100, "安装完成");
                else if (exitCode == 3010)
                    report(100, "安装完成，需要重启电脑");
                else
                    report(-1, "安装未完成，退出码 " + exitCode);
            }
            return exitCode;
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

        private static int RunSilentInstall(string directory, string logPath)
        {
            return RunInnoSetup(JoinArguments(BuildSilentArguments(directory, logPath)));
        }

        // The launcher never runs elevated. Elevation is granted to the native
        // Inno Setup payload only, so a .NET configuration file dropped next to
        // the launcher cannot execute code with an administrator token.
        private static int RunInnoSetupElevated(string arguments)
        {
            arguments = AddInnoLaunchSuppression(arguments);
            ProtectedPayload payload = null;
            try
            {
                payload = ExtractInnoSetup();
                var start = new ProcessStartInfo(payload.ExecutablePath, arguments)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = payload.DirectoryPath
                };
                using (Process setup = Process.Start(start))
                {
                    if (setup == null)
                        return InnoLaunchFailure;
                    setup.WaitForExit();
                    return setup.ExitCode;
                }
            }
            catch (Win32Exception ex)
            {
                return ex.NativeErrorCode == UacCancelled ? UacCancelled : InnoLaunchFailure;
            }
            catch
            {
                return InnoLaunchFailure;
            }
            finally
            {
                if (payload != null)
                    payload.Dispose();
            }
        }

        private static int RunInnoSetup(string arguments)
        {
            if (!IsElevated())
                return InnoLaunchFailure;

            arguments = AddInnoLaunchSuppression(arguments);
            ProtectedPayload payload = null;
            try
            {
                payload = ExtractInnoSetup();
                var start = new ProcessStartInfo(payload.ExecutablePath, arguments)
                {
                    UseShellExecute = false,
                    WorkingDirectory = payload.DirectoryPath,
                    CreateNoWindow = false,
                    WindowStyle = ProcessWindowStyle.Normal
                };
                using (Process setup = Process.Start(start))
                {
                    if (setup == null)
                        return InnoLaunchFailure;
                    setup.WaitForExit();
                    return setup.ExitCode;
                }
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == UacCancelled)
                    return UacCancelled;
                return InnoLaunchFailure;
            }
            catch
            {
                return InnoLaunchFailure;
            }
            finally
            {
                if (payload != null)
                    payload.Dispose();
            }
        }

        private static WebViewResources LoadWebViewResources()
        {
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenOffTray", "InstallerShell", "Native");
            DirectorySecurity security = BuildDirectorySecurity(false);
            EnsureDirectory(root, security);
            RejectReparsePoints(root);

            string staging = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging, security);
            RejectReparsePoints(staging);

            string loaderPath = Path.Combine(staging, WebViewLoaderResource);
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

                return new WebViewResources(staging, loader, cookie, loaderLock);
            }
            catch
            {
                if (loader != IntPtr.Zero)
                    FreeLibrary(loader);
                if (cookie != IntPtr.Zero)
                    RemoveDllDirectory(cookie);
                if (loaderLock != null)
                    loaderLock.Dispose();
                TryDeleteOwnedDirectory(staging, root);
                throw;
            }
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

            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenOffTray", "InstallerShell", "Native");
            TryDeleteOwnedDirectory(staging, root);
        }

        private static string PrepareWebViewProfile()
        {
            string profile = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenOffTray", "InstallerShell", "WebView2");
            EnsureDirectory(profile, BuildDirectorySecurity(false));
            RejectReparsePoints(profile);
            return profile;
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

            bool elevated = IsElevated();
            string root = elevated
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "ScreenOffTray.Installer", "Staging")
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ScreenOffTray", "InstallerShell", "Staging");
            DirectorySecurity security = BuildDirectorySecurity(elevated);
            EnsureDirectory(root, security);
            RejectReparsePoints(root);

            string staging = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging, security);
            RejectReparsePoints(staging);
            // Name the staged payload like the product setup so the elevation
            // prompt shows a recognizable program instead of "InnoSetup.exe".
            string path = Path.Combine(staging, StagedSetupFileName());
            try
            {
                var fileSecurity = BuildFileSecurity(elevated);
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
                    bool restricted = false;
                    if (!elevated)
                    {
                        // The launcher runs as a normal user, so the staging folder
                        // starts writable. Close it down to read+execute before the
                        // elevated launch, so a side-by-side DLL cannot be planted.
                        // Best effort: a filesystem that rejects the ACL change must
                        // not fail the installation.
                        try
                        {
                            Directory.SetAccessControl(staging, BuildStagingSecurity());
                            restricted = true;
                        }
                        catch
                        {
                        }
                    }
                    return new ProtectedPayload(staging, path, root, heldOpen, restricted, security);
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

        // The elevated native setup writes this log; the unelevated launcher only
        // reads the phase markers out of it.
        private static string TryCreateProgressLog()
        {
            try
            {
                string root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ScreenOffTray", "InstallerShell", "Logs");
                EnsureDirectory(root, BuildDirectorySecurity(false));
                RejectReparsePoints(root);

                string requestRoot = Path.Combine(root, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(requestRoot, BuildDirectorySecurity(false));
                RejectReparsePoints(requestRoot);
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
            Action<int, string> report,
            ManualResetEvent stop)
        {
            long offset = 0;
            var pending = new List<byte>();
            while (!stop.WaitOne(120))
                ReadProgress(path, ref offset, pending, report, false);
            ReadProgress(path, ref offset, pending, report, true);
        }

        private static void ReadProgress(
            string path,
            ref long offset,
            List<byte> pending,
            Action<int, string> report,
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

        private static void ReportProgressLine(string line, Action<int, string> report)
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
            report(percent, ProgressPhase(percent));
        }

        private static string ProgressPhase(int percent)
        {
            if (percent < 20) return "正在核对安装条件…";
            if (percent < 90) return "正在写入程序与显示组件…";
            if (percent < 95) return "正在完成文件核验…";
            if (percent < 100) return "正在配置显示组件…";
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
                        !SamePath(directory, NormalizeDirectory(registered)))
                        return "安装记录已变化，未自动启动新版程序。";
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
            if (IsElevated())
            {
                int nativeError;
                result = StartVerifiedAsShellUser(directory, arguments, out nativeError);
                if (nativeError != 0)
                    return "文件已安装，但无法以原用户身份启动。请从开始菜单打开 ScreenOffTray，不要重复安装显示驱动。";
            }
            else
            {
                result = StartVerifiedDirect(directory, arguments);
            }

            if (result == 0 || result == 10)
                return null;
            return "文件已安装，但15秒内未收到完整启动确认。请先核对托盘；若未启动，可从开始菜单重试，不要重复安装显示驱动。";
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

        private static int StartVerifiedDirect(string directory, string arguments)
        {
            try
            {
                string executable = Path.Combine(directory, "ScreenOffTray.exe");
                var start = new ProcessStartInfo(executable, arguments)
                {
                    UseShellExecute = false,
                    WorkingDirectory = directory,
                    CreateNoWindow = true
                };
                using (Process process = Process.Start(start))
                    return process != null && process.WaitForExit(20000)
                        ? process.ExitCode
                        : 11;
            }
            catch
            {
                return 11;
            }
        }

        private static int StartVerifiedAsShellUser(
            string directory,
            string arguments,
            out int nativeError)
        {
            nativeError = 0;
            IntPtr shellWindow = GetShellWindow();
            if (shellWindow == IntPtr.Zero)
            {
                nativeError = 1;
                return 11;
            }

            uint shellPid;
            GetWindowThreadProcessId(shellWindow, out shellPid);
            IntPtr process = OpenProcess(ProcessQueryInformation, false, shellPid);
            if (process == IntPtr.Zero)
            {
                nativeError = Marshal.GetLastWin32Error();
                return 11;
            }

            IntPtr token = IntPtr.Zero;
            IntPtr primary = IntPtr.Zero;
            Process launched = null;
            try
            {
                if (!OpenProcessToken(
                    process,
                    TokenAssignPrimary | TokenDuplicate | TokenQuery,
                    out token))
                {
                    nativeError = Marshal.GetLastWin32Error();
                    return 11;
                }
                if (!DuplicateTokenEx(
                    token,
                    TokenAllAccess,
                    IntPtr.Zero,
                    SecurityImpersonation,
                    TokenPrimary,
                    out primary))
                {
                    nativeError = Marshal.GetLastWin32Error();
                    return 11;
                }

                var elevation = new TokenElevation();
                int returned;
                if (GetTokenInformation(
                    primary,
                    TokenElevationClass,
                    ref elevation,
                    Marshal.SizeOf(typeof(TokenElevation)),
                    out returned) &&
                    elevation.TokenIsElevated != 0)
                {
                    nativeError = 5;
                    return 11;
                }

                string executable = Path.Combine(directory, "ScreenOffTray.exe");
                string commandLine = QuoteArgument(executable) + " " + arguments;
                var startup = new StartupInfo();
                startup.Size = Marshal.SizeOf(typeof(StartupInfo));
                ProcessInformation info;
                if (!CreateProcessWithTokenW(
                    primary,
                    0,
                    executable,
                    new StringBuilder(commandLine),
                    0,
                    IntPtr.Zero,
                    directory,
                    ref startup,
                    out info))
                {
                    nativeError = Marshal.GetLastWin32Error();
                    return 11;
                }

                CloseHandle(info.Thread);
                CloseHandle(info.Process);
                try
                {
                    launched = Process.GetProcessById((int)info.ProcessId);
                    return launched.WaitForExit(20000) ? launched.ExitCode : 11;
                }
                finally
                {
                    if (launched != null)
                        launched.Dispose();
                }
            }
            finally
            {
                if (primary != IntPtr.Zero)
                    CloseHandle(primary);
                if (token != IntPtr.Zero)
                    CloseHandle(token);
                CloseHandle(process);
            }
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

        private static DirectorySecurity BuildDirectorySecurity(bool administratorOnly)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            const InheritanceFlags inheritance =
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            const PropagationFlags propagation = PropagationFlags.None;
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            security.AddAccessRule(new FileSystemAccessRule(
                system,
                FileSystemRights.FullControl,
                inheritance,
                propagation,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                administrators,
                FileSystemRights.FullControl,
                inheritance,
                propagation,
                AccessControlType.Allow));
            if (administratorOnly)
            {
                security.SetOwner(administrators);
            }
            else
            {
                SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
                security.AddAccessRule(new FileSystemAccessRule(
                    user,
                    FileSystemRights.FullControl,
                    inheritance,
                    propagation,
                    AccessControlType.Allow));
            }
            return security;
        }

        private static FileSecurity BuildFileSecurity(bool administratorOnly)
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            security.AddAccessRule(new FileSystemAccessRule(
                system, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                administrators, FileSystemRights.FullControl, AccessControlType.Allow));
            if (administratorOnly)
            {
                security.SetOwner(administrators);
            }
            else
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    WindowsIdentity.GetCurrent().User,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
            }
            return security;
        }

        // Read+execute plus delete (so the launcher can still clean up), but no
        // create/modify rights: a medium-integrity process cannot plant a DLL
        // next to the payload that is about to run elevated.
        private static DirectorySecurity BuildStagingSecurity()
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            const InheritanceFlags inheritance =
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            const PropagationFlags propagation = PropagationFlags.None;
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                inheritance,
                propagation,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                inheritance,
                propagation,
                AccessControlType.Allow));
            SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
            security.AddAccessRule(new FileSystemAccessRule(
                user,
                FileSystemRights.ReadAndExecute |
                    FileSystemRights.Delete |
                    FileSystemRights.DeleteSubdirectoriesAndFiles,
                inheritance,
                propagation,
                AccessControlType.Allow));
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
                    Directory.Delete(full, true);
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

        private static void AssertFileHash(string path, byte[] expected)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                AssertFileHash(file, expected);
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

        private static string QuoteArgument(string value)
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
            private readonly IntPtr loader;
            private readonly IntPtr cookie;
            private readonly FileStream loaderLock;
            private bool disposed;

            internal WebViewResources(
                string staging,
                IntPtr loader,
                IntPtr cookie,
                FileStream loaderLock)
            {
                this.staging = staging;
                this.loader = loader;
                this.cookie = cookie;
                this.loaderLock = loaderLock;
            }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                ShutdownWebViewResources(staging, loader, cookie, loaderLock);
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
            private readonly bool restricted;
            private readonly DirectorySecurity originalSecurity;
            private bool disposed;

            internal ProtectedPayload(
                string directory,
                string executable,
                string root,
                FileStream heldOpen,
                bool restricted,
                DirectorySecurity originalSecurity)
            {
                DirectoryPath = directory;
                ExecutablePath = executable;
                this.root = root;
                this.heldOpen = heldOpen;
                this.restricted = restricted;
                this.originalSecurity = originalSecurity;
            }

            internal string DirectoryPath { get; private set; }
            internal string ExecutablePath { get; private set; }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                heldOpen.Dispose();
                if (restricted)
                {
                    // Reopen write access for cleanup only, after the payload ran.
                    try
                    {
                        if (originalSecurity != null)
                            Directory.SetAccessControl(DirectoryPath, originalSecurity);
                    }
                    catch
                    {
                    }
                }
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

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(
            IntPtr process,
            uint desiredAccess,
            out IntPtr token);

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

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ConvertStringSidToSid(
            string stringSid,
            out IntPtr sid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
