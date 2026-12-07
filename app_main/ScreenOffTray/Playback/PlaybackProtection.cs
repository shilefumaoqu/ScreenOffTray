using System;

namespace ScreenOffTray.Playback
{
    // Read-only classification. Never advances the one authoritative countdown.
    internal static class PlaybackProtection
    {
        internal static PlaybackProtectionState Classify(AudioSnapshot audio, PlaybackOptions options,
            uint physicalIdle, bool manualPaused)
        {
            if (manualPaused) return new PlaybackProtectionState(AutoOffPauseReason.UserPause, false, null);
            if (options == null || !options.WhitelistKnown)
                return new PlaybackProtectionState(AutoOffPauseReason.PlaybackSettingsUnknown, false, null);
            if (audio == null || !audio.Known)
                return new PlaybackProtectionState(AutoOffPauseReason.AudioUnknown, false, null);
            string[] paths = options.WhitelistPaths;
            if (paths == null || paths.Length == 0) return default(PlaybackProtectionState);

            int minutes = options.PlaybackLimitMinutes;
            if (minutes < 1 || minutes > 1440) minutes = 60;
            bool limit = options.PlaybackLimitEnabled && physicalIdle >= (uint)minutes * 60000U;
            AudioSource selected = null;
            bool selectedIsPending = false;
            foreach (AudioSource source in audio.Sources ?? new AudioSource[0])
            {
                if (source == null) continue;
                string path = ExeIdentity.Normalize(source.ExePath);
                if (path == null || !Array.Exists(paths, allowed =>
                    String.Equals(path, allowed, StringComparison.OrdinalIgnoreCase))) continue;

                bool pending = source.Evidence == AudioPlaybackEvidence.Unconfirmed && audio.IsTransientRecheck(source);
                if (selected == null || source.Evidence == AudioPlaybackEvidence.Signal || (selectedIsPending && !pending))
                {
                    selected = source;
                    selectedIsPending = pending;
                }
                if (source.Evidence == AudioPlaybackEvidence.Signal) break;
            }
            if (selected != null)
                return new PlaybackProtectionState(limit ? AutoOffPauseReason.None : AutoOffPauseReason.Playback,
                    limit, selected.DisplayName, selected.Evidence != AudioPlaybackEvidence.Signal, !limit && selectedIsPending);
            if (audio.IsRecheckingSessions && !limit)
                return new PlaybackProtectionState(AutoOffPauseReason.Playback, false, null,
                    playbackUnconfirmed: true, recheckingAudio: true);
            return default(PlaybackProtectionState);
        }

        // The session consults this at both automatic boundaries; a missing or
        // failed callback cannot silently turn an automatic request into manual.
        internal static PlaybackProtectionState Read(Func<PlaybackProtectionState> read)
        {
            try { if (read != null) return read(); }
            catch (Exception) { }
            return new PlaybackProtectionState(AutoOffPauseReason.AudioUnknown, false, null);
        }
    }
}
