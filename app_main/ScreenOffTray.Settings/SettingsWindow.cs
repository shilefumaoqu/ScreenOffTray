using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ScreenOffTray.Playback;
using ScreenOffTray.SettingsTransport;
using ScreenOffTray.Shared;

namespace ScreenOffTray.SettingsUi
{
    public sealed partial class SettingsWindow : Window
    {
        private sealed class SourceRow
        {
            internal Border Root;
            internal Image Icon;
            internal TextBlock Name;
            internal Button Add;
        }

        private sealed class WhitelistRow
        {
            internal string Path;
            internal Image Icon;
        }

        private sealed class AppliedSnapshot
        {
            internal int Minutes;
            internal string Shortcut;
            internal string Language;
            internal bool Startup;
            internal bool Updates;
            internal bool Cap;
            internal int CapMinutes;
            internal string Theme;
        }

        private bool english;
        private readonly Dictionary<string, SourceRow> sourceRows = new Dictionary<string, SourceRow>(StringComparer.OrdinalIgnoreCase);
        private readonly List<WhitelistRow> whitelistRows = new List<WhitelistRow>();
        private readonly ApplicationIcons icons;
        private bool settingValues, closed, migrationNeeded, listBusy, viewBusy, playbackLimitReached, userPaused;
        private string migrationKey, listKey, sourcesKey;
        private string currentPage = "general";
        private string colorMode = ThemeMode.ColorSystem;
        private string materialMode = ThemeMode.MaterialGlass;
        private PlayingSource[] currentSources = new PlayingSource[0];
        private string[] appliedWhitelist = new string[0];
        private string selectedWhitelistPath;
        private AppliedSnapshot appliedValues;
        private HwndSource backdropSource;
        internal bool UsesDesktopBackdrop { get; private set; }

        internal event Action<int> MigrationRequested;
        internal event Action DisplaySettingsRequested;
        public event Action<bool> CaptureChanged;
        public event Action SaveRequested, WhitelistAddRequested, WhitelistRemoveRequested, RecheckRequested, RefreshRequested, UpdateRequested;
        public event Action CancelUpdateRequested, ManualUpdateRequested;
        public event Action PrepareRequested, CancelPrepareRequested, LanguageRequested;
        internal event Action<string> AddPathRequested;
        internal event Action<string> RemovePathRequested;
        internal bool ShortcutEdited { get; set; }

        public bool IsCaptureFocused { get { return HotkeyInput.IsKeyboardFocusWithin && IsActive; } }
        internal bool IsSetupNoticeVisible
        {
            get
            {
                if (!IsActive || WindowState == WindowState.Minimized || !SetupNotice.IsVisible) return false;
                double titleTop = NoticeTitle.TranslatePoint(new Point(0, 0), PageScroll).Y;
                return titleTop >= 0 && titleTop + NoticeTitle.ActualHeight <= PageScroll.ViewportHeight;
            }
        }
        public int Minutes { get { int value; return Int32.TryParse(MinutesInput.Text, out value) ? Math.Max(1, Math.Min(1440, value)) : 3; } }
        public int ProtectionMinutes { get { int value; return Int32.TryParse(ProtectionMinutesInput.Text, out value) ? Math.Max(1, Math.Min(1440, value)) : 60; } }
        public string Shortcut { get { return HotkeyInput.Text; } }
        public bool Startup { get { return StartupSwitch.IsChecked == true; } }
        public bool Updates { get { return UpdatesSwitch.IsChecked == true; } }
        public bool Cap { get { return ProtectionLimitSwitch.IsChecked == true; } }
        public string UiLanguage { get { return EnglishChoice.IsChecked == true ? "en" : "zh-CN"; } }
        public string InterfaceTheme { get { return ThemeMode.Combine(colorMode, materialMode); } }
        public string SelectedPath { get { return selectedWhitelistPath; } }

        public static Task PreloadArtwork() { return Task.FromResult(0); }

        public SettingsWindow(bool english, Size? workArea = null)
        {
            this.english = english;
            InitializeComponent();
            UiStrings.Apply(Resources, english);

            Size area = workArea ?? new Size(SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);
            double availableWidth = Math.Max(420, area.Width - 32);
            double availableHeight = Math.Max(360, area.Height - 32);
            MinWidth = Math.Min(660, availableWidth);
            MinHeight = Math.Min(480, availableHeight);
            Width = Math.Min(728, availableWidth);
            Height = Math.Min(518, availableHeight);

            icons = new ApplicationIcons(Dispatcher);
            icons.Changed += UpdateIcons;
            Closed += delegate { closed = true; icons.Changed -= UpdateIcons; icons.Dispose(); };
            HotkeyInput.GotKeyboardFocus += delegate { NotifyCapture(); };
            HotkeyInput.LostKeyboardFocus += delegate { if (CaptureChanged != null) CaptureChanged(false); };
            Activated += delegate { NotifyCapture(); };
            Deactivated += delegate { if (CaptureChanged != null) CaptureChanged(false); };
            ChineseChoice.Click += OnLanguageChoice;
            EnglishChoice.Click += OnLanguageChoice;
            ProtectionLimitSwitch.Checked += delegate { ProtectionMinutesInput.IsEnabled = true; };
            ProtectionLimitSwitch.Unchecked += delegate { ProtectionMinutesInput.IsEnabled = false; };
            SizeChanged += delegate { ApplyResponsiveLayout(); ClipBackdrop(); };

            ApplyTheme(ThemeMode.ColorSystem, ThemeMode.MaterialGlass);
            SetSources(new PlayingSource[0], true);
            RenderWhitelist();
            UpdatePresetHighlight();
            ApplyBusy();
            ApplyResponsiveLayout();
        }

        private string T(string zh, string en) { return english ? en : zh; }

        public void ApplyLanguage(bool isEnglish)
        {
            if (english == isEnglish) return;
            english = isEnglish;
            UiStrings.Apply(Resources, english);
            sourcesKey = null;
            SetSources(currentSources, true);
            RenderWhitelist();
            ShowPage(currentPage);
            UpdateDirtyState();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            backdropSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            backdropSource.AddHook(OnBackdropMessage);
            ApplyTheme(colorMode, materialMode);
            ClipBackdrop();
        }

        protected override void OnClosed(EventArgs e)
        {
            if (backdropSource != null) { backdropSource.RemoveHook(OnBackdropMessage); backdropSource = null; }
            base.OnClosed(e);
        }

        private IntPtr OnBackdropMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == 0x31E || message == 0x31A || message == 0x1A) ApplyTheme(colorMode, materialMode);
            if (message == 0x2E0) Dispatcher.BeginInvoke(new Action(ClipBackdrop), System.Windows.Threading.DispatcherPriority.Loaded);
            return IntPtr.Zero;
        }

        private void ClipBackdrop()
        {
            if (backdropSource != null) NativeBackdrop.Clip(backdropSource.Handle, Shell.CornerRadius.TopLeft);
        }

        public void ObserveKey(int key, uint modifiers, bool up)
        {
            if (!IsCaptureFocused || up) return;
            HotkeyBinding binding;
            string why;
            if (HotkeyBinding.TryCreate(modifiers, key, out binding, out why))
            {
                HotkeyInput.Text = binding.DisplayText;
                ShortcutEdited = true;
                SetError("");
                UpdateDirtyState();
            }
            else SetError(why);
        }

        public void SetBusy(bool busy, bool allowCancel = false)
        {
            viewBusy = busy;
            ApplyBusy();
            if (allowCancel) CancelButton.IsEnabled = true;
        }

        public void SetDisconnected() { SetBusy(true, true); }
        public void SetListBusy(bool busy) { listBusy = busy; ApplyBusy(); }

        internal void SetMigrationChoices(int[] values)
        {
            values = values ?? new int[0];
            string key = String.Join(",", values);
            if (migrationKey == key) return;
            migrationKey = key;
            migrationNeeded = values.Length > 0;
            MigrationChoices.ItemsSource = values;
            MigrationChoices.SelectedIndex = -1;
            MigrationPanel.Visibility = migrationNeeded ? Visibility.Visible : Visibility.Collapsed;
            ApplyBusy();
        }

        public void ShowSetup(bool ready, bool checking, bool preparing, bool canPrepare, string detail, string diagnostics, bool settling = false, bool canRecheck = false)
        {
            bool working = checking || settling || preparing;
            bool showNotice = migrationNeeded || preparing || (!ready && !settling);
            SetupNotice.Visibility = showNotice ? Visibility.Visible : Visibility.Collapsed;
            ReadyStatusStrip.Visibility = showNotice ? Visibility.Collapsed : Visibility.Visible;
            NoticeTitle.Text = T("需要重新匹配屏幕", "Screen setup needs a quick sync");
            NoticeBody.Text = migrationNeeded
                ? T("发现不同的旧关闭时间，请选择要保留的值。", "Previous timeouts differ. Choose the value to keep.")
                : (detail ?? "");
            DiagnosticText.Text = diagnostics ?? "";
            SidebarStatusButton.IsEnabled = canRecheck && !working;
            NoticeAction.IsEnabled = canPrepare && !working;
            NoticeAction.Visibility = NoticeAction.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            NoticeAction.Content = T("一键修复", "Fix now");
            CancelPrepareButton.Visibility = preparing ? Visibility.Visible : Visibility.Collapsed;
            NoticeIcon.Text = (checking || preparing) ? "…" : "!";
            if (settling)
            {
                SidebarStatusDot.Fill = (Brush)FindResource("Accent");
            }
        }

        public void SetList(string[] paths)
        {
            paths = paths ?? new string[0];
            string key = String.Join("\n", paths);
            if (listKey == key) return;
            listKey = key;
            appliedWhitelist = (string[])paths.Clone();
            if (!String.IsNullOrEmpty(selectedWhitelistPath) &&
                !appliedWhitelist.Contains(selectedWhitelistPath, StringComparer.OrdinalIgnoreCase))
            {
                selectedWhitelistPath = appliedWhitelist.Length > 0 ? appliedWhitelist[0] : null;
            }
            if (selectedWhitelistPath == null && appliedWhitelist.Length > 0)
            {
                selectedWhitelistPath = appliedWhitelist[0];
            }
            RenderWhitelist();
            ApplyBusy();
            UpdateSourceButtons();
        }

        private void RenderWhitelist()
        {
            WhitelistLabel.Text = T("白名单（", "Allowlist (") + appliedWhitelist.Length + T("）", ")");
            string query = (WhitelistSearchInput.Text ?? "").Trim();
            WhitelistSearchPlaceholder.Visibility = String.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;

            WhitelistRows.Children.Clear();
            whitelistRows.Clear();

            int shown = 0;
            foreach (string path in appliedWhitelist)
            {
                string display = AudioSourceNames.Fallback(path);
                if (english) display = display.Replace("（未提供软件名）", " (no product name)");
                if (!String.IsNullOrEmpty(query) &&
                    display.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 &&
                    path.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }
                shown++;
                var icon = new Image { Width = 26, Height = 26, Margin = new Thickness(0, 0, 10, 0), Stretch = Stretch.Uniform };
                var title = new TextBlock { Text = display, FontSize = 13, Foreground = (Brush)FindResource("Text1"), TextTrimming = TextTrimming.CharacterEllipsis };
                var sub = new TextBlock { Text = path, FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 11, Foreground = (Brush)FindResource("Text3"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = path, Margin = new Thickness(0, 2, 0, 0) };
                var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                textStack.Children.Add(title);
                textStack.Children.Add(sub);

                string capturedPath = path;
                var removeBtn = new Button { Content = T("移除", "Remove"), Style = (Style)FindResource("SecondaryButton"), MinHeight = 26, Padding = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, IsEnabled = !viewBusy && !listBusy };
                removeBtn.Click += delegate
                {
                    selectedWhitelistPath = capturedPath;
                    if (RemovePathRequested != null) RemovePathRequested(capturedPath);
                    else if (WhitelistRemoveRequested != null) WhitelistRemoveRequested();
                };

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.Children.Add(icon);
                Grid.SetColumn(textStack, 1);
                grid.Children.Add(textStack);
                Grid.SetColumn(removeBtn, 2);
                grid.Children.Add(removeBtn);

                var rowBorder = new Border { MinHeight = 48, Padding = new Thickness(14, 8, 14, 8), BorderBrush = (Brush)FindResource("Stroke"), BorderThickness = new Thickness(0, 1, 0, 0), Child = grid };
                WhitelistRows.Children.Add(rowBorder);
                whitelistRows.Add(new WhitelistRow { Path = capturedPath, Icon = icon });
            }

            WhitelistEmptyPanel.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateIcons();
        }

        internal void SetSources(PlayingSource[] sources, bool known)
        {
            sources = sources ?? new PlayingSource[0];
            string next = (known ? "known" : "unknown") + "\n" + String.Join("\n", sources.Select(source => source.Path + "\0" + source.Name + "\0" + (source.Whitelisted ? "1" : "0") + (source.Protected ? "1" : "0")));
            if (sourcesKey == next) return;
            sourcesKey = next;
            currentSources = sources;

            sourceRows.Clear();
            PlayingRows.Children.Clear();
            foreach (PlayingSource source in sources)
            {
                var image = new Image { Width = 30, Height = 30, Margin = new Thickness(0, 0, 10, 0), Stretch = Stretch.Uniform };
                var name = new TextBlock { Text = source.Name, FontSize = 13.5, FontWeight = FontWeights.Medium, Foreground = (Brush)FindResource("Text1"), TextTrimming = TextTrimming.CharacterEllipsis };
                var status = new TextBlock
                {
                    Text = playbackLimitReached
                        ? T("正在播放 · 已到兜底上限，不再暂缓关屏", "Playing · safety timeout reached; auto off resumed")
                        : source.Protected ? T("正在播放 · 暂不自动关屏", "Playing · keeping screen awake")
                        : userPaused && source.Whitelisted ? T("正在播放 · 自动关屏已手动暂停", "Playing · auto off manually paused")
                        : source.Whitelisted ? T("正在播放 · 白名单保护当前未生效", "Playing · protection currently inactive")
                        : T("正在播放 · 尚未加入白名单", "Playing · not allowlisted"),
                    FontSize = 12,
                    Foreground = (Brush)FindResource("Text2"),
                    Margin = new Thickness(0, 2, 0, 0)
                };
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(name);
                text.Children.Add(status);

                var add = new Button { Content = T("加入", "Add"), Style = (Style)FindResource("SecondaryButton"), MinHeight = 28, VerticalAlignment = VerticalAlignment.Center };
                string identity = source.Path;
                add.Click += delegate
                {
                    if (AddPathRequested != null) AddPathRequested(identity);
                    else if (WhitelistAddRequested != null) WhitelistAddRequested();
                };

                var columns = new Grid();
                columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
                columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                columns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                columns.Children.Add(image);
                Grid.SetColumn(text, 1);
                columns.Children.Add(text);
                Grid.SetColumn(add, 2);
                columns.Children.Add(add);

                var root = new Border { MinHeight = 54, Padding = new Thickness(14, 9, 14, 9), BorderBrush = (Brush)FindResource("Stroke"), BorderThickness = new Thickness(0, 1, 0, 0), Child = columns };
                PlayingRows.Children.Add(root);
                sourceRows[identity] = new SourceRow { Root = root, Icon = image, Name = name, Add = add };
            }

            PlaybackEmptyPanel.Visibility = sources.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            PlaybackSummary.Text = known
                ? (sources.Length == 0 ? T("当前没有软件在播放声音", "No app is currently playing audio")
                    : playbackLimitReached ? T("已到超时兜底上限，不再暂缓自动关屏", "Safety timeout reached; automatic screen-off resumed")
                    : sources.Any(source => source.Protected) ? T("白名单软件正在播放，已暂缓自动关屏", "An allowlisted app is playing; auto screen-off is paused")
                    : userPaused && sources.Any(source => source.Whitelisted) ? T("白名单软件正在播放；自动关屏已被手动暂停", "An allowlisted app is playing; auto off is manually paused")
                    : sources.Any(source => source.Whitelisted) ? T("白名单软件正在播放，播放保护当前未生效", "An allowlisted app is playing; protection is inactive")
                    : T("检测到软件正在发声，加入白名单后播放时不自动关屏", "Audio is playing; allowlist an app to keep the screen awake"))
                : T("暂无法读取播放状态，自动关屏保持暂停", "Playback state is unavailable; auto off remains paused");

            UpdateIcons();
            UpdateSourceButtons();
        }

        public void SetPlaybackState(bool limitReached, bool pausedByUser)
        {
            if (playbackLimitReached == limitReached && userPaused == pausedByUser) return;
            playbackLimitReached = limitReached;
            userPaused = pausedByUser;
            sourcesKey = null;
            SetSources(currentSources, true);
        }

        private void ApplyResponsiveLayout()
        {
            if (SidebarColumn == null) return;
            double width = ActualWidth > 0 ? ActualWidth : Width;
            bool compact = width < 600;
            SidebarColumn.Width = new GridLength(compact ? 64 : 170);
            Visibility labels = compact ? Visibility.Collapsed : Visibility.Visible;
            BrandText.Visibility = labels;
            GeneralNavText.Visibility = labels;
            PlaybackNavText.Visibility = labels;
            AppearanceNavText.Visibility = labels;
            AboutNavText.Visibility = labels;
            SidebarStatusText.Visibility = labels;
            SidebarStatusButton.Visibility = labels;
            SidebarVersionBadge.Visibility = labels;
        }

        public void SetStatus(string ready, string source, string caption, string protection)
        {
            string status = (ready ?? "").Replace("✓ ", "");
            SidebarStatusText.Text = status;
            TopStatusTitle.Text = String.IsNullOrEmpty(status) ? T("屏幕已就绪", "Screen ready") : status;
            TopStatusSub.Text = T("超过 " + Minutes + " 分钟没动键鼠会自动关屏，唤醒后窗口回到原位", "Turns off after " + Minutes + " min idle; windows stay in place on wake");
            bool success = status.IndexOf("已就绪", StringComparison.Ordinal) >= 0 || status.IndexOf("ready", StringComparison.OrdinalIgnoreCase) >= 0;
            bool warning = status.IndexOf("检查", StringComparison.Ordinal) >= 0 || status.IndexOf("check", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           status.IndexOf("需要", StringComparison.Ordinal) >= 0 || status.IndexOf("need", StringComparison.OrdinalIgnoreCase) >= 0;
            Brush dotBrush = (Brush)FindResource(success ? "Success" : warning ? "Warning" : "Text3");
            SidebarStatusDot.Fill = dotBrush;
            TopStatusDot.Fill = dotBrush;
        }

        public void SetUpdate(string value, bool available, string phase = "", int percent = 0, bool canDownload = true)
        {
            UpdateStatusText.Text = value ?? "";
            UpdateStatusText.Visibility = String.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            bool transferring = phase == "downloading" || phase == "verifying";
            bool applying = phase == "applying";
            UpdateButton.Content = phase == "ready" ? T("保存并重启更新", "Restart to update")
                : transferring ? T("正在下载…", "Downloading…")
                : applying ? T("正在准备…", "Preparing…")
                : available ? (canDownload ? T("下载更新", "Download update") : T("手动下载", "Manual download"))
                : T("检查更新", "Check updates");
            UpdateButton.IsEnabled = !transferring && !applying && phase != "checking";
            UpdateProgress.Visibility = transferring ? Visibility.Visible : Visibility.Collapsed;
            UpdateProgress.Value = Math.Max(0, Math.Min(100, percent));
            CancelUpdateButton.Visibility = transferring ? Visibility.Visible : Visibility.Collapsed;
            ManualUpdateButton.Visibility = available && !transferring && !applying ? Visibility.Visible : Visibility.Collapsed;
        }

        public void SetError(string value)
        {
            ErrorText.Text = value ?? "";
            ErrorBanner.Visibility = String.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
        }

        public void SetValues(int minutes, string key, string lang, bool start, bool automatic, bool capped, int capMinutes, string theme)
        {
            settingValues = true;
            try
            {
                string normalizedTheme = ThemeMode.Normalize(theme);
                MinutesInput.Text = minutes.ToString();
                HotkeyInput.Text = key ?? "Ctrl + Alt + F10";
                ChineseChoice.IsChecked = lang != "en";
                EnglishChoice.IsChecked = lang == "en";
                StartupSwitch.IsChecked = start;
                UpdatesSwitch.IsChecked = automatic;
                ProtectionLimitSwitch.IsChecked = capped;
                ProtectionMinutesInput.Text = capMinutes.ToString();
                ProtectionMinutesInput.IsEnabled = capped;
                ApplyTheme(ThemeMode.GetColor(normalizedTheme), ThemeMode.GetMaterial(normalizedTheme));
                appliedValues = new AppliedSnapshot
                {
                    Minutes = minutes,
                    Shortcut = HotkeyInput.Text,
                    Language = lang == "en" ? "en" : "zh-CN",
                    Startup = start,
                    Updates = automatic,
                    Cap = capped,
                    CapMinutes = capMinutes,
                    Theme = normalizedTheme
                };
                UpdatePresetHighlight();
            }
            finally { settingValues = false; }
            UpdateDirtyState();
        }

        public void SetValues(int minutes, string key, string lang, bool start, bool automatic, bool capped, int capMinutes)
        {
            SetValues(minutes, key, lang, start, automatic, capped, capMinutes, ThemeMode.ColorSystem);
        }

        private bool IsDirty()
        {
            if (appliedValues == null) return false;
            return appliedValues.Minutes != Minutes ||
                   !String.Equals(appliedValues.Shortcut, Shortcut, StringComparison.OrdinalIgnoreCase) ||
                   !String.Equals(appliedValues.Language, UiLanguage, StringComparison.OrdinalIgnoreCase) ||
                   appliedValues.Startup != Startup ||
                   appliedValues.Updates != Updates ||
                   appliedValues.Cap != Cap ||
                   appliedValues.CapMinutes != ProtectionMinutes ||
                   !String.Equals(appliedValues.Theme, InterfaceTheme, StringComparison.OrdinalIgnoreCase);
        }

        private void UpdateDirtyState()
        {
            if (settingValues) return;
            bool dirty = IsDirty();
            FooterBar.Visibility = (dirty || viewBusy) && !migrationNeeded ? Visibility.Visible : Visibility.Collapsed;
            SaveButton.IsEnabled = dirty && !viewBusy && !migrationNeeded;
            CancelButton.IsEnabled = !viewBusy;
        }

        private void ApplyBusy()
        {
            GeneralPage.IsEnabled = !viewBusy && !migrationNeeded;
            PlaybackPage.IsEnabled = !viewBusy;
            AppearancePage.IsEnabled = !viewBusy;
            AboutPage.IsEnabled = !viewBusy;
            UpdateSourceButtons();
            UpdateDirtyState();
        }

        private void UpdateSourceButtons()
        {
            foreach (var pair in sourceRows)
            {
                bool included = appliedWhitelist.Contains(pair.Key, StringComparer.OrdinalIgnoreCase);
                pair.Value.Add.Content = included ? T("已加入", "Added") : T("加入", "Add");
                pair.Value.Add.IsEnabled = !included && !viewBusy && !listBusy;
            }
        }

        private void UpdateIcons()
        {
            if (closed) return;
            foreach (var pair in sourceRows) pair.Value.Icon.Source = icons.Read(pair.Key);
            foreach (var row in whitelistRows) row.Icon.Source = icons.Read(row.Path);
        }

        private void UpdatePresetHighlight()
        {
            int current = Minutes;
            var presets = new[] { Preset1Button, Preset3Button, Preset5Button, Preset10Button };
            Brush accent = (Brush)FindResource("Accent");
            Brush accentSoft = (Brush)FindResource("AccentSoft");
            Brush stroke = (Brush)FindResource("Stroke");
            Brush text2 = (Brush)FindResource("Text2");
            foreach (var btn in presets)
            {
                if (btn == null) continue;
                int val = Int32.Parse((string)btn.Tag);
                bool active = val == current;
                btn.Background = active ? accentSoft : Brushes.Transparent;
                btn.BorderBrush = active ? accent : stroke;
                btn.Foreground = active ? accent : text2;
                btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }

        private void NotifyCapture() { if (CaptureChanged != null) CaptureChanged(IsCaptureFocused); }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ApplyTheme(colorMode, materialMode);
        }

        private void OnWindowKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); return; }
            if (e.Key == Key.S && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { OnSaveClick(sender, e); e.Handled = true; return; }
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) && e.Key >= Key.D1 && e.Key <= Key.D4)
            {
                string[] pages = { "general", "playback", "appearance", "about" };
                ShowPage(pages[e.Key - Key.D1]);
                e.Handled = true;
            }
        }

        private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed && FindAncestor<Button>(e.OriginalSource as DependencyObject) == null) DragMove();
        }

        private void OnNavClick(object sender, RoutedEventArgs e)
        {
            var button = sender as RadioButton;
            if (button != null) ShowPage(button.Tag as string);
        }

        private void ShowPage(string page)
        {
            currentPage = (page ?? "general").ToLowerInvariant();
            GeneralPage.Visibility = currentPage == "general" ? Visibility.Visible : Visibility.Collapsed;
            PlaybackPage.Visibility = currentPage == "playback" ? Visibility.Visible : Visibility.Collapsed;
            AppearancePage.Visibility = currentPage == "appearance" ? Visibility.Visible : Visibility.Collapsed;
            AboutPage.Visibility = currentPage == "about" ? Visibility.Visible : Visibility.Collapsed;
            GeneralNav.IsChecked = currentPage == "general";
            PlaybackNav.IsChecked = currentPage == "playback";
            AppearanceNav.IsChecked = currentPage == "appearance";
            AboutNav.IsChecked = currentPage == "about";

            string titleKey = currentPage == "playback" ? "Str_NavPlayback"
                : currentPage == "appearance" ? "Str_NavAppearance"
                : currentPage == "about" ? "Str_NavAbout"
                : "Str_NavGeneral";
            PageTitle.Text = (string)FindResource(titleKey);
        }

        private void OnLanguageChoice(object sender, RoutedEventArgs e)
        {
            if (settingValues || !IsLoaded) return;
            ApplyLanguage(EnglishChoice.IsChecked == true);
            if (LanguageRequested != null) LanguageRequested();
        }

        private void OnFormValueChanged(object sender, TextChangedEventArgs e)
        {
            if (settingValues || !IsLoaded) return;
            UpdatePresetHighlight();
            UpdateDirtyState();
        }

        private void OnFormSwitchClick(object sender, RoutedEventArgs e)
        {
            if (settingValues || !IsLoaded) return;
            UpdateDirtyState();
        }

        private void OnMinutePresetClick(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null) return;
            MinutesInput.Text = (string)btn.Tag;
            UpdatePresetHighlight();
            UpdateDirtyState();
        }

        private void OnWhitelistSearchChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded) return;
            RenderWhitelist();
        }

        private void OnSwatchClick(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null) return;
            string preset = btn.Tag as string;
            ApplyTheme(ThemeMode.GetColor(preset), ThemeMode.GetMaterial(preset));
            UpdateDirtyState();
        }

        private void OnColorChoice(object sender, RoutedEventArgs e)
        {
            var choice = sender as RadioButton;
            if (choice != null)
            {
                ApplyTheme(choice.Tag as string, materialMode);
                UpdateDirtyState();
            }
        }

        private void OnMaterialChoice(object sender, RoutedEventArgs e)
        {
            var choice = sender as RadioButton;
            if (choice != null)
            {
                ApplyTheme(colorMode, choice.Tag as string);
                UpdateDirtyState();
            }
        }

        private void ApplyTheme(string color, string material)
        {
            colorMode = ThemeMode.GetColor(color);
            materialMode = ThemeMode.GetMaterial(material);
            bool dark = colorMode == ThemeMode.ColorDark || (colorMode == ThemeMode.ColorSystem && IsSystemDark());
            bool solid = materialMode == ThemeMode.MaterialSolid;
            bool highContrast = SystemParameters.HighContrast;

            UsesDesktopBackdrop = backdropSource != null && NativeBackdrop.Apply(backdropSource.Handle, dark, solid, highContrast);
            if (backdropSource != null)
            {
                backdropSource.CompositionTarget.BackgroundColor = UsesDesktopBackdrop
                    ? Colors.Transparent
                    : ThemePalette.FallbackWindowColor(dark, solid);
            }

            ThemePalette.Apply(Resources, dark, solid, UsesDesktopBackdrop, highContrast);
            SystemChoice.IsChecked = colorMode == ThemeMode.ColorSystem;
            LightChoice.IsChecked = colorMode == ThemeMode.ColorLight;
            DarkChoice.IsChecked = colorMode == ThemeMode.ColorDark;
            GlassChoice.IsChecked = !solid;
            SolidChoice.IsChecked = solid;
            UpdateSwatchHighlights(dark, solid);
            UpdatePresetHighlight();
        }

        private void UpdateSwatchHighlights(bool dark, bool solid)
        {
            Brush accent = (Brush)FindResource("Accent");
            Brush stroke = (Brush)FindResource("Stroke");
            SwatchLightGlass.BorderBrush = (!dark && !solid) ? accent : stroke;
            SwatchDarkGlass.BorderBrush = (dark && !solid) ? accent : stroke;
            SwatchLightSolid.BorderBrush = (!dark && solid) ? accent : stroke;
            SwatchDarkSolid.BorderBrush = (dark && solid) ? accent : stroke;
        }

        private static bool IsSystemDark()
        {
            try
            {
                object value = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 1);
                return value is int && (int)value == 0;
            }
            catch { return false; }
        }

        private void OnPrepareClick(object sender, RoutedEventArgs e) { if (NoticeAction.IsEnabled && PrepareRequested != null) PrepareRequested(); }
        private void OnCancelPrepare(object sender, RoutedEventArgs e) { if (CancelPrepareRequested != null) CancelPrepareRequested(); }
        private void OnDisplaySettings(object sender, RoutedEventArgs e) { if (DisplaySettingsRequested != null) DisplaySettingsRequested(); }
        private void OnMigrationApply(object sender, RoutedEventArgs e)
        {
            if (MigrationChoices.SelectedItem is int && MigrationRequested != null) MigrationRequested((int)MigrationChoices.SelectedItem);
        }
        private void OnCheckClick(object sender, RoutedEventArgs e) { if (((Button)sender).IsEnabled && RecheckRequested != null) RecheckRequested(); }
        private void OnRefreshPlayback(object sender, RoutedEventArgs e) { if (RefreshRequested != null) RefreshRequested(); }
        private void OnUpdateClick(object sender, RoutedEventArgs e) { if (UpdateRequested != null) UpdateRequested(); }
        private void OnCancelUpdateClick(object sender, RoutedEventArgs e) { if (CancelUpdateRequested != null) CancelUpdateRequested(); }
        private void OnManualUpdateClick(object sender, RoutedEventArgs e) { if (ManualUpdateRequested != null) ManualUpdateRequested(); }
        private void OnHelpClick(object sender, RoutedEventArgs e)
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "帮助.html");
            if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        private void OnSaveClick(object sender, RoutedEventArgs e) { if (SaveRequested != null) SaveRequested(); }
        private void OnDiscardClick(object sender, RoutedEventArgs e)
        {
            if (appliedValues != null)
            {
                SetValues(appliedValues.Minutes, appliedValues.Shortcut, appliedValues.Language, appliedValues.Startup,
                    appliedValues.Updates, appliedValues.Cap, appliedValues.CapMinutes, appliedValues.Theme);
                ApplyLanguage(appliedValues.Language == "en");
                ShortcutEdited = false;
                SetError("");
            }
        }
        private void OnCancelClick(object sender, RoutedEventArgs e) { Close(); }
        private void OnMinimize(object sender, RoutedEventArgs e) { WindowState = WindowState.Minimized; }

        private void OnMinutesDown(object sender, RoutedEventArgs e) { MinutesInput.Text = Math.Max(1, Minutes - 1).ToString(); }
        private void OnMinutesUp(object sender, RoutedEventArgs e) { MinutesInput.Text = Math.Min(1440, Minutes + 1).ToString(); }
        private void OnProtectionMinutesDown(object sender, RoutedEventArgs e) { ProtectionMinutesInput.Text = Math.Max(1, ProtectionMinutes - 1).ToString(); }
        private void OnProtectionMinutesUp(object sender, RoutedEventArgs e) { ProtectionMinutesInput.Text = Math.Min(1440, ProtectionMinutes + 1).ToString(); }
        private void OnMinutesTextInput(object sender, TextCompositionEventArgs e) { int ignored; e.Handled = !Int32.TryParse(e.Text, out ignored); }
        private void OnMinutesGotFocus(object sender, KeyboardFocusChangedEventArgs e) { MinutesInput.SelectAll(); }
        private void OnMinutesMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!MinutesInput.IsKeyboardFocusWithin && MinutesInput.Focus()) e.Handled = true;
        }
        private void OnHotkeyGotFocus(object sender, KeyboardFocusChangedEventArgs e) { HotkeyInput.SelectAll(); }
        private void OnHotkeyPreviewKeyDown(object sender, KeyEventArgs e) { e.Handled = true; }
        private void OnResetHotkey(object sender, RoutedEventArgs e)
        {
            HotkeyInput.Text = "Ctrl + Alt + F10";
            ShortcutEdited = true;
            UpdateDirtyState();
        }

        private static T FindAncestor<T>(DependencyObject value) where T : DependencyObject
        {
            while (value != null)
            {
                var found = value as T;
                if (found != null) return found;
                value = VisualTreeHelper.GetParent(value);
            }
            return null;
        }
    }
}
