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
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using ScreenOffTray.SettingsUi;

namespace ScreenOffTray.Installer
{
    internal sealed class InstallerWindow : Window
    {
        private const string DocumentUri = "https://screenofftray.invalid/installer";
        private const string IconSource = "src=\"../../../app_main/ScreenOffTray.Settings/Assets/app-icon.png\"";
        private readonly string profileDirectory;
        private readonly bool isUpgrade;
        private readonly Func<string, Action<int, string>, Task<int>> install;
        private readonly Func<string, string> finish;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16384 };
        private readonly WebView2CompositionControl web = new WebView2CompositionControl {
            DefaultBackgroundColor = System.Drawing.Color.Transparent
        };
        private readonly TaskCompletionSource<bool> bridgeReady =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private string directory;
        private bool browserReady;
        private bool initialized;
        private bool installing;
        private bool finishing;
        private bool closed;
        private bool fallbackClose;
        private bool requiresFallback;

        internal InstallerWindow(string profileDirectory, string directory, bool isUpgrade,
            Func<string, Action<int, string>, Task<int>> install, Func<string, string> finish)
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
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Brushes.Transparent;
            Content = web;
            Opacity = 0;
            WindowChrome.SetWindowChrome(this, new WindowChrome {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                GlassFrameThickness = new Thickness(-1),
                UseAeroCaptionButtons = false
            });

            SourceInitialized += ApplyNativeSurface;
            Loaded += StartInitialization;
            Closed += FinishWindow;
        }

        internal bool RequiresFallback { get { return requiresFallback; } }

        private void ApplyNativeSurface(object sender, EventArgs e)
        {
            IntPtr handle = new WindowInteropHelper(this).EnsureHandle();
            bool dark = SystemDark();
            bool glass = NativeBackdrop.Apply(handle, dark, false, SystemParameters.HighContrast);
            HwndSource source = HwndSource.FromHwnd(handle);
            if (source != null && source.CompositionTarget != null) {
                source.CompositionTarget.BackgroundColor = glass
                    ? Colors.Transparent
                    : dark ? Color.FromRgb(14, 15, 18) : Colors.White;
            }
            NativeBackdrop.Clip(handle, 22);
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
                var options = new CoreWebView2EnvironmentOptions {
                    AllowSingleSignOnUsingOSPrimaryAccount = false
                };
                var environment = await CoreWebView2Environment.CreateAsync(null, profileDirectory, options);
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

                if (await Task.WhenAny(bridgeReady.Task, Task.Delay(12000)) != bridgeReady.Task)
                    throw new TimeoutException("Installer page did not become ready.");
                await bridgeReady.Task;
                if (closed) return;

                browserReady = true;
                initialized = true;
                Post(new { kind = "init", directory = directory, upgrade = isUpgrade });
                Opacity = 1;
                Activate();
                web.Focus();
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
                if (!initialized && (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited ||
                    args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited))
                    TriggerFallback();
            };
            browser.WebMessageReceived += ReceiveWebMessage;
        }

        private string CreatePage()
        {
            string html = ReadTextResource("Installer.html");
            string htmlTag = "<html lang=\"zh-CN\">";
            string styleMarker = "<!-- APP_STYLE -->";
            string scriptMarker = "/* APP_SCRIPT */";
            if (html.IndexOf(htmlTag, StringComparison.Ordinal) < 0 ||
                html.IndexOf(styleMarker, StringComparison.Ordinal) < 0 ||
                html.IndexOf(scriptMarker, StringComparison.Ordinal) < 0 ||
                html.IndexOf(IconSource, StringComparison.Ordinal) < 0)
                throw new InvalidDataException("Installer HTML does not contain the expected host markers.");

            string csp = "<meta http-equiv=\"Content-Security-Policy\" content=\"" +
                "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
                "img-src data:; connect-src 'none'; frame-src 'none'; object-src 'none'; " +
                "base-uri 'none'; form-action 'none'\"><style>" +
                ReadTextResource("InstallerHost.css") + "</style>";

            return html
                .Replace(htmlTag, "<html lang=\"zh-CN\" data-surface=\"installer\" data-theme=\"" +
                    (SystemDark() ? "dark" : "light") + "\">")
                .Replace(styleMarker, csp)
                .Replace(scriptMarker, ReadTextResource("InstallerBridge.js"))
                .Replace(IconSource, "src=\"" + ReadPngDataUrl("app-icon.png") + "\"");
        }

        private void ReceiveWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (closed || !String.Equals(args.Source, DocumentUri, StringComparison.Ordinal) ||
                args.WebMessageAsJson.Length > 16384) return;

            try {
                WebMessage message = json.Deserialize<WebMessage>(args.WebMessageAsJson);
                if (message == null || String.IsNullOrEmpty(message.kind)) return;
                switch (message.kind) {
                    case "ready":
                        bridgeReady.TrySetResult(true);
                        break;
                    case "browse":
                        BrowseDirectory();
                        break;
                    case "install":
                        StartInstall(message.value);
                        break;
                    case "finish":
                        FinishInstall(message.value);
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
            if (!initialized || installing || isUpgrade) return;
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
            if (!initialized || installing || finishing) return;
            string selected = isUpgrade ? directory : NormalizeDirectory(requestedDirectory);
            if (selected == null) {
                Post(new { kind = "failed", value = "安装位置无效，请重新选择。" });
                return;
            }

            directory = selected;
            installing = true;
            try {
                int nativeCode = await install(directory, ReportProgress);
                if (closed) return;
                installing = false;
                if (nativeCode == 0) Post(new { kind = "installed" });
                else if (nativeCode == 3010) Post(new { kind = "reboot" });
                else Post(new {
                    kind = "failed",
                    value = isUpgrade
                        ? "升级程序返回错误代码 " + nativeCode + "，请返回后重试。"
                        : "安装程序返回错误代码 " + nativeCode + "，请返回后重试。"
                });
            } catch (Exception error) {
                installing = false;
                if (!closed) {
                    string detail = String.IsNullOrWhiteSpace(error.Message)
                        ? "安装程序发生未知错误，请返回后重试。"
                        : error.Message;
                    Post(new { kind = "failed", value = detail });
                }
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

        private void FinishInstall(string requestedDirectory)
        {
            if (!initialized || installing || finishing) return;
            string selected = isUpgrade ? directory : NormalizeDirectory(requestedDirectory);
            if (selected == null) {
                Post(new { kind = "finishError", value = "安装位置无效，请重新选择。" });
                return;
            }

            directory = selected;
            finishing = true;
            try {
                string error = finish(directory);
                if (error == null) {
                    finishing = false;
                    Close();
                    return;
                }
                finishing = false;
                Post(new {
                    kind = "finishError",
                    value = String.IsNullOrWhiteSpace(error) ? "启动程序失败，请重试。" : error
                });
            } catch (Exception exception) {
                finishing = false;
                Post(new {
                    kind = "finishError",
                    value = String.IsNullOrWhiteSpace(exception.Message)
                        ? "启动程序失败，请重试。"
                        : exception.Message
                });
            }
        }

        private void RequestUserClose()
        {
            if (installing || finishing) {
                Post(new { kind = "closeDenied" });
                return;
            }
            Close();
        }

        private void Post(object message)
        {
            if (closed || !browserReady) return;
            try {
                web.CoreWebView2.PostWebMessageAsJson(json.Serialize(message));
            } catch (Exception error) {
                if (error is InvalidOperationException || error is COMException ||
                    error is ObjectDisposedException) {
                    browserReady = false;
                    if (!initialized) TriggerFallback();
                } else {
                    throw;
                }
            }
        }

        private void TriggerFallback()
        {
            if (closed || fallbackClose) return;
            fallbackClose = true;
            requiresFallback = true;
            Close();
        }

        private void FinishWindow(object sender, EventArgs e)
        {
            closed = true;
            bridgeReady.TrySetResult(false);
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

        private static string ReadPngDataUrl(string name)
        {
            using (Stream stream = typeof(InstallerWindow).Assembly.GetManifestResourceStream(name)) {
                if (stream == null) throw new InvalidDataException("Missing installer resource: " + name);
                using (var buffer = new MemoryStream()) {
                    stream.CopyTo(buffer);
                    return "data:image/png;base64," + Convert.ToBase64String(buffer.ToArray());
                }
            }
        }

        private static bool SystemDark()
        {
            return Object.Equals(Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1), 0);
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
