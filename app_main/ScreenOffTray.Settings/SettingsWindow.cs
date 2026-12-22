using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Shape = System.Windows.Shapes.Shape;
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
            internal Button Remove;
        }

        private sealed class AppliedSnapshot
        {
            internal int Minutes;
            internal string Shortcut;
            internal string Language;
            internal bool Startup;
            internal bool Updates;
            internal bool IdleUpdateDownloads;
            internal bool Cap;
            internal int CapMinutes;
            internal string Theme;
        }

        private bool english;
        private readonly Dictionary<string, SourceRow> sourceRows = new Dictionary<string, SourceRow>(StringComparer.OrdinalIgnoreCase);
        private readonly List<WhitelistRow> whitelistRows = new List<WhitelistRow>();
        private readonly ApplicationIcons icons;
        private bool settingValues, closed, migrationNeeded, listBusy, viewBusy, playbackLimitReached, userPaused;
        private bool audioKnown, displayReady, displayWorking, displayPreparing, displayCanRecheck, displayCanPrepare;
        private bool closeConfirmed, closeBlocked, autoOffBlocked;
        private string migrationKey, listKey, sourcesKey;
        private string displayProtection = "";
        private string currentPage = "general";
        private string colorMode = ThemeMode.ColorSystem;
        private string materialMode = ThemeMode.MaterialGlass;
        private PlayingSource[] currentSources = new PlayingSource[0];
        private string[] appliedWhitelist = new string[0];
        private string selectedWhitelistPath;
        private AppliedSnapshot appliedValues;
        private int? effectiveMinutes;
        private string playbackSummary = "";
        internal bool IsPlaybackPage { get { return currentPage == "playback"; } }
        internal event Action PlaybackPageShown;
        private HwndSource backdropSource;
        internal bool UsesDesktopBackdrop { get; private set; }
        internal bool HasUnsavedChanges { get { return IsDirty(); } }

        internal event Action<int> MigrationRequested;
        internal event Action DisplaySettingsRequested;
        public event Action<bool> CaptureChanged;
        public event Action SaveRequested, WhitelistAddRequested, WhitelistRemoveRequested, RecheckRequested, RefreshRequested, UpdateRequested;
        public event Action CancelUpdateRequested, ManualUpdateRequested;
        public event Action PrepareRequested, CancelPrepareRequested, LanguageRequested;
        internal event Action<string> AddPathRequested;
        internal event Action<string> RemovePathRequested;
        internal bool ShortcutEdited { get; private set; }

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
        public string Shortcut { get { return HotkeyInput.Text.Replace(" + ", "+"); } }
        public bool Startup { get { return StartupSwitch.IsChecked == true; } }
        public bool Updates { get { return UpdatesSwitch.IsChecked == true; } }
        public bool IdleUpdateDownloads { get { return IdleUpdatesSwitch.IsChecked == true; } }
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
            double availableHeight = Math.Max(328, area.Height - 32);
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
            SizeChanged += delegate { ApplyResponsiveLayout(); ClipBackdrop(); };

            ApplyTheme(ThemeMode.ColorSystem, ThemeMode.MaterialGlass);
            SetSources(new PlayingSource[0], true);
            RenderWhitelist();
            UpdatePresetHighlight();
            ApplyBusy();
            ApplyResponsiveLayout();
        }

        private ReleaseHistoryEntry[] releaseHistory;
        private bool latestUpdate;

        private string T(string zh, string en) { return english ? en : zh; }

        public void ApplyLanguage(bool isEnglish)
        {
            if (english == isEnglish) return;
            english = isEnglish;
            UiStrings.Apply(Resources, english);
            sourcesKey = null;
            SetSources(currentSources, audioKnown);
            RenderWhitelist();
            ShowPage(currentPage);
            UpdateSidebarStatus();
            RenderReleaseHistory();
            if (latestUpdate) UpdateStatusText.Text = T("已是最新", "Up to date");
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
            if (backdropSource == null) return;
            const double radius = 16;
            // DWM clips the whole HWND, including Acrylic. A second XAML radius shows
            // the backdrop between the two contours when their radii differ.
            Shell.CornerRadius = new CornerRadius(NativeBackdrop.UsesNativeCorners ? 0 : radius);
            NativeBackdrop.Clip(backdropSource.Handle, radius);
        }

        public void ObserveKey(int key, uint modifiers, bool up)
        {
            if (!IsCaptureFocused || up) return;
            HotkeyBinding binding;
            string why;
            if (HotkeyBinding.TryCreate(modifiers, key, out binding, out why))
            {
                DisplayShortcut(binding.DisplayText);
                ShortcutEdited = true;
                SetError("");
                UpdateDirtyState();
            }
            else SetError(why);
        }

        public void SetBusy(bool busy, bool allowCancel = false)
        {
            viewBusy = busy;
            closeBlocked = busy && !allowCancel;
            CloseButton.IsEnabled = !closeBlocked && !listBusy;
            ApplyBusy();
            if (closeBlocked && CloseConfirmLayer.IsVisible) HideCloseConfirmation();
            if (allowCancel) CancelButton.IsEnabled = true;
        }

        public void SetDisconnected() { SetListBusy(false); SetBusy(true, true); }
        public void SetListBusy(bool busy)
        {
            if (listBusy == busy) return;
            listBusy = busy;
            CloseButton.IsEnabled = !closeBlocked && !listBusy;
            if (busy && CloseConfirmLayer.IsVisible) HideCloseConfirmation();
            UpdatePlaybackSummary();
            UpdateSourceButtons();
            foreach (var row in whitelistRows) row.Remove.IsEnabled = !viewBusy && !listBusy;
        }

        private void UpdatePlaybackSummary()
        {
            PlaybackSummary.Text = listBusy ? T("正在保存白名单…", "Saving allowlist…") : playbackSummary;
        }

        internal bool SetMigrationChoices(int[] values)
        {
            values = values ?? new int[0];
            string key = String.Join(",", values);
            if (migrationKey == key) return false;
            migrationKey = key;
            migrationNeeded = values.Length > 0;
            MigrationChoices.ItemsSource = values;
            MigrationChoices.SelectedIndex = -1;
            MigrationPanel.Visibility = migrationNeeded ? Visibility.Visible : Visibility.Collapsed;
            ApplyBusy();
            return true;
        }

        public void ShowSetup(bool ready, bool checking, bool preparing, bool canPrepare, string detail, string diagnostics, bool settling = false, bool canRecheck = false)
        {
            displayReady = ready;
            displayWorking = checking || settling || preparing;
            displayPreparing = preparing;
            UpdateSidebarStatus();
            displayCanRecheck = canRecheck;
            displayCanPrepare = canPrepare;
            bool showNotice = migrationNeeded || preparing || (!ready && !settling);
            SetupNotice.Visibility = showNotice ? Visibility.Visible : Visibility.Collapsed;
            ReadyStatusStrip.Visibility = showNotice ? Visibility.Collapsed : Visibility.Visible;
            NoticeTitle.Text = T("需要重新匹配屏幕", "Screen setup needs a quick sync");
            bool displayIssue = preparing || (!ready && !settling);
            NoticeBody.Text = displayIssue && !String.IsNullOrWhiteSpace(detail)
                ? detail
                : migrationNeeded
                    ? T("发现不同的旧关闭时间，请选择要保留的值。", "Previous timeouts differ. Choose the value to keep.")
                    : (detail ?? "");
            DiagnosticText.Text = diagnostics ?? "";
            SetupDiagnostics.Visibility = String.IsNullOrWhiteSpace(diagnostics) ? Visibility.Collapsed : Visibility.Visible;
            CancelPrepareButton.Visibility = preparing ? Visibility.Visible : Visibility.Collapsed;
            NoticeIcon.Text = displayWorking ? "…" : "!";
            string tone = displayWorking ? "Accent" : ready ? "Success" : "Warning";
            SidebarStatusDot.SetResourceReference(Shape.FillProperty, tone);
            TopStatusDot.SetResourceReference(Shape.FillProperty, tone);
            NoticeIconSurface.SetResourceReference(Border.BackgroundProperty, displayWorking ? "Accent" : "Warning");
            UpdateDisplayActions();
            UpdateDisplaySummary();
        }

        private void UpdateDisplayActions()
        {
            bool available = !viewBusy && !migrationNeeded && !displayWorking;
            bool recheck = available && displayCanRecheck;
            SidebarStatusButton.IsEnabled = recheck;
            TopRecheckButton.IsEnabled = recheck;
            NoticeAction.IsEnabled = available && displayCanPrepare;
            NoticeAction.Visibility = displayCanPrepare && !displayWorking ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateDisplaySummary()
        {
            bool verified = displayReady && !displayWorking && !migrationNeeded;
            int? activeMinutes = effectiveMinutes ?? (appliedValues == null ? (int?)null : appliedValues.Minutes);
            bool showAutoOff = verified && !autoOffBlocked && activeMinutes.HasValue;
            TopStatusBadge.Visibility = showAutoOff ? Visibility.Visible : Visibility.Collapsed;
            if (showAutoOff)
            {
                int minutes = Minutes;
                string active = T(activeMinutes + " 分钟自动关屏", "Auto off · " + activeMinutes + " min");
                TopStatusBadgeText.Text = minutes == activeMinutes
                    ? active : T("保存后 · " + minutes + " 分钟", "After saving · " + minutes + " min");
                TopStatusBadge.ToolTip = minutes == activeMinutes ? null : active;
            }
            TopStatusSub.Text = verified
                ? (String.IsNullOrWhiteSpace(displayProtection)
                    ? T("显示器已匹配 · 已启用窗口位置恢复", "Display matched · Window position restoration enabled")
                    : displayProtection)
                : "";
            TopStatusSub.Visibility = String.IsNullOrEmpty(TopStatusSub.Text) ? Visibility.Collapsed : Visibility.Visible;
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
                var title = new TextBlock { Text = display, FontSize = 13, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis };
                var sub = new TextBlock { Text = path, FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 11, MaxWidth = 260,
                    HorizontalAlignment = HorizontalAlignment.Left, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = path };
                title.SetResourceReference(TextBlock.ForegroundProperty, "Text1");
                sub.SetResourceReference(TextBlock.ForegroundProperty, "Text3");
                var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                textStack.Children.Add(title);
                textStack.Children.Add(sub);

                string capturedPath = path;
                var removeBtn = new Button { Content = T("移除", "Remove"), Style = (Style)FindResource("SecondaryButton"),
                    VerticalAlignment = VerticalAlignment.Center, IsEnabled = !viewBusy && !listBusy };
                removeBtn.Click += delegate
                {
                    if (!removeBtn.IsEnabled) return;
                    selectedWhitelistPath = capturedPath;
                    if (RemovePathRequested != null) RemovePathRequested(capturedPath);
                    else if (WhitelistRemoveRequested != null) WhitelistRemoveRequested();
                };

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.Children.Add(AppTile(icon, display));
                textStack.Margin = new Thickness(0, 0, 14, 0);
                Grid.SetColumn(textStack, 1);
                grid.Children.Add(textStack);
                Grid.SetColumn(removeBtn, 2);
                grid.Children.Add(removeBtn);

                var rowBorder = new Border { MinHeight = 48, Padding = new Thickness(14, 11, 14, 11),
                    BorderThickness = new Thickness(0, shown == 1 ? 0 : 1, 0, 0), Child = grid };
                rowBorder.SetResourceReference(Border.BorderBrushProperty, "Stroke");
                WhitelistRows.Children.Add(rowBorder);
                whitelistRows.Add(new WhitelistRow { Path = capturedPath, Icon = icon, Remove = removeBtn });
            }

            WhitelistEmptyPanel.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
            WhitelistEmptyMessage.SetResourceReference(TextBlock.TextProperty, appliedWhitelist.Length == 0 ? "Str_WhitelistEmpty" : "Str_WhitelistNoResults");
            UpdateIcons();
        }

        internal void SetSources(PlayingSource[] sources, bool known)
        {
            sources = sources ?? new PlayingSource[0];
            string next = (known ? "known" : "unknown") + "\n" + String.Join("\n", sources.Select(source => source.Path + "\0" + source.Name + "\0" + (source.Whitelisted ? "1" : "0") + (source.Protected ? "1" : "0") + (source.PlaybackUnconfirmed ? "1" : "0")));
            if (sourcesKey == next) return;
            sourcesKey = next;
            currentSources = sources;
            audioKnown = known;

            sourceRows.Clear();
            PlayingRows.Children.Clear();
            foreach (PlayingSource source in sources)
            {
                var image = new Image { Width = 30, Height = 30, Margin = new Thickness(0, 0, 10, 0), Stretch = Stretch.Uniform };
                var name = new TextBlock { Text = source.Name, FontSize = 13.5, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis };
                var status = new TextBlock
                {
                    Text = (source.PlaybackUnconfirmed ? T("发声状态待确认", "Audio playback status unconfirmed") : T("正在播放", "Playing")) +
                        (playbackLimitReached && source.Whitelisted ? T(" · 已到兜底上限，播放保护已结束", " · Playback protection limit reached")
                        : source.Protected ? T(" · 暂不自动关屏", " · keeping screen awake")
                        : userPaused && source.Whitelisted ? T(" · 自动关屏已手动暂停", " · auto off manually paused")
                        : source.Whitelisted ? T(" · 白名单保护当前未生效", " · protection currently inactive")
                        : T(" · 尚未加入白名单", " · not allowlisted")),
                    Style = (Style)FindResource("RowSubtitle"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                name.SetResourceReference(TextBlock.ForegroundProperty, "Text1");
                status.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(name);
                text.Children.Add(status);

                var add = new Button { Content = T("加入", "Add"), Style = (Style)FindResource("SecondaryButton"), VerticalAlignment = VerticalAlignment.Center };
                string identity = source.Path;
                add.Click += delegate
                {
                    if (!add.IsEnabled) return;
                    if (AddPathRequested != null) AddPathRequested(identity);
                    else if (WhitelistAddRequested != null) WhitelistAddRequested();
                };

                var columns = new Grid();
                columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
                columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                columns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                columns.Children.Add(AppTile(image, source.Name));
                text.Margin = new Thickness(0, 0, 14, 0);
                Grid.SetColumn(text, 1);
                columns.Children.Add(text);
                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var label = new TextBlock { Text = source.Protected ? T("保护中", "Protected") : T("未保护", "Unprotected"),
                    FontSize = 11, FontWeight = FontWeights.SemiBold };
                label.SetResourceReference(TextBlock.ForegroundProperty, source.Protected ? "Success" : "Text2");
                var badge = new Border { Child = label, Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(9),
                    Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                badge.SetResourceReference(Border.BackgroundProperty, source.Protected ? "SuccessSurface" : "FillHover");
                actions.Children.Add(badge);
                actions.Children.Add(add);
                Grid.SetColumn(actions, 2);
                columns.Children.Add(actions);

                var root = new Border { MinHeight = 52, Padding = new Thickness(14, 11, 14, 11), BorderThickness = new Thickness(0, 1, 0, 0), Child = columns };
                root.SetResourceReference(Border.BorderBrushProperty, "Stroke");
                PlayingRows.Children.Add(root);
                sourceRows[identity] = new SourceRow { Root = root, Icon = image, Name = name, Add = add };
            }

            PlaybackEmptyPanel.Visibility = known && sources.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            bool unconfirmed = sources.Any(source => source.Protected && source.PlaybackUnconfirmed) ||
                (sources.Length > 0 && sources.All(source => source.PlaybackUnconfirmed));
            bool listed = sources.Any(source => source.Whitelisted);
            bool listedPlaybackConfirmed = sources.Any(source => source.Whitelisted && !source.PlaybackUnconfirmed);
            playbackSummary = known && unconfirmed
                ? T("发声状态待确认", "Audio playback status unconfirmed") +
                    (playbackLimitReached ? T("，已到兜底上限，播放保护已结束", ". Playback protection limit reached")
                    : sources.Any(source => source.Protected) ? T("，已暂缓自动关屏", ". Auto screen-off is paused")
                    : userPaused && listed ? T("，自动关屏已被手动暂停", ". Auto off is manually paused")
                    : listed ? T("，白名单保护当前未生效", ". Protection is inactive")
                    : "")
                : known
                ? (sources.Length == 0 ? T("当前没有检测到播放", "No active playback detected")
                    : playbackLimitReached ? T("已到超时兜底上限，不再暂缓自动关屏", "Safety timeout reached; automatic screen-off resumed")
                    : sources.Any(source => source.Protected) ? T("白名单软件正在播放，已暂缓自动关屏", "An allowlisted app is playing; auto screen-off is paused")
                    : userPaused && listed ? T("自动关屏已被手动暂停", "Auto off is manually paused")
                    : listedPlaybackConfirmed ? T("白名单软件正在播放，播放保护当前未生效", "An allowlisted app is playing. Protection is inactive")
                    : T("检测到软件正在播放，加入白名单后播放时不自动关屏", "Playback detected. You can allowlist an app to keep the screen awake"))
                : T("暂无法读取播放状态，自动关屏保持暂停", "Playback state is unavailable. Auto off remains paused");

            UpdatePlaybackSummary();
            UpdateIcons();
            UpdateSourceButtons();
        }

        private Border AppTile(Image icon, string display)
        {
            double size = icon.Width;
            var initials = new TextBlock { Text = String.IsNullOrWhiteSpace(display) ? "?" : System.Globalization.StringInfo.GetNextTextElement(display),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                FontSize = size == 30 ? 12 : 11, FontWeight = FontWeights.Bold };
            initials.SetResourceReference(TextBlock.ForegroundProperty, "AccentSoftForeground");
            var fallback = new Border { CornerRadius = new CornerRadius(8), Child = initials };
            fallback.SetResourceReference(Border.BackgroundProperty, "AccentSoft");
            var visibility = new Style(typeof(Border));
            visibility.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
            var missing = new DataTrigger { Binding = new System.Windows.Data.Binding("Source") { Source = icon }, Value = null };
            missing.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible));
            visibility.Triggers.Add(missing);
            fallback.Style = visibility;
            var tile = new Grid();
            tile.Children.Add(fallback);
            var margin = icon.Margin;
            icon.Margin = new Thickness();
            tile.Children.Add(icon);
            return new Border { Width = size, Height = size, Margin = margin, VerticalAlignment = VerticalAlignment.Center, Child = tile };
        }

        public void SetPlaybackState(bool limitReached, bool pausedByUser)
        {
            if (playbackLimitReached == limitReached && userPaused == pausedByUser) return;
            playbackLimitReached = limitReached;
            userPaused = pausedByUser;
            sourcesKey = null;
            SetSources(currentSources, audioKnown);
        }

        private void ApplyResponsiveLayout()
        {
            if (SidebarColumn == null) return;
            double width = ActualWidth > 0 ? ActualWidth : Width;
            bool compact = width <= 620;
            SidebarColumn.Width = new GridLength(compact ? 64 : 164);
            Visibility labels = compact ? Visibility.Collapsed : Visibility.Visible;
            BrandText.Visibility = labels;
            GeneralNavText.Visibility = labels;
            PlaybackNavText.Visibility = labels;
            AppearanceNavText.Visibility = labels;
            AboutNavText.Visibility = labels;
            SidebarStatusText.Visibility = labels;
            SidebarStatusCapsule.Padding = compact ? new Thickness(3, 6, 3, 6) : new Thickness(10, 9, 10, 9);
            SidebarStatusIndicator.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            SidebarStatusDot.Margin = compact ? new Thickness() : new Thickness(0, 0, 7, 0);
            Grid.SetRow(SidebarStatusButton, compact ? 1 : 0);
            Grid.SetColumn(SidebarStatusButton, compact ? 0 : 1);
            SidebarStatusButton.Margin = compact ? new Thickness(0, 3, 0, 0) : new Thickness();
            for (int column = 3; column < SwatchGrid.ColumnDefinitions.Count; column++)
                SwatchGrid.ColumnDefinitions[column].Width = compact ? new GridLength(0) :
                    column % 2 == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(8);
            SwatchGrid.RowDefinitions[1].Height = new GridLength(compact ? 8 : 0);
            Grid.SetColumn(SwatchLightSolid, compact ? 0 : 4);
            Grid.SetColumn(SwatchDarkSolid, compact ? 2 : 6);
            Grid.SetRow(SwatchLightSolid, compact ? 2 : 0);
            Grid.SetRow(SwatchDarkSolid, compact ? 2 : 0);
            IdleActions.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
            IdleActions.HorizontalAlignment = compact ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            HotkeyActions.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
            HotkeyActions.HorizontalAlignment = compact ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            LimitActions.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
            LimitActions.HorizontalAlignment = compact ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            if (compact)
            {
                HotkeyActions.Margin = new Thickness(0, 7, 0, 0);
                LimitActions.Margin = new Thickness(0, 7, 0, 0);
            }
            else
            {
                HotkeyActions.Margin = new Thickness(0);
                LimitActions.Margin = new Thickness(0);
            }
        }

        internal void SetEffectiveMinutes(int? minutes)
        {
            if (effectiveMinutes == minutes) return;
            effectiveMinutes = minutes;
            if (appliedValues != null && minutes.HasValue && appliedValues.Minutes != minutes.Value)
            {
                bool edited = Minutes != appliedValues.Minutes;
                appliedValues.Minutes = minutes.Value;
                if (!edited) MinutesInput.Text = minutes.Value.ToString();
                UpdateDirtyState();
            }
            else UpdateDisplaySummary();
        }

        private void UpdateSidebarStatus()
        {
            SidebarStatusText.Text = displayPreparing ? T("准备中", "Preparing")
                : displayWorking ? T("核验中", "Checking")
                : displayReady ? T("屏幕已就绪", "Ready") : T("未就绪", "Not ready");
        }

        public void SetStatus(string ready, string protection, bool autoOffBlocked)
        {
            string status = (ready ?? "").Replace("✓ ", "");
            TopStatusTitle.Text = String.IsNullOrEmpty(status) ? T("屏幕已就绪", "Screen ready") : status;
            SidebarStatusText.ToolTip = status;
            SidebarStatusDot.ToolTip = status;
            TopStatusTitle.ToolTip = status;
            displayProtection = protection ?? "";
            this.autoOffBlocked = autoOffBlocked;
            UpdateDisplaySummary();
        }

        public void SetUpdate(string value, bool available, string phase = "", int percent = 0, bool canDownload = true, bool upToDate = false)
        {
            SetUpdateStatus(value, upToDate);
            bool transferring = phase == "downloading" || phase == "verifying";
            bool applying = phase == "applying";
            UpdateButton.Content = phase == "ready" ? T("保存并重启更新", "Save and restart to update")
                : phase == "verifying" ? T("正在校验…", "Verifying…")
                : phase == "downloading" ? T("正在下载…", "Downloading…")
                : phase == "checking" ? T("正在检查…", "Checking…")
                : applying ? T("正在准备…", "Preparing…")
                : available ? (canDownload ? T("下载更新", "Download update") : T("手动下载", "Download manually"))
                : FindResource("Str_BtnCheckUpdate");
            UpdateButton.IsEnabled = !transferring && !applying && phase != "checking";
            UpdateProgress.Visibility = transferring ? Visibility.Visible : Visibility.Collapsed;
            SetUpdateProgress(percent);
            CancelUpdateButton.Visibility = transferring ? Visibility.Visible : Visibility.Collapsed;
            ManualUpdateButton.Visibility = available && !transferring && !applying
                ? Visibility.Visible
                : Visibility.Collapsed;
        }


        internal void SetUpdateStatus(string value, bool upToDate)
        {
            if (latestUpdate != upToDate)
            {
                UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, upToDate ? "Success" : "Accent");
                UpdateLatestDot.Visibility = upToDate ? Visibility.Visible : Visibility.Collapsed;
            }
            latestUpdate = upToDate;
            UpdateStatusText.Text = upToDate ? T("已是最新", "Up to date") : value ?? "";
            UpdateStatusText.Visibility = String.IsNullOrEmpty(UpdateStatusText.Text) ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void SetUpdateProgress(int percent)
        {
            UpdateProgress.Value = Math.Max(0, Math.Min(100, percent));
        }

        private void OnReleaseHistoryClick(object sender, RoutedEventArgs e)
        {
            if (releaseHistory == null) {
                releaseHistory = ReleaseHistory.Read();
                RenderReleaseHistory();
            }
            ReleaseHistoryCard.Visibility = ReleaseHistoryCard.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }

        private void RenderReleaseHistory()
        {
            if (releaseHistory == null) return;
            var expanded = new HashSet<ReleaseHistoryEntry>(ReleaseVersions.Children.OfType<Expander>()
                .Where(item => item.IsExpanded).Select(item => (ReleaseHistoryEntry)item.Tag));
            bool firstRender = ReleaseVersions.Children.Count == 0;
            ReleaseVersions.Children.Clear();
            foreach (var release in releaseHistory) {
                var title = new StackPanel();
                title.Children.Add(ReleaseLine(release.Version + (release.Candidate ? T(" · 候选", " · Candidate") : ""), 13, true));
                var summary = release.Sections.Select(section =>
                    ReleaseSectionName(section.Kind) + " " + (english ? section.En.Length : section.Zh.Length) + T(" 项", ""));
                title.Children.Add(ReleaseLine(String.Join(" · ", new[] { release.Date }.Concat(summary).Where(value => !String.IsNullOrEmpty(value))), 11.5));
                var body = new StackPanel { Margin = new Thickness(23, 5, 0, 0) };
                foreach (var section in release.Sections) {
                    body.Children.Add(ReleaseLine(ReleaseSectionName(section.Kind), 12, true));
                    foreach (string item in english ? section.En : section.Zh) {
                        var bullet = ReleaseLine("•  " + item, 12);
                        bullet.Margin = new Thickness(0, 3, 0, 4);
                        body.Children.Add(bullet);
                    }
                }
                ReleaseVersions.Children.Add(new Expander {
                    Tag = release, Header = title, Content = body, Margin = new Thickness(0, 6, 0, 7),
                    IsExpanded = firstRender ? ReleaseVersions.Children.Count == 0 : expanded.Contains(release)
                });
            }
        }

        private string ReleaseSectionName(string kind)
        {
            switch (kind) {
                case "added": return T("新增", "Added");
                case "improved": return T("改进", "Improved");
                default: return T("修复", "Fixed");
            }
        }

        private static TextBlock ReleaseLine(string value, double size, bool emphasized = false)
        {
            var line = new TextBlock { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap };
            line.SetResourceReference(TextBlock.ForegroundProperty, emphasized ? "Text1" : "Text2");
            if (emphasized) line.FontWeight = FontWeights.SemiBold;
            return line;
        }

        public void SetError(string value)
        {
            ErrorText.Text = value ?? "";
            ErrorBanner.Visibility = String.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
        }

        public void SetValues(int minutes, string key, string lang, bool start, bool automatic, bool capped, int capMinutes, string theme, bool idleUpdateDownloads = false)
        {
            settingValues = true;
            try
            {
                string normalizedTheme = ThemeMode.Normalize(theme);
                minutes = NormalizeMinutes(minutes, 3);
                capMinutes = NormalizeMinutes(capMinutes, 60);
                MinutesInput.Text = minutes.ToString();
                DisplayShortcut(key ?? HotkeyBinding.Default.DisplayText);
                ShortcutEdited = false;
                ChineseChoice.IsChecked = lang != "en";
                EnglishChoice.IsChecked = lang == "en";
                StartupSwitch.IsChecked = start;
                UpdatesSwitch.IsChecked = automatic;
                IdleUpdatesSwitch.IsChecked = idleUpdateDownloads;
                ProtectionLimitSwitch.IsChecked = capped;
                ProtectionMinutesInput.Text = capMinutes.ToString();
                ApplyTheme(ThemeMode.GetColor(normalizedTheme), ThemeMode.GetMaterial(normalizedTheme));
                appliedValues = new AppliedSnapshot
                {
                    Minutes = minutes,
                    Shortcut = Shortcut,
                    Language = lang == "en" ? "en" : "zh-CN",
                    Startup = start,
                    Updates = automatic,
                    IdleUpdateDownloads = idleUpdateDownloads,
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
            return ShortcutEdited || appliedValues.Minutes != Minutes ||
                   !String.Equals(appliedValues.Shortcut, Shortcut, StringComparison.OrdinalIgnoreCase) ||
                   !String.Equals(appliedValues.Language, UiLanguage, StringComparison.OrdinalIgnoreCase) ||
                   appliedValues.Startup != Startup ||
                   appliedValues.Updates != Updates ||
                   appliedValues.IdleUpdateDownloads != IdleUpdateDownloads ||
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
            UpdateDisplaySummary();
        }

        private void ApplyBusy()
        {
            GeneralPage.IsEnabled = !viewBusy;
            GeneralControls.IsEnabled = !migrationNeeded;
            PlaybackPage.IsEnabled = !viewBusy;
            AppearancePage.IsEnabled = !viewBusy;
            AboutPage.IsEnabled = !viewBusy;
            UpdateDisplayActions();
            UpdateSourceButtons();
            foreach (var row in whitelistRows) row.Remove.IsEnabled = !viewBusy && !listBusy;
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
            foreach (var pair in sourceRows)
                if (pair.Value.Icon.Source == null) pair.Value.Icon.Source = icons.Read(pair.Key);
            foreach (var row in whitelistRows)
                if (row.Icon.Source == null) row.Icon.Source = icons.Read(row.Path);
        }

        private void UpdatePresetHighlight()
        {
            int current = Minutes;
            var presets = new[] { Preset1Button, Preset3Button, Preset5Button, Preset10Button };
            Brush accent = (Brush)FindResource("Accent");
            Brush accentSoft = (Brush)FindResource("AccentSoft");
            Brush stroke = (Brush)FindResource("Stroke");
            Brush text2 = (Brush)FindResource("Text2");
            Brush selectedText = (Brush)FindResource("AccentSoftForeground");
            foreach (var btn in presets)
            {
                if (btn == null) continue;
                int val = Int32.Parse((string)btn.Tag);
                bool active = val == current;
                btn.Background = active ? accentSoft : Brushes.Transparent;
                btn.BorderBrush = active ? accent : stroke;
                btn.Foreground = active ? selectedText : text2;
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
            if (CloseConfirmLayer.IsVisible)
            {
                if (e.Key == Key.Escape) { HideCloseConfirmation(); e.Handled = true; }
                return;
            }
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (HotkeyInput.IsKeyboardFocusWithin) { MoveFocusFromHotkey(); return; }
                Close();
                return;
            }
            if (e.Key == Key.S && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { OnSaveClick(sender, e); e.Handled = true; return; }
            string page;
            if (TryGetPageShortcut(e.Key, e.SystemKey, Keyboard.Modifiers, out page))
            {
                ShowPage(page);
                e.Handled = true;
            }
        }

        internal static bool TryGetPageShortcut(Key key, Key systemKey, ModifierKeys modifiers, out string page)
        {
            page = null;
            Key resolved = key == Key.System ? systemKey : key;
            if (!modifiers.HasFlag(ModifierKeys.Alt) || resolved < Key.D1 || resolved > Key.D4) return false;
            string[] pages = { "general", "playback", "appearance", "about" };
            page = pages[resolved - Key.D1];
            return true;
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
            string nextPage = (page ?? "general").ToLowerInvariant();
            bool pageChanged = currentPage != nextPage;
            if (pageChanged) PageScroll.ScrollToTop();
            currentPage = nextPage;
            GeneralPage.Visibility = currentPage == "general" ? Visibility.Visible : Visibility.Collapsed;
            PlaybackPage.Visibility = currentPage == "playback" ? Visibility.Visible : Visibility.Collapsed;
            AppearancePage.Visibility = currentPage == "appearance" ? Visibility.Visible : Visibility.Collapsed;
            AboutPage.Visibility = currentPage == "about" ? Visibility.Visible : Visibility.Collapsed;
            GeneralNav.IsChecked = currentPage == "general";
            PlaybackNav.IsChecked = currentPage == "playback";
            AppearanceNav.IsChecked = currentPage == "appearance";
            AboutNav.IsChecked = currentPage == "about";
            if (pageChanged && IsPlaybackPage && PlaybackPageShown != null) PlaybackPageShown();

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
            var btn = sender as RadioButton;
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
                    : highContrast ? SystemColors.WindowColor : ThemePalette.FallbackWindowColor(dark, solid);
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
            SwatchLightGlass.IsChecked = !dark && !solid;
            SwatchDarkGlass.IsChecked = dark && !solid;
            SwatchLightSolid.IsChecked = !dark && solid;
            SwatchDarkSolid.IsChecked = dark && solid;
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
            if (MigrationApply.IsEnabled && MigrationChoices.SelectedItem is int && MigrationRequested != null)
                MigrationRequested((int)MigrationChoices.SelectedItem);
        }
        private void OnCheckClick(object sender, RoutedEventArgs e) { if (((Button)sender).IsEnabled && RecheckRequested != null) RecheckRequested(); }
        private void OnRefreshPlayback(object sender, RoutedEventArgs e) { if (RefreshRequested != null) RefreshRequested(); }
        private void OnUpdateClick(object sender, RoutedEventArgs e) { if (UpdateRequested != null) UpdateRequested(); }
        private void OnCancelUpdateClick(object sender, RoutedEventArgs e) { if (CancelUpdateRequested != null) CancelUpdateRequested(); }
        private void OnManualUpdateClick(object sender, RoutedEventArgs e) { if (ManualUpdateRequested != null) ManualUpdateRequested(); }
        private void OnProjectHomepageClick(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://github.com/shilefumaoqu/ScreenOffTray") { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private void OnHelpClick(object sender, RoutedEventArgs e)
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "帮助.html");
            if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            NormalizeMinuteInputs();
            if (SaveButton.IsEnabled && SaveRequested != null) SaveRequested();
        }
        private void OnDiscardClick(object sender, RoutedEventArgs e)
        {
            if (appliedValues != null)
            {
                bool languageChanged = UiLanguage != appliedValues.Language;
                SetValues(appliedValues.Minutes, appliedValues.Shortcut, appliedValues.Language, appliedValues.Startup,
                    appliedValues.Updates, appliedValues.Cap, appliedValues.CapMinutes, appliedValues.Theme, appliedValues.IdleUpdateDownloads);
                ApplyLanguage(appliedValues.Language == "en");
                SetError("");
                if (languageChanged && LanguageRequested != null) LanguageRequested();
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
        private void OnMinuteInputLostFocus(object sender, KeyboardFocusChangedEventArgs e) { NormalizeMinuteInputs(); }
        private void OnMinuteInputPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            NormalizeMinuteInputs();
            Keyboard.ClearFocus();
        }
        private void OnHotkeyGotFocus(object sender, KeyboardFocusChangedEventArgs e) { HotkeyInput.SelectAll(); }
        private void OnHotkeyPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { e.Handled = true; MoveFocusFromHotkey(); return; }
            if (e.Key != Key.Tab) e.Handled = true;
        }
        private void OnResetHotkey(object sender, RoutedEventArgs e)
        {
            DisplayShortcut(HotkeyBinding.Default.DisplayText);
            ShortcutEdited = true;
            UpdateDirtyState();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!closeConfirmed && (closeBlocked || listBusy))
            {
                e.Cancel = true;
                return;
            }
            if (!closeConfirmed && HasUnsavedChanges)
            {
                e.Cancel = true;
                ShowCloseConfirmation();
                return;
            }
            base.OnClosing(e);
            if (e.Cancel) closeConfirmed = false;
        }

        private void DisplayShortcut(string shortcut)
        {
            HotkeyInput.Text = String.Join(" + ", shortcut.Split('+').Select(part => part.Trim()));
        }

        internal void CloseFromBackend()
        {
            closeConfirmed = true;
            Close();
        }

        private void ShowCloseConfirmation()
        {
            CloseConfirmLayer.Visibility = Visibility.Visible;
            ContinueEditingButton.Focus();
        }

        private void HideCloseConfirmation()
        {
            CloseConfirmLayer.Visibility = Visibility.Collapsed;
            SaveButton.Focus();
        }

        private void OnContinueEditing(object sender, RoutedEventArgs e) { HideCloseConfirmation(); }

        private void OnDiscardAndClose(object sender, RoutedEventArgs e)
        {
            if (closeBlocked || listBusy || !CloseConfirmLayer.IsVisible) return;
            if (appliedValues != null)
            {
                bool languageChanged = UiLanguage != appliedValues.Language;
                SetValues(appliedValues.Minutes, appliedValues.Shortcut, appliedValues.Language, appliedValues.Startup,
                    appliedValues.Updates, appliedValues.Cap, appliedValues.CapMinutes, appliedValues.Theme, appliedValues.IdleUpdateDownloads);
                ApplyLanguage(appliedValues.Language == "en");
                if (languageChanged && LanguageRequested != null) LanguageRequested();
            }
            closeConfirmed = true;
            Close();
        }

        private void MoveFocusFromHotkey()
        {
            ResetHotkeyButton.Focus();
            if (CaptureChanged != null) CaptureChanged(false);
        }

        private void NormalizeMinuteInputs()
        {
            settingValues = true;
            try
            {
                MinutesInput.Text = Minutes.ToString();
                ProtectionMinutesInput.Text = ProtectionMinutes.ToString();
            }
            finally { settingValues = false; }
            UpdatePresetHighlight();
            UpdateDirtyState();
        }

        private static int NormalizeMinutes(int value, int fallback)
        {
            return value >= 1 && value <= 1440 ? value : fallback;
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
