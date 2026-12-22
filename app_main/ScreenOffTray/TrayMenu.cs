using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ScreenOffTray.Ui
{
    internal sealed class UiText
    {
        internal readonly bool English;
        internal UiText(string language) { English = language == "en"; }
        internal string Pick(string zh, string en) { return English ? en : zh; }
        internal string Title { get { return Pick("自动关屏", "Display Off"); } }
        internal string Minutes(int n) { return n + Pick(" 分钟", " min"); }
    }

    internal enum TrayStatus { Ready, Paused, Playing, Warning }

    internal sealed class TrayMenu : IDisposable
    {
        private static readonly int[] PresetMinutes = { 1, 3, 5, 10 };
        internal readonly ContextMenuStrip Menu;
        internal readonly ToolStripMenuItem Immediate, Pause, Settings, Exit, QuickAllow;
        private readonly Font menuFont, titleFont, smallFont, chipFont, badgeFont, shortcutFont;
        private readonly UiText text;
        private readonly ToolStripLabel status, playback;
        private readonly ToolStripSeparator quickDivider;
        private readonly ToolStripMenuItem presetRow;
        private readonly ToolStripControlHost presetHost;
        private readonly Button[] presets = new Button[4];
        private readonly Bitmap glyphs;
        private ApplicationIconCache appIcons = new ApplicationIconCache();
        private string playingPath;
        private int titleHeight, detailHeight;
        private bool disposed;
        private readonly Panel presetPanel;
        private readonly Label presetLabel;
        private static readonly IntPtr SystemDpiContext = new IntPtr(-2);
        private readonly IntPtr ownerDpiContext;
        private readonly float scale;
        private bool highContrast = SystemInformation.HighContrast;
        private NotifyIcon icon;
        private Region menuRegion;
        private string detail = "", hotkey = "", screenCount = "", measuredTitle, quickAllowName;
        private TrayStatus tone;
        private int minutes;
        private bool dark, presetsEnabled;
        private Color Surface { get { return highContrast ? SystemColors.Menu : dark ? Color.FromArgb(28, 30, 38) : Color.White; } }
        private Color Stroke { get { return highContrast ? SystemColors.WindowText : dark ? Color.FromArgb(61, 66, 80) : Color.FromArgb(230, 232, 237); } }
        private Color Ink { get { return highContrast ? SystemColors.MenuText : dark ? Color.FromArgb(240, 242, 248) : Color.FromArgb(13, 15, 18); } }
        private Color Muted { get { return highContrast ? SystemColors.GrayText : dark ? Color.FromArgb(180, 187, 202) : Color.FromArgb(85, 91, 102); } }
        private Color Accent { get { return highContrast ? SystemColors.Highlight : dark ? Color.FromArgb(158, 182, 255) : Color.FromArgb(59, 102, 212); } }
        private Color Hover { get { return highContrast ? SystemColors.Highlight : dark ? Color.FromArgb(48, 56, 76) : Color.FromArgb(234, 240, 254); } }
        private Color ShortcutInk { get { return highContrast || dark ? Muted : Color.FromArgb(139, 146, 160); } }
        private Color NeutralBadge { get { return highContrast || dark ? Hover : Color.FromArgb(243, 244, 246); } }
        private Color PresetFill { get { return highContrast || dark ? Hover : Color.FromArgb(233, 238, 250); } }
        private Color Card { get { return highContrast ? Surface : dark ? Color.FromArgb(37, 40, 50) : Color.White; } }

        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern uint GetDpiForSystem();

        internal static NotifyIcon CreateNotifyIcon(Icon image)
        {
            // NotifyIcon positions the menu from its own HWND's DPI context.
            IntPtr previous = SetThreadDpiAwarenessContext(SystemDpiContext);
            try { return new NotifyIcon { Icon = image, Visible = true }; }
            finally { RestoreDpiContext(previous); }
        }

        internal static TrayMenu Create(UiText text, Action turnOff, Action pause, Action settings, Action exit,
            Action<int> setMinutes, Action quickAllow)
        {
            IntPtr previous = SetThreadDpiAwarenessContext(SystemDpiContext);
            try { return new TrayMenu(text, turnOff, pause, settings, exit, setMinutes, quickAllow, previous, GetDpiForSystem() / 96f); }
            finally { RestoreDpiContext(previous); }
        }

        private TrayMenu(UiText text, Action turnOff, Action pause, Action settings, Action exit,
            Action<int> setMinutes, Action quickAllow, IntPtr ownerDpiContext, float scale)
        {
            this.ownerDpiContext = ownerDpiContext;
            this.text = text;
            this.scale = scale;
            string face = text.English ? "Segoe UI" : "Microsoft YaHei UI";
            menuFont = new Font(face, 9.375f);
            titleFont = new Font(face, 9.75f, FontStyle.Bold);
            smallFont = new Font(face, 8.625f);
            chipFont = new Font(face, 8.25f);
            badgeFont = new Font(face, 8.25f, FontStyle.Bold);
            shortcutFont = new Font("Consolas", 7.875f);
            using (var stream = typeof(TrayMenu).Assembly.GetManifestResourceStream("ScreenOffTray.Ui.TrayGlyphs.png"))
            using (var source = new Bitmap(stream)) glyphs = new Bitmap(source);
            Menu = new PresetMenu(FocusPreset, Px(288)) {
                ShowImageMargin = false, ShowCheckMargin = false, Font = menuFont,
                Renderer = new MenuRenderer(this), Padding = new Padding(Px(8))
            };
            Menu.SizeChanged += delegate { ShapeMenu(); };
            Menu.Closed += delegate { ResetFullIconCache(); };
            appIcons.Changed += IconChanged;
            status = new ToolStripLabel { Name = "status", AutoSize = false, Size = new Size(Px(272), Px(62)), Margin = new Padding(0, 0, 0, Px(6)) };
            playback = new ToolStripLabel { Name = "playback", AutoSize = false, AutoToolTip = false,
                Size = new Size(Px(272), Px(25)), Margin = Padding.Empty, Available = false };
            Immediate = Item("immediate", text.Pick("立即关屏(&O)", "Turn off now (&O)"), turnOff);
            Pause = Item("pause", "", pause);
            QuickAllow = Item("allow", "", quickAllow);
            Settings = Item("settings", text.Pick("打开设置…(&S)", "Open Settings… (&S)"), settings);
            Exit = Item("exit", text.Pick("退出(&X)", "Exit (&X)"), exit);

            presetPanel = new Panel { Size = new Size(Px(272), Px(38)), Margin = Padding.Empty };
            presetLabel = new Label { Text = text.Pick("空闲时长", "Idle timer"), Font = smallFont,
                TextAlign = ContentAlignment.MiddleLeft, Bounds = new Rectangle(Px(11), 0, Px(83), Px(38)) };
            presetPanel.Controls.Add(presetLabel);
            // The chips are clickable in the main popup. The native submenu provides
            // the same options when navigating with the arrow keys.
            presetRow = new ToolStripMenuItem(text.Pick("空闲时长(&T)", "Idle timer (&T)")) { Name = "presetKeys" };
            int[] chipLeft = { 103, 141, 181, 220 };
            int[] chipWidth = { 35, 36, 35, 41 };
            for (int i = 0; i < presets.Length; i++) {
                int duration = PresetMinutes[i];
                var button = new PresetButton(Px(6)) { Text = duration + "m", Font = chipFont, FlatStyle = FlatStyle.Flat,
                    AccessibleName = text.Minutes(duration), Margin = Padding.Empty, UseVisualStyleBackColor = false,
                    Bounds = new Rectangle(Px(chipLeft[i]), Px(7), Px(chipWidth[i]), Px(24)) };
                button.Click += delegate { Menu.Close(); RunOwnerAction(() => setMinutes(duration)); };
                button.PreviewKeyDown += delegate(object sender, PreviewKeyDownEventArgs e) {
                    if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right) e.IsInputKey = true;
                };
                button.KeyDown += delegate(object sender, KeyEventArgs e) {
                    int offset = e.KeyCode == Keys.Left ? -1 : e.KeyCode == Keys.Right ? 1 : 0;
                    if (offset == 0) return;
                    presets[(Array.IndexOf(presets, button) + offset + presets.Length) % presets.Length].Focus();
                    e.Handled = e.SuppressKeyPress = true;
                };
                presets[i] = button;
                presetPanel.Controls.Add(button);
                presetRow.DropDownItems.Add(text.Minutes(duration), null, delegate { RunOwnerAction(() => setMinutes(duration)); });
            }
            presetHost = new ToolStripControlHost(presetPanel) { Name = "presets", AutoSize = false,
                Size = presetPanel.Size, Margin = Padding.Empty, Padding = Padding.Empty };
            quickDivider = Divider();
            Menu.Items.AddRange(new ToolStripItem[] { status, playback, Immediate, Pause, Divider(), presetHost,
                presetRow, QuickAllow, quickDivider, Settings, Exit });
            presetHost.Available = !highContrast;
            presetRow.Available = highContrast;
            Menu.Opening += delegate { ApplyHighContrast(SystemInformation.HighContrast); };
            QuickAllow.Available = false;
            Update("", false, false, false, false, false);
        }

        internal void Attach(NotifyIcon notifyIcon, Action openSettings)
        {
            icon = notifyIcon;
            // NotifyIcon assigns the popup's foreground owner and positions it by the taskbar.
            icon.ContextMenuStrip = Menu;
            onDoubleClick = delegate(object sender, MouseEventArgs e) {
                if (IsSettingsDoubleClick(e.Button)) RunOwnerAction(openSettings);
            };
            icon.MouseDoubleClick += onDoubleClick;
        }

        internal static bool IsSettingsDoubleClick(MouseButtons button) { return button == MouseButtons.Left; }

        private MouseEventHandler onDoubleClick;

        private void RunOwnerAction(Action action)
        {
            IntPtr previous = ownerDpiContext == IntPtr.Zero ? IntPtr.Zero : SetThreadDpiAwarenessContext(ownerDpiContext);
            try { action(); }
            finally { RestoreDpiContext(previous); }
        }

        private static void RestoreDpiContext(IntPtr previous)
        {
            if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous);
        }

        private bool FocusPreset()
        {
            if (highContrast || !presetPanel.Enabled) return false;
            return presets[Math.Max(0, Array.IndexOf(PresetMinutes, minutes))].Focus();
        }

        private sealed class PresetMenu : ContextMenuStrip
        {
            private readonly Func<bool> focusPreset;
            private readonly int menuWidth;
            internal PresetMenu(Func<bool> focusPreset, int menuWidth)
            { this.focusPreset = focusPreset; this.menuWidth = menuWidth; }

            protected override void CreateHandle()
            {
                IntPtr previous = SetThreadDpiAwarenessContext(SystemDpiContext);
                try { base.CreateHandle(); }
                finally { RestoreDpiContext(previous); }
            }

            public override Size GetPreferredSize(Size proposedSize)
            {
                Size size = base.GetPreferredSize(proposedSize);
                if (menuWidth > 0) size.Width = menuWidth;
                return size;
            }

            protected override bool ProcessDialogKey(Keys keyData)
            {
                if ((keyData == Keys.T || keyData == (Keys.Alt | Keys.T)) && focusPreset()) return true;
                return base.ProcessDialogKey(keyData);
            }

            protected override bool ProcessMnemonic(char charCode)
            {
                return (Char.ToUpperInvariant(charCode) == 'T' && focusPreset()) || base.ProcessMnemonic(charCode);
            }
        }

        private sealed class PresetButton : Button
        {
            private readonly int radius;
            internal PresetButton(int radius) { this.radius = radius; }
            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(Parent.BackColor);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
                using (var path = Round(bounds, radius))
                using (var fill = new SolidBrush(Enabled && ClientRectangle.Contains(PointToClient(Cursor.Position)) ?
                    FlatAppearance.MouseOverBackColor : BackColor))
                using (var pen = new Pen(FlatAppearance.BorderColor)) {
                    e.Graphics.FillPath(fill, path);
                    e.Graphics.DrawPath(pen, path);
                }
                TextRenderer.DrawText(e.Graphics, Text, Font, bounds, Enabled ? ForeColor : SystemColors.GrayText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(bounds, -3, -3));
            }
        }

        private int Px(int value) { return (int)Math.Round(value * scale); }
        private void ApplyHighContrast(bool enabled)
        {
            if (highContrast == enabled) return;
            highContrast = enabled;
            Menu.SuspendLayout();
            try {
                presetHost.Available = !enabled;
                presetRow.Available = enabled;
                UpdatePresetAppearance();
                if (enabled && menuRegion != null) {
                    Menu.Region = null;
                    menuRegion.Dispose();
                    menuRegion = null;
                }
            } finally { Menu.ResumeLayout(true); }
            ShapeMenu();
            Menu.Invalidate(true);
        }

        private void ShapeMenu()
        {
            if (highContrast || Menu.Width < 2 || Menu.Height < 2) return;
            using (var path = Round(Menu.ClientRectangle, Px(13))) {
                Region old = menuRegion;
                menuRegion = new Region(path);
                Menu.Region = menuRegion;
                if (old != null) old.Dispose();
            }
        }

        private ToolStripSeparator Divider()
        {
            return new ToolStripSeparator { AutoSize = false, Size = new Size(Px(272), Px(13)), Margin = Padding.Empty };
        }

        private ToolStripMenuItem Item(string name, string label, Action action)
        {
            var item = new ToolStripMenuItem(label) { Name = name, ShowShortcutKeys = false,
                AutoSize = false, Size = new Size(Px(288), Px(32)), Margin = Padding.Empty };
            item.Click += delegate { Menu.Close(); RunOwnerAction(action); };
            return item;
        }

        internal void Update(string summary, bool paused, bool canTurnOff, bool canPause, bool canSettings, bool exiting)
        {
            summary = summary ?? "";
            string pauseLabel = paused ? text.Pick("恢复自动关屏(&P)", "Resume auto off (&P)")
                : text.Pick("暂停自动关屏(&P)", "Pause auto off (&P)");
            if (status.Text == summary && Pause.Text == pauseLabel && Immediate.Enabled == (canTurnOff && !exiting) &&
                Pause.Enabled == (canPause && !exiting) && Settings.Enabled == (canSettings && !exiting) && Exit.Enabled == !exiting)
                return;
            IntPtr previous = SetThreadDpiAwarenessContext(SystemDpiContext);
            try {
                status.Text = summary;
                Pause.Text = pauseLabel;
                Immediate.Enabled = canTurnOff && !exiting;
                Pause.Enabled = canPause && !exiting;
                Settings.Enabled = canSettings && !exiting;
                Exit.Enabled = !exiting;
            } finally { RestoreDpiContext(previous); }
        }

        internal void SetDetails(string description, string shortcut, int screens, int idleMinutes, TrayStatus state,
            bool canEdit, string playingApp, string iconPath, bool useDark, string playbackActivity = null)
        {
            description = description ?? "";
            shortcut = shortcut ?? "";
            playbackActivity = playbackActivity ?? "";
            string screensText = screens > 0 ? screens + text.Pick(" 屏", screens == 1 ? " screen" : " screens") : "";
            bool measureStatus = measuredTitle != status.Text || detail != description || screenCount != screensText;
            bool paintPresets = measuredTitle == null || dark != useDark || minutes != idleMinutes || presetsEnabled != canEdit;
            if (!measureStatus && !paintPresets && hotkey == shortcut && tone == state &&
                playingPath == iconPath && quickAllowName == playingApp && playback.Text == playbackActivity) return;

            IntPtr previous = SetThreadDpiAwarenessContext(SystemDpiContext);
            Menu.SuspendLayout();
            try {
                detail = description;
                hotkey = shortcut;
                screenCount = screensText;
                tone = state;
                dark = useDark;
                minutes = idleMinutes;
                presetsEnabled = canEdit;
                Immediate.AccessibleDescription = hotkey;
                if (paintPresets) UpdatePresetAppearance();
                if (measureStatus) {
                    measuredTitle = status.Text;
                    status.AccessibleName = String.Join(" · ", new[] { measuredTitle, detail, screenCount }).TrimEnd(' ', '·');
                    int badgeWidth = BadgeWidth();
                    int titleWidth = Math.Max(1, status.Width - Px(42) - (badgeWidth > 0 ? badgeWidth + Px(8) : 0));
                    titleHeight = WrappedHeight(measuredTitle, titleFont, titleWidth, 3, Px(20));
                    detailHeight = String.IsNullOrEmpty(detail) ? 0 : WrappedHeight(detail, smallFont, status.Width - Px(42), 3, Px(16));
                    status.Height = Math.Max(Px(62), Px(11) + titleHeight + (detailHeight > 0 ? Px(4) + detailHeight : 0) + Px(11));
                    status.ToolTipText = status.AccessibleName;
                }
                playback.Text = playback.AccessibleName = playback.ToolTipText = playbackActivity;
                playback.Available = playbackActivity.Length != 0;
                playingPath = iconPath;
                quickAllowName = playingApp;
                QuickAllow.Available = !String.IsNullOrEmpty(playingApp);
                QuickAllow.Enabled = canEdit;
                if (QuickAllow.Available)
                    QuickAllow.Text = String.Format(text.Pick("将 {0} 加入白名单", "Add {0} to allowlist"), playingApp);
            } finally {
                try { Menu.ResumeLayout(true); }
                finally { RestoreDpiContext(previous); }
            }
            Menu.Invalidate(true);
        }

        private void UpdatePresetAppearance()
        {
            presetPanel.BackColor = Surface;
            presetLabel.ForeColor = Muted;
            presetPanel.Enabled = presetRow.Enabled = presetsEnabled;
            for (int i = 0; i < presets.Length; i++) {
                bool selected = PresetMinutes[i] == minutes;
                presets[i].BackColor = selected ? PresetFill : Surface;
                presets[i].ForeColor = selected && highContrast ? SystemColors.HighlightText : selected ? Accent : Muted;
                presets[i].Font = selected ? badgeFont : chipFont;
                presets[i].FlatAppearance.BorderColor = selected ? Accent : Stroke;
                presets[i].FlatAppearance.MouseOverBackColor = Hover;
                ((ToolStripMenuItem)presetRow.DropDownItems[i]).Checked = selected;
            }
        }

        private int BadgeWidth()
        {
            return screenCount.Length == 0 ? 0 : Math.Min(status.Width - Px(52),
                TextRenderer.MeasureText(screenCount, badgeFont, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + Px(17));
        }

        private int WrappedHeight(string value, Font font, int width, int lines, int minimum)
        {
            int line = TextRenderer.MeasureText("Ag", font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height;
            int height = TextRenderer.MeasureText(value ?? "", font, new Size(Math.Max(1, width), Int32.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
            return Math.Max(minimum, Math.Min(height, line * lines));
        }

        private void IconChanged(object sender, EventArgs e)
        {
            if (disposed || !Menu.IsHandleCreated || Menu.IsDisposed) return;
            try { Menu.BeginInvoke(new Action(delegate {
                if (disposed || Menu.IsDisposed || !Menu.Visible || !QuickAllow.Available || String.IsNullOrEmpty(playingPath)) return;
                if (appIcons.GetOrQueue(playingPath, Px(16)) != null) QuickAllow.Invalidate();
            })); } catch (InvalidOperationException) { }
        }

        private void ResetFullIconCache()
        {
            if (disposed || !appIcons.IsFull) return;
            appIcons.Dispose();
            appIcons = new ApplicationIconCache();
            appIcons.Changed += IconChanged;
        }

        internal static Color StatusColor(TrayStatus value)
        {
            switch (value) {
                case TrayStatus.Paused: return Color.FromArgb(121, 130, 148);
                case TrayStatus.Playing: return Color.FromArgb(57, 96, 216);
                case TrayStatus.Warning: return Color.FromArgb(194, 111, 12);
                default: return Color.FromArgb(31, 157, 85);
            }
        }

        private static GraphicsPath Round(Rectangle bounds, int radius)
        {
            var path = new GraphicsPath();
            int d = Math.Max(1, Math.Min(2 * radius, Math.Min(bounds.Width, bounds.Height)));
            path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public void Dispose()
        {
            if (icon != null) {
                if (Object.ReferenceEquals(icon.ContextMenuStrip, Menu)) icon.ContextMenuStrip = null;
                icon.MouseDoubleClick -= onDoubleClick;
                icon = null;
            }
            disposed = true;
            appIcons.Changed -= IconChanged;
            Menu.Dispose();
            appIcons.Dispose();
            if (menuRegion != null) menuRegion.Dispose();
            glyphs.Dispose();
            shortcutFont.Dispose();
            badgeFont.Dispose();
            chipFont.Dispose();
            smallFont.Dispose();
            titleFont.Dispose();
            menuFont.Dispose();
        }

        private sealed class MenuRenderer : ToolStripRenderer
        {
            private readonly TrayMenu view;
            private const TextFormatFlags TextFlags = TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis |
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;

            internal MenuRenderer(TrayMenu view) { this.view = view; }
            private int P(int value) { return view.Px(value); }

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            { e.Graphics.Clear(view.Surface); }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                if (view.highContrast) { ControlPaint.DrawBorder(e.Graphics, e.AffectedBounds, view.Stroke, ButtonBorderStyle.Solid); return; }
                var rect = e.AffectedBounds;
                rect.Width--; rect.Height--;
                using (var pen = new Pen(view.Stroke))
                using (var path = Round(rect, P(13))) e.Graphics.DrawPath(pen, path);
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                if (e.ToolStrip != view.Menu) { base.OnRenderSeparator(e); return; }
                int start = P(12) - e.Item.Bounds.Left;
                int end = view.Menu.Width - P(12) - e.Item.Bounds.Left - 1;
                using (var pen = new Pen(view.Stroke)) e.Graphics.DrawLine(pen, start, e.Item.Height / 2, end, e.Item.Height / 2);
            }

            protected override void OnRenderLabelBackground(ToolStripItemRenderEventArgs e)
            {
                if (e.Item != view.status) return;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var card = new SolidBrush(view.Card))
                using (var pen = new Pen(view.Stroke))
                using (var path = Round(new Rectangle(0, 0, e.Item.Width - 1, e.Item.Height - 1), P(9))) {
                    e.Graphics.FillPath(card, path);
                    e.Graphics.DrawPath(pen, path);
                }
                using (var dot = new SolidBrush(StatusColor(view.tone))) e.Graphics.FillEllipse(dot, P(13), P(16), P(9), P(9));
                if (view.screenCount.Length > 0) {
                    int width = view.BadgeWidth();
                    var badge = new Rectangle(e.Item.Width - width - P(13), P(11), width, P(20));
                    using (var fill = new SolidBrush(view.NeutralBadge))
                    using (var border = new Pen(view.Stroke))
                    using (var outline = Round(badge, P(10))) {
                        e.Graphics.FillPath(fill, outline);
                        e.Graphics.DrawPath(border, outline);
                    }
                    TextRenderer.DrawText(e.Graphics, view.screenCount, view.badgeFont, badge,
                        view.highContrast ? SystemColors.HighlightText : view.Muted, TextFlags | TextFormatFlags.HorizontalCenter);
                }
                int badgeWidth = view.BadgeWidth();
                int titleWidth = Math.Max(1, e.Item.Width - P(42) - (badgeWidth > 0 ? badgeWidth + P(8) : 0));
                var wrap = TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
                TextRenderer.DrawText(e.Graphics, e.Item.Text, view.titleFont,
                    new Rectangle(P(30), P(11), titleWidth, view.titleHeight), view.Ink, wrap);
                if (view.detailHeight > 0)
                    TextRenderer.DrawText(e.Graphics, view.detail, view.smallFont,
                        new Rectangle(P(30), P(11) + view.titleHeight + P(4), e.Item.Width - P(42), view.detailHeight), view.Muted, wrap);
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if (!e.Item.Selected || !e.Item.Enabled) return;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var fill = new SolidBrush(view.Hover))
                using (var path = Round(new Rectangle(P(8), 0, e.Item.Width - P(16), e.Item.Height), P(8))) e.Graphics.FillPath(fill, path);
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                if (e.Item == view.status) return;
                if (e.Item == view.playback) {
                    TextRenderer.DrawText(e.Graphics, e.Text, view.smallFont,
                        new Rectangle(P(13), 0, e.Item.Width - P(26), e.Item.Height), view.Muted,
                        TextFlags | TextFormatFlags.NoPrefix);
                    return;
                }
                bool selected = e.Item.Selected && e.Item.Enabled;
                Color ink = selected && view.highContrast ? SystemColors.HighlightText : e.Item.Enabled ? view.Ink : view.Muted;
                if (e.ToolStrip != view.Menu) { e.TextColor = ink; base.OnRenderItemText(e); return; }
                Color secondary = selected && view.highContrast ? SystemColors.HighlightText : view.Muted;
                int reserved = e.Item == view.Immediate && view.hotkey.Length > 0 ? P(117) : P(19);
                Image appIcon = e.Item == view.QuickAllow && !String.IsNullOrEmpty(view.playingPath)
                    ? view.appIcons.GetOrQueue(view.playingPath, P(16)) : null;
                if (appIcon != null)
                    e.Graphics.DrawImage(appIcon, new Rectangle(P(18), (e.Item.Height - P(16)) / 2, P(16), P(16)));
                else DrawGlyph(e.Graphics, e.Item.Name, secondary, e.Item.Height);
                string label = e.Text;
                int mnemonic = label.LastIndexOf("(&", StringComparison.Ordinal);
                if (e.Item != view.QuickAllow && mnemonic >= 0) label = label.Substring(0, mnemonic).TrimEnd();
                TextRenderer.DrawText(e.Graphics, label, view.menuFont,
                    new Rectangle(P(42), 0, e.Item.Width - P(42) - reserved, e.Item.Height), ink, TextFlags |
                    (e.Item.Name == "allow" ? TextFormatFlags.NoPrefix : (e.TextFormat & TextFormatFlags.HidePrefix)));
                if (reserved > P(19))
                    TextRenderer.DrawText(e.Graphics, view.hotkey, view.shortcutFont,
                        new Rectangle(e.Item.Width - reserved, 0, reserved - P(19), e.Item.Height),
                        selected && view.highContrast ? secondary : view.ShortcutInk,
                        TextFlags | TextFormatFlags.Right | TextFormatFlags.NoPrefix);
            }

            private void DrawGlyph(Graphics graphics, string item, Color color, int rowHeight)
            {
                int index;
                switch (item) {
                    case "immediate": index = 0; break;
                    case "pause": index = 1; break;
                    case "allow": index = 2; break;
                    case "settings": index = 3; break;
                    case "exit": index = 4; break;
                    default: return;
                }
                var previous = graphics.InterpolationMode;
                try {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    using (var tint = new ImageAttributes()) {
                        var matrix = new ColorMatrix();
                        matrix.Matrix00 = matrix.Matrix11 = matrix.Matrix22 = 0;
                        matrix.Matrix40 = color.R / 255f;
                        matrix.Matrix41 = color.G / 255f;
                        matrix.Matrix42 = color.B / 255f;
                        tint.SetColorMatrix(matrix);
                        var target = new Rectangle(P(19), (rowHeight - P(14)) / 2, P(14), P(14));
                        graphics.DrawImage(view.glyphs, target, index * 56, 0, 56, 56, GraphicsUnit.Pixel, tint);
                    }
                } finally { graphics.InterpolationMode = previous; }
            }

        }
    }

}
