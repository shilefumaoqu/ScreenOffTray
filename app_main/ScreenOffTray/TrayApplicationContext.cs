using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using ScreenOffTray.Properties;
using ScreenOffTray.Shared;
using ScreenOffTray.SettingsTransport;
using ScreenOffTray.Ui;
using OledPrototype;
using ScreenOffTray.Playback;

namespace ScreenOffTray
{
    internal sealed partial class TrayApplicationContext : ApplicationContext
    {
        private const int DefaultTimeoutMinutes = 10, MinimumTimeoutMinutes = 1, MaximumTimeoutMinutes = 1440;
        private const uint KeepAwakeLeadMilliseconds = 30000U;
        private readonly NotifyIcon _trayIcon;
        private readonly TrayStatusIcons _trayIcons;
        private string _trayAllowPath;
        private TrayStatus _trayStatus;
        private bool _trayReady, _trayDark;
        private readonly OledSession _session;
        private readonly DisplaySetupState _setup;
        private TrayMenu _view;
        private readonly Timer _timer;
        private readonly ExitCleanup _exitCleanup = new ExitCleanup();
        private readonly Stopwatch _autoClock = Stopwatch.StartNew();
        private readonly AutoOffTiming _autoTiming;
        private readonly ManualOffRequest _manualOff;
        private AudioSnapshot _lastAudio;
        private int _audioChangeQueued;
        private long _snapshotVersion;
        private RuntimeSnapshot _runtimeSnapshot;
        private bool _savingSettings, _savingPromptHistory, _drainingSettings, _settingsDrained, _sessionExitReady;
        private AutoOffTimingResult _autoTimingState = new AutoOffTimingResult(0, AutoOffPauseReason.AudioUnknown);
        private readonly IAudioMonitor _audioMonitor;
        private volatile PlaybackOptions _playbackOptions;
        private string _playbackWhitelistWarning, _playbackLimitWarning;
        private AutoOffPauseReason? _lastLoggedAutoPause;
        private bool _finishingExit;
        private bool _displayOffSupported { get { return _session.Supported; } }
        private string _displayOffUnavailableReason { get { return _session.UnavailableReason; } }
        private UiText _text;
        private bool _initialSetupRequested, _initialSetupQueued;
        private readonly SetupPromptPolicy _setupPrompts;
        private bool _desktopDetachRunning, _displaySessionLocked;
        private string _lastDetachProfile;
        private long _lastDetachVersion;
        private bool _migrationDone, _historySaveWarning;
        private bool SettingsOpen { get { return _settingsHost != null; } }
        private string _hotkeyLoadWarning;
        private string _settingsFailure;
        private DisplayScaleChanges _displayScaleChanges;
        private long _lastManualNoticeAt;
        private string _lastManualNotice;
        private int _timeoutMinutes;
        private volatile bool _paused;
        private bool _exiting;
        private bool _triggeredForIdlePeriod, _keepAwakeRequested;
        private uint _lastPhysicalInputVersion;
        private readonly UpdateChecker _updates;
        private System.Threading.CancellationTokenSource _updateCancellation;
        private UpdateCheckResult _updateResult;
        private bool _autoUpdatesEnabled = true, _updateChecking, _automaticUpdateCheck, _pendingUpdateNotice;
        private bool _idleUpdateDownloads;
        internal const uint IdleUpdateDelayMilliseconds = 30000;
        private long _nextAutomaticUpdateCheck;
        private Version _lastUpdateNotice;
        private Form _updateNotice;
        private const long AutomaticUpdateInterval = 24L * 60 * 60 * 1000;

        internal TrayApplicationContext(bool initialSetupRequested = false,Action<bool,bool> startupConfirmation=null)
        {
            _initialSetupRequested = initialSetupRequested;_forceStartupGuide=initialSetupRequested;_startupConfirmation=startupConfirmation;
            _autoTiming = new AutoOffTiming(delegate { return _autoClock.ElapsedMilliseconds; });
            _manualOff = new ManualOffRequest(delegate { return _autoClock.ElapsedMilliseconds; });
            string language = "zh-CN";
            try { language = Settings.Default.Language; } catch (Exception ex) { _settingsFailure = ex.Message; }
            _text = new UiText(language);
            _updates = UpdateChecker.FromConfiguration();
            try {
                _autoUpdatesEnabled = Settings.Default.AutomaticUpdateChecks;
                _idleUpdateDownloads = Settings.Default.IdleUpdateDownloads;
            } catch { _autoUpdatesEnabled = false; }
            _timeoutMinutes = LoadTimeoutMinutes();
            _playbackOptions = LoadPlaybackOptions();
            _audioMonitor = new AudioMonitor();
            HotkeyBinding binding = HotkeyBinding.Default;
            try {
                HotkeyBinding saved; string reason;
                if (HotkeyBinding.TryParse(Settings.Default.ScreenOffHotkey, out saved, out reason)) binding = saved;
                else _hotkeyLoadWarning = _text.Pick("保存的快捷键无效，本次使用 Ctrl+Alt+F10；请在“关屏快捷键”中重新选择。", "The saved shortcut is invalid. Ctrl+Alt+F10 is used for this run; choose a new shortcut in Display-off hotkey.");
            } catch (Exception ex) { _settingsFailure = ex.Message; }
            bool introShown = false, previouslyPrepared = false; string lastNotice = "";
            try {
                introShown = Settings.Default.SetupIntroShown; lastNotice = Settings.Default.SetupLastNoticeKey;
                previouslyPrepared = !String.IsNullOrEmpty(Settings.Default.CompletedDisplayProfile);
            } catch (Exception ex) { _settingsFailure = ex.Message; }
            _setupPrompts = new SetupPromptPolicy(introShown, lastNotice, previouslyPrepared);
            // Cheap gate only. Native readiness work never runs inside the hook.
            _session = new OledSession(delegate { return _migrationDone && !_exiting && !_savingSettings && !_savingWhitelist && !_updateApplying && _settingsFailure==null && _setup != null && _setup.IsReady; }, binding, ReadAutomaticProtection,
                commit => _setup != null && _setup.TryCommitOff(commit),
                () => _setup == null ? 0 : _setup.TopologyVersion,
                (version, apply) => _setup != null && _setup.TryUseScene(version, apply),
                idle => PlaybackProtection.Classify(_audioMonitor.Latest, _playbackOptions, idle, _paused));
            _setup = new DisplaySetupState(Post, PostSetupCompletion);
            _setup.RecoveryStopConfirmationAvailable += _session.TrackRecoveryStop;
            _session.PrepareShortcutRequest = PrepareShortcutRequest;
            _session.FastPulseRequired = RequiresFastPulse;
            _session.PulseObserved = delegate {
                if (_session.VerifiedOff) CheckOffOutput();
                if (_exiting) TryFinishExit();
                else {
                    if (_migrationDone && !_session.IsBusy && !_setup.Preparing) _setup.CheckSettlingScene();
                    PollManualRequest(); PollDisplayRetry();
                }
            };
            _session.PhysicalObserved = delegate(InputKind kind,int id,bool injected) {
                if(_manualOff.Observe(kind,id,injected)) Post(delegate { CompleteManualRequest(OffRequestResult.Cancelled); });
            };
            ((AudioMonitor)_audioMonitor).Changed += AudioChanged;
            _trayIcons = new TrayStatusIcons();
            _trayIcon = TrayMenu.CreateNotifyIcon(_trayIcons.Get(TrayStatus.Warning, false, false));
            RebuildMenu();
            _session.Changed += SessionChanged;
            _session.AutomaticProtectionObserved += AutomaticProtectionObserved;
            _session.Problem += delegate(string message) { _trayIcon.ShowBalloonTip(5000, _text.Title, LocalizeSession(message), ToolTipIcon.Warning); };
            _session.ExitReady += delegate {_sessionExitReady=true;TryFinishExit();};
            _setup.Changed += SetupChanged;
            _session.OffSceneRejected += ScreenOffSceneRejected;
            SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
            SystemEvents.SessionSwitch += DisplaySessionChanged;
            _displayScaleChanges = new DisplayScaleChanges(() => DisplaySettingsChanged(null, EventArgs.Empty));
            if (!_displayScaleChanges.Registered) _setup.DisableSceneNotifications();
            _timer = new Timer { Interval = 5000 };
            _timer.Tick += delegate {
                RefreshAutomaticTiming();
                PollDesktopDetach();
                CheckIdleState();
                UpdateMenuState();
            };
            _timer.Tick += delegate { PollAutomaticUpdates(); TryIdleUpdateDownload(); NotifyAvailableUpdate(); };
            RefreshAutomaticTiming(); _timer.Start(); UpdateMenuState();
            if (_hotkeyLoadWarning != null) Post(delegate { _trayIcon.ShowBalloonTip(5000, _text.Title, _hotkeyLoadWarning, ToolTipIcon.Warning); });
            Task.Run(delegate {
                SettingsMigrationResult migration = SettingsMigration.Begin();
                bool startupEnabled=false;
                try {startupEnabled=ReadStartupForSave(false).Enabled;}
                catch(Exception ex){migration.CanFinish=false;migration.Warning="无法读取开机启动状态 / Startup status unavailable: "+ex.Message;}
                Post(delegate { _startupEnabled=startupEnabled;FinishMigration(migration); });
                OledPrototype.Program.Log("tray_started; timeout_minutes=" + _timeoutMinutes + "; input_hooks_registered=" + _session.Supported);
            });
        }
        private void Post(Action action)
        {
            if ((_exiting && (_setup == null || !_setup.Preparing)) || _session.IsDisposed || !_session.IsHandleCreated) return;
            try { _session.BeginInvoke(action); } catch (InvalidOperationException) { }
        }
        private void PostSetupCompletion(Action action)
        {
            if (_session.IsDisposed || !_session.IsHandleCreated)
                throw new InvalidOperationException("Setup completion dispatcher unavailable.");
            // Only setup lifecycle callbacks use this path during exit. Their
            // generation/disposal checks still run inside DisplaySetupState.
            _session.BeginInvoke(new Action(delegate {
                try { action(); }
                catch (Exception ex) {
                    OledPrototype.Program.Log("setup_completion_callback_failed: " + ex);
                    if (_exiting && !_setup.Preparing) ContinueExit();
                }
            }));
        }
        private void RebuildMenu()
        {
            var previous = _view;
            _view = TrayMenu.Create(_text, TurnOffDisplaysNow, TogglePause, ShowSettings, ExitApplication,
                SetTrayMinutes, AddTrayPlayingApp);
            if (previous != null) previous.Dispose();
            _view.Attach(_trayIcon, ShowSettings);
        }
        private bool CanEditFromTray
        {
            get { return _migrationDone && !_exiting && !_savingSettings && !_savingWhitelist && !_updateApplying &&
                !_session.IsBusy && !_setup.Preparing && _settingsFailure == null && !SettingsOpen; }
        }

        private async void SetTrayMinutes(int value)
        {
            if (!CanEditFromTray || value == _timeoutMinutes) return;
            _savingSettings = true;
            try {
                UpdateMenuState();
                await SerializedSettingsWriter.Default.UpdateAsync(delegate { Settings.Default.TimeoutMinutes = value; });
                _timeoutMinutes = value;
                _autoTiming.ResetCountdown();
                _triggeredForIdlePeriod = false;
                RefreshAutomaticTiming();
            } catch (Exception ex) {
                if (ex is AggregateException) _settingsFailure = ex.Message;
                if (!_exiting) ShowTraySaveError(ex.Message);
            } finally {
                _savingSettings = false;
                if (!_finishingExit) UpdateMenuState();
                if (_exiting) ContinueExit();
            }
        }

        private void AddTrayPlayingApp() { AddTrayPlayingApp(_trayAllowPath); }

        private async void AddTrayPlayingApp(string path)
        {
            if (!CanEditFromTray || path == null || !_playbackOptions.WhitelistKnown) return;
            AudioSnapshot live = _audioMonitor.Latest;
            if (live == null || !live.Known || live.Sources == null || !live.Sources.Any(source => source != null &&
                String.Equals(ExeIdentity.Normalize(source.ExePath), path, StringComparison.OrdinalIgnoreCase))) return;
            string error = await SaveWhitelistAsync(_playbackOptions.WhitelistPaths.Concat(new[] { path }).ToArray());
            if (error != null && !_exiting) ShowTraySaveError(error);
        }

        private void ShowTraySaveError(string detail)
        {
            _trayIcon.ShowBalloonTip(5000, "ScreenOffTray",
                _text.Pick("未能保存。", "Could not save.") + " " + LocalizeSession(detail), ToolTipIcon.Warning);
        }

        private void TogglePause()
        {
            _paused = !_paused;
            _autoTiming.ResetCountdown(); RefreshAutomaticTiming();
            if (_paused) {
                CancelDisplayRetry("已暂停自动关屏，本次不会重关。", "Automatic screen-off was paused. This incident will not trigger another switch.");
                _session.RequestEnd(false); ReleaseIdlePowerRequest();
            }
            UpdateMenuState();
        }
        private bool RequiresFastPulse()
        {
            // Display retries are armed while the session is still off. Keep
            // that cadence after the session has returned to the desktop.
            return _exiting || _manualOff.Pending || _displayRetry.Pending ||
                _setup.Checking || _setup.Preparing || _setup.HasPendingSceneCheck;
        }

        private void SetupChanged()
        {
            _session.RefreshPulseInterval();
            ObserveDesktopDetach();
            if (_setup.IsReady) _nextPreparationNotice = 0;
            ObserveTrustedScene();
            PollManualRequest();
            if (_exiting) { RefreshSettingsPanel(); if (!_setup.Preparing) ContinueExit(); return; }
            // A refresh temporarily prevents a new session, but does not invalidate
            // an already verified profile or release its existing idle power hold.
            if (!_setup.HasVerifiedProfile) ReleaseIdlePowerRequest();
            RefreshAutomaticTiming();
            PollDesktopDetach();
            UpdateMenuState();
            ObserveSetupPresentation();
            if (!_exiting && !_session.IsBusy) CheckIdleState();
        }
        private void DisplaySettingsChanged(object sender, EventArgs e)
        {
            _setup.SignalTopologyChange();
            if (_exiting) return;
            // Own setup changes still invalidate old proofs, without interrupting
            // the guarded setup transaction. Its completion schedules recheck.
            if (_setup.Preparing) return;
            Post(delegate {
                if (_exiting) return;
                if (_setup.Preparing) return;
                _setup.Invalidate();
                _session.CancelUncommittedOff();
            });
        }
        private void DisplaySessionChanged(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.SessionUnlock)
                System.Threading.Volatile.Write(ref _displaySessionLocked, e.Reason == SessionSwitchReason.SessionLock);
            DisplaySettingsChanged(sender, e);
        }

        private void ScreenOffSceneRejected()
        { _setup.Invalidate(); }
        private string SetupDetail(bool english) { return _setup.Detail(english); }

        private void PollDesktopDetach()
        {
            if (!_migrationDone || _exiting || _setup.Preparing || _desktopDetachRunning) return;
            var scene = _setup.SettledScene;
            if (scene == null) return;
            if (scene.PhysicalOnly) _lastDetachProfile = null;
            if (!scene.ManagedDisplayActive || IsDesktopDetachSuppressed(scene.Profile) ||
                _manualOff.Pending || _displayRetry.Pending || !_session.CanStartSession ||
                _savingSettings || _savingWhitelist || _updateApplying || _settingsFailure != null ||
                ReadDesktopDetachAdmission() != AutomaticPreparationAdmission.Allowed) return;

            ReleaseIdlePowerRequest();
            long version = _setup.TopologyVersion;
            _desktopDetachRunning = _setup.TryDetachManagedDisplay(scene, ReadDesktopDetachAdmission);
            if (_desktopDetachRunning) {
                _lastDetachProfile = scene.Profile;
                _lastDetachVersion = version;
            }
        }

        private bool IsDesktopDetachSuppressed(string profile)
        { return profile == _lastDetachProfile && _lastDetachVersion == _setup.TopologyVersion; }

        private AutomaticPreparationAdmission ReadDesktopDetachAdmission()
        {
            if (System.Threading.Volatile.Read(ref _exiting) ||
                System.Threading.Volatile.Read(ref _displaySessionLocked) || SystemInformation.TerminalServerSession ||
                !NativeMethods.IsOnInputDesktop()) return AutomaticPreparationAdmission.Blocked;
            // Leaving the managed virtual display in the awake desktop while
            // the mouse is in use lets windows reach it. The guarded detach
            // independently verifies the physical layout before applying.
            return AutomaticPreparationAdmission.Allowed;
        }

        private void ObserveDesktopDetach()
        {
            if (!_desktopDetachRunning || _setup.Preparing) return;
            _desktopDetachRunning = false;
            if (_exiting) return;
            var outcome = _setup.LastAutoOutcome;
            if (outcome != null && outcome.Success) {
                _lastDetachProfile = null;
                _autoTiming.ResetCountdown();
                _session.RestartIdleCountdown();
                _triggeredForIdlePeriod = false;
            } else if (outcome != null && (outcome.OriginalVerified || outcome.RecoveryUnresolved)) {
                // The attempted switch or rollback can itself send display events.
                _lastDetachVersion = _setup.TopologyVersion;
            }
        }
        internal static uint TickDelta(uint now, uint previous) { return unchecked(now - previous); }
        internal static bool ShouldTrigger(bool paused, bool alreadyTriggered, uint idleMilliseconds, int timeoutMinutes, bool displayRequired)
        {
            if (paused || alreadyTriggered || displayRequired || timeoutMinutes < MinimumTimeoutMinutes || timeoutMinutes > MaximumTimeoutMinutes) return false;
            return idleMilliseconds >= (uint)timeoutMinutes * 60U * 1000U;
        }
        internal static bool ShouldPrepareKeepAwake(uint idleMilliseconds, int timeoutMinutes)
        {
            if (timeoutMinutes < MinimumTimeoutMinutes || timeoutMinutes > MaximumTimeoutMinutes) return false;
            return idleMilliseconds >= (uint)timeoutMinutes * 60U * 1000U - KeepAwakeLeadMilliseconds;
        }
        internal static bool CanPollIdle(bool supported, bool sessionBusy, bool exiting) { return supported && !sessionBusy && !exiting; }
        private void AudioChanged()
        {
            if(System.Threading.Interlocked.Exchange(ref _audioChangeQueued,1)!=0)return;
            Post(delegate { System.Threading.Interlocked.Exchange(ref _audioChangeQueued,0);
                if(_exiting)return; RefreshAutomaticTiming(); UpdateMenuState();
            });
        }
        private void PollManualRequest()
        {
            if(_exiting) { _manualOff.Cancel(); return; }
            if (!_manualOff.Pending) return;
            string reason = ManualOffBlockReason();
            if (reason != null) {
                _manualOff.Cancel();
                ExplainManualOff(reason);
                UpdateMenuState();
                return;
            }
            var result=_manualOff.Poll(_setup.IsReady,_setup.Checking,delegate { return TryStartDisplayOffSession(false); });
            if(result.HasValue) CompleteManualRequest(result.Value);
        }
        private void CompleteManualRequest(OffRequestResult result)
        {
            if(result==OffRequestResult.Accepted) _triggeredForIdlePeriod=true;
            else if(result==OffRequestResult.Cancelled) {
                OledPrototype.Program.Log("manual_off_cancelled; reason=physical_input");
                _trayIcon.ShowBalloonTip(3000,_text.Title,_text.Pick("关屏已取消：检测到新的实体操作。","Display off cancelled by new physical input."),ToolTipIcon.Info);
            } else if(result==OffRequestResult.TimedOut)
                ExplainManualOff(_text.Pick("显示核验仍在进行，请稍后再按。","Display verification is still running. Try again shortly."));
            else if(result==OffRequestResult.Rejected)
                ExplainManualOff(ManualOffBlockReason() ?? (_setup.IsReady
                    ? _text.Pick("关屏暂不可用，请查看托盘状态。","Display off is temporarily unavailable. Check the tray status.")
                    : _text.Pick("显示未就绪，请打开设置检查准备状态。","The display is not ready. Open Settings to check preparation.")));
            UpdateMenuState();
        }
        private void RefreshAutomaticTiming()
        {
            if (_exiting || _session.IsBusy) return;
            uint physicalIdle = _session.PhysicalIdleMilliseconds;
            _lastAudio = _audioMonitor.Latest;
            _autoTimingState = _autoTiming.EvaluatePlayback(physicalIdle,
                PlaybackProtection.Classify(_lastAudio, _playbackOptions, physicalIdle, _paused));
            LogAutomaticTimingState();
        }
        private PlaybackProtectionState ReadAutomaticProtection()
        {
            uint idle=_session.PhysicalIdleMilliseconds;_lastAudio=_audioMonitor.Latest;
            var state=PlaybackProtection.Classify(_lastAudio,_playbackOptions,idle,_paused);
            _autoTimingState=_autoTiming.EvaluatePlayback(idle,state);
            return state;
        }
        private PlaybackPanelState ReadPlaybackPanel()
        {
            return _runtimeSnapshot==null ? new PlaybackPanelState {Audio=_lastAudio,AppliedOptions=_playbackOptions.Copy(),Timing=_autoTimingState} : _runtimeSnapshot.PlaybackView();
        }
        private PlaybackOptions LoadPlaybackOptions()
        {
            var options = new PlaybackOptions();
            try {
                options.PlaybackLimitEnabled = Settings.Default.PlaybackLimitEnabled;
                int minutes = Settings.Default.PlaybackLimitMinutes;
                if (minutes < 1 || minutes > 1440) throw new InvalidDataException("播放保护上限无效 / Invalid playback limit.");
                options.PlaybackLimitMinutes = minutes;
            } catch (Exception ex) { _playbackLimitWarning = ex.Message; }
            try { options.WhitelistPaths = PlaybackSettingsCodec.Deserialize(Settings.Default.PlaybackWhitelistPaths); }
            catch (Exception ex) {
                options.WhitelistKnown = false;
                _playbackWhitelistWarning = "白名单读取失败，自动关屏已暂停；原设置已保留 / Whitelist unavailable. Auto off is paused; saved data preserved: " + ex.Message;
            }
            return options;
        }
        private async Task<string> SaveWhitelistAsync(string[] paths)
        {
            if(_savingWhitelist)return "白名单正在保存，请稍候 / Allowlist is saving";
            _savingWhitelist=true;UpdateMenuState();
            try{return await SaveWhitelistTransactionAsync(paths);}
            finally{_savingWhitelist=false;if(!_finishingExit)UpdateMenuState();}
        }
        private async Task<string> SaveWhitelistTransactionAsync(string[] paths)
        {
            if(!_playbackOptions.WhitelistKnown)return "白名单无法读取，原数据已保留，请修复后重试。 / Allowlist could not be read; existing data was preserved.";
            if (!_migrationDone || _session.IsBusy || _setup.Preparing || _exiting || _settingsFailure != null)
                return "当前无法保存，请等待显示操作完成。 / Wait for display work to finish before saving.";
            try {
                string[] normalized = PlaybackSettingsCodec.Normalize(paths);
                string json=PlaybackSettingsCodec.Serialize(normalized);
                await SerializedSettingsWriter.Default.UpdateAsync(delegate {Settings.Default.PlaybackWhitelistPaths=json;});
                if(_exiting)return null;
                PlaybackOptions next = _playbackOptions.Copy(); next.WhitelistPaths = normalized; next.WhitelistKnown = true;
                _playbackOptions = next; _playbackWhitelistWarning = null;
                _triggeredForIdlePeriod = false; RefreshAutomaticTiming(); UpdateMenuState();
                return null;
            } catch (Exception ex) { if(ex is AggregateException){_settingsFailure=ex.Message;UpdateMenuState();} return "白名单未保存 / Whitelist was not saved" + "\r\n" + ex.Message; }
        }
        private void AutomaticProtectionObserved(PlaybackProtectionState protection)
        {
            // Use the same verdict at the screen-off boundary and in the timer.
            AutoOffPauseReason reason = protection.PauseReason;
            if (reason != AutoOffPauseReason.Playback && reason != AutoOffPauseReason.AudioUnknown &&
                reason != AutoOffPauseReason.PlaybackSettingsUnknown && reason != AutoOffPauseReason.UserPause) return;
            if (_paused) protection = new PlaybackProtectionState(AutoOffPauseReason.UserPause, false, null);
            _autoTimingState = _autoTiming.EvaluatePlayback(_session.PhysicalIdleMilliseconds, protection);
            ReleaseIdlePowerRequest(); LogAutomaticTimingState(); UpdateMenuState();
        }
        private void LogAutomaticTimingState()
        {
            // Only transitions are logged, never individual key/mouse activity.
            if (_lastLoggedAutoPause != _autoTimingState.PauseReason) {
                _lastLoggedAutoPause = _autoTimingState.PauseReason;
                OledPrototype.Program.Log("automatic_off_state; reason=" + _autoTimingState.PauseReason);
            }
        }
        private void CheckIdleState()
        {
            // Session owns recovery while preparing/off/restoring/draining.
            if (_displayRetry.Pending || _setup.Preparing || !CanPollIdle(_displayOffSupported, _session.IsBusy, _exiting)) return;
            if (!_session.CanStartSession || _settingsFailure!=null || _savingSettings) { ReleaseIdlePowerRequest(); return; }
            uint idleMilliseconds = _session.EffectiveIdle(Math.Min(
                _autoTimingState.IdleMilliseconds, _session.PhysicalIdleMilliseconds));
            if (!_migrationDone || !_setup.IsReady) {
                if (!_migrationDone || !_setup.HasVerifiedProfile) ReleaseIdlePowerRequest();
                if (_migrationDone && !_setup.MultiScreenTrialScene && !_setup.ScenePaused && _setup.HasSettledResult && !_autoTimingState.Blocked &&
                    ShouldTrigger(_paused, false, idleMilliseconds, _timeoutMinutes, false))
                    NotifyPreparationRequired(false);
                return;
            }
            uint physicalVersion = _session.PhysicalInputVersion;
            if (_lastPhysicalInputVersion != physicalVersion) {
                _lastPhysicalInputVersion = physicalVersion;
                ReleaseIdlePowerRequest(); _triggeredForIdlePeriod = false;
            }
            if (_autoTimingState.Blocked) { ReleaseIdlePowerRequest(); return; }
            if (_triggeredForIdlePeriod) return;
            if (!_keepAwakeRequested && ShouldPrepareKeepAwake(idleMilliseconds, _timeoutMinutes)) _keepAwakeRequested = NativeMethods.TryKeepSystemAwake();
            if (ShouldTrigger(_paused, _triggeredForIdlePeriod, idleMilliseconds, _timeoutMinutes, false) && TryStartDisplayOffSession(true)) _triggeredForIdlePeriod = true;
        }
        private bool TryStartDisplayOffSession(bool automatic)
        {
            if (_exiting || _savingSettings || _savingWhitelist || _updateApplying || _settingsFailure!=null ||
                (automatic && _paused) || !_displayOffSupported || !_migrationDone ||
                !_setup.IsReady || !_session.CanStartSession) return false;
            string trustedProfile = _setup.TrustedOffProfile;
            if (String.IsNullOrEmpty(trustedProfile)) return false;
            bool multiScreen = DisplayReadinessPolicy.IsMultiProfile(trustedProfile);
            return _session.TryBegin(automatic, _setup.CaptureOffSceneCheck(), trustedProfile, multiScreen);
        }
        private void ReleaseIdlePowerRequest()
        {
            if (_session.IsBusy) return;
            if (_keepAwakeRequested) { NativeMethods.AllowSystemSleep(); _keepAwakeRequested = false; }
        }
        private bool _sessionWasBusy;
        private void SessionChanged()
        {
            ObserveRetryResult();
            bool busy = _session.IsBusy;
            bool becameIdle = _sessionWasBusy && !busy;
            _sessionWasBusy = busy;
            if (!busy) {
                ReleaseIdlePowerRequest(); _triggeredForIdlePeriod = false;
                if (!_exiting && _migrationDone && !_setup.Preparing) {
                    VerifiedDisplayReturn? proof = _session.TakeVerifiedReturn();
                    bool accepted = proof.HasValue && _setup.TryAcceptVerifiedReturn(proof.Value);
                    if (becameIdle && !accepted) _setup.Invalidate();
                }
            }
            UpdateMenuState();
            if (becameIdle && !_exiting && _settingsHost != null)
                _settingsHost.Send(new Packet { Kind = "displayReturned" });
        }
        private Action PrepareShortcutRequest()
        {
            var host = _settingsHost;
            if (host == null || !host.OwnsForeground()) return TurnOffDisplaysNow;

            // Pointer and Tab input can still be queued in the editor when the hook runs.
            if (host.CaptureFocused || !_session.FocusGestureSettled) return null;
            uint press = _session.PressVersion;
            return delegate {
                if (Object.ReferenceEquals(_settingsHost, host) && press == _session.PressVersion)
                    host.ProbeShortcut(press);
            };
        }

        private string ManualOffBlockReason()
        {
            if (!_displayOffSupported) return LocalizeSession(_displayOffUnavailableReason);
            if (_session.IsBusy || !_session.CanStartSession) return LocalizeSession(_session.StateText);
            if (_setup.Preparing) return _text.Pick("显示正在准备，请等准备结束。","Display preparation is in progress.");
            if (_savingSettings || _savingWhitelist || _updateApplying) return _text.Pick("设置或更新正在处理，请稍后再试。","Settings or an update is being processed. Try again shortly.");
            if (_settingsFailure != null) return _text.Pick("设置无法读取，请在设置中检查。","Settings could not be read. Open Settings to check.");
            if (!_migrationDone) return _text.Pick("设置正在初始化，请稍后再试。","Settings are initializing. Try again shortly.");
            if (_setup.ScenePaused) return _setup.ScenePauseDetail(_text.English);
            return null;
        }

        private void ExplainManualOff(string message)
        {
            long now = _autoClock.ElapsedMilliseconds;
            if (_lastManualNotice == message && now - _lastManualNoticeAt < 2000) return;
            _lastManualNotice = message;
            _lastManualNoticeAt = now;
            OledPrototype.Program.Log("manual_off_blocked; " + message);
            _trayIcon.ShowBalloonTip(4000, _text.Title, message, ToolTipIcon.Warning);
        }

        private void TurnOffDisplaysNow()
        {
            if (_exiting) return;
            string reason = ManualOffBlockReason();
            if (reason != null) { ExplainManualOff(reason); return; }
            if (_manualOff.Pending) return;
            _lastPhysicalInputVersion = _session.PhysicalInputVersion;
            CompleteManualRequest(_manualOff.Begin(_setup.IsReady, _setup.Checking,
                delegate { return TryStartDisplayOffSession(false); }, _manualOff.HeldGesture()));
            if (_manualOff.Pending) _session.RefreshPulseInterval();
        }
        internal static bool NeedsShortcutReservation(HotkeyBinding applied,HotkeyBinding requested,bool registered,bool hooksAvailable,bool edited)
        {return !applied.SameAs(requested) || (edited && !registered && hooksAvailable);}
        private async Task<string> SaveSettingsAsync(SettingsValues values)
        {
            if(_savingSettings)return "正在保存，请稍候 / Saving; please wait.";
            _savingSettings=true;UpdateMenuState();
            try {return await SaveSettingsTransactionAsync(values);}
            finally {_savingSettings=false;if(!_finishingExit)UpdateMenuState();if(_exiting)ContinueExit();}
        }
        private async Task<string> SaveSettingsTransactionAsync(SettingsValues values)
        {
            if (values != null) values.InterfaceTheme=ThemeMode.Normalize(values.InterfaceTheme);
            if (values == null || values.Hotkey == null || values.TimeoutMinutes < MinimumTimeoutMinutes || values.TimeoutMinutes > MaximumTimeoutMinutes ||
                values.PlaybackLimitMinutes < 1 || values.PlaybackLimitMinutes > 1440 ||
                (values.Language != "zh-CN" && values.Language != "en")) return "请检查分钟数和快捷键。 / Check the timeout and shortcut.";
            if (!_migrationDone || _session.IsBusy || _setup.Preparing || _exiting || _settingsFailure != null) return "当前无法保存，请等待显示操作完成。 / Wait for display work to finish before saving.";
            Exception transactionFailure=null;
            HotkeyRegistration.Reservation reservation=null;
            bool startupWritten=false; object rollbackStartup=null; RegistryValueKind rollbackKind=RegistryValueKind.String;
            try {
                var startup=await Task.Run(delegate {return ReadStartupForSave(values.Startup);});
                if(_exiting)return "程序正在退出，设置未保存 / Application is exiting; settings were not saved";
                if(!startup.ReplaceAllowed)return "现有开机启动项归属不明，未覆盖。 / The existing startup entry is not owned by this app and was left intact.";
                bool startupChanged=startup.Changed;object oldStartup=startup.Value;RegistryValueKind oldKind=startup.Kind;
                rollbackStartup=oldStartup;rollbackKind=oldKind;
                string reason;
                if(NeedsShortcutReservation(_session.Hotkey,values.Hotkey,_session.HotkeyRegistered,_session.HooksAvailable,values.HotkeyEdited) && !_session.TryReserveHotkey(values.Hotkey,out reservation,out reason))
                    return (_session.HotkeyRegistered?"快捷键未更改，原快捷键仍有效 / Hotkey unchanged: ":"当前快捷键尚未注册，请重选组合 / Shortcut is unregistered; choose another combination: ")+reason;
                await SerializedSettingsWriter.Default.UpdateAsync(delegate {
                    try {
                        if(startupChanged) {WriteStartup(oldStartup,oldKind,values.Startup);startupWritten=true;}
                        Settings.Default.TimeoutMinutes=values.TimeoutMinutes;Settings.Default.Language=values.Language;
                        Settings.Default.ScreenOffHotkey=values.Hotkey.Serialize();Settings.Default.AutomaticUpdateChecks=values.AutomaticUpdateChecks;
                        Settings.Default.IdleUpdateDownloads=values.IdleUpdateDownloads;
                        Settings.Default.PlaybackLimitEnabled=values.PlaybackLimitEnabled;Settings.Default.PlaybackLimitMinutes=values.PlaybackLimitMinutes;
                        Settings.Default.InterfaceTheme=values.InterfaceTheme;
                    } catch { throw; }
                });
                if(reservation!=null)reservation.Commit();
                _session.RefreshHotkeyAvailability();
                if (_timeoutMinutes != values.TimeoutMinutes) _autoTiming.ResetCountdown();
                _timeoutMinutes = values.TimeoutMinutes; _startupEnabled=values.Startup;
                if(_text.English!=(values.Language=="en")){_text=new UiText(values.Language);RebuildMenu();}
                _triggeredForIdlePeriod = false;
                PlaybackOptions nextPlayback = _playbackOptions.Copy();
                nextPlayback.PlaybackLimitEnabled = values.PlaybackLimitEnabled;
                nextPlayback.PlaybackLimitMinutes = values.PlaybackLimitMinutes;
                _playbackOptions = nextPlayback; _playbackLimitWarning = null;
                RefreshAutomaticTiming();
                _idleUpdateDownloads = values.IdleUpdateDownloads;
                SetAutomaticUpdateChecks(values.AutomaticUpdateChecks);
                if (!_idleUpdateDownloads && _downloadingWhileIdle) CancelDownload();
                UpdateMenuState(); return null;
            } catch (Exception ex) {transactionFailure=ex;}
            finally {if(reservation!=null)reservation.Dispose();}
            if(transactionFailure is AggregateException) _settingsFailure=transactionFailure.Message;
            if(startupWritten) {
                try {await SerializedSettingsWriter.Default.Enqueue(delegate {RestoreStartup(values.Startup,rollbackStartup,rollbackKind);});}
                catch(Exception rollback) {_settingsFailure=rollback.Message;return "设置和开机启动回退失败 / Settings/startup rollback failed: "+rollback.Message;}
            }
            return "设置未保存 / Settings were not saved"+"\r\n"+transactionFailure.Message;
        }
        private sealed class StartupSnapshot
        {internal object Value;internal RegistryValueKind Kind=RegistryValueKind.String;internal bool Enabled,Changed,ReplaceAllowed;}
        private static StartupSnapshot ReadStartupForSave(bool requested)
        {
            var value=new StartupSnapshot();
            using(var key=Registry.CurrentUser.OpenSubKey(SettingsMigration.RunKey,false)) {
                value.Value=key==null?null:key.GetValue(SettingsMigration.RunName,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
                if(value.Value!=null)value.Kind=key.GetValueKind(SettingsMigration.RunName);
            }
            string path;bool enabled=SettingsMigration.TryExecutable(value.Value as string,out path) && String.Equals(path,Application.ExecutablePath,StringComparison.OrdinalIgnoreCase);
            value.Enabled=enabled;value.Changed=requested!=enabled;
            value.ReplaceAllowed=!value.Changed || value.Value==null || (value.Value is string && SettingsMigration.IsOwnedCommand((string)value.Value,Application.ExecutablePath));
            return value;
        }
        private static void WriteStartup(object expected, RegistryValueKind expectedKind, bool enabled)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(SettingsMigration.RunKey)) {
                object current = key.GetValue(SettingsMigration.RunName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (!Object.Equals(current, expected) || (current != null && key.GetValueKind(SettingsMigration.RunName) != expectedKind))
                    throw new InvalidOperationException("开机启动项已变化，请重新打开设置 / Startup entry changed; reopen Settings.");
                if (enabled) key.SetValue(SettingsMigration.RunName, "\"" + Application.ExecutablePath + "\"", RegistryValueKind.String);
                else key.DeleteValue(SettingsMigration.RunName, false);
            }
        }
        private static void RestoreStartup(bool writtenEnabled, object oldValue, RegistryValueKind oldKind)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(SettingsMigration.RunKey)) {
                object expected = writtenEnabled ? "\"" + Application.ExecutablePath + "\"" : null;
                object current = key.GetValue(SettingsMigration.RunName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (!Object.Equals(current, expected) || (current != null && key.GetValueKind(SettingsMigration.RunName) != RegistryValueKind.String))
                    throw new InvalidOperationException("启动项已被外部更改，未回写 / Startup entry changed externally and was left intact.");
                if (oldValue == null) key.DeleteValue(SettingsMigration.RunName, false);
                else key.SetValue(SettingsMigration.RunName, oldValue, oldKind);
            }
        }
        private int LoadTimeoutMinutes()
        {
            try { int value = Settings.Default.TimeoutMinutes; if (value >= MinimumTimeoutMinutes && value <= MaximumTimeoutMinutes) return value; } catch { }
            return DefaultTimeoutMinutes;
        }
        private string LocalizeSession(string value)
        { return LocalizeSession(value,_text.English); }
        private static string LocalizeSession(string value,bool english)
        {
            if (String.IsNullOrEmpty(value)) return "";
            string[] parts = value.Split(new[] { " / " }, StringSplitOptions.None);
            if (parts.Length > 1) return english ? parts[parts.Length - 1] : parts[0];
            return english ? "Display operation needs attention. " + value : value;
        }
        private void UpdateMenuState()
        {
            if(_finishingExit || _session.IsDisposed || _view==null)return;
            string idleStatus = AutoOffStatusText.Format(_autoTimingState, _timeoutMinutes, _text.English);
            if (_setup.MultiScreenReady)
                idleStatus = String.Format(_text.Pick("{0} 块实体屏 · {1}", "{0} physical displays · {1}"), _setup.Result.PhysicalCount, idleStatus);
            string status = !_exiting && _manualOff.Pending ? _text.Pick("正在核验显示条件…", "Verifying display conditions…") : _exiting ? (_setup.Preparing ? _text.Pick("退出中 · 正在取消准备", "Exiting · cancelling setup") : LocalizeSession(_session.StateText)) :
                !_session.CanStartSession && !_session.IsBusy ? LocalizeSession(_session.StateText) :
                !_displayOffSupported ? _text.Pick("关屏不可用", "Display off unavailable") :
                _session.IsBusy ? LocalizeSession(_session.StateText) :
                _setup.Preparing ? _text.Pick("正在摘除虚拟屏…", "Removing the virtual display…") :
                _settingsFailure != null ? _text.Pick("设置无法读取 · 关屏已停用", "Settings unavailable · display off disabled") :
                !_migrationDone ? _text.Pick("正在迁移设置 · 等待选择", "Migrating settings / awaiting choice") :
                _setup.SceneSettling ? _text.Pick("正在核验显示…", "Checking displays…") :
                _setup.ScenePaused ? _text.Pick("显示场景变化 · 关屏暂停", "Display scene changed · screen-off paused") :
                _setup.MultiScreenTrialScene && !_setup.MultiScreenReady ? _text.Pick("多屏预检未通过 · 查看设置详情", "Multi-display preflight failed · open Settings for details") :
                !_setup.HasVerifiedProfile ? _text.Pick("关屏未启用", "Display off disabled") :
                idleStatus;
            UpdateSettingsSnapshot(status);
            bool stable = status == idleStatus && _setup.IsReady && _session.CanStartSession;
            bool ready = stable && !_autoTimingState.Blocked && !_paused;
            TrayStatus pip = GetTrayStatus(stable, _paused, _autoTimingState.PauseReason);
            string trayStatus = ready && !_autoTimingState.PlaybackLimitReached ?
                _text.Pick("自动关屏 · ", "Auto off · ") + _text.Minutes(_timeoutMinutes) : status;
            bool canTurnOff = _displayOffSupported && _migrationDone && _setup.IsReady && _session.CanStartSession && !_exiting;
            bool canPause = _displayOffSupported && !_setup.Preparing && !_exiting;
            bool canExit = !_exiting || _session.ExitRetryAvailable;
            _view.Update(trayStatus, _paused, canTurnOff, canPause, !_exiting, !canExit);
            string theme = CurrentTrayTheme();
            bool darkTray = TrayUsesDarkTheme(theme);
            _trayReady = ready;
            _trayStatus = pip;
            _trayDark = darkTray;
            UpdateTrayDetails(_lastAudio);
            Icon icon = _trayIcons.Get(pip, darkTray, ThemeMode.GetMaterial(theme) == ThemeMode.MaterialSolid);
            if (!Object.ReferenceEquals(_trayIcon.Icon, icon)) _trayIcon.Icon = icon;
            string tooltip = "ScreenOffTray" + _text.Pick("：", ": ") + trayStatus;
            if (tooltip.Length > 63) tooltip = tooltip.Substring(0, Char.IsHighSurrogate(tooltip[62]) ? 62 : 63);
            if (_trayIcon.Text != tooltip) _trayIcon.Text = tooltip;
            PublishUiState();CheckStartupConfirmation();
        }

        private void UpdateTrayDetails(AudioSnapshot audio)
        {
            string description = _trayReady ? String.Format(_text.Pick("超过 {0} 分钟没动键鼠会自动关屏", "Turns off after {0} minutes without input"), _timeoutMinutes) : "";
            var scene = _setup.SettledScene;
            bool canEdit = CanEditFromTray;
            _trayAllowPath = null;
            string allowName = null;
            if (_playbackOptions.WhitelistKnown && audio != null && audio.Known && audio.Sources != null) {
                foreach (AudioSource source in audio.Sources) {
                    if (source == null || source.Evidence == AudioPlaybackEvidence.Silent) continue;
                    string path = ExeIdentity.Normalize(source.ExePath);
                    if (path == null || _playbackOptions.WhitelistPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
                    _trayAllowPath = path;
                    allowName = TrayAudioName(source);
                    break;
                }
            }
            string shortcut = _session.HotkeyRegistered ? _session.Hotkey.DisplayText : "";
            int screens = scene == null ? 0 : scene.PhysicalCount;
            _view.SetDetails(description, shortcut, screens, _timeoutMinutes, _trayStatus, canEdit, allowName,
                _trayAllowPath, _trayDark, DescribeTrayPlayback(audio, _text));
        }

        internal static string DescribeTrayPlayback(AudioSnapshot audio, UiText text)
        {
            if (audio == null || !audio.Known || audio.Sources == null) return "";
            string names = String.Join(text.Pick("、", ", "), audio.Sources
                .Where(source => source != null && source.Evidence != AudioPlaybackEvidence.Silent && !String.IsNullOrWhiteSpace(source.ExePath))
                .Select(source => TrayAudioName(source) + (source.Evidence == AudioPlaybackEvidence.Signal
                    ? "" : text.Pick("（待确认）", " (unconfirmed)"))));
            return names.Length == 0 ? "" : text.Pick("播放活动 · ", "Playback activity · ") + names;
        }

        private static string TrayAudioName(AudioSource source)
        {
            return String.IsNullOrWhiteSpace(source.DisplayName) ? Path.GetFileNameWithoutExtension(source.ExePath) : source.DisplayName;
        }

        internal static TrayStatus GetTrayStatus(bool stable, bool paused, AutoOffPauseReason reason)
        {
            if (!stable) return TrayStatus.Warning;
            if (paused || reason == AutoOffPauseReason.UserPause || reason == AutoOffPauseReason.DisplayRequired)
                return TrayStatus.Paused;
            if (reason == AutoOffPauseReason.Playback) return TrayStatus.Playing;
            return reason == AutoOffPauseReason.None ? TrayStatus.Ready : TrayStatus.Warning;
        }

        private static string CurrentTrayTheme()
        {
            try { return ThemeMode.Normalize(Settings.Default.InterfaceTheme); }
            catch (Exception) { return ThemeMode.ColorSystem; }
        }

        private static bool TrayUsesDarkTheme(string theme)
        {
            try {
                string color = ThemeMode.GetColor(theme);
                if (color != ThemeMode.ColorSystem) return color == ThemeMode.ColorDark;
                return Object.Equals(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 1), 0);
            } catch (Exception) { return false; }
        }

        private void UpdateSettingsSnapshot(string status)
        {
            ++_snapshotVersion;
            if (!SettingsOpen) {
                _runtimeSnapshot = null;
                return;
            }
            _runtimeSnapshot = new RuntimeSnapshot(_snapshotVersion, status, _setup.IsReady,
                _setup.Checking || _setup.SceneSettling, _setup.Preparing, _lastAudio, _playbackOptions,
                _autoTimingState, _session.PhysicalIdleMilliseconds,
                String.Join("\r\n", new[] { _playbackWhitelistWarning, _playbackLimitWarning, ((AudioMonitor)_audioMonitor).AuxiliaryWarning }).Trim());
        }
        private bool IsStartupEnabled()
        {
            try {
                using (var key = Registry.CurrentUser.OpenSubKey(SettingsMigration.RunKey, false)) {
                    string command = key == null ? null : key.GetValue(SettingsMigration.RunName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                    string path; return SettingsMigration.TryExecutable(command, out path) && String.Equals(path, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);
                }
            } catch { return false; }
        }
        private void ExitApplication()
        {
            if(_updateApplying && !_updateHandedOff)return;
            if (_exiting) { _session.RetryExit(); return; }
            OledPrototype.Program.Log("tray_exit_requested; setup_preparing=" + _setup.Preparing + "; session_busy=" + _session.IsBusy);
            _exiting = true; _manualOff.Cancel(); _displayRetry.Cancel(); _timer.Stop(); CancelUpdateCheck();StopUpdateTransfer();
            if (_updateNotice != null) _updateNotice.Close();
            QueueExitPromptHistory();
            // Cancellation/restoration must start before any settings IO wait.
            _session.RequestEnd(true);
            if (_setup.Preparing) {
                _setup.CancelPreparation();
                if (_setup.Preparing) { UpdateMenuState(); return; }
            }
            ContinueExit();
        }
        private async void ContinueExit()
        {
            if (_settingsDrained) {TryFinishExit();return;}
            if (_savingSettings || _drainingSettings || _setup.Preparing) return;
            _drainingSettings=true;
            UpdateMenuState();
            try {await SerializedSettingsWriter.Default.SealAsync();}
            catch(Exception ex) {OledPrototype.Program.Log("exit_settings_drain_failed: "+ex);_drainingSettings=false;return;}
            _drainingSettings=false;_settingsDrained=true;
            try { _setup.Dispose(); } catch (Exception ex) { OledPrototype.Program.Log("exit_setup_dispose_failed: " + ex); }
            try { ReleaseIdlePowerRequest(); } catch (Exception ex) { OledPrototype.Program.Log("exit_idle_request_release_failed: " + ex); }
            TryFinishExit();
        }
        private void TryFinishExit()
        {if(_exiting && _sessionExitReady && _session.IsSafeToExit && _settingsDrained && !_savingSettings && !_setup.Preparing)FinishExit();}
        private async void FinishExit()
        {
            if (_session.IsBusy || _finishingExit) return;
            _finishingExit = true;
            try {
                _exitCleanup.Run(new[] {
                new ExitCleanupStep("display_event", delegate { SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged; }),
                new ExitCleanupStep("display_session_event", delegate { SystemEvents.SessionSwitch -= DisplaySessionChanged; }),
                new ExitCleanupStep("display_scale_event", delegate { if (_displayScaleChanges != null) _displayScaleChanges.Dispose(); }),
                new ExitCleanupStep("off_scene_event", delegate { _session.OffSceneRejected -= ScreenOffSceneRejected; }),
                new ExitCleanupStep("setup_recovery_event", delegate { _setup.RecoveryStopConfirmationAvailable -= _session.TrackRecoveryStop; }),
                new ExitCleanupStep("updates", delegate { _updates.Dispose(); }),
                new ExitCleanupStep("audio_monitor", delegate { _audioMonitor.Dispose(); }),
                new ExitCleanupStep("timer", delegate { _timer.Dispose(); }),
                new ExitCleanupStep("display_output_notice", delegate { if (_outputNotice != null) _outputNotice.Close(); }),
                new ExitCleanupStep("setup", delegate { _setup.Dispose(); }),
                new ExitCleanupStep("settings_process", delegate {
                    var host=_settingsHost;_settingsHost=null;_session.SettingsKey-=ObserveSettingsKey;
                    if(host!=null){host.Close();host.Dispose();}
                }),
                new ExitCleanupStep("session", delegate { _session.Dispose(); }),
                new ExitCleanupStep("tray_hide", delegate { _trayIcon.Visible = false; }),
                new ExitCleanupStep("tray_menu", delegate { _view.Dispose(); }),
                new ExitCleanupStep("tray_icon", delegate { _trayIcon.Dispose(); _trayIcons.Dispose(); })
                }, delegate { OledPrototype.Program.Log("exit_cleanup_completed"); }, OledPrototype.Program.Log);
                Task maintenance = Task.WhenAll(_session.PendingMaintenance, _setup.PendingMaintenance);
                Task finished = await Task.WhenAny(maintenance, Task.Delay(500));
                if (finished == maintenance) await maintenance;
                else {
                    OledPrototype.Program.Log("exit_snapshot_maintenance_pending; recovery_material_preserved");
                    ObserveMaintenanceFault(maintenance);
                }
                // Await a bounded flush while the message loop stays responsive.
                await OledPrototype.Program.FlushLogAsync(250);
            } catch (Exception ex) { OledPrototype.Program.Log("exit_finalization_failed: " + ex); }
            finally {
                try { ExitThread(); }
                catch (Exception ex) {
                    OledPrototype.Program.Log("exit_message_loop_failed: " + ex);
                    try { Application.ExitThread(); } catch (Exception fallback) { OledPrototype.Program.Log("exit_message_loop_fallback_failed: " + fallback); }
                }
            }
        }

        private static void ObserveMaintenanceFault(Task maintenance)
        {
            // The bounded exit wait has expired; observe faults without extending it.
            maintenance.ContinueWith(delegate(Task failed) { OledPrototype.Program.Log("exit_maintenance_failed: " + failed.Exception); },
                System.Threading.CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        private void SetAutomaticUpdateChecks(bool enabled)
        {
            if (enabled == _autoUpdatesEnabled) return;
            _autoUpdatesEnabled = enabled;
            if (enabled) {
                _nextAutomaticUpdateCheck = 0;
                PollAutomaticUpdates();
            } else {
                _pendingUpdateNotice = false;
                if (_automaticUpdateCheck && _updateChecking) CancelUpdateCheck();
                if (_downloadingWhileIdle) CancelDownload();
                if (_updateNotice != null) _updateNotice.Close();
            }
        }

        private void PollAutomaticUpdates()
        {
            if (!_migrationDone || !_autoUpdatesEnabled || !_updates.IsConfigured || _autoClock.ElapsedMilliseconds < _nextAutomaticUpdateCheck) return;
            CheckForUpdates(true);
        }

        private bool HasQueuedIdleUpdate()
        {
            return _autoUpdatesEnabled && _idleUpdateDownloads && _updateResult != null &&
                _updateResult.Status == UpdateCheckStatus.Available && _updateResult.CanDownload &&
                _updatePackage == null && !Object.ReferenceEquals(_idleDownloadAttempt, _updateResult);
        }

        private bool CanUseIdleUpdateWindow(uint idle)
        {
            return idle >= IdleUpdateDelayMilliseconds && !_exiting && !_updateChecking && !_updateApplying &&
                !_displaySessionLocked && (_downloadingWhileIdle || _session.CanStartSession) &&
                !_setup.Preparing && !_manualOff.Pending && !_savingSettings && !_savingWhitelist &&
                _autoTimingState.PauseReason != AutoOffPauseReason.Playback &&
                _autoTimingState.PauseReason != AutoOffPauseReason.DisplayRequired;
        }

        private bool HasIdleUpdateWindow()
        {
            uint idle, lastInput;
            return NativeMethods.TryGetLastInput(out idle, out lastInput) && CanUseIdleUpdateWindow(idle);
        }

        private void TryIdleUpdateDownload()
        {
            if (!_downloadingWhileIdle && (!HasQueuedIdleUpdate() || _downloadCancellation != null)) return;
            bool canDownload = HasIdleUpdateWindow();
            if (_downloadingWhileIdle) {
                if (!canDownload && !_downloadCancellation.IsCancellationRequested) {
                    _idleDownloadInterrupted = true;
                    CancelDownload();
                }
                return;
            }
            if (!canDownload) return;
            _idleDownloadAttempt = _updateResult;
            _pendingUpdateNotice = true;
            DownloadUpdate(HasIdleUpdateWindow);
        }

        private async void CheckForUpdates(bool automatic)
        {
            if (_exiting || _updateChecking || _downloadCancellation!=null || _updatePackage!=null || _updateApplying || (automatic && !_autoUpdatesEnabled)) return;
            if (automatic) _nextAutomaticUpdateCheck = _autoClock.ElapsedMilliseconds + AutomaticUpdateInterval;
            var cancellation = new System.Threading.CancellationTokenSource();
            _updateCancellation = cancellation; _updateChecking = true; _automaticUpdateCheck = automatic;
            _updateResult = null; _updatePhase="";_downloadError=null;_pendingUpdateNotice = false; RefreshUpdatePanel();
            try {
                var result = await _updates.CheckAsync(cancellation.Token);
                if (_exiting || cancellation.IsCancellationRequested || _updateCancellation != cancellation) return;
                _updateResult = automatic && result.Status != UpdateCheckStatus.Available ? null : result;
                _updateChecking = false; RefreshUpdatePanel();
                _pendingUpdateNotice = automatic && result.Status == UpdateCheckStatus.Available && result.LatestVersion != _lastUpdateNotice;
                if (automatic) TryIdleUpdateDownload();
                NotifyAvailableUpdate();
            } catch (OperationCanceledException) {
                // Cancellation never delays display recovery or exit.
            } catch (Exception) {
                if (!_exiting && _updateCancellation == cancellation) {
                    _updateChecking = false;
                    if (!automatic) _updateResult = new UpdateCheckResult(UpdateCheckStatus.Failed, null, null, "Could not check updates");
                    RefreshUpdatePanel();
                }
            } finally {
                if (_updateCancellation == cancellation) { _updateCancellation = null; _updateChecking = false; }
                cancellation.Dispose();
            }
        }
        private void CancelUpdateCheck()
        {
            var cancellation = _updateCancellation;
            _updateCancellation = null; _updateChecking = false; _updateResult = null;
            if (cancellation != null) cancellation.Cancel();
        }
        private void NotifyAvailableUpdate()
        {
            if (!_pendingUpdateNotice || _exiting || !_autoUpdatesEnabled || _updateResult == null) return;
            if (_session.IsBusy || _setup.Preparing || _updateApplying || _displaySessionLocked ||
                _downloadCancellation != null) return;
            _pendingUpdateNotice = false;
            var available = _updateResult;
            bool prepared = _updatePackage != null && Object.ReferenceEquals(_idleDownloadAttempt, available);
            if (!prepared && _lastUpdateNotice == available.LatestVersion) return;
            var notice = new UpdateAvailableNotice(_text, available.LatestVersion, prepared,
                () => { if (!prepared) return OpenUpdateDestination(available.ReleasePage); ShowSettings(); return true; });
            if (_updateNotice != null) _updateNotice.Close();
            _updateNotice = notice;
            notice.FormClosed += delegate { if (Object.ReferenceEquals(_updateNotice, notice)) _updateNotice = null; };
            notice.Show();
            _lastUpdateNotice = available.LatestVersion;
        }
        private bool OpenUpdateRelease()
        {
            if (_exiting || _updateResult == null || _updateResult.Status != UpdateCheckStatus.Available) return false;
            return OpenUpdateDestination(_updateResult.InstallerDownload ?? _updateResult.ReleasePage);
        }
        private bool OpenUpdateDestination(Uri destination)
        {
            if (_exiting || destination == null) return false;
            try { Process.Start(new ProcessStartInfo(destination.AbsoluteUri) { UseShellExecute = true }); return true; }
            catch (Exception) {
                _uiFailure=_text.Pick("无法打开浏览器，请稍后重试。","Could not open your browser. Try again later.");
                RefreshSettingsPanel();
                return false;
            }
        }
    }
    internal sealed class UpdateAvailableNotice : Form
    {
        internal UpdateAvailableNotice(UiText text, Version version, bool prepared, Func<bool> showRelease)
        {
            Text = "ScreenOffTray";
            AutoScaleMode = AutoScaleMode.Font;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = MinimizeBox = ShowInTaskbar = ShowIcon = false;
            TopMost = true;

            var content = new FlowLayoutPanel {
                AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Padding = new Padding(16), MinimumSize = new Size(300, 0)
            };
            var message = new Label {
                AutoSize = true,
                Text = prepared
                    ? text.Pick("v" + version + " 已下载并校验。可在「关于」安装更新。", "Version " + version + " is verified and ready to install in About.")
                    : text.Pick("发现新版本 v" + version, "Version " + version + " is available")
            };
            var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 0) };
            var view = new Button { AutoSize = true, Text = prepared ? text.Pick("打开设置", "Open Settings") : text.Pick("查看版本", "View release") };
            var later = new Button { AutoSize = true, Text = text.Pick("稍后", "Later") };
            view.Click += delegate {
                if (showRelease()) Close();
                else message.Text = text.Pick("无法打开发布页面，请重试。", "Could not open the release page. Try again.");
            };
            later.Click += delegate { Close(); };
            CancelButton = later;
            actions.Controls.AddRange(new Control[] { view, later });
            content.Controls.AddRange(new Control[] { message, actions });
            Controls.Add(content);
        }

        protected override bool ShowWithoutActivation { get { return true; } }
    }

}
