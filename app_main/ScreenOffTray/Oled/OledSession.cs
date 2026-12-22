using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using ScreenOffTray;
using ScreenOffTray.Playback;

namespace OledPrototype
{
    // One invisible dispatch control, one gate and one hook pair for the entire tray lifetime.
    // All state changes run on the UI thread; CCD work never runs inside a hook or timer.
    internal sealed class OledSession : Control
    {
        private const int WhKeyboardLl = 13;
        private const int WhMouseLl = 14;
        private const int FastPulseMilliseconds = 100;
        private const int IdlePulseMilliseconds = 500;
        private const long RestoreProofMilliseconds = 8000;
        private readonly SessionFlow flow = new SessionFlow();
        private readonly InputGate gate = new InputGate();
        private readonly TransitionDeadline deadline = new TransitionDeadline();
        private readonly RecoveryHandoff handoff = new RecoveryHandoff();
        private readonly SerialDisplayWork displayWork = new SerialDisplayWork();
        private readonly OffOutputCheck offOutput = new OffOutputCheck();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly PhysicalActivityClock physicalActivity;
        private uint physicalInputVersion;
        private uint pressVersion;
        private long lastFocusGesture = -1000;
        private readonly HashSet<int> swallowed = new HashSet<int>();
        private readonly HashSet<int> wakePairsObservedUp = new HashSet<int>();
        private readonly ExitNotifications exitNotifications = new ExitNotifications();
        private readonly ExitWaitNotice exitWaitNotice = new ExitWaitNotice();
        private readonly RecoveryRetryIntent retryIntent = new RecoveryRetryIntent();
        private readonly RuntimeMaintenance runtimeFiles = new RuntimeMaintenance(Program.Runtime, Program.Log);
        private readonly List<Task> pendingMaintenance = new List<Task>();
        private RuntimeMaintenance.OwnedSnapshot ownedRecoverySnapshot;
        private readonly RecoveryStopBarrier stopBarrier = new RecoveryStopBarrier();
        private RecoveryReaders recoveryReaders;
        private RecoveryReaders.Lease guardianReader;
        private int pendingRecoveryCreations, outstandingRecoveryReaders;
        private string lastExitState;
        private readonly Timer heartbeat = new Timer();
        private Native.HookProc keyboardProc, mouseProc;
        private IntPtr keyboardHook, mouseHook;
        private bool inputReady, disposed, rescue;
        private readonly HotkeyRegistration hotkeys;
        private readonly HotkeyInputState hotkeyInput = new HotkeyInputState();
        private readonly bool hooksAvailable;
        private DisplayBackend backend;
        private IRecoveryExecutor guardian;
        private bool guardianArmed, localRecoveryTried, recoveryUnavailable, replenishingGuardian, deferredProofSealing;
        private int deferredProofSealAttempts;
        private long deferredProofRetryVersion = long.MinValue;
        private long deferredProofSealToken;
        private DisplayBackend deferredProofBackend;
        private long deferredProofBackendToken;
        private bool deferredProofPending;
        private string recoverySnapshot;
        private string recoveryProfile;
        private Func<DisplaySetupResult> recoveryVerifyScene;
        private VerifiedDisplayReturn? verifiedReturn;

        internal VerifiedDisplayReturn? TakeVerifiedReturn()
        {
            if (!CanStartSession) return null;
            VerifiedDisplayReturn? proof = verifiedReturn;
            verifiedReturn = null;
            return proof;
        }
        private PreparationAttempt preparation;
        private WindowLayoutSnapshot windowLayout;
        private readonly WindowRestoreQueue windowRestore = new WindowRestoreQueue();
        private long preparationId, displayVersion;
        private long endAttemptVersion = -1;
        private int endAttempts;
        private bool restoreSubmitted, pendingFaultRecovery;
        private long proofAfterApplyUntil, normalWakeProofUntil;
        private long? normalWakeStartedAt;
        private long transitionTime;
        private bool automaticRequest;
        private readonly Func<bool> displayReady;
        private readonly Func<Func<bool>, bool> commitOff;
        private readonly Func<long> sceneVersion;
        private readonly Func<long, Func<bool>, bool> useScene;
        private readonly Func<PlaybackProtectionState> automaticProtection;
        private readonly Func<uint, PlaybackProtectionState> automaticCommitProtection;
        internal event Action Changed;
        internal event Action OffSceneRejected;
        internal Func<Action> PrepareShortcutRequest;
        internal Action PulseObserved;
        internal Func<bool> FastPulseRequired;
        internal Action<InputKind,int,bool> PhysicalObserved;
        internal event Action<string> Problem;
        internal event Action ExitReady;
        internal event Action<PlaybackProtectionState> AutomaticProtectionObserved;
        // Settings-only observation. A subscriber queues the key snapshot for its
        // focused capture box; it cannot change hook blocking or session decisions.
        internal event Action<int, uint, bool> SettingsKey;
        internal bool Supported { get; private set; }
        internal string UnavailableReason { get; private set; }
        internal bool IsBusy { get { return flow.Busy; } }
        internal bool CanStartSession { get { return !disposed && !flow.Busy && stopBarrier.Pending == 0 && !stopBarrier.Unconfirmed && System.Threading.Volatile.Read(ref outstandingRecoveryReaders) == 0; } }
        internal bool IsSafeToExit { get { return !disposed && flow.ReadyToExit && stopBarrier.Pending == 0 && !HasHeldInput; } }
        internal bool ExitRetryAvailable { get { return !disposed && exitNotifications.Failed; } }
        internal Task PendingMaintenance { get { lock (pendingMaintenance) return Task.WhenAll(pendingMaintenance.ToArray()); } }
        internal HotkeyBinding Hotkey { get { return hotkeys.Hotkey; } }
        internal bool HotkeyRegistered {get {return hotkeys.Registered;}}
        internal bool HooksAvailable {get {return hooksAvailable;}}
        internal string StateText { get {
            switch (flow.Phase) {
                case SessionPhase.Preparing: return "准备关屏 / Preparing";
                case SessionPhase.SwitchingOff: return "正在关屏 / Switching off";
                case SessionPhase.Off:
                    if (offOutput.ExternalOutputActive) return "其他显示已接管 · 关屏暂停 / Another display has taken over · screen-off paused";
                    if (proofAfterApplyUntil != 0) return "正在确认原显示 / Verifying original display";
                    return CanRecheckOffOutput
                        ? "显示布局已变化 · 正在核验 / Display layout changed · checking"
                        : "屏幕已关闭 / Display off";
                case SessionPhase.Restoring: return "正在恢复显示 / Restoring";
                case SessionPhase.Draining: return flow.ExitRequested ? "退出中 · 等待松开键鼠 / Exiting · release wake input" : "等待键鼠松开 / Release wake input";
                default:
                    if (flow.ExitRequested) return exitNotifications.Failed ? "退出未完成 · 再点退出重试 / Exit incomplete · retry Exit" : "正在退出 / Exiting";
                    if (stopBarrier.Unconfirmed) return "恢复进程退出未确认 · 关屏停用 / Recovery exit unconfirmed · display off disabled";
                    if (stopBarrier.Pending != 0 || System.Threading.Volatile.Read(ref outstandingRecoveryReaders) != 0) return "正在释放恢复保护 / Finishing recovery guard";
                    return "运行中 / Running";
            }
        } }
        private bool HasHeldInput { get { return swallowed.Count != 0 || hotkeyInput.HeldShortcutKey != 0; } }
        private bool HasInputToDrain
        {
            get {
                if (flow.ExitRequested) return HasHeldInput;
                int shortcut = hotkeyInput.HeldShortcutKey;
                return (swallowed.Count != 0 && !swallowed.IsSubsetOf(wakePairsObservedUp)) ||
                    (shortcut != 0 && !wakePairsObservedUp.Contains(shortcut));
            }
        }

        internal OledSession() : this(delegate { return true; }) { }

        internal OledSession(Func<bool> readiness) : this(readiness, HotkeyBinding.Default) { }

        internal OledSession(Func<bool> readiness, HotkeyBinding binding,
            Func<PlaybackProtectionState> automaticProtection = null, Func<Func<bool>, bool> commitOff = null,
            Func<long> sceneVersion = null, Func<long, Func<bool>, bool> useScene = null,
            Func<uint, PlaybackProtectionState> automaticCommitProtection = null)
        {
            if (readiness == null) throw new ArgumentNullException("readiness");
            if (binding == null) throw new ArgumentNullException("binding");
            displayReady = readiness;
            this.commitOff = commitOff ?? (commit => commit());
            this.sceneVersion = sceneVersion ?? (() => 0);
            this.useScene = useScene ?? ((version, operation) => operation());
            this.automaticProtection = automaticProtection;
            this.automaticCommitProtection = automaticCommitProtection;
            physicalActivity = new PhysicalActivityClock(delegate { return clock.ElapsedMilliseconds; });
            Visible = false;
            IntPtr window = Handle;
            hotkeys = new HotkeyRegistration(new WindowHotkeyRegistrar(window), binding);
            string hotkeyError;
            hotkeys.Initialize(out hotkeyError);
            keyboardProc = Keyboard; mouseProc = Mouse;
            IntPtr module = Native.GetModuleHandle(null);
            keyboardHook = Native.SetWindowsHookEx(WhKeyboardLl, keyboardProc, module, 0);
            mouseHook = Native.SetWindowsHookEx(WhMouseLl, mouseProc, module, 0);
            hooksAvailable = keyboardHook != IntPtr.Zero && mouseHook != IntPtr.Zero;
            Supported = hotkeys.Registered && hooksAvailable;
            UnavailableReason = hooksAvailable ? hotkeyError :
                "键鼠监听安装失败，关屏已停用 / Input hooks could not be installed; display off is disabled.";
            // A registration conflict is recoverable from settings, while an
            // incomplete hook pair must remain disabled for this lifetime.
            if (!hooksAvailable) ReleaseHooks();
            heartbeat.Interval = FastPulseMilliseconds;
            heartbeat.Tick += delegate {
                Tick();
                if (PulseObserved != null) PulseObserved();
                RefreshPulseInterval();
            };
            heartbeat.Start();
        }

        // UI thread. The tray calls this when pulse-driven work becomes pending.
        internal void RefreshPulseInterval()
        {
            if (disposed) return;
            bool stable = inputReady && CanStartSession && !flow.ExitRequested &&
                guardian == null && !rescue && !recoveryUnavailable && !handoff.Pending &&
                System.Threading.Volatile.Read(ref pendingRecoveryCreations) == 0;
            int interval = stable && FastPulseRequired != null && !FastPulseRequired()
                ? IdlePulseMilliseconds : FastPulseMilliseconds;
            if (heartbeat.Interval != interval) heartbeat.Interval = interval;
        }

        internal bool TryChangeHotkey(HotkeyBinding binding, Action persist, out string error)
        {
            if (disposed || !hooksAvailable) {
                error = "键鼠监听不可用或会话已关闭 / Input hooks are unavailable or session is closed.";
                return false;
            }
            if (!hotkeys.TryChange(binding, persist, flow.Busy, HasHeldInput, out error)) return false;
            Supported = hotkeys.Registered && hooksAvailable;
            UnavailableReason = null;
            if (hotkeys.CleanupPending)
                Report("新快捷键已保存并生效，但旧注册清理失败，旧组合可能仍被本程序占用 / The new hotkey is saved and active, but cleanup of an old registration failed; its combination may still be reserved by this app.");
            return true;
        }

        internal bool TryReserveHotkey(HotkeyBinding binding,out HotkeyRegistration.Reservation ticket,out string error)
        {
            ticket=null;
            if(disposed || !hooksAvailable) {error="键鼠监听不可用 / Input hooks unavailable";return false;}
            return hotkeys.TryReserve(binding,flow.Busy,HasHeldInput,out ticket,out error);
        }
        internal void RefreshHotkeyAvailability() {Supported=hotkeys.Registered && hooksAvailable; if(Supported) UnavailableReason=null;}

        private sealed class WindowHotkeyRegistrar : IHotkeyRegistrar
        {
            private readonly IntPtr window;
            internal WindowHotkeyRegistrar(IntPtr window) { this.window = window; }
            public bool TryRegister(int id, HotkeyBinding binding, out string error)
            {
                bool registered = Native.RegisterHotKey(window, id, binding.Modifiers | 0x4000U, (uint)binding.Key);
                error = registered ? null : "Win32=" + Marshal.GetLastWin32Error();
                return registered;
            }
            public bool Unregister(int id) { return Native.UnregisterHotKey(window, id); }
        }

        internal uint EffectiveIdle(uint systemIdle) { return flow.EffectiveIdle(systemIdle, clock.ElapsedMilliseconds); }
        internal void RestartIdleCountdown() { flow.RestartIdle(clock.ElapsedMilliseconds); }
        internal uint PhysicalIdleMilliseconds { get { return physicalActivity.IdleMilliseconds; } }
        internal uint PhysicalInputVersion { get { return physicalInputVersion; } }
        internal uint PressVersion { get { return pressVersion; } }
        internal bool FocusGestureSettled { get { return clock.ElapsedMilliseconds - lastFocusGesture >= 250; } }
        internal bool VerifiedOff { get { return flow.Phase == SessionPhase.Off && offOutput.Armed; } }
        internal bool CanRecheckOffOutput { get { return VerifiedOff && !rescue && offOutput.WasExternal && !offOutput.CanWake(sceneVersion()); } }
        internal bool MultiScreenRecovery { get { return DisplayReadinessPolicy.IsMultiProfile(recoveryProfile); } }
        internal bool ShouldRetryUnexpectedOff { get { return !offOutput.WasExternal && !flow.EndRequested &&
            !restoreSubmitted && normalWakeProofUntil == 0 && !pendingFaultRecovery; } }

        internal void RequestOffOutputCheck()
        {
            if (flow.Phase == SessionPhase.SwitchingOff || VerifiedOff) offOutput.CheckSoon(clock.ElapsedMilliseconds);
        }

        internal bool TryRecheckOffOutput()
        {
            if (!CanRecheckOffOutput) return false;
            long now = clock.ElapsedMilliseconds;
            offOutput.CheckSoon(now);
            offOutput.RetryUnconfirmedReadOnInput(now);
            return true;
        }

        internal OffOutputReading? PollOffOutput(long topologyVersion)
        {
            if (flow.Phase == SessionPhase.SwitchingOff && !rescue && !recoveryUnavailable) return null;
            if (!VerifiedOff || rescue) return null;
            bool external = offOutput.WasExternal;
            bool externalOutput = offOutput.ExternalOutputActive;
            long now = clock.ElapsedMilliseconds;
            OffOutputReading? reading = offOutput.Poll(now, topologyVersion, Math.Max(proofAfterApplyUntil, normalWakeProofUntil));
            if (reading == OffOutputReading.ManagedOffUnsealed) deferredProofPending = true;
            else if (reading == OffOutputReading.ManagedOff) deferredProofPending = false;
            if ((reading == OffOutputReading.ManagedOff || reading == OffOutputReading.ManagedOffUnsealed) &&
                topologyVersion == sceneVersion())
                RequestDeferredOffProofSeal(topologyVersion);
            if (reading == OffOutputReading.ManagedOff && topologyVersion == sceneVersion()) {
                if (proofAfterApplyUntil != 0) {
                    if (now < proofAfterApplyUntil || !offOutput.StableManaged(topologyVersion, now))
                        offOutput.RecheckAt(now + 2000);
                    else {
                        proofAfterApplyUntil = 0;
                        // The APPLY was accepted, but the expected managed-off
                        // scene is still active. Allow the already pending exit
                        // or fault recovery to request another bounded restore.
                        restoreSubmitted = false;
                        Report("恢复后原屏仍未核实。可重新按键尝试唤醒。 / Original display unverified after restoration. Press a key to retry.", false);
                        Notify();
                    }
                }
                if (proofAfterApplyUntil == 0) gate.ResumeOffProtection(now);
                if (!restoreSubmitted && (flow.EndRequested || pendingFaultRecovery))
                    Wake(pendingFaultRecovery ? "off_failure" : "pending_end", topologyVersion, true);
            }
            if (external != offOutput.WasExternal || externalOutput != offOutput.ExternalOutputActive ||
                (external && reading == OffOutputReading.ManagedOff)) Notify();
            return reading;
        }

        private void RequestDeferredOffProofSeal(long topologyVersion)
        {
            DisplayBackend observingBackend = backend;
            if (deferredProofRetryVersion != topologyVersion) {
                deferredProofRetryVersion = topologyVersion;
                deferredProofSealAttempts = 0;
            }
            if (deferredProofSealing || deferredProofSealAttempts >= 4 || observingBackend == null ||
                !observingBackend.NeedsDeferredOffProofSeal(topologyVersion)) return;
            deferredProofSealing = true;
            deferredProofSealAttempts++;
            long sealToken = System.Threading.Interlocked.Increment(ref deferredProofSealToken);
            deferredProofBackend = observingBackend;
            deferredProofBackendToken = observingBackend.BeginDeferredOffProofSeal();
            long backendToken = deferredProofBackendToken;
            Func<bool> stillCurrent = delegate { return System.Threading.Interlocked.Read(ref deferredProofSealToken) == sealToken; };
            Task.Run(delegate {
                bool sealedProof = false;
                try {
                    sealedProof = observingBackend.TrySealDeferredOffProof(topologyVersion, sceneVersion, backendToken);
                } catch (Exception ex) {
                    Program.Log("off_proof_deferred_seal_failed: " + ex.GetType().Name);
                }
                Post(delegate {
                    if (!stillCurrent()) return;
                    System.Threading.Interlocked.Increment(ref deferredProofSealToken);
                    deferredProofSealing = false;
                    deferredProofBackend = null; deferredProofBackendToken = 0;
                    if (!Object.ReferenceEquals(backend, observingBackend)) return;
                    if (sealedProof) { deferredProofSealAttempts = 0; deferredProofPending = false; }
                    if (sealedProof || deferredProofSealAttempts < 4)
                        offOutput.CheckSoon(clock.ElapsedMilliseconds + (sealedProof ? 0 : 2000));
                });
            });
            Task.Delay(5000).ContinueWith(delegate {
                Post(delegate {
                    if (!stillCurrent()) return;
                    System.Threading.Interlocked.Increment(ref deferredProofSealToken);
                    observingBackend.CancelDeferredOffProofSeal(backendToken);
                    deferredProofSealing = false;
                    deferredProofBackend = null; deferredProofBackendToken = 0;
                    if (deferredProofSealAttempts < 4) offOutput.CheckSoon(clock.ElapsedMilliseconds + 2000);
                });
            }, TaskScheduler.Default);
        }

        private void RetryDeferredOffProofOnUserAction()
        {
            bool enableFailover = deferredProofPending && deferredProofSealAttempts >= 4 && backend != null;
            System.Threading.Interlocked.Increment(ref deferredProofSealToken);
            if (deferredProofBackend != null)
                deferredProofBackend.CancelDeferredOffProofSeal(deferredProofBackendToken);
            deferredProofBackend = null; deferredProofBackendToken = 0;
            deferredProofSealing = false;
            deferredProofSealAttempts = 0;
            deferredProofRetryVersion = sceneVersion();
            if (enableFailover) {
                DisplayBackend failoverBackend = backend;
                Task.Run(delegate { failoverBackend.EnableDeferredOffProofFailover(); });
            }
            offOutput.CheckSoon(clock.ElapsedMilliseconds);
        }

        internal bool TryBegin(bool automatic, Func<DisplaySetupResult> verifyScene, string trustedProfile, bool multiScreen = false)
        {
            if (hotkeys.Changing || !CanStartSession) return false;
            // The physical hotkey enters here directly. It must obey the same
            // first-run display check as menu and automatic requests.
            if (!displayReady() || String.IsNullOrEmpty(trustedProfile)) return false;
            bool displayRequired = false;
            if (automatic) {
                PlaybackProtectionState protection = PlaybackProtection.Read(automaticProtection);
                displayRequired = protection.Blocked;
                if (displayRequired) NotifyAutomaticProtection(protection);
            }
            if (!flow.TryBegin(Supported && inputReady && !rescue, displayRequired, automatic)) return false;
            RefreshPulseInterval();
            verifiedReturn = null;
            normalWakeStartedAt = null;
            System.Threading.Interlocked.Exchange(ref windowLayout, null);
            // A window restore belongs to the preceding session even while this
            // session is still preparing and has not submitted a display switch.
            ++displayVersion;
            automaticRequest = automatic;
            endAttemptVersion = -1; endAttempts = 0; proofAfterApplyUntil = normalWakeProofUntil = 0;
            restoreSubmitted = pendingFaultRecovery = false;
            deferredProofSealing = false; deferredProofSealAttempts = 0;
            deferredProofRetryVersion = long.MinValue;
            deferredProofPending = false;
            System.Threading.Interlocked.Increment(ref deferredProofSealToken);
            handoff.Reset(); localRecoveryTried = recoveryUnavailable = replenishingGuardian = false;
            recoverySnapshot = null;
            PreparationAttempt attempt = new PreparationAttempt(++preparationId, clock.ElapsedMilliseconds, automatic);
            preparation = attempt;
            Notify();
            // Selection is queried afresh per session; no stored list index or arbitrary physical target.
            Task.Run(delegate {
                IRecoveryExecutor preparedGuardian = null;
                RuntimeMaintenance.OwnedSnapshot snapshotOwner = null;
                RecoveryReaders readers = null;
                RecoveryReaders.Lease reader = null;
                bool executorAttempted = false;
                try {
                    if (!attempt.Pending) return;
                    DisplayTarget target = DisplaySetupProbe.SelectScreenOffTarget(DisplayBackend.ListTargets(), DisplaySetupProbe.IsExactMtt);
                    DisplayBackend prepared = new DisplayBackend();
                    prepared.Prepare(target.DevicePath, multiScreen);
                    if (!attempt.Pending) return;
                    if (verifyScene != null && verifyScene() == null) {
                        Post(delegate {
                            if (!ReferenceEquals(attempt, preparation)) return;
                            if (OffSceneRejected != null) OffSceneRejected();
                            CancelPreparation(attempt, null);
                        });
                        return;
                    }
                    snapshotOwner = runtimeFiles.CreateSnapshot(prepared.SaveRecovery);
                    string snapshot = snapshotOwner.Path;
                    if (!attempt.Pending) return;
                    // Guardian's ready.WaitOne(5000) belongs on this worker, never the LL-hook/UI thread.
                    readers = new RecoveryReaders(); reader = RegisterReader(readers);
                    executorAttempted = true;
                    System.Threading.Interlocked.Increment(ref pendingRecoveryCreations);
                    try { preparedGuardian = CreateExecutor(snapshot, trustedProfile); }
                    finally { System.Threading.Interlocked.Decrement(ref pendingRecoveryCreations); }
                    if (!attempt.Pending) return;
                    IRecoveryExecutor readyGuardian = preparedGuardian;
                    RuntimeMaintenance.OwnedSnapshot readySnapshot = snapshotOwner;
                    RecoveryReaders readyReaders = readers; RecoveryReaders.Lease readyReader = reader;
                    if (Post(delegate { Prepared(attempt, prepared, readyGuardian, snapshot, readySnapshot, readyReaders, readyReader, verifyScene, trustedProfile); })) {
                        preparedGuardian = null; snapshotOwner = null;
                    }
                } catch (Exception ex) {
                    if (executorAttempted && preparedGuardian == null && reader != null) ConfirmFailedCreation(reader, ex);
                    string message = ex.Message;
                    Post(delegate { PreparationFailed(attempt, message); });
                } finally {
                    // A failed/disposed dispatcher never takes ownership; stop the unarmed child here.
                    if (preparedGuardian != null) StopAndArchive(preparedGuardian, snapshotOwner, readers, reader, true);
                    else if (snapshotOwner != null) ArchiveSnapshot(snapshotOwner, readers, !executorAttempted || reader != null);
                }
            });
            return true;
        }

        private static IRecoveryExecutor CreateExecutor(string snapshot, string profile)
        {
            if (String.IsNullOrEmpty(profile))
                throw new InvalidOperationException("Missing trusted recovery scene.");
            // Pure snapshot parsing before a new child can be armed; Recover itself still verifies the real topology.
            using (FileStream stream = new FileStream(snapshot, FileMode.Open, FileAccess.Read, FileShare.Read))
                DisplayBackend.ReadSnapshot(stream);
            return new GuardianExecutor(new Guardian(snapshot, 0, profile));
        }

        private void Prepared(PreparationAttempt attempt, DisplayBackend prepared, IRecoveryExecutor preparedGuardian, string snapshot, RuntimeMaintenance.OwnedSnapshot snapshotOwner, RecoveryReaders readers, RecoveryReaders.Lease reader, Func<DisplaySetupResult> verifyScene, string profile)
        {
            if (disposed || !attempt.IsCurrent(preparation) || attempt.Expired(clock.ElapsedMilliseconds) || flow.EndRequested || !displayReady()) {
                StopAndArchive(preparedGuardian, snapshotOwner, readers, reader, true);
                if (!disposed && ReferenceEquals(attempt, preparation)) CancelPreparation(attempt, null);
                return;
            }
            try {
                backend = prepared;
                // Normal mode is unlimited. The copied watchdog still has its independent 8s heartbeat guard.
                guardian = preparedGuardian;
                guardianArmed = false;
                recoverySnapshot = snapshot;
                recoveryProfile = profile;
                recoveryVerifyScene = verifyScene;
                ownedRecoverySnapshot = snapshotOwner;
                recoveryReaders = readers; guardianReader = reader;
                // Recheck cached audio/physical idle before installing our own hold.
                // Manual menu/hotkey requests retain the old explicit user override.
                if (automaticRequest) {
                    PlaybackProtectionState protection = PlaybackProtection.Read(automaticProtection);
                    if (protection.Blocked) {
                        NotifyAutomaticProtection(protection);
                        throw new InvalidOperationException(AutoOffStatusText.Format(protection.PauseReason, 0, false) +
                            "，已取消自动关屏。 / " + AutoOffStatusText.Format(protection.PauseReason, 0, true) + "; automatic display off cancelled.");
                    }
                }
                if (!flow.BeginSwitch()) throw new InvalidOperationException("关屏准备已取消。");
                offOutput.Disarm();
                transitionTime = clock.ElapsedMilliseconds;
                gate.StartOff(transitionTime, null);
                if (Native.SetThreadExecutionState(0x80000003) == 0)
                    throw new InvalidOperationException("无法保持后台运行，未执行关屏。");
                guardian.Arm();
                guardianArmed = true;
                if (!guardian.IsAlive) throw new InvalidOperationException("恢复进程已退出，未执行关屏。");
                deadline.Start(clock.ElapsedMilliseconds);
                long operation = ++displayVersion;
                Notify();
                uint idleAtPreparation = PhysicalIdleMilliseconds;
                displayWork.Enqueue(delegate {
                    bool committed = false;
                    PlaybackProtectionState finalProtection = default(PlaybackProtectionState);
                    try {
                        // Keep cancellation open through native validation. Only the
                        // final APPLY gate transfers ownership to normal recovery.
                        if (!prepared.TurnOff(apply => {
                            if (!attempt.Pending) return false;
                            WindowLayoutSnapshot layout = null;
                            try { layout = WindowLayoutSnapshot.Capture(windowRestore.InteractionVersion); }
                            catch (Exception ex) { Program.Log("window_layout_capture_failed: " + ex.GetType().Name); }
                            return commitOff(delegate {
                                if (!TryCommitPreparedOff(attempt, idleAtPreparation, out finalProtection)) return false;
                                System.Threading.Interlocked.Exchange(ref windowLayout, layout);
                                committed = true;
                                apply();
                                return true;
                            });
                        }, RuntimeMaintenance.OffProofPath(snapshot), sceneVersion)) {
                            Post(delegate {
                                if (finalProtection.Blocked && attempt.IsCurrent(preparation))
                                    NotifyAutomaticProtection(finalProtection);
                                CancelPreparation(attempt, null);
                            });
                            return;
                        }
                        var inspect = CreateOffObservation(prepared, verifyScene);
                        Post(delegate {
                            if (ReferenceEquals(preparation, attempt)) preparation = null;
                            if (rescue || operation != displayVersion) return;
                            MarkOff(inspect);
                            Program.Log("virtual_only_configuration_verified; normal_unlimited; trigger=" + (attempt.Automatic ? "automatic" : "manual"));
                            Notify();
                            if (flow.EndRequested) Wake("pending_end", scheduledEnd: true);
                        });
                    } catch (Exception ex) {
                        string message = ex.Message;
                        var inspect = committed ? CreateOffObservation(prepared, verifyScene) : null;
                        Post(delegate {
                            if (!committed) { CancelPreparation(attempt, "未执行关屏：" + message); return; }
                            if (ReferenceEquals(preparation, attempt)) preparation = null;
                            if (rescue || operation != displayVersion) return;
                            pendingFaultRecovery = true;
                            MarkOff(inspect);
                            Report("关屏未完成，正在核对恢复条件：" + message);
                        });
                    }
                });
            } catch (Exception ex) {
                bool neverApplied = attempt.Cancel() || attempt.Cancelled;
                StopAndArchive(guardian, ownedRecoverySnapshot, recoveryReaders, guardianReader, neverApplied);
                guardian = null; ownedRecoverySnapshot = null; recoveryReaders = null; guardianReader = null;
                guardianArmed = false; recoverySnapshot = null;
                attempt.Cancel(); preparation = null;
                Native.SetThreadExecutionState(0x80000000);
                gate.Cancel(); deadline.Complete();
                flow.Complete(clock.ElapsedMilliseconds, HasInputToDrain);
                Report(ex.Message); Notify();
            }
        }

        private void PreparationFailed(PreparationAttempt attempt, string message)
        {
            if (disposed || !attempt.IsCurrent(preparation)) return;
            attempt.Cancel(); preparation = null;
            flow.Complete(clock.ElapsedMilliseconds, HasInputToDrain);
            Report("未执行关屏：" + message); Notify();
        }

        internal bool TryCommitPreparedOff(PreparationAttempt attempt, uint idleAtPreparation,
            out PlaybackProtectionState protection)
        {
            protection = default(PlaybackProtectionState);
            if (!displayReady() || !attempt.Pending) return false;
            if (attempt.Automatic) {
                // The display worker rechecks the published audio at APPLY.
                // Physical input still cancels the same attempt atomically.
                protection = PlaybackProtection.Read(automaticCommitProtection == null
                    ? null : (Func<PlaybackProtectionState>)(() => automaticCommitProtection(idleAtPreparation)));
                if (protection.Blocked) return false;
            }
            return attempt.Commit();
        }

        private bool CancelPreparation(PreparationAttempt attempt, string message)
        {
            if (disposed || !ReferenceEquals(attempt, preparation) ||
                (flow.Phase != SessionPhase.Preparing && flow.Phase != SessionPhase.SwitchingOff)) return false;
            // If the native worker won Commit, only the normal restore path can end the session.
            if (!attempt.Cancel() && !attempt.Cancelled) return false;
            preparation = null;
            if (flow.Phase == SessionPhase.SwitchingOff) {
                offOutput.Disarm();
                ++displayVersion; deadline.Complete(); gate.Cancel();
                Native.SetThreadExecutionState(0x80000000);
                StopAndArchive(guardian, ownedRecoverySnapshot, recoveryReaders, guardianReader, true);
                guardian = null; ownedRecoverySnapshot = null; recoveryReaders = null; guardianReader = null;
                guardianArmed = false; recoverySnapshot = null;
            }
            flow.Complete(clock.ElapsedMilliseconds, HasInputToDrain);
            if (message != null) Report(message);
            Notify();
            return true;
        }

        internal bool TryCancelAutomaticOff()
        {
            return automaticRequest && CancelUncommittedOff();
        }

        internal bool CancelUncommittedOff() { return preparation != null && CancelPreparation(preparation, null); }

        private void MarkOff(Func<OffOutputSample> inspect)
        {
            deadline.Complete();
            flow.MarkOff();
            gate.StartOff(clock.ElapsedMilliseconds, null);
            ArmOffObservation(inspect);
        }

        private void ArmOffObservation(Func<OffOutputSample> inspect)
        {
            offOutput.Arm(clock.ElapsedMilliseconds, inspect);
        }

        private Func<OffOutputSample> CreateOffObservation(DisplayBackend observedBackend, Func<DisplaySetupResult> verifyScene)
        {
            return delegate {
                // A timed-out query can overlap the one explicit retry. Keep
                // each query's probe result local to that query.
                DisplaySetupResult verifiedScene = null;
                var inspect = observedBackend.CreateOffObservation(verifyScene == null ? (Func<bool>)null :
                    delegate { return (verifiedScene = verifyScene()) != null; }, sceneVersion);
                string physicalIdentity;
                switch (inspect(out physicalIdentity)) {
                    case DisplayBackend.OriginalOutput.ManagedOff: return OffOutputReading.ManagedOff;
                    case DisplayBackend.OriginalOutput.ManagedOffUnsealed: return OffOutputReading.ManagedOffUnsealed;
                    case DisplayBackend.OriginalOutput.Restored: return new OffOutputSample(verifiedScene);
                    case DisplayBackend.OriginalOutput.PhysicalFallback:
                        return new OffOutputSample(OffOutputReading.PhysicalFallback, physicalIdentity);
                    case DisplayBackend.OriginalOutput.ActiveWithDifferentLayout:
                        return new OffOutputSample(OffOutputReading.PhysicalActiveUntrusted, physicalIdentity);
                    default: return OffOutputReading.External;
                }
            };
        }

        internal void RequestEnd(bool exit)
        {
            if (exit && !flow.ExitRequested) Program.Log("exit_requested; phase=" + flow.Phase + "; held_count=" + HeldInputCount);
            RetryDeferredOffProofOnUserAction();
            flow.RequestEnd(exit);
            if (exit) RefreshPulseInterval();
            if (preparation != null && CancelPreparation(preparation, null)) return;
            if (exit && !flow.Busy && HasHeldInput) flow.Complete(clock.ElapsedMilliseconds, true);
            if (proofAfterApplyUntil == 0) { endAttemptVersion = -1; endAttempts = 0; }
            Wake(exit ? "explicit_exit" : "explicit_pause", null, exit);
            if (recoveryUnavailable) Rescue("请求重试恢复 / Retry recovery requested", true);
            Notify();
        }

        private void Wake(string reason, long? inputVersion = null, bool scheduledEnd = false,
            string inputSource = null, long? inputStartedAt = null)
        {
            long version = inputVersion ?? sceneVersion();
            if (version != sceneVersion()) { gate.DeferWake(); return; }
            if (flow.Phase != SessionPhase.Off) return;
            if (rescue || proofAfterApplyUntil != 0) { gate.DeferWake(); return; }
            if (!offOutput.CanWake(version)) { offOutput.CheckSoon(clock.ElapsedMilliseconds); gate.DeferWake(); return; }
            if (scheduledEnd && !CanAttemptScheduledEnd(endAttempts)) {
                gate.DeferWake(); return;
            }
            if (!flow.BeginRestore()) return;
            // The driver may already be restoring the physical output before
            // our own APPLY. Leave time for that exact layout to return too.
            if (reason == "input") {
                normalWakeProofUntil = clock.ElapsedMilliseconds + RestoreProofMilliseconds;
                normalWakeStartedAt = inputStartedAt;
            }
            Program.Log(FormatWakeRequest(reason, inputSource, version));
            StartRestore(version, scheduledEnd, inputStartedAt.HasValue);
        }

        internal static string FormatWakeRequest(string reason, string inputSource, long sceneVersion)
        {
            return "display_restore_requested; reason=" + reason +
                (String.IsNullOrEmpty(inputSource) ? "" : "; input_source=" + inputSource) +
                "; scene_version=" + sceneVersion;
        }

        internal static bool CanAttemptScheduledEnd(int attempts)
        {
            return attempts < 2;
        }

        internal static void RecordScheduledEndApply(ref long incidentVersion, ref int attempts, long sceneVersion)
        {
            // Topology notifications caused by our own restore APPLY must not
            // replenish the bounded retry budget for one pending exit. Count only
            // attempts that actually passed the restore admission and applied.
            if (incidentVersion < 0) incidentVersion = sceneVersion;
            attempts++;
        }

        internal static bool ShouldCountRestoreApply(bool scheduledEnd, bool exitRequested)
        {
            return scheduledEnd || exitRequested;
        }

        private void StartRestore(long scene, bool scheduledEnd, bool measureWake = false)
        {
            DisplayBackend restoringBackend = backend;
            Func<DisplaySetupResult> verifyScene = recoveryVerifyScene;
            bool needObserver = !offOutput.Armed;
            long operation = ++displayVersion;
            deadline.Start(clock.ElapsedMilliseconds); Notify();
            displayWork.Enqueue(delegate {
                bool applying = false;
                Func<OffOutputSample> inspect = null;
                try {
                    if (needObserver) inspect = CreateOffObservation(restoringBackend, verifyScene);
                    bool applied;
                    long started = measureWake ? clock.ElapsedMilliseconds : 0;
                    try {
                        applied = restoringBackend.TryRestoreManaged(apply => useScene(scene, apply),
                            () => scene == sceneVersion(), () => applying = true);
                    } finally {
                        if (measureWake)
                            Program.Log("display_restore_call; elapsed_ms=" + (clock.ElapsedMilliseconds - started));
                    }
                    Post(delegate {
                        if (rescue || operation != displayVersion) return;
                        if (inspect != null) ArmOffObservation(inspect);
                        if (applied) {
                            if (ShouldCountRestoreApply(scheduledEnd, flow.EndRequested))
                                RecordScheduledEndApply(ref endAttemptVersion, ref endAttempts, scene);
                            restoreSubmitted = true;
                            proofAfterApplyUntil = clock.ElapsedMilliseconds + RestoreProofMilliseconds;
                            ReturnToObservation(0);
                        } else DeferRestore("display_scene_not_owned_or_changed");
                    });
                } catch (Exception ex) {
                    string message = ex.Message;
                    Post(delegate {
                        if (rescue || operation != displayVersion) return;
                        if (inspect != null) ArmOffObservation(inspect);
                        if (applying) Rescue("恢复检查未通过：" + message, false);
                        else DeferRestore("display_scene_unverified: " + message);
                    });
                }
            });
        }

        private void DeferRestore(string reason)
        {
            ReturnToObservation(flow.EndRequested || pendingFaultRecovery ? 2000 : 0);
            Program.Log("display_restore_deferred; " + reason);
        }

        private void ReturnToObservation(int delay)
        {
            deadline.Complete();
            flow.DeferRestore();
            gate.DeferWake();
            offOutput.CheckSoon(clock.ElapsedMilliseconds + delay);
            Notify();
        }

        internal bool CompleteObservedDisplayReturn()
        {
            if (!VerifiedOff || rescue || !flow.BeginRestore()) return false;
            Program.Log(restoreSubmitted ? "original_layout_returned_after_apply" : "original_layout_returned_without_apply");
            FinishObservedReturn(true, "original_configuration_restored_and_verified");
            return true;
        }

        internal bool CompleteObservedPhysicalFallback()
        {
            if (!VerifiedOff || rescue || !flow.BeginRestore()) return false;
            FinishObservedReturn(false, "physical_fallback_restored_and_verified");
            Report("已恢复仍可用的原实体屏，完整显示配置的恢复记录已保留。 / The available original displays were restored. The full recovery snapshot was retained.");
            return true;
        }

        internal bool CompleteObservedChangedPhysicalLayout()
        {
            if (!VerifiedOff || rescue || !flow.BeginRestore()) return false;
            FinishObservedReturn(false, "physical_layout_changed_handoff; original_snapshot_retained");
            return true;
        }

        private void FinishObservedReturn(bool fullLayout, string confirmation)
        {
            long? wakeElapsed = normalWakeStartedAt.HasValue
                ? clock.ElapsedMilliseconds - normalWakeStartedAt : null;
            normalWakeStartedAt = null;
            VerifiedDisplayReturn? restoredScene = fullLayout ? offOutput.VerifiedReturn : null;
            // Only a normal wake may reuse the observer's stable scene.
            if (fullLayout && restoreSubmitted && normalWakeProofUntil != 0 && !flow.EndRequested &&
                !localRecoveryTried && !pendingFaultRecovery && !recoveryUnavailable && !replenishingGuardian)
                verifiedReturn = restoredScene;
            var layout = System.Threading.Interlocked.Exchange(ref windowLayout, null);
            if (restoredScene.HasValue && layout != null) {
                long topology = restoredScene.Value.TopologyVersion, operation = displayVersion;
                windowRestore.Enqueue(delegate {
                    Func<bool> currentLayout = () => topology == sceneVersion() &&
                        operation == System.Threading.Volatile.Read(ref displayVersion);
                    Func<bool> currentInteraction = () => layout.InteractionVersion == windowRestore.InteractionVersion;
                    if (!currentLayout() || !currentInteraction()) return;
                    int submitted = layout.Restore(currentLayout, currentInteraction);
                    Program.Log("window_layout_restore; captured=" + layout.Count + "; submitted=" + submitted);
                });
            }
            offOutput.Disarm();
            if (backend != null) backend.CompleteManagedRestoreEvidence();
            deadline.Complete();
            gate.MarkDisplayOn(clock.ElapsedMilliseconds);
            Native.SetThreadExecutionState(0x80000000);
            StopAndArchive(guardian, ownedRecoverySnapshot, recoveryReaders, guardianReader, fullLayout);
            guardian = null; ownedRecoverySnapshot = null; recoverySnapshot = null; recoveryReaders = null; guardianReader = null;
            recoveryProfile = null; recoveryVerifyScene = null;
            proofAfterApplyUntil = normalWakeProofUntil = 0;
            deferredProofPending = false;
            guardianArmed = false; handoff.Reset(); recoveryUnavailable = replenishingGuardian = false;
            flow.Complete(clock.ElapsedMilliseconds, HasInputToDrain, displayRestored: true);
            Program.Log(wakeElapsed.HasValue ? confirmation + "; wake_total_ms=" + wakeElapsed.Value : confirmation);
            Notify();
        }

        private void Tick()
        {
            if (!inputReady) inputReady = AllInputsReleased();
            long now = clock.ElapsedMilliseconds;
            if (preparation != null && preparation.Expired(now))
                CancelPreparation(preparation, "准备超过8秒，已取消；未执行关屏 / Preparation timed out; display off cancelled.");
            if (deadline.TryExpire(now)) Rescue("显示操作超过8秒 / Display operation timed out", false);
            if (handoff.PendingExpired(now)) ReplacementFailed(handoff.Version, "替代恢复进程准备超过8秒 / Recovery executor startup timed out");
            bool alive = guardian != null && guardian.IsAlive;
            if (alive) guardian.Pulse();
            if (!alive && rescue) {
                rescue = false; handoff.LostExecutor(now); recoveryUnavailable = true;
                gate.Cancel(); StartLocalRecoveryOnce();
                if (handoff.Failures >= 3) Report("恢复进程反复退出，自动重试已暂停；恢复尚未确认，材料已保留。可用实体按键请求有限重试。 / Recovery processes exited repeatedly. Automatic retries are paused; restoration is unverified and recovery data is preserved. Physical input can request a bounded retry.");
                Rescue("恢复执行者已退出，重新建立救援 / Recovery executor exited", false);
            } else if (!alive && flow.Phase == SessionPhase.Off && !recoveryUnavailable) {
                recoveryUnavailable = true;
                replenishingGuardian = true;
                Report("独立恢复进程已退出，正在重建恢复保护。 / Recovery executor exited; re-establishing protection.");
            } else if (!alive && flow.Phase == SessionPhase.SwitchingOff) {
                flow.RequestEnd(false);
            }
            if (recoveryUnavailable && !handoff.Pending && !rescue)
                Rescue("重试替代恢复进程 / Retrying recovery executor", false);
            gate.Tick(flow.Phase == SessionPhase.SwitchingOff ? transitionTime : clock.ElapsedMilliseconds);
            bool wakeInputsAppearUp = flow.CanRecheckWakeRelease && HasInputToDrain && WakeInputsAppearUp();
            if (DrainHeldInput(now, wakeInputsAppearUp)) {
                if (wakeInputsAppearUp) Program.Log("wake_input_wait_cleared; paired_input_filter_retained");
                Notify();
            }
            else if (IsSafeToExit && exitNotifications.ShouldRetry(now)) Notify();
            if (!disposed && exitWaitNotice.Observe(flow.ExitRequested, flow.Phase == SessionPhase.Draining, HeldInputCount, now)) {
                Program.Log("exit_waiting_for_physical_release; held_count=" + HeldInputCount);
                int heldShortcut = hotkeyInput.HeldShortcutKey;
                Report(ExitWaitNotice.Describe(swallowed, heldShortcut != 0, heldShortcut), false);
                Notify();
            }
        }

        private bool DrainHeldInput(long now, bool wakeInputsAppearUp)
        {
            bool pending = HasInputToDrain;
            if (!flow.Drain(now, pending, wakeInputsAppearUp)) return false;
            if (pending) {
                // Only the readiness wait is cleared. The hooks still own the
                // pairs, and exit still needs their real physical releases.
                wakePairsObservedUp.UnionWith(swallowed);
                int shortcut = hotkeyInput.HeldShortcutKey;
                if (shortcut != 0) wakePairsObservedUp.Add(shortcut);
            }
            return true;
        }

        private void Rescue(string message, bool explicitRetry)
        {
            if (disposed || rescue || !flow.NeedsRecovery || recoverySnapshot == null) return;
            if (stopBarrier.Unconfirmed || stopBarrier.Pending != 0 || System.Threading.Volatile.Read(ref pendingRecoveryCreations) != 0) {
                recoveryUnavailable = true; return;
            }
            if (!replenishingGuardian && guardianArmed && handoff.TryTransfer(guardian, true)) {
                deadline.Complete();
                rescue = true; ++displayVersion;
                Program.Log("watchdog_handoff_live_armed: " + message);
                Report(message + "；恢复进程将先停止本程序再恢复显示 / Recovery will stop this app before restoring.");
                return;
            }
            if (guardian != null) {
                IRecoveryExecutor old = guardian; RecoveryReaders.Lease oldReader = guardianReader;
                guardian = null; guardianReader = null; guardianArmed = false;
                StopExecutor(old, oldReader); recoveryUnavailable = true; deadline.Complete();
                return;
            }
            RecoveryReaders readers = recoveryReaders;
            if (readers == null) { recoveryUnavailable = true; return; }
            long token;
            if (!handoff.Begin(clock.ElapsedMilliseconds, explicitRetry, out token)) return;
            // The dead predecessor can take time to stop. An ordinary wake
            // during that wait cannot turn a routine replenishment into a takeover.
            bool replaceOnly = replenishingGuardian || flow.Phase == SessionPhase.Off;
            deadline.Complete();
            string snapshot = recoverySnapshot;
            string profile = recoveryProfile;
            RecoveryReaders.Lease reader = RegisterReader(readers);
            System.Threading.Interlocked.Increment(ref pendingRecoveryCreations);
            Task.Run(delegate {
                IRecoveryExecutor replacement = null;
                try {
                    replacement = CreateExecutor(snapshot, profile);
                    IRecoveryExecutor ready = replacement;
                    if (Post(delegate { ReplacementReady(token, ready, reader, message, replaceOnly); })) replacement = null;
                } catch (Exception ex) {
                    ConfirmFailedCreation(reader, ex);
                    string problem = ex.Message;
                    Post(delegate { ReplacementFailed(token, problem); });
                } finally {
                    if (replacement != null) StopExecutor(replacement, reader);
                    System.Threading.Interlocked.Decrement(ref pendingRecoveryCreations);
                }
            });
        }

        private void ReplacementReady(long token, IRecoveryExecutor replacement, RecoveryReaders.Lease reader,
            string message, bool replaceOnly)
        {
            if (disposed || !handoff.IsCurrent(token) || !flow.NeedsRecovery) { StopExecutor(replacement, reader); return; }
            if (replaceOnly) {
                try {
                    replacement.Arm();
                    if (!replacement.IsAlive) throw new InvalidOperationException("Replacement watchdog has exited.");
                } catch (Exception ex) {
                    StopExecutor(replacement, reader);
                    ReplacementFailed(token, ex.Message);
                    return;
                }
                if (guardian != null) StopExecutor(guardian, guardianReader);
                guardian = replacement; guardianReader = reader; guardianArmed = true;
                recoveryUnavailable = replenishingGuardian = false; handoff.Reset();
                if (flow.Phase == SessionPhase.Restoring) deadline.Start(clock.ElapsedMilliseconds);
                Program.Log("replacement_watchdog_protection_continued");
                Notify();
                return;
            }
            if (!handoff.TryTransfer(replacement, false)) {
                StopExecutor(replacement, reader); ReplacementFailed(token, "替代恢复进程未存活并armed / Replacement executor not live and armed"); return;
            }
            if (guardian != null) StopExecutor(guardian, guardianReader);
            guardian = replacement; guardianReader = reader; guardianArmed = true;
            rescue = true; ++displayVersion; deadline.Complete();
            Program.Log("replacement_watchdog_live_armed_handoff: " + message);
            Report("替代恢复进程已就绪，将先停止本程序再恢复 / Replacement recovery will stop this app before restoring.");
        }

        private void ReplacementFailed(long token, string message)
        {
            if (disposed || !handoff.Fail(token, clock.ElapsedMilliseconds)) return;
            recoveryUnavailable = true;
            // Keep consumed holds paired, but do not trap all subsequent physical input on a false handoff.
            gate.Cancel();
            Report("恢复执行者建立失败，未标记恢复成功 / Recovery executor unavailable; restoration NOT verified: " + message);
            StartLocalRecoveryOnce();
        }
        private void StartLocalRecoveryOnce()
        {
            if (!localRecoveryTried && flow.BeginRecovery()) {
                localRecoveryTried = true;
                // Queued after any late APPLY/Restore, never parallel with it.
                StartRestore(sceneVersion(), false);
            }
        }

        private void NotifyAutomaticProtection(PlaybackProtectionState protection)
        {
            Action<PlaybackProtectionState> observer = AutomaticProtectionObserved;
            if (observer == null) return;
            try { observer(protection); }
            catch (Exception ex) { Program.Log("automatic_protection_observer_failed: " + ex.Message); }
        }
        private void ObservePhysicalActivity(InputKind kind, bool injected, int id = 0, bool pairedRepeat = false)
        {
            // Reuse the existing physical/injected classification; observing the
            // idle clock never changes wake, swallow or pairing decisions.
            physicalActivity.Observe(injected);
            if (kind == InputKind.ButtonDown || (kind == InputKind.KeyDown && id == 9)) lastFocusGesture = clock.ElapsedMilliseconds;
            if (!pairedRepeat && (kind == InputKind.KeyDown || kind == InputKind.ButtonDown)) pressVersion = unchecked(pressVersion + 1);
            if (PhysicalObserved != null) { try { PhysicalObserved(kind,id,injected); } catch { } }
            if (!injected) physicalInputVersion = unchecked(physicalInputVersion + 1);
            PreparationAttempt attempt = preparation;
            if (attempt != null && attempt.ObservePhysicalActivity(kind, injected)) {
                // No native call has won yet: the returning user's input still belongs to the visible app.
                gate.Cancel();
                PreparationAttempt cancelledAttempt = attempt;
                Post(delegate { CancelPreparation(cancelledAttempt, null); });
            }
            if (retryIntent.Observe(kind, injected, recoveryUnavailable && !rescue && !handoff.Pending)) {
                long operation = displayVersion, retryVersion = handoff.Version;
                Post(delegate {
                    if (operation == displayVersion && !rescue &&
                        handoff.AllowsRetry(retryVersion, flow.NeedsRecovery, recoveryUnavailable))
                        Rescue("实体操作请求重试恢复 / Physical input requested recovery retry", true);
                });
            }
        }
        private void Notify()
        {
            if (flow.ExitRequested) {
                string state = flow.Phase + "; held_count=" + HeldInputCount + "; recovery_stopping=" + stopBarrier.Pending + "; recovery_stop_unconfirmed=" + stopBarrier.Unconfirmed;
                if (state != lastExitState) { lastExitState = state; Program.Log("exit_state; phase=" + state); }
            }
            bool wasFailed = exitNotifications.Failed;
            exitNotifications.Dispatch(Changed, delegate { return IsSafeToExit; }, ExitReady, Program.Log, clock.ElapsedMilliseconds);
            if (!disposed && !wasFailed && exitNotifications.Failed) {
                Report("退出收尾未完成，请从托盘再次点击退出重试。 / Exit cleanup did not complete. Choose Exit from the tray to retry.");
                ExitNotifications.InvokeAll(Changed, Program.Log, "exit_failure_status_failed");
            }
        }
        internal void RetryExit()
        {
            if (!IsSafeToExit || !exitNotifications.Failed) return;
            Program.Log("exit_cleanup_retry_requested"); exitNotifications.Retry(); Notify();
        }
        internal void TrackRecoveryStop(Task<bool> confirmation)
        {
            ObserveStop(delegate { return confirmation; });
            // Setup registers its recovery stop from a worker.
            Post(RefreshPulseInterval);
        }
        private RecoveryReaders.Lease RegisterReader(RecoveryReaders readers)
        {
            RecoveryReaders.Lease lease = readers.Register();
            System.Threading.Interlocked.Increment(ref outstandingRecoveryReaders);
            lease.Completion.ContinueWith(delegate(Task<bool> done) {
                bool confirmed = done.Status == TaskStatus.RanToCompletion && done.Result;
                if (!confirmed) stopBarrier.RetainUnconfirmed();
                if (done.IsFaulted) { Exception observed = done.Exception; }
                System.Threading.Interlocked.Decrement(ref outstandingRecoveryReaders);
                Post(Notify);
            }, TaskScheduler.Default);
            return lease;
        }
        private Task<bool> ObserveStop(Func<Task<bool>> request)
        {
            return stopBarrier.Observe(request, delegate(bool success) {
                Post(delegate {
                    if (!success) Report("恢复进程退出未确认，本次关屏已停用；显示恢复记录已保留，可正常退出。 / Recovery process exit could not be confirmed. Display off is disabled for this run; recovery data was preserved and normal exit remains available.");
                    Notify();
                });
            }, Program.Log);
        }
        private Task<bool> StopExecutor(IRecoveryExecutor executor, RecoveryReaders.Lease reader)
        {
            Task<bool> confirmed = executor == null ? ObserveStop(delegate { return Task.FromResult(false); }) : ObserveStop(executor.StopAsync);
            if (reader != null) reader.ConfirmWith(confirmed);
            return confirmed;
        }
        private void ConfirmFailedCreation(RecoveryReaders.Lease reader, Exception error)
        {
            GuardianStartException startup = error as GuardianStartException;
            Task<bool> stopped = startup == null ? Task.FromResult(false) : startup.StopConfirmation;
            reader.ConfirmWith(ObserveStop(delegate { return stopped; }));
        }
        private void StopAndArchive(IRecoveryExecutor executor, RuntimeMaintenance.OwnedSnapshot snapshot, RecoveryReaders readers, RecoveryReaders.Lease reader, bool safeToArchive)
        {
            if (executor != null || reader != null) StopExecutor(executor, reader);
            ArchiveSnapshot(snapshot, readers, safeToArchive);
        }
        private void ArchiveSnapshot(RuntimeMaintenance.OwnedSnapshot snapshot, RecoveryReaders readers, bool safeToArchive)
        {
            if (snapshot == null || !safeToArchive) return;
            Task<bool> readersStopped = readers == null ? Task.FromResult(true) : readers.Seal();
            ObserveArchive(runtimeFiles.ArchiveCompletedAsync(snapshot, readersStopped, true));
        }
        private void ObserveArchive(Task<bool> task)
        {
            lock (pendingMaintenance) pendingMaintenance.Add(task);
            task.ContinueWith(delegate(Task<bool> finished) {
                lock (pendingMaintenance) pendingMaintenance.Remove(task);
                if (finished.IsFaulted) Program.Log("snapshot_maintenance_task_failed: " + finished.Exception);
            }, TaskScheduler.Default);
        }
        private int HeldInputCount { get { return swallowed.Count + (hotkeyInput.HeldShortcutKey != 0 ? 1 : 0); } }
        private void Report(string message, bool logMessage = true)
        {
            if (logMessage) Program.Log(message);
            Action<string> handler = Problem;
            if (handler == null) return;
            foreach (Action<string> subscriber in handler.GetInvocationList()) {
                try { subscriber(message); } catch (Exception ex) { Program.Log("session_problem_notification_failed: " + ex); }
            }
        }
        private bool Post(Action action)
        {
            if (disposed || IsDisposed || !IsHandleCreated) return false;
            try { BeginInvoke(action); return true; }
            catch (InvalidOperationException) { return false; }
        }
        private static bool AllInputsReleased()
        {
            for (int k = 1; k <= 255; k++) if ((Native.GetAsyncKeyState(k) & 0x8000) != 0) return false;
            return true;
        }
        private bool WakeInputsAppearUp()
        {
            int shortcutKey = hotkeyInput.HeldShortcutKey;
            if (shortcutKey != 0 && !wakePairsObservedUp.Contains(shortcutKey) &&
                (Native.GetAsyncKeyState(shortcutKey) & 0x8000) != 0) return false;
            foreach (int id in swallowed)
            {
                if (wakePairsObservedUp.Contains(id)) continue;
                int key;
                switch (id)
                {
                    case 257: key = 1; break; // VK_LBUTTON
                    case 258: key = 2; break; // VK_RBUTTON
                    case 259: key = 4; break; // VK_MBUTTON
                    case 260: key = 5; break; // VK_XBUTTON1
                    case 261: key = 6; break; // VK_XBUTTON2
                    default: key = id; break;
                }
                if ((Native.GetAsyncKeyState(key) & 0x8000) != 0) return false;
            }
            return true;
        }
        private IntPtr Decide(InputKind kind, int id, bool injected, IntPtr hook, int code, IntPtr w, IntPtr l)
        {
            long version = sceneVersion();
            SessionPhase phase = flow.Phase;
            bool freshDown = !injected && phase == SessionPhase.Off &&
                (kind == InputKind.KeyDown || kind == InputKind.ButtonDown) && gate.IsFreshWakePress(id);
            bool retryDeferredProof = freshDown && deferredProofPending;
            bool protect = (phase != SessionPhase.Off && phase != SessionPhase.Restoring) ||
                (proofAfterApplyUntil == 0 && offOutput.CanWake(version));
            if (!injected && phase == SessionPhase.Off && !protect &&
                (kind == InputKind.KeyDown || kind == InputKind.ButtonDown) && gate.IsFreshWakePress(id))
                offOutput.RetryUnconfirmedReadOnInput(clock.ElapsedMilliseconds);
            InputDecision d = gate.Handle(kind, id, injected,
                phase == SessionPhase.SwitchingOff ? transitionTime : clock.ElapsedMilliseconds, protect);
            if (!injected) {
                if (retryDeferredProof)
                    RetryDeferredOffProofOnUserAction();
                if ((kind == InputKind.KeyDown || kind == InputKind.ButtonDown) && d.Block) {
                    wakePairsObservedUp.Remove(id);
                    swallowed.Add(id);
                    if (flow.CanRecheckWakeRelease) flow.ObserveBlockedRepeat();
                }
                if (kind == InputKind.KeyUp || kind == InputKind.ButtonUp) {
                    wakePairsObservedUp.Remove(id);
                    swallowed.Remove(id);
                }
            }
            windowRestore.ObserveInput(kind, d.Block);
            if (d.RequestWake) {
                string inputSource = WakeInputSource(kind);
                long inputStartedAt = clock.ElapsedMilliseconds, wakeVersion = version;
                BeginInvoke(new Action(delegate { Wake("input", wakeVersion, false, inputSource, inputStartedAt); }));
            }
            return d.Block ? new IntPtr(1) : Native.CallNextHookEx(hook, code, w, l);
        }

        internal static string WakeInputSource(InputKind kind)
        {
            return kind == InputKind.KeyDown || kind == InputKind.KeyUp ? "keyboard" : "mouse";
        }

        private IntPtr Keyboard(int code, IntPtr w, IntPtr l)
        {
            if (code < 0) return Native.CallNextHookEx(keyboardHook, code, w, l);
            try {
                int key = Marshal.ReadInt32(l); // KBDLLHOOKSTRUCT.vkCode is the first DWORD.
                bool injected = (Marshal.ReadInt32(l, Native.KeyboardFlagsOffset) & 0x12) != 0;
                bool up = w.ToInt32() == 0x101 || w.ToInt32() == 0x105;
                Action<int, uint, bool> observer = SettingsKey;
                if (!injected && observer != null) {
                    try { observer(key, up ? 0U : CurrentModifiers(), up); }
                    catch { /* UI observation must never affect input/session handling. */ }
                }
                hotkeyInput.Observe(key, up, injected);
                bool pairedRepeat = !up && !injected && hotkeyInput.HeldShortcutKey == key;
                ObservePhysicalActivity(up ? InputKind.KeyUp : InputKind.KeyDown, injected, key, pairedRepeat);
                if (hotkeyInput.ConsumePairedShortcut(key, up, injected)) {
                    wakePairsObservedUp.Remove(key);
                    if (!up && flow.CanRecheckWakeRelease) flow.ObserveBlockedRepeat();
                    return new IntPtr(1);
                }
                if (!injected && key == Hotkey.Key) {
                    if (Supported && inputReady && !hotkeys.Changing && gate.CanStartHotkey(Hotkey.Key) &&
                        hotkeyInput.Matches(Hotkey, key, up, injected, CurrentModifiers())) {
                        Action request = PrepareShortcutRequest == null ? null : PrepareShortcutRequest();
                        wakePairsObservedUp.Remove(key);
                        hotkeyInput.HoldShortcut(key);
                        if (request != null) BeginInvoke(request);
                        return new IntPtr(1);
                    }
                }
                return Decide(up ? InputKind.KeyUp : InputKind.KeyDown, key, injected, keyboardHook, code, w, l);
            } catch { if (flow.Busy) QueueHookFailureWake(); return Native.CallNextHookEx(keyboardHook, code, w, l); }
        }
        private static uint CurrentModifiers()
        {
            uint modifiers = 0;
            if ((Native.GetAsyncKeyState(0x11) & 0x8000) != 0) modifiers |= 2;
            if ((Native.GetAsyncKeyState(0x12) & 0x8000) != 0) modifiers |= 1;
            if ((Native.GetAsyncKeyState(0x10) & 0x8000) != 0) modifiers |= 4;
            if ((Native.GetAsyncKeyState(0x5B) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0) modifiers |= 8;
            return modifiers;
        }
        private IntPtr Mouse(int code, IntPtr w, IntPtr l)
        {
            if (code < 0) return Native.CallNextHookEx(mouseHook, code, w, l);
            try {
                int id;
                bool injected;
                InputKind kind = ReadMouseInput(w.ToInt32(), l, out id, out injected);
                ObservePhysicalActivity(kind, injected, id);
                return Decide(kind, id, injected, mouseHook, code, w, l);
            } catch { if (flow.Busy) QueueHookFailureWake(); return Native.CallNextHookEx(mouseHook, code, w, l); }
        }

        internal static InputKind ReadMouseInput(int message, IntPtr payload, out int id, out bool injected)
        {
            injected = (Marshal.ReadInt32(payload, Native.MouseFlagsOffset) & 3) != 0;
            id = 0;
            switch (message) {
                case 0x201: id = 257; return InputKind.ButtonDown;
                case 0x202: id = 257; return InputKind.ButtonUp;
                case 0x204: id = 258; return InputKind.ButtonDown;
                case 0x205: id = 258; return InputKind.ButtonUp;
                case 0x207: id = 259; return InputKind.ButtonDown;
                case 0x208: id = 259; return InputKind.ButtonUp;
                case 0x20B: case 0x20C:
                    id = (Marshal.ReadInt32(payload, Native.MouseButtonDataOffset) & 0x10000) != 0 ? 260 : 261;
                    return message == 0x20B ? InputKind.ButtonDown : InputKind.ButtonUp;
                case 0x20A: case 0x20E: return InputKind.Wheel;
                default: return InputKind.Move;
            }
        }
        private void QueueHookFailureWake()
        {
            long version = sceneVersion();
            if (offOutput.CanWake(version)) Post(delegate { Wake("input_hook_error", version); });
        }
        private void ReleaseHooks()
        {
            if (keyboardHook != IntPtr.Zero) Native.UnhookWindowsHookEx(keyboardHook);
            if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook);
            keyboardHook = mouseHook = IntPtr.Zero;
            hotkeys.Dispose();
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed) {
                if (flow.Busy || HasHeldInput) throw new InvalidOperationException("必须先完成显示恢复及输入配对释放再销毁会话。");
                disposed = true; offOutput.Disarm(); heartbeat.Stop(); heartbeat.Dispose(); ReleaseHooks();
                Native.SetThreadExecutionState(0x80000000);
            }
            base.Dispose(disposing);
        }
    }
}
