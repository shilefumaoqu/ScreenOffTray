using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace OledPrototype
{
    public sealed class DisplayTarget
    {
        public string Name;
        public string DevicePath;
        public string AdapterPath;
        public uint Technology;
        public bool Available;
        public bool Active;
    }

    internal sealed class DisplayConfigAccessDeniedException : InvalidOperationException
    {
        internal const int ErrorCode = 5;
        internal DisplayConfigAccessDeniedException(string operation)
            : base(operation + ": Windows error " + ErrorCode + " (" + new Win32Exception(ErrorCode).Message + ")") { }
    }

    internal class DisplayConfigNotReadyException : InvalidOperationException
    {
        internal DisplayConfigNotReadyException(string message) : base(message) { }

        internal static bool IsTemporaryError(int error)
        { return error == 21 || error == 122 || error == 1167; }
    }

    internal sealed class VirtualModeValidationException : InvalidOperationException
    {
        internal readonly DisplayBackend.PathInfo Path;
        internal readonly uint Width, Height;

        internal VirtualModeValidationException(string message, DisplayBackend.PathInfo path, uint width, uint height)
            : base(message) { Path = path; Width = width; Height = height; }
    }

    // Windows CCD backend. Construction and the pure helpers have no native side
    // effects. Prepare uses queries + VALIDATE only; TurnOff/Restore/Recover are
    // the explicit, display-changing entry points. No database flags are used.
    // Serializes this instance only: the caller owns cross-process/watchdog/UI
    // coordination, recovery-file lifetime, and confirmation of actual OLED power.
    public sealed class DisplayBackend
    {
        internal const uint Active = 1, VirtualMode = 8, Invalid = 0xffffffff;
        internal const uint QueryAll = 1, QueryActive = 2, QueryVirtualAware = 0x10;
        internal const uint UseSupplied = 0x20, ValidateFlag = 0x40,
            ApplyFlag = 0x80, AllowChanges = 0x400, SetVirtualAware = 0x8000;
        internal const uint BaseSetFlags = UseSupplied | SetVirtualAware;
        internal const int MaxPaths = 256, MaxModes = 1024, MaxFileBytes = 1024 * 1024;
        private const int MaxAllPathsQueryBufferBytes = 1024 * 1024;
        private const ulong RecoveryMagic = 0x3144434344454c4fUL;
        private const uint RecoveryVersion = 1;
        private readonly object sync = new object();
        private Snapshot original;
        private Plan prepared;
        private bool offAttempted;
        private bool desktopBaseline;
        private bool restoredVerified;

        public bool IsPrepared { get { lock (sync) { return prepared != null && !offAttempted; } } }
        public bool HasRecoverySnapshot { get { lock (sync) { return original != null; } } }
        public bool RestorationVerified { get { lock (sync) { return restoredVerified; } } }
        public bool ValidationAllowsChanges
        {
            get { lock (sync) { return prepared != null && prepared.AllowModeChanges; } }
        }
        public string PreparationSummary
        {
            get
            {
                lock (sync)
                {
                    if (prepared == null) return "尚未完成只读准备。";
                    SourceMode s = prepared.Modes[0].Source;
                    return String.Format("virtual={0}; source={1}x{2} @ ({3},{4}); {5}; " +
                        "仅VALIDATE通过，尚不证明显示切换或OLED断电。", prepared.DevicePath,
                        s.Width, s.Height, s.X, s.Y, prepared.ValidationDescription);
                }
            }
        }

        public static List<DisplayTarget> ListTargets()
        {
            CheckLayout();
            List<Route> routes = ReadRoutes(Query(QueryAll));
            List<DisplayTarget> result = new List<DisplayTarget>();
            foreach (Route route in routes)
            {
                DisplayTarget item = result.Find(delegate(DisplayTarget t)
                {
                    return !String.IsNullOrEmpty(t.DevicePath)
                        ? SameText(t.DevicePath, route.Device.DevicePath)
                        : String.IsNullOrEmpty(route.Device.DevicePath) &&
                          t.Technology == route.Device.Technology && SameText(t.AdapterPath, route.Device.AdapterPath);
                });
                if (item == null)
                {
                    result.Add(new DisplayTarget {
                        Name = route.Device.Name, DevicePath = route.Device.DevicePath,
                        AdapterPath = route.Device.AdapterPath, Technology = route.Device.Technology,
                        Available = route.Device.Available, Active = route.Device.Active });
                }
                else
                {
                    item.Available |= route.Device.Available;
                    item.Active |= route.Device.Active;
                }
            }
            return result;
        }

        public void Prepare(string targetDevicePath)
        { PrepareCore(targetDevicePath, false, false); }

        internal void Prepare(string targetDevicePath, bool allowMultiScreen)
        { PrepareCore(targetDevicePath, allowMultiScreen, true); }

        private void PrepareCore(string targetDevicePath, bool allowMultiScreen, bool desktopOnly)
        {
            lock (sync)
            {
                if (original != null)
                    throw new InvalidOperationException("仍保留旧恢复快照。先Restore并核验，" +
                        "或在原拓扑未变时直接ConfirmRestored；确认成功后才能再次Prepare。");
                if (String.IsNullOrWhiteSpace(targetDevicePath))
                    throw new ArgumentException("必须显式指定虚拟输出的完整DevicePath。", "targetDevicePath");
                CheckLayout();
                Snapshot baseline = CaptureActive();
                List<Route> routes = ReadRoutes(Query(QueryAll));
                Plan plan = BuildPlan(baseline, routes, targetDevicePath, allowMultiScreen);
                if (desktopOnly) {
                    VerifyPhysicalDesktop(baseline);
                    ValidateRestore(baseline, routes);
                }
                ValidatePlan(plan, !desktopOnly && !plan.MultiScreen);
                if (!desktopOnly && plan.MultiScreen) ValidateRestore(baseline, routes);
                VerifySwitchSnapshot(baseline, CaptureActive(), desktopOnly || plan.MultiScreen);
                // No snapshot replacement until the complete read-only preparation
                // and final topology recheck have succeeded.
                original = baseline;
                desktopBaseline = desktopOnly;
                prepared = plan;
                managedOff = null;
                pendingOffPlan = null;
                pendingOffProof = null;
                deferredProofSealedVersion = long.MinValue;
                deferredProofFailover = false;
                offAttempted = false;
                restoredVerified = false;
            }
        }

        public void SaveRecovery(string path)
        {
            lock (sync)
            {
                RequireSnapshot();
                byte[] data;
                using (MemoryStream memory = new MemoryStream())
                {
                    WriteSnapshot(memory, original);
                    if (memory.Length > MaxFileBytes)
                        throw new InvalidDataException("恢复快照超过文件大小限制 / Recovery snapshot exceeds the file size limit.");
                    data = memory.ToArray();
                }
                string destination = Path.GetFullPath(path);
                if (File.Exists(destination))
                    throw new IOException("恢复文件已存在，拒绝覆盖：" + destination);
                // Same-directory rename publishes only a fully flushed snapshot.
                // File.Move refuses replacement even if another writer won a race.
                string temporary = destination + ".tmp-" + Guid.NewGuid().ToString("N");
                bool ownedTemporary = false;
                try
                {
                    using (FileStream stream = new FileStream(temporary, FileMode.CreateNew,
                        FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough))
                    {
                        ownedTemporary = true;
                        stream.Write(data, 0, data.Length);
                        stream.Flush(true);
                    }
                    File.Move(temporary, destination);
                    ownedTemporary = false;
                }
                finally
                {
                    if (ownedTemporary)
                    {
                        // Do not obscure the save error if temporary cleanup fails.
                        try { File.Delete(temporary); } catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
            }
        }

        public void TurnOff()
        {
            TurnOff(apply => { apply(); return true; });
        }

        private Snapshot managedOff;
        private Snapshot pendingOffPlan;
        private string pendingOffProof;
        private long deferredProofSealedVersion = long.MinValue;
        private long deferredProofSealToken;
        private bool deferredProofFailover;
        internal bool NeedsDeferredOffProofSeal(long topologyVersion)
        { lock (sync) return pendingOffProof != null && deferredProofSealedVersion != topologyVersion; }
        internal long BeginDeferredOffProofSeal() { lock (sync) return ++deferredProofSealToken; }
        internal void EnableDeferredOffProofFailover()
        { lock (sync) if (pendingOffProof != null) deferredProofFailover = true; }
        internal void CancelDeferredOffProofSeal(long token)
        { lock (sync) if (deferredProofSealToken == token) ++deferredProofSealToken; }
        private bool IsDeferredOffProofSealCurrent(long token)
        { lock (sync) return deferredProofSealToken == token; }

        internal void CompleteManagedRestoreEvidence()
        {
            lock (sync) {
                pendingOffPlan = null;
                pendingOffProof = null;
                deferredProofSealedVersion = long.MinValue;
                deferredProofFailover = false;
            }
        }

        internal bool TurnOff(Func<Action, bool> submit, string proof = null, Func<long> topologyVersion = null)
        {
            lock (sync)
            {
                RequireSnapshot();
                if (prepared == null || offAttempted)
                    throw new InvalidOperationException("本次准备已使用或不完整；先恢复并确认，不能重复切换。");
                // Refresh availability and validation without replacing the original.
                VerifySwitchSnapshot(original, CaptureActive(), desktopBaseline || prepared.MultiScreen);
                List<Route> routes = ReadRoutes(Query(QueryAll));
                Plan current = BuildPlan(original, routes, prepared.DevicePath, prepared.MultiScreen);
                if (desktopBaseline && (!SameText(current.AdapterPath, prepared.AdapterPath) ||
                    !SameRoute(current.Paths[0], prepared.Paths[0])))
                    throw new InvalidOperationException("The verified virtual output route changed before screen-off.");
                ValidatePlan(current, false);
                if (desktopBaseline || current.MultiScreen) ValidateRestore(original, routes);
                if (!current.MultiScreen) VerifySnapshot(original, CaptureActive());
                Snapshot expected = new Snapshot { Paths = current.Paths, Modes = current.Modes,
                    DevicePaths = new[] { current.DevicePath }, AdapterPaths = new[] { current.AdapterPath } };
                if (proof == null)
                    ValidateOffPlan(expected);
                else if (!SaveOffPlan(proof + ".plan", expected))
                    throw new IOException("无法写入关屏恢复计划，未执行关屏。");
                if (desktopBaseline || current.MultiScreen) VerifySwitchSnapshot(original, CaptureActive(), true);
                if (!submit(delegate {
                    offAttempted = true;
                    restoredVerified = false;
                    prepared = current;
                    // Keep the recovery plan as soon as APPLY takes ownership.
                    managedOff = expected;
                    pendingOffPlan = expected;
                    pendingOffProof = proof;
                    deferredProofSealedVersion = long.MinValue;
                    Set(current.Paths, current.Modes, BaseSetFlags | ApplyFlag, "切换到指定virtual-only拓扑");
                })) return false;
                // A failed APPLY/readback keeps the snapshot with the session
                // and its guard. Recovery must acquire its own scene permission.
                Snapshot actual = null;
                Exception last = null;
                long sealVersion = 0;
                for (int attempt = 0; attempt < 4; attempt++) {
                    try {
                        long readVersion = topologyVersion == null ? 0 : topologyVersion();
                        actual = CaptureActive();
                        VerifyOff(current, actual);
                        if (topologyVersion != null && topologyVersion() != readVersion)
                            throw new InvalidOperationException("显示拓扑在关屏回读期间发生变化。");
                        sealVersion = readVersion;
                        last = null;
                        break;
                    } catch (Exception ex) {
                        last = ex;
                        if (attempt < 3) Thread.Sleep(250);
                    }
                }
                if (last != null) throw new InvalidOperationException("关屏后暂时无法回读显示布局，等待只读复核。", last);
                if (proof != null) {
                    if (!MatchesManagedRoute(expected, actual))
                        throw new InvalidOperationException("关屏后回读的路径、方向或显示缩放与计划不一致。");
                    ValidateOffProof(actual);
                    bool saved = false;
                    string proofHash = null;
                    try {
                        saved = SaveOffProofWithHash(proof, actual,
                            topologyVersion == null ? (Func<bool>)null : () => topologyVersion() == sealVersion,
                            out proofHash);
                    } catch (Exception ex) {
                        System.Diagnostics.Trace.WriteLine("off_proof_initial_save_failed: " + ex.Message);
                    }
                    if (saved && topologyVersion != null && topologyVersion() != sealVersion) {
                        try { File.Delete(proof); } catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                        saved = false;
                    }
                    if (saved && !PublishOffProofReady(proof, null, proofHash)) saved = false;
                    if (saved) {
                        managedOff = actual;
                        pendingOffProof = null;
                        pendingOffPlan = null;
                    }
                }
                return true;
            }
        }

        internal enum OriginalOutput
        { ManagedOff, ManagedOffUnsealed, External, ActiveWithDifferentLayout, Restored, PhysicalFallback }

        internal delegate OriginalOutput ReadOffOutput(out string physicalIdentity);

        internal ReadOffOutput CreateOffObservation(Func<bool> verifyScene, Func<long> topologyVersion)
        {
            lock (sync)
            {
                Snapshot baseline = original;
                Plan expected = prepared;
                // The query uses the captured plan with no instance lock. A
                // slow display driver must not delay Restore or its watchdog.
                return delegate(out string physicalIdentity) {
                    physicalIdentity = null;
                    Snapshot off;
                    Snapshot pendingPlan;
                    bool deferred;
                    bool failover;
                    lock (sync) {
                        off = managedOff;
                        deferred = pendingOffProof != null;
                        pendingPlan = pendingOffPlan;
                        failover = deferredProofFailover;
                    }
                    Snapshot current = CaptureActive();
                    if (expected.MultiScreen) {
                        physicalIdentity = PhysicalFallbackKey(baseline, current);
                        if (physicalIdentity != null) return OriginalOutput.PhysicalFallback;
                    }
                    if (deferred && failover && MatchesDeferredManagedOff(pendingPlan, current))
                        return OriginalOutput.ManagedOff;
                    if (deferred && NeedsDeferredOffProofSeal(topologyVersion()) &&
                        (MatchesManagedOff(off, current) || MatchesDeferredManagedOff(pendingPlan, current)))
                        return OriginalOutput.ManagedOffUnsealed;
                    OriginalOutput output = ObserveOffOutput(baseline, expected, off, current, CaptureActive, verifyScene, out physicalIdentity);
                    if (output != OriginalOutput.ManagedOff && deferred &&
                        NeedsDeferredOffProofSeal(topologyVersion()) && MatchesDeferredManagedOff(pendingPlan, current))
                        output = OriginalOutput.ManagedOffUnsealed;
                    return output;
                };
            }
        }

        internal bool TrySealDeferredOffProof(long expectedTopologyVersion, Func<long> currentTopologyVersion,
            long sealToken)
        {
            string proof;
            Snapshot expected;
            lock (sync) {
                proof = pendingOffProof;
                expected = pendingOffPlan;
            }
            if (proof == null || expected == null || !IsDeferredOffProofSealCurrent(sealToken) ||
                currentTopologyVersion() != expectedTopologyVersion) return false;
            Snapshot current = CaptureActive();
            if (!IsDeferredOffProofSealCurrent(sealToken) ||
                !CanSealDeferredOffProof(proof, expectedTopologyVersion, currentTopologyVersion(), expected, current)) return false;
            Func<bool> canPublish = () => IsDeferredOffProofSealCurrent(sealToken) &&
                currentTopologyVersion() == expectedTopologyVersion;
            bool saved;
            string proofHash;
            try {
                saved = SaveOffProofWithHash(proof, current, canPublish, out proofHash);
            } catch (Exception ex) {
                System.Diagnostics.Trace.WriteLine("off_proof_deferred_save_failed: " + ex.Message);
                return false;
            }
            if (!saved) return false;
            if (!PublishOffProofReady(proof, canPublish, proofHash) ||
                !canPublish()) {
                return false;
            }
            lock (sync) {
                if (!canPublish() || pendingOffProof != proof || deferredProofSealToken != sealToken) {
                    return false;
                }
                managedOff = current;
                deferredProofSealedVersion = expectedTopologyVersion;
                pendingOffPlan = null;
                pendingOffProof = null;
                deferredProofFailover = false;
                return true;
            }
        }

        internal static bool CanSealDeferredOffProof(string proof, long expectedTopologyVersion,
            long currentTopologyVersion, Snapshot expected, Snapshot current)
        {
            return proof != null && expected != null && expectedTopologyVersion == currentTopologyVersion &&
                MatchesDeferredManagedOff(expected, current);
        }

        internal static OriginalOutput ObserveOffOutput(Snapshot baseline, Plan expected, Snapshot off, Func<Snapshot> capture, Func<bool> verifyScene)
        {
            Snapshot current = capture();
            string physicalIdentity;
            return ObserveOffOutput(baseline, expected, off, current, capture, verifyScene, out physicalIdentity);
        }

        internal static OriginalOutput ObserveOffOutput(Snapshot baseline, Plan expected, Snapshot off, Snapshot current,
            Func<Snapshot> capture, Func<bool> verifyScene, out string physicalIdentity)
        {
            physicalIdentity = null;
            if (MatchesManagedOff(off, current)) return OriginalOutput.ManagedOff;
            if (!HasOriginalPhysicalOutput(baseline, expected, current)) return OriginalOutput.External;
            if (HasRestoredSnapshot(baseline, current)) {
                if (verifyScene == null) return OriginalOutput.Restored;
                // Effective DPI is independent of CCD timing. Bracket the
                // scene proof and classify any takeover during that check.
                bool sceneVerified = verifyScene();
                current = capture();
                if (sceneVerified && HasRestoredSnapshot(baseline, current)) return OriginalOutput.Restored;
                if (MatchesManagedOff(off, current)) return OriginalOutput.ManagedOff;
                if (!HasOriginalPhysicalOutput(baseline, expected, current)) return OriginalOutput.External;
            }

            physicalIdentity = PhysicalLayoutIdentity(current);
            return OriginalOutput.ActiveWithDifferentLayout;
        }

        private static string PhysicalLayoutIdentity(Snapshot snapshot)
        {
            var routes = new string[snapshot.Paths.Length];
            for (int i = 0; i < routes.Length; i++) {
                PathInfo path = snapshot.Paths[i];
                SourceMode source = GetSource(snapshot, path);
                routes[i] = String.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "{0}\n{1}\n{2}:{3}:{4}/{5}:{6}:{7}\n{8},{9} {10}x{11}/{12}/{13}/{14}",
                    snapshot.DevicePaths[i], snapshot.AdapterPaths[i], path.Source.Adapter.High, path.Source.Adapter.Low, path.Source.Id,
                    path.Target.Adapter.High, path.Target.Adapter.Low, path.Target.Id,
                    source.X, source.Y, source.Width, source.Height, source.PixelFormat, path.Target.Rotation, path.Target.Scaling);
            }
            Array.Sort(routes, StringComparer.OrdinalIgnoreCase);
            return String.Join("\n", routes);
        }

        // Normal wake can switch only from the output held by this off session.
        // Read-only relinquishment of the original scene belongs to the observer.
        internal bool TryRestoreManaged(Func<Func<bool>, bool> submit, Func<bool> current, Action applying)
        {
            lock (sync)
            {
                RequireSnapshot();
                // No restore may consume an off proof that has not yet passed
                // the delayed version-checked persistence boundary.
                if (pendingOffProof != null && !deferredProofFailover) return false;
                offAttempted = true;
                restoredVerified = false;
                Snapshot target = deferredProofFailover ? pendingOffPlan : managedOff;
                Func<Snapshot,Snapshot,bool> matches = deferredProofFailover
                    ? (Func<Snapshot,Snapshot,bool>)MatchesDeferredManagedOff : MatchesManagedOff;
                return TryRestoreOwned(original, target, matches, submit, current, applying);
            }
        }

        internal static bool TryApplyManagedRestore(Snapshot off, Func<Snapshot> capture,
            Action validate, Action apply, Func<Func<bool>, bool> submit, Func<bool> current)
        {
            return TryApplyManagedRestore(off, MatchesManagedOff, capture, validate, apply, submit, current);
        }

        private static bool TryApplyManagedRestore(Snapshot off, Func<Snapshot,Snapshot,bool> matches,
            Func<Snapshot> capture, Action validate, Action apply, Func<Func<bool>, bool> submit, Func<bool> current)
        {
            if (!current() || !matches(off, capture())) return false;
            validate();
            // CCD has no conditional APPLY. Reconfirm after admission and
            // reject a topology change reported during that final read.
            return submit(delegate {
                if (!current() || !matches(off, capture()) || !current()) return false;
                apply();
                return true;
            });
        }

        internal static bool MatchesManagedOff(Snapshot off, Snapshot current)
        {
            if (!MatchesManagedRoute(off, current)) return false;
            PathInfo expected = off.Paths[0], actual = current.Paths[0];
            uint target = TargetIndex(expected);
            if (target == Invalid || target == 0xffff) return false;
            return SameRatio(expected.Target.Refresh, actual.Target.Refresh) &&
                expected.Target.ScanLine == actual.Target.ScanLine &&
                SameSignal(GetTarget(off, expected), GetTarget(current, actual)) &&
                SameDesktopImage(off, expected, current, actual);
        }

        internal static bool MatchesDeferredManagedOff(Snapshot expected, Snapshot current)
        {
            if (!MatchesManagedRoute(expected, current)) return false;
            try {
                ValidateOffProof(current);
                return true;
            } catch (Exception) {
                return false;
            }
        }

        private static bool MatchesManagedRoute(Snapshot off, Snapshot current)
        {
            if (off == null) return false;
            ValidateArrayShapes(current);
            if (current.Paths.Length != 1 || !SameText(current.DevicePaths[0], off.DevicePaths[0]) ||
                !SameText(current.AdapterPaths[0], off.AdapterPaths[0])) return false;
            PathInfo expected = off.Paths[0], actual = current.Paths[0];
            // Without a target mode, Windows may choose the path's output scaling.
            // The actual route and source mode must still match the submitted plan.
            return SameRoute(expected, actual) && actual.Target.Available != 0 &&
                actual.Target.Technology == expected.Target.Technology &&
                actual.Target.Rotation == expected.Target.Rotation &&
                (expected.Target.ModeIndex == Invalid || actual.Target.Scaling == expected.Target.Scaling) &&
                SameSource(GetSource(off, expected), GetSource(current, actual));
        }

        internal static bool TryRecoverManaged(Snapshot snapshot, Snapshot off, Func<bool> cancelled, Action applying)
        {
            return TryRestoreOwned(snapshot, off, MatchesManagedOff, action => action(), () => !cancelled(),
                applying);
        }

        internal static bool TryRecoverPlanned(Snapshot snapshot, Snapshot off, Func<bool> cancelled, Action applying)
        {
            return TryRestoreOwned(snapshot, off, MatchesDeferredManagedOff, action => action(), () => !cancelled(),
                applying);
        }

        private static bool TryRestoreOwned(Snapshot original, Snapshot off, Func<Snapshot, Snapshot, bool> matches,
            Func<Func<bool>, bool> submit, Func<bool> current, Action applying)
        {
            Snapshot desired = null;
            return TryApplyManagedRestore(off, matches, CaptureActive, () => desired = PlanOwnedRestore(original),
                delegate { applying(); SetOriginal(desired); }, commit => submit(delegate {
                    if (!current() || FindMissingRestoreRoute(desired, ReadRoutes(Query(QueryAll))) >= 0) return false;
                    return commit();
                }), current);
        }

        internal static string PhysicalFallbackKey(Snapshot original)
        { return original.Paths.Length > 1 ? PhysicalFallbackKey(original, CaptureActive()) : null; }

        internal static string PhysicalFallbackKey(Snapshot original, Snapshot actual)
        {
            if (original == null || actual == null) return null;
            try {
                ValidateSnapshot(original, true);
                ValidateSnapshot(actual, true);
                if (CountPhysical(original) < 2) return null;
                if (actual.Paths.Length >= original.Paths.Length) return null;
                int[] originalIndexes = new int[actual.Paths.Length];
                HashSet<int> used = new HashSet<int>();
                int anchor = -1;
                for (int i = 0; i < actual.Paths.Length; i++) {
                    if (!IsPhysical(actual.Paths[i].Target.Technology, actual.AdapterPaths[i])) return null;
                    int index = FindOriginalPhysicalIndex(original, actual, i);
                    if (index < 0 || !used.Add(index)) return null;
                    originalIndexes[i] = index;
                    SourceMode source = GetSource(actual, actual.Paths[i]);
                    if (source.X == 0 && source.Y == 0) {
                        if (anchor >= 0) return null;
                        anchor = index;
                    }
                }
                if (anchor < 0) return null;
                List<int> ordered = PreferredPhysicalOrder(original, originalIndexes);
                if (ordered[0] != anchor) return null;
                Snapshot relative = BuildPhysicalSubset(original, ordered, anchor);
                if (SourcesConnected(relative) && MatchesPhysicalSubset(relative, actual))
                    return PhysicalSubsetKey(original, actual, originalIndexes, anchor, false);
                if (originalIndexes.Length < 2) return null;
                Snapshot adjacent = BuildPhysicalSubset(original, ordered, anchor, true);
                return MatchesPhysicalSubset(adjacent, actual)
                    ? PhysicalSubsetKey(original, actual, originalIndexes, anchor, true) : null;
            } catch (InvalidOperationException) { return null; }
            catch (InvalidDataException) { return null; }
            catch (ArgumentException) { return null; }
            catch (OverflowException) { return null; }
        }

        private static bool MatchesPhysicalSubset(Snapshot expected, Snapshot actual)
        {
            try { VerifySnapshot(expected, actual); return true; }
            catch (InvalidOperationException) { return false; }
        }

        internal static bool IsOriginalActive(Snapshot snapshot, Func<bool> verifyScene)
        { return IsOriginalActive(snapshot, CaptureActive(), CaptureActive, verifyScene); }

        private static bool IsOriginalActive(Snapshot snapshot, Snapshot current, Func<Snapshot> capture, Func<bool> verifyScene)
        {
            return HasRestoredSnapshot(snapshot, current) &&
                (verifyScene == null || (verifyScene() && HasRestoredSnapshot(snapshot, capture())));
        }

        public void Restore()
        {
            lock (sync)
            {
                RequireSnapshot();
                restoredVerified = false;
                // Disallow further TurnOff even if restore validation/apply fails.
                offAttempted = true;
                RestoreCore(original);
                restoredVerified = true;
            }
        }

        // Extra acknowledgment API: reads the real topology again, performs no
        // APPLY, and only then permits the caller to replace this snapshot.
        // This also permits abandoning a prepared but never-applied plan safely.
        public void ConfirmRestored()
        {
            lock (sync)
            {
                RequireSnapshot();
                restoredVerified = false;
                VerifySnapshot(original, CaptureActive());
                restoredVerified = true;
                original = null;
                prepared = null;
                managedOff = null;
                offAttempted = false;
            }
        }

        public static void Recover(string path)
        {
            CheckLayout();
            Snapshot snapshot;
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                snapshot = ReadSnapshot(stream);
            RestoreCore(snapshot);
            // Never delete or overwrite recovery evidence here.
        }

        internal static bool SaveOffProof(string path, Snapshot snapshot, Func<bool> canPublish = null)
        {
            string unused;
            return SaveOffProofWithHash(path, snapshot, canPublish, out unused);
        }

        internal static bool SaveOffProofWithHash(string path, Snapshot snapshot, Func<bool> canPublish,
            out string proofHash)
        {
            return SaveOffEvidence(path, snapshot, SnapshotKind.OffProof, canPublish, out proofHash);
        }

        internal static bool SaveOffPlan(string path, Snapshot snapshot)
        {
            string unused;
            return SaveOffEvidence(path, snapshot, SnapshotKind.OffPlan, null, out unused);
        }

        private static bool SaveOffEvidence(string path, Snapshot snapshot, SnapshotKind kind, Func<bool> canPublish,
            out string proofHash)
        {
            proofHash = null;
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            bool ownedTemporary = false;
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    ownedTemporary = true;
                    WriteSnapshot(file, snapshot, kind);
                    file.Flush(true);
                }
                proofHash = FileSha256(temporary);
                if (canPublish != null && !canPublish()) return false;
                if (File.Exists(path)) {
                    try { File.Replace(temporary, path, null); }
                    catch (FileNotFoundException) { File.Move(temporary, path); }
                } else File.Move(temporary, path);
                ownedTemporary = false;
                return true;
            }
            finally
            {
                if (ownedTemporary) {
                    try { File.Delete(temporary); } catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        internal static bool PublishOffProofReady(string proofPath, Func<bool> canPublish = null, string proofHash = null)
        {
            string readyPath = proofPath + ".ready";
            if (proofHash == null) proofHash = FileSha256(proofPath);
            if (File.Exists(readyPath)) {
                string existing = null;
                try { existing = File.ReadAllText(readyPath).Trim(); } catch (IOException) { }
                if (String.Equals(existing, proofHash, StringComparison.OrdinalIgnoreCase))
                    return canPublish == null || canPublish();
            }
            string temporary = readyPath + ".tmp-" + Guid.NewGuid().ToString("N");
            bool ownedTemporary = false;
            try {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1, FileOptions.WriteThrough)) {
                    ownedTemporary = true;
                    byte[] marker = Encoding.ASCII.GetBytes(proofHash);
                    file.Write(marker, 0, marker.Length);
                    file.Flush(true);
                }
                if (canPublish != null && !canPublish()) return false;
                if (File.Exists(readyPath)) {
                    try { File.Replace(temporary, readyPath, null); }
                    catch (FileNotFoundException) { File.Move(temporary, readyPath); }
                } else File.Move(temporary, readyPath);
                ownedTemporary = false;
                if (canPublish != null && !canPublish()) {
                    return false;
                }
                return true;
            } catch (IOException) {
                if (File.Exists(readyPath)) {
                    string existing = null;
                    try { existing = File.ReadAllText(readyPath).Trim(); } catch (IOException) { }
                    return String.Equals(existing, proofHash, StringComparison.OrdinalIgnoreCase) &&
                        (canPublish == null || canPublish());
                }
                System.Diagnostics.Trace.WriteLine("off_proof_ready_publish_failed");
                return false;
            } catch (UnauthorizedAccessException) {
                System.Diagnostics.Trace.WriteLine("off_proof_ready_publish_failed");
                return false;
            } finally {
                if (ownedTemporary) {
                    try { File.Delete(temporary); } catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        internal static string FileSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.SequentialScan)) {
                byte[] hash = sha.ComputeHash(stream);
                StringBuilder text = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash)
                    text.Append(value.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
                return text.ToString();
            }
        }

        private void RequireSnapshot()
        {
            if (original == null) throw new InvalidOperationException("没有已准备的恢复快照。");
        }

        internal sealed class Snapshot
        {
            internal PathInfo[] Paths;
            internal ModeInfo[] Modes;
            internal string[] DevicePaths;
            internal string[] AdapterPaths;
        }

        internal sealed class Route
        {
            internal PathInfo Path;
            internal DisplayTarget Device;
        }

        internal sealed class Plan
        {
            internal PathInfo[] Paths;
            internal ModeInfo[] Modes;
            internal string DevicePath;
            internal string AdapterPath;
            internal bool MultiScreen;
            internal bool AllowModeChanges;
            internal string ValidationDescription;
        }

        internal static bool IsKnownVirtual(uint technology, string adapterPath)
        {
            return IsKnownVirtual(technology, adapterPath, ReadHardwareIds);
        }

        internal static bool IsKnownVirtual(uint technology, string adapterPath, Func<string, string[]> readHardwareIds)
        {
            if (technology == 17) return true;
            // The installed MttVDD reports HDMI (5), not INDIRECT_WIRED (16).
            // Neither connector type identifies a virtual adapter by itself.
            if (technology != 5 && technology != 16) return false;
            string instance = RootInstancePath(adapterPath);
            if (instance == null) return false;
            return IsKnownVirtualHardware(readHardwareIds(instance));
        }

        private static string[] ReadHardwareIds(string instance)
        {
            // Query the actual PnP hardware ID. ROOT#DISPLAY and friendly names
            // alone cannot identify a virtual adapter. IDs below were verified
            // in the installed drivers or the candidate driver's official INF.
            try {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + instance))
                    return key == null ? null : key.GetValue("HardwareID") as string[];
            } catch { return null; }
        }

        internal static string RootInstancePath(string path)
        {
            if (String.IsNullOrEmpty(path) || !path.StartsWith(@"\\?\ROOT#", StringComparison.OrdinalIgnoreCase)) return null;
            string[] parts = path.Substring(4).Split('#');
            Guid deviceInterface;
            if (parts.Length != 4 || parts[1].Length == 0 || parts[2].Length == 0 ||
                !Guid.TryParse(parts[3], out deviceInterface) ||
                deviceInterface != new Guid("5b45201d-f2f2-4f3b-85bb-30ff1f953599")) return null;
            for (int i = 0; i < 3; i++)
                foreach (char c in parts[i]) if (!Char.IsLetterOrDigit(c) && c != '_' && c != '&' && c != '-') return null;
            return parts[0] + @"\" + parts[1] + @"\" + parts[2];
        }

        internal static bool IsKnownVirtualHardware(string[] ids)
        {
            if (ids == null) return false;
            foreach (string id in ids)
                if (SameText(id, @"Root\GameViewerIddDriver") || SameText(id, @"Root\tdIdd") ||
                    SameText(id, @"Root\MttVDD") || SameText(id, "MttVDD")) return true;
            return false;
        }

        internal static bool IsPhysical(uint technology, string adapterPath)
        {
            if (IsKnownVirtual(technology, adapterPath)) return false;
            // Unknown, Miracast and ambiguous indirect-wired outputs are refused
            // as the physical baseline in this deliberately limited first version.
            return technology <= 6 || (technology >= 8 && technology <= 14) ||
                technology == 18 || technology == 0x80000000;
        }

        internal static Plan BuildPlan(Snapshot baseline, List<Route> all, string devicePath, bool allowMultiScreen = false)
        {
            ValidateSnapshot(baseline, allowMultiScreen);
            if (String.IsNullOrWhiteSpace(devicePath))
                throw new InvalidOperationException("未显式指定DevicePath，不自动选择输出。");
            int primary = -1, firstPhysical = -1, physicalCount = 0;
            for (int i = 0; i < baseline.Paths.Length; i++)
            {
                PathInfo path = baseline.Paths[i];
                if (!IsPhysical(path.Target.Technology, baseline.AdapterPaths[i])) continue;
                physicalCount++;
                if (firstPhysical < 0) firstPhysical = i;
                SourceMode originalSource = GetSource(baseline, path);
                if (originalSource.X == 0 && originalSource.Y == 0) primary = i;
            }
            bool multiScreen = allowMultiScreen && physicalCount > 1;
            if (multiScreen && primary < 0)
                throw new InvalidOperationException("未能核实唯一的原点物理主屏，拒绝切换。");
            if (primary < 0) primary = firstPhysical;
            Route target = null;
            Route chosen = null;
            bool found = false;
            foreach (Route route in all)
            {
                if (!SameText(route.Device.DevicePath, devicePath)) continue;
                found = true;
                if (!route.Device.Available) continue;
                if (!IsKnownVirtual(route.Device.Technology, route.Device.AdapterPath))
                    throw new InvalidOperationException("指定输出未证实为虚拟屏：technology=" +
                        route.Device.Technology + "; adapter=" + route.Device.AdapterPath +
                        "。要求INDIRECT_VIRTUAL(17)或已核实硬件ID的ROOT虚拟驱动；HDMI(5)/16本身不足以确认。");
                if (route.Path.Target.Technology != route.Device.Technology ||
                    route.Path.Target.Available == 0)
                    throw new InvalidOperationException("输出路径和设备可用性/technology不一致，重新探测。");
                if (target != null && !SameTarget(target.Path, route.Path))
                    throw new InvalidOperationException("DevicePath对应多个不同target，拒绝歧义选择。");
                target = route;
                if (multiScreen && !SameLuid(route.Path.Source.Adapter, route.Path.Target.Adapter)) continue;
                // Prefer the already-active route; otherwise first OS-priority route.
                if (chosen == null || (route.Path.Flags & Active) != 0) chosen = route;
            }
            if (chosen == null)
                throw new InvalidOperationException(found ? "指定虚拟输出目前没有可用的显示路径。" :
                    "QDC_ALL_PATHS未找到指定DevicePath；没有自动选择其他显示器。");

            for (int i = 0; i < baseline.Paths.Length; i++)
            {
                PathInfo path = baseline.Paths[i];
                if (IsPhysical(path.Target.Technology, baseline.AdapterPaths[i]))
                {
                    if (SameTarget(path, chosen.Path))
                        throw new InvalidOperationException("指定虚拟target与原物理target身份重合，环境探测不一致。");
                    if (multiScreen && SameSourceRoute(path, chosen.Path))
                        throw new InvalidOperationException("选定虚拟屏与实体屏共享显示源，拒绝切换。");
                }
                else if (!SameTarget(path, chosen.Path) || !SameText(baseline.DevicePaths[i], devicePath) ||
                    !SameText(baseline.AdapterPaths[i], chosen.Device.AdapterPath))
                    throw new InvalidOperationException("原active含未选中的虚拟输出 / An active virtual output is outside this screen-off session.");
            }
            SourceMode source = GetSource(baseline, baseline.Paths[primary]);
            PathInfo replacement = chosen.Path;
            replacement.Flags = (replacement.Flags & VirtualMode) | Active;
            replacement.Source.ModeIndex = (replacement.Flags & VirtualMode) != 0 ? 0x0000ffffU : 0U;
            replacement.Source.Status = 0;
            replacement.Target.ModeIndex = Invalid; // Both virtual target/desktop halves INVALID.
            replacement.Target.Rotation = 1; // Virtual desktop orientation is represented by source dimensions.
            replacement.Target.Scaling = 1;
            replacement.Target.Refresh = new Rational();
            replacement.Target.ScanLine = 0; // Required for an unspecified 0/0 refresh rate.
            replacement.Target.Status = 0;
            ModeInfo mode = new ModeInfo();
            mode.InfoType = 1;
            mode.Id = replacement.Source.Id;
            mode.Adapter = replacement.Source.Adapter;
            mode.Source = source;
            return new Plan { Paths = new PathInfo[] { replacement }, Modes = new ModeInfo[] { mode },
                DevicePath = chosen.Device.DevicePath, AdapterPath = chosen.Device.AdapterPath, MultiScreen = multiScreen };
        }

        private static void ValidatePlan(Plan plan, bool allowFlexibleValidation = true)
        {
            int strict = SetCode(plan.Paths, plan.Modes, BaseSetFlags | ValidateFlag);
            if (strict == DisplayConfigAccessDeniedException.ErrorCode)
                throw new DisplayConfigAccessDeniedException("SetDisplayConfig(SDC_VALIDATE)");
            if (strict == 0)
            {
                plan.AllowModeChanges = false;
                plan.ValidationDescription = "严格VALIDATE通过";
                return;
            }
            // The watchdog cannot safely claim a source mode Windows was allowed to change.
            if (!allowFlexibleValidation) {
                var mode = plan.Modes[0].Source;
                string message = "虚拟关屏计划未通过严格校验，所需源模式为 " +
                    mode.Width + "×" + mode.Height + "。Windows 错误 " + Error(strict);
                if (DisplayConfigNotReadyException.IsTemporaryError(strict)) throw new DisplayConfigNotReadyException(message);
                // These codes can accompany an unavailable mode. They are not proof.
                if (strict == 1610 || strict == 31)
                    throw new VirtualModeValidationException(message, plan.Paths[0], mode.Width, mode.Height);
                throw new InvalidOperationException(message);
            }
            int flexible = SetCode(plan.Paths, plan.Modes, BaseSetFlags | ValidateFlag | AllowChanges);
            if (flexible == DisplayConfigAccessDeniedException.ErrorCode)
                throw new DisplayConfigAccessDeniedException("SetDisplayConfig(SDC_VALIDATE | SDC_ALLOW_CHANGES), strict validation returned " + Error(strict));
            if (flexible != 0)
                throw new InvalidOperationException("virtual-only校验失败；严格校验：" + Error(strict) +
                    "；ALLOW_CHANGES校验：" + Error(flexible) + "。当前驱动/源模式无法完成此计划。");
            plan.AllowModeChanges = true;
            plan.ValidationDescription = "严格VALIDATE失败(" + Error(strict) +
                ")；ALLOW_CHANGES校验通过，应用后必须核尺寸/位置，不符即恢复";
        }

        internal static void VerifyPhysicalDesktop(Snapshot snapshot)
        {
            ValidateSnapshot(snapshot, true);
            for (int i = 0; i < snapshot.Paths.Length; i++)
                if (!IsHardwareDisplayAdapter(snapshot.AdapterPaths[i]) ||
                    !IsPhysical(snapshot.Paths[i].Target.Technology, snapshot.AdapterPaths[i]))
                    throw new InvalidOperationException("Only verified physical outputs can form the normal desktop.");
        }

        internal static bool IsHardwareDisplayAdapter(string path)
        {
            return path != null && (path.StartsWith(@"\\?\PCI#", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(@"\\?\ACPI#", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(@"\\?\USB#", StringComparison.OrdinalIgnoreCase));
        }

        internal static Snapshot RemoveDesktopOutput(Snapshot original, int remove, bool recovering = false)
        {
            if (recovering) ValidateArrayShapes(original);
            else ValidateSnapshot(original, true);
            var removedPath = original.Paths[remove];
            var removedSource = GetSource(original, removedPath);
            var paths = new List<PathInfo>();
            var modes = new List<ModeInfo>();
            var devices = new List<string>();
            var adapters = new List<string>();
            for (int i = 0; i < original.Paths.Length; i++) {
                if (i == remove) continue;
                PathInfo path = original.Paths[i];
                if (SameSourceRoute(path, removedPath) || (!recovering && SourcesOverlap(GetSource(original, path), removedSource)))
                    throw new InvalidOperationException("The virtual display shares or overlaps a physical display.");
                bool aware = (path.Flags & VirtualMode) != 0;
                uint desktop = DesktopIndex(path);
                uint source = (uint)modes.Count;
                modes.Add(original.Modes[SourceIndex(path)]);
                uint target = (uint)modes.Count;
                modes.Add(original.Modes[TargetIndex(path)]);
                if (desktop != 0xffff) {
                    modes.Add(original.Modes[desktop]);
                    desktop = (uint)modes.Count - 1;
                }
                path.Source.ModeIndex = aware ? (source << 16) | 0xffffU : source;
                path.Target.ModeIndex = aware ? (target << 16) | desktop : target;
                paths.Add(path);
                devices.Add(original.DevicePaths[i]);
                adapters.Add(original.AdapterPaths[i]);
            }
            var physical = new Snapshot { Paths = paths.ToArray(), Modes = modes.ToArray(),
                DevicePaths = devices.ToArray(), AdapterPaths = adapters.ToArray() };
            VerifyPhysicalDesktop(physical);
            if (!SourcesConnected(physical))
                throw new InvalidOperationException("摘除虚拟屏会让实体屏区域断开。请先在 Windows 显示设置中让实体屏边缘相接。 / Removing the virtual display would leave disconnected physical screens. Align their edges in Windows Display Settings.");
            return physical;
        }

        internal static void VerifyDesktopDetachRecoveryScope(Snapshot original, Snapshot physical, Snapshot current)
        {
            ValidateArrayShapes(current);
            if (current.Paths.Length == physical.Paths.Length) {
                VerifySwitchSnapshot(physical, current, true);
                return;
            }
            if (current.Paths.Length != original.Paths.Length)
                throw new InvalidOperationException("Active output count changed during desktop removal.");
            int managed = 0;
            while (managed < original.Paths.Length && IsPhysical(original.Paths[managed].Target.Technology, original.AdapterPaths[managed]))
                managed++;
            if (managed == original.Paths.Length)
                throw new InvalidOperationException("The original snapshot has no managed output.");
            for (int i = 0; i < current.Paths.Length; i++) {
                PathInfo route = current.Paths[i];
                if (route.Target.Available != 0 && route.Target.Technology == original.Paths[managed].Target.Technology &&
                    SameRoute(route, original.Paths[managed]) && SameText(current.DevicePaths[i], original.DevicePaths[managed]) &&
                    SameText(current.AdapterPaths[i], original.AdapterPaths[managed])) {
                    VerifySwitchSnapshot(physical, RemoveDesktopOutput(current, i, recovering: true), true);
                    return;
                }
            }
            throw new InvalidOperationException("The original managed virtual route cannot be verified for recovery.");
        }

        internal static bool HasOriginalPhysicalOutput(Snapshot baseline, Plan expected, Snapshot current)
        {
            ValidateArrayShapes(current);
            bool matched = false;
            for (int i = 0; i < current.Paths.Length; i++)
            {
                PathInfo path = current.Paths[i];
                if (path.Target.Available == 0) return false;
                bool originalPhysical = false;
                for (int j = 0; j < baseline.Paths.Length; j++)
                {
                    PathInfo originalPath = baseline.Paths[j];
                    if (SameTarget(path, originalPath) && path.Target.Technology == originalPath.Target.Technology &&
                        SameText(current.DevicePaths[i], baseline.DevicePaths[j]) &&
                        SameText(current.AdapterPaths[i], baseline.AdapterPaths[j]) &&
                        IsPhysical(originalPath.Target.Technology, baseline.AdapterPaths[j]))
                    {
                        originalPhysical = true;
                        break;
                    }
                }
                if (originalPhysical) {
                    SourceMode mode = GetSource(current, path);
                    if (mode.Width == 0 || mode.Height == 0) return false;
                    matched = true;
                } else if (!SameTarget(path, expected.Paths[0]) ||
                    path.Target.Technology != expected.Paths[0].Target.Technology ||
                    !SameText(current.DevicePaths[i], expected.DevicePath) ||
                    !SameText(current.AdapterPaths[i], expected.AdapterPath))
                    return false;
            }
            return matched;
        }

        internal static bool HasRestoredSnapshot(Snapshot baseline, Snapshot current)
        {
            try { VerifySwitchSnapshot(baseline, current, true); return true; }
            catch (InvalidOperationException) { return false; }
        }

        internal static void VerifyOff(Plan plan, Snapshot current)
        {
            ValidateArrayShapes(current);
            if (current.Paths.Length != 1 || !SameTarget(current.Paths[0], plan.Paths[0]) ||
                !SameText(current.DevicePaths[0], plan.DevicePath) ||
                !SameText(current.AdapterPaths[0], plan.AdapterPath) ||
                !IsKnownVirtual(current.Paths[0].Target.Technology, current.AdapterPaths[0]) ||
                current.Paths[0].Target.Available == 0)
                throw new InvalidOperationException("回读未证实仅指定虚拟target active、原物理target不active。");
            SourceMode expected = plan.Modes[0].Source;
            SourceMode actual = GetSource(current, current.Paths[0]);
            if (!SameSource(expected, actual))
                throw new InvalidOperationException(String.Format("虚拟源尺寸/位置/像素格式改变：要求{0}x{1}@({2},{3})，" +
                    "实际{4}x{5}@({6},{7})。拒绝静默降分辨率。", expected.Width, expected.Height,
                    expected.X, expected.Y, actual.Width, actual.Height, actual.X, actual.Y));
        }

        internal static void VerifySnapshot(Snapshot expected, Snapshot actual)
        { VerifySwitchSnapshot(expected, actual, false); }

        internal static void VerifySwitchSnapshot(Snapshot expected, Snapshot actual, bool verifyDesktopImage, bool recoveringDetach = false)
        {
            if (recoveringDetach) ValidateArrayShapes(expected);
            else ValidateSnapshot(expected, true);
            ValidateArrayShapes(actual);
            if (expected.Paths.Length != actual.Paths.Length)
                throw new InvalidOperationException("active路径数量与原快照不一致。");
            bool[] matched = new bool[actual.Paths.Length];
            for (int i = 0; i < expected.Paths.Length; i++)
            {
                PathInfo wanted = expected.Paths[i];
                int match = -1;
                for (int j = 0; j < actual.Paths.Length; j++)
                    if (!matched[j] && SameRoute(wanted, actual.Paths[j]) &&
                        SameText(expected.DevicePaths[i], actual.DevicePaths[j]) &&
                        SameText(expected.AdapterPaths[i], actual.AdapterPaths[j])) { match = j; break; }
                if (match < 0) throw new InvalidOperationException("原target/source身份未恢复：" + expected.DevicePaths[i]);
                matched[match] = true;
                PathInfo got = actual.Paths[match];
                if (got.Target.Available == 0 || got.Target.Technology != wanted.Target.Technology ||
                    !SameSource(GetSource(expected, wanted), GetSource(actual, got)) ||
                    wanted.Target.Rotation != got.Target.Rotation || wanted.Target.Scaling != got.Target.Scaling ||
                    !SameRatio(wanted.Target.Refresh, got.Target.Refresh) ||
                    wanted.Target.ScanLine != got.Target.ScanLine ||
                    !SameSignal(GetTarget(expected, wanted), GetTarget(actual, got)) ||
                    (verifyDesktopImage && !SameDesktopImage(expected, wanted, actual, got)))
                    throw new InvalidOperationException("原target虽active，但尺寸/位置/像素格式/旋转/时序或桌面区域不匹配：" +
                        expected.DevicePaths[i]);
            }
        }

        private static void RestoreCore(Snapshot snapshot)
        {
            ValidateRestore(snapshot);
            ApplyRestore(snapshot);
        }

        private static void ValidateRestore(Snapshot snapshot, List<Route> all = null)
        {
            ValidateSnapshot(snapshot, true);
            if (all == null) all = ReadRoutes(Query(QueryAll));
            int missing = FindMissingRestoreRoute(snapshot, all);
            if (missing >= 0) throw MissingRestoreRoute(snapshot.DevicePaths[missing]);
            ValidateRestoreModes(snapshot);
        }

        private static Snapshot PlanOwnedRestore(Snapshot original)
        {
            ValidateSnapshot(original, true);
            List<Route> all = ReadRoutes(Query(QueryAll));
            if (CountPhysical(original) < 2) {
                ValidateRestore(original, all);
                return original;
            }
            int missing = FindMissingRestoreRoute(original, all);
            if (missing < 0 && TryValidateRestoreModes(original)) return original;
            List<int> available = AvailablePhysicalIndexes(original, all);
            if (available.Count == 0) {
                if (missing >= 0) throw MissingRestoreRoute(original.DevicePaths[missing]);
                throw new InvalidOperationException("完整原布局未通过严格VALIDATE，且没有仍可核实的原实体屏。");
            }
            List<int> ordered = PreferredPhysicalOrder(original, available);
            if (ordered.Count > 1 && ordered.Count < original.Paths.Length) {
                Snapshot relative = BuildPhysicalSubset(original, ordered, ordered[0]);
                if (SourcesConnected(relative) && TryValidateRestoreModes(relative)) return relative;
                // GDI can silently rearrange surfaces separated by a gap. Use
                // an adjacent layout we can read back exactly after APPLY.
                Snapshot adjacent = BuildPhysicalSubset(original, ordered, ordered[0], true);
                if (TryValidateRestoreModes(adjacent)) return adjacent;
            }
            foreach (int index in ordered) {
                Snapshot single = BuildPhysicalSubset(original, new int[] { index }, index);
                if (TryValidateRestoreModes(single)) return single;
            }
            throw new InvalidOperationException("完整原布局和仍可用实体屏子集均未通过严格VALIDATE；完整快照继续保留。");
        }

        private static int FindMissingRestoreRoute(Snapshot snapshot, List<Route> all)
        {
            for (int i = 0; i < snapshot.Paths.Length; i++)
                if (!RestoreRouteAvailable(snapshot, i, all)) return i;
            return -1;
        }

        private static bool RestoreRouteAvailable(Snapshot snapshot, int index, List<Route> all)
        {
            PathInfo original = snapshot.Paths[index];
            return all.Exists(route => route.Device.Available && route.Path.Target.Available != 0 &&
                route.Path.Target.Technology == original.Target.Technology &&
                SameRoute(original, route.Path) && SameText(snapshot.DevicePaths[index], route.Device.DevicePath) &&
                SameText(snapshot.AdapterPaths[index], route.Device.AdapterPath));
        }

        private static InvalidOperationException MissingRestoreRoute(string devicePath)
        {
            return new InvalidOperationException("原快照路径当前不可用或身份已改变：" + devicePath +
                "；拒绝将旧快照应用到其他设备。");
        }

        internal static Snapshot BuildAvailablePhysicalRestore(Snapshot original, List<Route> all)
        {
            ValidateSnapshot(original, true);
            if (CountPhysical(original) < 2) return null;
            if (FindMissingRestoreRoute(original, all) < 0) return null;
            List<int> available = AvailablePhysicalIndexes(original, all);
            if (available.Count == 0) return null;
            List<int> ordered = PreferredPhysicalOrder(original, available);
            Snapshot relative = BuildPhysicalSubset(original, ordered, ordered[0]);
            return SourcesConnected(relative) ? relative : BuildPhysicalSubset(original, ordered, ordered[0], true);
        }

        private static List<int> AvailablePhysicalIndexes(Snapshot original, List<Route> all)
        {
            List<int> result = new List<int>();
            for (int index = 0; index < original.Paths.Length; index++)
                if (IsPhysical(original.Paths[index].Target.Technology, original.AdapterPaths[index]) &&
                    RestoreRouteAvailable(original, index, all))
                    result.Add(index);
            return result;
        }

        private static int CountPhysical(Snapshot snapshot)
        {
            int count = 0;
            for (int index = 0; index < snapshot.Paths.Length; index++)
                if (IsPhysical(snapshot.Paths[index].Target.Technology, snapshot.AdapterPaths[index]))
                    count++;
            return count;
        }

        private static List<int> PreferredPhysicalOrder(Snapshot original, IEnumerable<int> indexes)
        {
            List<int> result = new List<int>(indexes);
            result.Sort(delegate(int left, int right) {
                SourceMode a = GetSource(original, original.Paths[left]);
                SourceMode b = GetSource(original, original.Paths[right]);
                bool aOrigin = a.X == 0 && a.Y == 0, bOrigin = b.X == 0 && b.Y == 0;
                if (aOrigin != bOrigin) return aOrigin ? -1 : 1;
                int compare = a.Y.CompareTo(b.Y);
                if (compare != 0) return compare;
                compare = a.X.CompareTo(b.X);
                if (compare != 0) return compare;
                return String.Compare(original.DevicePaths[left], original.DevicePaths[right],
                    StringComparison.OrdinalIgnoreCase);
            });
            return result;
        }

        private static Snapshot BuildPhysicalSubset(Snapshot original, IList<int> indexes, int originIndex, bool adjacent = false)
        {
            if (indexes == null || indexes.Count == 0)
                throw new ArgumentException("实体屏子集不能为空。", "indexes");
            SourceMode origin = GetSource(original, original.Paths[originIndex]);
            PathInfo[] paths = new PathInfo[indexes.Count];
            ModeInfo[] modes = new ModeInfo[indexes.Count * 2];
            string[] devices = new string[indexes.Count];
            string[] adapters = new string[indexes.Count];
            int nextX = 0;
            for (int position = 0; position < indexes.Count; position++) {
                int index = indexes[position];
                if (!IsPhysical(original.Paths[index].Target.Technology, original.AdapterPaths[index]))
                    throw new InvalidOperationException("恢复子集只能包含已核实原实体屏。");
                PathInfo path = original.Paths[index];
                SourceMode source = GetSource(original, path);
                if (adjacent) {
                    source.X = nextX;
                    source.Y = 0;
                    nextX = checked(nextX + (int)source.Width);
                } else {
                    source.X = checked(source.X - origin.X);
                    source.Y = checked(source.Y - origin.Y);
                }
                bool virtualAware = (path.Flags & VirtualMode) != 0;
                uint sourceIndex = (uint)(position * 2);
                uint targetIndex = sourceIndex + 1;
                path.Source.ModeIndex = virtualAware ? (sourceIndex << 16) | 0xffffU : sourceIndex;
                path.Target.ModeIndex = virtualAware ? (targetIndex << 16) | 0xffffU : targetIndex;
                path.Flags = (path.Flags & VirtualMode) | Active;
                ModeInfo sourceMode = new ModeInfo {
                    InfoType = 1, Id = path.Source.Id, Adapter = path.Source.Adapter, Source = source
                };
                ModeInfo targetMode = new ModeInfo {
                    InfoType = 2, Id = path.Target.Id, Adapter = path.Target.Adapter,
                    Target = GetTarget(original, original.Paths[index])
                };
                paths[position] = path;
                modes[position * 2] = sourceMode;
                modes[position * 2 + 1] = targetMode;
                devices[position] = original.DevicePaths[index];
                adapters[position] = original.AdapterPaths[index];
            }
            Snapshot subset = new Snapshot { Paths = paths, Modes = modes, DevicePaths = devices, AdapterPaths = adapters };
            ValidateSnapshot(subset, true);
            return subset;
        }

        private static int FindOriginalPhysicalIndex(Snapshot original, Snapshot actual, int actualIndex)
        {
            PathInfo path = actual.Paths[actualIndex];
            for (int index = 0; index < original.Paths.Length; index++) {
                PathInfo candidate = original.Paths[index];
                if (IsPhysical(candidate.Target.Technology, original.AdapterPaths[index]) &&
                    SameRoute(candidate, path) &&
                    candidate.Target.Technology == path.Target.Technology &&
                    SameText(original.DevicePaths[index], actual.DevicePaths[actualIndex]) &&
                    SameText(original.AdapterPaths[index], actual.AdapterPaths[actualIndex]))
                    return index;
            }
            return -1;
        }

        private static string PhysicalSubsetKey(Snapshot original, Snapshot actual, int[] indexes, int originIndex, bool adjacent)
        {
            List<string> identities = new List<string>();
            for (int i = 0; i < indexes.Length; i++) {
                int index = indexes[i];
                string member = original.DevicePaths[index] + "\n" + original.AdapterPaths[index];
                uint desktop = DesktopIndex(actual.Paths[i]);
                if (desktop != 0xffff) {
                    DesktopImage image = GetDesktopImage(actual, desktop);
                    member += String.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "\nimage={0},{1},{2},{3},{4},{5},{6},{7},{8},{9}",
                        image.SourceWidth, image.SourceHeight, image.Region.Left, image.Region.Top,
                        image.Region.Right, image.Region.Bottom, image.Clip.Left, image.Clip.Top,
                        image.Clip.Right, image.Clip.Bottom);
                }
                identities.Add(member);
            }
            identities.Sort(StringComparer.OrdinalIgnoreCase);
            StringBuilder key = new StringBuilder();
            string originIdentity = original.DevicePaths[originIndex] + "\n" + original.AdapterPaths[originIndex];
            AppendIdentity(key, "origin", originIdentity);
            AppendIdentity(key, "members", String.Join("\n", identities.ToArray()));
            AppendIdentity(key, "arrangement", adjacent ? "row" : "relative");
            return key.ToString();
        }

        private static void AppendIdentity(StringBuilder key, string role, string identity)
        {
            key.Append(role);
            key.Append('=');
            key.Append(identity.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            key.Append(':');
            key.Append(identity);
            key.Append('\n');
        }

        private static void ValidateRestoreModes(Snapshot snapshot)
        {
            Set(snapshot.Paths, snapshot.Modes, BaseSetFlags | ValidateFlag, "校验原快照恢复");
        }

        private static bool TryValidateRestoreModes(Snapshot snapshot)
        {
            try { ValidateRestoreModes(snapshot); return true; }
            catch (InvalidOperationException) { return false; }
        }

        private static void ApplyRestore(Snapshot snapshot)
        {
            SetOriginal(snapshot);
            VerifySnapshot(snapshot, CaptureActive());
        }

        private static void SetOriginal(Snapshot snapshot)
        { Set(snapshot.Paths, snapshot.Modes, BaseSetFlags | ApplyFlag, "应用原path+mode快照恢复"); }

        private static Snapshot CaptureActive()
        {
            Snapshot snapshot = Query(QueryActive);
            List<Route> routes = ReadRoutes(snapshot);
            snapshot.DevicePaths = new string[routes.Count];
            snapshot.AdapterPaths = new string[routes.Count];
            for (int i = 0; i < routes.Count; i++)
            {
                snapshot.DevicePaths[i] = routes[i].Device.DevicePath;
                snapshot.AdapterPaths[i] = routes[i].Device.AdapterPath;
            }
            return snapshot;
        }

        internal static bool IsQueryBufferWithinLimits(uint type, uint paths, uint modes)
        {
            if (type == QueryActive) return paths <= MaxPaths && modes <= MaxModes;

            // All-paths enumeration includes possible routes that never enter a recovery snapshot.
            long bufferBytes = (long)paths * Marshal.SizeOf(typeof(PathInfo)) +
                (long)modes * Marshal.SizeOf(typeof(ModeInfo));
            return bufferBytes <= MaxAllPathsQueryBufferBytes;
        }

        private static Snapshot Query(uint type)
        {
            if (type != QueryAll && type != QueryActive) throw new ArgumentOutOfRangeException("type");
            uint flags = type | QueryVirtualAware;
            // At most three complete buffer-size/query attempts, no database query.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint paths, modes;
                int error = Native.GetDisplayConfigBufferSizes(flags, out paths, out modes);
                if (error == 122) continue;
                if (error != 0) throw NativeError("GetDisplayConfigBufferSizes", error);
                if (!IsQueryBufferWithinLimits(type, paths, modes))
                    throw new InvalidOperationException("显示配置查询规模超出上限：paths=" + paths + "; modes=" + modes);
                PathInfo[] pathArray = new PathInfo[paths];
                ModeInfo[] modeArray = new ModeInfo[modes];
                uint allocatedPaths = paths, allocatedModes = modes;
                error = Native.QueryDisplayConfig(flags, ref paths, pathArray, ref modes, modeArray, IntPtr.Zero);
                if (error == 122) continue;
                if (error != 0) throw NativeError("QueryDisplayConfig", error);
                if (paths > allocatedPaths || modes > allocatedModes)
                    throw new InvalidOperationException("QueryDisplayConfig返回越界数量。");
                Array.Resize(ref pathArray, (int)paths);
                Array.Resize(ref modeArray, (int)modes);
                return new Snapshot { Paths = pathArray, Modes = modeArray };
            }
            throw new DisplayConfigNotReadyException("显示拓扑持续变化：buffer不足(122)，三次探测仍未稳定，请稍后重新准备。");
        }

        private static List<Route> ReadRoutes(Snapshot snapshot)
        {
            List<Route> result = new List<Route>();
            Dictionary<string, DisplayTarget> names = new Dictionary<string, DisplayTarget>();
            foreach (PathInfo path in snapshot.Paths)
            {
                string key = TargetKey(path);
                DisplayTarget name;
                if (!names.TryGetValue(key, out name))
                {
                    bool strict = path.Target.Available != 0 || (path.Flags & Active) != 0;
                    TargetName target = new TargetName();
                    target.Header = Header(2, Marshal.SizeOf(typeof(TargetName)), path.Target.Adapter, path.Target.Id);
                    int targetError = Native.GetTargetName(ref target);
                    AdapterName adapter = new AdapterName();
                    adapter.Header = Header(4, Marshal.SizeOf(typeof(AdapterName)), path.Target.Adapter, 0);
                    int adapterError = Native.GetAdapterName(ref adapter);
                    if (strict && (targetError != 0 || adapterError != 0)) {
                        string reason = "读取可用显示设备身份失败：" + key +
                            "; TargetName=" + Error(targetError) + "; AdapterName=" + Error(adapterError);
                        if (targetError == DisplayConfigAccessDeniedException.ErrorCode || adapterError == DisplayConfigAccessDeniedException.ErrorCode)
                            throw new DisplayConfigAccessDeniedException(reason);
                        if ((targetError == 0 || DisplayConfigNotReadyException.IsTemporaryError(targetError)) &&
                            (adapterError == 0 || DisplayConfigNotReadyException.IsTemporaryError(adapterError)))
                            throw new DisplayConfigNotReadyException(reason);
                        throw new InvalidOperationException(reason);
                    }
                    name = new DisplayTarget {
                        Name = targetError == 0 ? target.FriendlyName : "不可用target，身份读取失败：" + Error(targetError),
                        DevicePath = targetError == 0 ? target.DevicePath : String.Empty,
                        AdapterPath = adapterError == 0 ? adapter.DevicePath : String.Empty,
                        Technology = path.Target.Technology };
                    names.Add(key, name);
                }
                // Preserve one route per source/target combination. QDC_ALL_PATHS
                // may return multiple routes to a target; it is not a monitor list.
                result.Add(new Route { Path = path, Device = new DisplayTarget {
                    Name = name.Name, DevicePath = name.DevicePath, AdapterPath = name.AdapterPath,
                    Technology = path.Target.Technology, Available = path.Target.Available != 0,
                    Active = (path.Flags & Active) != 0 } });
            }
            return result;
        }

        // Optional read-only source-name diagnostic for the host, using type 1.
        public string GetPreparedSourceName()
        {
            lock (sync)
            {
                if (prepared == null) throw new InvalidOperationException("尚未准备。");
                PathInfo path = prepared.Paths[0];
                SourceName name = new SourceName();
                name.Header = Header(1, Marshal.SizeOf(typeof(SourceName)), path.Source.Adapter, path.Source.Id);
                int error = Native.GetSourceName(ref name);
                if (error != 0) throw NativeError("DisplayConfigGetDeviceInfo(SourceName)", error);
                return name.GdiName;
            }
        }

        private static DeviceHeader Header(uint type, int size, Luid adapter, uint id)
        {
            return new DeviceHeader { Type = type, Size = (uint)size, Adapter = adapter, Id = id };
        }

        private static int SetCode(PathInfo[] paths, ModeInfo[] modes, uint flags)
        {
            // Native validation is permitted to negotiate internally; never let
            // marshaling expose the retained recovery arrays to an in/out buffer.
            PathInfo[] p = (PathInfo[])paths.Clone();
            ModeInfo[] m = (ModeInfo[])modes.Clone();
            return Native.SetDisplayConfig((uint)p.Length, p, (uint)m.Length, m, flags);
        }

        private static void Set(PathInfo[] paths, ModeInfo[] modes, uint flags, string action)
        {
            int error = SetCode(paths, modes, flags);
            if (error != 0) throw NativeError(action, error);
        }

        private static Exception NativeError(string action, int error)
        {
            if (error == DisplayConfigAccessDeniedException.ErrorCode) return new DisplayConfigAccessDeniedException(action);
            string reason = action + "失败：" + Error(error);
            if (DisplayConfigNotReadyException.IsTemporaryError(error)) return new DisplayConfigNotReadyException(reason);
            return new InvalidOperationException(reason);
        }

        private static string Error(int code) { return code + " (" + new Win32Exception(code).Message + ")"; }
        private static bool SameText(string a, string b) { return String.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        private static bool SameLuid(Luid a, Luid b) { return a.Low == b.Low && a.High == b.High; }
        private static string TargetKey(PathInfo p) { return p.Target.Adapter.High + ":" + p.Target.Adapter.Low + ":" + p.Target.Id; }
        private static bool SameTarget(PathInfo a, PathInfo b)
        {
            return SameLuid(a.Target.Adapter, b.Target.Adapter) && a.Target.Id == b.Target.Id;
        }
        internal static bool SameRoute(PathInfo a, PathInfo b)
        {
            return SameTarget(a, b) && SameSourceRoute(a, b);
        }
        private static bool SameSourceRoute(PathInfo a, PathInfo b)
        { return SameLuid(a.Source.Adapter, b.Source.Adapter) && a.Source.Id == b.Source.Id; }
        private static bool SameSource(SourceMode a, SourceMode b)
        {
            return a.Width == b.Width && a.Height == b.Height && a.X == b.X && a.Y == b.Y && a.PixelFormat == b.PixelFormat;
        }
        private static bool SameRatio(Rational a, Rational b)
        {
            if (a.Denominator == 0 || b.Denominator == 0)
                return a.Numerator == b.Numerator && a.Denominator == b.Denominator;
            return (ulong)a.Numerator * b.Denominator == (ulong)b.Numerator * a.Denominator;
        }
        private static bool SameSignal(Signal a, Signal b)
        {
            return a.PixelRate == b.PixelRate && SameRatio(a.HSync, b.HSync) && SameRatio(a.VSync, b.VSync) &&
                a.ActiveWidth == b.ActiveWidth && a.ActiveHeight == b.ActiveHeight &&
                a.TotalWidth == b.TotalWidth && a.TotalHeight == b.TotalHeight &&
                a.VideoStandard == b.VideoStandard && a.ScanLine == b.ScanLine;
        }

        internal static uint SourceIndex(PathInfo path)
        {
            return (path.Flags & VirtualMode) != 0 ? path.Source.ModeIndex >> 16 : path.Source.ModeIndex;
        }
        private static uint TargetIndex(PathInfo path)
        {
            return (path.Flags & VirtualMode) != 0 ? path.Target.ModeIndex >> 16 : path.Target.ModeIndex;
        }
        private static SourceMode GetSource(Snapshot snapshot, PathInfo path)
        {
            uint index = SourceIndex(path);
            ModeInfo mode = GetMode(snapshot, index, 1, path.Source.Adapter, path.Source.Id);
            if (mode.Source.Width == 0 || mode.Source.Height == 0 || mode.Source.PixelFormat < 1 || mode.Source.PixelFormat > 5)
                throw new InvalidOperationException("source尺寸/像素格式无效。");
            return mode.Source;
        }
        private static Signal GetTarget(Snapshot snapshot, PathInfo path)
        {
            return GetMode(snapshot, TargetIndex(path), 2, path.Target.Adapter, path.Target.Id).Target;
        }

        private static uint DesktopIndex(PathInfo path)
        { return (path.Flags & VirtualMode) != 0 ? path.Target.ModeIndex & 0xffff : 0xffff; }

        private static DesktopImage GetDesktopImage(Snapshot snapshot, uint index)
        {
            if (index >= snapshot.Modes.Length || snapshot.Modes[index].InfoType != 3)
                throw new InvalidOperationException("desktop-image mode索引越界或类型错误。");
            return snapshot.Modes[index].Desktop;
        }

        private static bool SameDesktopImage(Snapshot a, PathInfo first, Snapshot b, PathInfo second)
        {
            uint left = DesktopIndex(first), right = DesktopIndex(second);
            if (left == 0xffff || right == 0xffff) return left == right;
            DesktopImage x = GetDesktopImage(a, left), y = GetDesktopImage(b, right);
            return x.SourceWidth == y.SourceWidth && x.SourceHeight == y.SourceHeight &&
                x.Region.Equals(y.Region) && x.Clip.Equals(y.Clip);
        }
        private static ModeInfo GetMode(Snapshot snapshot, uint index, uint type, Luid adapter, uint id)
        {
            if (index == Invalid || index == 0xffff || index >= snapshot.Modes.Length)
                throw new InvalidOperationException("active path的mode索引缺失或越界。");
            ModeInfo mode = snapshot.Modes[index];
            if (mode.InfoType != type || mode.Id != id || !SameLuid(mode.Adapter, adapter))
                throw new InvalidOperationException("mode类型或adapter/id与path不匹配。");
            return mode;
        }

        private static void ValidateArrayShapes(Snapshot snapshot)
        {
            if (snapshot == null || snapshot.Paths == null || snapshot.Modes == null ||
                snapshot.DevicePaths == null || snapshot.AdapterPaths == null || snapshot.Paths.Length == 0 ||
                snapshot.Paths.Length > MaxPaths || snapshot.Modes.Length == 0 || snapshot.Modes.Length > MaxModes ||
                snapshot.DevicePaths.Length != snapshot.Paths.Length || snapshot.AdapterPaths.Length != snapshot.Paths.Length)
                throw new InvalidOperationException("快照数组缺失、数量越界或元数据数量不一致。");
            HashSet<string> targets = new HashSet<string>();
            for (int i = 0; i < snapshot.Paths.Length; i++)
            {
                PathInfo path = snapshot.Paths[i];
                if ((path.Flags & Active) == 0 || !targets.Add(TargetKey(path)) ||
                    String.IsNullOrWhiteSpace(snapshot.DevicePaths[i]) || String.IsNullOrWhiteSpace(snapshot.AdapterPaths[i]))
                    throw new InvalidOperationException("快照包含inactive/重复target或缺少设备身份。");
                GetSource(snapshot, path);
            }
        }

        internal static void ValidateSnapshot(Snapshot snapshot, bool allowMultiScreen = false)
        {
            ValidateArrayShapes(snapshot);
            int physical = 0, physicalAtOrigin = 0, virtualCount = 0;
            HashSet<string> devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < snapshot.Paths.Length; i++)
            {
                PathInfo path = snapshot.Paths[i];
                if (path.Target.Available == 0 || (path.Target.Status & 0x20) != 0)
                    throw new InvalidOperationException("原active target已不可用或为HMD，不能建立可靠恢复快照。");
                if (!devices.Add(snapshot.DevicePaths[i]))
                    throw new InvalidOperationException("原active输出设备标识重复，拒绝歧义恢复。");
                if (IsPhysical(path.Target.Technology, snapshot.AdapterPaths[i]))
                {
                    physical++;
                    SourceMode source = GetSource(snapshot, path);
                    if (source.X == 0 && source.Y == 0) physicalAtOrigin++;
                }
                else if (IsKnownVirtual(path.Target.Technology, snapshot.AdapterPaths[i])) virtualCount++;
                else throw new InvalidOperationException("原active输出类型无法确认物理/虚拟身份：technology=" + path.Target.Technology);
                GetTarget(snapshot, path);
                if ((path.Flags & VirtualMode) != 0)
                {
                    uint desktop = path.Target.ModeIndex & 0xffff;
                    // The documented desktop entry is per-path; do not infer
                    // undocumented source/target ID semantics for its header.
                    if (desktop != 0xffff && (desktop >= snapshot.Modes.Length ||
                        snapshot.Modes[desktop].InfoType != 3))
                        throw new InvalidOperationException("desktop-image mode索引越界或类型错误。");
                }
            }
            if (virtualCount > 1)
                throw new InvalidOperationException("原active含多块虚拟屏，拒绝复制/歧义来源。");
            if (physical == 1) return;
            if (physical > 1 && !allowMultiScreen)
                throw new InvalidOperationException("此操作只允许一块实体屏；多屏切换未获授权。");
            if (physical < 2 || physicalAtOrigin != 1)
                throw new InvalidOperationException("多屏活动输出必须核实恰好一个位于原点的实体主屏。");
            for (int i = 0; i < snapshot.Paths.Length; i++)
            {
                PathInfo path = snapshot.Paths[i];
                SourceMode source = GetSource(snapshot, path);
                for (int j = 0; j < i; j++)
                {
                    PathInfo other = snapshot.Paths[j];
                    SourceMode otherSource = GetSource(snapshot, other);
                    if (SameSourceRoute(path, other))
                        throw new InvalidOperationException("活动输出共享/复制同一显示源，拒绝切换。");
                    if (SourcesOverlap(source, otherSource))
                        throw new InvalidOperationException("实体屏/虚拟屏桌面区域重叠，拒绝复制或非扩展布局。");
                }
            }
        }

        private static bool SourcesOverlap(SourceMode a, SourceMode b)
        {
            long left = a.X, top = a.Y, right = left + a.Width, bottom = top + a.Height;
            long otherLeft = b.X, otherTop = b.Y, otherRight = otherLeft + b.Width, otherBottom = otherTop + b.Height;
            return left < otherRight && otherLeft < right && top < otherBottom && otherTop < bottom;
        }

        private static bool SourcesConnected(Snapshot snapshot)
        {
            SourceMode[] sources = new SourceMode[snapshot.Paths.Length];
            for (int i = 0; i < sources.Length; i++) sources[i] = GetSource(snapshot, snapshot.Paths[i]);
            bool[] seen = new bool[sources.Length];
            var pending = new Queue<int>();
            seen[0] = true;
            pending.Enqueue(0);
            int connected = 1;
            while (pending.Count != 0) {
                SourceMode source = sources[pending.Dequeue()];
                for (int i = 0; i < sources.Length; i++) {
                    if (seen[i] || !ShareEdge(source, sources[i])) continue;
                    seen[i] = true;
                    connected++;
                    pending.Enqueue(i);
                }
            }
            return connected == sources.Length;
        }

        private static bool ShareEdge(SourceMode a, SourceMode b)
        {
            long ax = a.X, ay = a.Y, bx = b.X, by = b.Y;
            long ar = ax + a.Width, ab = ay + a.Height, br = bx + b.Width, bb = by + b.Height;
            return ((ar == bx || br == ax) && ay < bb && by < ab) ||
                ((ab == by || bb == ay) && ax < br && bx < ar);
        }

        private static void ValidateOffProof(Snapshot snapshot)
        {
            ValidateArrayShapes(snapshot);
            if (snapshot.Paths.Length != 1 || snapshot.Paths[0].Target.Available == 0)
                throw new InvalidDataException("关屏凭据必须包含唯一可用的输出。");
            PathInfo path = snapshot.Paths[0];
            GetTarget(snapshot, path);
            uint desktop = DesktopIndex(path);
            if (desktop != 0xffff) GetDesktopImage(snapshot, desktop);
        }

        private static void ValidateOffPlan(Snapshot snapshot)
        {
            ValidateArrayShapes(snapshot);
            if (snapshot.Paths.Length != 1 || snapshot.Modes.Length != 1)
                throw new InvalidDataException("关屏计划必须包含唯一输出及其源模式。");
            PathInfo path = snapshot.Paths[0];
            // CCD fills in the target and desktop modes when applying this plan.
            if (path.Target.ModeIndex != Invalid || path.Target.Available == 0 ||
                !IsKnownVirtual(path.Target.Technology, snapshot.AdapterPaths[0]))
                throw new InvalidDataException("关屏计划必须指定可用虚拟屏，目标模式由 Windows 分配。");
        }

        internal enum SnapshotKind { Original, OffPlan, OffProof }

        private static void ValidateSavedSnapshot(Snapshot snapshot, SnapshotKind kind)
        {
            switch (kind)
            {
                case SnapshotKind.Original: ValidateSnapshot(snapshot, true); break;
                case SnapshotKind.OffPlan: ValidateOffPlan(snapshot); break;
                case SnapshotKind.OffProof: ValidateOffProof(snapshot); break;
                default: throw new ArgumentOutOfRangeException("kind");
            }
        }

        internal static void WriteSnapshot(Stream stream, Snapshot snapshot, SnapshotKind kind = SnapshotKind.Original)
        {
            CheckLayout();
            ValidateSavedSnapshot(snapshot, kind);
            using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(RecoveryMagic); writer.Write(RecoveryVersion);
                writer.Write(72); writer.Write(64);
                writer.Write(snapshot.Paths.Length); writer.Write(snapshot.Modes.Length);
                foreach (PathInfo path in snapshot.Paths) writer.Write(StructBytes(path));
                foreach (ModeInfo mode in snapshot.Modes) writer.Write(StructBytes(mode));
                for (int i = 0; i < snapshot.Paths.Length; i++)
                {
                    WriteText(writer, snapshot.DevicePaths[i]);
                    WriteText(writer, snapshot.AdapterPaths[i]);
                }
            }
        }

        internal static Snapshot ReadSnapshot(Stream stream, SnapshotKind kind = SnapshotKind.Original)
        {
            CheckLayout();
            if (!stream.CanSeek || stream.Length - stream.Position > MaxFileBytes)
                throw new InvalidDataException("恢复文件必须可定位且长度不超过1MiB。");
            using (BinaryReader reader = new BinaryReader(stream, Encoding.UTF8, true))
            {
                if (reader.ReadUInt64() != RecoveryMagic || reader.ReadUInt32() != RecoveryVersion ||
                    reader.ReadInt32() != 72 || reader.ReadInt32() != 64)
                    throw new InvalidDataException("恢复文件魔数、版本或结构尺寸不匹配。");
                int paths = reader.ReadInt32(), modes = reader.ReadInt32();
                int maxPaths = kind == SnapshotKind.Original ? MaxPaths : 1;
                if (paths < 1 || paths > maxPaths || modes < 1 || modes > MaxModes)
                    throw new InvalidDataException("恢复文件path/mode数量越界。");
                long minimum = (long)paths * 72 + (long)modes * 64 + (long)paths * 8;
                if (stream.Length - stream.Position < minimum) throw new InvalidDataException("恢复文件截断。");
                Snapshot snapshot = new Snapshot { Paths = new PathInfo[paths], Modes = new ModeInfo[modes],
                    DevicePaths = new string[paths], AdapterPaths = new string[paths] };
                for (int i = 0; i < paths; i++) snapshot.Paths[i] = ReadStruct<PathInfo>(reader);
                for (int i = 0; i < modes; i++) snapshot.Modes[i] = ReadStruct<ModeInfo>(reader);
                for (int i = 0; i < paths; i++)
                {
                    snapshot.DevicePaths[i] = ReadText(reader);
                    snapshot.AdapterPaths[i] = ReadText(reader);
                }
                if (stream.Position != stream.Length) throw new InvalidDataException("恢复文件含额外尾部数据。");
                ValidateSavedSnapshot(snapshot, kind);
                return snapshot;
            }
        }

        private static void WriteText(BinaryWriter writer, string value)
        {
            byte[] bytes = new UTF8Encoding(false, true).GetBytes(value);
            if (bytes.Length < 1 || bytes.Length > 2048) throw new InvalidDataException("设备身份字符串长度越界。");
            writer.Write(bytes.Length); writer.Write(bytes);
        }
        private static string ReadText(BinaryReader reader)
        {
            int length = reader.ReadInt32();
            if (length < 1 || length > 2048) throw new InvalidDataException("设备身份字符串长度越界。");
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new InvalidDataException("设备身份字符串截断。");
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        internal static byte[] StructBytes<T>(T value) where T : struct
        {
            int size = Marshal.SizeOf(typeof(T));
            IntPtr pointer = Marshal.AllocHGlobal(size);
            try
            {
                // All persisted structures are blittable and explicitly laid out;
                // zeroing also keeps any ABI padding deterministic.
                byte[] bytes = new byte[size];
                Marshal.Copy(bytes, 0, pointer, size);
                Marshal.StructureToPtr(value, pointer, false);
                Marshal.Copy(pointer, bytes, 0, size);
                return bytes;
            }
            finally { Marshal.FreeHGlobal(pointer); }
        }
        private static T ReadStruct<T>(BinaryReader reader) where T : struct
        {
            int size = Marshal.SizeOf(typeof(T));
            byte[] bytes = reader.ReadBytes(size);
            if (bytes.Length != size) throw new InvalidDataException("结构数据截断。");
            IntPtr pointer = Marshal.AllocHGlobal(size);
            try { Marshal.Copy(bytes, 0, pointer, size); return (T)Marshal.PtrToStructure(pointer, typeof(T)); }
            finally { Marshal.FreeHGlobal(pointer); }
        }

        internal static void CheckLayout()
        {
            if (Marshal.SizeOf(typeof(Luid)) != 8 || Marshal.SizeOf(typeof(PathSource)) != 20 ||
                Marshal.SizeOf(typeof(PathTarget)) != 48 || Marshal.SizeOf(typeof(PathInfo)) != 72 ||
                Marshal.SizeOf(typeof(ModeInfo)) != 64 || Marshal.SizeOf(typeof(TargetName)) != 420 ||
                Marshal.SizeOf(typeof(SourceName)) != 84 || Marshal.SizeOf(typeof(AdapterName)) != 276 ||
                Marshal.OffsetOf(typeof(PathInfo), "Target").ToInt32() != 20 ||
                Marshal.OffsetOf(typeof(PathInfo), "Flags").ToInt32() != 68)
                throw new InvalidOperationException("CCD互操作结构尺寸/偏移与Windows ABI不一致，拒绝调用API。");
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Luid { internal uint Low; internal int High; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Rational { internal uint Numerator, Denominator; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct PathSource { internal Luid Adapter; internal uint Id, ModeIndex, Status; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct PathTarget
        {
            internal Luid Adapter;
            internal uint Id, ModeIndex, Technology, Rotation, Scaling;
            internal Rational Refresh;
            internal uint ScanLine;
            internal int Available; // Win32 BOOL, not a one-byte bool.
            internal uint Status;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct PathInfo { internal PathSource Source; internal PathTarget Target; internal uint Flags; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct SourceMode { internal uint Width, Height, PixelFormat; internal int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct DesktopRectangle { internal int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct DesktopImage
        {
            internal int SourceWidth, SourceHeight;
            internal DesktopRectangle Region, Clip;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Signal
        {
            internal ulong PixelRate;
            internal Rational HSync, VSync;
            internal uint ActiveWidth, ActiveHeight, TotalWidth, TotalHeight, VideoStandard, ScanLine;
        }
        [StructLayout(LayoutKind.Explicit, Size = 64)]
        internal struct ModeInfo
        {
            [FieldOffset(0)] internal uint InfoType;
            [FieldOffset(4)] internal uint Id;
            [FieldOffset(8)] internal Luid Adapter;
            [FieldOffset(16)] internal SourceMode Source;
            // Covers the entire 48-byte union, including desktop-image data and
            // source padding when round-tripping a QueryDisplayConfig snapshot.
            [FieldOffset(16)] internal Signal Target;
            [FieldOffset(16)] internal DesktopImage Desktop;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct DeviceHeader { internal uint Type, Size; internal Luid Adapter; internal uint Id; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct TargetName
        {
            internal DeviceHeader Header;
            internal uint Flags, Technology;
            internal ushort Manufacturer, Product;
            internal uint Connector;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string FriendlyName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string DevicePath;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct SourceName
        {
            internal DeviceHeader Header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string GdiName;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct AdapterName
        {
            internal DeviceHeader Header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string DevicePath;
        }

        // Official definitions checked against Microsoft Learn:
        // winuser/nf-winuser-{querydisplayconfig,setdisplayconfig,displayconfiggetdeviceinfo}
        // wingdi/ns-wingdi-displayconfig_{path_info,mode_info,target_device_name}
        private static class Native
        {
            [DllImport("user32.dll", ExactSpelling = true)]
            internal static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
            [DllImport("user32.dll", ExactSpelling = true)]
            internal static extern int QueryDisplayConfig(uint flags, ref uint pathCount,
                [Out] PathInfo[] paths, ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topologyId);
            [DllImport("user32.dll", ExactSpelling = true)]
            internal static extern int SetDisplayConfig(uint pathCount, [In] PathInfo[] paths,
                uint modeCount, [In] ModeInfo[] modes, uint flags);
            [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", ExactSpelling = true, CharSet = CharSet.Unicode)]
            internal static extern int GetSourceName(ref SourceName name);
            [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", ExactSpelling = true, CharSet = CharSet.Unicode)]
            internal static extern int GetTargetName(ref TargetName name);
            [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", ExactSpelling = true, CharSet = CharSet.Unicode)]
            internal static extern int GetAdapterName(ref AdapterName name);
        }
    }
}
