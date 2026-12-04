using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace OledPrototype
{
    // A separate process restores only after the exact parent has exited.
    internal sealed class Guardian
    {
        internal const string PreparationCommand = "--preparation-watchdog";
        private EventWaitHandle stop, pulse, arm, ready;
        private EventWaitHandle extendedApply, physicalApply;
        private readonly GuardianLifetime lifetime;

        internal Guardian(string recoveryFile, int trialSeconds, string trustedProfile = null,
            bool preparation = false, bool desktopDetach = false)
        {
            lifetime = new GuardianLifetime(delegate { if (stop != null) stop.Set(); }, Cleanup, Program.Log);
            try {
                string name = @"Local\OLEDPrototype." + Guid.NewGuid().ToString("N");
                stop = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".stop");
                pulse = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".pulse");
                arm = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".arm");
                ready = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".ready");
                if (preparation || desktopDetach) {
                    extendedApply = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".extend");
                    physicalApply = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".physical");
                }
                using (Process me = Process.GetCurrentProcess()) {
                    Process child = Process.Start(new ProcessStartInfo {
                        FileName = me.MainModule.FileName,
                        Arguments = (preparation ? PreparationCommand : "--watchdog") + " " +
                            me.Id + " " + me.StartTime.ToUniversalTime().Ticks + " " +
                            Quote(recoveryFile) + " " + Quote(name) + " " + trialSeconds +
                            (desktopDetach ? " --desktop-detach" : trustedProfile == null ? "" : " " + Quote(trustedProfile)),
                        UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
                    });
                    if (child == null) throw new InvalidOperationException("恢复进程未启动，取消关屏。");
                    lifetime.Attach(new GuardianChild(child));
                }
                if (!ready.WaitOne(5000)) throw new InvalidOperationException("恢复进程未就绪，取消关屏。");
            } catch (Exception ex) { throw GuardianStartException.Capture(ex, lifetime); }
        }

        internal void Pulse() { lifetime.Use(delegate { pulse.Set(); }, true); }
        internal bool IsAlive { get { return lifetime.IsAlive; } }
        internal void Arm() { lifetime.Use(delegate { pulse.Set(); arm.Set(); }, false); }
        internal void MarkPreparationApply(bool physicalOnly)
        {
            lifetime.Use(delegate {
                if (!(physicalOnly ? physicalApply : extendedApply).Set())
                    throw new InvalidOperationException("Could not publish the preparation APPLY stage.");
            }, false);
        }
        internal void DisableHeartbeat() { lifetime.DisableHeartbeat(); }
        // All callers receive the same task. True confirms child exit (or no child was started).
        // After a 3s confirmation budget, false retains the snapshot; local handles are disposed.
        // Cleanup is attempted once on either result; no infinite stop observer is left behind.
        internal Task<bool> StopAsync() { return lifetime.StopAsync(); }
        internal void Stop() { lifetime.Stop(); }
        private void Cleanup()
        {
            DisposeHandle(stop); DisposeHandle(pulse); DisposeHandle(arm); DisposeHandle(ready);
            DisposeHandle(extendedApply); DisposeHandle(physicalApply);
        }
        private static void DisposeHandle(EventWaitHandle handle)
        {
            if (handle == null) return;
            try { handle.Dispose(); }
            catch (Exception ex) { RecoveryTermination.Log(Program.Log, "guardian_handle_cleanup_error: " + ex.Message); }
        }
        private static string Quote(string s) { return "\"" + s + "\""; }

        private sealed class GuardianChild : IGuardianChild
        {
            private readonly Process child;
            internal GuardianChild(Process child) { this.child = child; }
            public bool HasExited { get { return child.HasExited; } }
            public bool WaitForExit(int milliseconds) { return child.WaitForExit(milliseconds); }
            public void Dispose() { child.Dispose(); }
        }

        private sealed class RecoveryParent : IRecoveryParent
        {
            private readonly Process parent;
            private readonly int pid;
            private readonly long ticks;
            internal RecoveryParent(Process parent)
            {
                this.parent = parent;
                // Pin this process object's OS handle before recording identity. Never reopen by PID.
                IntPtr pinned = parent.Handle;
                pid = parent.Id;
                ticks = parent.StartTime.ToUniversalTime().Ticks;
                if (pinned == IntPtr.Zero) throw new InvalidOperationException("Parent handle unavailable.");
            }
            public int Id { get { return pid; } }
            public long StartTicks { get { return ticks; } }
            public bool HasExited { get { return parent.HasExited; } }
            public void Kill() { parent.Kill(); }
            public bool WaitForExit(int milliseconds) { return parent.WaitForExit(milliseconds); }
        }

        private sealed class RecoveryStop : IRecoveryStop
        {
            private readonly EventWaitHandle stop;
            private readonly Stopwatch clock = Stopwatch.StartNew();
            internal RecoveryStop(EventWaitHandle stop) { this.stop = stop; }
            public bool Requested { get { return stop.WaitOne(0); } }
            public long Milliseconds { get { return clock.ElapsedMilliseconds; } }
            public bool Wait(int milliseconds) { return stop.WaitOne(milliseconds); }
        }

        internal static int Run(string[] args)
        {
            bool preparation = args.Length > 0 && String.Equals(args[0], PreparationCommand, StringComparison.OrdinalIgnoreCase);
            if (args.Length != 6 && (preparation || args.Length != 7)) return 2;
            int pid = Int32.Parse(args[1]), seconds = Int32.Parse(args[5]);
            long startTicks = Int64.Parse(args[2]);
            string snapshot = args[3], name = args[4];
            bool desktopDetach = !preparation && args.Length == 7 && args[6] == "--desktop-detach";
            bool guardedPreparation = preparation || desktopDetach;
            using (EventWaitHandle stop = EventWaitHandle.OpenExisting(name + ".stop"))
            using (EventWaitHandle pulse = EventWaitHandle.OpenExisting(name + ".pulse"))
            using (EventWaitHandle arm = EventWaitHandle.OpenExisting(name + ".arm"))
            using (EventWaitHandle ready = EventWaitHandle.OpenExisting(name + ".ready"))
            using (EventWaitHandle extendedApply = guardedPreparation ? EventWaitHandle.OpenExisting(name + ".extend") : null)
            using (EventWaitHandle physicalApply = guardedPreparation ? EventWaitHandle.OpenExisting(name + ".physical") : null)
            using (Mutex trayInstance = preparation || args.Length == 7 ? Mutex.OpenExisting(ScreenOffTray.Program.MutexName) : null)
            {
                Process parent = null;
                try {
                    if (stop.WaitOne(0)) return 0;
                    RecoveryParent exact;
                    try {
                        if (stop.WaitOne(0)) return 0;
                        parent = Process.GetProcessById(pid);
                        if (stop.WaitOne(0)) return 0;
                        exact = new RecoveryParent(parent);
                        if (exact.Id != pid || exact.StartTicks != startTicks) return 3;
                    } catch { return 3; }
                    RecoveryStop cancellation = new RecoveryStop(stop);
                    Stopwatch elapsed = Stopwatch.StartNew(); long lastPulse = 0, armedAt = -1;
                    // Pin the verified plan in the child before the parent can APPLY.
                    var preparationPlan = desktopDetach ? ScreenOffTray.AutoSetupNative.LoadDesktopDetachPlan(snapshot) :
                        preparation ? LoadPreparationPlan(snapshot) : null;
                    if (cancellation.Requested) return 0;
                    ready.Set();
                    while (true) {
                        if (cancellation.Requested) return 0;
                        int signaled = WaitHandle.WaitAny(new WaitHandle[] { stop, pulse }, 200);
                        if (signaled == 0 || cancellation.Requested) return 0;
                        if (signaled == 1) lastPulse = elapsed.ElapsedMilliseconds;
                        if (armedAt < 0 && arm.WaitOne(0)) { armedAt = elapsed.ElapsedMilliseconds; lastPulse = armedAt; }
                        bool exited = false;
                        if (cancellation.Requested) return 0;
                        try { exited = exact.HasExited; } catch { }
                        if (armedAt < 0) { if (exited) return 0; continue; }
                        // The six-argument legacy form is only an unarmed
                        // installation probe. It has no recovery ownership proof.
                        if (trayInstance == null) { Program.Log("watchdog_unscoped_arm_rejected"); return 1; }
                        bool trialExpired = seconds > 0 && elapsed.ElapsedMilliseconds - armedAt >= seconds * 1000L;
                        bool hung = elapsed.ElapsedMilliseconds - lastPulse >= 8000;
                        if (!trialExpired && !hung && !exited) continue;
                        return RecoveryTermination.Run(exact, pid, startTicks, cancellation, delegate {
                            if (cancellation.Requested) return 0;
                            if (guardedPreparation) {
                                AcquireTrayInstance(trayInstance);
                                try {
                                    var platform = desktopDetach ? new ScreenOffTray.AutoSetupNative(preparationPlan) :
                                        new ScreenOffTray.AutoSetupNative();
                                    return RecoverPreparation(preparationPlan, extendedApply.WaitOne(0), physicalApply.WaitOne(0),
                                        cancellation, platform, Program.Log);
                                } finally { trayInstance.ReleaseMutex(); }
                            }
                            return RecoverOwned(snapshot, args[6], cancellation, trayInstance);
                        }, Program.Log);
                    }
                } finally { if (parent != null) parent.Dispose(); }
            }
        }

        internal static ScreenOffTray.AutoSetupPlan LoadPreparationPlan(string path)
        {
            DisplayBackend.Snapshot original, route;
            using (var file = File.OpenRead(path)) original = DisplayBackend.ReadSnapshot(file);
            using (var file = File.OpenRead(RuntimeMaintenance.OffProofPlanPath(path)))
                route = DisplayBackend.ReadSnapshot(file, DisplayBackend.SnapshotKind.OffPlan);
            return ScreenOffTray.DisplayAutoCcd.Build(original, new DisplayBackend.Plan {
                Paths = route.Paths, Modes = route.Modes, DevicePath = route.DevicePaths[0], AdapterPath = route.AdapterPaths[0]
            });
        }

        internal static int RecoverPreparation(ScreenOffTray.AutoSetupPlan plan, bool extendedApply, bool physicalApply,
            IRecoveryStop stop, ScreenOffTray.IAutoSetupPlatform platform, Action<string> log)
        {
            try {
                if (stop.Requested) return 0;
                var current = platform.Capture();
                if (stop.Requested) return 0;
                bool desktopDetach = plan.Extended == null;
                // A detach APPLY can leave its owned virtual route partly changed.
                // Scope verification below validates the physical sub-layout in that case.
                if (!desktopDetach) DisplayBackend.ValidateSnapshot(current);
                try {
                    DisplayBackend.VerifySwitchSnapshot(plan.Original, current, true);
                    log("preparation_watchdog_original_already_restored");
                    return 0;
                } catch (InvalidOperationException) { }
                if (!(desktopDetach ? physicalApply : extendedApply))
                    throw new InvalidOperationException("No preparation APPLY was submitted.");
                ScreenOffTray.DisplayAutoCcd.CheckRecoveryScope(plan, current, physicalApply);
                // The same strict path as local recovery rechecks the captured
                // layout on both sides of VALIDATE, just before native APPLY.
                platform.Apply(current, plan.Original, delegate {
                    if (stop.Requested) throw new OperationCanceledException();
                });
                DisplayBackend.VerifySwitchSnapshot(plan.Original, platform.Capture(), true);
                log("preparation_watchdog_recovery_verified");
                return 0;
            } catch (Exception ex) {
                if (stop.Requested) return 0;
                log("preparation_watchdog_snapshot_retained: " + ex.Message);
                return 1;
            }
        }

        internal static DisplayBackend.Snapshot LoadOffRecoveryProof(string path, out bool exact, Action<string> log)
        {
            string proof = RuntimeMaintenance.OffProofPath(path);
            string marker = RuntimeMaintenance.OffProofReadyPath(path);
            exact = File.Exists(marker);
            // A published exact proof supersedes the pre-APPLY plan, even if
            // it fails validation. Only interrupted publication can use the plan.
            string chosen = exact ? proof : RuntimeMaintenance.OffProofPlanPath(path);
            if (!File.Exists(chosen)) return null;
            try {
                if (!exact) {
                    using (var plan = File.OpenRead(chosen))
                        return DisplayBackend.ReadSnapshot(plan, DisplayBackend.SnapshotKind.OffPlan);
                }

                string expected = File.ReadAllText(marker).Trim();
                using (var file = File.OpenRead(chosen))
                using (var reader = new BinaryReader(file)) {
                    long length = file.Length;
                    if (length > DisplayBackend.MaxFileBytes)
                        throw new InvalidDataException("off proof exceeds the snapshot size limit");
                    // Hash and parse the same bytes from a single read of the published proof.
                    byte[] bytes = reader.ReadBytes((int)length);
                    if (bytes.Length != length) throw new EndOfStreamException("off proof ended before the expected length");
                    using (var sha = SHA256.Create()) {
                        string actual = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
                        if (!String.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("off proof hash differs from ready marker");
                    }
                    using (var content = new MemoryStream(bytes, false))
                        return DisplayBackend.ReadSnapshot(content, DisplayBackend.SnapshotKind.OffProof);
                }
            } catch (Exception ex) {
                log("watchdog_off_evidence_unreadable: " + ex.Message);
                return null;
            }
        }

        internal static bool TryRecoverOffProof(DisplayBackend.Snapshot proof, bool exact,
            Func<DisplayBackend.Snapshot, bool> tryExact, Func<DisplayBackend.Snapshot, bool> tryPlan)
        {
            return proof != null && (exact ? tryExact(proof) : tryPlan(proof));
        }

        private static void AcquireTrayInstance(Mutex trayInstance)
        {
            // The child held a handle before acknowledging Ready, so another
            // launch cannot recreate the instance object after the pinned parent dies.
            try {
                if (!trayInstance.WaitOne(0)) throw new InvalidOperationException("The tray instance mutex is still owned.");
            } catch (AbandonedMutexException) { }
        }

        private static int RecoverOwned(string path, string trustedProfile, IRecoveryStop stop, Mutex trayInstance)
        {
            AcquireTrayInstance(trayInstance);
            try {
                DisplayBackend.Snapshot snapshot;
                using (var file = File.OpenRead(path)) snapshot = DisplayBackend.ReadSnapshot(file);
                bool exactOffProof;
                DisplayBackend.Snapshot off = LoadOffRecoveryProof(path, out exactOffProof, Program.Log);
                if (off == null) Program.Log("watchdog_waiting_for_original_scene; no_off_layout");
                return VerifyOwnedRecovery(stop, () => DisplayBackend.PhysicalFallbackKey(snapshot),
                    () => DisplayBackend.IsOriginalActive(snapshot, () =>
                        ScreenOffTray.DisplaySetupState.MatchesOffScene(trustedProfile, ScreenOffTray.DisplaySetupProbe.Probe())),
                    off == null ? (Func<Action, bool>)null : applying => TryRecoverOffProof(off, exactOffProof,
                        proof => DisplayBackend.TryRecoverManaged(snapshot, proof, () => stop.Requested, applying),
                        proof => DisplayBackend.TryRecoverPlanned(snapshot, proof, () => stop.Requested, applying)),
                    Program.Log);
            } finally { trayInstance.ReleaseMutex(); }
        }

        internal static int VerifyOwnedRecovery(IRecoveryStop stop, Func<string> readFallback, Func<bool> readOriginal,
            Func<Action, bool> tryRecover, Action<string> log)
        {
            const int stabilityMilliseconds = 2000;
            long originalSince = -1;
            string fallbackIdentity = null;
            bool applied = false;
            int applyAttempts = 0;
            string lastFailure = null;
            while (!stop.Requested) {
                int wait = 15000;
                try {
                    string fallback = readFallback();
                    if (stop.Requested) return 0;
                    bool original = fallback == null && readOriginal();
                    if (stop.Requested) return 0;
                    if (original || fallback != null) {
                        // A null key denotes the full original only while a sample is pending.
                        long now = stop.Milliseconds;
                        if (originalSince < 0 || fallback != fallbackIdentity) {
                            originalSince = now;
                            fallbackIdentity = fallback;
                        } else if (now - originalSince >= stabilityMilliseconds) {
                            if (fallback != null) {
                                log("watchdog_physical_fallback_verified; full_snapshot_retained");
                                return 1;
                            }
                            log(applied ? "watchdog_recovery_verified" : "watchdog_original_already_restored");
                            return 0;
                        }
                        wait = (int)(stabilityMilliseconds - (now - originalSince));
                    } else {
                        originalSince = -1;
                        if (tryRecover != null && applyAttempts < 3) {
                            bool recovered = tryRecover(() => applyAttempts++);
                            applied = applied || recovered;
                            if (applied) wait = stabilityMilliseconds;
                        }
                    }
                    lastFailure = null;
                } catch (Exception ex) {
                    originalSince = -1;
                    if (lastFailure != ex.Message) log("watchdog_owned_scene_check_failed: " + ex.Message);
                    lastFailure = ex.Message;
                }
                if (stop.Wait(wait)) return 0;
            }
            return 0;
        }
    }
}
