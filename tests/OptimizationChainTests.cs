using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ScreenOffTray.Playback;
using OledPrototype;

namespace ScreenOffTray.Tests
{
    internal static class OptimizationChainTests
    {
        private static int checks;
        private static void Check(bool value, string name) { if (!value) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
        private sealed class Clock : IAutoSetupClock { internal long Now; public long Milliseconds { get { return Now; } } }
        private sealed class Scheduler : IAutoSetupScheduler {
            internal Action Due;
            public IDisposable Schedule(Action action, int ms) { Due = action; return new Ticket(); }
            private sealed class Ticket : IDisposable { public void Dispose() { } }
        }
        private sealed class Evidence : IDisplayEvidenceStore {
            internal int Writes;
            internal string Profile = "p";
            public DisplayEvidence Load() { return new DisplayEvidence { Observed=Profile, Completed=Profile, Checked=DateTime.UtcNow.ToString("o") }; }
            public void Save(DisplayEvidence value) { Writes++; }
        }
        private static void Queries()
        {
            var queue = new ConcurrentQueue<Action>(); var clock = new Clock(); var scheduler = new Scheduler(); var evidence = new Evidence();
            int reads = 0;
            using (var entered = new ManualResetEvent(false)) using (var release = new ManualResetEvent(false))
            using (var returned = new ManualResetEvent(false))
            using (var state = new DisplaySetupState(a=>queue.Enqueue(a), evidence, ()=>{throw new Exception("No display platform permitted");},
                ()=> {
                    if (++reads > 1) return new DisplaySetupResult { Profile="p", PhysicalOnly=true, Compatible=true };
                    entered.Set(); release.WaitOne(); returned.Set();
                    return new DisplaySetupResult { Profile="late", MatchingLive=true };
                }, clock, scheduler)) {
                state.Recheck(); Check(entered.WaitOne(3000), "query enters one fake worker");
                Check(state.Checking && !state.IsReady, "in-flight query really closes start gate (baseline refusal reproduced)");
                clock.Now=30000;
#if BASELINE
                Check(scheduler.Due==null && state.Checking, "baseline has no independently scheduled query deadline");
#else
                scheduler.Due(); Action action; while(queue.TryDequeue(out action)) action();
                Check(!state.Checking && !state.IsReady && state.WaitingForPreviousQuery, "deadline releases UI wait but retains occupied native reader");
                state.Recheck(); Check(state.WaitingForPreviousQuery, "repeat read cannot replace blocked worker");
#endif
                release.Set(); Check(returned.WaitOne(3000), "fake query actually returns");
                SpinWait.SpinUntil(()=>!queue.IsEmpty,3000);
                Action posted; while(queue.TryDequeue(out posted)) posted();
#if !BASELINE
                Check(!state.IsReady && evidence.Writes==0 && state.Result.Diagnostics=="read_only_query_timeout", "late result cannot write evidence or become ready");
                clock.Now += 4999; state.CheckSettlingScene();
                Check(reads==1, "timeout recovery waits for the old reader and a low-frequency retry deadline");
                clock.Now++; state.CheckSettlingScene();
                if (!SpinWait.SpinUntil(()=>!queue.IsEmpty,3000)) throw new Exception("Fresh post-timeout query did not complete");
                while(queue.TryDequeue(out posted)) posted();
                Check(reads==2 && !state.IsReady && state.Result.Profile=="p", "a fresh post-timeout query begins normal stable verification");
#endif
            }
        }

#if !BASELINE
        private static void ReuseVerifiedDisplayReturn(bool multiScreen)
        {
            const int probeMs = 244;
            var evidence = new Evidence();
            var clock = new Clock();
            var queue = new ConcurrentQueue<Action>();
            var original = new DisplaySetupResult { Profile = evidence.Profile, PhysicalOnly = true, Compatible = true };
            if (multiScreen) {
                original.Profile = DisplayReadinessPolicy.MultiProfilePrefix + "two-extended-displays";
                original.MultiScreenTrial = original.MultiScreenReady = original.SceneObserved = true;
                original.PhysicalCount = 2;
            }
            var currentScene = original;
            int probes = 0;
            using (var state = new DisplaySetupState(a => queue.Enqueue(a), evidence,
                () => { throw new Exception("Display changes forbidden"); }, () => { probes++; return currentScene; },
                clock, new Scheduler())) {
                Action finishProbe = delegate {
                    clock.Now += probeMs;
                    Action callback;
                    if (!SpinWait.SpinUntil(() => !queue.IsEmpty, 3000) || !queue.TryDequeue(out callback))
                        throw new Exception("Expected setup probe");
                    callback();
                };
                // Model the ordinary post-session recheck as a control.
                state.Invalidate();
                clock.Now = 2000; state.CheckSettlingScene(); finishProbe();
                Check(!state.IsReady, "ordinary idle recheck still needs a second matching sample");
                clock.Now += 2000; state.CheckSettlingScene(); finishProbe();
                Check(state.IsReady && clock.Now == 4488 && probes == 2,
                    "ordinary post-session recheck takes 4488 ms and two probes in the model");

                state.SignalTopologyChange();
                state.Invalidate();
                long version = state.TopologyVersion;
                long start = clock.Now;
                var observer = new OffOutputCheck(query => Task.FromResult(query()));
                var verify = state.CaptureOffSceneCheck();
                observer.Arm(start, () => new OffOutputSample(verify()));
                observer.Poll(start, version);
                Check(observer.Poll(start + probeMs, version) == null && !observer.VerifiedReturn.HasValue,
                    "the first full-layout sample cannot certify recovery");
                observer.Poll(start + probeMs + 1999, version);
                Check(probes == 3 && !state.IsReady, "no confirmation read starts before two seconds");
                long secondRead = start + probeMs + 2000;
                observer.Poll(secondRead, version);
                long verifiedAt = secondRead + probeMs;
                Check(observer.Poll(verifiedAt, version) == OffOutputReading.PhysicalActive && observer.VerifiedReturn.HasValue,
                    "the second full-layout sample publishes the stable scene");
                VerifiedDisplayReturn proof = observer.VerifiedReturn.Value;

                var session = (OledSession)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(OledSession));
                try {
                    var fields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    var flow = new SessionFlow();
                    var stopBarrier = new RecoveryStopBarrier();
                    typeof(OledSession).GetField("flow", fields).SetValue(session, flow);
                    typeof(OledSession).GetField("stopBarrier", fields).SetValue(session, stopBarrier);
                    typeof(OledSession).GetField("verifiedReturn", fields).SetValue(session, (VerifiedDisplayReturn?)proof);
                    var tray = (TrayApplicationContext)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(TrayApplicationContext));
                    typeof(TrayApplicationContext).GetField("_session", fields).SetValue(tray, session);
                    typeof(TrayApplicationContext).GetField("_setup", fields).SetValue(tray, state);
                    typeof(TrayApplicationContext).GetField("_migrationDone", fields).SetValue(tray, true);
                    var sessionChanged = typeof(TrayApplicationContext).GetMethod("SessionChanged", fields);
                    clock.Now = verifiedAt;
                    var input = new InputGate();
                    input.StartOff(0, null);
                    var wake = input.Handle(InputKind.KeyDown, 160, false, 3100);
                    Check(wake.Block && wake.RequestWake, "the first physical Shift is consumed to request wake");
                    input.MarkDisplayOn(verifiedAt);
                    flow.Complete(verifiedAt, true, displayRestored: true);
                    sessionChanged.Invoke(tray, null);
                    Check(!session.TakeVerifiedReturn().HasValue, "held input prevents using the stable scene");
                    if (multiScreen) {
                        Check(!flow.Drain(verifiedAt, true, true) && flow.Drain(verifiedAt + 1000, true, true),
                            "a verified two-display handback can finish the wait after a missed release");
                        Check(flow.EffectiveIdle(60000, verifiedAt + 1000) == 0 &&
                            input.Handle(InputKind.KeyUp, 160, false, verifiedAt + 1001).Block &&
                            !input.Handle(InputKind.KeyDown, 160, false, verifiedAt + 1002).Block,
                            "idle restarts while the late wake release is consumed and the next press passes");
                    } else {
                        flow.Drain(verifiedAt, false);
                    }
                    var stop = new TaskCompletionSource<bool>();
                    var confirmed = stopBarrier.Observe(() => stop.Task, null, null);
                    typeof(OledSession).GetField("outstandingRecoveryReaders", fields).SetValue(session, 1);
                    sessionChanged.Invoke(tray, null);
                    int generation = (int)typeof(DisplaySetupState).GetField("generation", fields).GetValue(state);
                    sessionChanged.Invoke(tray, null);
                    Check(!state.IsReady && !session.TakeVerifiedReturn().HasValue &&
                        generation == (int)typeof(DisplaySetupState).GetField("generation", fields).GetValue(state),
                        "repeated idle notifications neither bypass a pending recovery stop nor restart settling");
                    stop.SetResult(true);
                    Check(confirmed.Wait(3000) && !session.TakeVerifiedReturn().HasValue,
                        "confirmed guardian exit still waits for recovery readers");
                    typeof(OledSession).GetField("outstandingRecoveryReaders", fields).SetValue(session, 0);

                    sessionChanged.Invoke(tray, null);
                    Check(!session.TakeVerifiedReturn().HasValue && state.IsReady && state.SettledScene == original,
                        "the tray publishes the stable scene once after input drains and recovery stops");
                    if (multiScreen) Check(state.MultiScreenReady && state.TrustedOffProfile == original.Profile,
                        "two verified original outputs retain their own trusted profile after the input wait");
                    sessionChanged.Invoke(tray, null);
                    Check(state.IsReady, "a later idle notification keeps published readiness");
                    Check(probes == 4 && evidence.Writes == 0,
                        "verified return adds no extra probe or settling delay before readiness");
                    currentScene = new DisplaySetupResult { Profile = "unannounced-scale-change", PhysicalOnly = true, Compatible = true, SceneObserved = true };
                    clock.Now += 2000; state.CheckSettlingScene(); finishProbe();
                    Check(!state.IsReady && probes == 5, "one background audit revokes readiness for an unannounced display change");
                    typeof(OledSession).GetField("verifiedReturn", fields).SetValue(session, (VerifiedDisplayReturn?)proof);
                    stopBarrier.RetainUnconfirmed();
                    Check(!session.TakeVerifiedReturn().HasValue, "unconfirmed recovery exit cannot enable the fast path");
                } finally { GC.SuppressFinalize(session); }

                state.SignalTopologyChange();
                Check(!state.IsReady && !state.TryAcceptVerifiedReturn(proof),
                    "a Windows notification immediately invalidates an already published or delayed return");
                observer.Poll(verifiedAt + 1, version + 1);
                Check(!observer.VerifiedReturn.HasValue, "a new topology discards the observer's stable proof");
                state.Invalidate();
                state.DisableSceneNotifications();
                Check(!state.TryAcceptVerifiedReturn(new VerifiedDisplayReturn(original, state.TopologyVersion)),
                    "a stable snapshot cannot bypass unavailable topology notifications");
            }
        }

        private static void TrustedDisplayScenes()
        {
            const string expected = "display|adapter|1920x1080|120|1|mtt|mtt-adapter|1";
            var evidence = new Evidence { Profile = expected };
            var queue = new ConcurrentQueue<Action>();
            var clock = new Clock();
            var scheduler = new Scheduler();
            var original = new DisplaySetupResult { Profile = expected, PhysicalOnly = true, Compatible = true, SceneObserved = true };
            var current = original;
            int reads = 0;
            Action duringRead = null;
            using (var state = new DisplaySetupState(a => queue.Enqueue(a), evidence, () => { throw new Exception("Display changes forbidden"); },
                       () => { reads++; if (duringRead != null) duringRead(); return current; }, clock, scheduler)) {
                Action finishRead = delegate {
                    Action callback;
                    if (!SpinWait.SpinUntil(() => !queue.IsEmpty, 3000) || !queue.TryDequeue(out callback))
                        throw new Exception("Expected read to post its result");
                    callback();
                };
                Action signal = delegate { state.SignalTopologyChange(); state.Invalidate(); };
                state.Recheck();
                finishRead();
                Check(state.ScenePaused && !state.IsReady && reads == 1, "saved scene needs a second matching read at startup");
                clock.Now = 1999; state.CheckSettlingScene();
                Check(!state.IsReady && reads == 1, "scene cannot resume before a full two seconds of stability");
                clock.Now++; state.CheckSettlingScene(); finishRead();
                Check(state.IsReady, "second read verifies initial scene");
                var uncommitted = new PreparationAttempt(1, clock.Now, false);
                clock.Now += 60000; state.CheckSettlingScene();
                Check(reads == 2, "stable scene does not request a periodic probe");

                state.SignalTopologyChange();
                Check(!state.IsReady, "Windows notification invalidates the start gate before UI dispatch");
                Check(!state.TryCommitOff(uncommitted.Commit) && uncommitted.Pending,
                    "invalidated scene cannot commit a waiting native switch");
                state.Invalidate();
                current = new DisplaySetupResult { Profile = expected, MatchingLive = true, SceneObserved = true };
                clock.Now += 2000; state.CheckSettlingScene(); finishRead();
                Check(state.SceneUntrusted && state.HasTrustedPreparation && evidence.Writes == 0 &&
                      state.ScenePauseDetail(true).Contains("virtual"), "an additional active virtual output suspends off without erasing proof");
                int readsWhilePaused = reads;
                clock.Now += 60000; state.CheckSettlingScene();
                Check(reads == readsWhilePaused, "settled virtual scene waits for a new signal");

                current = original; signal();
                clock.Now += 2000; state.CheckSettlingScene(); finishRead();
                Check(!state.IsReady, "first read of returning physical layout does not restart idle");
                clock.Now += 1000; signal();
                clock.Now += 1999; state.CheckSettlingScene();
                Check(!state.IsReady && reads == readsWhilePaused + 1, "a second topology notification resets the settling delay");
                duringRead = state.SignalTopologyChange;
                clock.Now++; state.CheckSettlingScene(); finishRead();
                Check(!state.IsReady, "a Windows signal during a read invalidates that sample before publication");
                duringRead = null; state.Invalidate();
                clock.Now += 2000; state.CheckSettlingScene(); finishRead();
                clock.Now += 2000; state.CheckSettlingScene(); finishRead();
                Check(state.IsReady && evidence.Writes == 0, "same physical scene restores readiness with no preparation or config write");

                current = new DisplaySetupResult { SceneUnusable = true, En = "Managed display unavailable" };
                signal();
                clock.Now += 2000; state.CheckSettlingScene(); finishRead();
                Check(state.SceneUntrusted && state.ScenePauseDetail(true).Contains("unavailable"), "temporarily unlisted MttVDD holds all screen-off actions");
                current = original;
                clock.Now += 5000; state.CheckSettlingScene(); finishRead();
                clock.Now += 2000; state.CheckSettlingScene(); finishRead();
                Check(state.IsReady && evidence.Writes == 0, "silent return of the inactive managed display resumes via bounded recheck");

                long submittedVersion = state.TopologyVersion;
                int admittedApplies = 0;
                Check(state.TryCommitOff(delegate {
                    admittedApplies++;
                    Check(Task.Run((Action)state.SignalTopologyChange).Wait(3000), "in-flight native submission does not block Windows notifications");
                    Check(!state.TryUseScene(submittedVersion, () => { throw new Exception("Stale recovery handoff executed"); }),
                        "new notification rejects old recovery observation even while a submission owns the boundary");
                    return true;
                }) && admittedApplies == 1, "one admitted native submission keeps ownership through its action");
                Check(!state.IsReady && !state.TryUseScene(submittedVersion, () => { throw new Exception("Stale handoff after submission"); }),
                    "leaving the submission preserves notifications received inside it");

                var beforeOff = state.CaptureOffSceneCheck();
                current = new DisplaySetupResult { Profile = expected.Replace("|120|", "|144|"), PhysicalOnly = true, Compatible = true, SceneObserved = true };
                Check(beforeOff() == null, "fresh check before native switch detects scaling changes even without a notification");
                signal(); clock.Now += 2000; state.CheckSettlingScene(); finishRead();
                Check(state.SceneUntrusted && state.ScenePauseDetail(true).Contains("scaling"), "changed DPI stays paused with the scaling reason");
                current.Profile = expected.Replace("display|", "other-display|");
                signal(); clock.Now += 2000; state.CheckSettlingScene(); finishRead();
                Check(state.SceneUntrusted && state.ScenePauseDetail(true).Contains("different physical"), "a different physical device stays paused with the identity reason");

                current = null; signal();
                clock.Now += 2000; state.CheckSettlingScene(); finishRead();
                Check(state.SceneUntrusted && state.ScenePauseDetail(true).Contains("failed"), "an unknown scene pauses with the read failure reason");
                int unknown = reads;
                clock.Now += 4999; state.CheckSettlingScene();
                Check(reads == unknown, "unknown scene fallback uses a low-frequency check");
                clock.Now++; state.CheckSettlingScene();
                Check(state.Checking && state.SceneUntrusted && !state.SceneSettling && state.HasPresentableResult &&
                    state.ScenePauseDetail(true).Contains("failed"), "a retry preserves the known failure and its reason");
                finishRead();
                Check(reads == unknown + 1, "one low-frequency retry examines an unconfirmed transition");
                clock.Now += 30001; state.CheckSettlingScene(); finishRead();
                unknown = reads;
                clock.Now += 30000; state.CheckSettlingScene();
                Check(reads == unknown && !state.IsReady && evidence.Writes == 0, "an unresolved transition stops retrying and keeps stored proof");
                state.DisableSceneNotifications();
                Check(state.ScenePauseDetail(true).Contains("notifications are unavailable") && !state.CanPrepareDisplay &&
                    !state.TryCommitOff(uncommitted.Commit), "unavailable scaling notifications have an explicit fail-closed state");
            }
            Check(DisplaySetupProbe.IsHardwareDisplayAdapter(@"\\?\PCI#VEN_1234") &&
                  !DisplaySetupProbe.IsHardwareDisplayAdapter(@"\\?\ROOT#DISPLAY") &&
                  !DisplaySetupProbe.IsHardwareDisplayAdapter(@"\\?\SWD#DISPLAY") &&
                  !DisplaySetupProbe.IsHardwareDisplayAdapter(null), "display identity rejects non-hardware and unknown adapter paths without process detection");
        }

        private static void UntrustedPhysicalHandbackRequiresStableRead()
        {
            TaskCompletionSource<OffOutputSample> current = null;
            int reads = 0;
            var changed = new OffOutputSample(OffOutputReading.PhysicalActiveUntrusted, "alternate");
            var check = new OffOutputCheck(query => { reads++; current = new TaskCompletionSource<OffOutputSample>(); return current.Task; });
            check.Arm(0, () => OffOutputReading.External);
            check.Poll(0, 7);
            current.SetResult(OffOutputReading.External);
            Check(check.Poll(1, 7) == OffOutputReading.External && check.WasExternal,
                "external output is remembered before an untrusted physical handback");

            check.Poll(2001, 7);
            current.SetResult(changed);
            Check(check.Poll(2002, 7) == null && check.WasExternal && !check.CanWake(7) && !check.VerifiedReturn.HasValue,
                "first different-layout physical read is external and cannot authorize wake");
            Check(check.Poll(4001, 7) == null && reads == 2 && !check.VerifiedReturn.HasValue,
                "untrusted handback cannot finish before two seconds in the same topology epoch");
            check.Poll(4002, 7);
            current.SetResult(changed);
            Check(check.Poll(4003, 7) == null,
                "settled physical output schedules a fresh ownership read before handback");
            check.Poll(4003, 7);
            current.SetResult(changed);
            Check(check.Poll(4004, 7) == OffOutputReading.PhysicalActiveUntrusted && check.WasExternal &&
                  !check.CanWake(7) && !check.VerifiedReturn.HasValue,
                "fresh matching native read hands back only as untrusted read-only state");
        }

        private static void PhysicalHandbackChecksForLateDisplayChanges()
        {
            foreach (var last in new[] { OffOutputReading.ManagedOff, OffOutputReading.External, OffOutputReading.Unknown }) {
                OffOutputSample current = new OffOutputSample(OffOutputReading.PhysicalActiveUntrusted, "alternate");
                var check = new OffOutputCheck(query => Task.FromResult(query()));
                check.Arm(0, () => current);
                check.Poll(0, 5);
                check.Poll(1, 5);
                check.Poll(2001, 5);
                Check(check.Poll(2002, 5) == null, "settled physical read is not a final handoff proof");
                if (last != OffOutputReading.Unknown) current = last;
                check.Poll(2002, 5);
                long now = last == OffOutputReading.Unknown ? 4002 : 2003;
                Check(check.Poll(now, 5) == last && !check.VerifiedReturn.HasValue,
                    "a late layout change or an expired final reading keeps recovery protection: " + last);
            }

            var changed = new OffOutputCheck(query => Task.FromResult(query()));
            changed.Arm(0, () => new OffOutputSample(OffOutputReading.PhysicalActiveUntrusted, "alternate"));
            changed.Poll(0, 5);
            changed.Poll(1, 5);
            changed.Poll(2001, 5);
            changed.Poll(2002, 5);
            changed.Poll(2002, 5);
            Check(changed.Poll(2003, 6) == null && changed.Poll(2004, 6) == null,
                "a topology notification invalidates the final read and restarts stability in the new scene");

            var first = new OffOutputSample(OffOutputReading.PhysicalActiveUntrusted, "first layout");
            OffOutputSample latest = first;
            changed.Arm(0, () => latest);
            changed.Poll(0, 6);
            changed.Poll(1, 6);
            changed.Poll(2001, 6);
            changed.Poll(2002, 6);
            latest = new OffOutputSample(OffOutputReading.PhysicalActiveUntrusted, "second layout");
            changed.Poll(2002, 6);
            Check(changed.Poll(2003, 6) == null,
                "an unannounced layout change during confirmation restarts stability");
            changed.Poll(4003, 6);
            Check(changed.Poll(4004, 6) == null,
                "the new stable layout needs its own fresh confirmation");
            changed.Poll(4004, 6);
            Check(changed.Poll(4005, 6) == OffOutputReading.PhysicalActiveUntrusted,
                "only the new layout's independent confirmation allows handback");
        }

        private static void PhysicalHandbackPreservesTheLocalWakeWindow()
        {
            var original = new DisplaySetupResult { Profile = "local-layout" };
            const long localWakeUntil = 8000;
            foreach (var partial in new[] { OffOutputReading.PhysicalActiveUntrusted, OffOutputReading.PhysicalFallback }) {
                OffOutputSample current = new OffOutputSample(partial, "alternate");
                var check = new OffOutputCheck(query => Task.FromResult(query()));
                check.Arm(0, () => current);
                check.Poll(0, 1, localWakeUntil);
                check.Poll(1, 1, localWakeUntil);
                check.Poll(2001, 1, localWakeUntil);
                Check(check.Poll(2002, 1, localWakeUntil) == null,
                    "an unsubmitted local wake defers " + partial + " while the original layout settles");
                current = new OffOutputSample(original);
                check.Poll(4002, 1, localWakeUntil);
                check.Poll(4003, 1, localWakeUntil);
                check.Poll(6003, 1, localWakeUntil);
                Check(check.Poll(6004, 1, localWakeUntil) == OffOutputReading.PhysicalActive &&
                    check.VerifiedReturn.HasValue && check.VerifiedReturn.Value.Result == original,
                    "an exact local wake return can supersede " + partial + " before the deadline");
            }

            var fallback = new OffOutputCheck(query => Task.FromResult(query()));
            fallback.Arm(0, () => new OffOutputSample(OffOutputReading.PhysicalFallback, "one original monitor"));
            fallback.Poll(0, 1, localWakeUntil);
            fallback.Poll(1, 1, localWakeUntil);
            fallback.Poll(2001, 1, localWakeUntil);
            fallback.Poll(2002, 1, localWakeUntil);
            fallback.Poll(7999, 1, localWakeUntil);
            Check(fallback.Poll(8000, 1, localWakeUntil) == OffOutputReading.PhysicalFallback && !fallback.VerifiedReturn.HasValue,
                "a stable partial layout can still finish handback when the local wake window ends");
        }

        private static void ExternalOutputIsRecheckedReadOnly()
        {
            TaskCompletionSource<OffOutputSample> current = null;
            int reads = 0;
            var check = new OffOutputCheck(query => { reads++; current = new TaskCompletionSource<OffOutputSample>(); return current.Task; });
            check.Arm(0, () => OffOutputReading.ManagedOff);
            check.Poll(0, 4);
            current.SetResult(OffOutputReading.External);
            Check(check.Poll(1, 4) == OffOutputReading.External && check.WasExternal && check.ExternalOutputActive,
                "external scene is retained after leaving the managed off route");

            check.Poll(2000, 4);
            Check(reads == 1, "the close-observation window has not reached its next read yet");
            check.Poll(2001, 4);
            current.SetResult(OffOutputReading.External);
            Check(check.Poll(2002, 4) == OffOutputReading.External && reads == 2,
                "the original close-observation window keeps its two-second read cadence");

            // Move the fake clock beyond the original 30-second close-observation window.
            check.Poll(30000, 4);
            current.SetResult(OffOutputReading.External);
            Check(check.Poll(30001, 4) == OffOutputReading.External && reads == 3 && check.WasExternal && check.ExternalOutputActive,
                "a stable external scene remains marked after the close-observation window");
            check.Poll(30001 + OffOutputCheck.ExternalRecheckInterval - 1, 4);
            Check(reads == 3, "stable external output waits the full 15-second read-only interval");
            check.Poll(30001 + OffOutputCheck.ExternalRecheckInterval, 4);
            Check(reads == 4, "stable external output starts a read-only probe at 15 seconds");
            current.SetResult(OffOutputReading.Unknown);
            Check(check.Poll(30002 + OffOutputCheck.ExternalRecheckInterval, 4) == OffOutputReading.Unknown && check.WasExternal && check.ExternalOutputActive,
                "an unknown probe preserves the external-output session marker");

            long physicalAt = 30002 + 2 * OffOutputCheck.ExternalRecheckInterval;
            check.Poll(physicalAt, 4);
            current.SetResult(new OffOutputSample(new DisplaySetupResult { Profile = "returning desktop" }));
            Check(check.Poll(physicalAt + 1, 4) == null && check.ExternalOutputActive,
                "a tentative physical sample keeps external ownership until handback");
            check.Poll(physicalAt + 2001, 4);
            current.SetResult(OffOutputReading.Unknown);
            Check(check.Poll(physicalAt + 2002, 4) == OffOutputReading.Unknown && check.ExternalOutputActive,
                "a query gap during physical return does not abandon external observation");

            long nextExternalRead = physicalAt + 2002 + OffOutputCheck.ExternalRecheckInterval;
            int beforeRetry = reads;
            check.Poll(nextExternalRead - 1, 4);
            check.Poll(nextExternalRead, 4);
            Check(reads == beforeRetry + 1, "an unverified return retains the bounded read-only interval");
            current.SetResult(OffOutputReading.ManagedOffUnsealed);
            Check(check.Poll(nextExternalRead + 1, 4) == OffOutputReading.ManagedOffUnsealed && check.ExternalOutputActive,
                "a managed output without sealed proof keeps the observer active");
            nextExternalRead += 1 + OffOutputCheck.ExternalRecheckInterval;
            check.Poll(nextExternalRead, 4);
            current.SetResult(OffOutputReading.ManagedOff);
            Check(check.Poll(nextExternalRead + 1, 4) == OffOutputReading.ManagedOff && !check.ExternalOutputActive,
                "verified managed output ends the external observation interval");
        }
        private static void UnexpectedOutput()
        {
            TaskCompletionSource<OffOutputSample> current = null;
            int reads = 0;
            var check = new OffOutputCheck(query => { reads++; current = new TaskCompletionSource<OffOutputSample>(); return current.Task; });
            check.Arm(0, () => OffOutputReading.ManagedOff);
            Check(!check.CanWake(0) && check.Poll(0) == null && reads == 1, "off session queries before arming input wake");
            current.SetResult(OffOutputReading.ManagedOff);
            Check(check.Poll(1) == OffOutputReading.ManagedOff && check.CanWake(0), "owned output enables physical wake");
            Check(check.Poll(OffOutputCheck.Interval - 1) == null && reads == 1, "stable off retains the 30-minute health check");
            long now = OffOutputCheck.Interval;
            check.Poll(now);
            Check(!check.CanWake(1), "new scene version fences input immediately");
            current.SetResult(OffOutputReading.ManagedOff);
            Check(check.Poll(++now, 1) == null && reads == 3 && !check.CanWake(1), "late owned result cannot authorize wake after notification");
            current.SetResult(OffOutputReading.PhysicalActive);
            Check(check.Poll(++now, 1) == null, "first original snapshot cannot release guard");
            check.Poll(now + 1500, 2);
            current.SetResult(OffOutputReading.External);
            now += 1501;
            Check(check.Poll(now, 2) == OffOutputReading.External && check.WasExternal && !check.CanWake(2),
                "foreign output after a transient physical flash retains guard and disables wake");
            check.Poll(++now, 3);
            current.SetResult(OffOutputReading.PhysicalActive);
            Check(check.Poll(++now, 3) == null && check.Poll(now + 1999, 3) == null && reads == 5,
                "return requires a second query after the stability interval");
            check.Poll(now + 2000, 3);
            current.SetResult(OffOutputReading.PhysicalActive);
            Check(check.Poll(now + 2001, 3) == OffOutputReading.PhysicalActive && check.WasExternal,
                "confirmed handback retains external-scene history, disabling incident reoff");
            now += 2002;
            check.Poll(now, 4);
            long deadline = now + OffOutputCheck.QueryLimit;
            Check(check.Poll(deadline, 4) == OffOutputReading.Unknown && !check.CanWake(4), "stalled query never enables wake");
            check.Poll(deadline + 5000, 4);
            Check(reads == 7, "retry never replaces a still occupied reader");
            current.SetResult(OffOutputReading.ManagedOff);
            Check(check.Poll(deadline + 5001, 4) == null && reads == 8, "expired proof is discarded before a fresh read starts");

            var explicitCheck = new OffOutputCheck(query => { current = new TaskCompletionSource<OffOutputSample>(); return current.Task; });
            explicitCheck.Arm(0, () => OffOutputReading.ManagedOff);
            explicitCheck.Poll(0);
            var originalRead = current;
            explicitCheck.Poll(1000, 1);
            Check(explicitCheck.Poll(OffOutputCheck.QueryLimit, 1) == OffOutputReading.Unknown,
                "an invalidated native read still reaches the deadline");
            explicitCheck.RetryUnconfirmedReadOnInput(31000);
            explicitCheck.Poll(31000, 1);
            Check(current != originalRead, "a fresh press can recheck ownership even while an overdue task has not returned");
            current.SetResult(OffOutputReading.ManagedOff);
            Check(explicitCheck.Poll(31001, 1) == OffOutputReading.ManagedOff && explicitCheck.CanWake(1),
                "independent proof re-enables consumed local wake");
            originalRead.SetResult(OffOutputReading.External);
            Check(explicitCheck.Poll(31002, 1) == null && explicitCheck.CanWake(1),
                "the timed-out read cannot replace the independent proof");

            var timedOutBeforeChange=new OffOutputCheck(query=>{current=new TaskCompletionSource<OffOutputSample>();return current.Task;});
            timedOutBeforeChange.Arm(0,()=>OffOutputReading.ManagedOff);
            timedOutBeforeChange.Poll(0,1);
            var staleTask=current;
            long timeout=OffOutputCheck.QueryLimit;
            Check(timedOutBeforeChange.Poll(timeout,1)==OffOutputReading.Unknown,
                "a native read can time out before the topology changes");
            timedOutBeforeChange.Poll(timeout+1,2);
            timedOutBeforeChange.RetryUnconfirmedReadOnInput(timeout+2);
            timedOutBeforeChange.Poll(timeout+2,2);
            Check(current!=staleTask,"fresh physical input can retry a read that timed out before a topology change");
            current.SetResult(OffOutputReading.ManagedOff);
            Check(timedOutBeforeChange.Poll(timeout+3,2)==OffOutputReading.ManagedOff && timedOutBeforeChange.CanWake(2),
                "the independent read restores wake for the new scene without accepting the stalled result");
            staleTask.SetResult(OffOutputReading.External);

            int routineReads=0;
            var routine=new OffOutputCheck(query=>{routineReads++;current=new TaskCompletionSource<OffOutputSample>();return current.Task;});
            routine.Arm(0,()=>OffOutputReading.ManagedOff);
            routine.Poll(0,1);
            current.SetResult(OffOutputReading.ManagedOff);
            routine.Poll(1,1);
            long health=OffOutputCheck.Interval;
            routine.Poll(health,1);
            current.SetException(new InvalidOperationException("temporary display read failure"));
            Check(routine.Poll(health+1,1)==OffOutputReading.Unknown && !routine.CanWake(1),
                "routine failure still revokes stale wake proof");
            routine.Poll(health+5000,1);
            Check(routineReads==2,"routine retry waits five seconds");
            routine.Poll(health+5001,1);
            Check(routineReads==3,"a failed routine poll retries without another topology event or a thirty-minute wait");
            current.SetResult(OffOutputReading.ManagedOff);
            routine.Poll(health+5002,1);
            var wakeGate=new InputGate();
            wakeGate.StartOff(0,null);
            var firstPress=wakeGate.Handle(InputKind.KeyDown,16,false,health+5002,routine.CanWake(1));
            var firstRelease=wakeGate.Handle(InputKind.KeyUp,16,false,health+5003,routine.CanWake(1));
            Check(firstPress.Block && firstPress.RequestWake && firstRelease.Block,
                "restored proof consumes and pairs the first physical wake key");
            long later=health+5001+OffOutputCheck.Interval;
            routine.Poll(later,1);
            current.SetException(new InvalidOperationException("persistent display read failure"));
            routine.Poll(later+1,1);
            routine.Poll(later+5001,1);
            current.SetException(new InvalidOperationException("persistent display read failure"));
            routine.Poll(later+5002,1);
            routine.Poll(later+10003,1);
            Check(routineReads==5,"persistent routine failure does not start continuous polling");
            routine.RetryUnconfirmedReadOnInput(later+10004);
            routine.Poll(later+10004,1);
            Check(routineReads==6 && !routine.CanWake(1),"fresh input requests one read without granting wake on an unknown layout");

            int lateReads = 0;
            var justLate = new OffOutputCheck(query => {
                lateReads++;
                current = new TaskCompletionSource<OffOutputSample>();
                return current.Task;
            });
            justLate.Arm(0, () => OffOutputReading.ManagedOff);
            justLate.Poll(0);
            current.SetResult(OffOutputReading.ManagedOff);
            long late = OffOutputCheck.QueryLimit + 1;
            Check(justLate.Poll(late) == OffOutputReading.Unknown && !justLate.CanWake(0),
                "completion just after the deadline cannot certify ownership");
            Check(justLate.Poll(late + 5000) == null && lateReads == 2,
                "a read that completes just after the deadline permits a fresh bounded check");
            var unsealedProof=new OffOutputCheck(query=>{current=new TaskCompletionSource<OffOutputSample>();return current.Task;});
            unsealedProof.Arm(0,()=>OffOutputReading.ManagedOffUnsealed);
            unsealedProof.Poll(0);current.SetResult(OffOutputReading.ManagedOffUnsealed);
            Check(unsealedProof.Poll(1)==OffOutputReading.ManagedOffUnsealed && !unsealedProof.CanWake(0),
                "a same-route off scene awaiting verified proof cannot authorize wake");

            var settling = new OffOutputCheck(query => { current = new TaskCompletionSource<OffOutputSample>(); return current.Task; });
            settling.Arm(0, () => OffOutputReading.External);
            settling.Poll(0);
            current.SetResult(OffOutputReading.External);
            settling.Poll(1);
            settling.Poll(2001);
            current.SetResult(new OffOutputSample(OffOutputReading.PhysicalActiveUntrusted, "alternate"));
            settling.Poll(2002);
            settling.Poll(4002);
            current.SetResult(OffOutputReading.PhysicalActive);
            Check(settling.Poll(4003) == null, "a late physical and DPI handback still needs stability without a second event");
            settling.Poll(6003);
            current.SetResult(OffOutputReading.PhysicalActive);
            Check(settling.Poll(6004) == OffOutputReading.PhysicalActive, "the bounded fallback detects a settled handback");
            var wakeState=(OledSession)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(OledSession));
            var fields=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
            typeof(OledSession).GetField("flow",fields).SetValue(wakeState,new SessionFlow());
            typeof(OledSession).GetField("offOutput",fields).SetValue(wakeState,new OffOutputCheck());
            typeof(OledSession).GetField("restoreSubmitted",fields).SetValue(wakeState,false);
            typeof(OledSession).GetField("normalWakeProofUntil",fields).SetValue(wakeState,8000L);
            typeof(OledSession).GetField("pendingFaultRecovery",fields).SetValue(wakeState,false);
            Check(!wakeState.ShouldRetryUnexpectedOff,"a normal wake remains classified as wake after restore submission times out");
            GC.SuppressFinalize(wakeState);
            long incidentVersion=-1;int endAttempts=0;
            OledSession.RecordScheduledEndApply(ref incidentVersion,ref endAttempts,1);
            OledSession.RecordScheduledEndApply(ref incidentVersion,ref endAttempts,2);
            Check(!OledSession.CanAttemptScheduledEnd(endAttempts) && endAttempts==2,
                "only actual APPLY submissions consume the two-attempt pending-exit budget");
            Check(OledSession.ShouldCountRestoreApply(false,true) && !OledSession.ShouldCountRestoreApply(false,false),
                "an exit requested while an ordinary wake restore is queued counts the submitted APPLY");

            var gate = new InputGate();
            gate.StartOff(0, null);
            Check(gate.Handle(InputKind.KeyDown, 65, false, 3100).RequestWake, "local wake is normally consumed");
            gate.DeferWake();
            Check(gate.Handle(InputKind.KeyUp, 65, false, 3200, false).Block, "passing foreign input keeps the swallowed release paired");
            var externalInput = gate.Handle(InputKind.KeyDown, 66, false, 3201, false);
            Check(!externalInput.Block && !externalInput.RequestWake && !gate.Handle(InputKind.KeyUp, 66, false, 3202, false).Block,
                "unmarked key events pass through outside the owned scene");
            Check(gate.Handle(InputKind.KeyDown, 65, false, 3300, true).RequestWake, "fresh local press wakes after ownership returns");
            gate.Cancel();
            gate.ResumeOffProtection(3400);
            Check(gate.Handle(InputKind.KeyDown, 67, false, 3401).RequestWake &&
                    gate.Handle(InputKind.KeyUp, 65, false, 3402).Block,
                "a verified off scene can re-arm after guard failure without dropping existing release debt");

            var keyboardWakeGate = new InputGate();
            keyboardWakeGate.StartOff(0, null);
            var keyboardWake = keyboardWakeGate.Handle(InputKind.KeyDown, 65, false, 3100);
            Check(keyboardWake.Block && keyboardWake.RequestWake,
                "an ordinary Windows keyboard press, built-in or external, uses the common guarded wake path");

            var mouseWakeGate = new InputGate();
            mouseWakeGate.StartOff(0, null);
            var mouseWake = mouseWakeGate.Handle(InputKind.ButtonDown, 257, false, 3100);
            Check(mouseWake.Block && mouseWake.RequestWake,
                "a physical mouse button press uses the common guarded wake path");

            var injectedWakeGate = new InputGate();
            injectedWakeGate.StartOff(0, null);
            var injectedKeyboard = injectedWakeGate.Handle(InputKind.KeyDown, 65, true, 3100);
            var injectedMouse = injectedWakeGate.Handle(InputKind.ButtonDown, 257, true, 3101);
            Check(!injectedKeyboard.Block && !injectedKeyboard.RequestWake &&
                    !injectedMouse.Block && !injectedMouse.RequestWake,
                "injected Windows keyboard and mouse input cannot wake or be swallowed");

            Check(OledSession.WakeInputSource(InputKind.KeyDown) == "keyboard" &&
                    OledSession.WakeInputSource(InputKind.ButtonDown) == "mouse",
                "brand-independent wake diagnostics distinguish physical keyboard and mouse without an input id");
            Check(OledSession.FormatWakeRequest("input", "keyboard", 42) ==
                    "display_restore_requested; reason=input; input_source=keyboard; scene_version=42" &&
                    OledSession.FormatWakeRequest("input", "mouse", 42) ==
                    "display_restore_requested; reason=input; input_source=mouse; scene_version=42",
                "the existing wake request log identifies its physical input source only");

            var flow = new SessionFlow();
            flow.TryBegin(true, false); flow.BeginSwitch(); flow.MarkOff();
            flow.RequestEnd(true); flow.BeginRestore(); flow.DeferRestore();
            Check(flow.Phase == SessionPhase.Off && flow.ExitRequested && !flow.ReadyToExit,
                "deferred restore retains both guard responsibility and explicit exit intent");

            var wakeClickGate = new InputGate();
            var wakeDrain = new SessionFlow();
            wakeClickGate.StartOff(0, null);
            var wakeClick = wakeClickGate.Handle(InputKind.ButtonDown, 257, false, 3100);
            Check(wakeClick.Block && wakeClick.RequestWake, "the original click is consumed to wake");
            wakeClickGate.MarkDisplayOn(4000);
            wakeDrain.Complete(4000, true, displayRestored: true);
            Check(!wakeDrain.Drain(4100, true, true) && !wakeDrain.Drain(5200, true, false),
                "a still-down sample interrupts release confirmation");
            Check(!wakeDrain.Drain(5300, true, true), "one up sample cannot clear the wait");
            wakeDrain.ObserveBlockedRepeat();
            Check(!wakeDrain.Drain(6400, true, true) && wakeDrain.Drain(7400, true, true) &&
                wakeDrain.TryBegin(true, false),
                "after stable up samples the restored session no longer blocks a new request");
            Check(wakeClickGate.Handle(InputKind.ButtonDown, 257, false, 7410).Block &&
                !wakeClickGate.Handle(InputKind.ButtonUp, 257, true, 7420).Block &&
                wakeClickGate.Handle(InputKind.ButtonUp, 257, false, 7430).Block &&
                !wakeClickGate.Handle(InputKind.ButtonDown, 257, false, 7440).Block,
                "leaving the wait never leaks the wake click, its repeats, or the paired release");
            var guardedExit = new SessionFlow();
            guardedExit.Complete(4000, true, displayRestored: true);
            guardedExit.Drain(4100, true, true);
            guardedExit.RequestEnd(true);
            Check(!guardedExit.Drain(6100, true, true) && !guardedExit.ReadyToExit &&
                guardedExit.Drain(6200, false) && guardedExit.ReadyToExit,
                "an explicit exit still waits for the physical pairing to finish");
            var cancelledOff = new SessionFlow();
            cancelledOff.Complete(4000, true);
            Check(!cancelledOff.CanRecheckWakeRelease && !cancelledOff.Drain(6000, true, true),
                "the release fallback does not run for a cancelled switch");

            var retry = new UnexpectedDisplayRetry();
            Check(retry.Poll(90000, 1, true, true, false) == DisplayRetryAction.None, "ordinary wake never arms automatic retry");
            retry.Arm(0, 7);
            Check(retry.Poll(4000, 7, false, false, false) == DisplayRetryAction.None, "countdown waits for restoration and guard release");
            Check(retry.Poll(6000, 7, true, false, true) == DisplayRetryAction.CountingDown, "countdown starts after recovery");
            Check(retry.Poll(35999, 7, true, true, false) == DisplayRetryAction.None, "quiet period is at least 30 seconds from recovery");
            Check(retry.Poll(36000, 7, true, false, true) == DisplayRetryAction.None, "pending readiness check receives a bounded wait");
            Check(retry.Poll(36100, 7, true, true, false) == DisplayRetryAction.Retry && !retry.Pending, "safe retry is requested once");
            Check(retry.Poll(36200, 7, true, true, false) == DisplayRetryAction.None, "finished retry does not repeat");
            retry.Arm(0, 7); retry.Poll(0, 7, true, true, false);
            Check(retry.Poll(30000, 8, true, true, false) == DisplayRetryAction.Cancelled && !retry.Pending, "new physical input wins even at the retry boundary");
            retry.Arm(0, 7); retry.Poll(0, 7, true, true, false);
            Check(retry.Poll(33000, 7, true, true, false) == DisplayRetryAction.Unavailable, "late verified readiness cannot trigger retry");
            retry.Arm(0, 7); retry.Cancel();
            Check(retry.Poll(30000, 7, true, true, false) == DisplayRetryAction.None, "manual dismissal or opening Settings cancels the pending retry");
        }

#endif

        private static void Requests()
        {
            var classified=new ManualOffRequest(()=>0);
            classified.Observe(InputKind.KeyDown,70,true);Check(classified.HeldGesture().Length==0,"injected hold cannot become the initiating physical gesture");
            classified.Begin(false,true,()=>true,classified.HeldGesture());Check(classified.Observe(InputKind.KeyDown,70,false),"a new physical press cancels despite an earlier virtual hold");
            long now=0; int starts=0; Func<bool> start=()=>{starts++;return true;}; var request=new ManualOffRequest(()=>now);
            Check(request.Begin(false,true,start,new[]{65})==OffRequestResult.Waiting,"manual query wait accepted");
            Check(request.Begin(false,true,start,null)==OffRequestResult.Waiting && starts==0,"duplicate request coalesces");
            Check(!request.Observe(InputKind.KeyDown,65,false),"gesture repeat ignored");
            Check(!request.Observe(InputKind.KeyUp,65,false),"gesture release ignored");
            Check(!request.Observe(InputKind.Move,0,true),"injected movement cannot cancel");
            now=2999;Check(request.Poll(true,false,start)==OffRequestResult.Accepted && starts==1,"ready result starts exactly once before deadline");
            Check(request.Poll(true,false,start)==null && starts==1,"completion cannot run twice");
            request.Begin(false,true,start,null);now+=3000;Check(request.Poll(true,false,start)==OffRequestResult.TimedOut && starts==1,"deadline wins even over late ready result");
            foreach(InputKind kind in new[]{InputKind.KeyDown,InputKind.ButtonDown,InputKind.Move,InputKind.Wheel}) {
                request.Begin(false,true,start,null);Check(request.Observe(kind,kind==InputKind.ButtonDown?257:66,false),"fresh physical intent cancels: "+kind);
                Check(request.Poll(true,false,start)==null,"cancelled intent cannot later start");
            }
        }

#if !BASELINE
        private static void ExitBarrier()
        {
            var flow=new SessionFlow();var barrier=new RecoveryStopBarrier();
            var session=(OledSession)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(OledSession));
            GC.SuppressFinalize(session); // Unconstructed form has never owned an HWND or hook.
            var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
            typeof(OledSession).GetField("flow",flags).SetValue(session,flow);typeof(OledSession).GetField("stopBarrier",flags).SetValue(session,barrier);
            var paired=new HashSet<int>{257};
            var gate=new InputGate();
            gate.StartOff(0,null);
            var wake=gate.Handle(InputKind.ButtonDown,257,false,3100);
            Check(wake.Block && wake.RequestWake,"the first click only wakes the display");
            gate.MarkDisplayOn(4000);
            var shortcut=new HotkeyInputState();
            typeof(OledSession).GetField("gate",flags).SetValue(session,gate);
            typeof(OledSession).GetField("swallowed",flags).SetValue(session,paired);
            typeof(OledSession).GetField("wakePairsObservedUp",flags).SetValue(session,new HashSet<int>());
            typeof(OledSession).GetField("hotkeyInput",flags).SetValue(session,shortcut);
            typeof(OledSession).GetField("sceneVersion",flags).SetValue(session,(Func<long>)(()=>0));
            typeof(OledSession).GetField("clock",flags).SetValue(session,System.Diagnostics.Stopwatch.StartNew());
            typeof(OledSession).GetField("exitNotifications",flags).SetValue(session,new ExitNotifications());
            typeof(OledSession).GetField("windowRestore",flags).SetValue(session,new WindowRestoreQueue());
            var preparation=typeof(OledSession).GetField("preparation",flags);
            var drain=typeof(OledSession).GetMethod("DrainHeldInput",flags);
            Func<long,bool,bool> drainInput=(now,up)=>(bool)drain.Invoke(session,new object[]{now,up});
            flow.Complete(4000,true,displayRestored:true);
            Check(!drainInput(4100,true) && drainInput(5100,true) && session.CanStartSession,
                "the release fallback can clear the wait before the next off request");
            Check(flow.TryBegin(true,false),"a later off request can begin with an old wake pair");
            var attempt=new PreparationAttempt(1,5100,false);
            preparation.SetValue(session,attempt);
            Check(session.CancelUncommittedOff() && attempt.Cancelled && session.CanStartSession,
                "cancelling before display commit returns to ready with only the old wake pair");
            Check(paired.Contains(257),"cancellation leaves the old wake pair owned by the hooks");

            shortcut.HoldShortcut('N');
            Check(flow.TryBegin(true,false),"a fresh shortcut can start another request");
            preparation.SetValue(session,new PreparationAttempt(2,5200,false));
            Check(session.CancelUncommittedOff() && flow.Phase==SessionPhase.Draining && !drainInput(6400,true),
                "a new shortcut remains protected after cancellation without a physical release");
            Check(shortcut.ConsumePairedShortcut('N',true,false) && drainInput(6401,false) &&
                session.CanStartSession && paired.Contains(257),
                "the real shortcut release clears the new wait without retiring the old click pair");

            var decide=typeof(OledSession).GetMethod("Decide",flags);
            flow.RequestEnd(true);
            Check(!session.IsSafeToExit,"a later exit still requires the wake input pair");
            Check((IntPtr)decide.Invoke(session,new object[]{InputKind.ButtonUp,257,false,IntPtr.Zero,0,IntPtr.Zero,IntPtr.Zero})==new IntPtr(1) &&
                session.IsSafeToExit,"the hook consumes the old physical release and permits exit");
            var pending=new TaskCompletionSource<bool>();var confirmation=barrier.Observe(()=>pending.Task,null,delegate{});
            Check(!session.IsSafeToExit,"late setup guardian invalidates a previously ready exit");
            pending.SetResult(true);confirmation.GetAwaiter().GetResult();
            Check(session.IsSafeToExit,"confirmed late guardian permits final exit");
        }
        private static void MediaRetry()
        {
            long now=0;int requests=0;
            using(var media=new WinRtMediaStateReader(()=> {requests++; var t=new TaskCompletionSource<object>();t.SetException(new Exception("fake transient"));return t.Task;},o=>new MediaSessionStatus[0],()=>{},()=>now)) {
                media.Read();Check(requests==1,"one initial WinRT request");
                media.Read();Check(requests==1,"failure cannot immediately spin");
                now=5000;media.Read();Check(requests==2,"first retry at five seconds");
                now=35000;media.Read();Check(requests==3,"second retry after thirty seconds");
                now=155000;media.Read();Check(requests==4,"third retry after one hundred twenty seconds");
                now=1000000;media.Read();Check(requests==4,"automatic retry budget exhausted");
                media.RequestRetry();media.Read();Check(requests==5,"manual refresh permits one explicit attempt");
            }
            requests=0;now=0;
            using(var media=new WinRtMediaStateReader(()=>{requests++;var t=new TaskCompletionSource<object>();t.SetException(new Exception("fake"));return t.Task;},o=>new MediaSessionStatus[0],()=>{},()=>now)) {
                media.Read();now=1;media.RequestRetry();media.Read();Check(requests==2,"manual refresh starts immediately inside automatic backoff");
            }
            var never=new TaskCompletionSource<object>();requests=0;
            using(var media=new WinRtMediaStateReader(()=>{requests++;return never.Task;},o=>new MediaSessionStatus[0],()=>{},()=>now)) {
                media.Read();media.RequestRetry();now+=1000000;media.Read();Check(requests==1,"unreturned native request is never replaced");
            }
        }

#endif

#if !BASELINE
        private sealed class Registrar : IHotkeyRegistrar
        {
            internal bool Reject;internal readonly System.Collections.Generic.Dictionary<int,HotkeyBinding> Live=new System.Collections.Generic.Dictionary<int,HotkeyBinding>();
            public bool TryRegister(int id,HotkeyBinding binding,out string error){error=Reject?"Win32=1409":null;if(Reject)return false;Live.Add(id,binding);return true;}
            public bool Unregister(int id){return Live.Remove(id);}
        }
        private static void Hotkeys()
        {
            var native=new Registrar{Reject=true};string error;
            var input = new HotkeyInputState();
            HotkeyBinding ctrl;
            HotkeyBinding.TryParse("Ctrl+N", out ctrl, out error);
            input.Observe(0xA2, false, false);
            input.Observe(0xA4, false, false);
            Check(input.Matches(ctrl, 'N', false, false, 2), "a stale observed Alt hold no longer blocks the actual Ctrl shortcut");
            Check(!input.Matches(ctrl, 'N', false, false, 3), "real or injected extra modifier still blocks an exact match");
            Check(!input.Matches(ctrl, 'N', false, true, 2), "injected shortcut stays ineligible");
            input.HoldShortcut('N');
            Check(!input.ConsumePairedShortcut('N', true, true) && input.HeldShortcutKey == 'N', "injected up cannot release a held physical shortcut");
            Check(!input.ConsumePairedShortcut('M', false, false), "pairing remains bound to the key originally consumed");
            Check(input.ConsumePairedShortcut('N', true, false) && input.HeldShortcutKey == 0, "original release ends pairing even if shortcut settings have changed");
            Check(!new HotkeyInputState().Matches(ctrl, 'N', false, false, 2), "async modifier state alone cannot supply physical proof");
            using(var keys=new HotkeyRegistration(native,HotkeyBinding.Default)) {
                Check(!keys.Initialize(out error) && !keys.Registered,"initial occupied shortcut remains unregistered");native.Reject=false;
                HotkeyRegistration.Reservation ticket;
                Check(keys.TryReserve(HotkeyBinding.Default,false,false,out ticket,out error),"same shortcut can be reserved after conflict clears");
                using(ticket)ticket.Commit();Check(keys.Registered && native.Live.Count==1,"registration actually recovers");
                HotkeyBinding next;HotkeyBinding.TryParse("Ctrl+Alt+F9",out next,out error);
                Check(keys.TryReserve(next,false,false,out ticket,out error),"new shortcut reserved before persistence");
                Check(keys.Hotkey.SameAs(HotkeyBinding.Default) && native.Live.Count==2,"old shortcut remains authoritative during asynchronous save");
                ticket.Dispose();Check(keys.Hotkey.SameAs(HotkeyBinding.Default) && native.Live.Count==1,"failed save releases only candidate reservation");
                Check(!keys.TryReserve(next,false,true,out ticket,out error),"held physical pairing blocks a shortcut transaction");
                keys.TryReserve(next,false,false,out ticket,out error);using(ticket)ticket.Commit();
                Check(keys.Hotkey.SameAs(next) && native.Live.Count==1,"successful save retires old shortcut exactly once");
            }
            Check(native.Live.Count==0,"all owned shortcut reservations release on close");
        }
        private static void Writer()
        {
            var values=new System.Collections.Generic.Dictionary<string,object>{{"form",1},{"list","old"}};int saves=0;
            var writer=new SerializedSettingsWriter(()=>new System.Collections.Generic.Dictionary<string,object>(values),old=>{values.Clear();foreach(var pair in old)values.Add(pair.Key,pair.Value);},()=>{saves++;});
            writer.UpdateAsync(()=>{}).Wait();Check(saves==0,"unchanged settings do not write");
            using(var entered=new ManualResetEvent(false))using(var release=new ManualResetEvent(false)){
                var first=writer.UpdateAsync(()=>{entered.Set();release.WaitOne();values["form"]=2;});
                Check(entered.WaitOne(3000),"one settings transaction enters worker");
                var second=writer.UpdateAsync(()=>{values["list"]="new";});Check(!second.IsCompleted,"second transaction queues instead of executing concurrently");
                release.Set();Task.WaitAll(first,second);
                Check((int)values["form"]==2 && (string)values["list"]=="new" && saves==2,"field transactions merge without stale-copy overwrite");
                entered.Reset();release.Reset();var block=writer.Enqueue(()=>{entered.Set();release.WaitOne();});
                Check(entered.WaitOne(3000),"accepted settings work starts before shutdown");
                var drained=writer.SealAsync();Check(!drained.IsCompleted,"shutdown waits accepted writes");
                Check(writer.UpdateAsync(()=>values["form"]=99).IsFaulted,"closed writer rejects late changes");
                release.Set();Task.WaitAll(block,drained);Check((int)values["form"]==2,"late change never executes");
            }
            var failed=new SerializedSettingsWriter(()=>new System.Collections.Generic.Dictionary<string,object>(values),old=>{values.Clear();foreach(var pair in old)values.Add(pair.Key,pair.Value);},()=>{if((int)values["form"]==9)throw new Exception("fake write failure");});
            try{failed.UpdateAsync(()=>values["form"]=9).Wait();throw new Exception("failure not observed");}catch(AggregateException){Check((int)values["form"]==2,"failed write restores old settings");}
            var badRollback=new SerializedSettingsWriter(()=>new System.Collections.Generic.Dictionary<string,object>(values),old=>{values.Clear();foreach(var pair in old)values.Add(pair.Key,pair.Value);},()=>{throw new Exception("fake disk unavailable");});
            try{badRollback.UpdateAsync(()=>values["form"]=10).GetAwaiter().GetResult();throw new Exception("failure not observed");}catch(AggregateException){Check((int)values["form"]==2,"rollback failure is explicit and retains previous memory state");}
            var restoreFailure=new SerializedSettingsWriter(()=>new System.Collections.Generic.Dictionary<string,object>(values),old=>{throw new Exception("restore failed");},()=>{throw new Exception("save failed");});
            try{restoreFailure.UpdateAsync(()=>values["form"]=99).GetAwaiter().GetResult();throw new Exception("restore failure not observed");}catch(AggregateException error){Check(error.InnerExceptions.Count==2,"memory-restore failure remains an explicit unsafe rollback result");}
        }

        private static void WindowRestoreYieldsToDeliveredInput()
        {
            var queue = new WindowRestoreQueue();
            var gate = new InputGate();
            int snapshotVersion = queue.InteractionVersion;
            gate.StartOff(0, null);
            var wake = gate.Handle(InputKind.ButtonDown, 257, false, 4000);
            queue.ObserveInput(InputKind.ButtonDown, wake.Block);
            gate.MarkDisplayOn(4500);
            var release = gate.Handle(InputKind.ButtonUp, 257, false, 4600);
            queue.ObserveInput(InputKind.ButtonUp, release.Block);
            queue.ObserveInput(InputKind.Move, false);
            Check(wake.Block && wake.RequestWake && release.Block && queue.InteractionVersion == snapshotVersion,
                "a consumed wake pair and pointer movement keep the window snapshot eligible");
            var drag = gate.Handle(InputKind.ButtonDown, 257, false, 4700);
            queue.ObserveInput(InputKind.ButtonDown, drag.Block);
            Check(!drag.Block && queue.InteractionVersion != snapshotVersion,
                "the next delivered click invalidates queued or in-flight window restoration");
        }

        private static void LatestWindowRestoreIsKept()
        {
            var queue = new WindowRestoreQueue();
            var started = new TaskCompletionSource<bool>();
            var released = new TaskCompletionSource<bool>();
            var latest = new TaskCompletionSource<bool>();
            int stale = 0;
            queue.Enqueue(delegate { started.SetResult(true); released.Task.Wait(3000); });
            try {
                Check(started.Task.Wait(3000), "the first window restoration runs off the display coordinator");
                queue.Enqueue(delegate { Interlocked.Increment(ref stale); });
                queue.Enqueue(delegate { latest.SetResult(true); });
                Check(!latest.Task.IsCompleted, "a new window restoration waits without overtaking an active restore");
            } finally { released.TrySetResult(true); }
            Check(latest.Task.Wait(3000) && Volatile.Read(ref stale) == 0,
                "when two more wakes occur, the latest verified window layout is restored after the active worker");
        }

        private static void HookPayloadAndHeartbeat()
        {
            var payload = System.Runtime.InteropServices.Marshal.AllocHGlobal(32);
            try {
                System.Runtime.InteropServices.Marshal.WriteInt32(payload, 8, 0x10002);
                System.Runtime.InteropServices.Marshal.WriteInt32(payload, 12, 0);
                int id;
                bool injected;
                Check(OledSession.ReadMouseInput(0x20B, payload, out id, out injected) == InputKind.ButtonDown &&
                    id == 260 && !injected, "the mouse decoder reads XBUTTON1 from the native high word");
                System.Runtime.InteropServices.Marshal.WriteInt32(payload, 8, 0x20001);
                System.Runtime.InteropServices.Marshal.WriteInt32(payload, 12, 2);
                Check(OledSession.ReadMouseInput(0x20C, payload, out id, out injected) == InputKind.ButtonUp &&
                    id == 261 && injected &&
                    OledSession.ReadMouseInput(0x20E, payload, out id, out injected) == InputKind.Wheel && id == 0 && injected,
                    "the mouse decoder retains XBUTTON2 and horizontal-wheel injection flags");
                System.Runtime.InteropServices.Marshal.WriteInt32(payload, 12, 1);
                Check(OledSession.ReadMouseInput(0x200, payload, out id, out injected) == InputKind.Move &&
                    id == 0 && injected && typeof(InputDecision).IsValueType,
                    "injected movement and input decisions use the value path");
            } finally {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(payload);
            }

            var flow = new SessionFlow();
            var session = (OledSession)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(OledSession));
            GC.SuppressFinalize(session);
            const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            using (var timer = new System.Windows.Forms.Timer()) {
                typeof(OledSession).GetField("heartbeat", fields).SetValue(session, timer);
                typeof(OledSession).GetField("flow", fields).SetValue(session, flow);
                typeof(OledSession).GetField("stopBarrier", fields).SetValue(session, new RecoveryStopBarrier());
                typeof(OledSession).GetField("handoff", fields).SetValue(session, new RecoveryHandoff());
                bool externalPending = false;
                session.FastPulseRequired = () => externalPending;
                session.RefreshPulseInterval();
                Check(timer.Interval == 100, "startup scans for released input at the fast cadence");
                typeof(OledSession).GetField("inputReady", fields).SetValue(session, true);
                session.RefreshPulseInterval();
                Check(timer.Interval == 500, "stable awake with no work slows the heartbeat");
                externalPending = true;
                session.RefreshPulseInterval();
                Check(timer.Interval == 100, "tray work immediately restores the fast heartbeat");
                externalPending = false;
                session.RefreshPulseInterval();
                flow.TryBegin(true, false);
                session.RefreshPulseInterval();
                bool fast = timer.Interval == 100;
                flow.BeginSwitch();
                session.RefreshPulseInterval();
                fast &= timer.Interval == 100;
                flow.MarkOff();
                session.RefreshPulseInterval();
                fast &= timer.Interval == 100;
                flow.BeginRestore();
                session.RefreshPulseInterval();
                fast &= timer.Interval == 100;
                flow.Complete(0, true, displayRestored: true);
                session.RefreshPulseInterval();
                Check(fast && timer.Interval == 100, "preparation, switching, off, restore and input drain remain fast");
                flow.Complete(1, false);
                session.RefreshPulseInterval();
                Check(timer.Interval == 500, "completed wake allows a slow heartbeat again");
                flow.RequestEnd(true);
                session.RefreshPulseInterval();
                Check(timer.Interval == 100 && !timer.Enabled, "exit stays fast without starting a test timer or window");
            }
        }

#endif
        private static int Main()
        {
            try { Queries(); Requests();
#if !BASELINE
                MediaRetry();ExitBarrier(); Writer(); Hotkeys(); UnexpectedOutput();
                HookPayloadAndHeartbeat();
                UntrustedPhysicalHandbackRequiresStableRead(); PhysicalHandbackChecksForLateDisplayChanges();
                PhysicalHandbackPreservesTheLocalWakeWindow(); ExternalOutputIsRecheckedReadOnly(); TrustedDisplayScenes();
                LatestWindowRestoreIsKept(); WindowRestoreYieldsToDeliveredInput();
                ReuseVerifiedDisplayReturn(false); ReuseVerifiedDisplayReturn(true);
                var source=new AudioSnapshot{Known=true,Sources=new[]{new AudioSource{ExePath=@"C:\app.exe",DisplayName="App",ProcessIds=new[]{42}}}};
                var options=new PlaybackOptions{WhitelistPaths=new[]{@"C:\app.exe"}};
                var snapshot=new RuntimeSnapshot(7,"ready",true,false,false,source,options,new AutoOffTimingResult(0,AutoOffPauseReason.None),12,"");
                source.Sources[0].DisplayName="mutated";options.WhitelistPaths[0]=@"C:\other.exe";
                var view=snapshot.PlaybackView();view.Audio.Sources[0].ProcessIds[0]=99;view.AppliedOptions.WhitelistPaths[0]="changed";
                Check(snapshot.Version==7 && snapshot.PlaybackView().Audio.Sources[0].DisplayName=="App" && snapshot.PlaybackView().Audio.Sources[0].ProcessIds[0]==42,"published snapshot is detached from producer and view mutations");
                Check(snapshot.PlaybackView().AppliedOptions.WhitelistPaths[0]==@"C:\app.exe","view draft cannot mutate applied allowlist");
#endif
                Console.WriteLine("Checks="+checks+"; hooks=0; apply=0; settingsWrites=0");return 0;
            } catch(Exception ex) { Console.Error.WriteLine(ex);return 1; }
        }
    }
}
