using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ScreenOffTray.Playback
{
    internal interface IAudioReader : IDisposable { AudioSnapshot Read(); }

    internal enum AudioEvidenceSampleChange { Stable, SilenceStarted, SilenceEnded }

    internal sealed class AudioEvidenceSample
    {
        internal AudioEvidenceSampleChange Change;
        internal long StartedMilliseconds;
    }

    internal interface IAudioEvidenceSampler
    {
        bool HasActiveSessions { get; }
        AudioEvidenceSample SampleEvidence();
    }

    internal static class AudioEvidenceRules
    {
        internal static AudioPlaybackEvidence Combine(AudioPlaybackEvidence first, AudioPlaybackEvidence second)
        {
            if (first == AudioPlaybackEvidence.Signal || second == AudioPlaybackEvidence.Signal)
                return AudioPlaybackEvidence.Signal;
            if (first == AudioPlaybackEvidence.Unconfirmed || second == AudioPlaybackEvidence.Unconfirmed)
                return AudioPlaybackEvidence.Unconfirmed;
            if (first == AudioPlaybackEvidence.MediaPlaying || second == AudioPlaybackEvidence.MediaPlaying)
                return AudioPlaybackEvidence.MediaPlaying;
            return AudioPlaybackEvidence.Silent;
        }
    }

    internal sealed class AudioEvidenceTracker
    {
        internal const long SilentAfterMilliseconds = 5000;
        internal const long MaximumSampleGapMilliseconds = 1000;
        private long lastSuccessfulSample = -1;
        private long zeroSince = -1;
        private AudioPlaybackEvidence evidence;

        internal AudioPlaybackEvidence Evidence { get { return evidence; } }

        internal AudioPlaybackEvidence Observe(bool succeeded, bool hasSignal,
            long startedMilliseconds, long completedMilliseconds)
        {
            if (!succeeded || startedMilliseconds < 0 || completedMilliseconds < startedMilliseconds ||
                completedMilliseconds - startedMilliseconds > MaximumSampleGapMilliseconds)
                return Reset();

            if (lastSuccessfulSample >= 0 &&
                (startedMilliseconds < lastSuccessfulSample ||
                 completedMilliseconds - lastSuccessfulSample > MaximumSampleGapMilliseconds))
            {
                zeroSince = -1;
                evidence = AudioPlaybackEvidence.Unconfirmed;
            }

            lastSuccessfulSample = startedMilliseconds;
            if (hasSignal)
            {
                zeroSince = -1;
                evidence = AudioPlaybackEvidence.Signal;
                return evidence;
            }

            if (zeroSince < 0) zeroSince = completedMilliseconds;
            if (startedMilliseconds - zeroSince >= SilentAfterMilliseconds)
                evidence = AudioPlaybackEvidence.Silent;
            else if (evidence != AudioPlaybackEvidence.Signal)
                evidence = AudioPlaybackEvidence.Unconfirmed;
            return evidence;
        }

        internal AudioPlaybackEvidence Reset()
        {
            lastSuccessfulSample = -1;
            zeroSince = -1;
            evidence = AudioPlaybackEvidence.Unconfirmed;
            return evidence;
        }
    }

    // One background MTA owns all Core Audio objects. A blocked native read is
    // never replaced by another thread. Closing the form never joins this thread.
    internal sealed class AudioMonitor : IAudioMonitor
    {
        private const int EvidencePollMilliseconds = 250;
        private const int SilenceLeaseMilliseconds = 1000;
        private readonly ManualResetEvent stop = new ManualResetEvent(false);
        private readonly AutoResetEvent refresh = new AutoResetEvent(false);
        private readonly object signalGate = new object();
        private readonly object epochGate = new object();
        private readonly Thread worker;
        private readonly Func<IAudioReader> readerFactory;
        private readonly IMediaStateReader mediaState;
        private readonly int pollMilliseconds;
        private readonly int timeoutMilliseconds;
        private volatile PublishedAudio published;
        private long silenceEpoch;
        private long notificationEpoch;
        private int disposed, reading, completed;
        private long readStarted;
        private bool handlesClosed;

        internal AudioMonitor() : this(null, 5000, 3000, true) { }

        internal AudioMonitor(Func<AudioSnapshot> read, Action cleanup, int pollMilliseconds, int timeoutMilliseconds)
            : this(delegate { return new DelegateAudioReader(read, cleanup); }, pollMilliseconds, timeoutMilliseconds) { }

        internal AudioMonitor(Func<IAudioReader> factory, int pollMilliseconds, int timeoutMilliseconds)
            : this(factory, pollMilliseconds, timeoutMilliseconds, false) { }

        private AudioMonitor(Func<IAudioReader> factory, int pollMilliseconds, int timeoutMilliseconds, bool native)
        {
            if (factory == null && !native) throw new ArgumentNullException("factory");
            if (pollMilliseconds < 1 || timeoutMilliseconds < 1) throw new ArgumentOutOfRangeException("pollMilliseconds");
            published = new PublishedAudio(AudioSnapshot.Unknown("正在读取当前播放程序…"), -1, 0);
            if (native)
            {
                mediaState = new WinRtMediaStateReader(SignalRefresh);
                readerFactory = delegate { return new PauseAwareAudioReader(
                    new CoreAudioReader(CoreAudioChanged, CoreAudioUnverifiedChanged), mediaState,
                    delegate { return new WindowsMediaSourceResolver(); }, MediaClock.Milliseconds); };
            }
            else readerFactory = factory;
            this.pollMilliseconds = pollMilliseconds; this.timeoutMilliseconds = timeoutMilliseconds;
            worker = new Thread(ReadLoop) { IsBackground = true, Name = "PlaybackPrototype.AudioReader" };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        public bool IsReading { get { return Interlocked.CompareExchange(ref reading, 0, 0) != 0; } }
        internal bool HasSnapshot { get { return Interlocked.CompareExchange(ref completed, 0, 0) != 0; } }
        public AudioSnapshot Latest
        {
            get
            {
                if (Interlocked.CompareExchange(ref disposed, 0, 0) != 0)
                    return AudioSnapshot.Unknown("音频读取已停止");
                if (IsReading && ElapsedMilliseconds(Interlocked.Read(ref readStarted)) > timeoutMilliseconds)
                    return AudioSnapshot.Unknown("音频读取超时，暂缓自动关屏判断");
                PublishedAudio current;
                long currentEpoch;
                lock (epochGate)
                {
                    current = published;
                    currentEpoch = silenceEpoch;
                }
                AudioSnapshot snapshot = current == null ? null : current.Snapshot;
                if (snapshot == null) return AudioSnapshot.Unknown("音频状态不可用，暂缓自动关屏判断");
                if (snapshot.HasMonotonicSample ? (Stopwatch.GetTimestamp() < snapshot.SampleTicks || ElapsedMilliseconds(snapshot.SampleTicks) > 15000) : (snapshot.SampleUtc > DateTime.UtcNow || (DateTime.UtcNow - snapshot.SampleUtc).TotalSeconds > 15))
                    return AudioSnapshot.Unknown("音频状态已过期，暂缓自动关屏判断");
                bool locallyInvalidated;
                AudioSnapshot selective = RestoreInvalidatedSilentSources(snapshot, out locallyInvalidated);
                if (current.EpochFallback != null && current.SilenceEpoch != currentEpoch)
                {
                    if (current.IsRecheckingSessions)
                        return MergeTransientRecheckSources(selective ?? snapshot, current.EpochFallback);
                    if (locallyInvalidated) return selective;
                    AudioSnapshot source = current.EpochFallback.SilenceFallback ?? current.EpochFallback;
                    AudioSnapshot fallback = source.WithSources(source.Sources);
                    fallback.IsRecheckingSessions = current.IsRecheckingSessions;
                    return fallback;
                }
                if (snapshot.SuppressedBySilence)
                {
                    long now = MediaClock.Milliseconds();
                    long sampledAt = current.SilenceSampleStartedMilliseconds;
                    if (sampledAt < 0 || now < sampledAt || now - sampledAt > SilenceLeaseMilliseconds)
                        return selective.SilenceFallback ?? selective;
                }
                return locallyInvalidated ? selective : snapshot;
            }
        }

        internal event Action Changed;
        internal string AuxiliaryWarning { get { var reader = mediaState as WinRtMediaStateReader; return reader == null ? "" : reader.Diagnostic; } }
        public void RequestRefresh()
        {
            var reader = mediaState as WinRtMediaStateReader;
            if (reader != null) reader.RequestRetry();
            SignalRefresh();
        }
        private void SignalRefresh()
        {
            lock (signalGate) { if (!handlesClosed && disposed == 0) refresh.Set(); }
        }

        private void CoreAudioChanged()
        {
            lock (epochGate) { notificationEpoch++; }
            SignalRefresh();
        }

        private void CoreAudioUnverifiedChanged()
        {
            lock (epochGate)
            {
                notificationEpoch++;
                silenceEpoch++;
                if (published != null) published = published.WithRechecking(true);
            }
            SignalRefresh();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (signalGate) { if (!handlesClosed) stop.Set(); }
        }

        private static double ElapsedMilliseconds(long started)
        { return (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency; }

        private void Publish(AudioSnapshot snapshot, long sampleStartedMilliseconds,
            long silenceEpochAtRead, long notificationEpochAtRead)
        {
            lock (epochGate)
            {
                PublishedAudio previous = published;
                AudioSnapshot merged = CreateEpochFallback(snapshot, previous, silenceEpochAtRead);
                bool interrupted = notificationEpoch != notificationEpochAtRead;
                AudioSnapshot effective = interrupted && merged != null
                    ? merged : ApplyCleanReadEvidence(snapshot, merged);
                long leaseStarted = effective != null && effective.SuppressedBySilence
                    ? sampleStartedMilliseconds
                    : -1;
                published = new PublishedAudio(effective, leaseStarted, silenceEpochAtRead,
                    interrupted && merged != null ? effective : effective.SilenceFallback ?? effective,
                    silenceEpoch != silenceEpochAtRead);
            }
        }

        private static AudioSnapshot ApplyCleanReadEvidence(AudioSnapshot next, AudioSnapshot merged)
        {
            if (next == null || merged == null || merged.SilentEvidenceBySource == null ||
                merged.SilentEvidenceBySource.Length == 0)
                return next;
            AudioSnapshot result = next.WithSources(next.Sources);
            result.SilenceFallback = next.SilenceFallback;
            result.SilentEvidenceBySource = merged.SilentEvidenceBySource;
            result.InactiveEvidenceBySource = merged.InactiveEvidenceBySource;
            if (result.SilenceFallback != null)
                result.SilenceFallback.SilentEvidenceBySource = merged.SilentEvidenceBySource;
            return result;
        }

        private static AudioSnapshot CreateEpochFallback(AudioSnapshot next, PublishedAudio previous, long epochAtRead)
        {
            if (!next.Known) return null;
            if (previous == null || previous.Snapshot == null || !previous.Snapshot.Known)
                return next.SilenceFallback;
            AudioSnapshot previousProtection = previous.SilenceEpoch == epochAtRead
                ? previous.Snapshot : previous.EpochFallback;
            if (previousProtection == null) return next.SilenceFallback;

            var visible = new List<AudioSource>();
            var hidden = new List<AudioSource>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var previousHidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var retired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AudioSilentSourceEvidence item in previousProtection.SilentEvidenceBySource
                ?? new AudioSilentSourceEvidence[0])
                if (item != null && item.IsRetired) retired.Add(item.ExePath);
            foreach (AudioSource source in previousProtection.SilenceFallback == null
                ? new AudioSource[0] : previousProtection.SilenceFallback.Sources)
                if (source != null && !String.IsNullOrEmpty(source.ExePath) &&
                    !retired.Contains(source.ExePath))
                    previousHidden.Add(source.ExePath);
            // The fallback contains both hidden and already visible sources.
            foreach (AudioSource source in previousProtection.Sources ?? new AudioSource[0])
                if (source != null) previousHidden.Remove(source.ExePath);

            foreach (AudioSource source in next.Sources ?? new AudioSource[0])
            {
                if (source == null || String.IsNullOrEmpty(source.ExePath) || !seen.Add(source.ExePath))
                    continue;
                if (source.Evidence != AudioPlaybackEvidence.Signal &&
                    source.Evidence != AudioPlaybackEvidence.MediaPlaying &&
                    previousHidden.Contains(source.ExePath))
                    hidden.Add(source);
                else visible.Add(source);
            }
            foreach (AudioSource source in next.SilenceFallback == null
                ? new AudioSource[0] : next.SilenceFallback.Sources)
                if (source != null && !String.IsNullOrEmpty(source.ExePath) && seen.Add(source.ExePath))
                    hidden.Add(source);

            foreach (AudioSource source in previousProtection.Sources ?? new AudioSource[0])
                if (source != null && !String.IsNullOrEmpty(source.ExePath) && seen.Add(source.ExePath))
                    visible.Add(source);
            foreach (AudioSource source in previousProtection.SilenceFallback == null
                ? new AudioSource[0] : previousProtection.SilenceFallback.Sources)
                if (source != null && !String.IsNullOrEmpty(source.ExePath) &&
                    !retired.Contains(source.ExePath) && seen.Add(source.ExePath))
                    hidden.Add(source);

            AudioSnapshot result = next.WithSources(visible.ToArray());
            result.SilentEvidenceBySource = MergeSilentEvidence(next, previousProtection);
            result.InactiveEvidenceBySource = MergeInactiveEvidence(next, previousProtection);
            if (hidden.Count != 0)
            {
                var protectedSources = new List<AudioSource>(visible);
                protectedSources.AddRange(hidden);
                result.SilenceFallback = next.WithSources(protectedSources.ToArray());
                result.SilenceFallback.InactiveEvidenceBySource = result.InactiveEvidenceBySource;
            }
            return result;
        }

        private static AudioSilentSourceEvidence[] MergeSilentEvidence(
            AudioSnapshot next, AudioSnapshot previous)
        {
            var evidence = new List<AudioSilentSourceEvidence>();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddSilentEvidence(evidence, paths, next, null);
            AddSilentEvidence(evidence, paths, previous, null);
            return evidence.ToArray();
        }

        private static AudioInactiveSourceEvidence[] MergeInactiveEvidence(
            AudioSnapshot next, AudioSnapshot previous)
        {
            var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AudioSource source in next.Sources ?? new AudioSource[0])
                if (source != null && !String.IsNullOrEmpty(source.ExePath))
                    activePaths.Add(source.ExePath);
            var evidence = new List<AudioInactiveSourceEvidence>();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddInactiveEvidence(evidence, paths, next);
            if (previous != null && previous.InactiveEvidenceBySource != null)
                foreach (AudioInactiveSourceEvidence item in previous.InactiveEvidenceBySource)
                {
                    if (item == null || item.IsRetired || paths.Contains(item.ExePath) ||
                        activePaths.Contains(item.ExePath))
                        continue;
                    paths.Add(item.ExePath);
                    evidence.Add(item);
                }
            return evidence.ToArray();
        }

        private static void AddInactiveEvidence(List<AudioInactiveSourceEvidence> target,
            HashSet<string> paths, AudioSnapshot snapshot)
        {
            if (snapshot == null || snapshot.InactiveEvidenceBySource == null) return;
            foreach (AudioInactiveSourceEvidence item in snapshot.InactiveEvidenceBySource)
            {
                if (item == null || item.IsRetired || paths.Contains(item.ExePath)) continue;
                paths.Add(item.ExePath);
                target.Add(item);
            }
        }

        private static void AddSilentEvidence(List<AudioSilentSourceEvidence> target,
            HashSet<string> paths, AudioSnapshot snapshot, HashSet<string> acceptedPaths)
        {
            if (snapshot == null || snapshot.SilentEvidenceBySource == null) return;
            foreach (AudioSilentSourceEvidence item in snapshot.SilentEvidenceBySource)
            {
                if (item == null || item.IsRetired || paths.Contains(item.ExePath)) continue;
                if (acceptedPaths != null && !acceptedPaths.Contains(item.ExePath)) continue;
                paths.Add(item.ExePath);
                target.Add(item);
            }
        }

        private static AudioSnapshot RestoreInvalidatedSilentSources(
            AudioSnapshot snapshot, out bool locallyInvalidated)
        {
            locallyInvalidated = false;
            if (snapshot == null) return null;
            var visiblePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var released = new List<AudioSource>();
            foreach (AudioSource source in snapshot.Sources ?? new AudioSource[0])
                if (source != null)
                {
                    visiblePaths.Add(source.ExePath);
                    released.Add(source);
                }
            var stalePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var currentInactiveVersions =
                new Dictionary<string, HashSet<AudioEvidenceVersion>>(StringComparer.OrdinalIgnoreCase);
            foreach (AudioInactiveSourceEvidence evidence in snapshot.InactiveEvidenceBySource
                ?? new AudioInactiveSourceEvidence[0])
            {
                if (evidence == null) continue;
                bool inactiveChanged = false;
                foreach (AudioEvidenceAssertion assertion in evidence.Assertions)
                {
                    if (assertion == null || assertion.IsRetired) continue;
                    if (assertion.IsCurrent)
                    {
                        HashSet<AudioEvidenceVersion> versions;
                        if (!currentInactiveVersions.TryGetValue(evidence.ExePath, out versions))
                        {
                            versions = new HashSet<AudioEvidenceVersion>();
                            currentInactiveVersions.Add(evidence.ExePath, versions);
                        }
                        versions.Add(assertion.Version);
                    }
                    else inactiveChanged = true;
                }
                if (!inactiveChanged) continue;
                locallyInvalidated = true;
                stalePaths.Add(evidence.ExePath);
                if (!visiblePaths.Add(evidence.ExePath) || evidence.Source == null) continue;
                AudioSource restored = CopyWithEvidence(
                    evidence.Source, AudioPlaybackEvidence.Unconfirmed);
                restored.IsLocallyInvalidated = true;
                restored.IsTransientRecheck = false;
                released.Add(restored);
            }
            foreach (AudioSilentSourceEvidence evidence in snapshot.SilentEvidenceBySource
                ?? new AudioSilentSourceEvidence[0])
            {
                if (evidence == null || evidence.IsRetired) continue;
                bool silenceChanged = false;
                HashSet<AudioEvidenceVersion> inactiveVersions;
                currentInactiveVersions.TryGetValue(evidence.ExePath, out inactiveVersions);
                foreach (AudioEvidenceAssertion assertion in evidence.Assertions)
                {
                    if (assertion == null || assertion.IsRetired || assertion.IsCurrent) continue;
                    if (inactiveVersions != null && inactiveVersions.Contains(assertion.Version)) continue;
                    silenceChanged = true;
                    break;
                }
                if (!silenceChanged) continue;
                locallyInvalidated = true;
                stalePaths.Add(evidence.ExePath);
                if (!visiblePaths.Add(evidence.ExePath)) continue;
                AudioSource source = evidence.Source ?? FindSource(snapshot.SilenceFallback, evidence.ExePath);
                if (source != null)
                {
                    AudioSource restored = CopyWithEvidence(source, AudioPlaybackEvidence.Unconfirmed);
                    restored.IsLocallyInvalidated = true;
                    restored.IsTransientRecheck = false;
                    released.Add(restored);
                }
            }
            if (!locallyInvalidated) return snapshot;

            var protectedSources = new List<AudioSource>();
            bool hiddenSources = false;
            if (snapshot.SilenceFallback != null)
                foreach (AudioSource source in snapshot.SilenceFallback.Sources ?? new AudioSource[0])
                    if (source != null && !stalePaths.Contains(source.ExePath))
                    {
                        protectedSources.Add(source);
                        if (!ContainsPath(released, source.ExePath)) hiddenSources = true;
                    }
            AudioSnapshot result = snapshot.WithSources(released.ToArray());
            if (hiddenSources)
            {
                foreach (AudioSource source in released)
                    if (source != null && !ContainsPath(protectedSources, source.ExePath))
                        protectedSources.Add(source);
                result.SilenceFallback = snapshot.WithSources(protectedSources.ToArray());
            }
            result.IsRecheckingSessions = false;
            return result;
        }

        private static AudioSnapshot MergeTransientRecheckSources(
            AudioSnapshot current, AudioSnapshot fallback)
        {
            var sources = new List<AudioSource>();
            var byPath = new Dictionary<string, AudioSource>(StringComparer.OrdinalIgnoreCase);
            foreach (AudioSource source in current.Sources ?? new AudioSource[0])
            {
                if (source == null || String.IsNullOrEmpty(source.ExePath) || byPath.ContainsKey(source.ExePath))
                    continue;
                AudioSource copy = CopySource(source);
                byPath.Add(copy.ExePath, copy);
                sources.Add(copy);
            }

            AudioSnapshot protectedSnapshot = fallback.SilenceFallback ?? fallback;
            foreach (AudioSource source in protectedSnapshot.Sources ?? new AudioSource[0])
            {
                if (source == null || String.IsNullOrEmpty(source.ExePath)) continue;
                AudioSource existing;
                if (byPath.TryGetValue(source.ExePath, out existing))
                    continue;

                AudioSource copy = CopySource(source);
                copy.IsTransientRecheck =
                    !copy.IsLocallyInvalidated && copy.Evidence == AudioPlaybackEvidence.Unconfirmed;
                byPath.Add(copy.ExePath, copy);
                sources.Add(copy);
            }

            AudioSnapshot result = current.WithSources(sources.ToArray());
            // A new session can belong to an allowlisted app absent from the
            // previous snapshot. Keep the pending notification even in an empty list.
            result.IsRecheckingSessions = true;
            return result;
        }

        private static bool ContainsPath(List<AudioSource> sources, string path)
        {
            foreach (AudioSource source in sources)
                if (source != null && String.Equals(source.ExePath, path, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static AudioSource FindSource(AudioSnapshot snapshot, string exePath)
        {
            if (snapshot == null || snapshot.Sources == null) return null;
            foreach (AudioSource source in snapshot.Sources)
                if (source != null && String.Equals(source.ExePath, exePath, StringComparison.OrdinalIgnoreCase))
                    return source;
            return null;
        }

        private static AudioSource CopyWithEvidence(AudioSource source, AudioPlaybackEvidence evidence)
        {
            AudioSource copy = CopySource(source);
            copy.Evidence = evidence;
            return copy;
        }

        private static AudioSource CopySource(AudioSource source)
        {
            return new AudioSource {
                ExePath = source.ExePath,
                DisplayName = source.DisplayName,
                SessionCount = source.SessionCount,
                ProcessIds = source.ProcessIds == null ? null : (int[])source.ProcessIds.Clone(),
                Evidence = source.Evidence,
                IsTransientRecheck = source.IsTransientRecheck,
                IsLocallyInvalidated = source.IsLocallyInvalidated
            };
        }

        private bool RenewSilenceLease(long sampleStartedMilliseconds)
        {
            lock (epochGate)
            {
                PublishedAudio current = published;
                if (current == null || current.Snapshot == null || !current.Snapshot.SuppressedBySilence)
                    return false;
                if (current.SilenceEpoch != silenceEpoch) return false;
                if (sampleStartedMilliseconds >= 0 &&
                    sampleStartedMilliseconds <= current.SilenceSampleStartedMilliseconds)
                    return true;
                published = current.WithLease(sampleStartedMilliseconds);
                return true;
            }
        }

        private long InvalidateSilenceEpoch()
        {
            lock (epochGate) { return ++silenceEpoch; }
        }

        private long CurrentSilenceEpoch()
        {
            lock (epochGate) { return silenceEpoch; }
        }

        private void ReadLoop()
        {
            IAudioReader reader = null;
            long nextFullRead = 0;
            bool forceFullRead = true;
            try
            {
                while (!stop.WaitOne(0))
                {
                    IAudioEvidenceSampler sampler = reader as IAudioEvidenceSampler;
                    bool fullRead = forceFullRead || reader == null ||
                        MediaClock.Milliseconds() >= nextFullRead;
                    forceFullRead = false;
                    if (fullRead)
                    {
                        long fullReadStarted = MediaClock.Milliseconds();
                        long fullReadEpoch, fullReadNotificationEpoch;
                        lock (epochGate)
                        {
                            fullReadEpoch = silenceEpoch;
                            fullReadNotificationEpoch = notificationEpoch;
                        }
                        Interlocked.Exchange(ref readStarted, Stopwatch.GetTimestamp());
                        Interlocked.Exchange(ref reading, 1);
                        AudioSnapshot next;
                        try
                        {
                            if (reader == null) reader = readerFactory();
                            if (reader == null) throw new InvalidOperationException("Missing audio reader");
                            next = reader.Read();
                        }
                        catch (Exception ex)
                        {
                            next = AudioSnapshot.Unknown("无法读取音频（0x" + ex.HResult.ToString("X8") + "）");
                            DropReader(ref reader);
                        }
                        if (next == null) next = AudioSnapshot.Unknown("音频读取没有返回状态");
                        if (ElapsedMilliseconds(Interlocked.Read(ref readStarted)) > timeoutMilliseconds)
                            next = AudioSnapshot.Unknown("音频读取超时，暂缓自动关屏判断");
                        if (Interlocked.CompareExchange(ref disposed, 0, 0) == 0) {
                            // Keep measured signal when a notification raced this read.
                            // CreateEpochFallback keeps earlier per-source protection underneath it.
                            Publish(next, fullReadStarted, fullReadEpoch, fullReadNotificationEpoch);
                            forceFullRead = Interlocked.Read(ref notificationEpoch) != fullReadNotificationEpoch;
                            var handler = Changed;
                            if (!forceFullRead && handler != null)
                                foreach (Action subscriber in handler.GetInvocationList()) { try { subscriber(); } catch { } }
                        }
                        Interlocked.Exchange(ref completed, 1);
                        Interlocked.Exchange(ref reading, 0);
                        nextFullRead = MediaClock.Milliseconds() + pollMilliseconds;
                    }
                    else
                    {
                        Interlocked.Exchange(ref readStarted, Stopwatch.GetTimestamp());
                        Interlocked.Exchange(ref reading, 1);
                        try
                        {
                            AudioEvidenceSample sample = sampler.SampleEvidence();
                            if (sample != null)
                            {
                                if (sample.Change == AudioEvidenceSampleChange.Stable)
                                    RenewSilenceLease(sample.StartedMilliseconds);
                                else
                                {
                                    forceFullRead = true;
                                }
                            }
                        }
                        catch
                        {
                            InvalidateSilenceEpoch();
                            forceFullRead = true;
                        }
                        finally { Interlocked.Exchange(ref reading, 0); }
                    }

                    sampler = reader as IAudioEvidenceSampler;
                    int waitMilliseconds = forceFullRead ? 0 :
                        RemainingFullReadWait(nextFullRead, sampler != null && sampler.HasActiveSessions);
                    int signal = WaitHandle.WaitAny(new WaitHandle[] { stop, refresh }, waitMilliseconds);
                    if (signal == 0) break;
                    if (signal == 1)
                    {
                        if (stop.WaitOne(150)) break; // coalesce native state-change bursts
                        refresh.Reset();
                        forceFullRead = true;
                    }
                }
            }
            catch (Exception ex)
            {
                long epoch = CurrentSilenceEpoch();
                Publish(AudioSnapshot.Unknown("音频检测不可用（0x" + ex.HResult.ToString("X8") + "）"),
                    -1, epoch, Interlocked.Read(ref notificationEpoch));
                Interlocked.Exchange(ref completed, 1);
            }
            finally
            {
                Interlocked.Exchange(ref reading, 0);
                DropReader(ref reader);
                if (mediaState != null) { try { mediaState.Dispose(); } catch { } }
                lock (signalGate)
                {
                    handlesClosed = true;
                    refresh.Dispose(); stop.Dispose();
                }
            }
        }

        private static void DropReader(ref IAudioReader reader)
        {
            IAudioReader old = reader; reader = null;
            if (old != null) { try { old.Dispose(); } catch { } }
        }

        private static int RemainingFullReadWait(long nextFullRead, bool fastSample)
        {
            long remaining = nextFullRead - MediaClock.Milliseconds();
            if (remaining < 1) return 1;
            long wait = fastSample ? EvidencePollMilliseconds : remaining;
            wait = Math.Min(wait, remaining);
            return wait > Int32.MaxValue ? Int32.MaxValue : (int)wait;
        }

        private sealed class PublishedAudio
        {
            internal readonly AudioSnapshot Snapshot;
            internal readonly long SilenceSampleStartedMilliseconds;
            internal readonly long SilenceEpoch;
            internal readonly AudioSnapshot EpochFallback;
            internal readonly bool IsRecheckingSessions;
            internal PublishedAudio(AudioSnapshot snapshot,
                long silenceSampleStartedMilliseconds, long silenceEpoch, AudioSnapshot epochFallback = null,
                bool isRecheckingSessions = false)
            {
                Snapshot = snapshot;
                SilenceSampleStartedMilliseconds = silenceSampleStartedMilliseconds;
                SilenceEpoch = silenceEpoch;
                EpochFallback = epochFallback;
                IsRecheckingSessions = isRecheckingSessions;
            }
            internal PublishedAudio WithLease(long silenceSampleStartedMilliseconds)
            {
                return new PublishedAudio(Snapshot, silenceSampleStartedMilliseconds, SilenceEpoch,
                    EpochFallback, IsRecheckingSessions);
            }
            internal PublishedAudio WithRechecking(bool value)
            {
                return new PublishedAudio(Snapshot, SilenceSampleStartedMilliseconds, SilenceEpoch,
                    EpochFallback, value);
            }
        }

        private sealed class DelegateAudioReader : IAudioReader
        {
            private readonly Func<AudioSnapshot> read;
            private readonly Action cleanup;
            private int closed;
            internal DelegateAudioReader(Func<AudioSnapshot> read, Action cleanup)
            { if (read == null) throw new ArgumentNullException("read"); this.read = read; this.cleanup = cleanup; }
            public AudioSnapshot Read() { return read(); }
            public void Dispose() { if (Interlocked.Exchange(ref closed, 1) == 0 && cleanup != null) cleanup(); }
        }
    }

    internal sealed class CoreAudioReader : IAudioReader, IAudioEvidenceSampler
    {
        private readonly AudioNative.IMMDeviceEnumerator enumerator;
        private readonly Dictionary<string, Endpoint> endpoints = new Dictionary<string, Endpoint>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> sourceNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Action changed;
        private readonly Action sessionCreated;

        internal CoreAudioReader() : this(null) { }
        internal CoreAudioReader(Action changed) : this(changed, changed) { }
        internal CoreAudioReader(Action changed, Action sessionCreated)
        {
            this.changed = changed;
            this.sessionCreated = sessionCreated;
            enumerator = (AudioNative.IMMDeviceEnumerator)new AudioNative.MMDeviceEnumerator();
        }

        public AudioSnapshot Read()
        {
            AudioNative.IMMDeviceCollection devices = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var sources = new SourceCollection(AudioNative.ReadProcessPath);
            try
            {
                AudioNative.Check(enumerator.EnumAudioEndpoints(0, 1, out devices)); // render, active only
                uint count; AudioNative.Check(devices.GetCount(out count));
                if (count == 0) return AudioSnapshot.Unknown("当前没有可读取的音频输出设备");
                if (count > 128) throw new InvalidOperationException("Too many render endpoints");
                for (uint i = 0; i < count; i++)
                {
                    AudioNative.IMMDevice device = null;
                    try
                    {
                        AudioNative.Check(devices.Item(i, out device));
                        string id; AudioNative.Check(device.GetId(out id));
                        seen.Add(id);
                        Endpoint endpoint;
                        if (!endpoints.TryGetValue(id, out endpoint))
                        {
                            endpoint = new Endpoint(device, changed, sessionCreated);
                            endpoints.Add(id, endpoint);
                        }
                        endpoint.Collect(sources);
                    }
                    finally { AudioNative.Release(device); }
                }
                return sources.Build(sourceNames);
            }
            finally
            {
                AudioNative.Release(devices);
                // Do not retain devices that disappeared or inactive sessions on
                // removed endpoints. This cleanup remains on the audio thread.
                var gone = new List<string>();
                foreach (string id in endpoints.Keys) if (!seen.Contains(id)) gone.Add(id);
                foreach (string id in gone) { endpoints[id].Dispose(); endpoints.Remove(id); }
            }
        }

        public bool HasActiveSessions
        {
            get
            {
                foreach (Endpoint endpoint in endpoints.Values)
                    if (endpoint.HasActiveSessions) return true;
                return false;
            }
        }

        public AudioEvidenceSample SampleEvidence()
        {
            long started = MediaClock.Milliseconds();
            foreach (Endpoint endpoint in endpoints.Values)
            {
                AudioEvidenceSample sample = endpoint.SampleEvidence(started, true);
                if (sample.Change != AudioEvidenceSampleChange.Stable) return sample;
            }
            foreach (Endpoint endpoint in endpoints.Values)
            {
                AudioEvidenceSample sample = endpoint.SampleEvidence(started, false);
                if (sample.Change != AudioEvidenceSampleChange.Stable) return sample;
            }
            return new AudioEvidenceSample {
                Change = AudioEvidenceSampleChange.Stable, StartedMilliseconds = started };
        }

        public void Dispose()
        {
            foreach (Endpoint endpoint in endpoints.Values) endpoint.Dispose();
            endpoints.Clear(); AudioNative.Release(enumerator);
        }

        internal delegate string ProcessPathReader(uint pid, out long created);

        // Per-query collection: inaccessible identities never become whitelist candidates.
        internal sealed class SourceCollection
        {
            private readonly ProcessPathReader readPath;
            private readonly Dictionary<string, SourceBuilder> sources = new Dictionary<string, SourceBuilder>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, InactiveSourceBuilder> inactiveSources =
                new Dictionary<string, InactiveSourceBuilder>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<uint> unidentified = new HashSet<uint>();

            internal SourceCollection(ProcessPathReader readPath) { this.readPath = readPath; }

            internal void Add(uint pid, ref uint previousPid, ref long previousCreated,
                AudioPlaybackEvidence evidence)
            {
                Add(pid, ref previousPid, ref previousCreated, evidence, null, -1);
            }

            internal string Add(uint pid, ref uint previousPid, ref long previousCreated,
                AudioPlaybackEvidence evidence, AudioEvidenceVersion evidenceVersion, long evidenceRevision)
            {
                long created;
                string path;
                try { path = readPath(pid, out created); }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    // Only this process-identity access failure is partial. COM,
                    // device and other Win32 failures must still fail the query.
                    if (ex.NativeErrorCode != 5) throw;
                    unidentified.Add(pid);
                    return null;
                }
                if (previousCreated != 0 && (previousPid != pid || previousCreated != created))
                    throw new InvalidOperationException("Audio owner identity changed");
                previousCreated = created; previousPid = pid;
                SourceBuilder source;
                if (!sources.TryGetValue(path, out source))
                {
                    source = new SourceBuilder { Path = path, Evidence = evidence };
                    sources.Add(path, source);
                }
                else source.Evidence = AudioEvidenceRules.Combine(source.Evidence, evidence);
                if (evidence == AudioPlaybackEvidence.Silent && evidenceVersion != null)
                    source.SilentEvidence.Add(new AudioEvidenceAssertion(evidenceVersion, evidenceRevision));
                source.Pids.Add(checked((int)pid)); source.Count++;
                return path;
            }

            internal void AddInactive(string path, uint pid,
                AudioEvidenceVersion evidenceVersion, long evidenceRevision)
            {
                if (String.IsNullOrEmpty(path) || evidenceVersion == null) return;
                InactiveSourceBuilder inactive;
                if (!inactiveSources.TryGetValue(path, out inactive))
                {
                    inactive = new InactiveSourceBuilder { Path = path };
                    inactiveSources.Add(path, inactive);
                }
                inactive.Pids.Add(checked((int)pid));
                inactive.Assertions.Add(new AudioEvidenceAssertion(evidenceVersion, evidenceRevision));
            }

            internal AudioSnapshot Build(Dictionary<string, string> sourceNames)
            {
                var result = new List<AudioSource>();
                var silentEvidence = new List<AudioSilentSourceEvidence>();
                var inactiveEvidence = new List<AudioInactiveSourceEvidence>();
                foreach (SourceBuilder source in sources.Values)
                {
                    string name = ResolveName(sourceNames, source.Path);
                    AudioSource built = source.Build(name);
                    result.Add(built);
                    if (built.Evidence == AudioPlaybackEvidence.Silent && source.SilentEvidence.Count != 0)
                        silentEvidence.Add(new AudioSilentSourceEvidence(
                            built.ExePath, source.SilentEvidence.ToArray(), built));
                }
                foreach (InactiveSourceBuilder source in inactiveSources.Values)
                {
                    string name = ResolveName(sourceNames, source.Path);
                    inactiveEvidence.Add(new AudioInactiveSourceEvidence(
                        source.Path, source.Build(name), source.Assertions.ToArray()));
                }
                result.Sort(delegate(AudioSource a, AudioSource b) { return StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName); });
                return new AudioSnapshot { Known = true, Sources = result.ToArray(), SampleUtc = DateTime.UtcNow, SampleTicks = Stopwatch.GetTimestamp(), HasMonotonicSample = true,
                    UnidentifiedSourceCount = unidentified.Count,
                    SilentEvidenceBySource = silentEvidence.ToArray(),
                    InactiveEvidenceBySource = inactiveEvidence.ToArray(),
                    Warning = unidentified.Count == 0 ? null : "有 " + unidentified.Count + " 个正在活动的音频进程因访问被拒绝无法确认身份，来源列表不完整；这些来源不参与白名单匹配。" };
            }

            private static string ResolveName(Dictionary<string, string> sourceNames, string path)
            {
                string name;
                if (!sourceNames.TryGetValue(path, out name))
                {
                    name = AudioSourceNames.Read(path);
                    if (sourceNames.Count >= 128) sourceNames.Clear();
                    sourceNames[path] = name;
                }
                return name;
            }
        }

        private sealed class SourceBuilder
        {
            internal string Path;
            internal readonly HashSet<int> Pids = new HashSet<int>();
            internal int Count;
            internal AudioPlaybackEvidence Evidence;
            internal readonly List<AudioEvidenceAssertion> SilentEvidence = new List<AudioEvidenceAssertion>();
            internal AudioSource Build(string name)
            {
                var ids = new int[Pids.Count]; Pids.CopyTo(ids); Array.Sort(ids);
                return new AudioSource { ExePath = Path, DisplayName = name, SessionCount = Count,
                    ProcessIds = ids, Evidence = Evidence };
            }
        }

        private sealed class InactiveSourceBuilder
        {
            internal string Path;
            internal readonly HashSet<int> Pids = new HashSet<int>();
            internal readonly List<AudioEvidenceAssertion> Assertions = new List<AudioEvidenceAssertion>();
            internal AudioSource Build(string name)
            {
                var ids = new int[Pids.Count];
                Pids.CopyTo(ids);
                Array.Sort(ids);
                return new AudioSource {
                    ExePath = Path,
                    DisplayName = name,
                    SessionCount = Assertions.Count,
                    ProcessIds = ids,
                    Evidence = AudioPlaybackEvidence.Unconfirmed
                };
            }
        }

        private sealed class Session
        {
            internal string Id;
            internal AudioNative.IAudioSessionControl Control;
            internal AudioNative.IAudioMeterInformation Meter;
            internal AudioStateSink Events;
            internal long ProcessCreated;
            internal uint ProcessId;
            internal string LastExePath;
            internal readonly AudioEvidenceTracker Evidence = new AudioEvidenceTracker();
            internal readonly AudioEvidenceVersion EvidenceVersion = new AudioEvidenceVersion();
            private int stateChanged;
            internal bool SamplingEligible;
            internal void NoteStateChange()
            {
                EvidenceVersion.Invalidate();
                Interlocked.Exchange(ref stateChanged, 1);
            }
            internal void PrepareSampling(bool activeNonSystem, bool hasMeter)
            {
                bool changed = Interlocked.Exchange(ref stateChanged, 0) != 0;
                SamplingEligible = activeNonSystem && hasMeter;
                if (changed || !SamplingEligible) Evidence.Reset();
            }
            internal AudioEvidenceSample ObserveMeter(Func<long> clock)
            {
                AudioPlaybackEvidence previous = Evidence.Evidence;
                long started = clock();
                if (Interlocked.Exchange(ref stateChanged, 0) != 0)
                {
                    SamplingEligible = false;
                    Evidence.Reset();
                    return Transition(previous, started);
                }
                if (!SamplingEligible) return Stable(started);
                float peak = 0;
                int result = unchecked((int)0x80004005);
                try { if (Meter != null) result = Meter.GetPeakValue(out peak); }
                catch { result = unchecked((int)0x80004005); }
                long completed = clock();
                bool succeeded = result >= 0 && !Single.IsNaN(peak) && !Single.IsInfinity(peak) && peak >= 0;
                Evidence.Observe(succeeded, succeeded && peak > 0, started, completed);
                return Transition(previous, started);
            }
            private AudioEvidenceSample Transition(AudioPlaybackEvidence previous, long started)
            {
                AudioEvidenceSampleChange change = AudioEvidenceSampleChange.Stable;
                if (previous == AudioPlaybackEvidence.Silent && Evidence.Evidence != AudioPlaybackEvidence.Silent)
                {
                    EvidenceVersion.Invalidate();
                    change = AudioEvidenceSampleChange.SilenceEnded;
                }
                else if (previous != AudioPlaybackEvidence.Silent && Evidence.Evidence == AudioPlaybackEvidence.Silent)
                    change = AudioEvidenceSampleChange.SilenceStarted;
                return new AudioEvidenceSample { Change = change, StartedMilliseconds = started };
            }
            private static AudioEvidenceSample Stable(long started)
            {
                return new AudioEvidenceSample {
                    Change = AudioEvidenceSampleChange.Stable, StartedMilliseconds = started };
            }
            internal void Close()
            {
                EvidenceVersion.Retire();
                if (Events != null) Events.Stop();
                if (Control != null && Events != null) { try { Control.UnregisterAudioSessionNotification(Events); } catch { } }
                AudioNative.Release(Control); Control = null; Events = null; Meter = null;
            }
        }

        private sealed class Endpoint : IDisposable
        {
            private AudioNative.IAudioSessionManager2 manager;
            private SessionSink sink;
            private bool enumerated;
            private bool hasActiveSessions;
            private readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>(StringComparer.Ordinal);
            private readonly Action changed;
            private readonly Action sessionCreated;
            private readonly Func<long> clock;

            internal Endpoint(AudioNative.IMMDevice device, Action changed)
                : this(device, changed, changed, MediaClock.Milliseconds) { }
            internal Endpoint(AudioNative.IMMDevice device, Action changed, Func<long> clock)
                : this(device, changed, changed, clock) { }
            internal Endpoint(AudioNative.IMMDevice device, Action changed, Action sessionCreated)
                : this(device, changed, sessionCreated, MediaClock.Milliseconds) { }
            private Endpoint(AudioNative.IMMDevice device, Action changed, Action sessionCreated, Func<long> clock)
            {
                this.changed = changed;
                this.sessionCreated = sessionCreated;
                this.clock = clock;
                object activated = null;
                try
                {
                    Guid iid = typeof(AudioNative.IAudioSessionManager2).GUID;
                    AudioNative.Check(device.Activate(ref iid, 23, IntPtr.Zero, out activated));
                    manager = (AudioNative.IAudioSessionManager2)activated;
                    sink = new SessionSink(sessionCreated);
                    AudioNative.Check(manager.RegisterSessionNotification(sink));
                }
                catch
                {
                    if (sink != null) sink.Stop();
                    AudioNative.Release(activated); manager = null;
                    throw;
                }
            }

            internal void Collect(SourceCollection sources)
            {
                // GetSessionEnumerator creates controls for every session. Initialize
                // once after registration/GetCount, then maintain our private list
                // with the existing notifications. State polling still runs each read.
                if (!enumerated) { EnumerateInitialSessions(); enumerated = true; }
                PurgeExpired();
                CollectCurrentSessions(sources);
            }

            internal bool HasActiveSessions
            {
                get { return hasActiveSessions; }
            }

            internal AudioEvidenceSample SampleEvidence(long startedMilliseconds, bool silentSessions)
            {
                foreach (Session session in sessions.Values)
                {
                    bool silent = session.Evidence.Evidence == AudioPlaybackEvidence.Silent;
                    if (!session.SamplingEligible || silent != silentSessions)
                        continue;
                    AudioEvidenceSample sample = session.ObserveMeter(clock);
                    if (sample.Change != AudioEvidenceSampleChange.Stable) return sample;
                }
                return new AudioEvidenceSample {
                    Change = AudioEvidenceSampleChange.Stable,
                    StartedMilliseconds = startedMilliseconds };
            }

            private void EnumerateInitialSessions()
            {
                AudioNative.IAudioSessionEnumerator current = null;
                try
                {
                    // Register first, then GetCount: notifications supplement
                    // enumeration so newly created sessions are not lost.
                    AudioNative.Check(manager.GetSessionEnumerator(out current));
                    int count; AudioNative.Check(current.GetCount(out count));
                    if (count < 0 || count > 1024) throw new InvalidOperationException("Too many audio sessions");
                    for (int i = 0; i < count; i++)
                    {
                        AudioNative.IAudioSessionControl control;
                        AudioNative.Check(current.GetSession(i, out control));
                        Add(control);
                    }
                }
                finally { AudioNative.Release(current); }
            }

            private void CollectCurrentSessions(SourceCollection sources)
            {
                hasActiveSessions = false;
                IntPtr[] pending = sink.Drain();
                try
                {
                    for (int i = 0; i < pending.Length; i++)
                    {
                        AudioNative.IAudioSessionControl control = null;
                        try { control = (AudioNative.IAudioSessionControl)Marshal.GetObjectForIUnknown(pending[i]); }
                        finally { Marshal.Release(pending[i]); pending[i] = IntPtr.Zero; }
                        Add(control);
                    }
                }
                finally { foreach (IntPtr token in pending) if (token != IntPtr.Zero) Marshal.Release(token); }
                if (sink.TakeFailure()) throw new InvalidOperationException("Audio notification overflow");
                foreach (Session session in sessions.Values)
                {
                    long evidenceRevision = session.EvidenceVersion.Revision;
                    int state; AudioNative.Check(session.Control.GetState(out state));
                    if (state != 1)
                    {
                        session.PrepareSampling(false, false);
                        sources.AddInactive(session.LastExePath, session.ProcessId,
                            session.EvidenceVersion, evidenceRevision);
                        continue;
                    }
                    var extended = (AudioNative.IAudioSessionControl2)session.Control;
                    int system = extended.IsSystemSoundsSession();
                    AudioNative.Check(system);
                    if (system == 0)
                    {
                        session.PrepareSampling(false, false);
                        continue;
                    }
                    session.PrepareSampling(true, session.Meter != null);
                    if (session.Meter != null) hasActiveSessions = true;
                    uint pid; int ownerResult = extended.GetProcessId(out pid); AudioNative.Check(ownerResult);
                    if (ownerResult == 0x0889000D) throw new InvalidOperationException("Shared audio session owner is not unique");
                    if (session.Meter != null &&
                        session.ObserveMeter(clock).Change == AudioEvidenceSampleChange.SilenceEnded &&
                        changed != null) changed();
                    session.LastExePath = sources.Add(pid, ref session.ProcessId, ref session.ProcessCreated,
                        session.Evidence.Evidence, session.EvidenceVersion, evidenceRevision);
                }
            }

            private void Add(AudioNative.IAudioSessionControl control)
            {
                bool retained = false;
                AudioStateSink events = null;
                bool registered = false;
                try
                {
                    var extended = (AudioNative.IAudioSessionControl2)control;
                    string id; AudioNative.Check(extended.GetSessionInstanceIdentifier(out id));
                    if (String.IsNullOrEmpty(id)) throw new InvalidOperationException("Missing session identity");
                    if (!sessions.ContainsKey(id))
                    {
                        if (sessions.Count >= 1024) throw new InvalidOperationException("Audio session limit");
                        AudioNative.IAudioMeterInformation meter = null;
                        try { meter = (AudioNative.IAudioMeterInformation)control; } catch { }
                        Session session = new Session { Id = id, Control = control, Meter = meter };
                        events = new AudioStateSink(changed, session.NoteStateChange);
                        session.Events = events;
                        AudioNative.Check(control.RegisterAudioSessionNotification(events)); registered = true;
                        sessions.Add(id, session); retained = true;
                    }
                }
                finally
                {
                    if (!retained)
                    {
                        if (events != null) events.Stop();
                        if (registered) { try { control.UnregisterAudioSessionNotification(events); } catch { } }
                        AudioNative.Release(control);
                    }
                }
            }

            private void PurgeExpired()
            {
                var expired = new List<string>();
                foreach (var entry in sessions)
                {
                    int state; int hr = entry.Value.Control.GetState(out state);
                    // A failed read is uncertainty, not evidence of expiry. Let the
                    // monitor fail closed and recreate its reader/list on this path.
                    AudioNative.Check(hr);
                    if (state == 2) expired.Add(entry.Key);
                }
                foreach (string id in expired) { sessions[id].Close(); sessions.Remove(id); }
            }

            public void Dispose()
            {
                if (sink != null) sink.Stop();
                if (manager != null && sink != null) { try { manager.UnregisterSessionNotification(sink); } catch { } }
                foreach (Session session in sessions.Values) session.Close();
                sessions.Clear(); AudioNative.Release(manager); manager = null; sink = null;
            }
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        private sealed class SessionSink : AudioNative.IAudioSessionNotification
        {
            private readonly object gate = new object();
            private readonly Queue<IntPtr> tokens = new Queue<IntPtr>();
            private bool stopped, failed;
            private readonly Action changed;
            internal SessionSink(Action changed) { this.changed = changed; }
            public int OnSessionCreated(AudioNative.IAudioSessionControl control)
            {
                IntPtr token = IntPtr.Zero;
                bool notify = false;
                try
                {
                    token = Marshal.GetIUnknownForObject(control); // explicit ownership across callback lifetime
                    lock (gate)
                    {
                        if (!stopped && tokens.Count < 256) { tokens.Enqueue(token); token = IntPtr.Zero; notify = true; }
                        else if (!stopped) { failed = true; notify = true; }
                    }
                }
                catch
                {
                    lock (gate) { if (!stopped) { failed = true; notify = true; } }
                }
                finally { if (token != IntPtr.Zero) Marshal.Release(token); }
                try { if (notify && changed != null) changed(); } catch { }
                return 0;
            }
            internal IntPtr[] Drain()
            { lock (gate) { IntPtr[] result = tokens.ToArray(); tokens.Clear(); return result; } }
            internal bool TakeFailure()
            { lock (gate) { bool value = failed; failed = false; return value; } }
            internal void Stop()
            {
                IntPtr[] pending;
                lock (gate) { stopped = true; pending = tokens.ToArray(); tokens.Clear(); }
                foreach (IntPtr token in pending) Marshal.Release(token);
            }
        }
    }

    internal static class AudioNative
    {
        internal static void Check(int result) { if (result < 0) Marshal.ThrowExceptionForHR(result); }
        internal static void Release(object value)
        { if (value != null && Marshal.IsComObject(value)) { try { Marshal.ReleaseComObject(value); } catch { } } }

        internal static string ReadProcessPath(uint pid, out long created)
        {
            created = 0;
            if (pid == 0 || pid > Int32.MaxValue) throw new InvalidOperationException("Unidentified audio owner");
            IntPtr process = OpenProcess(0x1000, false, pid);
            if (process == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var path = new StringBuilder(32768); int length = path.Capacity;
                if (!QueryFullProcessImageName(process, 0, path, ref length))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                long exited, kernel, user;
                if (!GetProcessTimes(process, out created, out exited, out kernel, out user))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                string normalized = ExeIdentity.Normalize(path.ToString());
                if (normalized == null) throw new InvalidOperationException("Invalid audio owner path");
                return normalized;
            }
            finally { CloseHandle(process); }
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        internal class MMDeviceEnumerator { }
        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out IMMDeviceCollection devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr callback);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr callback);
        }
        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int Item(uint index, out IMMDevice device);
        }
        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object value);
            [PreserveSig] int OpenPropertyStore(uint access, out IntPtr properties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetState(out uint state);
        }
        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(ref Guid guid, uint flags, out IAudioSessionControl control);
            [PreserveSig] int GetSimpleAudioVolume(ref Guid guid, uint flags, out IntPtr volume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator enumerator);
            [PreserveSig] int RegisterSessionNotification(IAudioSessionNotification notification);
            [PreserveSig] int UnregisterSessionNotification(IAudioSessionNotification notification);
            [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr notification);
            [PreserveSig] int UnregisterDuckNotification(IntPtr notification);
        }
        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int index, out IAudioSessionControl session);
        }
        [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionControl
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid context);
            [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid context);
            [PreserveSig] int GetGroupingParam(out Guid value);
            [PreserveSig] int SetGroupingParam(ref Guid value, ref Guid context);
            [PreserveSig] int RegisterAudioSessionNotification(IAudioSessionEvents notification);
            [PreserveSig] int UnregisterAudioSessionNotification(IAudioSessionEvents notification);
        }
        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid context);
            [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid context);
            [PreserveSig] int GetGroupingParam(out Guid value);
            [PreserveSig] int SetGroupingParam(ref Guid value, ref Guid context);
            [PreserveSig] int RegisterAudioSessionNotification(IAudioSessionEvents notification);
            [PreserveSig] int UnregisterAudioSessionNotification(IAudioSessionEvents notification);
            [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetProcessId(out uint pid);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
        }
        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioMeterInformation
        {
            [PreserveSig] int GetPeakValue(out float peak);
            [PreserveSig] int GetMeteringChannelCount(out uint channelCount);
            [PreserveSig] int GetChannelsPeakValues(uint channelCount, [Out] float[] peakValues);
            [PreserveSig] int QueryHardwareSupport(out uint hardwareSupportMask);
        }
        [ComVisible(true), Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionNotification
        {
            [PreserveSig] int OnSessionCreated(IAudioSessionControl control);
        }
        [ComVisible(true), Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionEvents
        {
            [PreserveSig] int OnDisplayNameChanged([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr context);
            [PreserveSig] int OnIconPathChanged([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr context);
            [PreserveSig] int OnSimpleVolumeChanged(float volume, [MarshalAs(UnmanagedType.Bool)] bool muted, IntPtr context);
            [PreserveSig] int OnChannelVolumeChanged(uint count, IntPtr volumes, uint changedChannel, IntPtr context);
            [PreserveSig] int OnGroupingParamChanged(IntPtr grouping, IntPtr context);
            [PreserveSig] int OnStateChanged(int state);
            [PreserveSig] int OnSessionDisconnected(int reason);
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class AudioStateSink : AudioNative.IAudioSessionEvents
    {
        private readonly object gate = new object();
        private readonly Action changed;
        private readonly Action stateChanged;
        private int stopped;
        internal AudioStateSink(Action changed) : this(changed, null) { }
        internal AudioStateSink(Action changed, Action stateChanged)
        {
            this.changed = changed;
            this.stateChanged = stateChanged;
        }
        internal void Stop() { lock (gate) { Interlocked.Exchange(ref stopped, 1); } }
        private void MarkStateChanged()
        {
            lock (gate)
            {
                if (Interlocked.CompareExchange(ref stopped, 0, 0) != 0) return;
                try { if (stateChanged != null) stateChanged(); }
                catch { }
            }
        }
        private int Wake()
        { if (Interlocked.CompareExchange(ref stopped, 0, 0) == 0) { try { if (changed != null) changed(); } catch { } } return 0; }
        public int OnDisplayNameChanged(string name, IntPtr context) { return 0; }
        public int OnIconPathChanged(string path, IntPtr context) { return 0; }
        public int OnSimpleVolumeChanged(float volume, bool muted, IntPtr context) { return 0; }
        public int OnChannelVolumeChanged(uint count, IntPtr volumes, uint channel, IntPtr context) { return 0; }
        public int OnGroupingParamChanged(IntPtr grouping, IntPtr context) { return 0; }
        public int OnStateChanged(int state) { MarkStateChanged(); return Wake(); }
        public int OnSessionDisconnected(int reason) { MarkStateChanged(); return Wake(); }
    }
}
