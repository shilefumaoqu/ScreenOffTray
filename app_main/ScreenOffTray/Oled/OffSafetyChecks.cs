using System;
using System.Threading.Tasks;
using ScreenOffTray;

namespace OledPrototype
{
    internal enum OffOutputReading
    { ManagedOff, ManagedOffUnsealed, External, PhysicalActive, PhysicalActiveUntrusted, Unknown, PhysicalFallback }

    internal struct OffOutputSample
    {
        internal readonly OffOutputReading Reading;
        internal readonly string LayoutIdentity;
        internal readonly DisplaySetupResult Scene;

        internal OffOutputSample(DisplaySetupResult scene)
        {
            Reading = OffOutputReading.PhysicalActive;
            LayoutIdentity = null;
            Scene = scene;
        }

        internal OffOutputSample(OffOutputReading reading, string layoutIdentity)
        { Reading = reading; LayoutIdentity = layoutIdentity; Scene = null; }

        public static implicit operator OffOutputSample(OffOutputReading reading)
        { return new OffOutputSample(reading, null); }
    }

    internal struct VerifiedDisplayReturn
    {
        internal readonly DisplaySetupResult Result;
        internal readonly long TopologyVersion;

        internal VerifiedDisplayReturn(DisplaySetupResult result, long topologyVersion)
        { Result = result; TopologyVersion = topologyVersion; }
    }

    // Owned by the session's UI thread. Observation never shares the queue
    // used to restore the display.
    internal sealed class OffOutputCheck
    {
        internal const long Interval = 30 * 60 * 1000;
        internal const long QueryLimit = 30 * 1000;
        internal const long ExternalRecheckInterval = 15000;
        private const long ReturnStability = 2000;
        private readonly Func<Func<OffOutputSample>, Task<OffOutputSample>> start;
        private Func<OffOutputSample> read;
        private Task<OffOutputSample> pending, stalled;
        private long next, expires, settlingUntil;
        private long pendingTopology, observedVersion = -1, managedVersion = -1, managedSince = -1, originalSince = -1;
        private OffOutputReading returning;
        private string returningLayoutIdentity, returningProfile;
        internal VerifiedDisplayReturn? VerifiedReturn { get; private set; }
        private bool acceptsPending, timedOut, inputRetryUsed, unconfirmed, unknownRetryUsed, confirmingChangedPhysical;
        internal bool WasExternal { get; private set; }
        internal bool ExternalOutputActive { get; private set; }

        internal OffOutputCheck() : this(query => Task.Run(query)) { }
        internal OffOutputCheck(Func<Func<OffOutputSample>, Task<OffOutputSample>> start) { this.start = start; }
        internal bool Armed { get { return read != null; } }
        internal bool CanWake(long version) { return Armed && managedVersion == version; }
        internal bool StableManaged(long version, long now)
        { return CanWake(version) && managedSince >= 0 && now - managedSince >= ReturnStability; }
        internal void RecheckAt(long when) { next = Math.Min(next, when); }

        internal void Arm(long now, Func<OffOutputSample> query)
        {
            acceptsPending = false;
            VerifiedReturn = null;
            read = query;
            next = now;
            settlingUntil = now + QueryLimit;
            WasExternal = false;
            ExternalOutputActive = false;
            confirmingChangedPhysical = false;
            managedVersion = managedSince = originalSince = -1;
            timedOut = pending != null && expires == 0;
            inputRetryUsed = unconfirmed = unknownRetryUsed = false;
        }

        internal void Disarm()
        {
            read = null;
            VerifiedReturn = null;
            ExternalOutputActive = false;
            confirmingChangedPhysical = false;
            acceptsPending = false;
            managedVersion = managedSince = originalSince = -1;
            timedOut = false;
        }

        internal void CheckSoon(long now)
        {
            if (!Armed) return;
            // A display change supersedes any result that has not been consumed.
            VerifiedReturn = null;
            acceptsPending = false;
            confirmingChangedPhysical = false;
            managedVersion = managedSince = originalSince = -1;
            next = Math.Min(next, now);
            settlingUntil = now + QueryLimit;
        }

        internal void RetryUnconfirmedReadOnInput(long now)
        {
            if (!Armed || (!unconfirmed && !timedOut) || inputRetryUsed) return;
            if (pending == null) {
                inputRetryUsed = true;
                RecheckAt(now);
                return;
            }
            if (!timedOut || stalled != null) return;
            // An explicit fresh press can request one independent read. The
            // press still passes through while the scene is unknown. Ordinary
            // timer and display events never replace an outstanding read.
            stalled = pending;
            pending = null;
            expires = 0;
            timedOut = false;
            inputRetryUsed = true;
            next = now;
        }

        internal OffOutputReading? Poll(long now, long topologyVersion = 0, long physicalHandbackNotBefore = 0)
        {
            if (stalled != null && stalled.IsCompleted) {
                if (stalled.IsFaulted) { Exception observed = stalled.Exception; }
                stalled = null;
            }
            if (Armed && observedVersion != topologyVersion) {
                observedVersion = topologyVersion;
                inputRetryUsed = unconfirmed = unknownRetryUsed = false;
                CheckSoon(now);
            }
            if (pending != null && pending.IsCompleted) {
                Task<OffOutputSample> done = pending;
                pending = null;
                if (Armed && (timedOut || (expires != 0 && now >= expires))) RecheckAt(now + 5000);
                timedOut = false;
                if (done.IsFaulted) { Exception observed = done.Exception; }
                if (acceptsPending && expires != 0 && pendingTopology == topologyVersion) {
                    bool valid = now < expires && done.Status == TaskStatus.RanToCompletion;
                    expires = 0;
                    return Observe(valid ? done.Result : OffOutputReading.Unknown, now, topologyVersion, physicalHandbackNotBefore);
                }
                expires = 0;
            }
            if (expires != 0 && now >= expires) {
                expires = 0;
                acceptsPending = false;
                timedOut = true;
                return Observe(OffOutputReading.Unknown, now, topologyVersion, physicalHandbackNotBefore);
            }
            if (pending == null && Armed && now >= next) {
                next = now + Interval;
                expires = now + (confirmingChangedPhysical ? ReturnStability : QueryLimit);
                pendingTopology = topologyVersion;
                acceptsPending = true;
                pending = start(read);
            }
            return null;
        }

        private OffOutputReading? Observe(OffOutputSample sample, long now, long version, long physicalHandbackNotBefore)
        {
            VerifiedReturn = null;
            OffOutputReading result = sample.Reading;
            if ((result == OffOutputReading.PhysicalFallback || result == OffOutputReading.PhysicalActiveUntrusted) &&
                String.IsNullOrEmpty(sample.LayoutIdentity))
                result = OffOutputReading.Unknown;
            unconfirmed = result == OffOutputReading.Unknown;
            if (result == OffOutputReading.External) ExternalOutputActive = true;
            else if (result == OffOutputReading.ManagedOff) ExternalOutputActive = false;
            if (result != OffOutputReading.PhysicalActiveUntrusted) confirmingChangedPhysical = false;
            if (result == OffOutputReading.ManagedOffUnsealed) {
                managedVersion = managedSince = originalSince = -1;
                if (ExternalOutputActive) RecheckAt(now + ExternalRecheckInterval);
                return result;
            }
            if (result == OffOutputReading.ManagedOff) {
                if (managedVersion != version) managedSince = now;
                managedVersion = version;
                unknownRetryUsed = inputRetryUsed = false;
            } else managedVersion = managedSince = -1;
            if (result == OffOutputReading.PhysicalActiveUntrusted) WasExternal = true;
            if (result != OffOutputReading.PhysicalActive && result != OffOutputReading.PhysicalFallback &&
                result != OffOutputReading.PhysicalActiveUntrusted) {
                originalSince = -1;
                if (result != OffOutputReading.ManagedOff) WasExternal = true;
                if (result != OffOutputReading.ManagedOff && now <= settlingUntil)
                    RecheckAt(now + (unconfirmed ? 5000 : ReturnStability));
                else if (ExternalOutputActive)
                    RecheckAt(now + ExternalRecheckInterval);
                else if (unconfirmed && !timedOut && !unknownRetryUsed) {
                    // A failed routine read invalidates wake but should not leave
                    // a settled off session without a fresh read for 30 minutes.
                    unknownRetryUsed = true;
                    RecheckAt(now + 5000);
                }
                return result;
            }
            string profile = sample.Scene == null ? null : sample.Scene.Profile;
            if (originalSince < 0 || returning != result || !String.Equals(returningLayoutIdentity, sample.LayoutIdentity, StringComparison.OrdinalIgnoreCase) ||
                returningProfile != profile) {
                originalSince = now;
                returning = result;
                returningLayoutIdentity = sample.LayoutIdentity;
                returningProfile = profile;
                confirmingChangedPhysical = false;
            }
            if (now - originalSince >= ReturnStability) {
                if (result != OffOutputReading.PhysicalActive && now < physicalHandbackNotBefore) {
                    confirmingChangedPhysical = false;
                    RecheckAt(Math.Min(now + ReturnStability, physicalHandbackNotBefore));
                    return null;
                }
                if (result == OffOutputReading.PhysicalActiveUntrusted) {
                    if (!confirmingChangedPhysical) {
                        // A settled candidate needs one fresh read before the
                        // old guard can release ownership. Use the same timed worker.
                        confirmingChangedPhysical = true;
                        RecheckAt(now);
                        return null;
                    }
                    confirmingChangedPhysical = false;
                }
                if (result == OffOutputReading.PhysicalActive && sample.Scene != null)
                    VerifiedReturn = new VerifiedDisplayReturn(sample.Scene, version);
                // An external takeover stays latched until the session releases
                // the old guard or again sees a verified managed off output.
                if (ExternalOutputActive) RecheckAt(now + ExternalRecheckInterval);
                return result;
            }
            next = Math.Min(next, originalSince + ReturnStability);
            return null;
        }
    }

    internal enum DisplayRetryAction { None, CountingDown, Cancelled, Unavailable, Retry }

    internal sealed class UnexpectedDisplayRetry
    {
        internal const long QuietPeriod = 30000;
        private long recoveryLimit;
        private long? retryAt;
        private uint activity;
        internal bool Pending { get; private set; }

        internal void Arm(long now, uint physicalInputVersion)
        {
            activity = physicalInputVersion;
            recoveryLimit = now + QuietPeriod;
            retryAt = null;
            Pending = true;
        }

        internal void Cancel() { Pending = false; }

        internal DisplayRetryAction Poll(long now, uint physicalInputVersion, bool recovered, bool ready, bool checking)
        {
            if (!Pending) return DisplayRetryAction.None;
            if (activity != physicalInputVersion) return Finish(DisplayRetryAction.Cancelled);
            if (!retryAt.HasValue) {
                if (now >= recoveryLimit) return Finish(DisplayRetryAction.Unavailable);
                if (!recovered) return DisplayRetryAction.None;
                retryAt = now + QuietPeriod;
                return DisplayRetryAction.CountingDown;
            }
            if (!recovered || now >= retryAt.Value + 3000) return Finish(DisplayRetryAction.Unavailable);
            if (now < retryAt.Value || (checking && !ready)) return DisplayRetryAction.None;
            return Finish(ready ? DisplayRetryAction.Retry : DisplayRetryAction.Unavailable);
        }

        private DisplayRetryAction Finish(DisplayRetryAction action)
        {
            Cancel();
            return action;
        }
    }
}
