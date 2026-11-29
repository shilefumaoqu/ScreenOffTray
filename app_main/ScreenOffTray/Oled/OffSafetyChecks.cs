using System;
using System.Threading.Tasks;

namespace OledPrototype
{
    internal enum OffOutputReading { ManagedOff, ManagedOffUnsealed, External, PhysicalActive, PhysicalActiveUntrusted, Unknown }

    // Owned by the session's UI thread. Observation never shares the queue
    // used to restore the display.
    internal sealed class OffOutputCheck
    {
        internal const long Interval = 30 * 60 * 1000;
        internal const long QueryLimit = 30 * 1000;
        private const long ReturnStability = 2000;
        private readonly Func<Func<OffOutputReading>, Task<OffOutputReading>> start;
        private Func<OffOutputReading> read;
        private Task<OffOutputReading> pending, stalled;
        private long next, expires, settlingUntil;
        private long pendingTopology, observedVersion = -1, managedVersion = -1, managedSince = -1, originalSince = -1;
        private bool acceptsPending, timedOut, inputRetryUsed, unconfirmed, unknownRetryUsed;
        internal bool WasExternal { get; private set; }

        internal OffOutputCheck() : this(query => Task.Run(query)) { }
        internal OffOutputCheck(Func<Func<OffOutputReading>, Task<OffOutputReading>> start) { this.start = start; }
        internal bool Armed { get { return read != null; } }
        internal bool CanWake(long version) { return Armed && managedVersion == version; }
        internal bool StableManaged(long version, long now)
        { return CanWake(version) && managedSince >= 0 && now - managedSince >= ReturnStability; }

        internal void RecheckAt(long when) { next = Math.Min(next, when); }

        internal void Arm(long now, Func<OffOutputReading> query)
        {
            acceptsPending = false;
            read = query;
            next = now;
            settlingUntil = now + QueryLimit;
            WasExternal = false;
            managedVersion = managedSince = originalSince = -1;
            timedOut = pending != null && expires == 0;
            inputRetryUsed = unconfirmed = unknownRetryUsed = false;
        }

        internal void Disarm()
        {
            read = null;
            acceptsPending = false;
            managedVersion = managedSince = originalSince = -1;
            timedOut = false;
        }

        internal void CheckSoon(long now)
        {
            if (!Armed) return;
            // A display change supersedes any result that has not been consumed.
            acceptsPending = false;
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

        internal OffOutputReading? Poll(long now, long topologyVersion = 0)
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
                Task<OffOutputReading> done = pending;
                pending = null;
                if (Armed && (timedOut || (expires != 0 && now >= expires))) RecheckAt(now + 5000);
                timedOut = false;
                if (done.IsFaulted) { Exception observed = done.Exception; }
                if (acceptsPending && expires != 0 && pendingTopology == topologyVersion) {
                    bool valid = now < expires && done.Status == TaskStatus.RanToCompletion;
                    expires = 0;
                    return Observe(valid ? done.Result : OffOutputReading.Unknown, now, topologyVersion);
                }
                expires = 0;
            }
            if (expires != 0 && now >= expires) {
                expires = 0;
                acceptsPending = false;
                timedOut = true;
                return Observe(OffOutputReading.Unknown, now, topologyVersion);
            }
            if (pending == null && Armed && now >= next) {
                next = now + Interval;
                expires = now + QueryLimit;
                pendingTopology = topologyVersion;
                acceptsPending = true;
                pending = start(read);
            }
            return null;
        }

        private OffOutputReading? Observe(OffOutputReading result, long now, long version)
        {
            unconfirmed = result == OffOutputReading.Unknown;
            if (result == OffOutputReading.ManagedOffUnsealed) {
                managedVersion = managedSince = originalSince = -1;
                return result;
            }
            if (result == OffOutputReading.ManagedOff) {
                if (managedVersion != version) managedSince = now;
                managedVersion = version;
                unknownRetryUsed = inputRetryUsed = false;
            } else managedVersion = managedSince = -1;
            if (result != OffOutputReading.PhysicalActive) {
                originalSince = -1;
                if (result != OffOutputReading.ManagedOff) WasExternal = true;
                if (result != OffOutputReading.ManagedOff && now <= settlingUntil)
                    RecheckAt(now + (unconfirmed ? 5000 : ReturnStability));
                else if (unconfirmed && !timedOut && !unknownRetryUsed) {
                    // A failed routine read invalidates wake but should not leave
                    // a settled off session without a fresh read for 30 minutes.
                    unknownRetryUsed = true;
                    RecheckAt(now + 5000);
                }
                return result;
            }
            if (originalSince < 0) originalSince = now;
            if (now - originalSince >= ReturnStability) return result;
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
