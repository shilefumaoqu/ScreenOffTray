using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using ScreenOffTray.SettingsUi;
using SetupResult = ScreenOffTray.Installer.InstallerProgram.SetupResult;

namespace ScreenOffTray.Installer
{
    internal sealed class InstallerWindow : Window
    {
        private const string DocumentUri = "https://screenofftray.invalid/installer";
        private readonly string profileDirectory;
        private readonly bool isUpgrade;
        private readonly Func<string, Action<int, string>, SetupResult> install;
        private readonly Func<string, string> finish;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16384 };
        private readonly WebView2CompositionControl web = new WebView2CompositionControl {
            DefaultBackgroundColor = System.Drawing.Color.Transparent
        };
        private readonly TaskCompletionSource<bool> bridgeReady =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> firstPaint =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly DispatcherTimer initializationTimer = new DispatcherTimer {
            Interval = TimeSpan.FromSeconds(12)
        };
        private string directory;
        private bool browserReady;
        private bool browserFailed;
        private bool initialized;
        private bool revealed;
        private bool installing;
        private bool finishing;
        private string finishError;
        private bool closed;
        private bool closingForRecovery;
        private bool requiresFallback;

        internal InstallerWindow(string profileDirectory, string directory, bool isUpgrade,
            Func<string, Action<int, string>, SetupResult> install, Func<string, string> finish)
        {
            if (install == null) throw new ArgumentNullException("install");
            if (finish == null) throw new ArgumentNullException("finish");

            this.profileDirectory = profileDirectory;
            this.directory = NormalizeDirectory(directory) ?? (directory ?? String.Empty);
            this.isUpgrade = isUpgrade;
            this.install = install;
            this.finish = finish;

            Title = "ScreenOffTray 安装程序";
            Width = 432;
            Height = 344;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;
            Top = -32000;
            ShowInTaskbar = false;
            Background = Brushes.Transparent;
            Content = web;
            Opacity = 0;
            initializationTimer.Tick += delegate {
                initializationTimer.Stop();
                if (!initialized && !closed) TriggerFallback();
            };
            Loaded += StartInitialization;
            Closed += FinishWindow;
        }

        internal bool RequiresFallback { get { return requiresFallback; } }
        internal SetupResult InstallResult { get; private set; }

        private void Reveal()
        {
            initializationTimer.Stop();
            WindowChrome.SetWindowChrome(this, new WindowChrome {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                GlassFrameThickness = new Thickness(-1),
                UseAeroCaptionButtons = false
            });

            IntPtr handle = new WindowInteropHelper(this).EnsureHandle();
            bool glass = NativeBackdrop.Apply(handle, false, false, SystemParameters.HighContrast);
            HwndSource source = HwndSource.FromHwnd(handle);
            if (source != null && source.CompositionTarget != null) {
                source.CompositionTarget.BackgroundColor = glass
                    ? Colors.Transparent
                    : Colors.White;
            }
            NativeBackdrop.Clip(handle, 22);
            Rect workArea = SystemParameters.WorkArea;
            Left = workArea.Left + (workArea.Width - Width) / 2;
            Top = workArea.Top + (workArea.Height - Height) / 2;
            ShowInTaskbar = true;
            Opacity = 1;
            revealed = true;
            Activate();
            web.Focus();
        }

        private void StartInitialization(object sender, RoutedEventArgs e)
        {
            if (SystemParameters.HighContrast) {
                TriggerFallback();
                return;
            }
            BeginBrowserInitialization();
        }

        private async void BeginBrowserInitialization()
        {
            try {
                initializationTimer.Start();
                var options = new CoreWebView2EnvironmentOptions {
                    AllowSingleSignOnUsingOSPrimaryAccount = false
                };
                string runtime = InstallerProgram.GetMachineWebViewRuntime();
                // Explicit process overrides keep elevated WebView2 off per-user paths and browser arguments.
                Environment.SetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", runtime);
                Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", profileDirectory);
                Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", "--no-first-run");
                Environment.SetEnvironmentVariable("WEBVIEW2_WAIT_FOR_SCRIPT_DEBUGGER", null);
                Environment.SetEnvironmentVariable("WEBVIEW2_PIPE_FOR_SCRIPT_DEBUGGER", null);
                var environment = await CoreWebView2Environment.CreateAsync(runtime, profileDirectory, options);
                if (closed) return;
                await web.EnsureCoreWebView2Async(environment);
                if (closed) return;

                CoreWebView2 browser = web.CoreWebView2;
                ConfigureBrowser(browser);
                byte[] page = Encoding.UTF8.GetBytes(CreatePage());
                browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                browser.WebResourceRequested += delegate(object sender, CoreWebView2WebResourceRequestedEventArgs args) {
                    if (String.Equals(args.Request.Uri, DocumentUri, StringComparison.Ordinal)) {
                        args.Response = environment.CreateWebResourceResponse(new MemoryStream(page, false), 200, "OK",
                            "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
                    } else if (!args.Request.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) {
                        args.Response = environment.CreateWebResourceResponse(new MemoryStream(new byte[0], false),
                            403, "Forbidden", "Content-Type: text/plain; charset=utf-8\r\nCache-Control: no-store");
                    }
                };
                browser.Navigate(DocumentUri);

                await bridgeReady.Task;
                if (closed || browserFailed) return;

                browserReady = true;
                initialized = true;
                initializationTimer.Stop();
                if (!Post(new { kind = "init", directory = directory, upgrade = isUpgrade })) return;
                await Task.WhenAny(firstPaint.Task, Task.Delay(1500));
                if (!closed && !browserFailed) Reveal();
            } catch (Exception) {
                TriggerFallback();
            }
        }

        private void ConfigureBrowser(CoreWebView2 browser)
        {
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.IsZoomControlEnabled = false;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsStatusBarEnabled = false;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false;
            browser.Settings.IsGeneralAutofillEnabled = false;
            browser.Settings.IsPasswordAutosaveEnabled = false;
            browser.Settings.AreDefaultScriptDialogsEnabled = false;
            browser.Settings.IsNonClientRegionSupportEnabled = true;

            browser.NavigationStarting += delegate(object sender, CoreWebView2NavigationStartingEventArgs args) {
                args.Cancel = !String.Equals(args.Uri, DocumentUri, StringComparison.Ordinal);
            };
            browser.NavigationCompleted += delegate(object sender, CoreWebView2NavigationCompletedEventArgs args) {
                if (!args.IsSuccess && !initialized) TriggerFallback();
            };
            browser.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs args) {
                args.Handled = true;
            };
            browser.PermissionRequested += delegate(object sender, CoreWebView2PermissionRequestedEventArgs args) {
                args.State = CoreWebView2PermissionState.Deny;
            };
            browser.DownloadStarting += delegate(object sender, CoreWebView2DownloadStartingEventArgs args) {
                args.Cancel = true;
            };
            browser.WindowCloseRequested += delegate {
                RequestUserClose();
            };
            browser.ProcessFailed += delegate(object sender, CoreWebView2ProcessFailedEventArgs args) {
                if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited ||
                    args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
                    BrowserUnavailable();
            };
            browser.WebMessageReceived += ReceiveWebMessage;
        }

        private string CreatePage()
        {
            string html = ReadTextResource("Installer.html");
            string htmlTag = "<html lang=\"zh-CN\">";
            const string scriptTag = "<script>";
            const string scriptEndTag = "</script>";
            int scriptStart = html.IndexOf(scriptTag, StringComparison.Ordinal);
            int scriptEnd = html.IndexOf(scriptEndTag, StringComparison.Ordinal);
            if (html.IndexOf(htmlTag, StringComparison.Ordinal) < 0 ||
                html.IndexOf("<head>", StringComparison.Ordinal) < 0 ||
                scriptStart < 0 || scriptEnd < scriptStart + scriptTag.Length ||
                html.IndexOf(scriptTag, scriptEnd + scriptEndTag.Length, StringComparison.Ordinal) >= 0)
                throw new InvalidDataException("The installer template has unexpected document structure.");

            string csp = "<meta http-equiv=\"Content-Security-Policy\" content=\"" +
                "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
                "img-src data:; connect-src 'none'; frame-src 'none'; object-src 'none'; " +
                "base-uri 'none'; form-action 'none'\">";
            string bridge = ReadTextResource("InstallerBridge.js");
            return (html.Substring(0, scriptStart + scriptTag.Length) + bridge + html.Substring(scriptEnd))
                .Replace(htmlTag, "<html lang=\"zh-CN\" data-surface=\"installer\" data-theme=\"light\">")
                .Replace("<head>", "<head>" + csp)
                .Replace("</head>", "<style>" + ReadTextResource("InstallerHost.css") + "</style></head>");
        }

        private void ReceiveWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (closed || browserFailed || !String.Equals(args.Source, DocumentUri, StringComparison.Ordinal) ||
                args.WebMessageAsJson.Length > 16384) return;

            try {
                WebMessage message = json.Deserialize<WebMessage>(args.WebMessageAsJson);
                if (message == null || String.IsNullOrEmpty(message.kind)) return;
                if (!revealed && message.kind != "ready" && message.kind != "painted") return;
                switch (message.kind) {
                    case "ready":
                        bridgeReady.TrySetResult(true);
                        break;
                    case "painted":
                        if (initialized) firstPaint.TrySetResult(true);
                        break;
                    case "browse":
                        BrowseDirectory();
                        break;
                    case "install":
                        StartInstall(message.value);
                        break;
                    case "finish":
                        FinishInstall();
                        break;
                    case "openLog":
                        OpenInstallLog();
                        break;
                    case "close":
                        RequestUserClose();
                        break;
                }
            } catch (Exception) {
                if (!initialized) TriggerFallback();
            }
        }

        private void BrowseDirectory()
        {
            if (!CanChooseDirectory()) return;
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog()) {
                dialog.Description = "选择 ScreenOffTray 安装位置";
                dialog.ShowNewFolderButton = true;
                dialog.SelectedPath = directory;
                if (dialog.ShowDialog(new NativeWindow(new WindowInteropHelper(this).Handle)) !=
                    System.Windows.Forms.DialogResult.OK) return;
                string selected = NormalizeDirectory(dialog.SelectedPath);
                if (selected == null) return;
                directory = selected;
                Post(new { kind = "directory", value = directory });
            }
        }

        private async void StartInstall(string requestedDirectory)
        {
            if (!CanChooseDirectory()) return;
            string selected = NormalizeDirectory(requestedDirectory);
            if (selected == null) {
                InstallResult = new SetupResult(7, error: "安装位置无效，请重新选择。");
                Post(new { kind = "failed", value = InstallResult.Message });
                return;
            }

            directory = selected;
            installing = true;
            try {
                InstallResult = await Task.Run(() => install(selected, ReportProgress));
            } catch (Exception error) {
                InstallResult = new SetupResult(InstallerProgram.NativeProcessFailure,
                    error: "安装程序发生错误。" + error.Message);
            } finally {
                installing = false;
            }

            if (closed) return;
            string kind = InstallResult.ExitCode == 0 ? "installed"
                : InstallResult.ExitCode == InstallerProgram.RebootRequired ? "reboot" : "failed";
            Post(new { kind = kind, value = InstallResult.Message, title = InstallResult.Title, hasLog = InstallResult.HasLog });
        }

        private bool CanChooseDirectory()
        {
            return initialized && !installing && !finishing &&
                (InstallResult == null ||
                    (InstallResult.ExitCode != 0 && InstallResult.ExitCode != InstallerProgram.RebootRequired));
        }

        private void OpenInstallLog()
        {
            if (!initialized || installing || finishing || InstallResult == null) return;
            try {
                string path = InstallerProgram.TryGetInstallLogPath(
                    InstallResult.LogPath, InstallerProgram.GetInstallerLogRoot());
                if (path == null) return;
                InstallerProgram.StartProcessAsDesktopUser(Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                    InstallerProgram.QuoteArgument(path), Environment.SystemDirectory);
            } catch (Exception error) {
                MessageBox.Show(this, "无法以普通权限打开安装日志。\r\n" + error.Message,
                    Title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ReportProgress(int percent, string phase)
        {
            Dispatcher.BeginInvoke(new Action(delegate {
                if (closed || !installing) return;
                Post(new {
                    kind = "progress",
                    percent = Math.Max(0, Math.Min(100, percent)),
                    phase = String.IsNullOrWhiteSpace(phase) ? "正在安装…" : phase
                });
            }));
        }

        private async void FinishInstall(bool recovering = false)
        {
            if (!initialized || installing || finishing || InstallResult == null ||
                InstallResult.ExitCode != 0) return;

            if (!recovering || finishError == null) {
                string selected = directory;
                finishing = true;
                try {
                    finishError = await Task.Run(() => finish(selected));
                } catch (Exception exception) {
                    finishError = "启动程序失败。" + exception.Message;
                } finally {
                    finishing = false;
                }
            }

            if (closed) return;
            if (finishError != null) {
                if (!recovering) {
                    Post(new { kind = "finishError", value = finishError, hasLog = InstallResult.HasLog });
                    return;
                }
                MessageBox.Show(this, finishError + "\r\n\r\n如仍未启动，请从开始菜单打开 ScreenOffTray。",
                    Title, MessageBoxButton.OK, MessageBoxImage.Error);
            }

            Close();
        }

        private void RequestUserClose()
        {
            if (installing || finishing) {
                Post(new { kind = "closeDenied" });
                return;
            }
            Close();
        }

        private bool Post(object message)
        {
            if (closed) return false;
            if (browserReady) {
                try {
                    string payload = json.Serialize(message);
                    CoreWebView2 browser = web.CoreWebView2;
                    if (browser != null) {
                        browser.PostWebMessageAsJson(payload);
                        return true;
                    }
                } catch (InvalidOperationException) {
                } catch (COMException) {
                }
            }
            BrowserUnavailable();
            return false;
        }

        private void BrowserUnavailable()
        {
            if (closed || closingForRecovery) return;
            browserReady = false;
            browserFailed = true;
            // Defer closing outside the WebView2 callback. A running operation reports its own result.
            if (!installing && !finishing)
                Dispatcher.BeginInvoke(new Action(RecoverUnavailableBrowser));
        }

        private void RecoverUnavailableBrowser()
        {
            if (closed || closingForRecovery || installing || finishing) return;
            if (InstallResult == null) {
                TriggerFallback();
                return;
            }

            closingForRecovery = true;
            if (InstallResult.ExitCode == 0) {
                FinishInstall(recovering: true);
                return;
            }

            bool reboot = InstallResult.ExitCode == InstallerProgram.RebootRequired;
            MessageBox.Show(this, InstallResult.NativeMessage, InstallResult.Title ?? Title, MessageBoxButton.OK,
                reboot ? MessageBoxImage.Information : MessageBoxImage.Error);
            Close();
        }

        private void TriggerFallback()
        {
            if (closed || closingForRecovery) return;
            closingForRecovery = true;
            requiresFallback = true;
            Close();
        }

        private void FinishWindow(object sender, EventArgs e)
        {
            closed = true;
            initializationTimer.Stop();
            bridgeReady.TrySetResult(false);
            firstPaint.TrySetResult(false);
            if (web != null) web.Dispose();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (installing || finishing) {
                e.Cancel = true;
                Post(new { kind = "closeDenied" });
            }
        }

        private static string NormalizeDirectory(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            try {
                string normalized = Path.GetFullPath(value.Trim());
                if (!Path.IsPathRooted(normalized)) return null;
                string volumeRoot = Path.GetPathRoot(normalized);
                if (!String.Equals(normalized, volumeRoot, StringComparison.OrdinalIgnoreCase))
                    normalized = normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (normalized.IndexOf('"') >= 0 || normalized.IndexOf('\0') >= 0 ||
                    normalized.IndexOf('\r') >= 0 || normalized.IndexOf('\n') >= 0) return null;
                return normalized;
            } catch (Exception) {
                return null;
            }
        }

        private static string ReadTextResource(string name)
        {
            using (Stream stream = typeof(InstallerWindow).Assembly.GetManifestResourceStream(name)) {
                if (stream == null) throw new InvalidDataException("Missing installer resource: " + name);
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                    return reader.ReadToEnd();
            }
        }

        private sealed class WebMessage
        {
            public string kind { get; set; }
            public string value { get; set; }
        }

        private sealed class NativeWindow : System.Windows.Forms.IWin32Window
        {
            internal NativeWindow(IntPtr handle) { Handle = handle; }
            public IntPtr Handle { get; private set; }
        }
    }
}
