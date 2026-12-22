#if TEMPLATE_UI
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using ScreenOffTray.SettingsTransport;

namespace ScreenOffTray.SettingsUi
{
    internal sealed class TemplateWindow : Window
    {
        private const string DocumentUri = "https://screenofftray.invalid/ui";
        private const int SettingsCompositorTimeoutMilliseconds = 2200;
        private readonly SettingsClient client;
        private readonly bool tray;
        private readonly int anchorX, anchorY;
        private WebView2CompositionControl web = CreateBrowserControl();
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = Frames.MaximumBytes, RecursionLimit = 20 };
        private TaskCompletionSource<bool> loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> presented = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ApplicationIcons applicationIcons;
        private readonly HashSet<string> publishedIcons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool playbackVisible, whitelistChanging;
        private bool WhitelistBusy { get { return !disconnected && (whitelistChanging || (live != null && live.SavingWhitelist)); } }
        private ViewState live;
        private bool closed, shown, safeClose, endingPreparation, disconnected, busy, capture, registeringTray;
        private long warningAcknowledged;
        private bool trayCloaked;
        private int trayHeight;
        private bool browserReady, recovering, recoveryQueued;
        private string browserLanguage, browserProfile, presentationPage;
        private FormValues presentationDraft;
        private string lastSurfaceError;
        private DateTime lastSurfaceErrorUtc;
        private Button recoveryNotice;
        private TaskCompletionSource<bool> repainted;

        internal ViewState LastState { get { return live; } }
        internal bool WasPresented { get { return shown; } }
        internal bool IsDisconnected { get { return disconnected; } }

        internal TemplateWindow(SettingsClient client, bool tray, int x, int y)
        {
            this.client = client;
            this.tray = tray;
            if (!tray) {
                applicationIcons = new ApplicationIcons(Dispatcher);
                applicationIcons.Changed += PublishPlaybackIcons;
            }
            anchorX = x;
            anchorY = y;
            Title = "ScreenOffTray";
            Width = tray ? 288 : 728;
            Height = tray ? 308 : 518;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = tray ? WindowStartupLocation.Manual : WindowStartupLocation.CenterScreen;
            ShowActivated = false;
            ShowInTaskbar = false;
            Topmost = tray;
            Background = Brushes.Transparent;
            Content = tray ? (UIElement)web : CreateSettingsContent();
            Opacity = 0;
            WindowChrome.SetWindowChrome(this, new WindowChrome {
                CaptionHeight = 0, ResizeBorderThickness = new Thickness(0), CornerRadius = new CornerRadius(0),
                GlassFrameThickness = new Thickness(-1), UseAeroCaptionButtons = false
            });
            Deactivated += delegate { if (tray && shown && !busy) CloseNow(); };
            StateChanged += delegate { if (tray && WindowState == WindowState.Minimized) CloseNow(); };
            Closed += delegate {
                closed = true;
                presented.TrySetResult(false);
                client.Received -= Receive;
                client.Disconnected -= Disconnected;
                SystemEvents.UserPreferenceChanged -= UserPreferenceChanged;
                if (!tray) client.Notify(new Packet { Kind = "capture", Flag = false });
                if (applicationIcons != null) applicationIcons.Dispose();
                web.Dispose();
            };
        }

        internal async Task<bool> Open(string language)
        {
            try {
                if (tray) PrepareTrayWindow();
                Show();
                browserLanguage = language;
                browserProfile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ScreenOffTray", "WebView2");
                var start = InitializeBrowser(browserProfile, browserLanguage, !tray);
                if (await Task.WhenAny(start, Task.Delay(8000)) != start) { CloseNow(); return false; }
                await start;
                if (closed) return false;
                browserReady = true;
                client.Received += Receive;
                client.Disconnected += Disconnected;
                SystemEvents.UserPreferenceChanged += UserPreferenceChanged;
                client.StartReceiving();
                if (await Task.WhenAny(presented.Task, Task.Delay(6000)) != presented.Task || !await presented.Task) {
                    CloseNow();
                    return false;
                }
                return true;
            } catch (Exception) {
                CloseNow();
                return false;
            }
        }

        private static WebView2CompositionControl CreateBrowserControl()
        { return new WebView2CompositionControl { DefaultBackgroundColor = System.Drawing.Color.Transparent }; }

        private async Task InitializeBrowser(string profile, string language, bool startingSettings = false)
        {
            var control = web;
            var documentLoaded = loaded;
            var options = new CoreWebView2EnvironmentOptions { AllowSingleSignOnUsingOSPrimaryAccount = false };
            var environment = await CoreWebView2Environment.CreateAsync(null, profile, options);
            if (closed || web != control) return;
            Task compositor = control.EnsureCoreWebView2Async(environment);
            // A rapid reopen can wait for the previous composition controller even after its window closes.
            if (startingSettings && await Task.WhenAny(compositor, Task.Delay(SettingsCompositorTimeoutMilliseconds)) != compositor) {
                ObserveLateCompositorFailure(compositor);
                throw new TimeoutException("Settings composition controller did not become ready");
            }
            await compositor;
            if (closed || web != control) return;
            var browser = control.CoreWebView2;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.IsZoomControlEnabled = false;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsStatusBarEnabled = false;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false;
            browser.Settings.IsGeneralAutofillEnabled = false;
            browser.Settings.IsPasswordAutosaveEnabled = false;
            browser.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs e) { e.Handled = true; };
            browser.PermissionRequested += delegate(object sender, CoreWebView2PermissionRequestedEventArgs e) {
                e.State = CoreWebView2PermissionState.Deny;
            };
            bool initialNavigation = true;
            browser.NavigationStarting += delegate(object sender, CoreWebView2NavigationStartingEventArgs e) {
                e.Cancel = !initialNavigation || !String.Equals(e.Uri, DocumentUri, StringComparison.Ordinal);
                initialNavigation = false;
            };
            browser.NavigationCompleted += delegate(object sender, CoreWebView2NavigationCompletedEventArgs e) {
                if (!e.IsSuccess) documentLoaded.TrySetException(new InvalidOperationException(e.WebErrorStatus.ToString()));
            };
            browser.ProcessFailed += delegate(object sender, CoreWebView2ProcessFailedEventArgs e) {
                if (!tray && web == control && (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                    e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited))
                    Dispatcher.BeginInvoke(new Action(RecoverSettingsSurface));
            };
            browser.WebMessageReceived += delegate(object sender, CoreWebView2WebMessageReceivedEventArgs e) {
                if (web == control) ReceiveWebMessage(e);
            };
            var version = FileVersionInfo.GetVersionInfo(typeof(TemplateWindow).Assembly.Location);
            string settings = ReadResource("Settings.html")
                .Replace("<html lang=\"zh-CN\">", "<html lang=\"" + language + "\" data-surface=\"" +
                    (tray ? "tray" : "settings") + "\" data-language=\"" + language +
                    "\" data-version=\"" + version.FileMajorPart + "." + version.FileMinorPart + "." + version.FileBuildPart +
                    "\" data-system-dark=\"" + (SystemDark() ? "true" : "false") + "\">")
                .Replace("<!-- APP_STYLE -->", "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; connect-src 'none'; form-action 'none'; base-uri 'none'\"><style>" + ReadResource("Host.css") + "</style>")
                .Replace("/* APP_SCRIPT */", ReadResource("Host.js"))
                .Replace("<!-- RELEASE_HISTORY -->", json.Serialize(ReleaseHistory.Read()).Replace("<", "\\u003c"));
            byte[] page = Encoding.UTF8.GetBytes(settings);
            browser.AddWebResourceRequestedFilter(DocumentUri, CoreWebView2WebResourceContext.Document);
            browser.WebResourceRequested += delegate(object sender, CoreWebView2WebResourceRequestedEventArgs e) {
                if (!String.Equals(e.Request.Uri, DocumentUri, StringComparison.Ordinal)) return;
                e.Response = environment.CreateWebResourceResponse(new MemoryStream(page, false), 200, "OK",
                    "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            };
            browser.Navigate(DocumentUri);
            await documentLoaded.Task;
        }

        private static string ReadResource(string name)
        {
            using (var stream = typeof(TemplateWindow).Assembly.GetManifestResourceStream("ScreenOffTray.Template." + name))
            using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
        }

        private static void ObserveLateCompositorFailure(Task compositor)
        {
            compositor.ContinueWith(failed => failed.Exception.Handle(error => true),
                System.Threading.CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        private void Receive(Packet packet)
        {
            Dispatcher.BeginInvoke(new Action(delegate {
                if (closed) return;
                switch (packet.Kind) {
                    case "state":
                        if (packet.State == null || (live != null && packet.State.Version <= live.Version)) return;
                        live = packet.State;
                        Post(packet);
                        PublishPlaybackIcons();
                        if (!tray && endingPreparation && live.CanClose && !WhitelistBusy) CloseNow();
                        break;
                    case "error": Error(packet.Error); break;
                    case "key":
                        HotkeyBinding binding; string error;
                        if (!capture || packet.Up) break;
                        if (HotkeyBinding.TryCreate(packet.Modifiers, packet.Key, out binding, out error))
                            Post(new Packet { Kind = "hotkey", Error = binding.Serialize() });
                        else if (packet.Key < 0x10 || packet.Key > 0x12) Error(error);
                        break;
                    case "probeShortcut":
                        if (!tray) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
                            new Action(() => ConfirmShortcut(packet.ShortcutTicket)));
                        break;
                    case "activate":
                        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                        if (shown) Activate();
                        break;
                    case "displayReturned":
                        if (recovering) recoveryQueued = true;
                        else RecoverSettingsSurface();
                        break;
                    case "reconnected":
                        if (tray) { CloseNow(); break; }
                        warningAcknowledged = 0;
                        Post(packet);
                        // A display-return notification may have been dropped with the old pipe.
                        RecoverSettingsSurface();
                        break;
                    case "close":
                        if (!tray || !busy) CloseNow();
                        break;
                }
            }));
        }

        private async void ConfirmShortcut(long ticket)
        {
            if (!shown || !IsActive || closed || disconnected || !browserReady || recovering) return;
            var control = web;
            try {
                string canTurnOff = await control.CoreWebView2.ExecuteScriptAsync("document.activeElement?.id !== 'hotkeyInput'");
                if (canTurnOff == "true" && web == control && browserReady && !recovering && !capture && IsActive && !closed && !disconnected)
                    await client.Command(new Packet { Kind = "shortcutOff", ShortcutTicket = ticket });
            } catch (Exception) { /* A closing renderer or pipe cannot confirm the shortcut. */ }
        }

        private void Disconnected()
        {
            Dispatcher.BeginInvoke(new Action(delegate {
                if (closed) return;
                disconnected = true;
                if (tray || !shown) { CloseNow(); return; }
                Post(new Packet { Kind = "disconnect" });
                Error("连接已断开，请关闭后重新打开设置。 / Connection lost. Close and reopen Settings.");
            }));
        }

        private void Post(Packet value)
        {
            if (!closed && browserReady) PostBrowserJson(json.Serialize(value));
        }

        private void PostBrowserJson(string value)
        {
            if (closed || !browserReady) return;
            try { web.CoreWebView2.PostWebMessageAsJson(value); }
            catch (InvalidOperationException) { BrowserUnavailable(); }
            catch (COMException) { BrowserUnavailable(); }
        }

        private void BrowserUnavailable()
        {
            browserReady = false;
            if (tray) CloseNow();
            else if (shown && !recovering) Dispatcher.BeginInvoke(new Action(RecoverSettingsSurface));
        }

        private void Error(string message)
        {
            lastSurfaceError = message;
            lastSurfaceErrorUtc = DateTime.UtcNow;
            Post(new Packet { Kind = "error", Error = message });
        }

        private void RememberPresentation(Dictionary<string, object> snapshot)
        {
            if (snapshot == null) return;
            object page, draft;
            presentationPage = snapshot.TryGetValue("Page", out page) ? page as string : null;
            presentationDraft = snapshot.TryGetValue("Draft", out draft) && draft != null ? ReadForm(draft) : null;
        }

        private async void ReceiveWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (closed || e.Source != DocumentUri || e.WebMessageAsJson.Length > 16384) return;
            try {
                var message = json.Deserialize<WebMessage>(e.WebMessageAsJson);
                if (message == null) return;
                if (message.kind == "loaded") { loaded.TrySetResult(true); return; }
                if (message.kind == "theme") { ApplyTheme(message.value as string); return; }
                if (live == null) return;
                if (!tray && message.kind == "painted") {
                    if (!shown) { ShowInTaskbar = true; Reveal(); }
                    if (repainted != null) repainted.TrySetResult(true);
                    return;
                }
                if (!tray && message.kind == "presentation") {
                    RememberPresentation(message.value as Dictionary<string, object>);
                    return;
                }
                if (tray) await TrayCommand(message);
                else await SettingsCommand(message);
            } catch (Exception ex) {
                if (!tray) Error(ex.Message);
                else CloseNow();
            }
        }

        private async Task TrayCommand(WebMessage message)
        {
            if (message.kind == "trayHeight") {
                int height = message.value is int ? (int)message.value : 0;
                if (height < 100 || height > 500 || height == trayHeight) return;
                if (!PositionTray(height)) { CloseNow(); return; }
                trayHeight = height;
                if (!shown && !registeringTray) {
                    registeringTray = true;
                    var result = await client.Command(new Packet {
                        Kind = "trayWindow", WindowHandle = new WindowInteropHelper(this).Handle.ToInt64()
                    });
                    if (closed) return;
                    if (!result.Flag) { CloseNow(); return; }
                    await Dispatcher.InvokeAsync(delegate { }, DispatcherPriority.Loaded);
                    if (!closed) Reveal();
                }
                return;
            }
            if (message.kind == "dismiss") { CloseNow(); return; }
            if (!shown || busy || disconnected) return;
            var request = new Packet { Kind = message.kind };
            switch (request.Kind) {
                case "togglePause": case "turnOff": case "settings": case "exit": break;
                case "quickAllow":
                    if (!(message.value is string)) return;
                    request.Paths = new[] { (string)message.value };
                    break;
                case "preset":
                    if (!(message.value is int)) return;
                    request.Values = new FormValues { Minutes = (int)message.value };
                    break;
                default: return;
            }
            // Leave DOM visibility intact. Hide the whole HWND before dispatching the action.
            busy = true;
            Hide();
            try { await client.Command(request); }
            finally { CloseNow(); }
        }

        private async Task SettingsCommand(WebMessage message)
        {
            switch (message.kind) {
                case "minimize": WindowState = WindowState.Minimized; return;
                case "close": await RequestClose(); return;
                case "whitelistAdd": case "whitelistRemove":
                    await ChangeWhitelist(message);
                    return;
                case "playbackVisible":
                    playbackVisible = message.value is bool && (bool)message.value;
                    PublishPlaybackIcons();
                    return;
                case "help":
                    string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "帮助.html");
                    if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    return;
                case "repo":
                    try { Process.Start(new ProcessStartInfo("https://github.com/shilefumaoqu/ScreenOffTray") { UseShellExecute = true }); }
                    catch (Exception) { }
                    return;
                case "capture":
                    capture = message.value is bool && (bool)message.value;
                    client.Notify(new Packet { Kind = "capture", Flag = capture });
                    return;
            }
            if (disconnected || busy) return;
            var request = new Packet { Kind = message.kind };
            bool hold = false;
            switch (request.Kind) {
                case "save":
                    request.Values = ReadForm(message.value);
                    hold = true;
                    break;
                case "update":
                    if (live.UpdatePhase == "ready") return;
                    request.Kind = live.UpdateAvailable && !live.UpdateCanDownload ? "manualUpdate" : "checkUpdate";
                    break;
                case "applyUpdate":
                    if (live.UpdatePhase != "ready") return;
                    request.Values = ReadForm(message.value);
                    hold = true;
                    break;
                case "prepare":
                    long preparationId;
                    if (!live.CanPrepare || !ReadToken(message.value, out preparationId) || preparationId != live.ModePreparationId) return;
                    request.State = new ViewState { ModePreparationId = preparationId };
                    break;
                case "acknowledge":
                    long sceneId;
                    if (!ReadToken(message.value, out sceneId) || sceneId != live.SceneWarningId || warningAcknowledged == sceneId || !IsActive) return;
                    warningAcknowledged = sceneId;
                    request.Kind = "setupNoticeShown";
                    request.State = new ViewState { SceneWarningId = warningAcknowledged };
                    break;
                case "migration":
                    if (!(message.value is int)) return;
                    request.Kind = "migrationChoice";
                    request.Values = new FormValues { Minutes = (int)message.value };
                    hold = true;
                    break;
                case "recheck": case "refresh": case "displaySettings": case "cancelUpdate": case "manualUpdate":
                    break;
                default: return;
            }

            if (hold) { busy = true; Post(new Packet { Kind = "busy", Flag = true }); }
            Error("");
            bool appliedSuccessfully = false;
            try {
                var result = await client.Command(request);
                if (!String.IsNullOrEmpty(result.Error)) Error(result.Error);
                else if (request.Kind == "save") {
                    appliedSuccessfully = true;
                    presentationDraft = null;
                    var saved = result.Values ?? request.Values;
                    if (live != null) live.Applied = saved;
                    Post(new Packet { Kind = "saved", Values = saved });
                }
                else if (request.Kind == "migrationChoice" && live != null) {
                    appliedSuccessfully = true;
                    presentationDraft = null;
                    Post(new Packet { Kind = "state", State = live, Flag = true });
                }
            } finally {
                if (hold) {
                    busy = false;
                    Post(new Packet { Kind = "busy" });
                    if (recoveryQueued) RecoverSettingsSurface(appliedSuccessfully);
                }
            }
        }

        private async Task ChangeWhitelist(WebMessage message)
        {
            string path = message.value as string;
            if (disconnected || busy || endingPreparation || WhitelistBusy || live.Saving || String.IsNullOrEmpty(path)) {
                Post(new Packet { Kind = "whitelistBusy", Flag = whitelistChanging });
                return;
            }

            whitelistChanging = true;
            Post(new Packet { Kind = "whitelistBusy", Flag = true });
            Error("");
            try {
                var result = await client.Command(new Packet { Kind = message.kind, Paths = new[] { path } });
                if (!String.IsNullOrEmpty(result.Error)) Error(result.Error);
            } catch (Exception ex) {
                if (!disconnected) Error(ex.Message);
            } finally {
                whitelistChanging = false;
                Post(new Packet { Kind = "whitelistBusy" });
            }
        }

        private void PublishPlaybackIcons()
        {
            if (closed || !browserReady || !playbackVisible || live == null || applicationIcons == null) return;
            var icons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in live.Sources ?? new PlayingSource[0])
                if (source != null) AddPlaybackIcon(source.Path, icons);
            foreach (var path in live.Whitelist ?? new string[0]) AddPlaybackIcon(path, icons);
            if (icons.Count != 0)
                PostBrowserJson(json.Serialize(new { Kind = "playbackIcons", Icons = icons }));
        }

        private void AddPlaybackIcon(string path, Dictionary<string, string> icons)
        {
            if (String.IsNullOrEmpty(path) || publishedIcons.Contains(path)) return;
            string image = applicationIcons.ReadPngDataUrl(path);
            if (image == null) return;
            publishedIcons.Add(path);
            icons.Add(path, image);
        }

        private UIElement CreateSettingsContent()
        {
            var content = new Grid();
            content.Children.Add(web);
            // Match the template's top header and leave its two window buttons clickable.
            var caption = new Border {
                Height = 50, Margin = new Thickness(0, 0, 75, 0),
                VerticalAlignment = VerticalAlignment.Top, Background = Brushes.Transparent
            };
            caption.MouseLeftButtonDown += delegate(object sender, System.Windows.Input.MouseButtonEventArgs e) {
                e.Handled = true;
                if (shown) DragMove();
            };
            content.Children.Add(caption);
            recoveryNotice = new Button {
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(16, 8, 16, 8), Visibility = Visibility.Collapsed
            };
            recoveryNotice.Click += delegate { RecoverSettingsSurface(); };
            content.Children.Add(recoveryNotice);
            return content;
        }

        private void RecoverSettingsSurface()
        { RecoverSettingsSurface(false); }

        private async void RecoverSettingsSurface(bool skipDraftRead)
        {
            if (tray || closed || !shown || recovering) return;
            if (busy) { recoveryQueued = true; return; }
            recovering = true;
            recoveryQueued = false;
            DateTime keepErrorsSinceUtc = DateTime.UtcNow.AddSeconds(-7);
            bool canReadDraft = browserReady && !skipDraftRead;
            browserReady = false;
            recoveryNotice.Visibility = Visibility.Visible;
            recoveryNotice.IsEnabled = false;
            recoveryNotice.Content = browserLanguage == "en" ? "Restoring Settings…" : "正在恢复设置界面…";
            capture = false;
            client.Notify(new Packet { Kind = "capture", Flag = false });
            try {
                web.IsEnabled = false;
                if (canReadDraft) {
                    try {
                        var snapshot = web.CoreWebView2.ExecuteScriptAsync("window.screenOffTrayPresentation()");
                        if (await Task.WhenAny(snapshot, Task.Delay(500)) == snapshot)
                            RememberPresentation(json.Deserialize<Dictionary<string, object>>(await snapshot));
                    } catch (Exception) { /* Use the last editor snapshot when the old renderer cannot respond. */ }
                }
                if (closed) return;
                // The settings HWND and native backdrop survive. Recreate the graphics capture
                // surface, then replay the current backend state and the editor's draft.
                var content = (Grid)Content;
                content.Children.Remove(web);
                web.Dispose();
                web = CreateBrowserControl();
                content.Children.Insert(0, web);
                loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var start = InitializeBrowser(browserProfile, browserLanguage);
                if (await Task.WhenAny(start, Task.Delay(8000)) != start)
                    throw new TimeoutException("Settings browser did not reload");
                await start;
                if (closed) return;
                repainted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                browserReady = true;
                publishedIcons.Clear();
                playbackVisible = false;
                Post(new Packet { Kind = "state", State = live });
                if (whitelistChanging) Post(new Packet { Kind = "whitelistBusy", Flag = true });
                if (presentationPage != null || presentationDraft != null)
                    PostBrowserJson(json.Serialize(new {
                        Kind = "restorePresentation", Snapshot = new { Page = presentationPage, Draft = presentationDraft }
                    }));
                if (disconnected) Post(new Packet { Kind = "disconnect" });
                if (lastSurfaceErrorUtc >= keepErrorsSinceUtc && !String.IsNullOrEmpty(lastSurfaceError))
                    Post(new Packet { Kind = "error", Error = lastSurfaceError });
                if (await Task.WhenAny(repainted.Task, Task.Delay(3000)) != repainted.Task)
                    throw new TimeoutException("Settings browser did not repaint");
                if (!closed) recoveryNotice.Visibility = Visibility.Collapsed;
            } catch (Exception) {
                if (!closed) {
                    browserReady = false;
                    ((Grid)Content).Children.Remove(web);
                    web.Dispose();
                    recoveryNotice.Content = browserLanguage == "en" ? "Retry Settings display" : "重新加载设置界面";
                    recoveryNotice.IsEnabled = true;
                }
            } finally {
                repainted = null;
                recovering = false;
                if (recoveryQueued) RecoverSettingsSurface();
            }
        }

        private static bool ReadToken(object value, out long id)
        {
            return Int64.TryParse(value as string, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
        }

        private FormValues ReadForm(object value)
        {
            return json.Deserialize<FormValues>(json.Serialize(value));
        }

        private void Reveal()
        {
            Opacity = 1;
            if (trayCloaked && !NativeBackdrop.SetPopupCloak(new WindowInteropHelper(this).Handle, false)) {
                CloseNow();
                return;
            }
            shown = true;
            Activate();
            web.Focus();
            client.Notify(new Packet { Kind = "shown" });
            presented.TrySetResult(true);
        }

        private void PrepareTrayWindow()
        {
            IntPtr handle = new WindowInteropHelper(this).EnsureHandle();
            trayCloaked = NativeBackdrop.CloakPopup(handle);
            if (trayCloaked) Opacity = 1;
            // Establish the target monitor's DPI before the WebView measures the menu.
            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (GetMonitorInfo(MonitorFromPoint(new NativePoint { X = anchorX, Y = anchorY }, 2), ref info))
                SetWindowPos(handle, IntPtr.Zero, info.Work.Left, info.Work.Top, 0, 0, 0x15);
        }

        private bool PositionTray(int height)
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            var point = new NativePoint { X = anchorX, Y = anchorY };
            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (!GetMonitorInfo(MonitorFromPoint(point, 2), ref info)) return false;
            Height = height;
            double scale = GetDpiForWindow(handle) / 96.0;
            int width = (int)Math.Round(Width * scale);
            int pixels = (int)Math.Round(height * scale);
            int left = Math.Max(info.Work.Left, Math.Min(anchorX, info.Work.Right - width));
            int top = Math.Max(info.Work.Top, Math.Min(anchorY - pixels - (int)(10 * scale), info.Work.Bottom - pixels));
            if (!SetWindowPos(handle, IntPtr.Zero, left, top, width, pixels, 0x14)) return false;
            NativeBackdrop.Clip(handle, 13);
            return true;
        }

        private void ApplyTheme(string theme)
        {
            if (theme != "light/glass" && theme != "light/solid" && theme != "dark/glass" && theme != "dark/solid") return;
            IntPtr handle = new WindowInteropHelper(this).Handle;
            var source = HwndSource.FromHwnd(handle);
            if (source == null) return;
            bool dark = theme.StartsWith("dark", StringComparison.Ordinal);
            bool glass = NativeBackdrop.Apply(handle, dark, theme.EndsWith("solid", StringComparison.Ordinal), SystemParameters.HighContrast);
            source.CompositionTarget.BackgroundColor = glass ? Colors.Transparent : dark ? Color.FromRgb(14, 15, 18) : Colors.White;
            NativeBackdrop.Clip(handle, tray ? 13 : 16);
        }

        private static bool SystemDark()
        {
            return Object.Equals(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1), 0);
        }

        private void UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category == UserPreferenceCategory.General || e.Category == UserPreferenceCategory.Color)
                Dispatcher.BeginInvoke(new Action(() => Post(new Packet { Kind = "theme", Flag = SystemDark() })));
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (safeClose || tray) return;
            e.Cancel = true;
            if (WhitelistBusy) return;
            if (!browserReady && shown && !busy) {
                if (presentationDraft == null || MessageBox.Show(this,
                    browserLanguage == "en" ? "Discard unsaved settings and close?" : "放弃未保存的修改并关闭？",
                    "ScreenOffTray", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                    Dispatcher.BeginInvoke(new Action(async () => await RequestClose()));
                return;
            }
            if (!closed) Post(new Packet { Kind = "requestClose" });
        }

        private async Task RequestClose()
        {
            if (!disconnected && (busy || WhitelistBusy || (live != null && live.UpdatePhase == "applying"))) return;
            if (!disconnected && live != null && !live.CanClose) {
                if (!endingPreparation) {
                    endingPreparation = true;
                    Error("正在安全结束准备，请稍候。 / Finishing preparation safely.");
                    await client.Command(new Packet { Kind = "cancelPrepare" });
                }
                return;
            }
            CloseNow();
        }

        private void CloseNow()
        {
            if (closed) return;
            safeClose = true;
            Close();
        }

        private sealed class WebMessage
        {
            public string kind { get; set; }
            public object value { get; set; }
        }

        [StructLayout(LayoutKind.Sequential)] private struct NativePoint { internal int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct NativeRect { internal int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { internal int Size; internal NativeRect Monitor, Work; internal uint Flags; }
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    }
}
#endif
