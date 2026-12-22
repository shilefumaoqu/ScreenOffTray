using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Diagnostics;
using System.Threading;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;
using OledPrototype;
using ScreenOffTray.Properties;

namespace ScreenOffTray
{
    internal sealed class DisplaySetupResult
    {
        internal string Profile = "", Zh, En, Diagnostics = "";
        internal bool MatchingLive, PhysicalOnly, Compatible, DesktopReadOnly, ManagedDisplayActive;
        internal bool MultiScreenTrial, MultiScreenReady;
        internal int PhysicalCount;
        internal bool SceneObserved, SceneUnusable;
        internal bool DesktopAccessDenied;
        internal bool VirtualModeMissing, ClonedDisplay, MetricsUnavailable;
        internal uint PhysicalWidth, PhysicalHeight, PhysicalDpi, VirtualWidth, VirtualHeight, VirtualDpi;
        internal string RequiredResolution = "";
        internal VirtualModeRequirement MissingDesktopMode;
        internal bool PreparationBlocked { get { return VirtualModeMissing || MetricsUnavailable; } }
        internal bool SceneReadIncomplete { get { return !SceneObserved && String.IsNullOrEmpty(Profile); } }
        internal DateTime CheckedUtc = DateTime.UtcNow;
        internal string Detail(bool english) { return english ? En : Zh; }

        internal static DisplaySetupResult ForDesktopProbeFailure(Exception failure, int physicalCount)
        {
            var accessDenied = failure as DisplayConfigAccessDeniedException;
            if (accessDenied != null) return ForAccessDenied(accessDenied, physicalCount);

            string reason = failure.GetBaseException().Message;
            return new DisplaySetupResult {
                DesktopReadOnly = true, SceneObserved = !(failure is DisplayConfigNotReadyException), SceneUnusable = true,
                MultiScreenTrial = physicalCount > 1, PhysicalCount = physicalCount,
                Zh = "显示预检未通过，关屏已暂停。\r\n" + reason,
                En = "Display preflight failed. Screen-off is paused.\r\n" + reason,
                Diagnostics = failure.ToString()
            };
        }

        internal static DisplaySetupResult ForAccessDenied(DisplayConfigAccessDeniedException failure, int physicalCount = 0)
        {
            return new DisplaySetupResult {
                DesktopReadOnly = true, DesktopAccessDenied = true, SceneUnusable = true,
                MultiScreenTrial = physicalCount > 1, PhysicalCount = physicalCount,
                Zh = "Windows 拒绝访问当前显示会话（错误 5），关屏已暂停。回到本机桌面后可以重新检查。",
                En = "Windows denied access to the current display session (error 5). Screen-off is paused. Recheck from the local desktop.",
                Diagnostics = failure.ToString()
            };
        }
    }

    // Probe and automatic native work run on workers. IsReady is a cheap
    // cached gate, safe to call from the session's input/hotkey dispatch.
    internal sealed class DisplaySetupState : IDisposable
    {
        private readonly Action<Action> post;
        private readonly Action<Action> completionPost;
        private volatile bool checking;
        private volatile bool disposed;
        private readonly object autoSync = new object();
        private bool workerOccupied;
        private readonly IAutoSetupClock autoClock;
        private readonly IAutoSetupScheduler autoScheduler;
        private volatile bool preparing;
        private AutoSetupAttempt attempt;
        private readonly IDisplayEvidenceStore evidence;
        private readonly Func<IAutoSetupPlatform> autoPlatform;
        private readonly Func<DisplaySetupResult> readOnlyProbe;
        private bool recoveryUnresolved;
        private bool failedWithVerifiedOriginal;
        private bool autoAttemptFailed, unsupportedPreparation;
        private volatile bool modeAdapting;
        private int modeCancelled;
        private string modeFailure = "";
        private VirtualModeAdaptationResult failedDesktopMode;
        internal bool Preparing { get { return preparing || modeAdapting; } }
        internal bool CanPrepare { get { lock (autoSync) return !MultiScreenTrialScene && !disposed && !checking && !Preparing && !workerOccupied && !queryWorker.Occupied && !recoveryUnresolved && (Result == null || !Result.PreparationBlocked); } }
        // An old failed read must not veto a new explicit attempt. Each attempt
        // obtains its own live requirement before any mode or CCD operation.
        internal bool CanPrepareDisplay { get { lock (autoSync) return !MultiScreenTrialScene && sceneNotificationsAvailable && !disposed && !checking && !SceneSettling && !Preparing && !workerOccupied && !queryWorker.Occupied && !recoveryUnresolved &&
            (!HasTrustedPreparation || !HasSettledResult || !Result.SceneUnusable); } }
        internal long ModePreparationId { get { return DesktopModeToPrepare == null ? 0 : queryId; } }
        private VirtualModeRequirement DesktopModeToPrepare
        {
            get {
                var scene = SettledScene;
                return sceneNotificationsAvailable && CanRecheck && scene != null ? scene.MissingDesktopMode : null;
            }
        }
        internal bool WaitingForPreviousQuery { get { lock (autoSync) return (workerOccupied && !preparing) || (queryTimedOut && queryWorker.Occupied); } }
        internal bool CanRecheck { get { return !disposed && !checking && !Preparing && !WaitingForPreviousQuery &&
            !queryWorker.Occupied && !recoveryUnresolved; } }
        // Integration may archive RecoveryPath only at SafeToArchive, and only
        // after GuardianStopConfirmation has completed with true.
        internal AutoSetupOutcome LastAutoOutcome { get; private set; }
        internal bool WaitingForDesktopIdle { get; private set; }
        private readonly List<Task> pendingMaintenance = new List<Task>();
        // The exit owner may await this with its own bounded budget. It never
        // includes a blocked preflight worker or delays cancellation/Preparing.
        internal Task PendingMaintenance
        {
            get {
                lock (autoSync) {
                    pendingMaintenance.RemoveAll(delegate(Task task) { return task.IsCompleted; });
                    if (pendingMaintenance.Count == 0) return Task.FromResult(0);
                    if (pendingMaintenance.Count == 1) return pendingMaintenance[0];
                    return Task.WhenAll(pendingMaintenance.ToArray());
                }
            }
        }
        private void TrackMaintenance(Task maintenance)
        {
            if (maintenance == null || maintenance.IsCompleted) return;
            lock (autoSync) {
                if (maintenance.IsCompleted || pendingMaintenance.Contains(maintenance)) return;
                pendingMaintenance.Add(maintenance);
            }
            maintenance.ContinueWith(delegate(Task completed) {
                lock (autoSync) pendingMaintenance.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        internal string LastPreparationError { get; private set; }
        internal string Diagnostics { get; private set; }
        internal string Detail(bool english)
        {
            if (modeAdapting) return english ? "Adapting the virtual display. Administrator confirmation may be needed and the screen may flicker. Cancellation or exit waits for the device operation to finish." : "正在适配虚拟屏，可能需要管理员确认、画面可能闪动。取消或退出会等待设备操作完成。";
            if (preparing) return english ? "Preparing safely. Please wait; cancellation also waits for recovery." : "正在安全准备，请稍候；取消后也会等待恢复完成。";
            if (Result != null && failedDesktopMode != null &&
                VirtualModeAdaptation.SameRequirement(failedDesktopMode.Requirement, Result.MissingDesktopMode)) {
                string reason = failedDesktopMode.Changed
                    ? (english ? "The resolution was saved to the configuration. Windows has not verified it yet. Screen-off is paused." :
                        "分辨率已写入配置，Windows 尚未核验通过，关屏保持暂停。")
                    : (english ? "Could not add the virtual display mode. Screen-off is paused." : "未能补齐虚拟分辨率，关屏保持暂停。");
                return reason + "\r\n" + modeFailure;
            }
            if(queryTimedOut && Result!=null)return Result.Detail(english);
            if (WaitingForPreviousQuery) return english ? "Preparation cancelled. Waiting for the previous query to return before retrying. You may exit normally." : "准备已取消，等待上一次查询返回后才能重试；现在可以正常退出。";
            if (recoveryUnresolved) return english ? "Display recovery is unverified. Display off stays disabled; retain the details." : "显示恢复尚未确认，关屏保持停用。请展开并保留详情。";
            if (Result != null && Result.DesktopReadOnly && (IsReady || Result.ManagedDisplayActive || Result.SceneUnusable)) return Result.Detail(english);
            if (LastAutoOutcome != null && LastAutoOutcome.Success && LastAutoOutcome.Detached && Result == null)
                return english ? "Virtual display removed. Verifying the physical desktop." : "虚拟屏已摘除，正在核验实体屏布局。";
            if (MultiScreenReady) return Result.Detail(english);
            if (Result != null && Result.MultiScreenTrial && Result.SceneUnusable) return Result.Detail(english);
            if (IsReady) return english ? "Ready and enabled. Only the physical display is active." : "准备完成，已启用。当前仅实体屏输出。";
            if (SceneSettling) return ScenePauseDetail(english);
            if (ScenePaused) return ScenePauseDetail(english);
            if (checking) return english ? "Checking your displays. Please wait." : "正在检查显示配置，请稍候。";
            if (!String.IsNullOrEmpty(modeFailure)) return (english ? "Display adaptation did not complete; display off stays disabled.\r\n" : "显示适配未完成，关屏保持停用。\r\n") + modeFailure;
            if (autoAttemptFailed && LastAutoOutcome != null && !LastAutoOutcome.Success)
                return english ? LastAutoOutcome.En : LastAutoOutcome.Zh;
            if (Result != null && (Result.VirtualModeMissing || Result.ClonedDisplay || Result.MetricsUnavailable)) {
                string restored = failedWithVerifiedOriginal ? (english ? "The previous layout was verified restored.\r\n" : "上次操作的原布局已确认恢复。\r\n") : "";
                return restored + Result.Detail(english);
            }
            if (unsupportedPreparation && Result != null && (LastPreparationError ?? "").IndexOf("DPI", StringComparison.OrdinalIgnoreCase) >= 0) return Result.Detail(english);
            if (unsupportedPreparation) return failedWithVerifiedOriginal ?
                (english ? "Automatic preparation is unsupported for this setup. The original layout was verified restored; display off stays disabled." : "当前配置不支持自动准备。原布局已确认恢复，关屏保持停用。") :
                (english ? "Automatic preparation is unsupported for this setup. Display off stays disabled." : "当前配置不支持自动准备，关屏保持停用。");
            if (failedWithVerifiedOriginal) return english ? "Preparation did not complete. The original layout was verified restored; display off stays disabled." : "本次准备未完成，已确认原布局恢复。关屏保持停用。";
            return english ? "Automatic display preparation is needed before enabling display off." : "需要先自动准备显示配置，完成后即可启用关屏。";
        }
        private int generation;
        private int settledGeneration = -1;
        private long settledTopologyVersion = -1;
        private volatile bool ready;
        private volatile bool sceneNotificationsAvailable = true;
        // High bits count Windows notifications. The low bit owns a native
        // submission or recovery handoff. Notifications never wait for CCD.
        private long sceneEpoch;
        private long verifiedTopologyVersion, preparationTopologyVersion;
        private const long StableMilliseconds = 2000, RetryMilliseconds = 5000, TransitionMilliseconds = 30000;
        private long matchingSince = -1, nextSceneCheck = -1, transitionUntil;
        private long matchingTopologyVersion;
        private bool retryAfterTimeout;
        private readonly SingleReadOnlyWorker<DisplaySetupResult> queryWorker = new SingleReadOnlyWorker<DisplaySetupResult>();
        private IDisposable queryDeadline;
        private long queryId, queryStarted;
        private bool queryTimedOut, queryAwaiting;
        private string observedProfile, completedProfile;
        private string readOnlyDesktopProfile, readOnlyDesktopCandidate;
        private bool readOnlyDesktopReady;
        private DateTime observedUtc;
        internal DisplaySetupResult Result { get; private set; }
        internal event Action Changed;
        // Subscribe immediately after construction. Runs once per returned
        // attempt on a worker, before completion publication. Register only;
        // never wait for stopping or synchronously access UI from this callback.
        internal event Action<Task<bool>> RecoveryStopConfirmationAvailable;
        internal bool HasVerifiedProfile { get { return sceneNotificationsAvailable && ready && !disposed && !Preparing && !recoveryUnresolved &&
            Volatile.Read(ref verifiedTopologyVersion) == TopologyVersion; } }
        internal bool IsReady { get { return HasVerifiedProfile && !checking; } }
        internal bool Checking { get { return checking; } }
        internal bool HasPendingSceneCheck { get { return !disposed && sceneNotificationsAvailable && nextSceneCheck >= 0; } }
        internal long TopologyVersion { get { return Volatile.Read(ref sceneEpoch) >> 1; } }
        private bool HasReadOnlyPreparationForCurrentScene
        {
            get {
                if (String.IsNullOrEmpty(readOnlyDesktopProfile)) return false;
                return Result == null || Result.DesktopReadOnly || Result.MultiScreenTrial || Result.SceneUnusable || String.IsNullOrEmpty(Result.Profile);
            }
        }
        internal bool HasTrustedPreparation { get { return HasReadOnlyPreparationForCurrentScene || (!String.IsNullOrEmpty(completedProfile) && completedProfile == observedProfile); } }
        internal bool ScenePaused { get { return !sceneNotificationsAvailable || (HasTrustedPreparation && !HasVerifiedProfile); } }
        internal bool SceneUntrusted { get { return ScenePaused && HasCurrentResult && !MatchesTrustedScene(Result); } }
        internal bool SceneSettling { get { return !disposed && sceneNotificationsAvailable &&
            (ScenePaused || (Result != null && (Result.DesktopReadOnly || Result.MultiScreenTrial) && !ready && nextSceneCheck >= 0)) &&
            !Preparing && !recoveryUnresolved && !queryTimedOut && !SceneUntrusted && !DesktopSceneReadIncomplete &&
            (checking || nextSceneCheck >= 0); } }
        private bool HasCurrentResult { get { return !disposed && !Preparing && Result != null && settledGeneration == generation; } }
        internal bool HasSettledResult { get { return HasCurrentResult && !checking; } }
        private bool DesktopSceneReadIncomplete { get { return HasSettledResult && settledTopologyVersion == TopologyVersion &&
            Result.DesktopReadOnly && Result.SceneReadIncomplete; } }
        internal bool DesktopAccessDenied { get { return HasSettledResult && settledTopologyVersion == TopologyVersion && Result.DesktopAccessDenied; } }
        internal DisplaySetupResult SettledScene
        {
            get { return HasSettledResult && !SceneSettling && settledTopologyVersion == TopologyVersion ? Result : null; }
        }
        internal bool MultiScreenTrialScene { get { lock (autoSync) return Result != null && Result.MultiScreenTrial; } }
        internal bool MultiScreenReady { get { return readOnlyDesktopReady && Result != null && Result.MultiScreenTrial && HasVerifiedProfile; } }
        // A read in flight does not replace a known failure in the same scene.
        internal bool HasPresentableResult { get { return !SceneSettling && (HasSettledResult || SceneUntrusted); } }
        internal bool CanComplete { get; private set; }
        internal static IAutoSetupPlatform CreateDefaultAutoPlatform() { return new DpiMatchedAutoSetup(new AutoSetupNative()); }
        internal DisplaySetupState(Action<Action> post) : this(post, new SettingsDisplayEvidenceStore(), CreateDefaultAutoPlatform) { }
        // Only these lifecycle callbacks may bypass the tray's exiting filter.
        // The dispatcher must still marshal to the UI and reject a disposed host.
        internal DisplaySetupState(Action<Action> post, Action<Action> completionPost) : this(post)
        { this.completionPost = completionPost; }
        internal DisplaySetupState(Action<Action> post, IDisplayEvidenceStore evidence, Func<IAutoSetupPlatform> autoPlatform)
            : this(post, evidence, autoPlatform, DisplaySetupProbe.Probe) { }
        internal DisplaySetupState(Action<Action> post, IDisplayEvidenceStore evidence, Func<IAutoSetupPlatform> autoPlatform, Func<DisplaySetupResult> readOnlyProbe)
            : this(post, evidence, autoPlatform, readOnlyProbe, new AutoSetupClock(), new AutoSetupScheduler()) { }
        internal DisplaySetupState(Action<Action> post, IDisplayEvidenceStore evidence, Func<IAutoSetupPlatform> autoPlatform,
            Func<DisplaySetupResult> readOnlyProbe, IAutoSetupClock autoClock, IAutoSetupScheduler autoScheduler)
        {
            this.post = post;
            this.completionPost = post;
            this.evidence = evidence; this.autoPlatform = autoPlatform;
            this.readOnlyProbe = readOnlyProbe;
            this.autoClock = autoClock; this.autoScheduler = autoScheduler;
            Diagnostics = ""; LastPreparationError = "";
            try {
                DisplayEvidence saved = evidence.Load();
                observedProfile = saved.Observed;
                completedProfile = saved.Completed;
                DateTime.TryParse(saved.Checked, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out observedUtc);
                if(observedUtc > DateTime.UtcNow) { observedProfile = completedProfile = ""; observedUtc = DateTime.MinValue; }
            } catch (Exception ex) {
                observedProfile = completedProfile = "";
                Result = new DisplaySetupResult { Zh = "设置无法读取，请保留配置文件并按帮助修复；关屏已停用。\r\n" + ex.Message,
                    En = "Settings could not be read. Preserve the configuration and follow the local help to repair it; display off is disabled.\r\n" + ex.Message };
                Diagnostics = ex.ToString();
                settledGeneration = generation;
            }
        }
        internal DisplaySetupState(Action<Action> post, IDisplayEvidenceStore evidence, Func<IAutoSetupPlatform> autoPlatform,
            Func<DisplaySetupResult> readOnlyProbe, IAutoSetupClock autoClock, IAutoSetupScheduler autoScheduler, Action<Action> completionPost)
            : this(post, evidence, autoPlatform, readOnlyProbe, autoClock, autoScheduler)
        { this.completionPost = completionPost; }
        // The Windows event can precede its UI dispatch. Invalidate the cheap
        // permission immediately, including for a queued off worker.
        internal void SignalTopologyChange() { Interlocked.Add(ref sceneEpoch, 2); }

        internal bool TryCommitOff(Func<bool> commit)
        {
            long version = TopologyVersion;
            return IsReady && TryUseScene(version, commit);
        }

        internal bool TryUseScene(long version, Func<bool> operation)
        {
            long expected = version << 1;
            // Admission and notification use the same atomic value. A later
            // signal invalidates future work, while this submission retains
            // its guardian through the actual APPLY or verified handoff.
            if (Interlocked.CompareExchange(ref sceneEpoch, expected | 1, expected) != expected) return false;
            try { return operation(); }
            finally { Interlocked.Decrement(ref sceneEpoch); }
        }

        internal void DisableSceneNotifications() { sceneNotificationsAvailable = false; }

        internal void Invalidate()
        {
            if (disposed) return;
            CancelPreparation();
            ++generation; ready = false; CanComplete = false;
            WaitingForDesktopIdle = false;
            ScheduleSceneTransition();
            if (Changed != null) Changed();
        }

        private void ScheduleSceneTransition()
        {
            matchingSince = -1;
            long now = autoClock.Milliseconds;
            nextSceneCheck = now + StableMilliseconds;
            transitionUntil = now + TransitionMilliseconds;
            retryAfterTimeout = true;
        }

        internal void CheckSettlingScene()
        {
            if (!sceneNotificationsAvailable || nextSceneCheck < 0) return;
            long now = autoClock.Milliseconds;
            if (DesktopSceneReadIncomplete && now > transitionUntil) {
                nextSceneCheck = -1;
                return;
            }
            if (now >= nextSceneCheck) Recheck();
        }

        private bool MatchesTrustedScene(DisplaySetupResult result)
        {
            if (result != null && (result.DesktopReadOnly || result.MultiScreenTrial))
                return DisplayReadinessPolicy.CanCompleteDesktop(result);
            return HasTrustedPreparation && DisplayReadinessPolicy.CanComplete(result, completedProfile, observedUtc, DateTime.UtcNow);
        }

        internal string TrustedOffProfile { get { return readOnlyDesktopReady ? readOnlyDesktopProfile : completedProfile; } }

        internal static bool MatchesOffScene(string expected, DisplaySetupResult result)
        {
            if (String.IsNullOrEmpty(expected) || result == null || result.Profile != expected || !result.Compatible) return false;
            if (result.DesktopReadOnly || DisplayReadinessPolicy.IsMultiProfile(expected))
                return DisplayReadinessPolicy.CanCompleteDesktop(result);
            return result.PhysicalOnly;
        }

        internal Func<DisplaySetupResult> CaptureOffSceneCheck()
        {
            string expected = readOnlyDesktopReady ? readOnlyDesktopProfile : completedProfile;
            return delegate {
                long version = TopologyVersion;
                try {
                    DisplaySetupResult result = readOnlyProbe();
                    return MatchesOffScene(expected, result) && version == TopologyVersion ? result : null;
                } catch (Exception ex) {
                    OledPrototype.Program.Log("off_scene_read_failed: " + ex.Message);
                    return null;
                }
            };
        }

        internal bool TryAcceptVerifiedReturn(VerifiedDisplayReturn proof)
        {
            DisplaySetupResult result = proof.Result;
            long version = proof.TopologyVersion;
            if (disposed || !sceneNotificationsAvailable || Preparing || checking || queryWorker.Occupied ||
                recoveryUnresolved || version != TopologyVersion ||
                result == null || !MatchesOffScene((result.DesktopReadOnly || result.MultiScreenTrial) ? readOnlyDesktopProfile : completedProfile, result) ||
                !MatchesTrustedScene(result))
                return false;
            // A setup recheck can finish while the recovery guard is stopping.
            if (HasCurrentResult && settledTopologyVersion == version && !MatchesTrustedScene(Result)) return false;

            Result = result;
            settledGeneration = generation;
            settledTopologyVersion = version;
            Diagnostics = String.IsNullOrEmpty(result.Diagnostics) ? result.Zh + "\r\n" + result.En : result.Diagnostics;
            CanComplete = !autoAttemptFailed && DisplayReadinessPolicy.CanComplete(result, observedProfile, observedUtc, DateTime.UtcNow);
            // A scale change during guardian shutdown may not post a Windows display event.
            // Publish the stable return now and audit it once after the settling interval.
            ScheduleSceneTransition();
            queryTimedOut = false;
            readOnlyDesktopReady = result.DesktopReadOnly || result.MultiScreenTrial;
            readOnlyDesktopCandidate = readOnlyDesktopReady ? result.Profile : "";
            Volatile.Write(ref verifiedTopologyVersion, version);
            ready = true;
            if (Changed != null) Changed();
            return true;
        }

        internal string ScenePauseDetail(bool english)
        {
            if (!sceneNotificationsAvailable)
                return english ? "Windows display-scale notifications are unavailable. Restart the app to try again. Screen-off is paused." : "无法监听 Windows 显示缩放变化，关屏已暂停。可重开程序再试。";
            if (SceneSettling)
                return english ? "Verifying the prepared display layout. Please wait." : "正在核验已准备的显示配置，请稍候。";
            if (!SceneUntrusted)
                return english ? "Screen-off paused. Waiting for the verified display layout to settle." : "关屏已暂停，等待已准备的显示场景稳定。";
            if (Result == null)
                return english ? "Screen-off paused while the display layout is being verified." : "正在核验显示布局，关屏保持暂停。";
            if (String.IsNullOrEmpty(Result.Profile) || Result.PreparationBlocked) return Result.Detail(english);
            if (Result.MultiScreenTrial && String.IsNullOrEmpty(readOnlyDesktopProfile))
                return String.Format(english ? "Verifying the layout of {0} physical displays." : "正在核验 {0} 块实体屏的布局。", Result.PhysicalCount);
            if (!Result.PhysicalOnly)
                return english ? "A virtual or additional display is active. Screen-off is paused until the original physical layout returns." : "检测到活动的虚拟屏或其他输出。请恢复原来的仅实体屏布局，关屏已暂停。";
            string trusted = (Result.DesktopReadOnly || Result.MultiScreenTrial) ? readOnlyDesktopProfile : completedProfile;
            if (Result.Profile != trusted)
                return DisplayReadinessPolicy.DescribeChange(trusted, Result.Profile, english);
            return english ? "Display compatibility could not be verified. Screen-off is paused." : "当前显示兼容性未通过只读复检，关屏已暂停。";
        }
        internal void Recheck()
        {
            if (disposed || checking || Preparing || WaitingForPreviousQuery || queryWorker.Occupied || recoveryUnresolved) return;
            long now = autoClock.Milliseconds;
            if (nextSceneCheck >= 0 && now < nextSceneCheck) return;
            if (nextSceneCheck < 0) {
                transitionUntil = now + TransitionMilliseconds;
                retryAfterTimeout = true;
            }
            nextSceneCheck = -1;
            if (failedDesktopMode == null) modeFailure = "";
            checking = true; queryTimedOut = false; queryAwaiting = true; int token = generation; long id = ++queryId;
            long version = TopologyVersion;
            queryStarted = now;
            queryDeadline = autoScheduler.Schedule(delegate {
                post(delegate { if (queryAwaiting) ExpireQuery(id, token, version); });
            }, 30000);
            if (Changed != null) Changed();
            if (!queryWorker.TryRead(readOnlyProbe, delegate(DisplaySetupResult value, Exception failure) {
                post(async delegate {
                    if (disposed || id != queryId) return;
                    queryAwaiting = false;
                    if (queryDeadline != null) { queryDeadline.Dispose(); queryDeadline = null; }
                    if (queryTimedOut || autoClock.Milliseconds - queryStarted >= 30000) {
                        ExpireQuery(id, token, version);
                        if (retryAfterTimeout && token == generation && version == TopologyVersion) {
                            // The expired value is discarded even if the driver
                            // eventually returns a matching layout.
                            retryAfterTimeout = false;
                            nextSceneCheck = autoClock.Milliseconds + RetryMilliseconds;
                        }
                        return;
                    }
                    checking = false;
                    if (token != generation || version != TopologyVersion) { if (Changed != null) Changed(); return; }
                    DisplaySetupResult result = value;
                    var accessDenied = failure as DisplayConfigAccessDeniedException;
                    if (accessDenied != null) result = DisplaySetupResult.ForAccessDenied(accessDenied);
                    else if (failure != null || result == null) result = new DisplaySetupResult {
                        Zh = "无法核实显示配置；关屏保持暂停。",
                        En = "Display check failed; display off stays paused.",
                        Diagnostics = failure == null ? "No display result" : failure.ToString() };
                    Result = result;
                    settledGeneration = token;
                    settledTopologyVersion = version;
                    Diagnostics = String.IsNullOrEmpty(result.Diagnostics) ? result.Zh + "\r\n" + result.En : result.Diagnostics;
                    RetainModeFailureDetails(result);
                    // Only the explicit preparation transaction replaces a
                    // completed profile. Observing another layout is read-only.
                    if (String.IsNullOrEmpty(completedProfile) && result.MatchingLive && observedProfile != result.Profile) {
                        observedProfile = result.Profile; observedUtc = result.CheckedUtc;
                        if (!await SaveEvidenceAsync()) { ready = false; CanComplete = false; if (Changed != null) Changed(); return; }
                    }
                    if(disposed || id!=queryId || token!=generation || version!=TopologyVersion) {ready=false;return;}
                    CanComplete = !autoAttemptFailed && DisplayReadinessPolicy.CanComplete(result, observedProfile, observedUtc, DateTime.UtcNow);
                    ObserveSceneResult(result, version);
                    if (Changed != null) Changed();

                });
            })) {
                checking = queryAwaiting = false;
                nextSceneCheck = now + RetryMilliseconds;
                if (queryDeadline != null) { queryDeadline.Dispose(); queryDeadline = null; }
                if (Changed != null) Changed();
            }
        }

        internal void RecheckRequested()
        {
            // A click is a fresh probe. It need not wait for the next scheduled
            // retry when Windows could not report a complete display scene.
            if (DesktopSceneReadIncomplete && CanRecheck) nextSceneCheck = -1;
            Recheck();
        }

        private void ObserveSceneResult(DisplaySetupResult result, long version)
        {
            if (!sceneNotificationsAvailable) return;
            long now = autoClock.Milliseconds;
            if (result != null && (result.DesktopReadOnly || result.MultiScreenTrial)) {
                bool alreadyVerified = readOnlyDesktopReady && ready &&
                    Volatile.Read(ref verifiedTopologyVersion) == version &&
                    result.Profile == readOnlyDesktopProfile && DisplayReadinessPolicy.CanCompleteDesktop(result);
                if (alreadyVerified) {
                    readOnlyDesktopCandidate = readOnlyDesktopProfile;
                    matchingSince = -1;
                    return;
                }
                readOnlyDesktopReady = false;
                ready = false;
                if (!DisplayReadinessPolicy.CanCompleteDesktop(result)) {
                    matchingSince = -1;
                    readOnlyDesktopCandidate = "";
                    if (result.SceneReadIncomplete && now + RetryMilliseconds <= transitionUntil)
                        nextSceneCheck = now + RetryMilliseconds;
                    return;
                }
                if (matchingSince < 0 || matchingTopologyVersion != version || readOnlyDesktopCandidate != result.Profile) {
                    readOnlyDesktopCandidate = result.Profile;
                    matchingSince = now;
                    matchingTopologyVersion = version;
                }
                if (now - matchingSince < StableMilliseconds) {
                    nextSceneCheck = matchingSince + StableMilliseconds;
                    return;
                }
                readOnlyDesktopProfile = result.Profile;
                readOnlyDesktopCandidate = result.Profile;
                matchingSince = -1;
                Volatile.Write(ref verifiedTopologyVersion, version);
                readOnlyDesktopReady = true;
                ready = true;
                return;
            }
            readOnlyDesktopReady = false;
            readOnlyDesktopCandidate = "";
            if (!MatchesTrustedScene(result)) {
                ready = false;
                matchingSince = -1;
                if (result.SceneReadIncomplete && now + RetryMilliseconds <= transitionUntil)
                    nextSceneCheck = now + RetryMilliseconds;
                return;
            }
            if (HasVerifiedProfile) return;
            if (matchingSince < 0 || matchingTopologyVersion != version) {
                matchingSince = now;
                matchingTopologyVersion = version;
            }
            if (now - matchingSince < StableMilliseconds) {
                nextSceneCheck = matchingSince + StableMilliseconds;
                return;
            }
            matchingSince = -1;
            Volatile.Write(ref verifiedTopologyVersion, version);
            ready = true;
        }
        private void RetainModeFailureDetails(DisplaySetupResult result)
        {
            if (failedDesktopMode == null) return;
            if (result.SceneReadIncomplete || VirtualModeAdaptation.SameRequirement(failedDesktopMode.Requirement, result.MissingDesktopMode))
                Diagnostics += "\r\n" + failedDesktopMode.Diagnostics + "\r\n" + modeFailure;
            else {
                failedDesktopMode = null;
                modeFailure = LastPreparationError = "";
            }
        }

        private void ExpireQuery(long id, int token, long version)
        {
            if (disposed || id != queryId || queryTimedOut || (!queryAwaiting && autoClock.Milliseconds-queryStarted<30000)) return;
            queryAwaiting = false; queryTimedOut = true; checking = false; ready = false; CanComplete = false;
            matchingSince = -1;
            if (queryDeadline != null) { queryDeadline.Dispose(); queryDeadline = null; }
            if (token != generation || version != TopologyVersion) {
                if (Changed != null) Changed();
                return;
            }
            Result = new DisplaySetupResult { Zh = "显示检查超过30秒，关屏保持暂停。原查询结束前不会重复启动。", En = "Display check timed out after 30 seconds; display off remains paused. Waiting for the original query.", Diagnostics = "read_only_query_timeout" };
            Diagnostics = Result.Diagnostics; settledGeneration = generation;
            RetainModeFailureDetails(Result);
            if (Changed != null) Changed();
        }
        internal bool Complete()
        {
            if (evidence is SettingsDisplayEvidenceStore || disposed || Preparing || WaitingForPreviousQuery || recoveryUnresolved || checking || !CanComplete || Result == null || autoClock.Milliseconds - queryStarted >= 30000) return false;
            string oldCompleted = completedProfile;
            completedProfile = Result.Profile;
            if (!SaveEvidence()) { completedProfile = oldCompleted; ready = false; return false; }
            Volatile.Write(ref verifiedTopologyVersion, TopologyVersion);
            ready = true;
            if (Changed != null) Changed();
            return true;
        }
        private async Task<bool> SaveEvidenceAsync()
        {
            var value=new DisplayEvidence {Observed=observedProfile,Checked=observedUtc.ToString("o",CultureInfo.InvariantCulture),Completed=completedProfile};
            int token=generation;bool previousChecking=checking;checking=true;
            try { await SaveEvidenceValueAsync(evidence,value);return !disposed && token==generation; }
            catch(Exception ex) {Diagnostics=ex.ToString();ready=false;return false;}
            finally {checking=previousChecking;}
        }
        private static Task SaveEvidenceValueAsync(IDisplayEvidenceStore store,DisplayEvidence value)
        {
            var real=store as SettingsDisplayEvidenceStore;
            if(real!=null)return real.SaveAsync(value);
            try {store.Save(value);return Task.FromResult(0);}catch(Exception ex){var failed=new TaskCompletionSource<bool>();failed.SetException(ex);return failed.Task;}
        }
        private bool SaveEvidence()
        {
            try {
                evidence.Save(new DisplayEvidence { Observed = observedProfile, Checked = observedUtc.ToString("o", CultureInfo.InvariantCulture), Completed = completedProfile }); return true;
            } catch (Exception ex) { Diagnostics = ex.ToString(); ready = false; return false; }
        }
        internal bool PrepareDesktopMode(Func<bool> admitted)
        { return PrepareDesktopMode(admitted, verify => new VirtualModeNative(verify)); }

        internal bool PrepareDesktopMode(Func<bool> admitted, Func<Action, IVirtualModePlatform> platform)
        {
            long version = TopologyVersion;
            var requirement = DesktopModeToPrepare;
            if (requirement == null || !admitted()) return false;

            Action beforeMutation = delegate {
                if (disposed || Volatile.Read(ref modeCancelled) != 0 || !admitted() || version != TopologyVersion)
                    throw new OperationCanceledException("显示场景已变化或准备已取消，请重新检查 / Display conditions changed or preparation was cancelled. Check again.");
            };
            return StartModePreparation(() => platform(beforeMutation), requirement, version);
        }

        internal bool PrepareDisplay() { return PrepareDisplay(delegate { return new VirtualModeNative(); }); }
        internal bool PrepareDisplay(Func<IVirtualModePlatform> platform)
        { return StartModePreparation(platform, null, 0); }

        private bool StartModePreparation(Func<IVirtualModePlatform> platform, VirtualModeRequirement desktopRequirement, long desktopVersion)
        {
            Task<bool> work = PrepareDisplayAsync(platform, desktopRequirement, desktopVersion);
            work.ContinueWith(delegate(Task<bool> done) {if(done.IsFaulted) OledPrototype.Program.Log("mode_prepare_dispatch_failed: "+done.Exception);},TaskScheduler.Default);
            return work.IsCompleted ? work.GetAwaiter().GetResult() : true;
        }

        private async Task<bool> PrepareDisplayAsync(Func<IVirtualModePlatform> platform, VirtualModeRequirement desktopRequirement, long desktopVersion)
        {
            bool desktopRepair = desktopRequirement != null;
            int token;
            lock (autoSync) {
                if (desktopRepair) {
                    if (!Object.ReferenceEquals(desktopRequirement, DesktopModeToPrepare) || desktopVersion != TopologyVersion) return false;
                } else if (!CanPrepareDisplay || (Result != null && Result.DesktopReadOnly)) return false;
                ready = false; CanComplete = false; modeFailure = ""; failedDesktopMode = null;
                if (!desktopRepair) observedProfile = completedProfile = "";
                token = ++generation; settledGeneration = -1;
                modeCancelled = 0; modeAdapting = true;
                WaitingForDesktopIdle = false;
                LastPreparationError = ""; LastAutoOutcome = null;
            }
            if(!desktopRepair && !await SaveEvidenceAsync()) {
                lock(autoSync) {modeAdapting=false;modeFailure=Diagnostics;}
                if(Changed!=null)Changed();return false;
            }
            string notificationFailure = "";
            try { if (Changed != null) Changed(); }
            catch (Exception ex) {
                // A presentation subscriber must not strand the gate before its
                // worker exists. Keep the error with this operation's diagnostics.
                notificationFailure = "\r\nmode_setup_notify_failed: " + ex;
                lock (autoSync) Diagnostics += notificationFailure;
            }
            Task.Run(delegate {
                return VirtualModeAdaptation.Run(platform(), () => disposed || Volatile.Read(ref modeCancelled) != 0 || generation != token, desktopRequirement);
            })
                .ContinueWith(delegate(Task<VirtualModeAdaptationResult> work) {
                    var result = work.IsFaulted ? new VirtualModeAdaptationResult { Error = work.Exception.GetBaseException().Message, Diagnostics = work.Exception.ToString() } : work.Result;
                    result.Diagnostics = notificationFailure + result.Diagnostics;
                    Action finish = delegate {
                        lock (autoSync) {
                            modeAdapting = false;
                            if (disposed) return;
                            ready = false; CanComplete = false; Result = null;
                            Diagnostics = result.Diagnostics; settledGeneration = generation;
                            bool completed = result.Success && Volatile.Read(ref modeCancelled) == 0 && generation == token;
                            if (desktopRepair) {
                                if (!completed) {
                                    result.Requirement = desktopRequirement;
                                    failedDesktopMode = result;
                                    modeFailure = LastPreparationError = String.IsNullOrEmpty(result.Error) ? "准备已取消。 / Preparation cancelled." : result.Error;
                                }
                                // The restart may emit its own topology notifications. Whatever
                                // the outcome, only fresh stable read-only checks can enable off.
                                ScheduleSceneTransition();
                                if (Changed != null) Changed();
                                return;
                            }
                            if (!completed) {
                                modeFailure = LastPreparationError = String.IsNullOrEmpty(result.Error) ? "适配已取消或显示状态变化，请重新准备 / Adaptation cancelled or display changed; prepare again." : result.Error;
                                Result = new DisplaySetupResult { Zh = modeFailure, En = modeFailure };
                                if (Changed != null) Changed(); return;
                            }
                            // Construct AutoSetupNative and PlanCheck only AFTER
                            // reload/readback. No pre-reload LUID snapshot exists.
                            if (!AutoPrepare(result.Requirement, result.Verify)) {
                                modeFailure = LastPreparationError = "未能开始受保护显示准备，请重新检查 / Could not start protected display preparation; check again.";
                                Result = new DisplaySetupResult { Zh = modeFailure, En = modeFailure };
                                if (Changed != null) Changed();
                            }
                        }
                    };
                    try { completionPost(finish); }
                    catch (Exception ex) {
                        lock (autoSync) { modeAdapting = false; ready = false; CanComplete = false; modeFailure = LastPreparationError = "完成通知失败 / Completion dispatch failed: " + ex.Message; Diagnostics += "\r\n" + result.Diagnostics + "\r\n" + ex; }
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return true;
        }
        internal bool AutoPrepare() { return AutoPrepare(null, null); }
        internal bool TryDetachManagedDisplay(DisplaySetupResult scene, Func<AutomaticPreparationAdmission> checkAdmission)
        {
            if (scene == null || !scene.ManagedDisplayActive || checkAdmission == null) return false;
            return AutoPrepare(null, null, scene, checkAdmission);
        }

        internal bool TryPrepareAutomatically(DisplaySetupResult scene, Func<AutomaticPreparationAdmission> checkAdmission)
        {
            if (scene == null || scene.MultiScreenTrial || checkAdmission == null) return false;
            return AutoPrepare(null, null, scene, checkAdmission);
        }

        private bool AutoPrepare(VirtualModeRequirement requirement, Action verifyMode,
            DisplaySetupResult automaticScene = null, Func<AutomaticPreparationAdmission> checkAutomaticAdmission = null)
        {
            AutoSetupAttempt current;
            DisplayEvidence previous;
            long expectedTopology;
            bool automatic = automaticScene != null;
            bool detach = automatic && automaticScene.ManagedDisplayActive;
            lock (autoSync) {
                if (detach ? (!sceneNotificationsAvailable || !CanRecheck || !ReferenceEquals(automaticScene, SettledScene)) : !CanPrepare) return false;
                expectedTopology = TopologyVersion;
                if (!detach && Result != null && Result.DesktopReadOnly) return false;
                if (automatic && !detach && (automaticScene.MultiScreenTrial || !CanPrepareDisplay || HasVerifiedProfile || !ReferenceEquals(automaticScene, SettledScene) ||
                    !AutomaticDisplayPreparation.CanUseScene(automaticScene))) return false;
                try { previous = detach ? null : evidence.Load(); }
                catch (Exception ex) { LastPreparationError = ex.Message; Diagnostics = ex.ToString(); return false; }
                current = new AutoSetupAttempt(generation, autoClock, autoScheduler);
                current.PreflightCancelled += delegate { EndPreflight(current); };
                attempt = current; workerOccupied = true; preparing = true; ready = false; CanComplete = false;
                preparationTopologyVersion = expectedTopology;
                WaitingForDesktopIdle = false;
                LastAutoOutcome = null;
                LastPreparationError = ""; Diagnostics = ""; failedWithVerifiedOriginal = false; unsupportedPreparation = false;
            }
            NotifyAuto(current);
            Task<AutoSetupOutcome> worker;
            try {
                current.StartDeadline();
                worker = Task.Run(delegate {
                AutoSetupOutcome outcome;
                try {
                    current.Check();
                    Action beforeFirstApply = null;
                    DisplayBackend.Snapshot automaticOriginal = null;
                    if (automatic) {
                        beforeFirstApply = delegate {
                            current.Check();
                            var admission = checkAutomaticAdmission();
                            if (admission == AutomaticPreparationAdmission.Blocked || expectedTopology != TopologyVersion)
                                throw new OperationCanceledException("Desktop activity or display configuration changed before automatic preparation.");
                            if (admission == AutomaticPreparationAdmission.WaitForIdle) throw new AutoSetupWaitForIdleException();
                        };
                        beforeFirstApply();
                    }
                    IAutoSetupPlatform native = detach ? new AutoSetupNative(true) : autoPlatform();
                    if (automatic) {
                        automaticOriginal = native.Capture();
                        var confirmed = readOnlyProbe();
                        if ((detach ? confirmed == null || !confirmed.ManagedDisplayActive : !AutomaticDisplayPreparation.CanUseScene(confirmed)) ||
                            !AutomaticDisplayPreparation.SameScene(automaticScene, confirmed))
                            throw new OperationCanceledException("Could not confirm the same display configuration for automatic preparation.");
                        DisplayBackend.VerifySwitchSnapshot(automaticOriginal, native.Capture(), true);
                        beforeFirstApply();
                    }
                    if (requirement != null) native = new ModeCheckedAutoSetup(native, requirement, verifyMode);
                    outcome = DisplayAutoSetup.Run(native, current, post,
                        delegate(DisplaySetupResult live, DisplaySetupResult final) {
                            if(!InvokeAutoUi(current,delegate {if(!AutoCurrent(current))throw new OperationCanceledException();},false))return false;
                            SaveEvidenceValueAsync(evidence,new DisplayEvidence {Observed=live.Profile,Checked=live.CheckedUtc.ToString("o",CultureInfo.InvariantCulture),Completed=final.Profile}).GetAwaiter().GetResult();
                            return true;
                        },
                        delegate { return InvokeAutoUi(current, delegate {
                            if (!AutoCurrent(current) || !current.TryCommit()) throw new OperationCanceledException();
                        }, false); },
                        delegate { if(!InvokeAutoUi(current,delegate{},true))return false;SaveEvidenceValueAsync(evidence,previous).GetAwaiter().GetResult();return true; },
                        beforeFirstApply, automaticOriginal);
                } catch (Exception ex) {
                    outcome = new AutoSetupOutcome { Error = ex.Message, Diagnostics = ex.ToString(), RecoveryUnresolved = current.Guarded,
                        GuardianStopConfirmation = Task.FromResult(!current.Guarded),
                        Zh = "准备未完成，关屏保持停用，请保留诊断记录。", En = "Preparation did not complete; display off remains disabled. Retain diagnostics." };
                    if (automatic && ex is OperationCanceledException && !current.Cancelled) outcome.DescribeAutomaticAdmissionChange(ex);
                }
                return outcome;
                });
            } catch (Exception ex) {
                current.Cancel(); current.Dispose();
                lock (autoSync) { workerOccupied = false; Diagnostics += "\r\nworker_dispatch_failed: " + ex; }
                NotifyAuto(current); return false;
            }
            // Release the slot only after the Task actually returns. Cancellation
            // does not abort a native query, nor permit a second blocked worker.
            worker.ContinueWith(delegate(Task<AutoSetupOutcome> task) {
                AutoSetupOutcome finished = task.Result;
                current.Dispose();
                PublishRecoveryStopConfirmation(current, finished);
                lock (autoSync) {
                    TrackMaintenance(finished.ArchiveConfirmation);
                    workerOccupied = false; LastAutoOutcome = finished;
                }
                try { completionPost(delegate { FinishAuto(current, finished, true, automatic); }); }
                catch (Exception ex) {
                    // No UI dispatcher is available. Recovery has already run;
                    // settle memory only, never publish ready or save settings.
                    finished.Diagnostics += "\r\nauto_setup_dispatch_failed: " + ex;
                    FinishAuto(current, finished, false, automatic);
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return true;
        }
        private void PublishRecoveryStopConfirmation(AutoSetupAttempt current, AutoSetupOutcome finished)
        {
            Task<bool> stopping = finished.GuardianStopConfirmation ?? Task.FromResult(false);
            finished.GuardianStopConfirmation = stopping;
            Action<Task<bool>> available = RecoveryStopConfirmationAvailable;
            Exception failure = null;
            if (available != null) foreach (Action<Task<bool>> subscriber in available.GetInvocationList()) {
                try { subscriber(stopping); }
                catch (Exception ex) { failure = failure == null ? ex : new AggregateException(failure, ex); }
            }
            if (failure == null) return;
            // An exception registering the shared barrier must not leave any
            // successful completion capable of enabling display off. Exit and
            // preflight cancellation still do not wait for the stop task.
            finished.Success = false; finished.RecoveryUnresolved = true;
            finished.Error = "恢复保护停止确认接线失败 / Recovery stop confirmation registration failed.";
            finished.Diagnostics += "\r\nrecovery_stop_registration_failed: " + failure;
            finished.Zh = "恢复保护停止确认接线失败，关屏保持停用。";
            finished.En = "Recovery stop confirmation registration failed; display off remains disabled.";
            lock (autoSync) {
                recoveryUnresolved = true; ready = false; CanComplete = false;
                if (!disposed && ReferenceEquals(attempt, current) && current.Generation == generation) {
                    LastPreparationError = finished.Error; Diagnostics = finished.Diagnostics;
                }
            }
        }
        private void EndPreflight(AutoSetupAttempt current)
        {
            lock (autoSync) {
                if (disposed || !ReferenceEquals(attempt, current) || !current.PreflightWasCancelled || !preparing) return;
                // This transition is independent of the blocked worker and of
                // UI dispatch. A guarded attempt can never enter this branch.
                preparing = false; ready = false; CanComplete = false; autoAttemptFailed = true;
                LastPreparationError = current.DeadlineExpired ? "准备超过安全时限 / Preparation exceeded its safety deadline." : "准备已取消 / Preparation cancelled.";
                Diagnostics = LastPreparationError;
                Result = new DisplaySetupResult { Zh = "准备已取消，关屏保持停用。", En = "Preparation cancelled; display off remains disabled." };
            }
            NotifyAuto(current);
        }
        private void NotifyAuto(AutoSetupAttempt current)
        {
            try { completionPost(delegate {
                lock (autoSync) {
                    if (!disposed && ReferenceEquals(attempt, current) && current.Generation == generation && Changed != null) Changed();
                }
            }); } catch (Exception ex) {
                lock (autoSync) {
                    if (!disposed && ReferenceEquals(attempt, current) && current.Generation == generation)
                        Diagnostics += "\r\nauto_setup_notify_failed: " + ex;
                }
            }
        }
        private void FinishAuto(AutoSetupAttempt current, AutoSetupOutcome finished, bool dispatched, bool automatic)
        {
            lock (autoSync) {
                if (!ReferenceEquals(attempt, current)) return;
                attempt = null;
                // Early cancellation has already settled UI state. Late query
                // results must not overwrite it or revive a new generation.
                if (current.PreflightWasCancelled) {
                    if (dispatched && !disposed && current.Generation == generation && Changed != null) Changed();
                    return;
                }
                preparing = false;
                if (!disposed) {
                    recoveryUnresolved = finished.RecoveryUnresolved;
                    if (current.Generation != generation) {
                        ready = false; CanComplete = false;
                        if (dispatched && Changed != null) Changed(); // lifecycle only; retain current-generation content
                        return;
                    }
                    settledGeneration = current.Generation;
                    settledTopologyVersion = preparationTopologyVersion;
                    WaitingForDesktopIdle = automatic && finished.DeferredByDesktopInput &&
                        dispatched && !current.Cancelled && !recoveryUnresolved;
                    failedWithVerifiedOriginal = !finished.Success && finished.OriginalVerified;
                    autoAttemptFailed = !finished.Success || !dispatched; unsupportedPreparation = finished.Unsupported;
                    Diagnostics = finished.Diagnostics; LastPreparationError = finished.Error ?? "";
                    ready = false; CanComplete = false;
                    if (finished.Success && finished.Detached) {
                        Result = null;
                        ScheduleSceneTransition();
                    } else if (finished.Success && dispatched && current.Generation == generation) {
                        Result = finished.Final; observedProfile = finished.Live.Profile; observedUtc = finished.Live.CheckedUtc;
                        completedProfile = finished.Final.Profile;
                        nextSceneCheck = matchingSince = -1;
                        Volatile.Write(ref verifiedTopologyVersion, preparationTopologyVersion);
                        ready = true;
                        if (preparationTopologyVersion != TopologyVersion) ScheduleSceneTransition();
                        CanComplete = HasVerifiedProfile;
                        Result.Zh = "准备完成，已启用。当前仅实体屏输出。";
                        Result.En = "Preparation complete and enabled. Only the physical display is active.";
                    } else {
                        Result = new DisplaySetupResult { Zh = finished.Zh ?? "显示状态已变化，关屏保持停用，请重新检查。",
                            En = finished.En ?? "Display state changed; display off remains disabled. Please recheck." };
                        if (automatic && !recoveryUnresolved && (WaitingForDesktopIdle || preparationTopologyVersion != TopologyVersion))
                            ScheduleSceneTransition();
                    }
                    if (dispatched && current.Generation == generation && Changed != null) Changed();
                }
            }
        }
        private bool AutoCurrent(AutoSetupAttempt current)
        { lock (autoSync) return !disposed && ReferenceEquals(attempt, current) && current.Generation == generation && !current.Cancelled; }
        private bool InvokeAutoUi(AutoSetupAttempt current, Action action, bool recovery)
        {
            var completion = new TaskCompletionSource<bool>();
            int claimed = 0;
            post(delegate {
                if (Interlocked.CompareExchange(ref claimed, 1, 0) != 0) return;
                try { lock (autoSync) { if (!recovery && !AutoCurrent(current)) throw new OperationCanceledException(); action(); } completion.TrySetResult(true); }
                catch (Exception ex) { completion.TrySetException(ex); }
            });
            while (!completion.Task.Wait(100)) {
                if ((!recovery && current.Cancelled) || current.ElapsedMilliseconds > (recovery ? 42000 : 30000)) {
                    // Expire a queued callback. An executing settings write must finish
                    // before recovery/rollback; watchdog is the independent upper bound.
                    if (Interlocked.CompareExchange(ref claimed, 2, 0) == 0) return false;
                }
            }
            return completion.Task.GetAwaiter().GetResult();
        }
        internal void CancelPreparation()
        {
            if (modeAdapting) Interlocked.Exchange(ref modeCancelled, 1);
            AutoSetupAttempt current; lock (autoSync) current = attempt;
            if (current != null) {
                current.Cancel();
                // A deadline callback may already have won cancellation but not
                // yet acquired autoSync. Synchronous exit must still settle now.
                if (current.PreflightWasCancelled) EndPreflight(current);
            }
        }
        public void Dispose()
        {
            CancelPreparation();
            lock (autoSync) { disposed = true; ready = false; ++generation; }
            if (queryDeadline != null) { queryDeadline.Dispose(); queryDeadline = null; }
            queryWorker.Dispose();
            // Do not wait for, stop the clock of, or dispose state still read by
            // the worker. Its completion owns disposal of the deadline timer.
        }
    }

    internal sealed class DisplayEvidence
    {
        internal string Observed, Checked, Completed;
    }
    internal interface IDisplayEvidenceStore
    {
        DisplayEvidence Load();
        void Save(DisplayEvidence value);
    }
    internal sealed class SettingsDisplayEvidenceStore : IDisplayEvidenceStore
    {
        public DisplayEvidence Load()
        {
            return new DisplayEvidence { Observed = Settings.Default.DisplayProfile,
                Checked = Settings.Default.DisplayProfileCheckedUtc, Completed = Settings.Default.CompletedDisplayProfile };
        }
        private static void Assign(DisplayEvidence value)
        {
            Settings.Default.DisplayProfile = value.Observed;
            Settings.Default.DisplayProfileCheckedUtc = value.Checked;
            Settings.Default.CompletedDisplayProfile = value.Completed;
        }
        public void Save(DisplayEvidence value) { SaveAsync(value).GetAwaiter().GetResult(); }
        internal Task SaveAsync(DisplayEvidence value)
        {return SerializedSettingsWriter.Default.UpdateAsync(delegate {Assign(value);});}

    }
    internal interface IAutoSetupClock { long Milliseconds { get; } }
    internal interface IAutoSetupScheduler { IDisposable Schedule(Action callback, int milliseconds); }
    internal sealed class AutoSetupClock : IAutoSetupClock
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        public long Milliseconds { get { return clock.ElapsedMilliseconds; } }
    }
    internal sealed class AutoSetupScheduler : IAutoSetupScheduler
    {
        public IDisposable Schedule(Action callback, int milliseconds)
        { return new Timer(delegate { callback(); }, null, milliseconds, Timeout.Infinite); }
    }
    internal sealed class AutoSetupAttempt : IDisposable
    {
        private readonly object sync = new object();
        private readonly IAutoSetupClock clock;
        private readonly IAutoSetupScheduler scheduler;
        private readonly long started;
        private IDisposable deadline;
        private bool cancelled, committed, guarded, preflightCancelled, expired, deadlineStarted, disposed;
        internal event Action PreflightCancelled;
        internal readonly int Generation;
        internal AutoSetupAttempt(int generation) : this(generation, new AutoSetupClock(), new AutoSetupScheduler()) { }
        internal AutoSetupAttempt(int generation, IAutoSetupClock clock, IAutoSetupScheduler scheduler)
        { Generation = generation; this.clock = clock; this.scheduler = scheduler; started = clock.Milliseconds; }
        internal long ElapsedMilliseconds { get { return clock.Milliseconds - started; } }
        internal bool Cancelled { get { lock (sync) return cancelled; } }
        internal bool Guarded { get { lock (sync) return guarded; } }
        internal bool PreflightWasCancelled { get { lock (sync) return preflightCancelled; } }
        internal bool DeadlineExpired { get { lock (sync) return expired; } }
        internal void StartDeadline()
        {
            lock (sync) { if (deadlineStarted || disposed) return; deadlineStarted = true; }
            IDisposable scheduled = scheduler.Schedule(OnDeadline, (int)Math.Max(0, 30000 - ElapsedMilliseconds));
            lock (sync) { if (disposed) scheduled.Dispose(); else deadline = scheduled; }
        }
        private void OnDeadline()
        {
            // The clock is authoritative, even if a scheduler wakes early.
            long remaining = 30000 - ElapsedMilliseconds;
            if (remaining > 0) {
                lock (sync) {
                    if (disposed || committed || cancelled) return;
                    if (deadline != null) deadline.Dispose();
                    deadline = scheduler.Schedule(OnDeadline, (int)remaining);
                }
                return;
            }
            CancelCore(true);
        }
        internal void Cancel() { CancelCore(false); }
        private void CancelCore(bool timeout)
        {
            Action notify = null;
            lock (sync) {
                if (committed || cancelled) return;
                expired = timeout; cancelled = true;
                if (!guarded) { preflightCancelled = true; notify = PreflightCancelled; }
            }
            if (notify != null) notify();
        }
        internal bool TryEnterGuarded()
        {
            lock (sync) {
                if (!cancelled && ElapsedMilliseconds < 30000) { guarded = true; return true; }
            }
            CancelCore(ElapsedMilliseconds >= 30000); return false;
        }
        internal bool TryCommit() { lock (sync) { if (cancelled || ElapsedMilliseconds >= 30000) return false; committed = true; return true; } }
        internal void Check()
        {
            if (ElapsedMilliseconds >= 30000) CancelCore(true);
            if (DeadlineExpired) throw new TimeoutException("准备超过安全时限 / Preparation exceeded its safety deadline.");
            if (Cancelled) throw new OperationCanceledException("准备已取消 / Preparation cancelled.");
        }
        public void Dispose() { lock (sync) { disposed = true; if (deadline != null) deadline.Dispose(); } }
    }
    internal sealed class AutoSetupPlan
    {
        internal DisplayBackend.Snapshot Original, Extended, PhysicalOnly;
        internal DisplayBackend.Plan VirtualOnly;
        internal string Summary;
    }
    internal sealed class AutoSetupOutcome
    {
        internal bool Success, RecoveryUnresolved, OriginalVerified, Unsupported, Detached;
        internal bool DeferredByDesktopInput;
        internal DisplaySetupResult Live, Final;
        internal string Zh, En, Error, Diagnostics;
        internal string RecoveryPath;
        internal bool SafeToArchive;
        internal Task<bool> GuardianStopConfirmation = Task.FromResult(true);
        internal Task<bool> ArchiveConfirmation = Task.FromResult(false);
        internal void DescribeAutomaticAdmissionChange(Exception error)
        {
            DeferredByDesktopInput = error is AutoSetupWaitForIdleException;
            Zh = DeferredByDesktopInput ? "正在等待桌面再次空闲，关屏保持暂停。" :
                "准备前检测到桌面或显示配置变化。关屏仍暂停，可重新检查或点「一键准备」。";
            En = DeferredByDesktopInput ? "Waiting for the desktop to become idle again. Display off stays paused." :
                "The desktop or display setup changed before preparation. Display off stays paused. Check again or choose Prepare.";
        }
    }
    internal interface IAutoSetupGuardian
    {
        bool IsAlive { get; }
        void Arm();
        void MarkApply(bool physicalOnly);
        void Pulse();
        void Stop();
        Task<bool> StopAsync();
        void Relinquish();
    }
    internal sealed class AutoSetupUnsupportedException : InvalidOperationException
    {
        internal bool ModeMissing { get; private set; }
        internal AutoSetupUnsupportedException(string message) : base(message) { }
        internal AutoSetupUnsupportedException(string message, Exception inner) : base(message, inner) { }
        internal AutoSetupUnsupportedException(string message, bool modeMissing) : base(message) { ModeMissing = modeMissing; }
    }
    internal interface IAutoSetupPlatform
    {
        AutoSetupPlan PlanCheck();
        DisplayBackend.Snapshot Capture();
        void Validate(DisplayBackend.Snapshot snapshot);
        void Apply(DisplayBackend.Snapshot expected, DisplayBackend.Snapshot desired, Action beforeApply);
        DisplaySetupResult Probe();
        string SaveRecovery(AutoSetupPlan plan);
        IAutoSetupGuardian StartGuardian(string path);
        // A null path is a successful summary for the bounded log, not a sidecar.
        void Record(string path, string detail);
    }
    // Optional, fakeable completion hook. Own the token at creation time; never
    // reconstruct ownership from the string path returned by SaveRecovery.
    internal interface IAutoSetupRecoveryCompletion
    {
        Task<bool> CompleteRecoveryAsync(Task<bool> guardianStopped, bool safeToArchive);
    }

    // No UI, hooks, power API or virtual-only APPLY. The only production APPLYs
    // are extended, physical-only, and the retained original recovery snapshot.
    internal static class DisplayAutoSetup
    {
        internal static AutoSetupOutcome Run(IAutoSetupPlatform platform, AutoSetupAttempt attempt,
            Action<Action> post, Func<DisplaySetupResult, DisplaySetupResult, bool> save,
            Func<bool> commit, Func<bool> rollback, Action beforeFirstApply = null,
            DisplayBackend.Snapshot automaticOriginal = null)
        {
            var outcome = new AutoSetupOutcome();
            AutoSetupPlan plan = null;
            IAutoSetupGuardian guardian = null;
            Timer heartbeat = null;
            object guardLock = new object();
            bool closed = false, applied = false, physicalApplyStarted = false, saved = false, restored = false;
            int pulseQueued = 0;
            string recoveryPath = null;
            try {
                attempt.StartDeadline();
                attempt.Check(); plan = platform.PlanCheck(); attempt.Check();
                if (automaticOriginal != null) DisplayBackend.VerifySwitchSnapshot(automaticOriginal, plan.Original, true);
                DisplayBackend.VerifySwitchSnapshot(plan.Original, platform.Capture(), true);
                attempt.Check();
                if (beforeFirstApply != null) beforeFirstApply();
                recoveryPath = platform.SaveRecovery(plan);
                // This atomic transition races cancellation/deadline. Only its
                // winner may start the guardian and proceed towards Arm/APPLY.
                if (!attempt.TryEnterGuarded()) attempt.Check();
                // Unknown startup failures provide no child-exit proof. A typed
                // failure carries the exact stop task even without a guardian.
                outcome.GuardianStopConfirmation = Task.FromResult(false);
                try { guardian = platform.StartGuardian(recoveryPath); } // Constructor waits for ready on worker.
                catch (GuardianStartException start) {
                    outcome.GuardianStopConfirmation = start.StopConfirmation ?? Task.FromResult(false);
                    throw;
                }
                heartbeat = new Timer(delegate {
                    if (Interlocked.CompareExchange(ref pulseQueued, 1, 0) != 0) return;
                    try { post(delegate {
                        try { lock (guardLock) { if (!closed && guardian != null) guardian.Pulse(); } }
                        finally { Interlocked.Exchange(ref pulseQueued, 0); }
                    }); } catch { Interlocked.Exchange(ref pulseQueued, 0); }
                }, null, 500, 500);
                attempt.Check();
                if (!guardian.IsAlive) throw new InvalidOperationException("恢复保护不可用 / Recovery guardian unavailable.");
                guardian.Arm(); // ready -> arm -> validate/recheck -> first APPLY.
                attempt.Check();
                RequireGuardian(guardian);
                if (plan.Extended == null) {
                    platform.Apply(plan.Original, plan.PhysicalOnly, delegate {
                        attempt.Check(); RequireGuardian(guardian);
                        if (beforeFirstApply != null) beforeFirstApply();
                        guardian.MarkApply(true);
                        applied = physicalApplyStarted = true;
                    });
                    DisplayBackend.VerifySwitchSnapshot(plan.PhysicalOnly, platform.Capture(), true);
                    attempt.Check(); RequireGuardian(guardian);
                    if (!commit()) throw new OperationCanceledException("Desktop transition was cancelled.");
                    outcome.Success = outcome.Detached = true;
                    outcome.Diagnostics = "managed_virtual_output_detached; physical_desktop_verified";
                    return outcome;
                }
                platform.Apply(plan.Original, plan.Extended, delegate {
                    attempt.Check(); RequireGuardian(guardian);
                    if (!applied) {
                        if (beforeFirstApply != null) beforeFirstApply();
                        guardian.MarkApply(false);
                        applied = true;
                    }
                });
                var extended = platform.Capture(); DisplayAutoCcd.VerifyExtended(plan, extended);
                attempt.Check(); RequireGuardian(guardian);
                outcome.Live = ReadSettledProof(delegate { return ReadProof(platform); },
                    delegate(DisplaySetupResult r) { return r != null && r.MatchingLive && !String.IsNullOrEmpty(r.Profile); },
                    delegate { attempt.Check(); RequireGuardian(guardian); }, delegate { return attempt.ElapsedMilliseconds; },
                    delegate(int delay) { Thread.Sleep(delay); }, delegate(DisplaySetupResult value) { outcome.Live = value; });
                if (!outcome.Live.MatchingLive || String.IsNullOrEmpty(outcome.Live.Profile))
                    throw new AutoSetupUnsupportedException("不支持此配置：未能核实虚拟屏独立且一致的分辨率和缩放；不会降低实体屏模式。 / Unsupported: independent virtual resolution and DPI could not be verified; physical mode is unchanged.");
                DisplayAutoCcd.VerifyExtended(plan, platform.Capture());
                attempt.Check(); RequireGuardian(guardian);
                platform.Apply(extended, plan.PhysicalOnly, delegate {
                    attempt.Check(); RequireGuardian(guardian);
                    guardian.MarkApply(true);
                    physicalApplyStarted = true;
                });
                DisplayBackend.VerifySwitchSnapshot(plan.PhysicalOnly, platform.Capture(), true);
                attempt.Check(); RequireGuardian(guardian);
                outcome.Final = ReadSettledProof(delegate { return ReadProof(platform); },
                    delegate(DisplaySetupResult r) { return DisplayReadinessPolicy.CanComplete(r, outcome.Live.Profile, outcome.Live.CheckedUtc, DateTime.UtcNow); },
                    delegate { attempt.Check(); RequireGuardian(guardian); }, delegate { return attempt.ElapsedMilliseconds; },
                    delegate(int delay) { Thread.Sleep(delay); }, delegate(DisplaySetupResult value) { outcome.Final = value; });
                if (!DisplayReadinessPolicy.CanComplete(outcome.Final, outcome.Live.Profile, outcome.Live.CheckedUtc, DateTime.UtcNow))
                    throw new AutoSetupUnsupportedException("不支持此配置：仅实体屏下的严格兼容校验或配置身份不一致 / Unsupported: strict physical-only compatibility or profile identity did not match.");
                DisplayBackend.VerifySwitchSnapshot(plan.PhysicalOnly, platform.Capture(), true);
                attempt.Check(); RequireGuardian(guardian);
                // Save is on the UI thread while guardian is still armed.
                // Failure restores the layout before waiting for UI rollback.
                saved = true;
                if (!save(outcome.Live, outcome.Final)) throw new OperationCanceledException("设置提交已取消 / Settings submission cancelled.");
                attempt.Check(); RequireGuardian(guardian);
                DisplayBackend.VerifySwitchSnapshot(plan.PhysicalOnly, platform.Capture(), true);
                if (!commit()) throw new OperationCanceledException("准备提交已取消 / Preparation commit cancelled.");
                outcome.Success = true;
                outcome.Diagnostics = "strict_extend_and_physical_only_verified; real_MatchingLive; UI_settings_committed; recovery=" + recoveryPath;
            } catch (Exception ex) {
                outcome.Error = ex.Message; outcome.Diagnostics = ex.ToString();
                outcome.Unsupported = ex is AutoSetupUnsupportedException;
                bool settingsRestored = true;
                try {
                    if (applied && plan != null) {
                        var current = platform.Capture();
                        try { DisplayBackend.VerifySwitchSnapshot(plan.Original, current, true); restored = true; }
                        catch {
                            DisplayAutoCcd.CheckRecoveryScope(plan, current, physicalApplyStarted);
                            // Apply rechecks current twice, including after strict VALIDATE.
                            platform.Apply(current, plan.Original, delegate {
                                if (attempt.ElapsedMilliseconds >= 42000) throw new TimeoutException("Local recovery deadline exceeded; guardian retains ownership.");
                            });
                            DisplayBackend.VerifySwitchSnapshot(plan.Original, platform.Capture(), true); restored = true;
                        }
                    }
                } catch (Exception recovery) { outcome.Diagnostics += "\r\noriginal_recovery_failed: " + recovery; }
                if (saved) {
                    try { if (!rollback()) throw new InvalidOperationException("设置回退回调未完成 / Settings rollback callback did not complete."); }
                    catch (Exception error) { settingsRestored = false; outcome.Diagnostics += "\r\nsettings_rollback_failed: " + error; }
                }
                outcome.RecoveryUnresolved = applied && !restored;
                outcome.OriginalVerified = restored;
                if (outcome.RecoveryUnresolved) {
                    outcome.Zh = "准备未完成，关屏保持停用。原布局尚未核实恢复，已保留恢复材料，独立保护将接管。";
                    outcome.En = "Preparation failed; display off remains disabled. Original layout recovery is unverified. Recovery evidence is retained and the independent guardian will take over.";
                } else if (restored) {
                    outcome.Zh = "准备未完成，已严格回读确认原布局。关屏保持停用。";
                    outcome.En = "Preparation did not complete. The original layout has been strictly verified; display off remains disabled.";
                } else {
                    outcome.Zh = "此配置暂不支持自动准备，未执行显示切换；关屏保持停用。";
                    outcome.En = "Automatic preparation is unsupported for this configuration. No display switch was applied; display off remains disabled.";
                }
                if (!applied && beforeFirstApply != null) {
                    var unsupported = ex as AutoSetupUnsupportedException;
                    if (plan != null && plan.Extended == null && !(ex is OperationCanceledException)) {
                        outcome.Zh = "虚拟屏摘除未通过严格核验，关屏保持暂停。";
                        outcome.En = "Virtual display removal failed strict validation. Screen-off stays paused.";
                    } else if (unsupported != null && unsupported.ModeMissing) {
                        outcome.Zh = "虚拟屏缺少匹配分辨率。请点「一键准备」确认补充模式；关屏保持暂停。";
                        outcome.En = "The virtual display needs a matching resolution. Choose Prepare to confirm adding it. Display off stays paused.";
                    } else if (ex is OperationCanceledException && !attempt.Cancelled) {
                        outcome.DescribeAutomaticAdmissionChange(ex);
                    }
                }
                if (!settingsRestored) { outcome.Zh += " 设置回退未确认，请保留诊断记录。"; outcome.En += " Settings rollback is unverified; retain diagnostics."; }
                if (outcome.Live != null && !outcome.Live.MatchingLive) {
                    string measured = MeasurementSummary(outcome.Live, false);
                    string measuredEn = MeasurementSummary(outcome.Live, true);
                    outcome.Zh += "\r\n" + measured + "\r\n请在显示设置中匹配虚拟屏分辨率和缩放，再重新准备。";
                    outcome.En += "\r\n" + measuredEn + "\r\nMatch the virtual display resolution and scale to the physical display in Windows Display Settings, then prepare again. Every attempt measures the current setup.";
                }
                if (outcome.Live == null && ex is AutoSetupUnsupportedException && ex.Message.IndexOf("DPI", StringComparison.OrdinalIgnoreCase) >= 0) {
                    outcome.Zh += " 虚拟屏缩放未通过实测匹配。请查看诊断或在 Windows 显示设置中核对后重新准备。";
                    outcome.En += " Virtual DPI matching was not verified. See diagnostics or check Windows Display Settings, then prepare again.";
                }
                // Native error details belong only in Diagnostics, not the main UI.
            } finally {
                if (heartbeat != null) heartbeat.Dispose();
                lock (guardLock) {
                    closed = true;
                    if (guardian != null) {
                        if (!applied || restored || outcome.Success) {
                            try { outcome.GuardianStopConfirmation = guardian.StopAsync(); }
                            catch (Exception ex) { outcome.GuardianStopConfirmation = Task.FromResult(false); outcome.Diagnostics += "\r\nguardian_stop_failed: " + ex; }
                        }
                        else { outcome.GuardianStopConfirmation = Task.FromResult(false); guardian.Relinquish(); } // Do not disarm an unverified recovery.
                    }
                }
                outcome.Diagnostics += "\r\n" + (plan == null ? "preflight_incomplete" : plan.Summary) + "\r\nrecovery=" + recoveryPath;
                if (outcome.Live != null) outcome.Diagnostics += "\r\nextended_readback=" + MeasurementSummary(outcome.Live, true) + "\r\n" + outcome.Live.Diagnostics;
                if (outcome.Final != null) outcome.Diagnostics += "\r\nfinal_readback=" + outcome.Final.Diagnostics;
                outcome.RecoveryPath = recoveryPath;
                outcome.SafeToArchive = !applied || restored || outcome.Success;
                // Integration cleanup belongs here or in the caller: archive
                // only safe outcomes AND confirmed guardian exit. Never delete
                // evidence for a relinquished or unconfirmed guardian.
                if (recoveryPath != null) {
                    try { platform.Record(outcome.Success ? null : recoveryPath, outcome.Diagnostics); }
                    catch (Exception ex) { outcome.Diagnostics += "\r\nevidence_record_failed: " + ex; }
                }
                var completion = platform as IAutoSetupRecoveryCompletion;
                if (completion != null) {
                    try { outcome.ArchiveConfirmation = completion.CompleteRecoveryAsync(outcome.GuardianStopConfirmation, outcome.SafeToArchive); }
                    catch (Exception ex) { outcome.Diagnostics += "\r\nsnapshot_completion_failed: " + ex; }
                }
            }
            return outcome;
        }
        private static void RequireGuardian(IAutoSetupGuardian guardian)
        { if (!guardian.IsAlive) throw new InvalidOperationException("恢复保护已退出 / Recovery guardian exited."); }
        private static DisplaySetupResult ReadProof(IAutoSetupPlatform platform)
        {
            try { return platform.Probe(); }
            catch (Exception ex) { throw new AutoSetupUnsupportedException("此配置无法自动取得可靠显示读数 / Reliable automatic display measurement is unsupported for this setup.", ex); }
        }
        // SetDisplayConfig returning is not a guarantee that monitor/DPI
        // enumeration has settled. Re-read only; never re-APPLY, infer DPI or
        // extend the outer 30s cancellation/recovery contract. Fake time in tests.
        internal static DisplaySetupResult ReadSettledProof(Func<DisplaySetupResult> probe, Func<DisplaySetupResult,bool> accepts,
            Action check, Func<long> milliseconds, Action<int> wait, Action<DisplaySetupResult> observed = null)
        {
            long started = milliseconds(); DisplaySetupResult last = null; Exception failure = null;
            string acceptedProfile = null;
            for (int n = 0; n < 21; n++) {
                check();
                if (milliseconds() - started >= 3000) break;
                try {
                    var result = probe();
                    // Keep actual measurements even when cancellation, a slow
                    // native call or a later enumeration error rejects the proof.
                    if (result != null) { last = result; if (observed != null) observed(result); }
                    check(); failure = null;
                    if (milliseconds() - started > 3000) break;
                    if (result != null && accepts(result)) {
                        if (acceptedProfile == result.Profile) return result;
                        acceptedProfile = result.Profile;
                    } else acceptedProfile = null;
                } catch (AutoSetupUnsupportedException ex) { failure = ex; acceptedProfile = null; }
                if (milliseconds() - started >= 3000 || n == 20) break;
                wait((int)Math.Max(0,Math.Min(150,3000 - (milliseconds() - started))));
            }
            check();
            if (failure != null) throw failure;
            if (last == null) throw new AutoSetupUnsupportedException("稳定校验未取得可用显示读数，请重试 / No usable display measurements arrived within the settling budget; retry.");
            if (last != null && accepts(last)) throw new AutoSetupUnsupportedException("显示读数尚未稳定，请重试 / Display measurements did not settle; retry.");
            return last;
        }
        internal static string MeasurementSummary(DisplaySetupResult result, bool english)
        {
            if (result == null || result.PhysicalDpi == 0 || result.VirtualDpi == 0)
                return english ? "Independent virtual display measurements are not available yet." : "尚未取得虚拟屏的可靠独立读数。";
            return (english ? "Physical: " : "实体屏：") + result.PhysicalWidth + " × " + result.PhysicalHeight + " / " +
                (result.PhysicalDpi * 100.0 / 96).ToString("0.#",CultureInfo.InvariantCulture) + "%" +
                (english ? "; virtual: " : "；虚拟屏：") + result.VirtualWidth + " × " + result.VirtualHeight + " / " +
                (result.VirtualDpi * 100.0 / 96).ToString("0.#",CultureInfo.InvariantCulture) + "%";
        }
    }

    // Pure CCD assembly. Keep original mode arrays intact so physical source,
    // target timing and optional desktop-image indices retain their exact meaning.
    // Only the new virtual source index is allocated; its target/desktop halves
    // are INVALID for strict Windows mode selection (never ALLOW_CHANGES).
    internal static class DisplayAutoCcd
    {
        internal static AutoSetupPlan Build(DisplayBackend.Snapshot original, DisplayBackend.Plan virtualOnly)
        {
            DisplayBackend.ValidateSnapshot(original);
            if (virtualOnly == null || virtualOnly.Paths == null || virtualOnly.Paths.Length != 1 ||
                virtualOnly.Modes == null || virtualOnly.Modes.Length != 1 || virtualOnly.AllowModeChanges)
                throw new InvalidOperationException("虚拟计划不完整或放宽模式 / Invalid or flexible virtual plan.");
            int real = -1;
            for (int i = 0; i < original.Paths.Length; i++) {
                if (DisplayBackend.IsPhysical(original.Paths[i].Target.Technology, original.AdapterPaths[i])) real = i;
                else if (!SameRoute(original.Paths[i], virtualOnly.Paths[0]) ||
                    !SameText(original.DevicePaths[i], virtualOnly.DevicePath) || !SameText(original.AdapterPaths[i], virtualOnly.AdapterPath))
                    throw new InvalidOperationException("原布局含其他输出 / Original layout contains another output.");
            }
            if (real < 0) throw new InvalidOperationException("实体屏未启用 / Physical display is not active.");
            var physical = Single(original, real);
            var physicalPath = physical.Paths[0];
            var virtualPath = virtualOnly.Paths[0];
            if ((physicalPath.Flags & 1) == 0 || SameTarget(physicalPath, virtualPath) ||
                (SameLuid(physicalPath.Source.Adapter, virtualPath.Source.Adapter) && physicalPath.Source.Id == virtualPath.Source.Id))
                throw new InvalidOperationException("无法构造独立显示源 / Independent display sources unavailable.");
            var source = Source(physical, physicalPath);
            long right = (long)source.X + source.Width;
            if (right > Int32.MaxValue || right < Int32.MinValue || original.Modes.Length >= DisplayBackend.MaxModes)
                throw new InvalidOperationException("显示坐标或模式数量超限 / Display coordinates or mode count exceed limits.");
            var virtualSource = source; virtualSource.X = (int)right;
            var modes = new DisplayBackend.ModeInfo[original.Modes.Length + 1];
            Array.Copy(original.Modes, modes, original.Modes.Length);
            uint index = (uint)original.Modes.Length;
            virtualPath.Flags = (virtualPath.Flags & DisplayBackend.VirtualMode) | DisplayBackend.Active;
            virtualPath.Source.ModeIndex = (virtualPath.Flags & DisplayBackend.VirtualMode) != 0 ? (index << 16) | 0xffffU : index;
            virtualPath.Source.Status = 0;
            virtualPath.Target.ModeIndex = DisplayBackend.Invalid;
            modes[index] = new DisplayBackend.ModeInfo { InfoType = 1, Adapter = virtualPath.Source.Adapter,
                Id = virtualPath.Source.Id, Source = virtualSource };
            var extended = new DisplayBackend.Snapshot {
                Paths = new DisplayBackend.PathInfo[] { physicalPath, virtualPath }, Modes = modes,
                DevicePaths = new string[] { physical.DevicePaths[0], virtualOnly.DevicePath },
                AdapterPaths = new string[] { physical.AdapterPaths[0], virtualOnly.AdapterPath } };
            return new AutoSetupPlan { Original = original, PhysicalOnly = physical, Extended = extended, VirtualOnly = virtualOnly,
                Summary = "physical=" + source.Width + "x" + source.Height + "@(" + source.X + "," + source.Y + "); rotation=" + physicalPath.Target.Rotation +
                    "; refresh=" + physicalPath.Target.Refresh.Numerator + "/" + physicalPath.Target.Refresh.Denominator +
                    "; virtual_right=(" + virtualSource.X + "," + virtualSource.Y + "); physical_active_in_all_APPLYs=true; flags=USE_SUPPLIED|VIRTUAL_AWARE, no_ALLOW_CHANGES, no_database_write" };
        }
        internal static DisplayBackend.Snapshot Single(DisplayBackend.Snapshot value, int index)
        {
            return new DisplayBackend.Snapshot { Paths = new DisplayBackend.PathInfo[] { value.Paths[index] },
                Modes = (DisplayBackend.ModeInfo[])value.Modes.Clone(), DevicePaths = new string[] { value.DevicePaths[index] },
                AdapterPaths = new string[] { value.AdapterPaths[index] } };
        }
        internal static DisplayBackend.SourceMode Source(DisplayBackend.Snapshot value, DisplayBackend.PathInfo path)
        {
            uint index = DisplayBackend.SourceIndex(path);
            if (index >= value.Modes.Length || value.Modes[index].InfoType != 1 || value.Modes[index].Id != path.Source.Id ||
                !SameLuid(value.Modes[index].Adapter, path.Source.Adapter)) throw new InvalidOperationException("显示源索引错误 / Invalid source mode index.");
            return value.Modes[index].Source;
        }
        internal static void VerifyExtended(AutoSetupPlan plan, DisplayBackend.Snapshot actual)
        {
            DisplayBackend.ValidateSnapshot(actual);
            if (actual.Paths.Length != 2) throw new InvalidOperationException("未回读到独立扩展 / Independent extended layout not verified.");
            int real = -1, virtualIndex = -1;
            for (int i = 0; i < actual.Paths.Length; i++) {
                if (SameRoute(actual.Paths[i], plan.PhysicalOnly.Paths[0]) && SameText(actual.DevicePaths[i], plan.PhysicalOnly.DevicePaths[0]) &&
                    SameText(actual.AdapterPaths[i], plan.PhysicalOnly.AdapterPaths[0])) real = i;
                if (SameRoute(actual.Paths[i], plan.Extended.Paths[1]) && SameText(actual.DevicePaths[i], plan.VirtualOnly.DevicePath) &&
                    SameText(actual.AdapterPaths[i], plan.VirtualOnly.AdapterPath)) virtualIndex = i;
            }
            if (real < 0 || virtualIndex < 0 || real == virtualIndex) throw new InvalidOperationException("扩展路径身份改变 / Extended path identity changed.");
            DisplayBackend.VerifySwitchSnapshot(plan.PhysicalOnly, Single(actual, real), true);
            var wanted = Source(plan.Extended, plan.Extended.Paths[1]);
            var got = Source(actual, actual.Paths[virtualIndex]);
            if (wanted.Width != got.Width || wanted.Height != got.Height || wanted.X != got.X || wanted.Y != got.Y || wanted.PixelFormat != got.PixelFormat ||
                actual.Paths[virtualIndex].Target.Technology != plan.Extended.Paths[1].Target.Technology ||
                actual.Paths[virtualIndex].Target.Rotation != plan.Extended.Paths[1].Target.Rotation ||
                actual.Paths[virtualIndex].Target.Scaling != plan.Extended.Paths[1].Target.Scaling)
                throw new InvalidOperationException("虚拟屏未精确扩展至实体屏右侧 / Virtual display was not extended exactly to the physical display's right.");
        }
        internal static void CheckRecoveryScope(AutoSetupPlan plan, DisplayBackend.Snapshot current, bool physicalApplyStarted)
        {
            if (plan.Extended == null) {
                DisplayBackend.VerifyDesktopDetachRecoveryScope(plan.Original, plan.PhysicalOnly, current);
                return;
            }
            if (physicalApplyStarted) {
                try { DisplayBackend.VerifySwitchSnapshot(plan.PhysicalOnly, current, true); return; } catch (InvalidOperationException) { }
            }
            // Refuse to overwrite third-party outputs, physical mode changes, or
            // a virtual layout that cannot be attributed to this transaction.
            VerifyExtended(plan, current);
        }
        internal static bool SameText(string a, string b) { return String.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        internal static bool SameLuid(DisplayBackend.Luid a, DisplayBackend.Luid b) { return a.Low == b.Low && a.High == b.High; }
        internal static bool SameTarget(DisplayBackend.PathInfo a, DisplayBackend.PathInfo b)
        { return SameLuid(a.Target.Adapter, b.Target.Adapter) && a.Target.Id == b.Target.Id; }
        internal static bool SameRoute(DisplayBackend.PathInfo a, DisplayBackend.PathInfo b)
        { return SameTarget(a, b) && SameLuid(a.Source.Adapter, b.Source.Adapter) && a.Source.Id == b.Source.Id; }
    }

    // This wrapper owns only a newly created preparation guardian. On failed
    // recovery it deliberately leaves the existing watchdog armed, with heartbeat
    // disabled. That watchdog owns the last-resort recovery and parent termination.
    internal sealed class AutoSetupGuardian : IAutoSetupGuardian
    {
        private readonly Guardian guardian;
        internal AutoSetupGuardian(string path, bool detach)
        { guardian = new Guardian(path, 45, preparation: !detach, desktopDetach: detach); }
        public bool IsAlive { get { return guardian.IsAlive; } }
        public void Arm() { guardian.Arm(); }
        public void MarkApply(bool physicalOnly) { guardian.MarkPreparationApply(physicalOnly); }
        public void Pulse() { guardian.Pulse(); }
        public void Stop() { try { guardian.Stop(); } catch (Exception ex) { OledPrototype.Program.Log("auto_guardian_stop_failed: " + ex); } }
        public Task<bool> StopAsync() { return guardian.StopAsync(); }
        public void Relinquish() { guardian.DisableHeartbeat(); }
    }

    internal sealed class AutoSetupNative : IAutoSetupPlatform, IAutoSetupRecoveryCompletion
    {
        private readonly bool detach;
        private AutoSetupPlan detachPlan;
        private RuntimeMaintenance maintenance;
        private RuntimeMaintenance.OwnedSnapshot ownedSnapshot;
        internal AutoSetupNative(bool detach = false) { this.detach = detach; }

        internal static AutoSetupPlan ValidateDesktopDetach()
        { return new AutoSetupNative(true).PlanCheck(); }

        internal static DisplayBackend.Snapshot BuildPhysicalDesktop(DisplayBackend.Snapshot original, Func<string, bool> ownsAdapter)
        {
            DisplayBackend.ValidateSnapshot(original, true);
            int virtualIndex = -1, primaryCount = 0;
            for (int i = 0; i < original.Paths.Length; i++) {
                var path = original.Paths[i];
                string adapter = original.AdapterPaths[i];
                var source = DisplayAutoCcd.Source(original, path);
                if (DisplaySetupProbe.IsHardwareDisplayAdapter(adapter) && DisplayBackend.IsPhysical(path.Target.Technology, adapter)) {
                    if (source.X == 0 && source.Y == 0) primaryCount++;
                } else {
                    if (virtualIndex >= 0 || !ownsAdapter(adapter) ||
                        !DisplayAutoCcd.SameLuid(path.Source.Adapter, path.Target.Adapter))
                        throw new InvalidOperationException("Contains a remote, foreign, or ambiguous display output.");
                    virtualIndex = i;
                }
            }
            if (virtualIndex < 0 || primaryCount != 1)
                throw new InvalidOperationException("An active owned virtual display and one physical primary at (0,0) are required.");
            return DisplayBackend.RemoveDesktopOutput(original, virtualIndex);
        }

        internal AutoSetupNative(AutoSetupPlan desktopDetachPlan) : this(true)
        { detachPlan = desktopDetachPlan; }

        internal static AutoSetupPlan LoadDesktopDetachPlan(string path)
        {
            DisplayBackend.Snapshot original;
            using (var file = File.OpenRead(path)) original = DisplayBackend.ReadSnapshot(file);
            return new AutoSetupPlan { Original = original,
                PhysicalOnly = BuildPhysicalDesktop(original, DisplaySetupProbe.IsOwnedMtt) };
        }

        public AutoSetupPlan PlanCheck()
        {
            var original = Capture();
            if (detach) {
                var physicalDesktop = BuildPhysicalDesktop(original, DisplaySetupProbe.IsOwnedMtt);
                Validate(original);
                Validate(physicalDesktop);
                DisplayBackend.VerifySwitchSnapshot(original, Capture(), true);
                return detachPlan = new AutoSetupPlan { Original = original, PhysicalOnly = physicalDesktop,
                    Summary = "strict original and physical-only CCD validation passed; no APPLY in preflight" };
            }
            DisplayBackend.ValidateSnapshot(original);
            var all = Routes(Query(DisplayBackend.QueryAll));
            var physical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var virtuals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var route in all) {
                if (!route.Device.Available) continue;
                if (DisplaySetupProbe.IsExactMtt(route.Device.AdapterPath)) virtuals.Add(route.Device.DevicePath);
                else if (DisplayBackend.IsPhysical(route.Device.Technology, route.Device.AdapterPath)) physical.Add(route.Device.DevicePath);
            }
            if (physical.Count != 1 || virtuals.Count != 1)
                throw new AutoSetupUnsupportedException("仅支持一个实体屏和唯一精确 Root\\MttVDD / One physical display and exactly one verified Root\\MttVDD required.");
            string device = null; foreach (string item in virtuals) device = item;
            // Reuse the existing selection and source-mode policy without invoking
            // TurnOff, Prepare's flexible validation, or any physical-off entry.
            var virtualOnly = DisplayBackend.BuildPlan(original, all, device);
            var plan = DisplayAutoCcd.Build(original, virtualOnly);
            foreach (var path in plan.Original.Paths)
                if (!DisplayAutoCcd.SameTarget(path, plan.PhysicalOnly.Paths[0]) && !DisplayAutoCcd.SameTarget(path, plan.Extended.Paths[1]))
                    throw new InvalidOperationException("存在其他活动输出 / Another active output exists.");
            string source = SourceName(plan.Extended.Paths[1]);
            var dimensions = DisplayAutoCcd.Source(plan.PhysicalOnly, plan.PhysicalOnly.Paths[0]);
            if (!ListsResolution(source, dimensions.Width, dimensions.Height))
                throw new AutoSetupUnsupportedException("Windows 未列出精确虚拟分辨率 / Windows does not list the exact virtual resolution.", modeMissing: true);
            Validate(plan.Original); Validate(plan.Extended); Validate(plan.PhysicalOnly);
            ValidateCompatibilityPlan(virtualOnly);
            DisplayBackend.VerifySwitchSnapshot(original, Capture(), true);
            plan.Summary += "; listed_virtual_source=" + source + "; strict_original_extend_physical_virtual_validate=passed; APPLY_not_run_by_preflight";
            return plan;
        }
        public DisplayBackend.Snapshot Capture()
        {
            var snapshot = Query(DisplayBackend.QueryActive);
            var routes = Routes(snapshot);
            snapshot.DevicePaths = new string[routes.Count]; snapshot.AdapterPaths = new string[routes.Count];
            for (int i = 0; i < routes.Count; i++) { snapshot.DevicePaths[i] = routes[i].Device.DevicePath; snapshot.AdapterPaths[i] = routes[i].Device.AdapterPath; }
            return snapshot;
        }
        public void Validate(DisplayBackend.Snapshot snapshot)
        { StrictSet(snapshot.Paths, snapshot.Modes, false); }
        public void Apply(DisplayBackend.Snapshot expected, DisplayBackend.Snapshot desired, Action beforeApply)
        {
            // Verify before AND after VALIDATE to avoid overwriting an intervening
            // unrelated change. CCD has no compare-and-swap; this is the final
            // immediately-adjacent readback before each explicit APPLY.
            if (detach) {
                bool recovering = ReferenceEquals(desired, detachPlan.Original);
                if (!recovering && (!ReferenceEquals(desired, detachPlan.PhysicalOnly) || !ReferenceEquals(expected, detachPlan.Original)))
                    throw new InvalidOperationException("Desktop detach transition does not match its verified plan.");
                if (recovering) DisplayAutoCcd.CheckRecoveryScope(detachPlan, expected, true);
                DisplayBackend.VerifySwitchSnapshot(expected, Capture(), true, recovering);
                Validate(desired);
                var physical = BuildPhysicalDesktop(detachPlan.Original, DisplaySetupProbe.IsOwnedMtt);
                DisplayBackend.VerifySwitchSnapshot(detachPlan.PhysicalOnly, physical, true);
                DisplayBackend.VerifySwitchSnapshot(expected, Capture(), true, recovering);
                beforeApply();
                StrictSet(desired.Paths, desired.Modes, true);
                return;
            }
            DisplayBackend.VerifySwitchSnapshot(expected, Capture(), true);
            RequirePhysical(desired);
            DisplayBackend.VerifySwitchSnapshot(Physical(expected), Physical(desired), true);
            Validate(desired);
            DisplayBackend.VerifySwitchSnapshot(expected, Capture(), true);
            beforeApply();
            StrictSet(desired.Paths, desired.Modes, true);
        }
        private static DisplayBackend.Snapshot Physical(DisplayBackend.Snapshot snapshot)
        {
            for (int i = 0; i < snapshot.Paths.Length; i++)
                if (DisplayBackend.IsPhysical(snapshot.Paths[i].Target.Technology, snapshot.AdapterPaths[i])) return DisplayAutoCcd.Single(snapshot, i);
            throw new InvalidOperationException("实体屏必须保持启用 / Physical display must remain active.");
        }
        private static void RequirePhysical(DisplayBackend.Snapshot snapshot)
        {
            if (snapshot.Paths.Length < 1 || snapshot.Paths.Length > 2) throw new InvalidOperationException("活动输出数量超限 / Invalid active output count.");
            var real = Physical(snapshot);
            DisplayBackend.ValidateSnapshot(real);
            foreach (var path in snapshot.Paths) if ((path.Flags & DisplayBackend.Active) == 0) throw new InvalidOperationException("Inactive APPLY path refused.");
        }
        public DisplaySetupResult Probe() { return DisplaySetupProbe.Probe(true); }
        internal static string VirtualSource(string device, DisplayBackend.PathInfo? validatedPath = null)
        {
            var native = new AutoSetupNative(); var baseline = native.Capture();
            var routes = Routes(Query(DisplayBackend.QueryAll));
            string source = SelectedVirtualSource(baseline, routes, device, delegate(DisplayBackend.PathInfo selected) {
                if (validatedPath.HasValue && !DisplayBackend.SameRoute(validatedPath.Value, selected))
                    throw new InvalidOperationException("Strict validation used a different virtual source.");
                return SourceName(selected);
            });
            DisplayBackend.VerifySnapshot(baseline, native.Capture());
            return source;
        }
        internal static string SelectedVirtualSource(DisplayBackend.Snapshot baseline, List<DisplayBackend.Route> routes, string device, Func<DisplayBackend.PathInfo, string> sourceName)
        {
            // Check target identity across ALL available candidates before source
            // filtering, so a shared/proxy route cannot hide another target.
            DisplayBackend.Route target = null;
            var eligible = new List<DisplayBackend.Route>();
            foreach (var route in routes) {
                if (!route.Device.Available || !DisplayAutoCcd.SameText(route.Device.DevicePath, device)) continue;
                if (target != null && !DisplayAutoCcd.SameTarget(target.Path, route.Path))
                    throw new InvalidOperationException("DevicePath 对应多个不同 target，拒绝歧义选择 / DevicePath maps to different targets; ambiguous selection refused.");
                target = route;
                var path = route.Path;
                if (path.Target.Available == 0 || path.Target.Technology != route.Device.Technology)
                    throw new InvalidOperationException("虚拟路径身份与可用性不一致 / Virtual route identity or availability is inconsistent.");
                if (!DisplayAutoCcd.SameLuid(path.Source.Adapter, path.Target.Adapter)) continue;
                bool shared = false;
                for (int i = 0; i < baseline.Paths.Length; i++)
                    if (DisplayBackend.IsPhysical(baseline.Paths[i].Target.Technology, baseline.AdapterPaths[i]) &&
                        DisplayAutoCcd.SameLuid(baseline.Paths[i].Source.Adapter, path.Source.Adapter) && baseline.Paths[i].Source.Id == path.Source.Id) shared = true;
                if (!shared) eligible.Add(route);
            }
            if (target == null) throw new VirtualModeNotReadyException("虚拟显示路由尚未就绪 / Virtual display route is not ready.");
            if (eligible.Count == 0) throw new InvalidOperationException("无法核实独立虚拟显示源 / Cannot verify an independent virtual source.");
            // Keep BuildPlan's active/OS-priority policy within independent sources
            // only. Enumerate one selected source; never the clone's physical GDI.
            var plan = DisplayBackend.BuildPlan(baseline, eligible, device);
            return sourceName(plan.Paths[0]);
        }
        internal static void ValidateCompatibility(string device)
        {
            var native = new AutoSetupNative(); var baseline = native.Capture();
            var plan = DisplayBackend.BuildPlan(baseline, Routes(Query(DisplayBackend.QueryAll)), device);
            ValidateCompatibilityPlan(plan); DisplayBackend.VerifySnapshot(baseline, native.Capture());
        }
        private static void ValidateCompatibilityPlan(DisplayBackend.Plan plan)
        { StrictSet(plan.Paths, plan.Modes, false); }
        private static void StrictSet(DisplayBackend.PathInfo[] paths, DisplayBackend.ModeInfo[] modes, bool apply)
        {
            var p = (DisplayBackend.PathInfo[])paths.Clone(); var m = (DisplayBackend.ModeInfo[])modes.Clone();
            uint flags = DisplayBackend.BaseSetFlags | (apply ? DisplayBackend.ApplyFlag : DisplayBackend.ValidateFlag);
            int error = SetDisplayConfig((uint)p.Length, p, (uint)m.Length, m, flags);
            if (error != 0) {
                if (!apply) throw new AutoSetupUnsupportedException("此配置不受支持，严格模式校验失败 / Unsupported exact display mode, strict VALIDATE failed: " + error);
                throw new InvalidOperationException("严格显示切换失败 / Strict display APPLY failed: " + error);
            }
        }
        public string SaveRecovery(AutoSetupPlan plan)
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenOffTray", "首次显示准备");
            if (ownedSnapshot != null) throw new InvalidOperationException("Snapshot already owned by this preparation platform.");
            maintenance = new RuntimeMaintenance(directory, OledPrototype.Program.Log);
            ownedSnapshot = maintenance.CreateSnapshot(delegate(string destination) {
                using (var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough)) {
                    DisplayBackend.WriteSnapshot(stream, plan.Original); stream.Flush(true);
                    stream.Position = 0; DisplayBackend.VerifySwitchSnapshot(plan.Original, DisplayBackend.ReadSnapshot(stream), true);
                }
                if (plan.Extended == null) return;
                var route = plan.VirtualOnly;
                var evidence = new DisplayBackend.Snapshot { Paths = route.Paths, Modes = route.Modes,
                    DevicePaths = new[] { route.DevicePath }, AdapterPaths = new[] { route.AdapterPath } };
                DisplayBackend.SaveOffPlan(RuntimeMaintenance.OffProofPlanPath(destination), evidence);
            });
            return ownedSnapshot.Path;
        }
        public Task<bool> CompleteRecoveryAsync(Task<bool> guardianStopped, bool safeToArchive)
        { return maintenance == null ? Task.FromResult(false) : maintenance.ArchiveCompletedAsync(ownedSnapshot, guardianStopped, safeToArchive); }
        public IAutoSetupGuardian StartGuardian(string path) { return new AutoSetupGuardian(path, detach); }
        public void Record(string path, string detail)
        {
            if (path == null) { OledPrototype.Program.Log("auto_setup_success: " + detail); return; }
            try { File.WriteAllText(path + ".准备诊断.txt", detail, System.Text.Encoding.UTF8); }
            catch (Exception ex) { OledPrototype.Program.Log("auto_setup_evidence_write_failed: " + ex); }
        }
        private static DisplayBackend.Snapshot Query(uint kind)
        {
            DisplayBackend.CheckLayout();
            for (int i = 0; i < 3; i++) {
                uint pc, mc; uint flags = kind | DisplayBackend.QueryVirtualAware;
                int error = GetDisplayConfigBufferSizes(flags, out pc, out mc);
                if (error == 122) continue;
                if (error != 0) throw VirtualModeNotReadyException.CcdError("GetDisplayConfigBufferSizes", error);
                if (!DisplayBackend.IsQueryBufferWithinLimits(kind, pc, mc)) throw new InvalidOperationException("CCD buffer limit exceeded.");
                var paths = new DisplayBackend.PathInfo[pc]; var modes = new DisplayBackend.ModeInfo[mc];
                uint pmax = pc, mmax = mc;
                error = QueryDisplayConfig(flags, ref pc, paths, ref mc, modes, IntPtr.Zero);
                if (error == 122) continue;
                if (error != 0) throw VirtualModeNotReadyException.CcdError("QueryDisplayConfig", error);
                if (pc > pmax || mc > mmax) throw new InvalidOperationException("QueryDisplayConfig buffer size exceeded.");
                Array.Resize(ref paths, (int)pc); Array.Resize(ref modes, (int)mc);
                return new DisplayBackend.Snapshot { Paths = paths, Modes = modes };
            }
            throw new VirtualModeNotReadyException("CCD 枚举缓冲区尚未稳定 / CCD enumeration buffers are not ready.");
        }
        private static List<DisplayBackend.Route> Routes(DisplayBackend.Snapshot snapshot)
        {
            var result = new List<DisplayBackend.Route>();
            foreach (var path in snapshot.Paths) {
                var target = new DisplayBackend.TargetName { Header = Header(2, typeof(DisplayBackend.TargetName), path.Target.Adapter, path.Target.Id) };
                var adapter = new DisplayBackend.AdapterName { Header = Header(4, typeof(DisplayBackend.AdapterName), path.Target.Adapter, 0) };
                int te = GetTargetName(ref target), ae = GetAdapterName(ref adapter);
                if ((path.Target.Available != 0 || (path.Flags & 1) != 0) && (te != 0 || ae != 0 || String.IsNullOrWhiteSpace(target.DevicePath) || String.IsNullOrWhiteSpace(adapter.DevicePath)))
                    throw VirtualModeNotReadyException.CcdError("Cannot verify display identity", te, ae);
                result.Add(new DisplayBackend.Route { Path = path, Device = new DisplayTarget {
                    DevicePath = target.DevicePath, AdapterPath = adapter.DevicePath, Name = target.FriendlyName,
                    Technology = path.Target.Technology, Active = (path.Flags & 1) != 0, Available = path.Target.Available != 0 } });
            }
            return result;
        }
        private static string SourceName(DisplayBackend.PathInfo path)
        {
            var value = new DisplayBackend.SourceName { Header = Header(1, typeof(DisplayBackend.SourceName), path.Source.Adapter, path.Source.Id) };
            int error = GetSourceName(ref value);
            if (error != 0) throw VirtualModeNotReadyException.CcdError("Source identity unavailable", error);
            if (String.IsNullOrWhiteSpace(value.GdiName)) throw new VirtualModeNotReadyException("显示源名称尚未就绪 / Source name is not ready.");
            return value.GdiName;
        }
        private static bool ListsResolution(string source, uint width, uint height)
        {
            for (int i = 0; i < 1024; i++) {
                var mode = new AutoDevMode { Size = (ushort)Marshal.SizeOf(typeof(AutoDevMode)) };
                if (!EnumDisplaySettingsEx(source, i, ref mode, 0)) return false;
                if (mode.Width == width && mode.Height == height) return true;
            }
            return false;
        }
        private static DisplayBackend.DeviceHeader Header(uint type, Type structure, DisplayBackend.Luid adapter, uint id)
        { return new DisplayBackend.DeviceHeader { Type = type, Size = (uint)Marshal.SizeOf(structure), Adapter = adapter, Id = id }; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct AutoDevMode
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string DeviceName;
            internal ushort SpecVersion, DriverVersion, Size, DriverExtra;
            internal uint Fields; internal int PositionX, PositionY; internal uint Orientation, FixedOutput;
            internal short Color, Duplex, YResolution, TTOption, Collate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string FormName;
            internal ushort LogPixels;
            internal uint BitsPerPixel, Width, Height, Flags, Frequency, ICMMethod, ICMIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
        }
        [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll", ExactSpelling = true)] private static extern int QueryDisplayConfig(uint flags, ref uint pc, [Out] DisplayBackend.PathInfo[] paths, ref uint mc, [Out] DisplayBackend.ModeInfo[] modes, IntPtr topology);
        [DllImport("user32.dll", ExactSpelling = true)] private static extern int SetDisplayConfig(uint pc, [In] DisplayBackend.PathInfo[] paths, uint mc, [In] DisplayBackend.ModeInfo[] modes, uint flags);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern int GetTargetName(ref DisplayBackend.TargetName value);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern int GetAdapterName(ref DisplayBackend.AdapterName value);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern int GetSourceName(ref DisplayBackend.SourceName value);
        [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsExW", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsEx(string source, int index, ref AutoDevMode mode, uint flags);
    }

    internal static class DisplayReadinessPolicy
    {
        internal const string MultiProfilePrefix = "multi-v1|";
        private const string SingleDesktopProfilePrefix = "desktop-v1|";

        internal static string DesktopPrefix(int physicalCount)
        { return physicalCount > 1 ? MultiProfilePrefix : SingleDesktopProfilePrefix; }

        internal static bool IsMultiProfile(string profile)
        { return profile != null && profile.StartsWith(MultiProfilePrefix, StringComparison.Ordinal); }

        internal static string DescribeChange(string expected, string current, bool english)
        {
            expected = expected ?? "";
            current = current ?? "";
            if (IsMultiProfile(expected) || IsMultiProfile(current) ||
                expected.StartsWith("dual-v1|", StringComparison.Ordinal) || current.StartsWith("dual-v1|", StringComparison.Ordinal))
                return english ? "The verified multi-display layout changed. Screen-off is paused." : "已核验的多实体屏布局发生变化，关屏已暂停。";
            string[] a = expected.Split(new[] { '|' }, 6), b = current.Split(new[] { '|' }, 6);
            if (a.Length == 6 && b.Length == 6) {
                if (a[0] != b[0] || a[1] != b[1])
                    return english ? "A different physical display or adapter is active. Screen-off is paused." : "当前实体屏或适配器与已准备的不同，关屏已暂停。";
                if (a[2] != b[2] || a[4] != b[4])
                    return english ? "Display resolution or orientation changed. Screen-off is paused." : "当前分辨率或显示方向与已准备的不同，关屏已暂停。";
                if (a[3] != b[3])
                    return english ? "Display scaling changed. Screen-off is paused." : "当前显示缩放与已准备的不同，关屏已暂停。";
            }
            return english ? "The display configuration differs from the prepared one. Screen-off is paused." : "当前显示配置与已准备的不同，关屏已暂停。";
        }

        internal static bool CanComplete(DisplaySetupResult result, string observed, DateTime measured, DateTime now)
        {
            return result != null && result.PhysicalOnly && result.Compatible &&
                !String.IsNullOrEmpty(result.Profile) && result.Profile == observed &&
                measured != DateTime.MinValue && measured <= now;
        }

        internal static bool CanCompleteDesktop(DisplaySetupResult result)
        {
            return CanCompleteMulti(result) || (result != null && result.DesktopReadOnly && result.PhysicalOnly && !result.ManagedDisplayActive &&
                result.Compatible && result.SceneObserved && !result.SceneUnusable && result.PhysicalCount == 1 &&
                result.Profile != null && result.Profile.StartsWith(SingleDesktopProfilePrefix, StringComparison.Ordinal));
        }

        internal static bool CanCompleteMulti(DisplaySetupResult result)
        {
            return result != null && result.MultiScreenTrial && result.MultiScreenReady && result.PhysicalOnly && !result.ManagedDisplayActive && result.Compatible &&
                result.SceneObserved && !result.SceneUnusable && result.PhysicalCount > 1 && IsMultiProfile(result.Profile);
        }
    }

    internal static class DisplaySetupProbe
    {
        internal static string FormatProfile(string device, string adapter, uint width, uint height, uint dpi,
            uint rotation, string virtualDevice, string virtualAdapter, string driver)
        {
            return device + "|" + adapter + "|" + width + "x" + height + "|" + dpi + "|" + rotation +
                "|" + virtualDevice + "|" + virtualAdapter + "|" + driver;
        }

        private static string MultiField(string value)
        {
            string text = value ?? "";
            return text.Length.ToString(CultureInfo.InvariantCulture) + ":" + text;
        }

        private static string MultiRecord(params string[] values)
        {
            var fields = new List<string>();
            foreach (string value in values) fields.Add(MultiField(value));
            return String.Join("", fields.ToArray());
        }

        private static string FormatDesktopProfile(List<Output> physical, Output primary, Output vdd)
        {
            var records = new List<string>();
            foreach (Output output in physical) records.Add(MultiRecord(output.Device, output.Adapter,
                output.Path.Target.Technology.ToString(CultureInfo.InvariantCulture),
                output.SourceX.ToString(CultureInfo.InvariantCulture), output.SourceY.ToString(CultureInfo.InvariantCulture),
                output.Width.ToString(CultureInfo.InvariantCulture), output.Height.ToString(CultureInfo.InvariantCulture),
                output.Path.Target.Rotation.ToString(CultureInfo.InvariantCulture),
                output.Path.Target.Scaling.ToString(CultureInfo.InvariantCulture),
                output.Path.Target.Refresh.Numerator.ToString(CultureInfo.InvariantCulture),
                output.Path.Target.Refresh.Denominator.ToString(CultureInfo.InvariantCulture),
                output.Path.Target.ScanLine.ToString(CultureInfo.InvariantCulture),
                output.Dpi.ToString(CultureInfo.InvariantCulture), output.Primary ? "primary" : "secondary"));
            records.Sort(StringComparer.Ordinal);
            string virtualRecord = MultiRecord(vdd.Device, vdd.Adapter,
                DisplayBackend.RootInstancePath(vdd.Adapter) ?? "", DriverVersion(vdd.Adapter), vdd.Active ? "active" : "inactive");
            if (vdd.Active) virtualRecord += MultiRecord(
                vdd.SourceX.ToString(CultureInfo.InvariantCulture), vdd.SourceY.ToString(CultureInfo.InvariantCulture),
                vdd.Width.ToString(CultureInfo.InvariantCulture), vdd.Height.ToString(CultureInfo.InvariantCulture),
                vdd.Path.Target.Technology.ToString(CultureInfo.InvariantCulture),
                vdd.Path.Target.Rotation.ToString(CultureInfo.InvariantCulture),
                vdd.Path.Target.Scaling.ToString(CultureInfo.InvariantCulture),
                vdd.Path.Target.Refresh.Numerator.ToString(CultureInfo.InvariantCulture),
                vdd.Path.Target.Refresh.Denominator.ToString(CultureInfo.InvariantCulture),
                vdd.Path.Target.ScanLine.ToString(CultureInfo.InvariantCulture),
                vdd.Dpi.ToString(CultureInfo.InvariantCulture));
            string fingerprint = MultiRecord("primary", primary.Device, primary.Adapter) + "|" +
                String.Join(";", records.ToArray()) + "|" + virtualRecord;
            // The watchdog receives the profile on its command line. A digest
            // keeps the argument bounded as the display list grows.
            using (var sha256 = SHA256.Create())
                return DisplayReadinessPolicy.DesktopPrefix(physical.Count) +
                    BitConverter.ToString(sha256.ComputeHash(Encoding.UTF8.GetBytes(fingerprint))).Replace("-", "");
        }

        private static DisplaySetupResult MultiUnusableScene(int count, string zh, string en, Exception error)
        {
            var result = UnusableScene(zh, en);
            result.MultiScreenTrial = true; result.PhysicalCount = count;
            result.Diagnostics = error == null ? zh + "\r\n" + en : error.ToString();
            return result;
        }

        private static DisplaySetupResult ProbeMultiPhysical(List<Output> outputs, List<Output> physical, List<Output> virtuals, OutputBuffers buffers)
        {
            int count = physical.Count;
            if (outputs.Exists(delegate(Output output) { return output.Active && !output.Physical && !output.Mtt; }))
                return MultiUnusableScene(count, "检测到活动的远程或其他输出，多屏关屏已暂停。",
                    "Screen-off is paused while a remote or other external output is active.", null);
            if (virtuals.Count != 1)
                return MultiUnusableScene(count, "多屏关屏需要一块可用的受管虚拟屏。",
                    "Multi-display screen-off requires exactly one available managed virtual display.", null);
            try {
                foreach (Output output in physical) ReadActiveMode(output);
                var primary = physical.FindAll(delegate(Output output) { return output.Primary; });
                if (primary.Count != 1)
                    throw new InvalidOperationException("Windows 主屏身份不唯一 / The Windows primary display is not unique.");
                if (primary[0].SourceX != 0 || primary[0].SourceY != 0)
                    throw new InvalidOperationException("实体主屏不在 (0,0) / The physical primary display is not at (0,0).");
                Output vdd = virtuals[0];
                if (vdd.Active) ReadActiveMode(vdd);
                string profile = FormatDesktopProfile(physical, primary[0], vdd);
                var backend = new DisplayBackend();
                backend.Prepare(vdd.Device, true);
                if (backend.ValidationAllowsChanges)
                    throw new InvalidOperationException("未通过严格的多屏兼容校验 / Strict multi-display validation did not pass.");
                var final = ReadOutputsInto(buffers);
                var finalPhysical = final.FindAll(delegate(Output output) { return output.Active && output.Physical; });
                var finalVirtuals = final.FindAll(delegate(Output output) { return output.Mtt; });
                if (finalPhysical.Count != count || finalVirtuals.Count != 1 ||
                    final.Exists(delegate(Output output) { return output.Active && !output.Physical && !output.Mtt; }))
                    throw new InvalidOperationException("多屏预检期间布局发生变化 / The multi-display layout changed during the read-only check.");
                foreach (Output output in finalPhysical) ReadActiveMode(output);
                if (finalVirtuals[0].Active) ReadActiveMode(finalVirtuals[0]);
                var finalPrimary = finalPhysical.Find(delegate(Output output) { return output.Primary; });
                if (finalPrimary == null || FormatDesktopProfile(finalPhysical, finalPrimary, finalVirtuals[0]) != profile)
                    throw new InvalidOperationException("多屏预检前后的显示配置不一致 / The multi-display configuration changed during the read-only check.");
                return new DisplaySetupResult {
                    Profile = profile, PhysicalOnly = !vdd.Active, Compatible = true,
                    MultiScreenTrial = true, MultiScreenReady = true, PhysicalCount = count,
                    SceneObserved = true, PhysicalWidth = primary[0].Width,
                    PhysicalHeight = primary[0].Height, PhysicalDpi = primary[0].Dpi,
                    VirtualWidth = vdd.Active ? vdd.Width : 0, VirtualHeight = vdd.Active ? vdd.Height : 0,
                    VirtualDpi = vdd.Active ? vdd.Dpi : 0,
                    Zh = String.Format("{0} 块实体屏已就绪，可按设置的空闲时间一起关屏，也可用托盘菜单或快捷键立即关屏。", count),
                    En = String.Format("{0} physical displays are ready. They can turn off together after the configured idle time or on demand from the tray or shortcut.", count),
                    Diagnostics = "multi_screen_read_only_preflight=passed; physical_count=" + count + "; profile=" + profile
                };
            } catch (Exception ex) {
                string reason = ex.GetBaseException().Message;
                return MultiUnusableScene(count, "多屏只读预检未通过，关屏已暂停。\r\n" + reason,
                    "The multi-display preflight failed. Screen-off is paused.\r\n" + reason, ex);
            }
        }

        internal static VirtualModeRequirement ReadModeRequirement(VirtualModeRequirement expected, bool requirePhysicalDesktop = false,
            DisplayBackend.PathInfo? validatedPath = null)
        {
            IntPtr prior = SetThreadDpiAwarenessContext(new IntPtr(-4));
            if (prior == IntPtr.Zero) throw new InvalidOperationException("DPI-aware probing unavailable.");
            try {
                var outputs = ReadOutputs();
                var physical = outputs.FindAll(delegate(Output o) { return o.Physical; });
                var virtuals = outputs.FindAll(delegate(Output o) { return o.Mtt; });
                if (physical.Count > 1 || virtuals.Count > 1)
                    throw new InvalidOperationException("需要单个已启用实体屏和唯一虚拟屏 / One active physical display and one virtual display required.");
                if (physical.Count == 0) throw new VirtualModeNotReadyException("实体显示路径尚未就绪 / Physical display path is not ready.");
                var real = physical[0];
                if (expected != null && !expected.PhysicalKey.StartsWith(real.Device + "|" + real.Adapter + "|", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("实体显示设备已变化 / Physical display identity changed.");
                if (!real.Active) throw new VirtualModeNotReadyException("实体显示源尚未启用 / Physical display source is not active yet.");
                ReadActiveMode(real); VirtualModeConfig.Dimensions(real.Width, real.Height);
                string physicalKey = real.Device + "|" + real.Adapter + "|" + real.Dpi;
                if (expected != null && (expected.Width != real.Width || expected.Height != real.Height || expected.Rotation != real.Path.Target.Rotation || !String.Equals(expected.PhysicalKey, physicalKey, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("实体屏尺寸、方向或缩放已变化 / Physical dimensions, rotation or DPI changed.");
                if (virtuals.Count == 0) throw new VirtualModeNotReadyException("虚拟显示路径尚未就绪 / Virtual display path is not ready.");
                var vdd = virtuals[0];
                if (expected != null && (!String.Equals(expected.VirtualDevice, vdd.Device, StringComparison.OrdinalIgnoreCase) || !String.Equals(expected.Instance, DisplayBackend.RootInstancePath(vdd.Adapter), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("虚拟设备身份已变化 / Virtual display identity changed.");
                foreach (var other in outputs) if (other.Active && other != real && (requirePhysicalDesktop || other != vdd))
                    throw new InvalidOperationException("存在其他活动输出 / Another active output exists.");
                if (real.Path.Target.Rotation < 1 || real.Path.Target.Rotation > 4) throw new InvalidOperationException("Unknown physical rotation.");
                // CCD source dimensions already express portrait orientation.
                // BuildPlan selects the independent virtual source even in clone.
                string source = AutoSetupNative.VirtualSource(vdd.Device, validatedPath);
                var modes = ListedResolutions(source, requirePhysicalDesktop);
                if (modes.Count == 0) throw new VirtualModeNotReadyException("虚拟模式列表尚未就绪 / Virtual mode enumeration is not ready.");
                if (Topology(outputs) != Topology(ReadOutputs())) throw new InvalidOperationException("Display changed while measuring.");
                return new VirtualModeRequirement { Width = real.Width, Height = real.Height, Rotation = real.Path.Target.Rotation,
                    PhysicalKey = physicalKey, VirtualDevice = vdd.Device,
                    Instance = DisplayBackend.RootInstancePath(vdd.Adapter), Listed = modes.Contains(real.Width + "x" + real.Height) };
            } finally { SetThreadDpiAwarenessContext(prior); }
        }
        internal sealed class Output
        {
            internal DisplayBackend.PathInfo Path;
            internal string Device, Adapter, Source;
            internal bool Mtt, Physical, Active, Primary;
            internal int SourceX, SourceY;
            internal uint Width, Height, Dpi;
            internal int ScaleFactorPercent, ScaleFactorError;
        }
        internal static string[] InspectActiveDpi()
        {
            IntPtr prior = SetThreadDpiAwarenessContext(new IntPtr(-4));
            if (prior == IntPtr.Zero) throw new InvalidOperationException("Cannot establish PMv2 probe context.");
            try {
                var lines = new List<string>();
                foreach (Output output in ReadOutputs()) if (output.Active) {
                    lines.Add("active_source=" + output.Source + "; listed_resolutions=" + String.Join(",", ListedResolutions(output.Source)));
                    try { ReadActiveMode(output); }
                    catch (Exception ex) { lines.Add("dpi_unverified=" + ex.Message); continue; }
                    lines.Add("kind=" + (output.Mtt ? "MttVDD" : output.Physical ? "physical" : "other") + "; source=" + output.Source +
                        "; resolution=" + output.Width + "x" + output.Height + "; GetDpiForWindow=" + output.Dpi +
                        "; scale_percent=" + (output.Dpi * 100.0 / 96).ToString("0.#", CultureInfo.InvariantCulture) +
                        "; GetScaleFactorForMonitor_raw=" + output.ScaleFactorPercent + "; scale_hr=" + output.ScaleFactorError +
                        "; awareness=2; own_hidden_window_monitor=matched; authoritative_api=GetDpiForWindow");
                }
                if (lines.Count == 0) throw new InvalidOperationException("No active display could be read.");
                return lines.ToArray();
            } finally { SetThreadDpiAwarenessContext(prior); }
        }
        internal static DisplaySetupResult Probe()
        {
            IntPtr prior = SetThreadDpiAwarenessContext(new IntPtr(-4));
            if (prior == IntPtr.Zero) throw new InvalidOperationException("DPI-aware display probing is unavailable.");
            int count = 0;
            try {
                var buffers = new OutputBuffers();
                var outputs = ReadOutputsInto(buffers);
                var physical = outputs.FindAll(o => o.Active && o.Physical);
                count = physical.Count;
                var vdd = SelectDesktopVirtualOutput(outputs, IsOwnedMtt);
                string profile = ReadDesktopProfile(physical, vdd);
                VirtualModeRequirement missing = null;
                string modeFailure = "";
                if (vdd.Active) AutoSetupNative.ValidateDesktopDetach();
                else {
                    try { new DisplayBackend().Prepare(vdd.Device, count > 1); }
                    catch (VirtualModeValidationException ex) {
                        if (count != 1 || outputs.FindAll(o => o.Physical).Count != 1) throw;
                        missing = ReadMissingDesktopMode(ex, physical[0], vdd);
                        if (missing == null) throw;
                        modeFailure = ex.Message;
                    }
                }

                var final = ReadOutputsInto(buffers);
                if (Topology(outputs) != Topology(final) ||
                    ReadDesktopProfile(final.FindAll(o => o.Active && o.Physical), SelectDesktopVirtualOutput(final, IsOwnedMtt)) != profile)
                    throw new DisplayConfigNotReadyException("只读核验期间显示配置变化 / Display changed during read-only validation.");
                if (missing != null) return MissingDesktopResolution(profile, missing, modeFailure);
                return new DisplaySetupResult {
                    Profile = profile, DesktopReadOnly = true, PhysicalOnly = !vdd.Active,
                    ManagedDisplayActive = vdd.Active, Compatible = !vdd.Active, SceneObserved = true,
                    PhysicalCount = count, MultiScreenTrial = count > 1, MultiScreenReady = count > 1 && !vdd.Active,
                    Zh = vdd.Active ? "自家虚拟屏仍在桌面中，等待安全摘除。" : count + " 块实体屏已通过严格只读核验，可以关屏。虚拟缩放使用驱动当前配置。",
                    En = vdd.Active ? "The managed virtual output is active and waiting for safe removal." :
                        count + " physical display(s) passed strict read-only validation. The virtual display uses its current scale.",
                    Diagnostics = (vdd.Active ? "detach" : "screen_off_and_restore") + "_strict_validation=passed; profile=" + profile
                };
            } catch (Exception ex) {
                return DisplaySetupResult.ForDesktopProbeFailure(ex, count);
            } finally { SetThreadDpiAwarenessContext(prior); }
        }

        private static VirtualModeRequirement ReadMissingDesktopMode(VirtualModeValidationException failure, Output physical, Output vdd)
        {
            if (physical.Width != failure.Width || physical.Height != failure.Height) return null;
            var requirement = ReadModeRequirement(null, true, failure.Path);
            if (requirement.Listed || requirement.Width != physical.Width || requirement.Height != physical.Height ||
                requirement.Rotation != physical.Path.Target.Rotation ||
                !DisplayAutoCcd.SameText(requirement.PhysicalKey, physical.Device + "|" + physical.Adapter + "|" + physical.Dpi) ||
                !DisplayAutoCcd.SameText(requirement.VirtualDevice, vdd.Device) ||
                !DisplayAutoCcd.SameText(requirement.Instance, DisplayBackend.RootInstancePath(vdd.Adapter))) return null;
            requirement.DriverKey = VirtualModeNative.VerifyDevice(requirement.Instance);
            return requirement;
        }

        internal static DisplaySetupResult MissingDesktopResolution(string profile, VirtualModeRequirement requirement, string diagnostics)
        {
            string resolution = requirement.Width + " × " + requirement.Height;
            return new DisplaySetupResult {
                Profile = profile, DesktopReadOnly = true, PhysicalOnly = true, SceneObserved = true,
                SceneUnusable = true, PhysicalCount = 1, VirtualModeMissing = true,
                RequiredResolution = resolution, MissingDesktopMode = requirement,
                Zh = "虚拟屏缺少 " + resolution + "。点击「一键准备」补齐，可能需要管理员确认以重载虚拟屏。",
                En = "The virtual display is missing " + resolution + ". Select Prepare to add it. Windows may ask for permission to reload the virtual display.",
                Diagnostics = diagnostics
            };
        }

        internal static Output SelectDesktopVirtualOutput(List<Output> outputs, Func<string, bool> ownsAdapter)
        {
            var virtuals = outputs.FindAll(o => o.Mtt);
            if (virtuals.Count != 1)
                throw new InvalidOperationException("需要唯一可用的 MttVDD 虚拟屏 / One available MttVDD output is required.");

            var vdd = virtuals[0];
            // An existing compatible target can be reused while inactive. Only
            // the product's own output can be removed from the awake desktop.
            if ((vdd.Active && !ownsAdapter(vdd.Adapter)) ||
                outputs.Exists(o => o.Active && !o.Physical && o != vdd))
                throw new InvalidOperationException("存在活动的远程或其他输出，请在 Windows 显示设置中先恢复实体屏布局 / A remote or other output is active. Restore the physical desktop in Windows Display Settings.");
            return vdd;
        }

        internal static DisplayTarget SelectScreenOffTarget(List<DisplayTarget> targets, Func<string, bool> isExactMtt)
        {
            var available = targets.FindAll(t => t.Available && isExactMtt(t.AdapterPath));
            if (available.Count != 1 || available[0].Active)
                throw new InvalidOperationException("关屏需要唯一可用且未接管桌面的 MttVDD 虚拟屏 / Screen-off requires one available inactive MttVDD output.");
            return available[0];
        }

        private static string ReadDesktopProfile(List<Output> physical, Output vdd)
        {
            ReadDesktopModes(physical, EnumerateMonitors, SampleMonitorMode);
            var primary = physical.FindAll(o => o.Primary && o.SourceX == 0 && o.SourceY == 0);
            if (primary.Count != 1 || vdd == null)
                throw new InvalidOperationException("无法核实实体主屏或虚拟屏 / Cannot verify the physical primary or virtual display.");
            return FormatDesktopProfile(physical, primary[0], vdd);
        }
        internal static DisplaySetupResult Probe(bool strictCompatibility)
        {
            // Establish awareness only on this worker thread and restore it in finally.
            // No process DPI change, no registry writes, no APPLY and no recovery file.
            IntPtr prior = SetThreadDpiAwarenessContext(new IntPtr(-4));
            if (prior == IntPtr.Zero) throw new InvalidOperationException("无法建立 DPI-aware 探测线程 / DPI-aware display probing is unavailable.");
            try {
                var buffers = new OutputBuffers();
                var outputs = ReadOutputsInto(buffers);
                var virtuals = outputs.FindAll(delegate(Output o) { return o.Mtt; });
                var physical = outputs.FindAll(delegate(Output o) { return o.Active && o.Physical; });
                if (physical.Count > 1) return ProbeMultiPhysical(outputs, physical, virtuals, buffers);
                if (outputs.Exists(o => o.Active && !o.Physical && !o.Mtt) ||
                    (physical.Count == 0 && outputs.Exists(o => o.Active && o.Mtt)))
                    return UnusableScene("检测到活动的虚拟、远程或其他未识别为实体的输出，关屏已暂停。",
                        "A virtual, remote or other non-physical output is active. Screen-off is paused.");
                if (physical.Count == 0)
                    throw new InvalidOperationException("无法核实活动实体屏。 / No active physical display could be verified.");
                if (virtuals.Count != 1)
                    return UnusableScene("未找到唯一可用的关屏虚拟屏，关屏已暂停。", "One available managed virtual display is required. Screen-off is paused.", false);
                Output real = physical[0], vdd = virtuals[0];
                ReadActiveMode(real);
                string profile = FormatProfile(real.Device, real.Adapter, real.Width, real.Height, real.Dpi,
                    real.Path.Target.Rotation, vdd.Device, vdd.Adapter, DriverVersion(vdd.Adapter));
                var result = new DisplaySetupResult { Profile = profile, PhysicalOnly = !vdd.Active, SceneObserved = true,
                    PhysicalWidth=real.Width, PhysicalHeight=real.Height, PhysicalDpi=real.Dpi };
                string dimensions = real.Width + " × " + real.Height + " / " + (real.Dpi * 100.0 / 96).ToString("0.#", CultureInfo.InvariantCulture) + "%";
                if (vdd.Active) {
                    string metricsFailure = null;
                    try { ReadActiveMode(vdd); }
                    catch (InvalidOperationException ex) { metricsFailure = ex.Message; }
                    result.VirtualWidth=vdd.Width; result.VirtualHeight=vdd.Height; result.VirtualDpi=vdd.Dpi;
                    // Clone mode shares a source; it does not prove an independently set VDD scale.
                    bool independent = real.Source != vdd.Source;
                    result.MatchingLive = independent && real.Width == vdd.Width && real.Height == vdd.Height && real.Dpi == vdd.Dpi;
                    var listed = result.MatchingLive ? new List<string>() : ListedResolutions(vdd.Source);
                    bool unsupported = listed.Count > 0 && !listed.Contains(real.Width + "x" + real.Height);
                    bool cloned = real.Source == vdd.Source || (metricsFailure != null && IsCurrentClone(outputs));
                    DisplaySetupResult guidance = result.MatchingLive ? null : CreateVirtualGuidance(real.Width, real.Height,
                        listed.ToArray(), cloned, metricsFailure != null && !cloned);
                    if (guidance != null) {
                        result.VirtualModeMissing = guidance.VirtualModeMissing;
                        result.ClonedDisplay = guidance.ClonedDisplay;
                        result.MetricsUnavailable = guidance.MetricsUnavailable;
                        result.RequiredResolution = guidance.RequiredResolution;
                        result.Zh = guidance.Zh; result.En = guidance.En;
                        result.Diagnostics = guidance.Diagnostics + (metricsFailure == null ? "" : "\r\n" + metricsFailure);
                    } else {
                    result.Zh = "实体屏：" + dimensions + "\r\n虚拟屏：" + vdd.Width + " × " + vdd.Height + " / " + (vdd.Dpi * 100.0 / 96).ToString("0.#") + "%\r\n" +
                        (result.MatchingLive ? "当前实测一致。请切回“仅在实体屏显示”，再重新检查。" : unsupported ?
                            "此配置不受支持：Windows 未列出与实体屏相同的虚拟屏分辨率。请关闭引导并保持关屏停用；不会修改现有驱动或降低实体屏分辨率。" :
                            "当前读数不一致或仍为复制模式。仅在 Windows 提供相同模式时匹配；若无对应选项，此配置不受支持，请关闭引导并保持暂停。");
                    result.En = "Physical: " + dimensions + "\r\nVirtual: " + vdd.Width + " × " + vdd.Height + " / " + (vdd.Dpi * 100.0 / 96).ToString("0.#") + "%\r\n" +
                        (result.MatchingLive ? "Live readings match. Switch back to physical display only, then recheck." : unsupported ?
                            "Unsupported profile: Windows does not list a matching virtual resolution. Close setup and leave display off disabled. Existing driver settings and physical resolution will not be changed." :
                            "Readings differ or displays are cloned. Match only if Windows offers the same mode. If no matching option exists, this profile is unsupported; close setup and leave display off paused.");
                    }
                } else {
                    // Prepare builds and VALIDATEs a candidate only. No TurnOff, Restore,
                    // Recover, SaveRecovery or driver configuration change is permitted here.
                    if (strictCompatibility) {
                        AutoSetupNative.ValidateCompatibility(vdd.Device); result.Compatible = true;
                    } else {
                        var backend = new DisplayBackend(); backend.Prepare(vdd.Device);
                        result.Compatible = !backend.ValidationAllowsChanges;
                    }
                    result.Zh = "实体屏：" + dimensions + "\r\n当前仅实体屏启用。虚拟屏未启用，无法读取其实时缩放；需要此配置的实测匹配记录。\r\n" +
                        (result.Compatible ? "严格只读兼容校验通过。" : "仅允许模式变化的校验通过，未证实精确匹配；关屏保持暂停。");
                    result.En = "Physical: " + dimensions + "\r\nPhysical display only. The inactive virtual display's live scale cannot be read; a saved measured match for this profile is required.\r\n" +
                        (result.Compatible ? "Strict read-only compatibility validation passed." : "Validation requires mode changes; exact compatibility is unverified and display off stays paused.");
                }
                // A concurrent Settings change must not publish a proof for an earlier topology.
                var final = ReadOutputsInto(buffers);
                if (Topology(outputs) != Topology(final)) throw new InvalidOperationException("探测期间显示配置变化，请重新检查 / Display setup changed during probing; recheck.");
                if (result.PhysicalOnly) {
                    var finalReal = final.Find(o => o.Active && o.Device == real.Device);
                    ReadActiveMode(finalReal);
                    if (finalReal.Dpi != real.Dpi)
                        throw new InvalidOperationException("探测期间显示缩放变化，请重新检查 / Display scaling changed during probing.");
                }
                result.Diagnostics += "\r\n" + DisplayAutoSetup.MeasurementSummary(result,true) + "; physical_source=" + real.Source + "; virtual_source=" + vdd.Source;
                return result;
            } finally { SetThreadDpiAwarenessContext(prior); }
        }
        private static DisplaySetupResult UnusableScene(string zh, string en, bool observed = true)
        { return new DisplaySetupResult { Zh = zh, En = en, SceneObserved = observed, SceneUnusable = true }; }

        internal static bool IsHardwareDisplayAdapter(string path)
        { return DisplayBackend.IsHardwareDisplayAdapter(path); }
        // Pure classification shared with isolated checks. A listed-mode gap is
        // not permission to rewrite a reused driver's configuration or infer DPI.
        internal static DisplaySetupResult CreateVirtualGuidance(uint width, uint height, string[] modes, bool cloned, bool metricsUnavailable)
        {
            string required = width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture);
            bool missing = modes != null && modes.Length > 0 && Array.IndexOf(modes, required) < 0;
            if (!missing && !cloned && !metricsUnavailable) return null;
            var result = new DisplaySetupResult { VirtualModeMissing = missing, ClonedDisplay = cloned,
                MetricsUnavailable = metricsUnavailable, RequiredResolution = required };
            string size = width.ToString(CultureInfo.InvariantCulture) + " × " + height.ToString(CultureInfo.InvariantCulture);
            if (missing) {
                result.Zh = "虚拟屏尚未提供 " + size + " 模式。\r\n可点「一键准备」确认补充模式；关屏保持停用。";
                result.En = "The virtual display does not offer " + size + ".\r\nChoose Prepare to confirm adding the mode. Display off remains disabled.";
            } else if (metricsUnavailable) {
                result.Zh = "暂时无法可靠读取虚拟屏的缩放。\r\n请检查显示连接后重试；确认完成前，关屏保持停用。";
                result.En = "The virtual display's scale could not be verified.\r\nCheck the display connection and try again. Display off remains disabled.";
            } else {
                result.Zh = "当前实体屏与虚拟屏正在复制显示，尚未验证独立缩放。\r\n可继续一键准备：临时扩展虚拟屏完成匹配，再恢复为仅实体屏显示；期间画面可能闪动。";
                result.En = "The physical and virtual displays are mirrored; independent scaling is not verified.\r\nSetup can temporarily extend the virtual display, match it, then return to physical display only. The screen may flicker.";
            }
            result.Diagnostics = "virtual_mode_missing=" + missing + "; cloned=" + cloned + "; metrics_unavailable=" + metricsUnavailable +
                "; required=" + required + "; listed=" + String.Join(",", modes ?? new string[0]);
            return result;
        }
        private static bool IsCurrentClone(List<Output> outputs)
        {
            // DATABASE_CURRENT supplies a topology id, not an APPLY. Match the
            // returned monitor identities against the live query. Cross-adapter
            // clones can use GPU proxy target/source ids in the database.
            IntPtr topology = Marshal.AllocHGlobal(sizeof(uint));
            try {
                for (int attempt = 0; attempt < 3; attempt++) {
                    uint pc, mc;
                    int error = GetDisplayConfigBufferSizes(4, out pc, out mc);
                    if (error != 0 || pc > 256 || mc > 1024) return false;
                    var paths = new DisplayBackend.PathInfo[pc]; var modes = new DisplayBackend.ModeInfo[mc];
                    error = QueryDisplayConfig(4, ref pc, paths, ref mc, modes, topology);
                    if (error == 122) continue;
                    if (error != 0 || pc > paths.Length || mc > modes.Length || Marshal.ReadInt32(topology) != 2) return false;
                    var active = new List<string>(); var saved = new List<string>();
                    foreach (var output in outputs) if (output.Active) active.Add(output.Device);
                    for (int i = 0; i < pc; i++) {
                        var name = new DisplayBackend.TargetName { Header = Header(2, typeof(DisplayBackend.TargetName), paths[i].Target.Adapter, paths[i].Target.Id) };
                        if (GetTargetName(ref name) != 0 || String.IsNullOrWhiteSpace(name.DevicePath)) return false;
                        saved.Add(name.DevicePath);
                    }
                    return SameCloneDisplays(active.ToArray(), saved.ToArray());
                }
                return false;
            } finally { Marshal.FreeHGlobal(topology); }
        }
        internal static bool SameCloneDisplays(string[] active, string[] saved)
        {
            if (active == null || saved == null || active.Length == 0 || active.Length != saved.Length) return false;
            var devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string device in active) if (String.IsNullOrWhiteSpace(device) || !devices.Add(device)) return false;
            foreach (string device in saved) if (String.IsNullOrWhiteSpace(device) || !devices.Remove(device)) return false;
            return devices.Count == 0;
        }
        private static string Topology(List<Output> outputs)
        {
            var tokens = new List<string>();
            foreach (var o in outputs) tokens.Add(o.Device + "|" + o.Adapter + "|" + o.Active + "|" + o.Width + "|" + o.Height +
                "|" + o.Path.Target.Technology + "|" + o.Path.Target.Rotation + "|" + o.Source);
            tokens.Sort(StringComparer.Ordinal); return String.Join(";", tokens);
        }
        // Only the native array storage is shared between the two reads of one probe.
        // Output objects contain copied values and never retain either array.
        private sealed class OutputBuffers
        {
            internal DisplayBackend.PathInfo[] Paths;
            internal DisplayBackend.ModeInfo[] Modes;
        }

        private static List<Output> ReadOutputs() { return ReadOutputsInto(new OutputBuffers()); }

        private static List<Output> ReadOutputsInto(OutputBuffers buffers)
        {
            DisplayBackend.CheckLayout();
            const uint flags = DisplayBackend.QueryAll | DisplayBackend.QueryVirtualAware;
            uint pc = 0, mc = 0;
            int error = 122;
            for (int i = 0; i < 3 && error == 122; i++) {
                error = GetDisplayConfigBufferSizes(flags, out pc, out mc);
                if (error == 122) continue;
                if (error != 0) throw VirtualModeNotReadyException.CcdError("GetDisplayConfigBufferSizes", error);
                if (!DisplayBackend.IsQueryBufferWithinLimits(DisplayBackend.QueryAll, pc, mc))
                    throw new InvalidOperationException("显示配置规模超限 / Display topology is too large.");
                if (buffers.Paths == null || buffers.Paths.Length != pc) buffers.Paths = new DisplayBackend.PathInfo[pc];
                if (buffers.Modes == null || buffers.Modes.Length != mc) buffers.Modes = new DisplayBackend.ModeInfo[mc];
                error = QueryDisplayConfig(flags, ref pc, buffers.Paths, ref mc, buffers.Modes, IntPtr.Zero);
            }
            if (error != 0) throw VirtualModeNotReadyException.CcdError("QueryDisplayConfig", error);
            var paths = buffers.Paths;
            var modes = buffers.Modes;
            var result = new List<Output>();
            for (int i = 0; i < pc; i++) {
                var p = paths[i];
                bool active = (p.Flags & 1) != 0;
                if (p.Target.Available == 0 || (p.Target.Status & 0x20) != 0) {
                    if (active) throw new InvalidOperationException("活动显示输出不可用或无法核实。 / An active output cannot be verified.");
                    continue;
                }
                var name = new DisplayBackend.TargetName { Header = Header(2, typeof(DisplayBackend.TargetName), p.Target.Adapter, p.Target.Id) };
                var adapter = new DisplayBackend.AdapterName { Header = Header(4, typeof(DisplayBackend.AdapterName), p.Target.Adapter, 0) };
                int targetError = GetTargetName(ref name), adapterError = GetAdapterName(ref adapter);
                if (targetError != 0 || adapterError != 0) {
                    if (active) throw VirtualModeNotReadyException.CcdError("Cannot verify display identity", targetError, adapterError);
                    continue;
                }
                if (String.IsNullOrEmpty(name.DevicePath) || String.IsNullOrEmpty(adapter.DevicePath)) {
                    if (active) throw new InvalidOperationException("活动显示设备身份未知。 / An active display has no verified device identity.");
                    continue;
                }
                Output existing = result.Find(delegate(Output o) { return o.Device == name.DevicePath; });
                if (active && existing != null && existing.Active)
                    throw new InvalidOperationException("活动显示设备身份重复。 / Duplicate active display identity.");
                if (existing != null && (!active || existing.Active)) continue;
                if (existing != null) result.Remove(existing);
                var output = new Output { Path = p, Device = name.DevicePath, Adapter = adapter.DevicePath, Active = active };
                output.Mtt = IsExactMtt(adapter.DevicePath);
                output.Physical = !output.Mtt && IsHardwareDisplayAdapter(adapter.DevicePath) &&
                    DisplayBackend.IsPhysical(p.Target.Technology, adapter.DevicePath);
                if (active) {
                    uint index = DisplayBackend.SourceIndex(p);
                    if (index >= mc || modes[index].InfoType != 1 || modes[index].Id != p.Source.Id ||
                        modes[index].Adapter.Low != p.Source.Adapter.Low || modes[index].Adapter.High != p.Source.Adapter.High)
                        throw new InvalidOperationException("显示源模式无法核实 / Source mode cannot be verified.");
                    output.Width = modes[index].Source.Width; output.Height = modes[index].Source.Height;
                    output.SourceX = modes[index].Source.X; output.SourceY = modes[index].Source.Y;
                    var source = new DisplayBackend.SourceName { Header = Header(1, typeof(DisplayBackend.SourceName), p.Source.Adapter, p.Source.Id) };
                    int sourceError = GetSourceName(ref source);
                    if (sourceError != 0) throw VirtualModeNotReadyException.CcdError("Source identity cannot be verified", sourceError);
                    output.Source = source.GdiName;
                }
                result.Add(output);
            }
            return result;
        }
        internal sealed class ActiveModeSample
        {
            internal bool Primary;
            internal uint Dpi;
            internal int ScaleFactorPercent, ScaleFactorError;
            internal string Failure;
        }

        internal static void ReadDesktopModes(List<Output> physical, Func<Action<IntPtr, MonitorInfo>, bool> enumerate,
            Action<IntPtr, MonitorInfo, ActiveModeSample> sampleMode)
        {
            if (physical.Count == 0) return;
            var samples = new Dictionary<string, ActiveModeSample>(StringComparer.OrdinalIgnoreCase);
            foreach (var output in physical) {
                if (!String.IsNullOrEmpty(output.Source) && !samples.ContainsKey(output.Source))
                    samples.Add(output.Source, new ActiveModeSample());
            }
            bool enumerated = enumerate((monitor, info) => {
                ActiveModeSample sample;
                if (info.Device != null && samples.TryGetValue(info.Device, out sample))
                    sampleMode(monitor, info, sample);
            });
            foreach (var output in physical) {
                ActiveModeSample sample = null;
                if (output.Source != null) samples.TryGetValue(output.Source, out sample);
                ApplyActiveMode(output, sample, enumerated);
            }
        }

        private static void ReadActiveMode(Output output)
        {
            var sample = new ActiveModeSample();
            bool enumerated = EnumerateMonitors((monitor, info) => {
                if (String.Equals(info.Device, output.Source, StringComparison.OrdinalIgnoreCase))
                    SampleMonitorMode(monitor, info, sample);
            });
            ApplyActiveMode(output, sample, enumerated);
        }

        private static bool EnumerateMonitors(Action<IntPtr, MonitorInfo> visit)
        {
            MonitorEnum callback = delegate(IntPtr monitor, IntPtr dc, ref Rect bounds, IntPtr data) {
                var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
                if (GetMonitorInfo(monitor, ref info)) visit(monitor, info);
                return true;
            };
            return EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        }

        private static void SampleMonitorMode(IntPtr monitor, MonitorInfo info, ActiveModeSample sample)
        {
            sample.Primary = (info.Flags & 1) != 0;
            // A private, never-shown PMv2 window measures effective DPI on its own monitor.
            IntPtr window = CreateWindowEx(0x08000080, "STATIC", "ScreenOffTray DPI probe", 0x80000000,
                info.Monitor.Left + 8, info.Monitor.Top + 8, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (window == IntPtr.Zero) { sample.Failure = "CreateWindowEx failed: " + Marshal.GetLastWin32Error(); return; }
            try {
                uint x = GetDpiForWindow(window);
                int awareness = GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(window));
                bool sameMonitor = MonitorFromWindow(window, 0) == monitor;
                int scale;
                int scaleError = GetScaleFactorForMonitor(monitor, out scale);
                sample.ScaleFactorPercent = scale; sample.ScaleFactorError = scaleError;
                sample.Failure = "source={0}; GetDpiForWindow=" + x + "; awareness=" + awareness +
                    "; monitor_match=" + sameMonitor + "; scale_hr=" + scaleError + "; scale=" + scale;
                // The resource scale-factor API is diagnostic only. Keep the last
                // valid window DPI if another monitor with the same source fails.
                if (awareness == 2 && sameMonitor && x >= 96 && x <= 768) sample.Dpi = x;
            } finally { DestroyWindow(window); }
        }

        private static void ApplyActiveMode(Output output, ActiveModeSample sample, bool enumerated)
        {
            if (!enumerated || sample == null || sample.Dpi == 0 || output.Width == 0 || output.Height == 0) {
                string failure = sample == null || sample.Failure == null ? "No active monitor matched source " + output.Source :
                    String.Format(sample.Failure, output.Source);
                throw new InvalidOperationException("实际分辨率/缩放无法可靠读取 / Actual resolution or scale could not be reliably read. " + failure);
            }
            output.Primary = sample.Primary;
            output.ScaleFactorPercent = sample.ScaleFactorPercent;
            output.ScaleFactorError = sample.ScaleFactorError;
            output.Dpi = sample.Dpi;
        }

        private static List<string> ListedResolutions(string source, bool requireComplete = false)
        {
            var modes = new List<string>();
            for (int i = 0; i < 1024; i++) {
                var mode = new DevMode { Size = (ushort)Marshal.SizeOf(typeof(DevMode)) };
                if (!EnumDisplaySettingsEx(source, i, ref mode, 0)) return modes;
                string dimensions = mode.Width + "x" + mode.Height;
                if (mode.Width > 0 && mode.Height > 0 && !modes.Contains(dimensions)) modes.Add(dimensions);
            }
            if (requireComplete) throw new InvalidOperationException("虚拟模式列表未能完整读取 / Could not read the complete virtual mode list.");
            return modes;
        }
        internal static bool IsOwnedMtt(string adapterPath)
        {
            string instance = DisplayBackend.RootInstancePath(adapterPath);
            if (instance == null || !instance.StartsWith(@"ROOT\SCREENOFFTRAYVDD\", StringComparison.OrdinalIgnoreCase) ||
                !IsExactMtt(adapterPath)) return false;
            using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + instance)) {
                string marker = key == null ? null : key.GetValue("LocationInformation") as string;
                const string prefix = "ScreenOffTray:";
                Guid token;
                return marker != null && marker.StartsWith(prefix, StringComparison.Ordinal) &&
                    Guid.TryParseExact(marker.Substring(prefix.Length), "N", out token) && token != Guid.Empty &&
                    String.Equals(key.GetValue("ClassGUID") as string, "{4d36e968-e325-11ce-bfc1-08002be10318}", StringComparison.OrdinalIgnoreCase);
            }
        }

        internal static bool IsExactMtt(string adapterPath)
        {
            string instance = DisplayBackend.RootInstancePath(adapterPath);
            if (instance == null) return false;
            using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + instance)) {
                var ids = key == null ? null : key.GetValue("HardwareID") as string[];
                if (ids != null) foreach (string id in ids)
                    if (String.Equals(id, @"Root\MttVDD", StringComparison.OrdinalIgnoreCase) || String.Equals(id, "MttVDD", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        private static string DriverVersion(string adapterPath)
        {
            string instance = DisplayBackend.RootInstancePath(adapterPath);
            using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + instance)) {
                string driver = key == null ? null : key.GetValue("Driver") as string;
                if (String.IsNullOrEmpty(driver)) throw new InvalidOperationException("无法核实驱动配置身份 / Cannot verify driver profile identity.");
                using (var config = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + driver))
                    return driver + "|" + (config == null ? "" : Convert.ToString(config.GetValue("DriverVersion")));
            }
        }
        private static DisplayBackend.DeviceHeader Header(uint type, Type structure, DisplayBackend.Luid adapter, uint id)
        { return new DisplayBackend.DeviceHeader { Type = type, Size = (uint)Marshal.SizeOf(structure), Adapter = adapter, Id = id }; }
        [StructLayout(LayoutKind.Sequential)] internal struct Rect { internal int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct MonitorInfo
        { internal int Size; internal Rect Monitor, Work; internal uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Device; }
        private delegate bool MonitorEnum(IntPtr monitor, IntPtr dc, ref Rect bounds, IntPtr data);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct DevMode
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string DeviceName;
            internal ushort SpecVersion, DriverVersion, Size, DriverExtra;
            internal uint Fields;
            internal int PositionX, PositionY;
            internal uint Orientation, FixedOutput;
            internal short Color, Duplex, YResolution, TTOption, Collate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string FormName;
            internal ushort LogPixels;
            internal uint BitsPerPixel, Width, Height, Flags, Frequency, ICMMethod, ICMIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
        }
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DisplayBackend.PathInfo[] paths, ref uint modeCount, [Out] DisplayBackend.ModeInfo[] modes, IntPtr topology);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", CharSet = CharSet.Unicode)] private static extern int GetTargetName(ref DisplayBackend.TargetName name);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", CharSet = CharSet.Unicode)] private static extern int GetAdapterName(ref DisplayBackend.AdapterName name);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", CharSet = CharSet.Unicode)] private static extern int GetSourceName(ref DisplayBackend.SourceName name);
        [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnum callback, IntPtr data);
        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
        [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsExW", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsEx(string source, int index, ref DevMode mode, uint flags);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);
        [DllImport("user32.dll")] private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr context);
        [DllImport("shcore.dll")] private static extern int GetScaleFactorForMonitor(IntPtr monitor, out int scale);
    }
}
