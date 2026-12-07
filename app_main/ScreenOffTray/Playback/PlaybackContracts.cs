using System;
using System.IO;
using System.Threading;

namespace ScreenOffTray.Playback
{
    internal enum AudioPlaybackEvidence
    {
        Unconfirmed,
        Signal,
        MediaPlaying,
        Silent
    }

    internal sealed class AudioSource
    {
        public string ExePath { get; set; }
        public string DisplayName { get; set; }
        public int SessionCount { get; set; }
        public int[] ProcessIds { get; set; }
        public AudioPlaybackEvidence Evidence { get; set; }
        // Per-source marker for a new-session notification that still needs
        // the worker's authoritative reread. Known invalidated sources stay false.
        internal bool IsTransientRecheck { get; set; }
        internal bool IsLocallyInvalidated { get; set; }
    }

    internal sealed class AudioEvidenceVersion
    {
        private long revision;
        private int retired;
        internal long Revision { get { return Interlocked.Read(ref revision); } }
        internal bool IsRetired { get { return Interlocked.CompareExchange(ref retired, 0, 0) != 0; } }
        internal void Invalidate() { Interlocked.Increment(ref revision); }
        internal void Retire()
        {
            Interlocked.Exchange(ref retired, 1);
            Invalidate();
        }
    }

    internal sealed class AudioEvidenceAssertion
    {
        internal readonly AudioEvidenceVersion Version;
        internal readonly long Revision;
        internal AudioEvidenceAssertion(AudioEvidenceVersion version, long revision)
        {
            Version = version;
            Revision = revision;
        }
        internal bool IsCurrent { get { return Version != null && Version.Revision == Revision; } }
        internal bool IsRetired { get { return Version == null || Version.IsRetired; } }
    }

    internal sealed class AudioSilentSourceEvidence
    {
        internal readonly string ExePath;
        internal readonly AudioEvidenceAssertion[] Assertions;
        internal readonly AudioSource Source;
        internal AudioSilentSourceEvidence(string exePath, AudioEvidenceAssertion[] assertions,
            AudioSource source = null)
        {
            ExePath = exePath;
            Assertions = assertions ?? new AudioEvidenceAssertion[0];
            Source = source;
        }
        internal bool IsCurrent
        {
            get
            {
                foreach (AudioEvidenceAssertion assertion in Assertions)
                    if (assertion == null || !assertion.IsCurrent) return false;
                return Assertions.Length != 0;
            }
        }
        internal bool IsRetired
        {
            get
            {
                if (Assertions.Length == 0) return false;
                foreach (AudioEvidenceAssertion assertion in Assertions)
                    if (assertion != null && !assertion.IsRetired) return false;
                return true;
            }
        }
    }

    internal sealed class AudioInactiveSourceEvidence
    {
        internal readonly string ExePath;
        internal readonly AudioSource Source;
        internal readonly AudioEvidenceAssertion[] Assertions;
        internal AudioInactiveSourceEvidence(string exePath, AudioSource source,
            AudioEvidenceAssertion[] assertions)
        {
            ExePath = exePath;
            Source = source;
            Assertions = assertions ?? new AudioEvidenceAssertion[0];
        }
        internal bool IsCurrent
        {
            get
            {
                foreach (AudioEvidenceAssertion assertion in Assertions)
                    if (assertion == null || !assertion.IsCurrent) return false;
                return Assertions.Length != 0;
            }
        }
        internal bool IsRetired
        {
            get
            {
                if (Assertions.Length == 0) return false;
                foreach (AudioEvidenceAssertion assertion in Assertions)
                    if (assertion != null && !assertion.IsRetired) return false;
                return true;
            }
        }
    }

    internal sealed class AudioSnapshot
    {
        public bool Known { get; set; }
        internal AudioSnapshot SilenceFallback { get; set; }
        internal bool SuppressedBySilence { get { return SilenceFallback != null; } }
        internal AudioSilentSourceEvidence[] SilentEvidenceBySource { get; set; }
        internal AudioInactiveSourceEvidence[] InactiveEvidenceBySource { get; set; }
        // Only an unattributed notification whose fresh fallback is waiting for
        // the worker's authoritative session reread sets this flag. It is not
        // used for ordinary read failures, timeouts, device errors or settled
        // unconfirmed sources.
        internal bool IsRecheckingSessions { get; set; }
        // Sources already known to be protected keep their own evidence during
        // an unattributed notification.
        internal bool IsTransientRecheck(AudioSource source)
        {
            return source != null && source.IsTransientRecheck;
        }
        public string Error { get; set; }
        public int UnidentifiedSourceCount { get; set; }
        public string Warning { get; set; }
        public AudioSource[] Sources { get; set; }
        public DateTime SampleUtc { get; set; }
        internal long SampleTicks;
        internal bool HasMonotonicSample;

        internal AudioSnapshot WithSources(AudioSource[] sources)
        {
            var copy = (AudioSnapshot)MemberwiseClone();
            copy.Sources = sources;
            copy.SilenceFallback = null;
            return copy;
        }

        internal static AudioSnapshot Unknown(string error)
        {
            return new AudioSnapshot { Known = false, Error = error,
                Sources = new AudioSource[0], SampleUtc = DateTime.UtcNow, SampleTicks = System.Diagnostics.Stopwatch.GetTimestamp(), HasMonotonicSample = true };
        }
    }

    internal interface IAudioMonitor : IDisposable
    {
        AudioSnapshot Latest { get; }
        bool IsReading { get; }
        void RequestRefresh();
    }

    internal sealed class PlaybackOptions
    {
        internal bool WhitelistKnown = true;
        internal bool PlaybackLimitEnabled = true;
        internal int PlaybackLimitMinutes = 60;
        internal string[] WhitelistPaths = new string[0];

        internal PlaybackOptions Copy()
        {
            return new PlaybackOptions { PlaybackLimitEnabled = PlaybackLimitEnabled,
                WhitelistKnown = WhitelistKnown,
                PlaybackLimitMinutes = PlaybackLimitMinutes,
                WhitelistPaths = WhitelistPaths == null ? new string[0] : (string[])WhitelistPaths.Clone() };
        }
    }

    internal sealed class PlaybackPanelState
    {
        internal AudioSnapshot Audio;
        internal AutoOffTimingResult Timing;
        internal uint PhysicalIdleMilliseconds;
        internal PlaybackOptions AppliedOptions;
        internal string SettingsWarning;
    }

    internal static class ExeIdentity
    {
        internal static string Normalize(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) ||
                !String.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)) return null;
            try { return Path.GetFullPath(path); }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }
    }
}
