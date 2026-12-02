using System;
using System.Drawing;
using System.Windows.Forms;
using OledPrototype;
using ScreenOffTray.Ui;

namespace ScreenOffTray
{
    internal sealed partial class TrayApplicationContext
    {
        private readonly UnexpectedDisplayRetry _displayRetry = new UnexpectedDisplayRetry();
        private DisplayOutputNotice _outputNotice;
        private bool _retryOffSession, _explicitPreparation;
        private long _nextPreparationNotice;
        private bool _sceneWasPaused, _sceneTrayNoticeShown;
        private string _lastSceneTrayNotice;
        private Action<string,string,ToolTipIcon> _sceneTrayNoticeSink;

        private void ObserveTrustedScene()
        {
            if (_setup.ScenePaused) {
                _sceneWasPaused = true;
                if (_setup.SceneUntrusted) {
                    CancelDisplayRetry("当前显示场景未通过核验，本次重关已取消。",
                        "The display scene could not be verified. The screen-off retry was cancelled.");
                }
                if (_setup.HasTrustedPreparation && _setup.HasPresentableResult)
                    NotifyScenePausedOnce();
            } else if (_sceneWasPaused && _setup.IsReady) {
                _sceneWasPaused = false;
                NotifySceneRecoveredOnce();
                _autoTiming.ResetCountdown();
                _session.RestartIdleCountdown();
                _triggeredForIdlePeriod = false;
            }
        }

        private void NotifyScenePausedOnce()
        {
            if (_sceneTrayNoticeShown) return;
            _sceneTrayNoticeShown = true;
            _lastSceneTrayNotice = "paused";
            ShowSceneTrayNotice(
                "显示场景发生变化，关屏已暂停。稳定后会重新检查；需要你操作时可在设置中查看原因。",
                "The display setup changed, so screen-off is paused. It will be checked once stable. Open Settings if it needs attention.",
                ToolTipIcon.Warning);
        }

        private void NotifySceneRecoveredOnce()
        {
            if (!_sceneTrayNoticeShown) return;
            _sceneTrayNoticeShown = false;
            if (_paused) {
                _lastSceneTrayNotice = "resumed-manually-paused";
                ShowSceneTrayNotice(
                    "显示场景已恢复并通过核验；自动关屏仍保持手动暂停。",
                    "The display scene returned and was verified. Automatic screen-off remains manually paused.",
                    ToolTipIcon.Info);
            } else {
                _lastSceneTrayNotice = "resumed";
                ShowSceneTrayNotice(
                    "显示场景已恢复，关屏重新启用，空闲计时已重新开始。",
                    "The display scene returned. Screen-off is enabled again and the idle timer restarted.",
                    ToolTipIcon.Info);
            }
        }

        private void ShowSceneTrayNotice(string zh, string en, ToolTipIcon icon)
        {
            try {
                if (_sceneTrayNoticeSink != null) {
                    _sceneTrayNoticeSink(zh, en, icon);
                    return;
                }
                if (_trayIcon != null) {
                    OledPrototype.Program.Log("scene_tray_notice; " + _lastSceneTrayNotice);
                    _trayIcon.ShowBalloonTip(5000, _text.Title, _text.Pick(zh, en), icon);
                }
            } catch (Exception ex) {
                if (_trayIcon != null) OledPrototype.Program.Log("scene_tray_notice_failed: " + ex.GetType().Name);
            }
        }

        private void CheckOffOutput()
        {
            long version = _setup.TopologyVersion;
            OffOutputReading? reading = _session.PollOffOutput(version);
            if (reading == OffOutputReading.Unknown)
                OledPrototype.Program.Log("off_output_check_unconfirmed");
            if (_setup.TopologyVersion != version) return;
            if (reading == OffOutputReading.External) {
                _sceneWasPaused = true;
                NotifyScenePausedOnce();
                return;
            }
            if (reading == OffOutputReading.PhysicalFallback) {
                if (!_setup.TryUseScene(version, _session.CompleteObservedPhysicalFallback)) _session.RequestOffOutputCheck();
                return;
            }
            bool restored = reading == OffOutputReading.PhysicalActive;
            if (!restored && reading != OffOutputReading.PhysicalActiveUntrusted) return;

            OledPrototype.Program.Log("off_output_check_original_physical_active");
            if (restored && (_exiting || !_session.ShouldRetryUnexpectedOff)) {
                if (!_setup.TryUseScene(version, _session.CompleteObservedDisplayReturn)) _session.RequestOffOutputCheck();
                return;
            }
            if (IsNormalWakeScene(reading, _session.NormalWakeRequested)) {
                return;
            }
            uint activity = _session.PhysicalInputVersion;
            try {
                if (_outputNotice == null) {
                    _outputNotice = new DisplayOutputNotice(_text);
                    _outputNotice.FormClosed += delegate { _outputNotice = null; StopDisplayRetry(); };
                }
                _outputNotice.DetectedAt(DateTime.Now);
                if (restored) {
                    ScheduleDisplayRetry(activity);
                } else {
                    _displayRetry.Cancel();
                    UpdateOutputNotice("当前布局尚未回到已准备的显示场景。保留恢复保护，关屏重试已暂停。",
                        "The prepared display layout has not returned. Wake protection remains in place and screen-off retry is paused.");
                }
                if (!_outputNotice.Visible) _outputNotice.Show();
            } catch (Exception ex) {
                _displayRetry.Cancel();
                OledPrototype.Program.Log("off_output_notice_failed: " + ex);
            }
            if (restored && !_setup.TryUseScene(version, _session.CompleteObservedDisplayReturn)) {
                CancelDisplayRetry("显示场景再次变化，本次重关已取消。", "The display scene changed again. Screen-off retry was cancelled.");
                _session.RequestOffOutputCheck();
            }
        }

        internal static bool IsNormalWakeScene(OffOutputReading? reading, bool normalWakeRequested)
        {
            return reading == OffOutputReading.PhysicalActiveUntrusted && normalWakeRequested;
        }

        private void ScheduleDisplayRetry(uint activity)
        {
            if (_paused || SettingsOpen) {
                _displayRetry.Cancel();
                UpdateOutputNotice("已确认原显示布局。当前自动关屏已暂停。",
                    "The original display layout is verified. Automatic screen-off is paused.");
                return;
            }
            if (_session.MultiScreenRecovery) {
                UseMultiScreenIdleCountdown();
                return;
            }
            UpdateOutputNotice("已确认原显示布局。随后 30 秒无人操作会尝试重新关屏。",
                "The original display layout is verified. Screen-off will be attempted after 30 seconds without input.");
            _displayRetry.Arm(_autoClock.ElapsedMilliseconds, activity);
        }

        private void UseMultiScreenIdleCountdown()
        {
            _displayRetry.Cancel();
            UpdateOutputNotice("已确认多屏布局。自动关屏将按设置的空闲时间执行。",
                "The multi-display layout is verified. Automatic screen-off uses the configured idle time.");
        }

        private void PollDisplayRetry()
        {
            if (!_displayRetry.Pending) return;
            if (_setup.MultiScreenReady) {
                UseMultiScreenIdleCountdown();
                return;
            }
            switch (_displayRetry.Poll(_autoClock.ElapsedMilliseconds, _session.PhysicalInputVersion,
                _session.CanStartSession, _setup.IsReady, _setup.Checking)) {
                case DisplayRetryAction.CountingDown:
                    UpdateOutputNotice("30 秒无人操作会尝试重新关屏。动一下键鼠即可保持亮屏。",
                        "Screen-off will be attempted after 30 seconds without input. Use the keyboard or mouse to keep it on.");
                    break;
                case DisplayRetryAction.Cancelled:
                    UpdateOutputNotice("已检测到你的操作，本次自动重关已取消。",
                        "Input detected. Automatic screen-off for this incident was cancelled.");
                    break;
                case DisplayRetryAction.Unavailable:
                    UpdateOutputNotice("显示条件尚未核验通过。本次未重新关屏，可打开设置检查。",
                        "Display conditions could not be verified. No new screen-off was attempted. Open Settings to check.");
                    break;
                case DisplayRetryAction.Retry:
                    _retryOffSession = true;
                    if (TryStartDisplayOffSession(true)) {
                        _triggeredForIdlePeriod = true;
                        UpdateOutputNotice("30 秒未检测到操作，正在尝试重新关屏。",
                            "No input for 30 seconds. Trying to turn the screen off again.");
                    } else {
                        _retryOffSession = false;
                        UpdateOutputNotice("当前条件暂不允许关屏，请从托盘或设置查看状态。",
                            "Current conditions prevent screen-off. See the tray or Settings for status.");
                    }
                    break;
            }
        }

        private void ObserveRetryResult()
        {
            if (!_retryOffSession) return;
            if (_session.VerifiedOff) {
                _retryOffSession = false;
                UpdateOutputNotice("已重新关屏。此提示会保留，方便你查看。",
                    "The screen was turned off again. This notice stays open for inspection.");
            } else if (!_session.IsBusy) {
                _retryOffSession = false;
                UpdateOutputNotice("本次重关已取消或未完成。可在设置中查看显示状态。",
                    "Screen-off was cancelled or did not complete. Check display status in Settings.");
            }
        }

        private void CancelDisplayRetry(string zh, string en)
        {
            if (StopDisplayRetry()) UpdateOutputNotice(zh, en);
        }

        private bool StopDisplayRetry()
        {
            bool pending = _displayRetry.Pending;
            _displayRetry.Cancel();
            if (_retryOffSession && _session.TryCancelAutomaticOff()) {
                _retryOffSession = false;
                return true;
            }
            return pending;
        }

        private void UpdateOutputNotice(string zh, string en)
        {
            if (_outputNotice != null) _outputNotice.Status = _text.Pick(zh, en);
        }

        private void ObserveExplicitPreparation()
        {
            if (_setup.IsReady) _nextPreparationNotice = 0;
            if (!_explicitPreparation || _setup.Preparing) return;
            _explicitPreparation = false;
            if (!_setup.HasVerifiedProfile && (_setup.LastAutoOutcome == null || !_setup.LastAutoOutcome.Success))
                NotifyPreparationRequired(true);
        }

        private void NotifyPreparationRequired(bool explicitAttempt)
        {
            long now = _autoClock.ElapsedMilliseconds;
            if (!explicitAttempt && now < _nextPreparationNotice) return;
            _nextPreparationNotice = now + OffOutputCheck.Interval;
            _trayIcon.ShowBalloonTip(5000, _text.Title,
                _text.Pick("显示准备未完成，未关屏。请打开设置查看原因。",
                    "Display preparation is incomplete. Open Settings to see why the screen stayed on."),
                ToolTipIcon.Warning);
        }
    }

    internal sealed class DisplayScaleChanges : IDisposable
    {
        private readonly System.Threading.AutoResetEvent signal = new System.Threading.AutoResetEvent(false);
        private readonly System.Threading.RegisteredWaitHandle subscription;
        private readonly UIntPtr cookie;
        internal bool Registered { get { return subscription != null; } }

        internal DisplayScaleChanges(Action changed)
        {
            int result = RegisterScaleChangeEvent(signal.SafeWaitHandle, out cookie);
            if (result != 0) {
                signal.Dispose();
                OledPrototype.Program.Log("display_scale_notification_unavailable=" + result);
                return;
            }
            subscription = System.Threading.ThreadPool.RegisterWaitForSingleObject(signal,
                (state, timedOut) => changed(), null, System.Threading.Timeout.Infinite, false);
        }

        public void Dispose()
        {
            if (subscription == null) return;
            subscription.Unregister(null);
            UnregisterScaleChangeEvent(cookie);
            signal.Dispose();
        }

        [System.Runtime.InteropServices.DllImport("shcore.dll", ExactSpelling = true)]
        private static extern int RegisterScaleChangeEvent(Microsoft.Win32.SafeHandles.SafeWaitHandle handle, out UIntPtr cookie);
        [System.Runtime.InteropServices.DllImport("shcore.dll", ExactSpelling = true)]
        private static extern int UnregisterScaleChangeEvent(UIntPtr cookie);
    }

    internal sealed class DisplayOutputNotice : Form
    {
        private readonly Label detected = new Label { AutoSize = true };
        private readonly Label status = new Label { AutoSize = true, MaximumSize = new Size(340, 0) };

        internal DisplayOutputNotice(UiText text)
        {
            Text = text.Pick("检测到意外亮屏", "Unexpected display output");
            AutoScaleMode = AutoScaleMode.Font;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowIcon = false;
            var content = new FlowLayoutPanel {
                AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Padding = new Padding(16), MinimumSize = new Size(372, 0)
            };
            var message = new Label { AutoSize = true,
                Text = text.Pick("关屏期间，原实体屏恢复了输出。", "The original display resumed output while it was off.") };
            var dismiss = new Button { AutoSize = true, Text = text.Pick("关闭提示", "Dismiss"), Margin = new Padding(3, 12, 3, 3) };
            dismiss.Click += delegate { Close(); };
            CancelButton = dismiss;
            content.Controls.AddRange(new Control[] { message, detected, status, dismiss });
            Controls.Add(content);
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        internal void DetectedAt(DateTime time) { detected.Text = time.ToString("yyyy-MM-dd HH:mm:ss"); }
        internal string Status { set { status.Text = value; } }
    }
}
