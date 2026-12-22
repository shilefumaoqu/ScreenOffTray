using System;
using System.Collections.Generic;

namespace ScreenOffTray.Playback
{
    internal enum MediaSessionPlayback { Unknown, Playing, Paused, Other }

    internal sealed class MediaSessionStatus
    {
        public string SourceAppId { get; set; }
        public MediaSessionPlayback State { get; set; }
    }

    internal sealed class MediaStateSnapshot
    {
        public bool Known { get; set; }
        public long ObservedMilliseconds { get; set; }
        public MediaSessionStatus[] Sessions { get; set; }
    }

    internal interface IMediaSourceResolver
    {
        bool TryResolve(AudioSource source, out string appId);
    }

    // Media uncertainty falls back to meter evidence; an unconfirmed source remains protected.
    internal static class MediaPauseFilter
    {
        internal static bool IsFresh(MediaStateSnapshot media, long nowMilliseconds)
        {
            return media != null && media.Known && media.ObservedMilliseconds <= nowMilliseconds &&
                unchecked((ulong)nowMilliseconds - (ulong)media.ObservedMilliseconds) <= 2000UL;
        }

        public static AudioSnapshot Apply(AudioSnapshot audio, MediaStateSnapshot media,
            IMediaSourceResolver resolver, long nowMilliseconds)
        {
            return ApplyWithResolverFactory(audio, media, resolver == null ? (Func<IMediaSourceResolver>)null : () => resolver,
                nowMilliseconds);
        }

        internal static bool NeedsMediaState(AudioSnapshot audio)
        {
            if (audio == null || !audio.Known || audio.Sources == null) return false;
            foreach (AudioSource source in audio.Sources)
                if (source != null && source.Evidence == AudioPlaybackEvidence.Unconfirmed) return true;
            return false;
        }

        internal static AudioSnapshot ApplyWithResolverFactory(AudioSnapshot audio, MediaStateSnapshot media,
            Func<IMediaSourceResolver> createResolver, long nowMilliseconds)
        {
            if (audio == null || !audio.Known || audio.Sources == null || audio.Sources.Length == 0)
                return audio;

            HashSet<string> playingIds = null;
            if (createResolver != null && IsFresh(media, nowMilliseconds) && media.Sessions != null && NeedsMediaState(audio))
            {
                foreach (MediaSessionStatus session in media.Sessions)
                {
                    // An unassigned session could belong to any source; do not use a partial mapping.
                    if (session == null || String.IsNullOrWhiteSpace(session.SourceAppId))
                    {
                        playingIds = null;
                        break;
                    }
                    if (session.State != MediaSessionPlayback.Playing) continue;
                    if (playingIds == null) playingIds = new HashSet<string>(StringComparer.Ordinal);
                    playingIds.Add(session.SourceAppId);
                }
            }

            IMediaSourceResolver resolver = null;
            if (playingIds != null)
            {
                try { resolver = createResolver(); }
                catch { } // Resolver setup failure leaves the original audio evidence in place.
            }
            string[] ids = null;
            HashSet<string> ambiguous = null;
            if (resolver != null)
            {
                ids = new string[audio.Sources.Length];
                ambiguous = new HashSet<string>(StringComparer.Ordinal);
                Dictionary<string, string> paths = new Dictionary<string, string>(StringComparer.Ordinal);
                var windowsResolver = resolver as WindowsMediaSourceResolver;
                for (int i = 0; i < audio.Sources.Length; i++)
                {
                    AudioSource source = audio.Sources[i];
                    if (source == null) continue;
                    string id;
                    try
                    {
                        bool resolved = windowsResolver == null ? resolver.TryResolve(source, out id) :
                            windowsResolver.TryResolveForPlayingIds(source, playingIds, out id);
                        if (!resolved || String.IsNullOrWhiteSpace(id)) continue;
                    }
                    catch (Exception)
                    {
                        // Identity lookup failure must not erase this source or other audio evidence.
                        continue;
                    }
                    ids[i] = id;
                    if (String.IsNullOrWhiteSpace(source.ExePath)) ambiguous.Add(id);
                    string previousPath;
                    if (paths.TryGetValue(id, out previousPath))
                    {
                        // Windows executable paths are case insensitive; AppIDs deliberately are not.
                        if (!String.Equals(previousPath, source.ExePath, StringComparison.OrdinalIgnoreCase))
                            ambiguous.Add(id);
                    }
                    else paths.Add(id, source.ExePath);
                }
            }

            if (ids == null && !Array.Exists(audio.Sources,
                source => source != null && source.Evidence == AudioPlaybackEvidence.Silent)) return audio;

            List<AudioSource> kept = new List<AudioSource>(audio.Sources.Length);
            List<AudioSource> withoutSilence = new List<AudioSource>(audio.Sources.Length);
            bool changed = false;
            for (int i = 0; i < audio.Sources.Length; i++)
            {
                AudioSource source = audio.Sources[i];
                if (source == null)
                {
                    kept.Add(null);
                    withoutSilence.Add(null);
                    continue;
                }

                AudioPlaybackEvidence evidence = source.Evidence;
                if (evidence == AudioPlaybackEvidence.Unconfirmed && ids != null && ids[i] != null &&
                    !ambiguous.Contains(ids[i]) && playingIds.Contains(ids[i]))
                    evidence = AudioPlaybackEvidence.MediaPlaying;

                if (evidence == AudioPlaybackEvidence.Silent)
                {
                    changed = true;
                    withoutSilence.Add(CopyWithEvidence(source, AudioPlaybackEvidence.Unconfirmed));
                    continue;
                }

                if (evidence != source.Evidence)
                {
                    source = CopyWithEvidence(source, evidence);
                    changed = true;
                }
                kept.Add(source);
                withoutSilence.Add(source);
            }
            if (!changed) return audio;
            AudioSnapshot result = audio.WithSources(kept.ToArray());
            if (withoutSilence.Count != kept.Count)
                result.SilenceFallback = audio.WithSources(withoutSilence.ToArray());
            return result;
        }

        private static AudioSource CopyWithEvidence(AudioSource source, AudioPlaybackEvidence evidence)
        {
            return new AudioSource
            {
                ExePath = source.ExePath,
                DisplayName = source.DisplayName,
                SessionCount = source.SessionCount,
                ProcessIds = source.ProcessIds == null ? null : (int[])source.ProcessIds.Clone(),
                Evidence = evidence
            };
        }
    }
}
