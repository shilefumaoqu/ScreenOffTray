using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScreenOffTray.Playback;

namespace ScreenOffTray.Tests
{
    // Fake COM contracts only: no MMDeviceEnumerator, sound, user input or display.
    internal static class AudioSessionLifetimeTests
    {
        private static int checks;
        private static void Check(bool value,string message){if(!value)throw new Exception(message);checks++;Console.WriteLine("PASS "+message);}
        [MTAThread] private static int Main()
        {
            try {
                var first=new Control("initial",0);var manager=new Manager(first);int notifications=0;
                using(var endpoint=new Endpoint(manager,()=>notifications++)) {
                    Check(endpoint.Read().Sources.Length==0,"inactive session does not protect playback");
                    for(int i=0;i<12;i++)endpoint.Read();
                    Check(manager.Enumerations==1 && manager.Counts==1,"existing list initialized once with notification-enabling GetCount");
                    Check(first.StateReads>=13,"session state still polled on every read");
                    first.State=1;first.NotifyState();
                    Check(notifications==1 && endpoint.Read().Sources[0].SessionCount==1,"inactive-to-playing uses existing state notification without re-enumeration");
                    var next=new Control("new",1);manager.Announce(next);
                    Check(endpoint.Read().Sources[0].SessionCount==2 && manager.Enumerations==1,"new session notification extends the authoritative list");
                    manager.Announce(next);endpoint.Read();
                    Check(next.Registers==1,"duplicate notification does not duplicate retained control or event subscription");
                    first.State=2;
                    Check(endpoint.Read().Sources[0].SessionCount==1 && first.Unregisters==1,"expired control removed and notification unregistered");
                    next.FailState=true;
                    bool failed=false;try{endpoint.Read();}catch(COMException){failed=true;}
                    Check(failed,"state query failure propagates instead of becoming known-empty playback");
                    next.FailState=false;
                }
                Check(manager.Unregisters==1,"manager notification unregistered on close");
                using(var endpoint=new Endpoint(manager=new Manager(new Control("race-initial",1)),()=>{})) {
                    manager.OnCount=()=>manager.Announce(new Control("raced-notification",1));
                    Check(endpoint.Read().Sources[0].SessionCount==2,"notification racing initial enumeration is retained");
                }
                using(var endpoint=new Endpoint(manager=new Manager(new Control("retry",1)),()=>{})) {
                    manager.FailCount=true;bool failed=false;try{endpoint.Read();}catch(COMException){failed=true;}
                    Check(failed,"failed initial enumeration is not published as success");
                    manager.FailCount=false;
                    Check(endpoint.Read().Sources.Length==1 && manager.Enumerations==2,"failed initialization does not latch the initialized flag");
                }
                using(var endpoint=new Endpoint(manager=new Manager(new Control("overflow",1)),()=>{})) {
                    endpoint.Read();var duplicate=manager.Items[0];
                    for(int i=0;i<257;i++)manager.Announce(duplicate);
                    bool failed=false;try{endpoint.Read();}catch(InvalidOperationException){failed=true;}
                    Check(failed,"notification overflow fails closed for monitor recreation");
                }
                Check(manager.Unregisters==1,"overflow cleanup unregisters manager");
                EvidenceWindowChecks();
                SessionSamplingEligibilityChecks();
                MediaEvidenceChecks();
                MediaWorkGatingChecks();
                PendingMediaCompletionChecks(true);
                PendingMediaCompletionChecks(false);
                MediaIdentityGatingChecks();
                MediaImagePathBufferChecks();
                PauseAwareFreshnessChecks();
                GroupedSessionEvidenceChecks();
                AudioMonitorEvidenceRefreshChecks();
                SilenceLeaseChecks();
                SessionScopedSilenceChecks();
                LeaseBeforeSelectiveChecks();
                ExpiredLeaseRetainsResumedInactiveSource();
                EpochPairRaceChecks();
                SamplingVersionCaptureChecks();
                StoppedSessionCallbackChecks();
                KnownNotificationDuringReadChecks();
                CoreNotificationEpochChecks();
                NewSessionBeforeReadChecks(true);
                NewSessionBeforeReadChecks(false);
                RegularNotificationStaysKnown();
                SilenceEndedEpochChecks();
                ConcurrentSignalProtectionChecks();
                RecentlyInactiveRecoveryChecks();
                CleanReadDropsDepartedSignalChecks();
                GlobalFailureBeforeLocalRecoveryChecks();
                SettledSnapshotMarkerChecks();
                InactiveCleanReadChecks();
                SamePathInactiveDoesNotMaskActiveSilenceChecks();
                VisibleUnconfirmedNotificationChecks();
                VisibleUnconfirmedDuringInterruptedReadChecks();
                Console.WriteLine("RESULT "+checks+" fake-contract checks; no real audio, input, display or settings");return 0;
            }catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        }

        private static void EvidenceWindowChecks()
        {
            var shortZero=new AudioEvidenceTracker();AudioPlaybackEvidence evidence=AudioPlaybackEvidence.Unconfirmed;
            for(int now=0;now<AudioEvidenceTracker.SilentAfterMilliseconds;now+=250)
                evidence=Observe(shortZero,true,false,now);
            Check(evidence==AudioPlaybackEvidence.Unconfirmed,"short zero samples remain unconfirmed");
            Check(Observe(shortZero,true,false,5000)==AudioPlaybackEvidence.Silent,
                "five seconds of consecutive successful zero samples becomes silent");
            Check(Observe(shortZero,true,true,5250)==AudioPlaybackEvidence.Signal,
                "sound immediately replaces confirmed silence");
            Check(Observe(shortZero,false,false,5500)==AudioPlaybackEvidence.Unconfirmed,
                "sampling failure clears silence evidence");
            Check(Observe(shortZero,true,false,10000)==AudioPlaybackEvidence.Unconfirmed,
                "a long sampling gap starts a new unconfirmed zero window");

            var heldSignal=new AudioEvidenceTracker();
            Check(Observe(heldSignal,true,true,0)==AudioPlaybackEvidence.Signal,
                "positive peak starts signal evidence");
            evidence=AudioPlaybackEvidence.Unconfirmed;
            for(int now=250;now<5250;now+=250)
                evidence=Observe(heldSignal,true,false,now);
            Check(evidence==AudioPlaybackEvidence.Signal,
                "signal survives transient zero crossings until silence is sustained");
            Check(Observe(heldSignal,true,false,5250)==AudioPlaybackEvidence.Silent,
                "signal becomes silent only after five continuous zero seconds");

            var gap=new AudioEvidenceTracker();
            Observe(gap,true,false,0);
            Check(Observe(gap,true,false,5000)==AudioPlaybackEvidence.Unconfirmed,
                "two zeros across a long gap cannot manufacture five seconds of silence");

            var signalThenGap=new AudioEvidenceTracker();
            Observe(signalThenGap,true,true,0);
            Check(Observe(signalThenGap,true,false,2000)==AudioPlaybackEvidence.Unconfirmed,
                "a sampling gap downgrades signal evidence instead of completing silence");

            var failed=new AudioEvidenceTracker();
            for(int now=0;now<4750;now+=250)Observe(failed,true,false,now);
            Check(Observe(failed,false,false,5000)==AudioPlaybackEvidence.Unconfirmed,
                "failed sampling does not complete the silence window");
            evidence=AudioPlaybackEvidence.Unconfirmed;
            for(int now=5250;now<=6000;now+=250)
                evidence=Observe(failed,true,false,now);
            Check(evidence==AudioPlaybackEvidence.Unconfirmed,
                "zero evidence restarts after a sampling failure");

            var slow=new AudioEvidenceTracker();
            for(int now=0;now<4750;now+=250)Observe(slow,true,false,now);
            Check(slow.Observe(true,false,5000,6101)==AudioPlaybackEvidence.Unconfirmed,
                "a slow meter call cannot complete the silence window");

            var slowGap = new AudioEvidenceTracker();
            for (int now = 0; now <= 4750; now += 250) Observe(slowGap, true, false, now);
            Check(slowGap.Observe(true, false, 5000, 5800) == AudioPlaybackEvidence.Unconfirmed,
                "a result arriving more than one second after the prior sample resets the silence window");
        }

        private static AudioPlaybackEvidence Observe(AudioEvidenceTracker tracker,
            bool succeeded, bool signal, long nowMilliseconds)
        {
            return tracker.Observe(succeeded, signal, nowMilliseconds, nowMilliseconds);
        }

        private static void SessionSamplingEligibilityChecks()
        {
            var active=new MeterControl("active-meter",1);
            var clock=new ClockBox{Now=1000};
            using(var endpoint=new Endpoint(new Manager(active),()=>{},()=>clock.Now)){
                Check(endpoint.Read().Sources.Length==1 && active.MeterReads==1 && endpoint.HasActiveSessions,
                    "active non-system session with a meter enables fast evidence sampling");
                for(clock.Now=1250;clock.Now<=6000;clock.Now+=250)
                    endpoint.SampleEvidence(clock.Now);
                Check(endpoint.Evidence==AudioPlaybackEvidence.Silent,
                    "eligible meter samples can reach confirmed silence");
                long version = endpoint.SessionEvidenceVersion;
                active.State=0;active.NotifyState();
                Check(endpoint.SessionEvidenceVersion > version,
                    "a known session notification invalidates only that session's evidence version");
                int meterReads=active.MeterReads;
                clock.Now=6250;
                Check(endpoint.SampleEvidence(clock.Now).Change==AudioEvidenceSampleChange.SilenceEnded &&
                    endpoint.Evidence==AudioPlaybackEvidence.Unconfirmed && active.MeterReads==meterReads,
                    "a session state change invalidates the old zero window before the next full read");
                AudioSnapshot inactiveRead = endpoint.Read();
                Check(inactiveRead.Sources.Length == 0 &&
                    inactiveRead.InactiveEvidenceBySource != null &&
                    inactiveRead.InactiveEvidenceBySource.Length == 1 &&
                    inactiveRead.InactiveEvidenceBySource[0].IsCurrent,
                    "a clean inactive observation records the sampled version as negative evidence");
                active.State=1;
                active.NotifyState();
                Check(!inactiveRead.InactiveEvidenceBySource[0].IsCurrent,
                    "a later activity notification makes the retained inactive observation stale");
            }

            foreach (bool readFails in new[] { false, true })
            {
                var resumed = new MeterControl("full-read-meter", 1);
                var resumedClock = new ClockBox { Now = 1000 };
                int changes = 0;
                using (var endpoint = new Endpoint(new Manager(resumed), () => changes++, () => resumedClock.Now))
                {
                    endpoint.Read();
                    for (resumedClock.Now = 1250; resumedClock.Now <= 6000; resumedClock.Now += 250)
                        endpoint.SampleEvidence(resumedClock.Now);
                    Check(endpoint.Evidence == AudioPlaybackEvidence.Silent, "full-read fixture established confirmed silence");
                    int previousChanges = changes;
                    resumed.Peak = readFails ? 0 : 1;
                    resumed.Fail = readFails;
                    var resumedResult = endpoint.Read().Sources[0].Evidence;
                    Check(changes == previousChanges + 1 &&
                        resumedResult == (readFails ? AudioPlaybackEvidence.Unconfirmed : AudioPlaybackEvidence.Signal),
                        readFails ? "full enumeration revokes silence as soon as the meter fails" :
                            "full enumeration revokes silence as soon as a nonzero peak is read");
                }
            }

            var inactive=new MeterControl("inactive-meter",0);
            using(var endpoint=new Endpoint(new Manager(inactive),()=>{})){
                Check(endpoint.Read().Sources.Length==0 && inactive.MeterReads==0 && !endpoint.HasActiveSessions,
                    "inactive cached sessions neither protect playback nor enable fast sampling");
                endpoint.SampleEvidence(MediaClock.Milliseconds()+250);
                Check(inactive.MeterReads==0,"inactive sessions are skipped by fast sampling");
            }

            var system=new MeterControl("system-meter",1){SystemSounds=true};
            using(var endpoint=new Endpoint(new Manager(system),()=>{})){
                Check(endpoint.Read().Sources.Length==0 && system.MeterReads==0 && !endpoint.HasActiveSessions,
                    "system sounds neither protect playback nor enable fast sampling");
                endpoint.SampleEvidence(MediaClock.Milliseconds()+250);
                Check(system.MeterReads==0,"system sounds are skipped by fast sampling");
            }

            using(var endpoint=new Endpoint(new Manager(new Control("no-meter",1)),()=>{})){
                Check(endpoint.Read().Sources.Length==1 && !endpoint.HasActiveSessions,
                    "a session without a meter remains unconfirmed without enabling fast sampling");
                Check(endpoint.SampleEvidence(MediaClock.Milliseconds()+250).Change==AudioEvidenceSampleChange.Stable,
                    "missing meters are not sampled on the short cadence");
            }

            var slowMeter=new MeterControl("slow-meter",1);
            var slowClock=new ClockBox{Now=1000};
            using(var endpoint=new Endpoint(new Manager(slowMeter),()=>{},()=>slowClock.Now)){
                endpoint.Read();
                for(slowClock.Now=1250;slowClock.Now<=5750;slowClock.Now+=250)
                    endpoint.SampleEvidence(slowClock.Now);
                slowMeter.OnRead=()=>slowClock.Now+=1100;
                slowClock.Now=6000;
                endpoint.SampleEvidence(slowClock.Now);
                Check(endpoint.Evidence==AudioPlaybackEvidence.Unconfirmed,
                    "the actual duration of GetPeakValue resets an otherwise complete silence window");
            }

            var jitterMeter=new MeterControl("jitter-meter",1){Peak=1};
            var jitterClock=new ClockBox{Now=1000};
            using(var endpoint=new Endpoint(new Manager(jitterMeter),()=>{},()=>jitterClock.Now)){
                endpoint.Read();
                jitterClock.Now=1250;
                Check(endpoint.SampleEvidence(jitterClock.Now).Change==AudioEvidenceSampleChange.Stable &&
                    endpoint.Evidence==AudioPlaybackEvidence.Signal,
                    "fast signal evidence publishes without a full-read silence edge");
                jitterMeter.Fail=true;
                jitterClock.Now=1500;
                Check(endpoint.SampleEvidence(jitterClock.Now).Change==AudioEvidenceSampleChange.Stable &&
                    endpoint.Evidence==AudioPlaybackEvidence.Unconfirmed,
                    "a signal-to-read-failure transition does not trigger a full-read silence edge");
            }
        }

        private static void SamplingVersionCaptureChecks()
        {
            var active = new MeterControl("sample-version", 1);
            var clock = new ClockBox { Now = 1000 };
            using (var endpoint = new Endpoint(new Manager(active), () => { }, () => clock.Now))
            {
                endpoint.Read();
                for (clock.Now = 1250; clock.Now <= 6000; clock.Now += 250)
                    endpoint.SampleEvidence(clock.Now);
                Check(endpoint.Evidence == AudioPlaybackEvidence.Silent,
                    "sampling-version fixture established confirmed silence");
                active.OnRead = () => active.NotifyState();
                AudioSnapshot result = endpoint.Read();
                active.OnRead = null;
                Check(result.Sources.Length == 1 && result.SilentEvidenceBySource != null &&
                    result.SilentEvidenceBySource.Length == 1 &&
                    !result.SilentEvidenceBySource[0].IsCurrent,
                    "silence evidence retains the revision sampled before a racing session callback");
            }
        }

        private static void StoppedSessionCallbackChecks()
        {
            var active = new MeterControl("stopped-callback", 1);
            AudioEvidenceVersion version;
            AudioNative.IAudioSessionEvents sink;
            using (var endpoint = new Endpoint(new Manager(active), () => { }))
            {
                endpoint.Read();
                version = endpoint.EvidenceVersionObject;
                sink = active.EventSink;
            }
            long retiredRevision = version.Revision;
            sink.OnStateChanged(0);
            Check(version.Revision == retiredRevision,
                "a callback arriving after its session listener stopped cannot revoke published silence");
        }

        private static void MediaEvidenceChecks()
        {
            var resolver=new Resolver();
            Check(new AudioSource().Evidence==AudioPlaybackEvidence.Unconfirmed,
                "legacy sources without evidence stay unconfirmed");
            var paused=new MediaStateSnapshot{Known=true,ObservedMilliseconds=100,Sessions=new[]{
                new MediaSessionStatus{SourceAppId="Player",State=MediaSessionPlayback.Paused}}};
            var playing=new MediaStateSnapshot{Known=true,ObservedMilliseconds=100,Sessions=new[]{
                new MediaSessionStatus{SourceAppId="Player",State=MediaSessionPlayback.Playing}}};

            AudioSnapshot signal=MediaPauseFilter.Apply(Snapshot(AudioPlaybackEvidence.Signal),paused,resolver,150);
            Check(signal.Sources.Length==1 && signal.Sources[0].Evidence==AudioPlaybackEvidence.Signal,
                "confirmed audio signal survives a same-program paused media session");

            AudioSnapshot mediaPlaying=MediaPauseFilter.Apply(Snapshot(AudioPlaybackEvidence.Unconfirmed),playing,resolver,150);
            Check(mediaPlaying.Sources.Length==1 && mediaPlaying.Sources[0].Evidence==AudioPlaybackEvidence.MediaPlaying,
                "exact Windows playing evidence is published as media playing");

            AudioSnapshot pausedUnknown=MediaPauseFilter.Apply(Snapshot(AudioPlaybackEvidence.Unconfirmed),paused,resolver,150);
            Check(pausedUnknown.Sources.Length==1 &&
                pausedUnknown.Sources[0].Evidence==AudioPlaybackEvidence.Unconfirmed,
                "application-level paused evidence cannot release an unconfirmed audio session");

            AudioSnapshot silent=MediaPauseFilter.Apply(Snapshot(AudioPlaybackEvidence.Silent),null,null,150);
            Check(silent.Sources.Length==0 && silent.SuppressedBySilence,
                "confirmed silence is marked when the source is suppressed");

            AudioSnapshot resumed=MediaPauseFilter.Apply(Snapshot(AudioPlaybackEvidence.Silent),playing,resolver,150);
            Check(resumed.Sources.Length==0 && resumed.SuppressedBySilence &&
                resumed.SilenceFallback.Sources.Length==1 &&
                resumed.SilenceFallback.Sources[0].Evidence==AudioPlaybackEvidence.Unconfirmed,
                "playing evidence cannot restore confirmed silence and keeps the unconfirmed fallback");

            AudioSnapshot uncertain=MediaPauseFilter.Apply(Snapshot(AudioPlaybackEvidence.Unconfirmed),null,resolver,150);
            Check(uncertain.Sources.Length==1 && uncertain.Sources[0].Evidence==AudioPlaybackEvidence.Unconfirmed,
                "unknown media and unconfirmed meter evidence keep protection");

            AudioSnapshot stalePlaying=MediaPauseFilter.Apply(Snapshot(AudioPlaybackEvidence.MediaPlaying),null,null,150);
            Check(stalePlaying.Sources.Length==1 && stalePlaying.Sources[0].Evidence==AudioPlaybackEvidence.MediaPlaying,
                "old media-playing evidence stays conservative until the next full read");

            var mixed=new MediaStateSnapshot{Known=true,ObservedMilliseconds=100,Sessions=new[]{
                new MediaSessionStatus{SourceAppId="Player",State=MediaSessionPlayback.Paused},
                new MediaSessionStatus{SourceAppId="Player",State=MediaSessionPlayback.Playing}}};
            AudioSnapshot mixedResult=MediaPauseFilter.Apply(Snapshot(AudioPlaybackEvidence.Unconfirmed),mixed,resolver,150);
            Check(mixedResult.Sources.Length==1 && mixedResult.Sources[0].Evidence==AudioPlaybackEvidence.MediaPlaying,
                "one playing media session outweighs another paused session for the same source");

            var ambiguousAudio=Snapshot(AudioPlaybackEvidence.Unconfirmed);
            ambiguousAudio.Sources=new[]{
                ambiguousAudio.Sources[0],
                new AudioSource{ExePath=@"C:ake-audioother.exe",DisplayName="Other",
                    ProcessIds=new[]{43},Evidence=AudioPlaybackEvidence.Unconfirmed}};
            AudioSnapshot ambiguousResult=MediaPauseFilter.Apply(ambiguousAudio,playing,
                new AlwaysPlayerResolver(),150);
            Check(ambiguousResult.Sources.Length==2 &&
                ambiguousResult.Sources[0].Evidence==AudioPlaybackEvidence.Unconfirmed &&
                ambiguousResult.Sources[1].Evidence==AudioPlaybackEvidence.Unconfirmed,
                "ambiguous app identity never becomes positive media-playing evidence");
        }

        private static void MediaWorkGatingChecks()
        {
            var playing=new MediaStateSnapshot{Known=true,ObservedMilliseconds=100,Sessions=new[]{
                new MediaSessionStatus{SourceAppId="Player",State=MediaSessionPlayback.Playing}}};
            var media=new FixedMediaReader(playing);
            var resolver=new AlwaysPlayerResolver();
            int factories=0;
            Func<IMediaSourceResolver> factory=()=>{factories++;return resolver;};
            var empty=Snapshot(AudioPlaybackEvidence.Unconfirmed).WithSources(new AudioSource[0]);
            using(var reader=new PauseAwareAudioReader(new FixedAudioReader(empty),media,factory,()=>150))
                Check(reader.Read().Sources.Length==0 && media.Reads==0,"empty active audio skips media enumeration");

            var audio=Snapshot(AudioPlaybackEvidence.Signal);
            using(var reader=new PauseAwareAudioReader(new FixedAudioReader(audio),media,factory,()=>150)){
                Check(ReferenceEquals(reader.Read(),audio) && media.Reads==0,
                    "confirmed signal skips media enumeration");
                audio.Sources[0].Evidence=AudioPlaybackEvidence.Silent;
                AudioSnapshot silence=reader.Read();
                Check(silence.SuppressedBySilence && silence.SilenceFallback.Sources.Length==1 && media.Reads==0,
                    "all-silent audio skips media enumeration and preserves the silence fallback");
                audio.Sources[0].Evidence=AudioPlaybackEvidence.Unconfirmed;
                playing.Sessions[0].State=MediaSessionPlayback.Paused;
                Check(reader.Read().Sources[0].Evidence==AudioPlaybackEvidence.Unconfirmed && media.Reads==1 && factories==0,
                    "paused-only media is read without creating or invoking an identity resolver");
                playing.Sessions[0].State=MediaSessionPlayback.Playing;
                playing.Sessions=new[]{playing.Sessions[0],null};
                Check(reader.Read().Sources[0].Evidence==AudioPlaybackEvidence.Unconfirmed && factories==0,
                    "an invalid media row cancels identity resolution even after a playing row");
                playing.Sessions=new[]{playing.Sessions[0]};
                Check(reader.Read().Sources[0].Evidence==AudioPlaybackEvidence.MediaPlaying && resolver.Calls==1,
                    "fresh playing media resolves the unconfirmed source");
                audio.Sources=new[]{audio.Sources[0],new AudioSource{
                    ExePath=@"C:\fake-audio\other.exe",Evidence=AudioPlaybackEvidence.Signal}};
                AudioSnapshot mixed=reader.Read();
                Check(mixed.Sources[0].Evidence==AudioPlaybackEvidence.Unconfirmed &&
                    mixed.Sources[1].Evidence==AudioPlaybackEvidence.Signal && resolver.Calls==3,
                    "mixed audio resolves both identities again and rejects the ambiguous app ID");
            }

            int requests=0, samples=0, completions=0;
            var retry=new TaskCompletionSource<object>();
            var recoveredManager=new object();
            object sampledManager=null;
            using(var native=new WinRtMediaStateReader(
                ()=>++requests==1 ? Task.FromResult<object>(null) : retry.Task,
                manager=>{sampledManager=manager;samples++;return playing.Sessions;},null,()=>150,
                ()=>{completions++;return true;})){
                Check(!native.Read().Known && native.Diagnostic.Length>0,"initial media manager failure records the diagnostic");
                using(var reader=new PauseAwareAudioReader(new FixedAudioReader(empty),native,factory,()=>150)){
                    reader.Read();
                    Check(requests==1 && samples==0,"no-demand reads do not retry the media manager automatically");
                    native.RequestRetry();
                    reader.Read();
                    reader.Read();
                    Check(requests==2 && samples==0 && completions==0 && native.Diagnostic.Length>0,
                        "idle manual retry starts once and remains pending until async completion");
                    retry.SetResult(recoveredManager);
                    reader.Read();
                    Check(requests==2 && samples==0 && completions==1 && native.Diagnostic.Length==0,
                        "successful async manual retry clears the diagnostic without sampling media sessions");
                    native.RequestRetry();
                    reader.Read();
                    Check(requests==2 && samples==0 && completions==1,
                        "another idle manual refresh keeps the recovered manager");
                }
                Check(native.Read().Known && requests==2 && samples==1 && completions==1 &&
                    ReferenceEquals(sampledManager,recoveredManager),"the first media sample reuses the recovered manager");
            }
        }

        private static void PendingMediaCompletionChecks(bool firstSucceeds)
        {
            long now=100;
            int requests=0, completions=0, samples=0;
            var initial=new TaskCompletionSource<object>();
            var audio=Snapshot(AudioPlaybackEvidence.Unconfirmed);
            AudioSource source=audio.Sources[0];
            using(var media=new WinRtMediaStateReader(
                ()=>++requests==1 ? initial.Task : Task.FromResult(new object()),
                manager=>{samples++;return new[]{new MediaSessionStatus{
                    SourceAppId="Player",State=MediaSessionPlayback.Playing}};},null,()=>now,
                ()=>++completions>1 || firstSucceeds))
            using(var reader=new PauseAwareAudioReader(new FixedAudioReader(audio),media,()=>new Resolver(),()=>now)){
                reader.Read();
                source.Evidence=AudioPlaybackEvidence.Signal;
                if(firstSucceeds)audio.Sources=new AudioSource[0];
                reader.Read();
                Check(requests==1 && completions==0 && samples==0,
                    "idle read leaves the first incomplete request in flight without waiting");

                initial.SetResult(new object());
                reader.Read();
                Check(requests==1 && completions==1 && samples==0 && (media.Diagnostic.Length==0)==firstSucceeds,
                    firstSucceeds ? "empty audio finishes the first successful request without enumeration" :
                    "signal-only audio finishes the first failed request and records its diagnostic");
                now+=10000;
                reader.Read();
                Check(requests==1 && completions==1 && samples==0,
                    "continuing idle reads neither repeat completion nor start an automatic retry");

                source.Evidence=AudioPlaybackEvidence.Unconfirmed;
                audio.Sources=new[]{source};
                AudioSnapshot result=reader.Read();
                int expected=firstSucceeds ? 1 : 2;
                Check(requests==expected && completions==expected && samples==1 && media.Diagnostic.Length==0 &&
                    result.Sources[0].Evidence==AudioPlaybackEvidence.MediaPlaying,
                    firstSucceeds ? "demand uses the manager already completed while idle" :
                    "demand retries the failed manager after backoff and resumes sampling");
            }
        }

        private static void MediaIdentityGatingChecks()
        {
            const string playerPath=@"C:\fake-audio\player.exe";
            const string otherPath=@"D:\fake-audio\player.exe";
            const string packagedId="Package!Player";
            var audio=Snapshot(AudioPlaybackEvidence.Unconfirmed);
            audio.Sources[0].ProcessIds=new[]{42,43};
            var playing=new MediaSessionStatus{SourceAppId="PLAYER.exe",State=MediaSessionPlayback.Playing};
            var media=new MediaStateSnapshot{Known=true,ObservedMilliseconds=100,Sessions=new[]{playing}};
            var reads=new List<int>();
            int enumerations=0;
            bool packaged=false, uncertain=false, conflict=false, changeOwnerAtEnumeration=false, ownerChanged=false;
            var resolver=new WindowsMediaSourceResolver(
                delegate(int pid,out string path,out string appId,out int result){
                    reads.Add(pid);
                    path=pid==44 || (ownerChanged && pid==42) ? otherPath : playerPath;
                    appId=packaged ? packagedId : null;
                    result=packaged ? 0 : WindowsMediaSourceResolver.NoApplication;
                    return !(uncertain && pid==43);
                },
                delegate(string basename,int limit,out int[] pids){
                    enumerations++;
                    ownerChanged=changeOwnerAtEnumeration;
                    pids=conflict ? new[]{42,43,44} : new[]{42,43};
                    return true;
                });

            Check(ReferenceEquals(MediaPauseFilter.Apply(audio,media,resolver,150),audio) &&
                reads.Count==2 && reads[0]==42 && reads[1]==43 && enumerations==0,
                "ordinally unrelated desktop ID checks every owner and skips same-name enumeration");
            string resolved;
            Check(resolver.TryResolve(audio.Sources[0],out resolved) && resolved=="player.exe" && enumerations==1,
                "the original resolver entry still completes desktop identity without a playing ID filter");

            reads.Clear();
            playing.SourceAppId="player.exe";
            Check(MediaPauseFilter.Apply(audio,media,resolver,150).Sources[0].Evidence==AudioPlaybackEvidence.MediaPlaying &&
                reads.Count==4 && reads[0]==42 && reads[1]==43 && reads[2]==42 && reads[3]==43 && enumerations==2,
                "matching desktop ID enumerates and revalidates both owners");

            conflict=true;
            Check(ReferenceEquals(MediaPauseFilter.Apply(audio,media,resolver,150),audio) && enumerations==3,
                "same-name executable at a different path keeps audio unconfirmed");
            conflict=false;
            changeOwnerAtEnumeration=true;
            Check(ReferenceEquals(MediaPauseFilter.Apply(audio,media,resolver,150),audio) && enumerations==4,
                "an owner whose path changes during enumeration keeps audio unconfirmed");

            ownerChanged=false;
            uncertain=true;
            Check(ReferenceEquals(MediaPauseFilter.Apply(audio,media,resolver,150),audio) && enumerations==4,
                "uncertain owner identity retains protection without enumerating names");

            uncertain=false;
            packaged=true;
            playing.SourceAppId=packagedId;
            Check(MediaPauseFilter.Apply(audio,media,resolver,150).Sources[0].Evidence==AudioPlaybackEvidence.MediaPlaying &&
                enumerations==4,"package AppID matches playing media even when it differs from the basename");
            audio.Sources=new[]{audio.Sources[0],new AudioSource{
                ExePath=otherPath,ProcessIds=new[]{44},Evidence=AudioPlaybackEvidence.Signal}};
            Check(ReferenceEquals(MediaPauseFilter.Apply(audio,media,resolver,150),audio) && enumerations==4,
                "a second packaged source with the same AppID still blocks promotion across different paths");
        }

        private static void MediaImagePathBufferChecks()
        {
            using(var handle=new Microsoft.Win32.SafeHandles.SafeFileHandle(new IntPtr(1),false)){
                for(int scenario=0;scenario<4;scenario++){
                    int calls=0;
                    bool sameHandleAndSize=true;
                    string expected=scenario==1 ? new string('x',700) : "short.exe";
                    StringBuilder path=WindowsMediaSourceResolver.ReadImagePath(handle,
                        delegate(SafeHandle actual,StringBuilder buffer,ref uint size,out bool insufficient){
                            calls++;
                            sameHandleAndSize &= ReferenceEquals(handle,actual) && size==(calls==1 ? 512u : 32768u) &&
                                buffer.Capacity==size;
                            insufficient=(scenario==1 && calls==1) || scenario==3;
                            if(insufficient || scenario==2) return false;
                            buffer.Append(expected);
                            size=(uint)expected.Length;
                            return true;
                        });
                    Check(sameHandleAndSize && calls==(scenario==0 || scenario==2 ? 1 : 2) &&
                        (scenario<2 ? path!=null && path.ToString()==expected : path==null),
                        new[]{"short image paths use one 512-character query",
                            "long image paths retry once with 32768 characters on the same handle",
                            "a genuine image path error does not retry",
                            "a second insufficient buffer fails without a third query"}[scenario]);
                }
            }
        }

        private static void PauseAwareFreshnessChecks()
        {
            var playing=new MediaStateSnapshot{Known=true,ObservedMilliseconds=0,Sessions=new[]{
                new MediaSessionStatus{SourceAppId="Player",State=MediaSessionPlayback.Playing}}};
            var clock=new ClockBox{Now=100};
            var resolver=new AdvancingResolver(clock);
            using(var reader=new PauseAwareAudioReader(
                new FixedAudioReader(Snapshot(AudioPlaybackEvidence.Unconfirmed)),
                new FixedMediaReader(playing),()=>resolver,()=>clock.Now)){
                AudioSnapshot result=reader.Read();
                Check(result.Sources.Length==1 && result.Sources[0].Evidence==AudioPlaybackEvidence.Unconfirmed,
                    "media evidence expiring during identity resolution cannot remove an unconfirmed source");
            }

            clock.Now=100;
            resolver=new AdvancingResolver(clock);
            using(var reader=new PauseAwareAudioReader(
                new FixedAudioReader(Snapshot(AudioPlaybackEvidence.Silent)),
                new FixedMediaReader(playing),()=>resolver,()=>clock.Now)){
                AudioSnapshot result=reader.Read();
                Check(result.Sources.Length==0,
                    "stale media evidence still allows confirmed zero audio evidence to close protection");
            }
        }

        private static void GroupedSessionEvidenceChecks()
        {
            var signal=new CoreAudioReader.SourceCollection(delegate(uint pid,out long created){
                created=1;return @"C:\fake-audio\player.exe";});
            uint firstPid=0,secondPid=0;long firstCreated=0,secondCreated=0;
            signal.Add(1,ref firstPid,ref firstCreated,AudioPlaybackEvidence.Signal);
            signal.Add(2,ref secondPid,ref secondCreated,AudioPlaybackEvidence.Unconfirmed);
            var names=new Dictionary<string,string>{{@"C:\fake-audio\player.exe","Player"}};
            AudioSnapshot signalSnapshot=signal.Build(names);
            Check(signalSnapshot.Sources.Length==1 && signalSnapshot.Sources[0].Evidence==AudioPlaybackEvidence.Signal &&
                signalSnapshot.Sources[0].SessionCount==2,"any active session signal protects the executable path");

            var uncertain=new CoreAudioReader.SourceCollection(delegate(uint pid,out long created){
                created=1;return @"C:\fake-audio\player.exe";});
            firstPid=0;secondPid=0;firstCreated=0;secondCreated=0;
            uncertain.Add(1,ref firstPid,ref firstCreated,AudioPlaybackEvidence.Silent);
            uncertain.Add(2,ref secondPid,ref secondCreated,AudioPlaybackEvidence.Unconfirmed);
            names=new Dictionary<string,string>{{@"C:\fake-audio\player.exe","Player"}};
            AudioSnapshot uncertainSnapshot=uncertain.Build(names);
            Check(uncertainSnapshot.Sources[0].Evidence==AudioPlaybackEvidence.Unconfirmed,
                "one unconfirmed session keeps the executable path from becoming silent");

            var silent=new CoreAudioReader.SourceCollection(delegate(uint pid,out long created){
                created=1;return @"C:\fake-audio\player.exe";});
            firstPid=0;secondPid=0;firstCreated=0;secondCreated=0;
            var firstVersion = new AudioEvidenceVersion();
            var secondVersion = new AudioEvidenceVersion();
            silent.Add(1,ref firstPid,ref firstCreated,AudioPlaybackEvidence.Silent,
                firstVersion,firstVersion.Revision);
            silent.Add(2,ref secondPid,ref secondCreated,AudioPlaybackEvidence.Silent,
                secondVersion,secondVersion.Revision);
            names=new Dictionary<string,string>{{@"C:\fake-audio\player.exe","Player"}};
            AudioSnapshot silentSnapshot=silent.Build(names);
            Check(silentSnapshot.Sources[0].Evidence==AudioPlaybackEvidence.Silent &&
                silentSnapshot.SilentEvidenceBySource.Length==1 &&
                silentSnapshot.SilentEvidenceBySource[0].Assertions.Length==2,
                "all silent sessions contribute scoped evidence versions to the executable path");
            firstVersion.Invalidate();
            Check(!silentSnapshot.SilentEvidenceBySource[0].IsCurrent,
                "one stale contributing session invalidates the path's combined silence evidence");
        }

        private static void AudioMonitorEvidenceRefreshChecks()
        {
            var reader=new ProbeReader();
            var monitor=new AudioMonitor(()=>reader,5000,3000);
            try
            {
                Check(SpinWait.SpinUntil(()=>monitor.HasSnapshot,3000),"audio monitor publishes its initial full read");
                int changes=0;
                monitor.Changed+=()=>Interlocked.Increment(ref changes);
                Check(SpinWait.SpinUntil(()=>Volatile.Read(ref reader.Reads)==2 &&
                    Volatile.Read(ref changes)==1,3000),
                    "a fast evidence change requests one full audio read");
                Thread.Sleep(550);
                Check(Volatile.Read(ref reader.Reads)==2 && Volatile.Read(ref changes)==1,
                    "unchanged fast samples do not publish UI refreshes");
            }
            finally
            {
                monitor.Dispose();
                var field=typeof(AudioMonitor).GetField("worker",BindingFlags.NonPublic|BindingFlags.Instance);
                var worker=(Thread)field.GetValue(monitor);
                Check(worker.Join(3000),"audio monitor exits after fast sampling");
            }
        }

        private static void SilenceLeaseChecks()
        {
            var reader=new LeaseBlockingReader();
            var monitor=new AudioMonitor(()=>reader,60000,10000);
            try
            {
                Check(SpinWait.SpinUntil(()=>monitor.HasSnapshot,3000),"suppressed lease has an initial full read");
                Check(monitor.Latest.Known && monitor.Latest.SuppressedBySilence,
                    "confirmed silence publishes an explicit suppressed snapshot");
                Thread.Sleep(1300);
                Check(monitor.Latest.Known,
                    "stable short samples renew the same suppressed snapshot");
                monitor.RequestRefresh();
                Check(reader.SecondReadEntered.WaitOne(3000),"blocking full read starts on request");
                Thread.Sleep(1100);
                AudioSnapshot expired = monitor.Latest;
                Check(IsRestoredPending(expired),
                    "a blocked full read restores the hidden source when the one-second lease expires");
                var options = new PlaybackOptions { WhitelistPaths = new[] { expired.Sources[0].ExePath } };
                Check(PlaybackProtection.Classify(expired, options, 1000, false).Blocked,
                    "an allowlisted source with an expired silence lease regains protection");
                options.WhitelistPaths = new string[0];
                Check(!PlaybackProtection.Classify(expired, options, 1000, false).Blocked,
                    "an expired silence lease on an unlisted app does not pause automatic screen-off");
            }
            finally
            {
                reader.ReleaseSecondRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                reader.Dispose();
            }
        }

        private static void SessionScopedSilenceChecks()
        {
            var whitelistVersion = new AudioEvidenceVersion();
            var unrelatedVersion = new AudioEvidenceVersion();
            var reader = new FixedAudioReader(SilentSources(whitelistVersion, unrelatedVersion));
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "session-scoped silence publishes its initial snapshot");
                Check(monitor.Latest.SuppressedBySilence && monitor.Latest.Sources.Length == 0,
                    "both quiet sources start hidden");

                InvokeMonitor(monitor, "CoreAudioChanged");
                Check(monitor.Latest.SuppressedBySilence && monitor.Latest.Sources.Length == 0 &&
                    !monitor.Latest.IsRecheckingSessions,
                    "a known-session wake alone does not release unrelated silence");

                unrelatedVersion.Invalidate();
                AudioSnapshot unrelated = monitor.Latest;
                Check(unrelated.Known && !unrelated.IsRecheckingSessions &&
                    unrelated.Sources.Length == 1 &&
                    unrelated.Sources[0].ExePath == @"C:\fake-audio\unrelated.exe" &&
                    unrelated.Sources[0].Evidence == AudioPlaybackEvidence.Unconfirmed,
                    "an unrelated known session releases only its own stale silence");
                var whitelist = new PlaybackOptions { WhitelistPaths = new[] { @"C:\fake-audio\whitelisted.exe" } };
                Check(!PlaybackProtection.Classify(unrelated, whitelist, 1000, false).Blocked,
                    "an unrelated play-stop cannot reactivate the quiet allowlisted source");
            }
            finally
            {
                monitor.Dispose();
                JoinMonitor(monitor);
            }

            whitelistVersion = new AudioEvidenceVersion();
            unrelatedVersion = new AudioEvidenceVersion();
            reader = new FixedAudioReader(SilentSources(whitelistVersion, unrelatedVersion));
            monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "same-source recovery publishes its initial snapshot");
                whitelistVersion.Invalidate();
                AudioSnapshot recovered = monitor.Latest;
                Check(recovered.Known && !recovered.IsRecheckingSessions &&
                    recovered.Sources.Length == 1 &&
                    recovered.Sources[0].ExePath == @"C:\fake-audio\whitelisted.exe" &&
                    recovered.Sources[0].Evidence == AudioPlaybackEvidence.Unconfirmed &&
                    recovered.SilenceFallback != null &&
                    recovered.SilenceFallback.Sources.Length == 2,
                    "same-source recovery releases only that source pending a full reread");
            }
            finally
            {
                monitor.Dispose();
                JoinMonitor(monitor);
            }
        }

        private static void LeaseBeforeSelectiveChecks()
        {
            var whitelistVersion = new AudioEvidenceVersion();
            var unrelatedVersion = new AudioEvidenceVersion();
            var reader = new FixedAudioReader(SilentSources(whitelistVersion, unrelatedVersion));
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "lease-order fixture publishes its initial snapshot");
                Thread.Sleep(1100);
                whitelistVersion.Invalidate();
                AudioSnapshot latest = monitor.Latest;
                Check(latest.Known && !latest.IsRecheckingSessions &&
                    latest.Sources.Length == 2 &&
                    latest.Sources[0].Evidence == AudioPlaybackEvidence.Unconfirmed &&
                    latest.Sources[1].Evidence == AudioPlaybackEvidence.Unconfirmed,
                    "expired global silence evidence restores every source before selective recovery");
            }
            finally
            {
                monitor.Dispose();
                JoinMonitor(monitor);
            }
        }

        private static void ExpiredLeaseRetainsResumedInactiveSource()
        {
            var version = new AudioEvidenceVersion();
            var snapshot = InactiveSources(version);
            const string unrelatedPath = @"C:\fake-audio\unrelated.exe";
            snapshot.Sources = new[] { new AudioSource {
                ExePath = unrelatedPath, DisplayName = "Unrelated", SessionCount = 1,
                ProcessIds = new[] { 42 }, Evidence = AudioPlaybackEvidence.Silent
            } };
            var reader = new FixedAudioReader(MediaPauseFilter.Apply(snapshot, null, null, 0));
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "the inactive source and unrelated silent source are published");
                Thread.Sleep(1100);
                version.Invalidate();
                AudioSnapshot latest = monitor.Latest;
                var options = new PlaybackOptions { WhitelistPaths = new[] { snapshot.InactiveEvidenceBySource[0].ExePath } };
                Check(FindSource(latest, unrelatedPath) != null &&
                    PlaybackProtection.Classify(latest, options, 10000, false).Blocked,
                    "an expired silence lease retains the resumed allowlisted source beside the unrelated fallback");
            }
            finally
            {
                monitor.Dispose();
                JoinMonitor(monitor);
            }
        }

        private static void EpochPairRaceChecks()
        {
            var version = new AudioEvidenceVersion();
            var reader = new LeaseRenewingReader(version);
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            Exception failure = null;
            int unsafeObservation = 0;
            Thread notifier = null;
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "epoch-pair fixture publishes its initial snapshot");
                FieldInfo gateField = typeof(AudioMonitor).GetField("epochGate", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo silenceField = typeof(AudioMonitor).GetField("silenceEpoch", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo changed = typeof(AudioMonitor).GetMethod("CoreAudioUnverifiedChanged",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                notifier = new Thread(new ThreadStart(delegate {
                    try
                    {
                        for (int i = 0; i < 5000; i++)
                        {
                            lock (gateField.GetValue(monitor))
                            {
                                silenceField.SetValue(monitor, 0L);
                            }
                            changed.Invoke(monitor, null);
                        }
                    }
                    catch (Exception ex) { failure = ex; }
                }));
                notifier.IsBackground = true;
                notifier.Start();
                while (notifier.IsAlive)
                {
                    AudioSnapshot latest = monitor.Latest;
                    if (latest.Known && !latest.SuppressedBySilence &&
                        !latest.IsRecheckingSessions && latest.Sources != null &&
                        latest.Sources.Length == 1 &&
                        latest.Sources[0].Evidence == AudioPlaybackEvidence.Unconfirmed)
                    {
                        unsafeObservation = 1;
                        break;
                    }
                }
                notifier.Join(5000);
                Check(failure == null && !notifier.IsAlive && unsafeObservation == 0,
                    "silence epoch and pending reread become visible as one state to Latest");
            }
            finally
            {
                monitor.Dispose();
                if (notifier != null) notifier.Join(3000);
                JoinMonitor(monitor);
            }
        }

        private static void CoreNotificationEpochChecks()
        {
            CheckNotificationDuringFullRead(false);
            CheckNotificationDuringFullRead(true);
        }

        private static void KnownNotificationDuringReadChecks()
        {
            var whitelistVersion = new AudioEvidenceVersion();
            var unrelatedVersion = new AudioEvidenceVersion();
            var reader = new ScopedBlockingReader(whitelistVersion, unrelatedVersion);
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "known-notification race fixture publishes its initial snapshot");
                unrelatedVersion.Invalidate();
                monitor.RequestRefresh();
                Check(reader.SecondReadEntered.WaitOne(3000),
                    "known-notification race fixture blocks its first reread");
                InvokeMonitor(monitor, "CoreAudioChanged");
                reader.ReleaseSecondRead.Set();
                Check(reader.ThirdReadEntered.WaitOne(3000),
                    "a known notification rejects the overlapping reread result");
                AudioSnapshot latest = monitor.Latest;
                Check(latest.Known && !latest.IsRecheckingSessions &&
                    latest.Sources.Length == 1 &&
                    latest.Sources[0].ExePath == @"C:\fake-audio\unrelated.exe" &&
                    latest.SilenceFallback != null && latest.SilenceFallback.Sources.Length == 2,
                    "a blocked known notification preserves the quiet allowlisted source");
            }
            finally
            {
                reader.ReleaseSecondRead.Set();
                reader.ReleaseThirdRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                reader.Dispose();
            }
        }

        private static void CheckNotificationDuringFullRead(bool overlappingReadIsEmpty)
        {
            var reader = new EpochMonitorReader(true, overlappingReadIsEmpty);
            var monitor=new AudioMonitor(()=>reader,60000,10000);
            try
            {
                Check(SpinWait.SpinUntil(()=>monitor.HasSnapshot,3000),"epoch test publishes its first snapshot");
                monitor.RequestRefresh();
                Check(reader.SecondReadEntered.WaitOne(3000),"epoch test enters a blocking full read");
                InvokeMonitor(monitor, "CoreAudioUnverifiedChanged");
                AudioSnapshot fallback = monitor.Latest;
                Check(IsRestoredPending(fallback) && fallback.IsRecheckingSessions,
                    "an unattributed notification exposes a pending source while a full reread is active");
                Check(fallback.IsTransientRecheck(fallback.Sources[0]),
                    "an unattributed reread marks its source as the transient one");
                Check(fallback.Sources[0].Evidence != AudioPlaybackEvidence.Signal,
                    "a conservative reread fallback never invents real signal evidence");
                reader.ReleaseSecondRead.Set();
                Check(reader.ThirdReadEntered.WaitOne(3000),
                    "an invalidated full read is followed by a fresh read");
                fallback = monitor.Latest;
                Check(IsRestoredPending(fallback) && fallback.IsRecheckingSessions,
                    overlappingReadIsEmpty
                        ? "an incomplete empty read cannot forget the previously quiet source"
                        : "the invalidated full read keeps its silence-filtered source pending through the revoked epoch");
                if (overlappingReadIsEmpty)
                {
                    var options = new PlaybackOptions { WhitelistPaths = new[] { monitor.Latest.Sources[0].ExePath } };
                    Check(PlaybackProtection.Classify(monitor.Latest, options, 1000, false).Blocked,
                        "the previously quiet allowlisted source keeps protection until the next complete read");
                    reader.ReleaseThirdRead.Set();
                    Check(SpinWait.SpinUntil(() => {
                        AudioSnapshot latest = monitor.Latest;
                        return latest.Known && latest.Sources.Length == 0 && !latest.IsRecheckingSessions;
                    }, 3000), "a later complete read settles the transient reread marker");
                }
            }
            finally
            {
                reader.ReleaseSecondRead.Set();
                reader.ReleaseThirdRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                reader.Dispose();
            }
        }

        private static void RegularNotificationStaysKnown()
        {
            var reader=new EpochMonitorReader(false);
            var monitor=new AudioMonitor(()=>reader,60000,10000);
            try
            {
                Check(SpinWait.SpinUntil(()=>monitor.HasSnapshot,3000),"regular epoch test publishes its first snapshot");
                monitor.RequestRefresh();
                Check(reader.SecondReadEntered.WaitOne(3000),"regular epoch test enters a blocking full read");
                var changed=typeof(AudioMonitor).GetMethod("CoreAudioChanged",BindingFlags.NonPublic|BindingFlags.Instance);
                changed.Invoke(monitor,null);
                Check(monitor.Latest.Known && !monitor.Latest.SuppressedBySilence,
                    "a notification does not turn a regular non-suppressed snapshot into global unknown");
                reader.ReleaseSecondRead.Set();
                Check(reader.ThirdReadEntered.WaitOne(3000),
                    "a regular snapshot schedules a fresh read after a notification");
                AudioSnapshot latest = monitor.Latest;
                Check(latest.Known && latest.Sources.Length == 1 &&
                    latest.Sources[0].Evidence == AudioPlaybackEvidence.Signal &&
                    !latest.IsRecheckingSessions,
                    "a notification keeps signal measured by the overlapping full read");
                reader.ReleaseThirdRead.Set();
                Check(SpinWait.SpinUntil(() => {
                    AudioSnapshot clean = monitor.Latest;
                    return clean.Known && !clean.IsRecheckingSessions &&
                        clean.Sources.Length == 1 &&
                        clean.Sources[0].Evidence == AudioPlaybackEvidence.Signal;
                }, 3000), "a clean full read publishes real signal evidence after the notification");
            }
            finally
            {
                reader.ReleaseSecondRead.Set();
                reader.ReleaseThirdRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                reader.Dispose();
            }
        }

        private static void SilenceEndedEpochChecks()
        {
            CheckSilenceEndedEpoch(true);
            CheckSilenceEndedEpoch(false);
        }

        private static void CheckSilenceEndedEpoch(bool invalidateWhitelist)
        {
            var reader=new FastRevokeReader(invalidateWhitelist);
            var monitor=new AudioMonitor(()=>reader,60000,10000);
            try
            {
                Check(SpinWait.SpinUntil(()=>monitor.HasSnapshot,3000),"fast revoke test publishes its first snapshot");
                Check(reader.SecondReadEntered.WaitOne(3000),"silence-ended edge starts a full reread");
                InvokeMonitor(monitor, "CoreAudioUnverifiedChanged");
                AudioSnapshot latest = monitor.Latest;
                AudioSource invalidated = FindSource(latest,
                    invalidateWhitelist ? @"C:\fake-audio\whitelisted.exe" : @"C:\fake-audio\unrelated.exe");
                AudioSource pending = FindSource(latest,
                    invalidateWhitelist ? @"C:\fake-audio\unrelated.exe" : @"C:\fake-audio\whitelisted.exe");
                Check(latest.Known && latest.IsRecheckingSessions &&
                    invalidated != null && pending != null &&
                    invalidated.Evidence == AudioPlaybackEvidence.Unconfirmed &&
                    pending.Evidence == AudioPlaybackEvidence.Unconfirmed,
                    "mixed notification keeps both invalidated and pending sources visible");
                Check(!latest.IsTransientRecheck(invalidated) && latest.IsTransientRecheck(pending),
                    invalidateWhitelist
                        ? "invalidated allowlisted A stays ordinary while unrelated B remains transient"
                        : "invalidated non-allowlisted B stays ordinary while allowlisted A remains transient");
            }
            finally
            {
                reader.ReleaseSecondRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                reader.Dispose();
            }
        }

        private static void RecentlyInactiveRecoveryChecks()
        {
            var version = new AudioEvidenceVersion();
            var reader = new RecentlyInactiveReader(version);
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "recent-inactive fixture publishes its quiet source");
                monitor.RequestRefresh();
                Check(reader.SecondReadEntered.WaitOne(3000),
                    "recent-inactive fixture enters an interrupted empty reread");
                InvokeMonitor(monitor, "CoreAudioUnverifiedChanged");
                reader.ReleaseSecondRead.Set();
                Check(reader.ThirdReadEntered.WaitOne(3000),
                    "recent-inactive fixture follows the interrupted reread");
                reader.ReleaseThirdRead.Set();
                Check(SpinWait.SpinUntil(() => !monitor.IsReading, 3000),
                    "recent-inactive fixture completes the empty reread");

                version.Invalidate();
                InvokeMonitor(monitor, "CoreAudioChanged");
                AudioSnapshot latest = monitor.Latest;
                Check(latest.Known && !latest.IsRecheckingSessions &&
                    latest.Sources != null && latest.Sources.Length == 1 &&
                    latest.Sources[0].ExePath == @"C:\fake-audio\whitelisted.exe" &&
                    latest.Sources[0].Evidence == AudioPlaybackEvidence.Unconfirmed,
                    "a just-inactive silent session restores the same source unconfirmed when it wakes");
            }
            finally
            {
                reader.ReleaseSecondRead.Set();
                reader.ReleaseThirdRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                reader.Dispose();
            }
        }

        private static void CleanReadDropsDepartedSignalChecks()
        {
            var version = new AudioEvidenceVersion();
            var reader = new PersistentSilentReader(version);
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "clean-read fixture publishes persistent silence beside an old signal");
                monitor.RequestRefresh();
                Check(reader.SecondReadEntered.WaitOne(3000),
                    "clean-read fixture starts the confirming reread");
                reader.ReleaseSecondRead.Set();
                Check(SpinWait.SpinUntil(() => !monitor.IsReading, 3000),
                    "clean-read fixture completes the confirming reread");

                AudioSnapshot clean = monitor.Latest;
                Check(FindSource(clean, @"C:\fake-audio\old-signal.exe") == null,
                    "a clean reread releases an old visible signal that has exited");
                InvokeMonitor(monitor, "CoreAudioUnverifiedChanged");
                AudioSnapshot recheck = monitor.Latest;
                AudioSource persistent = FindSource(recheck, @"C:\fake-audio\whitelisted.exe");
                Check(recheck.Known && persistent != null &&
                    recheck.IsTransientRecheck(persistent) &&
                    FindSource(recheck, @"C:\fake-audio\old-signal.exe") == null,
                    "temporary reread keeps dormant allowlisted A without reviving departed signal B");
            }
            finally
            {
                reader.ReleaseSecondRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                reader.Dispose();
            }
        }

        private static void GlobalFailureBeforeLocalRecoveryChecks()
        {
            var expiredVersion = new AudioEvidenceVersion();
            AudioSnapshot expiredSource = SilentSources(expiredVersion);
            expiredSource.SampleTicks = System.Diagnostics.Stopwatch.GetTimestamp() -
                System.Diagnostics.Stopwatch.Frequency * 20;
            var expiredReader = new FixedAudioReader(expiredSource);
            var monitor = new AudioMonitor(() => expiredReader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "global-expiry fixture publishes an aged snapshot");
                expiredVersion.Invalidate();
                InvokeMonitor(monitor, "CoreAudioChanged");
                Check(!monitor.Latest.Known,
                    "an expired snapshot remains globally unknown despite local silence revocation");
            }
            finally
            {
                monitor.Dispose();
                JoinMonitor(monitor);
            }

            var timeoutReader = new FastRevokeReader();
            monitor = new AudioMonitor(() => timeoutReader, 60000, 100);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "global-timeout fixture publishes its initial snapshot");
                Check(timeoutReader.SecondReadEntered.WaitOne(3000),
                    "local revocation starts a blocking reread");
                Check(SpinWait.SpinUntil(() => !monitor.Latest.Known, 3000),
                    "a timed-out reread remains globally unknown despite local silence revocation");
            }
            finally
            {
                timeoutReader.ReleaseSecondRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                timeoutReader.Dispose();
            }
        }

        private static void InactiveCleanReadChecks()
        {
            var version = new AudioEvidenceVersion();
            var reader = new InactiveCleanReader(version);
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "inactive-clean fixture publishes its quiet source");
                version.Invalidate();
                InvokeMonitor(monitor, "CoreAudioChanged");
                monitor.RequestRefresh();
                Check(reader.SecondReadEntered.WaitOne(3000),
                    "inactive-clean fixture starts the confirming reread");
                reader.ReleaseSecondRead.Set();
                Check(SpinWait.SpinUntil(() => !monitor.IsReading, 3000),
                    "inactive-clean fixture completes the inactive reread");

                AudioSnapshot inactive = monitor.Latest;
                Check(inactive.Known && inactive.Sources != null &&
                    inactive.Sources.Length == 0 && inactive.SilenceFallback == null,
                    "a confirmed inactive reread keeps automatic screen-off allowed");

                version.Invalidate();
                InvokeMonitor(monitor, "CoreAudioChanged");
                AudioSnapshot active = monitor.Latest;
                AudioSource resumed = FindSource(active, @"C:\fake-audio\whitelisted.exe");
                Check(resumed != null && resumed.Evidence == AudioPlaybackEvidence.Unconfirmed &&
                    !active.IsTransientRecheck(resumed),
                    "the same session becomes protected immediately when its activity notification arrives");
            }
            finally
            {
                reader.ReleaseSecondRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                reader.Dispose();
            }
        }

        private static void SamePathInactiveDoesNotMaskActiveSilenceChecks()
        {
            var activeVersion = new AudioEvidenceVersion();
            var inactiveVersion = new AudioEvidenceVersion();
            inactiveVersion.Invalidate();
            AudioSnapshot scoped = SamePathInactiveAndActiveSources(activeVersion, inactiveVersion);
            var monitor = new AudioMonitor(() => new FixedAudioReader(scoped), 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "same-path fixture publishes one active and one inactive assertion");
                AudioSnapshot quiet = monitor.Latest;
                Check(quiet.SuppressedBySilence &&
                    FindSource(quiet, @"C:\fake-audio\shared.exe") == null,
                    "a current inactive assertion does not release the same path's current active silence");

                activeVersion.Invalidate();
                InvokeMonitor(monitor, "CoreAudioChanged");
                AudioSnapshot revoked = monitor.Latest;
                AudioSource source = FindSource(revoked, @"C:\fake-audio\shared.exe");
                Check(source != null && source.Evidence == AudioPlaybackEvidence.Unconfirmed,
                    "the active assertion can still revoke silence while another session is inactive");
            }
            finally
            {
                monitor.Dispose();
                JoinMonitor(monitor);
            }
        }

        private static void NewSessionBeforeReadChecks(bool revealsPlayback)
        {
            var player = Snapshot(AudioPlaybackEvidence.Signal).Sources[0];
            var options = new PlaybackOptions { WhitelistPaths = new[] { player.ExePath } };
            var reader = new EpochMonitorReader(false, emptyAfterFirst: !revealsPlayback);
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "new-session fixture publishes a known empty snapshot");
                long time = 0;
                var countdown = new AutoOffTiming(() => time);
                time = 4000;
                monitor.RequestRefresh();
                Check(reader.SecondReadEntered.WaitOne(3000), "the read in progress has not seen the new session");
                InvokeMonitor(monitor, "CoreAudioUnverifiedChanged");

                AudioSnapshot latest = monitor.Latest;
                var pending = PlaybackProtection.Classify(latest, options, 10000, false);
                Check(latest.Known && latest.Sources.Length == 0 && pending.Blocked && pending.RecheckingAudio,
                    "an unattributed new session vetoes automatic off even with an empty cached source list");
                Check(!PlaybackProtection.Classify(latest, new PlaybackOptions(), 10000, false).Blocked,
                    "a pending new session cannot protect with an empty whitelist");
                var cappedOptions = new PlaybackOptions { PlaybackLimitMinutes = 1, WhitelistPaths = options.WhitelistPaths };
                Check(!PlaybackProtection.Classify(latest, cappedOptions, 60000, false).Blocked,
                    "a pending new session does not extend the elapsed playback cap");
                countdown.EvaluatePlayback(10000, pending);

                reader.ReleaseSecondRead.Set();
                Check(reader.ThirdReadEntered.WaitOne(3000), "the interrupted read is followed by a fresh read");
                if (!revealsPlayback)
                    Check(PlaybackProtection.Classify(monitor.Latest, options, 10000, false).RecheckingAudio,
                        "an interrupted empty read cannot clear the pending new-session protection");
                reader.ReleaseThirdRead.Set();
                Check(SpinWait.SpinUntil(() => !monitor.IsReading && !monitor.Latest.IsRecheckingSessions, 3000),
                    "the completed reread clears the pending notification");
                var settled = PlaybackProtection.Classify(monitor.Latest, options, 10000, false);
                time = 4500;
                if (revealsPlayback)
                    Check(settled.Blocked && !settled.RecheckingAudio && !settled.PlaybackUnconfirmed,
                        "the newly confirmed allowlisted signal holds normal playback protection");
                else
                    Check(!settled.Blocked && countdown.EvaluatePlayback(10000, settled).IdleMilliseconds == 4000,
                        "a new session with no matching sound preserves the elapsed countdown");
            }
            finally
            {
                reader.ReleaseSecondRead.Set();
                reader.ReleaseThirdRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                reader.Dispose();
            }
        }

        private static void VisibleUnconfirmedNotificationChecks()
        {
            var reader = new FixedAudioReader(Snapshot(AudioPlaybackEvidence.Unconfirmed));
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "visible-unconfirmed fixture publishes an ordinary protected source");
                InvokeMonitor(monitor, "CoreAudioUnverifiedChanged");
                AudioSnapshot latest = monitor.Latest;
                AudioSource ordinary = FindSource(latest, @"C:\fake-audio\player.exe");
                Check(ordinary != null && !latest.IsTransientRecheck(ordinary) &&
                    latest.IsRecheckingSessions,
                    "an unrelated new-session notification is pending without relabeling an already visible Unconfirmed source");
            }
            finally
            {
                monitor.Dispose();
                JoinMonitor(monitor);
            }
        }

        private static void VisibleUnconfirmedDuringInterruptedReadChecks()
        {
            const string activePath = @"C:\fake-audio\player.exe";
            const string silentPath = @"C:\fake-audio\quiet.exe";
            var reader = new EpochMonitorReader(true, readSuppressed: () => {
                AudioSnapshot snapshot = Snapshot(AudioPlaybackEvidence.Unconfirmed);
                snapshot.Sources = new[] { snapshot.Sources[0], new AudioSource {
                    ExePath = silentPath, DisplayName = "Quiet", SessionCount = 1,
                    ProcessIds = new[] { 43 }, Evidence = AudioPlaybackEvidence.Silent
                } };
                return MediaPauseFilter.Apply(snapshot, null, null, 0);
            });
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "interrupted mixed reread fixture starts with ordinary and hidden sources");
                monitor.RequestRefresh();
                Check(reader.SecondReadEntered.WaitOne(3000), "mixed fixture starts a full reread");
                InvokeMonitor(monitor, "CoreAudioUnverifiedChanged");
                reader.ReleaseSecondRead.Set();
                Check(reader.ThirdReadEntered.WaitOne(3000), "mixed fixture starts the replacement reread");

                AudioSnapshot snapshot = monitor.Latest;
                AudioSource active = FindSource(snapshot, activePath);
                AudioSource quiet = FindSource(snapshot, silentPath);
                Check(active != null && active.Evidence == AudioPlaybackEvidence.Unconfirmed &&
                    !snapshot.IsTransientRecheck(active) && quiet != null && snapshot.IsTransientRecheck(quiet),
                    "an interrupted reread keeps the already visible source ordinary beside a transient quiet source");
            }
            finally
            {
                reader.ReleaseSecondRead.Set();
                reader.ReleaseThirdRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                reader.Dispose();
            }
        }

        private static void ConcurrentSignalProtectionChecks()
        {
            var version = new AudioEvidenceVersion();
            var reader = new SignalDuringNotificationReader(version);
            var monitor = new AudioMonitor(() => reader, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "concurrent-signal fixture publishes its quiet source");
                monitor.RequestRefresh();
                Check(reader.SecondReadEntered.WaitOne(3000),
                    "concurrent-signal fixture starts an overlapping full read");
                InvokeMonitor(monitor, "CoreAudioUnverifiedChanged");
                reader.ReleaseSecondRead.Set();
                Check(reader.ThirdReadEntered.WaitOne(3000),
                    "concurrent-signal fixture schedules the replacement read");

                version.Invalidate();
                InvokeMonitor(monitor, "CoreAudioChanged");
                AudioSnapshot latest = monitor.Latest;
                AudioSource signal = FindSource(latest, @"C:\fake-audio\new.exe");
                AudioSource quiet = FindSource(latest, @"C:\fake-audio\whitelisted.exe");
                Check(signal != null && signal.Evidence == AudioPlaybackEvidence.Signal,
                    "measured signal survives the overlapping notification");
                Check(quiet != null && quiet.Evidence == AudioPlaybackEvidence.Unconfirmed &&
                    latest.IsRecheckingSessions && !latest.IsTransientRecheck(quiet),
                    "prior per-source silence remains protected beside the measured signal while the new session is pending");
            }
            finally
            {
                reader.ReleaseSecondRead.Set();
                reader.ReleaseThirdRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                reader.Dispose();
            }
        }

        private static void SettledSnapshotMarkerChecks()
        {
            Check(!AudioSnapshot.Unknown("simulated failure").IsRecheckingSessions,
                "ordinary audio failure never uses the transient session-reread marker");

            var unconfirmed = new FixedAudioReader(Snapshot(AudioPlaybackEvidence.Unconfirmed));
            var monitor = new AudioMonitor(() => unconfirmed, 60000, 10000);
            try
            {
                bool settled = SpinWait.SpinUntil(() => {
                    AudioSnapshot latest = monitor.Latest;
                    return monitor.HasSnapshot && latest.Known &&
                        latest.Sources != null && latest.Sources.Length == 1 &&
                        !latest.IsRecheckingSessions &&
                        !latest.IsTransientRecheck(latest.Sources[0]);
                }, 3000);
                Check(settled,
                    "a settled unconfirmed source keeps the original long-term protection semantics");
            }
            finally
            {
                monitor.Dispose();
                JoinMonitor(monitor);
            }

            var blocking = new LeaseBlockingReader();
            monitor = new AudioMonitor(() => blocking, 60000, 100);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "timeout marker fixture publishes its initial snapshot");
                monitor.RequestRefresh();
                Check(blocking.SecondReadEntered.WaitOne(3000), "timeout marker fixture blocks its reread");
                Check(SpinWait.SpinUntil(() => !monitor.Latest.Known, 3000) &&
                    !monitor.Latest.IsRecheckingSessions,
                    "a timed-out reread remains ordinary unknown without the transient marker");
            }
            finally
            {
                blocking.ReleaseSecondRead.Set();
                monitor.Dispose();
                JoinMonitor(monitor);
                blocking.Dispose();
            }

            var failure = new FailAfterFirstReader();
            monitor = new AudioMonitor(() => failure, 60000, 10000);
            try
            {
                Check(SpinWait.SpinUntil(() => monitor.HasSnapshot, 3000),
                    "read-failure marker fixture publishes its initial snapshot");
                monitor.RequestRefresh();
                Check(failure.SecondReadEntered.WaitOne(3000), "read-failure marker fixture starts its reread");
                Check(SpinWait.SpinUntil(() => !monitor.Latest.Known, 3000) &&
                    !monitor.Latest.IsRecheckingSessions,
                    "a failed reread remains ordinary unknown without the transient marker");
            }
            finally
            {
                monitor.Dispose();
                JoinMonitor(monitor);
            }
        }

        private static void JoinMonitor(AudioMonitor monitor)
        {
            var field=typeof(AudioMonitor).GetField("worker",BindingFlags.NonPublic|BindingFlags.Instance);
            var worker=(Thread)field.GetValue(monitor);
            Check(worker.Join(3000),"audio monitor worker exits after silence checks");
        }

        private static void InvokeMonitor(AudioMonitor monitor, string methodName)
        {
            typeof(AudioMonitor).GetMethod(methodName,BindingFlags.NonPublic|BindingFlags.Instance)
                .Invoke(monitor,null);
        }

        private static AudioSnapshot SuppressedSnapshot()
        {
            return MediaPauseFilter.Apply(Snapshot(AudioPlaybackEvidence.Silent), null, null, 0);
        }

        private static AudioSnapshot SuppressedSnapshot(AudioEvidenceVersion version)
        {
            return SilentSources(version);
        }

        private static AudioSource FindSource(AudioSnapshot snapshot, string path)
        {
            foreach (AudioSource source in snapshot.Sources ?? new AudioSource[0])
                if (source != null && String.Equals(source.ExePath, path, StringComparison.OrdinalIgnoreCase))
                    return source;
            return null;
        }

        private static AudioSnapshot SilentSources(params AudioEvidenceVersion[] versions)
        {
            string[] paths = versions.Length == 1
                ? new[] { @"C:\fake-audio\whitelisted.exe" }
                : new[] { @"C:\fake-audio\whitelisted.exe", @"C:\fake-audio\unrelated.exe" };
            var sources = new List<AudioSource>();
            var evidence = new List<AudioSilentSourceEvidence>();
            for (int i = 0; i < versions.Length; i++)
            {
                sources.Add(new AudioSource {
                    ExePath = paths[i],
                    DisplayName = i == 0 ? "Whitelisted" : "Unrelated",
                    SessionCount = 1,
                    ProcessIds = new[] { 41 + i },
                    Evidence = AudioPlaybackEvidence.Silent
                });
                evidence.Add(new AudioSilentSourceEvidence(paths[i],
                    new[] { new AudioEvidenceAssertion(versions[i], versions[i].Revision) }, sources[i]));
            }
            var snapshot = new AudioSnapshot {
                Known = true,
                SampleUtc = DateTime.UtcNow,
                SampleTicks = System.Diagnostics.Stopwatch.GetTimestamp(),
                HasMonotonicSample = true,
                Sources = sources.ToArray(),
                SilentEvidenceBySource = evidence.ToArray()
            };
            return MediaPauseFilter.Apply(snapshot, null, null, 0);
        }

        private static AudioSnapshot InactiveSources(AudioEvidenceVersion version)
        {
            var source = new AudioSource {
                ExePath = @"C:\fake-audio\whitelisted.exe",
                DisplayName = "Whitelisted",
                SessionCount = 1,
                ProcessIds = new[] { 41 },
                Evidence = AudioPlaybackEvidence.Unconfirmed
            };
            var snapshot = Snapshot(AudioPlaybackEvidence.Unconfirmed).WithSources(new AudioSource[0]);
            snapshot.InactiveEvidenceBySource = new[] {
                new AudioInactiveSourceEvidence(source.ExePath, source,
                    new[] { new AudioEvidenceAssertion(version, version.Revision) })
            };
            return snapshot;
        }

        private static AudioSnapshot SamePathInactiveAndActiveSources(
            AudioEvidenceVersion activeVersion, AudioEvidenceVersion inactiveVersion)
        {
            var source = new AudioSource {
                ExePath = @"C:\fake-audio\shared.exe",
                DisplayName = "Shared",
                SessionCount = 2,
                ProcessIds = new[] { 51, 52 },
                Evidence = AudioPlaybackEvidence.Silent
            };
            var snapshot = new AudioSnapshot {
                Known = true,
                SampleUtc = DateTime.UtcNow,
                SampleTicks = System.Diagnostics.Stopwatch.GetTimestamp(),
                HasMonotonicSample = true,
                Sources = new[] { source },
                SilentEvidenceBySource = new[] {
                    new AudioSilentSourceEvidence(source.ExePath, new[] {
                        new AudioEvidenceAssertion(activeVersion, activeVersion.Revision),
                        new AudioEvidenceAssertion(inactiveVersion, inactiveVersion.Revision - 1)
                    }, source)
                },
                InactiveEvidenceBySource = new[] {
                    new AudioInactiveSourceEvidence(source.ExePath, source, new[] {
                        new AudioEvidenceAssertion(inactiveVersion, inactiveVersion.Revision)
                    })
                }
            };
            return MediaPauseFilter.Apply(snapshot, null, null, 0);
        }

        private static bool IsRestoredPending(AudioSnapshot snapshot)
        {
            return snapshot.Known && !snapshot.SuppressedBySilence && snapshot.Sources.Length == 1 &&
                snapshot.Sources[0].Evidence == AudioPlaybackEvidence.Unconfirmed;
        }

        private static AudioSnapshot Snapshot(AudioPlaybackEvidence evidence)
        {
            return new AudioSnapshot{Known=true,SampleUtc=DateTime.UtcNow,
                SampleTicks=System.Diagnostics.Stopwatch.GetTimestamp(),HasMonotonicSample=true,Sources=new[]{
                new AudioSource{ExePath=@"C:\fake-audio\player.exe",DisplayName="Player",SessionCount=1,
                    ProcessIds=new[]{42},Evidence=evidence}}};
        }

        private sealed class Resolver:IMediaSourceResolver
        {
            public bool TryResolve(AudioSource source,out string appId)
            {
                appId=String.Equals(source.ExePath,@"C:\fake-audio\player.exe",StringComparison.OrdinalIgnoreCase)
                    ?"Player":null;
                return appId!=null;
            }
        }

        private sealed class AlwaysPlayerResolver:IMediaSourceResolver
        {
            internal int Calls;
            public bool TryResolve(AudioSource source,out string appId)
            { Calls++;appId="Player";return true; }
        }

        private sealed class ClockBox { internal long Now; }

        private sealed class AdvancingResolver:IMediaSourceResolver
        {
            private readonly ClockBox clock;
            internal AdvancingResolver(ClockBox clock){this.clock=clock;}
            public bool TryResolve(AudioSource source,out string appId)
            {
                clock.Now=3001;
                appId="Player";
                return true;
            }
        }

        private sealed class FixedAudioReader:IAudioReader
        {
            private readonly AudioSnapshot snapshot;
            internal FixedAudioReader(AudioSnapshot snapshot){this.snapshot=snapshot;}
            public AudioSnapshot Read(){return snapshot;}
            public void Dispose(){}
        }

        private sealed class FixedMediaReader:IMediaStateReader
        {
            private readonly MediaStateSnapshot snapshot;
            internal int Reads;
            internal FixedMediaReader(MediaStateSnapshot snapshot){this.snapshot=snapshot;}
            public MediaStateSnapshot Read(){Reads++;return snapshot;}
            public void Dispose(){}
        }

        private sealed class ProbeReader:IAudioReader,IAudioEvidenceSampler
        {
            internal int Reads,Samples,Disposed;
            public bool HasActiveSessions { get { return true; } }
            public AudioSnapshot Read()
            {
                Interlocked.Increment(ref Reads);
                return Snapshot(AudioPlaybackEvidence.Unconfirmed);
            }
            public AudioEvidenceSample SampleEvidence()
            {
                return new AudioEvidenceSample {
                    Change = Interlocked.Increment(ref Samples)==2
                        ? AudioEvidenceSampleChange.SilenceStarted
                        : AudioEvidenceSampleChange.Stable,
                    StartedMilliseconds = MediaClock.Milliseconds()
                };
            }
            public void Dispose() { Interlocked.Exchange(ref Disposed,1); }
        }

        private sealed class LeaseBlockingReader:IAudioReader,IAudioEvidenceSampler
        {
            private int reads;
            internal readonly ManualResetEvent SecondReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseSecondRead=new ManualResetEvent(false);
            public bool HasActiveSessions { get { return true; } }
            public AudioSnapshot Read()
            {
                if(Interlocked.Increment(ref reads)==2){
                    SecondReadEntered.Set();
                    ReleaseSecondRead.WaitOne(5000);
                }
                return SuppressedSnapshot();
            }
            public AudioEvidenceSample SampleEvidence()
            {
                return new AudioEvidenceSample{
                    Change=AudioEvidenceSampleChange.Stable,
                    StartedMilliseconds=MediaClock.Milliseconds()};
            }
            public void Dispose(){ReleaseSecondRead.Set();}
        }

        private sealed class ScopedBlockingReader:IAudioReader,IAudioEvidenceSampler
        {
            private readonly AudioEvidenceVersion whitelist;
            private readonly AudioEvidenceVersion unrelated;
            private int reads;
            internal readonly ManualResetEvent SecondReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseSecondRead=new ManualResetEvent(false);
            internal readonly ManualResetEvent ThirdReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseThirdRead=new ManualResetEvent(false);
            internal ScopedBlockingReader(AudioEvidenceVersion whitelist, AudioEvidenceVersion unrelated)
            {
                this.whitelist=whitelist;
                this.unrelated=unrelated;
            }
            public bool HasActiveSessions { get { return false; } }
            public AudioSnapshot Read()
            {
                int current=Interlocked.Increment(ref reads);
                if(current==2){
                    SecondReadEntered.Set();
                    ReleaseSecondRead.WaitOne(5000);
                    return Snapshot(AudioPlaybackEvidence.Unconfirmed).WithSources(new AudioSource[0]);
                }
                if(current>=3){
                    ThirdReadEntered.Set();
                    ReleaseThirdRead.WaitOne(5000);
                }
                return SilentSources(whitelist,unrelated);
            }
            public AudioEvidenceSample SampleEvidence()
            {
                return new AudioEvidenceSample{
                    Change=AudioEvidenceSampleChange.Stable,
                    StartedMilliseconds=MediaClock.Milliseconds()};
            }
            public void Dispose(){ReleaseSecondRead.Set();ReleaseThirdRead.Set();}
        }

        private sealed class LeaseRenewingReader:IAudioReader,IAudioEvidenceSampler
        {
            private readonly AudioEvidenceVersion version;
            internal LeaseRenewingReader(AudioEvidenceVersion version){this.version=version;}
            public bool HasActiveSessions { get { return true; } }
            public AudioSnapshot Read(){return SuppressedSnapshot(version);}
            public AudioEvidenceSample SampleEvidence()
            {
                return new AudioEvidenceSample{
                    Change=AudioEvidenceSampleChange.Stable,
                    StartedMilliseconds=MediaClock.Milliseconds()};
            }
            public void Dispose(){}
        }

        private sealed class EpochMonitorReader:IAudioReader,IAudioEvidenceSampler
        {
            private int reads;
            private readonly bool suppressed;
            private readonly bool emptyAfterFirst;
            private readonly Func<AudioSnapshot> readSuppressed;
            internal EpochMonitorReader(bool suppressed, bool emptyAfterFirst = false,
                Func<AudioSnapshot> readSuppressed = null)
            {
                this.suppressed = suppressed;
                this.emptyAfterFirst = emptyAfterFirst;
                this.readSuppressed = readSuppressed ?? SuppressedSnapshot;
            }
            internal readonly ManualResetEvent SecondReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseSecondRead=new ManualResetEvent(false);
            internal readonly ManualResetEvent ThirdReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseThirdRead=new ManualResetEvent(false);
            public bool HasActiveSessions { get { return false; } }
            public AudioSnapshot Read()
            {
                int current=Interlocked.Increment(ref reads);
                if (current == 1)
                {
                    if (suppressed) return readSuppressed();
                    return EmptySnapshot();
                }
                if(current==2){
                    SecondReadEntered.Set();
                    ReleaseSecondRead.WaitOne(5000);
                    return emptyAfterFirst ? EmptySnapshot() :
                        suppressed ? readSuppressed() : Snapshot(AudioPlaybackEvidence.Signal);
                }
                ThirdReadEntered.Set();
                ReleaseThirdRead.WaitOne(5000);
                return emptyAfterFirst ? EmptySnapshot() :
                    suppressed ? readSuppressed() : Snapshot(AudioPlaybackEvidence.Signal);
            }
            private static AudioSnapshot EmptySnapshot()
            {
                return Snapshot(AudioPlaybackEvidence.Unconfirmed).WithSources(new AudioSource[0]);
            }
            public AudioEvidenceSample SampleEvidence()
            {
                return new AudioEvidenceSample{
                    Change=AudioEvidenceSampleChange.Stable,
                    StartedMilliseconds=MediaClock.Milliseconds()};
            }
            public void Dispose(){ReleaseSecondRead.Set();ReleaseThirdRead.Set();}
        }

        private sealed class FastRevokeReader:IAudioReader,IAudioEvidenceSampler
        {
            private int reads;
            private readonly bool invalidateWhitelist;
            private readonly AudioEvidenceVersion recovered = new AudioEvidenceVersion();
            private readonly AudioEvidenceVersion quiet = new AudioEvidenceVersion();
            internal readonly ManualResetEvent SecondReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseSecondRead=new ManualResetEvent(false);
            internal FastRevokeReader(bool invalidateWhitelist=true){this.invalidateWhitelist=invalidateWhitelist;}
            public bool HasActiveSessions { get { return true; } }
            public AudioSnapshot Read()
            {
                if(Interlocked.Increment(ref reads)==2){
                    SecondReadEntered.Set();
                    ReleaseSecondRead.WaitOne(5000);
                }
                return SilentSources(recovered, quiet);
            }
            public AudioEvidenceSample SampleEvidence()
            {
                if (Interlocked.CompareExchange(ref reads, 0, 0) == 1)
                    (invalidateWhitelist ? recovered : quiet).Invalidate();
                return new AudioEvidenceSample{
                    Change=AudioEvidenceSampleChange.SilenceEnded,
                    StartedMilliseconds=MediaClock.Milliseconds()};
            }
            public void Dispose(){ReleaseSecondRead.Set();}
        }

        private sealed class RecentlyInactiveReader:IAudioReader,IAudioEvidenceSampler
        {
            private readonly AudioEvidenceVersion version;
            private int reads;
            internal readonly ManualResetEvent SecondReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseSecondRead=new ManualResetEvent(false);
            internal readonly ManualResetEvent ThirdReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseThirdRead=new ManualResetEvent(false);
            internal RecentlyInactiveReader(AudioEvidenceVersion version){this.version=version;}
            public bool HasActiveSessions { get { return false; } }
            public AudioSnapshot Read()
            {
                int current=Interlocked.Increment(ref reads);
                if(current==1)return SilentSources(version);
                if(current==2){
                    SecondReadEntered.Set();
                    ReleaseSecondRead.WaitOne(5000);
                }
                else if(current==3){
                    ThirdReadEntered.Set();
                    ReleaseThirdRead.WaitOne(5000);
                }
                return Snapshot(AudioPlaybackEvidence.Unconfirmed).WithSources(new AudioSource[0]);
            }
            public AudioEvidenceSample SampleEvidence()
            {
                return new AudioEvidenceSample{
                    Change=AudioEvidenceSampleChange.Stable,
                    StartedMilliseconds=MediaClock.Milliseconds()};
            }
            public void Dispose(){ReleaseSecondRead.Set();ReleaseThirdRead.Set();}
        }

        private sealed class PersistentSilentReader:IAudioReader,IAudioEvidenceSampler
        {
            private readonly AudioEvidenceVersion version;
            private int reads;
            internal readonly ManualResetEvent SecondReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseSecondRead=new ManualResetEvent(false);
            internal PersistentSilentReader(AudioEvidenceVersion version){this.version=version;}
            public bool HasActiveSessions { get { return false; } }
            public AudioSnapshot Read()
            {
                if(Interlocked.Increment(ref reads)==1){
                    AudioSnapshot initial=SilentSources(version);
                    initial.Sources=new[]{
                        new AudioSource{ExePath=@"C:\fake-audio\old-signal.exe",DisplayName="Old signal",
                            SessionCount=1,ProcessIds=new[]{77},Evidence=AudioPlaybackEvidence.Signal}
                    };
                    return initial;
                }
                if(Interlocked.CompareExchange(ref reads,0,0)==2){
                    SecondReadEntered.Set();
                    ReleaseSecondRead.WaitOne(5000);
                }
                return SilentSources(version);
            }
            public AudioEvidenceSample SampleEvidence()
            {
                return new AudioEvidenceSample{
                    Change=AudioEvidenceSampleChange.Stable,
                    StartedMilliseconds=MediaClock.Milliseconds()};
            }
            public void Dispose(){ReleaseSecondRead.Set();}
        }

        private sealed class InactiveCleanReader:IAudioReader,IAudioEvidenceSampler
        {
            private readonly AudioEvidenceVersion version;
            private int reads;
            internal readonly ManualResetEvent SecondReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseSecondRead=new ManualResetEvent(false);
            internal InactiveCleanReader(AudioEvidenceVersion version){this.version=version;}
            public bool HasActiveSessions { get { return false; } }
            public AudioSnapshot Read()
            {
                if(Interlocked.Increment(ref reads)==1)return SilentSources(version);
                if(Interlocked.CompareExchange(ref reads,0,0)==2){
                    SecondReadEntered.Set();
                    ReleaseSecondRead.WaitOne(5000);
                }
                return InactiveSources(version);
            }
            public AudioEvidenceSample SampleEvidence()
            {
                return new AudioEvidenceSample{
                    Change=AudioEvidenceSampleChange.Stable,
                    StartedMilliseconds=MediaClock.Milliseconds()};
            }
            public void Dispose(){ReleaseSecondRead.Set();}
        }

        private sealed class SignalDuringNotificationReader:IAudioReader,IAudioEvidenceSampler
        {
            private readonly AudioEvidenceVersion version;
            private int reads;
            internal readonly ManualResetEvent SecondReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseSecondRead=new ManualResetEvent(false);
            internal readonly ManualResetEvent ThirdReadEntered=new ManualResetEvent(false);
            internal readonly ManualResetEvent ReleaseThirdRead=new ManualResetEvent(false);
            internal SignalDuringNotificationReader(AudioEvidenceVersion version){this.version=version;}
            public bool HasActiveSessions { get { return false; } }
            public AudioSnapshot Read()
            {
                int current=Interlocked.Increment(ref reads);
                if(current==1)return SilentSources(version);
                if(current==2){
                    SecondReadEntered.Set();
                    ReleaseSecondRead.WaitOne(5000);
                }
                else if(current==3){
                    ThirdReadEntered.Set();
                    ReleaseThirdRead.WaitOne(5000);
                }
                AudioSnapshot signal=Snapshot(AudioPlaybackEvidence.Signal);
                signal.Sources[0].ExePath=@"C:\fake-audio\new.exe";
                signal.Sources[0].DisplayName="New";
                signal.Sources[0].ProcessIds=new[]{99};
                return signal;
            }
            public AudioEvidenceSample SampleEvidence()
            {
                return new AudioEvidenceSample{
                    Change=AudioEvidenceSampleChange.Stable,
                    StartedMilliseconds=MediaClock.Milliseconds()};
            }
            public void Dispose(){ReleaseSecondRead.Set();ReleaseThirdRead.Set();}
        }

        private sealed class FailAfterFirstReader:IAudioReader
        {
            private int reads;
            internal readonly ManualResetEvent SecondReadEntered=new ManualResetEvent(false);
            public AudioSnapshot Read()
            {
                int current = Interlocked.Increment(ref reads);
                if (current == 1) return Snapshot(AudioPlaybackEvidence.Unconfirmed);
                SecondReadEntered.Set();
                throw new COMException("simulated read failure", unchecked((int)0x80004005));
            }
            public void Dispose(){}
        }

        private sealed class Endpoint:IDisposable
        {
            private readonly object value;
            private readonly MethodInfo collect;
            private readonly MethodInfo sample;
            private readonly PropertyInfo hasActiveSessions;
            private readonly FieldInfo sessions;
            internal Endpoint(Manager manager,Action changed):this(manager,changed,null){}
            internal Endpoint(Manager manager,Action changed,Func<long> clock){
                Type type=typeof(CoreAudioReader).GetNestedType("Endpoint",BindingFlags.NonPublic);
                object[] arguments=clock==null
                    ?new object[]{new Device(manager),changed}
                    :new object[]{new Device(manager),changed,clock};
                value=Activator.CreateInstance(type,BindingFlags.NonPublic|BindingFlags.Instance,null,arguments,null);
                collect=type.GetMethod("Collect",BindingFlags.NonPublic|BindingFlags.Instance);
                sample=type.GetMethod("SampleEvidence",BindingFlags.NonPublic|BindingFlags.Instance);
                hasActiveSessions=type.GetProperty("HasActiveSessions",BindingFlags.NonPublic|BindingFlags.Instance);
                sessions=type.GetField("sessions",BindingFlags.NonPublic|BindingFlags.Instance);
            }
            internal AudioSnapshot Read(){
                var source=new CoreAudioReader.SourceCollection(delegate(uint pid,out long created){created=1;return @"C:\fake-audio\player.exe";});
                try{collect.Invoke(value,new object[]{source});}catch(TargetInvocationException ex){throw ex.InnerException;}
                return source.Build(new Dictionary<string,string>());
            }
            internal bool HasActiveSessions{get{return (bool)hasActiveSessions.GetValue(value,null);}}
            internal AudioEvidenceSample SampleEvidence(long now){
                try{
                    var result=(AudioEvidenceSample)sample.Invoke(value,new object[]{now,true});
                    return result.Change==AudioEvidenceSampleChange.Stable
                        ?(AudioEvidenceSample)sample.Invoke(value,new object[]{now,false})
                        :result;
                }catch(TargetInvocationException ex){throw ex.InnerException;}
            }
            internal AudioPlaybackEvidence Evidence{
                get{
                    object tracker=RetainedSessionField("Evidence");
                    return (AudioPlaybackEvidence)tracker.GetType().GetProperty("Evidence",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(tracker,null);
                }
            }
            internal long SessionEvidenceVersion{
                get{
                    object version=RetainedSessionField("EvidenceVersion");
                    return (long)version.GetType().GetProperty("Revision",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(version,null);
                }
            }
            internal AudioEvidenceVersion EvidenceVersionObject{
                get{return (AudioEvidenceVersion)RetainedSessionField("EvidenceVersion");}
            }
            private object RetainedSessionField(string name){
                object dictionary=sessions.GetValue(value);
                var values=(System.Collections.IEnumerable)dictionary.GetType().GetProperty("Values").GetValue(dictionary,null);
                foreach(object session in values)
                    return session.GetType().GetField(name,BindingFlags.NonPublic|BindingFlags.Instance).GetValue(session);
                throw new InvalidOperationException("No retained session");
            }
            public void Dispose(){((IDisposable)value).Dispose();}
        }
        private sealed class Device:AudioNative.IMMDevice
        {
            private readonly Manager manager;internal Device(Manager manager){this.manager=manager;}
            public int Activate(ref Guid iid,uint context,IntPtr parameters,out object result){result=manager;return 0;}
            public int OpenPropertyStore(uint access,out IntPtr value){value=IntPtr.Zero;throw new NotSupportedException();}
            public int GetId(out string id){id="fake-endpoint";return 0;}
            public int GetState(out uint state){state=1;return 0;}
        }
        private sealed class Manager:AudioNative.IAudioSessionManager2
        {
            internal readonly List<Control> Items=new List<Control>();
            internal AudioNative.IAudioSessionNotification Sink;
            internal int Enumerations,Counts,Unregisters;internal bool FailCount;internal Action OnCount;
            internal Manager(Control control){Items.Add(control);}
            internal void Announce(Control control){if(!Items.Contains(control))Items.Add(control);if(Sink!=null)Sink.OnSessionCreated(control);}
            public int GetSessionEnumerator(out AudioNative.IAudioSessionEnumerator result){Enumerations++;result=new Enumeration(this,Items.ToArray());return 0;}
            public int RegisterSessionNotification(AudioNative.IAudioSessionNotification sink){Sink=sink;return 0;}
            public int UnregisterSessionNotification(AudioNative.IAudioSessionNotification sink){Unregisters++;Sink=null;return 0;}
            public int GetAudioSessionControl(ref Guid id,uint flags,out AudioNative.IAudioSessionControl control){control=null;throw new NotSupportedException();}
            public int GetSimpleAudioVolume(ref Guid id,uint flags,out IntPtr value){value=IntPtr.Zero;throw new NotSupportedException();}
            public int RegisterDuckNotification(string id,IntPtr notification){throw new NotSupportedException();}
            public int UnregisterDuckNotification(IntPtr notification){throw new NotSupportedException();}
        }
        private sealed class Enumeration:AudioNative.IAudioSessionEnumerator
        {
            private readonly Manager manager;private readonly Control[] values;
            internal Enumeration(Manager manager,Control[] values){this.manager=manager;this.values=values;}
            public int GetCount(out int count){manager.Counts++;count=values.Length;if(manager.FailCount)return unchecked((int)0x80004005);if(manager.OnCount!=null){var action=manager.OnCount;manager.OnCount=null;action();}return 0;}
            public int GetSession(int index,out AudioNative.IAudioSessionControl control){control=values[index];return 0;}
        }
        private class Control:AudioNative.IAudioSessionControl,AudioNative.IAudioSessionControl2
        {
            private readonly string id;private AudioNative.IAudioSessionEvents sink;
            internal int State,StateReads,Registers,Unregisters;internal bool FailState,SystemSounds;
            internal Control(string id,int state){this.id=id;State=state;}
            internal AudioNative.IAudioSessionEvents EventSink{get{return sink;}}
            internal void NotifyState(){if(sink!=null)sink.OnStateChanged(State);}
            public int GetState(out int state){StateReads++;state=State;return FailState?unchecked((int)0x80004005):0;}
            public int GetSessionIdentifier(out string value){value=id;return 0;}
            public int GetSessionInstanceIdentifier(out string value){value=id;return 0;}
            public int GetProcessId(out uint pid){pid=101;return 0;}
            public int IsSystemSoundsSession(){return SystemSounds?0:1;}
            public int SetDuckingPreference(bool value){return 0;}
            public int RegisterAudioSessionNotification(AudioNative.IAudioSessionEvents value){Registers++;sink=value;return 0;}
            public int UnregisterAudioSessionNotification(AudioNative.IAudioSessionEvents value){Unregisters++;sink=null;return 0;}
            public int GetDisplayName(out string value){value=id;return 0;}
            public int SetDisplayName(string value,ref Guid context){return 0;}
            public int GetIconPath(out string value){value="";return 0;}
            public int SetIconPath(string value,ref Guid context){return 0;}
            public int GetGroupingParam(out Guid value){value=Guid.Empty;return 0;}
            public int SetGroupingParam(ref Guid value,ref Guid context){return 0;}
        }

        private sealed class MeterControl:Control,AudioNative.IAudioMeterInformation
        {
            internal int MeterReads;internal float Peak;internal bool Fail;internal Action OnRead;
            internal MeterControl(string id,int state):base(id,state){}
            public int GetPeakValue(out float peak){
                MeterReads++;if(OnRead!=null)OnRead();peak=Peak;
                return Fail?unchecked((int)0x80004005):0;
            }
            public int GetMeteringChannelCount(out uint count){count=1;return 0;}
            public int GetChannelsPeakValues(uint count,float[] values){if(count>0)values[0]=Peak;return 0;}
            public int QueryHardwareSupport(out uint mask){mask=1;return 0;}
        }
    }
}
