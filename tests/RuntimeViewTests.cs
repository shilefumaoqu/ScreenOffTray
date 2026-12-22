using System;
using System.Reflection;
using System.Runtime.Serialization;
using System.Net.Http;
using System.Windows.Forms;
using ScreenOffTray.Playback;
using ScreenOffTray.SettingsTransport;
using ScreenOffTray.Ui;
using OledPrototype;
namespace ScreenOffTray.Tests
{
    internal static class RuntimeViewTests
    {
        private static int checks;
        private const BindingFlags Fields=BindingFlags.Instance|BindingFlags.NonPublic;
        private static void Set(object owner,string name,object value){owner.GetType().GetField(name,Fields).SetValue(owner,value);}
        private static void Check(bool value,string name){if(!value)throw new Exception(name);checks++;Console.WriteLine("PASS "+name);}
        private sealed class Registrar:IHotkeyRegistrar {public bool TryRegister(int id,HotkeyBinding binding,out string error){throw new Exception("No registration allowed");}public bool Unregister(int id){throw new Exception("No registration allowed");}}
        private sealed class Evidence:IDisplayEvidenceStore {public DisplayEvidence Load(){return new DisplayEvidence{Observed="p",Completed="p",Checked=DateTime.UtcNow.ToString("o")};}public void Save(DisplayEvidence value){throw new Exception("No persistence allowed");}}
        private sealed class Clock:IAutoSetupClock {public long Now;public long Milliseconds{get{return Now;}}}
        private sealed class Scheduler:IAutoSetupScheduler
        {
            private sealed class Deadline:IDisposable {public void Dispose(){}}
            public IDisposable Schedule(Action action,int ms){return new Deadline();}
        }
        private sealed class Http:HttpMessageHandler {protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,System.Threading.CancellationToken token){throw new Exception("No HTTP allowed");}}
        private static void CheckMultiScreenIdleTimer()
        {
            var time = new Clock();
            var display = new DisplaySetupResult {
                MultiScreenTrial = true, MultiScreenReady = true, PhysicalCount = 2,
                Profile = DisplayReadinessPolicy.MultiProfilePrefix + "fixture", Compatible = true, SceneObserved = true
            };
            var tray = (TrayApplicationContext)FormatterServices.GetUninitializedObject(typeof(TrayApplicationContext));
            var session = (OledSession)FormatterServices.GetUninitializedObject(typeof(OledSession));
            GC.SuppressFinalize(tray);
            GC.SuppressFinalize(session);
            using (var pulse = new System.Windows.Forms.Timer())
            using (var setup = new DisplaySetupState(a => a(), new Evidence(),
                () => { throw new Exception("No display writes"); }, () => display, time, new Scheduler())) {
                Set(setup, "<Result>k__BackingField", display);
                Set(setup, "readOnlyDesktopProfile", display.Profile);
                Set(setup, "readOnlyDesktopReady", true);
                Set(setup, "ready", true);
                var activity = new PhysicalActivityClock(() => time.Now);
                Set(session, "physicalActivity", activity);
                Set(session, "flow", new SessionFlow());
                Set(session, "stopBarrier", new RecoveryStopBarrier());
                Set(session, "clock", System.Diagnostics.Stopwatch.StartNew());
                Set(session, "hotkeys", new HotkeyRegistration(new Registrar(), HotkeyBinding.Default));
                Set(session, "displayReady", new Func<bool>(() => setup.IsReady));
                int requested = 0;
                int pendingVetoes = 0;
                session.AutomaticProtectionObserved += state => { if (state.RecheckingAudio) pendingVetoes++; };
                // Stand in for a notification between the timer tick and the session:
                // the real automatic session entry is reached, then stops before native work.
                Set(session, "automaticProtection", new Func<PlaybackProtectionState>(() => {
                    requested++;
                    return new PlaybackProtectionState(AutoOffPauseReason.Playback, false, "Player", true, true);
                }));
                Set(tray, "_session", session);
                Set(tray, "_setup", setup);
                var retry = new UnexpectedDisplayRetry();
                Set(tray, "_displayRetry", retry);
                typeof(OledSession).GetProperty("Supported", Fields).GetSetMethod(true).Invoke(session, new object[] { true });
                Set(session, "inputReady", true);
                Set(tray, "_migrationDone", true);
                Set(tray, "_timeoutMinutes", 1);
                Set(tray, "_keepAwakeRequested", true); // No OS power request in this fixture.
                var tick = typeof(TrayApplicationContext).GetMethod("CheckIdleState", Fields);
                Action poll = delegate {
                    Set(tray, "_autoTimingState", new AutoOffTimingResult(activity.IdleMilliseconds, AutoOffPauseReason.None));
                    tick.Invoke(tray, null);
                };
                time.Now = 59999;
                poll();
                Check(requested == 0, "two displays stay on before one full idle minute");
                time.Now++;
                retry.Arm(0, 0);
                typeof(TrayApplicationContext).GetMethod("PollDisplayRetry", Fields).Invoke(tray, null);
                Check(!retry.Pending && requested == 0, "a pending retry from a previous layout is cancelled on a verified multi-screen layout");
                poll();
                Check(requested == 1 && pendingVetoes == 1 && !session.IsBusy,
                    "automatic session entry vetoes a late audio recheck and returns the same pending verdict");
                Set(tray, "_paused", true);
                poll();
                Set(tray, "_paused", false);
                using (var editor = new SettingsPipeHost(a => a(), (p,c) => c(new Packet()), delegate {}, delegate {})) {
                    Set(tray, "_settingsHost", editor);
                    typeof(TrayApplicationContext).GetMethod("ShowSettings", Fields).Invoke(tray, null);
                    Check((bool)typeof(TrayApplicationContext).GetField("_keepAwakeRequested", Fields).GetValue(tray),
                        "opening Settings preserves an existing pre-off idle power hold");
                    poll();
                    Set(tray, "_settingsHost", null);
                }
                Check(requested == 2, "an open Settings window still permits multi-screen idle preparation");
                Set(tray, "_keepAwakeRequested", false);
                activity.Observe(false);
                poll();
                Check(requested == 2, "fresh physical activity restarts the multi-screen idle minute");
                time.Now += 60000;
                setup.SignalTopologyChange();
                Set(tray, "_keepAwakeRequested", false);
                poll();
                Check(requested == 2, "a changed layout cannot start an automatic multi-screen switch using old readiness");
                Set(setup, "verifiedTopologyVersion", setup.TopologyVersion);
                Set(tray, "_keepAwakeRequested", true);
                Set(session, "handoff", new RecoveryHandoff());
                Set(session, "heartbeat", pulse); // Deliberately never start a real timer or install input hooks.
                var manual = new ManualOffRequest(() => time.Now);
                Set(tray, "_manualOff", manual);
                var requiresFastPulse = typeof(TrayApplicationContext).GetMethod("RequiresFastPulse", Fields);
                session.FastPulseRequired = () => (bool)requiresFastPulse.Invoke(tray, null);
                session.RefreshPulseInterval();
                Check(pulse.Interval == 500, "verified desktop without pending work uses the idle pulse");
                Set(setup, "nextSceneCheck", time.Now + 2000);
                session.RefreshPulseInterval();
                Check(pulse.Interval == 100, "a scheduled desktop recheck keeps the fast pulse");
                Set(setup, "nextSceneCheck", -1L);
                manual.Begin(false, true, () => false, new int[0]);
                session.RefreshPulseInterval();
                Check(pulse.Interval == 100 && manual.Pending, "manual request waiting for verification keeps the fast pulse");
                manual.Cancel();
                retry.Arm(time.Now, 0);
                session.RefreshPulseInterval();
                Check(pulse.Interval == 100, "a pending unexpected display retry keeps the fast pulse");
                retry.Cancel();
                session.RefreshPulseInterval();
                Check(pulse.Interval == 500 && !pulse.Enabled, "finishing all tray tasks leaves a slow, unstarted test timer");
                Set(session, "exitNotifications", new ExitNotifications());
                Set(session, "automaticProtection", new Func<PlaybackProtectionState>(() => default(PlaybackProtectionState)));
                PreparationAttempt started = null;
                session.Changed += delegate {
                    started = (PreparationAttempt)typeof(OledSession).GetField("preparation", Fields).GetValue(session);
                    if (started != null) started.Cancel(); // Stop the worker before it can enumerate or switch displays.
                };
                poll();
                Check(started != null && started.Automatic && started.Cancelled &&
                    (bool)typeof(TrayApplicationContext).GetField("_triggeredForIdlePeriod", Fields).GetValue(tray),
                    "the unblocked minute starts one automatic preparation for the verified multi-screen layout");

                Set(session, "flow", new SessionFlow());
                started = null;
                using (var editor = new SettingsPipeHost(a => a(), (p,c) => c(new Packet()), delegate {}, delegate {})) {
                    Set(tray, "_settingsHost", editor);
                    var startOff = typeof(TrayApplicationContext).GetMethod("TryStartDisplayOffSession", Fields);
                    Set(tray, "_savingSettings", true);
                    Check(!(bool)startOff.Invoke(tray, new object[] { false }) && started == null,
                        "saving still blocks a manual display-off request");
                    Set(tray, "_savingSettings", false);
                    typeof(TrayApplicationContext).GetMethod("TurnOffDisplaysNow", Fields).Invoke(tray, null);
                    Check(started != null && !started.Automatic && started.Cancelled,
                        "manual display off enters preparation with Settings open; worker stopped before display access");
                    Set(tray, "_settingsHost", null);
                }
            }
        }

        private static void CheckPreparedOffPlaybackVeto()
        {
            var session = (OledSession)FormatterServices.GetUninitializedObject(typeof(OledSession));
            GC.SuppressFinalize(session);
            Set(session, "displayReady", new Func<bool>(() => true));
            var allowed = new PlaybackOptions { WhitelistPaths = new[] { @"C:\Fixture\player.exe" } };
            AudioSnapshot latest = new AudioSnapshot { Known = true, Sources = new AudioSource[0] };
            int reads = 0;
            Set(session, "automaticCommitProtection", new Func<uint, PlaybackProtectionState>(idle => {
                reads++;
                return PlaybackProtection.Classify(latest, allowed, idle, false);
            }));
            Check(!PlaybackProtection.Classify(latest, allowed, 60000, false).Blocked,
                "the early check permits automatic preparation before audio starts");
            latest = new AudioSnapshot { Known = true, Sources = new[] { new AudioSource {
                ExePath = allowed.WhitelistPaths[0], DisplayName = "Player", Evidence = AudioPlaybackEvidence.Signal
            } } };
            var automatic = new PreparationAttempt(1, 0, true);
            PlaybackProtectionState protection;
            Check(!session.TryCommitPreparedOff(automatic, 60000, out protection) && protection.Blocked && automatic.Pending,
                "late allowlisted audio vetoes the actual APPLY boundary before the attempt commits");
            var manual = new PreparationAttempt(2, 0, false);
            Check(session.TryCommitPreparedOff(manual, 60000, out protection) && !manual.Pending && reads == 1,
                "manual off commits without consulting the final audio check");
            latest = new AudioSnapshot { Known = true, Sources = new AudioSource[0] };
            Check(session.TryCommitPreparedOff(new PreparationAttempt(3, 0, true), 60000, out protection) && !protection.Blocked,
                "the APPLY boundary permits a fresh automatic request in silence");
        }

        private static void CheckPlaybackEvidenceAndCountdown()
        {
            var clock = new Clock();
            var countdown = new AutoOffTiming(() => clock.Now);
            var quietApp = new AudioSource {
                ExePath = @"C:\Fixture\quiet.exe", DisplayName = "Quiet app",
                Evidence = AudioPlaybackEvidence.Unconfirmed
            };
            var playingApp = new AudioSource {
                ExePath = @"C:\Fixture\playing.exe", DisplayName = "Playing app",
                Evidence = AudioPlaybackEvidence.Signal
            };
            var options = new PlaybackOptions { WhitelistPaths = new[] { quietApp.ExePath } };
            var audio = new AudioSnapshot { Known = true, Sources = new[] { quietApp, playingApp } };
            var pending = countdown.EvaluatePlayback(60000, PlaybackProtection.Classify(audio, options, 60000, false));
            Check(pending.Blocked && pending.PlaybackUnconfirmed &&
                AutoOffStatusText.Format(pending, 1, true).Contains("Sound unconfirmed"),
                "an allowlisted source with unconfirmed sound preserves protection and reports uncertainty");

            quietApp.Evidence = AudioPlaybackEvidence.MediaPlaying;
            var reportedPlaying = PlaybackProtection.Classify(audio, options, 60000, false);
            Check(reportedPlaying.Blocked && reportedPlaying.PlaybackUnconfirmed,
                "a player report retains protection without confirming that audio has a signal");

            clock.Now = 5000;
            // The confirmed-silent source has been filtered out of the monitor's snapshot.
            audio.Sources = new[] { playingApp };
            var released = countdown.EvaluatePlayback(65000, PlaybackProtection.Classify(audio, options, 65000, false));
            Check(!released.Blocked && released.IdleMilliseconds == 0,
                "removing the silent allowlisted source restarts idle time while unlisted audio remains");
            clock.Now += 1000;
            var later = countdown.EvaluatePlayback(66000, PlaybackProtection.Classify(audio, options, 66000, false));
            Check(!later.Blocked && later.IdleMilliseconds == 1000, "the new idle countdown advances normally");

            quietApp.Evidence = AudioPlaybackEvidence.Signal;
            audio.Sources = new[] { quietApp, playingApp };
            var resumed = countdown.EvaluatePlayback(66000, PlaybackProtection.Classify(audio, options, 66000, false));
            Check(resumed.Blocked && !resumed.PlaybackUnconfirmed && resumed.IdleMilliseconds == 0,
                "an allowlisted source regains protection when audio resumes");

            options.WhitelistPaths = new[] { quietApp.ExePath, playingApp.ExePath };
            quietApp.Evidence = AudioPlaybackEvidence.Unconfirmed;
            var preferred = PlaybackProtection.Classify(audio, options, 66000, false);
            Check(preferred.Blocked && preferred.SourceName == playingApp.DisplayName && !preferred.PlaybackUnconfirmed,
                "a later allowlisted signal takes precedence over an earlier unconfirmed source");
            clock.Now += 15000;
            audio.Sources = new[] { playingApp };
            var oneStillPlaying = countdown.EvaluatePlayback(81000, PlaybackProtection.Classify(audio, options, 81000, false));
            Check(oneStillPlaying.Blocked && oneStillPlaying.IdleMilliseconds == 0,
                "stopping one of two allowlisted sources does not release protection");
            clock.Now += 15000;
            audio.Sources = new AudioSource[0];
            var bothStopped = countdown.EvaluatePlayback(96000, PlaybackProtection.Classify(audio, options, 96000, false));
            Check(!bothStopped.Blocked && bothStopped.IdleMilliseconds == 0,
                "the last allowlisted source leaving starts a fresh countdown");
        }

        private static void CheckTrayStatus()
        {
            Check(TrayApplicationContext.GetTrayStatus(true, false, AutoOffPauseReason.None) == TrayStatus.Ready,
                "ready tray uses green");
            Check(TrayApplicationContext.GetTrayStatus(true, true, AutoOffPauseReason.UserPause) == TrayStatus.Paused,
                "manual pause remains gray");
            Check(TrayApplicationContext.GetTrayStatus(true, false, AutoOffPauseReason.Playback) == TrayStatus.Playing,
                "active playback protection has its own status color");
            Check(TrayApplicationContext.GetTrayStatus(false, false, AutoOffPauseReason.None) == TrayStatus.Warning,
                "display check failures still use warning color");
        }

        private static void CheckAudioRecheckCountdown()
        {
            var clock = new Clock();
            var countdown = new AutoOffTiming(() => clock.Now);
            var source = new AudioSource { ExePath = @"C:\Fixture\quiet.exe", DisplayName = "Quiet app", IsTransientRecheck = true };
            var audible = new AudioSource { ExePath = @"C:\Fixture\other.exe", DisplayName = "Other app", Evidence = AudioPlaybackEvidence.Signal };
            var options = new PlaybackOptions { WhitelistPaths = new[] { source.ExePath, audible.ExePath } };
            var fallback = new AudioSnapshot { Known = true, IsRecheckingSessions = true, Sources = new[] { source } };
            var pending = PlaybackProtection.Classify(fallback, options, 10000, false);
            var clear = PlaybackProtection.Classify(new AudioSnapshot { Known = true }, options, 10000, false);
            clock.Now = 4000;
            Check(pending.RecheckingAudio && countdown.EvaluatePlayback(10000, pending).Blocked,
                "an unattributed audio notification still vetoes screen-off");
            var unlistedRevoked = new AudioSource {
                ExePath = @"C:\Fixture\unlisted.exe", DisplayName = "Unlisted app", IsLocallyInvalidated = true
            };
            fallback.Sources = new[] { unlistedRevoked, source };
            Check(PlaybackProtection.Classify(fallback, options, 10000, false).RecheckingAudio,
                "a revoked unlisted source does not turn a pending allowlisted recheck into a permanent block");
            clock.Now += 300;
            Check(countdown.EvaluatePlayback(10000, clear).IdleMilliseconds == 4000,
                "rechecking an unrelated notification preserves the elapsed countdown");

            clock.Now += 1000;
            countdown.EvaluatePlayback(10000, pending);
            fallback.Sources = new[] { source, audible };
            var signal = PlaybackProtection.Classify(fallback, options, 10000, false);
            Check(signal.Blocked && !signal.RecheckingAudio && !signal.PlaybackUnconfirmed,
                "a confirmed allowlisted signal wins over another pending source");
            clock.Now += 300;
            countdown.EvaluatePlayback(10000, signal);
            clock.Now += 300;
            Check(countdown.EvaluatePlayback(10000, clear).IdleMilliseconds == 0,
                "real playback during the recheck requires a fresh idle countdown");

            clock.Now += 4000;
            countdown.EvaluatePlayback(10000, pending);
            clock.Now += 300;
            var failed = PlaybackProtection.Classify(AudioSnapshot.Unknown("fixture timeout"), options, 10000, false);
            Check(countdown.EvaluatePlayback(10000, failed).PauseReason == AutoOffPauseReason.AudioUnknown,
                "a read timeout remains a regular protection pause");
            clock.Now += 300;
            Check(countdown.EvaluatePlayback(10000, clear).IdleMilliseconds == 0,
                "recovery after a failed read requires a fresh countdown");
        }

        private static int Main()
        {
            OledSession session=null;
            try {
                CheckTrayStatus();
                CheckPlaybackEvidenceAndCountdown();
                CheckAudioRecheckCountdown();
                CheckMultiScreenIdleTimer();
                CheckPreparedOffPlaybackVeto();
                session=(OledSession)FormatterServices.GetUninitializedObject(typeof(OledSession));
                Set(session,"flow",new SessionFlow());Set(session,"hotkeys",new HotkeyRegistration(new Registrar(),HotkeyBinding.Default));
                Set(session,"stopBarrier",new RecoveryStopBarrier());
                typeof(OledSession).GetProperty("Supported",Fields).GetSetMethod(true).Invoke(session,new object[]{true});
                var root=(TrayApplicationContext)FormatterServices.GetUninitializedObject(typeof(TrayApplicationContext));
                var sceneClock=new Clock();
                var sceneCallbacks=new System.Collections.Concurrent.ConcurrentQueue<Action>();
                var physicalScene=new DisplaySetupResult{Profile="p",PhysicalOnly=true,Compatible=true,SceneObserved=true};
                using(var setup=new DisplaySetupState(a=>sceneCallbacks.Enqueue(a),new Evidence(),()=>{throw new Exception("No display writes");},()=>physicalScene,sceneClock,new Scheduler()))
                using(var updates=new UpdateChecker("",new Version("0.1.9.11"),new Http(),TimeSpan.FromSeconds(2),4096)) {
                    Set(setup,"ready",true);
                    var options=new PlaybackOptions{WhitelistPaths=new[]{@"C:\Fixture\player.exe"}};
                    var audio=new AudioSnapshot{Known=true,Sources=new[]{new AudioSource{ExePath=options.WhitelistPaths[0],DisplayName="Player A",Evidence=AudioPlaybackEvidence.Signal}}};
                    var timing=new AutoOffTimingResult(45000,new PlaybackProtectionState(AutoOffPauseReason.Playback,false,"Player A"));
                    Set(root,"_session",session);Set(root,"_setup",setup);Set(root,"_updates",updates);Set(root,"_migrationDone",true);Set(root,"_text",new UiText("zh-CN"));Set(root,"_timeoutMinutes",3);Set(root,"_playbackOptions",options);Set(root,"_snapshotVersion",51L);
                    Set(root,"_startupEnabled",true);
                    Set(root,"_setupPrompts",new SetupPromptPolicy(true,"",true));
                    var canApplyPreparation=typeof(TrayApplicationContext).GetMethod("ReadDesktopDetachAdmission",Fields);
                    Set(root,"_displaySessionLocked",true);
                    foreach(bool paused in new[]{false,true}) {
                        Set(root,"_paused",paused);
                        Check((AutomaticPreparationAdmission)canApplyPreparation.Invoke(root,null)==AutomaticPreparationAdmission.Blocked,
                            "a locked session blocks desktop detach regardless of the automatic screen-off pause");
                    }
                    Set(root,"_paused",false);Set(root,"_displaySessionLocked",false);
                    Set(setup,"preparing",true);
                    var generationBeforeStop=typeof(DisplaySetupState).GetField("generation",Fields).GetValue(setup);
                    typeof(TrayApplicationContext).GetMethod("SessionChanged",Fields).Invoke(root,null);
                    Check(setup.Preparing && generationBeforeStop.Equals(typeof(DisplaySetupState).GetField("generation",Fields).GetValue(setup)),
                        "a session stop notification cannot invalidate preparation before its own guarded completion is published");
                    Set(setup,"preparing",false);
                    var snapshotField=typeof(TrayApplicationContext).GetField("_runtimeSnapshot",Fields);
                    Set(root,"_runtimeSnapshot",new RuntimeSnapshot(50,"previous",true,false,false,audio,options,timing,45000,""));
                    typeof(TrayApplicationContext).GetMethod("UpdateSettingsSnapshot",Fields).Invoke(root,new object[]{"tray"});
                    Check(snapshotField.GetValue(root)==null,"tray-only refresh releases the Settings playback snapshot without copying it");
                    Set(root,"_snapshotVersion",51L);
                    Set(root,"_runtimeSnapshot",new RuntimeSnapshot(51,"test",true,false,false,audio,options,timing,45000,""));
                    audio.Sources[0].DisplayName="producer changed";
                    audio.Sources[0].Evidence=AudioPlaybackEvidence.Unconfirmed;
                    var export=typeof(TrayApplicationContext).GetMethod("CreateUiState",Fields);
                    var state=(ViewState)export.Invoke(root,null);
                    Check(state.Applied.Startup,"verified startup value is preserved in initial UI draft");
                    Check(state.Version==51 && state.AutoOffBlocked && state.Sources[0].Name=="Player A" && state.Sources[0].Whitelisted && state.Sources[0].Protected && !state.Sources[0].PlaybackUnconfirmed,
                        "export uses one published audio version, including playback evidence and protection");
                    Check(state.ProtectionEn.Contains("Player A") && !state.ProtectionEn.Contains("producer changed"),"playback reason matches displayed source sample");
                    state.Whitelist[0]="mutated";state.Sources[0].Name="mutated";state.Applied.Minutes=100;
                    var again=(ViewState)export.Invoke(root,null);
                    Check(again.Whitelist[0]==options.WhitelistPaths[0] && again.Sources[0].Name=="Player A" && again.Applied.Minutes==3,"export mutations cannot change applied owner state");
                    Check(again.Ready && again.UpdateEn.Contains("not configured"),"display readiness and blank update source are explicit");
                    using (var noticeHost = new SettingsPipeHost(a=>a(),(p,c)=>c(new Packet()),delegate{},delegate{})) {
                        Set(root,"_settingsHost",noticeHost);
                        noticeHost.Publish(again,skipUnchanged:true);
                        // AbsoluteUri throws for a relative URI before Process.Start can run.
                        var open = typeof(TrayApplicationContext).GetMethod("OpenUpdateDestination",Fields);
                        bool opened = (bool)open.Invoke(root,new object[]{new Uri("fixture",UriKind.Relative)});
                        var latest = (Packet)typeof(SettingsPipeHost).GetField("latest",Fields).GetValue(noticeHost);
                        Check(!opened && latest.State.Version > again.Version &&
                            latest.State.Diagnostics.Contains("无法打开浏览器"),
                            "a browser launch failure publishes a newer diagnostic even without a menu refresh");
                        Set(root,"_settingsHost",null);
                        Set(root,"_uiFailure",null);
                    }
                    var signalSnapshot = snapshotField.GetValue(root);
                    audio.Sources[0].DisplayName = "Player A";
                    audio.Sources[0].Evidence = AudioPlaybackEvidence.MediaPlaying;
                    var mediaOnly = new AutoOffTimingResult(0, PlaybackProtection.Classify(audio, options, 45000, false));
                    Set(root,"_runtimeSnapshot",new RuntimeSnapshot(51,"test",true,false,false,audio,options,mediaOnly,45000,""));
                    var mediaView = (ViewState)export.Invoke(root,null);
                    Check(mediaView.AutoOffBlocked && mediaView.Sources[0].PlaybackUnconfirmed && mediaView.ProtectionEn.Contains("Sound unconfirmed"),
                        "settings and countdown both show that system playback has yet to be confirmed by audio");
                    snapshotField.SetValue(root, signalSnapshot);
                    Set(root,"_autoUpdatesEnabled",true);
                    var queueIdleDownload=typeof(TrayApplicationContext).GetMethod("HasQueuedIdleUpdate",Fields);
                    var startIdleDownload=typeof(TrayApplicationContext).GetMethod("CanUseIdleUpdateWindow",Fields);
                    Set(root,"_manualOff",new ManualOffRequest(() => sceneClock.Now));
                    var verifiedRelease=new UpdateCheckResult(UpdateCheckStatus.Available,new Version("0.3.2"),null,null,
                        new Uri("https://github.com/shilefumaoqu/ScreenOffTray/releases/download/v0.3.2/ScreenOffTray-0.3.2-Setup-x64.exe"),12000,new string('a',64));
                    Set(root,"_updateResult",verifiedRelease);
                    Check(!(bool)queueIdleDownload.Invoke(root,null),"idle downloads are off until explicitly enabled");
                    Set(root,"_idleUpdateDownloads",true);
                    Check((bool)queueIdleDownload.Invoke(root,null) && ((ViewState)export.Invoke(root,null)).Applied.IdleUpdateDownloads,
                        "the verified release is queued with the opt-in reflected in Settings");
                    Check(!(bool)startIdleDownload.Invoke(root,new object[]{29999u}),"idle download waits at least thirty seconds");
                    var autoState=typeof(TrayApplicationContext).GetField("_autoTimingState",Fields);
                    var beforeIdleDownload=autoState.GetValue(root);
                    Set(root,"_autoTimingState",new AutoOffTimingResult(30000,AutoOffPauseReason.None));
                    Check((bool)startIdleDownload.Invoke(root,new object[]{30000u}),"an idle, settled desktop can start a download");

                    var downloadFlow = new SessionFlow();
                    downloadFlow.TryBegin(true, false);
                    downloadFlow.BeginSwitch();
                    downloadFlow.MarkOff();
                    var sessionFlow = typeof(OledSession).GetField("flow", Fields);
                    var priorFlow = sessionFlow.GetValue(session);
                    sessionFlow.SetValue(session, downloadFlow);
                    Check(!(bool)startIdleDownload.Invoke(root,new object[]{60000u}),"a new idle download waits for an awake desktop");
                    Set(root,"_downloadingWhileIdle",true);
                    Check((bool)startIdleDownload.Invoke(root,new object[]{60000u}),"automatic screen-off preserves a running idle download");
                    Check(!(bool)startIdleDownload.Invoke(root,new object[]{0u}),"activity still interrupts an idle download during screen-off");
                    Set(root,"_downloadingWhileIdle",false);
                    sessionFlow.SetValue(session, priorFlow);

                    Set(root,"_displaySessionLocked",true);
                    Check(!(bool)startIdleDownload.Invoke(root,new object[]{30000u}),"a locked desktop defers a download");
                    Set(root,"_displaySessionLocked",false);
                    Set(root,"_autoTimingState",new AutoOffTimingResult(30000,AutoOffPauseReason.Playback));
                    Check(!(bool)startIdleDownload.Invoke(root,new object[]{30000u}),"playback protection defers an idle download");
                    autoState.SetValue(root,beforeIdleDownload);
                    Set(root,"_idleDownloadAttempt",verifiedRelease);
                    Check(!(bool)queueIdleDownload.Invoke(root,null),"one release response cannot trigger repeated downloads");
                    Set(root,"_idleDownloadAttempt",null);
                    Set(root,"_updateResult",new UpdateCheckResult(UpdateCheckStatus.Available,new Version("0.3.2"),null,null));
                    Check(!(bool)queueIdleDownload.Invoke(root,null),"an unverified release is never queued automatically");
                    Set(root,"_idleUpdateDownloads",false);Set(root,"_updateResult",null);
                    Set(root,"_updates",updates);Set(root,"_autoUpdatesEnabled",false);
                    var idleTiming = new AutoOffTimingResult(45000, AutoOffPauseReason.None);
                    Set(root,"_runtimeSnapshot",new RuntimeSnapshot(52,"settings open",true,false,false,audio,options,idleTiming,45000,""));
                    using (var editor = new SettingsPipeHost(_ => { }, (request, complete) => { }, () => { }, () => { })) {
                        Set(root,"_settingsHost",editor);
                        var editorState=(ViewState)export.Invoke(root,null);
                        Check(editorState.Ready && !editorState.AutoOffBlocked && !editorState.UserPaused,
                            "ready displays with Settings open still report automatic off as enabled");
                        Set(root,"_paused",true);
                        var manuallyPaused=(ViewState)export.Invoke(root,null);
                        Check(manuallyPaused.UserPaused,
                            "manual pause remains visible with Settings open");
                        Set(root,"_paused",false);
                    }
                    Set(root,"_settingsHost",null);
                    var afterClose=(ViewState)export.Invoke(root,null);
                    Check(afterClose.Ready && !afterClose.AutoOffBlocked,
                        "closing Settings leaves automatic off enabled");
                    Set(setup,"ready",false);
                    Set(setup,"<Result>k__BackingField",new DisplaySetupResult{SceneUnusable=true,En="Virtual endpoint unavailable",Zh="虚拟屏暂不可用"});
                    Set(setup,"settledGeneration",typeof(DisplaySetupState).GetField("generation",Fields).GetValue(setup));
                    var recheckable=(ViewState)export.Invoke(root,null);
                    Check(recheckable.CanRecheck && !recheckable.CanPrepare,
                        "read-only recheck remains available when preparation itself is blocked");
                    var unavailable = DisplaySetupResult.ForAccessDenied(
                        new DisplayConfigAccessDeniedException("SetDisplayConfig(SDC_VALIDATE)"), 2);
                    Set(setup,"<Result>k__BackingField",unavailable);
                    Set(setup,"settledTopologyVersion",setup.TopologyVersion);
                    var accessDenied=(ViewState)export.Invoke(root,null);
                    Check(accessDenied.CanRecheck && !accessDenied.CanPrepare &&
                        accessDenied.DetailZh.Contains("错误 5") && accessDenied.DetailEn.Contains("error 5"),
                        "access denied retains the two read-only rechecks without offering mode repair");
                    var missingMode = new VirtualModeRequirement { Width = 2880, Height = 1800, Rotation = 1,
                        PhysicalKey = "physical|fixture|192", VirtualDevice = "virtual", Instance = "fixture", DriverKey = "driver" };
                    Set(setup,"queryId",41L);
                    Set(setup,"<Result>k__BackingField",DisplaySetupProbe.MissingDesktopResolution("p", missingMode, "mode absent"));
                    var repairable=(ViewState)export.Invoke(root,null);
                    Check(repairable.CanPrepare && repairable.ModePreparationId==41 && repairable.CanRecheck && !repairable.Ready &&
                        repairable.DetailZh.Contains("一键准备") && repairable.DetailEn.Contains("2880 × 1800"),
                        "a settled exact missing mode exposes the independent preparation action in both languages");
                    setup.SignalTopologyChange();
                    Check(!((ViewState)export.Invoke(root,null)).CanPrepare,
                        "the stale display result cannot offer repair after the first topology signal");
                    Set(setup,"settledTopologyVersion",setup.TopologyVersion);
                    Set(setup,"queryId",42L);
                    var currentMode = new VirtualModeRequirement { Width = 2560, Height = 1600, Rotation = 1,
                        PhysicalKey = "physical|fixture|192", VirtualDevice = "virtual", Instance = "fixture", DriverKey = "driver" };
                    Set(setup,"<Result>k__BackingField",DisplaySetupProbe.MissingDesktopResolution("new-scene", currentMode, "mode absent"));
                    var latestRepair=(ViewState)export.Invoke(root,null);
                    var displayCommand=typeof(TrayApplicationContext).GetMethod("HandleUiCommand",Fields);
                    Packet staleReply=null;
                    displayCommand.Invoke(root,new object[]{new Packet{Kind="prepare",State=new ViewState{ModePreparationId=repairable.ModePreparationId}},
                        new Action<Packet>(p=>staleReply=p)});
                    Check(latestRepair.CanPrepare && latestRepair.ModePreparationId==42 && staleReply!=null &&
                        staleReply.Code=="operation_rejected" && !setup.Preparing,
                        "a delayed Settings command cannot apply its approval to a different missing resolution");
                    Set(setup,"<Result>k__BackingField",new DisplaySetupResult{SceneUnusable=true,En="Virtual endpoint unavailable",Zh="虚拟屏暂不可用"});
                    var wakeWait=(SessionFlow)typeof(OledSession).GetField("flow",Fields).GetValue(session);
                    wakeWait.Complete(0,true,displayRestored:true);
                    var waiting=(ViewState)export.Invoke(root,null);
                    Check(!waiting.CanRecheck && !waiting.CanPrepare && waiting.StatusZh.Contains("等待键鼠松开"),
                        "both display check buttons are disabled while the session waits for wake input");
                    foreach(string command in new[]{"prepare","recheck"}) {
                        Packet reply=null;
                        displayCommand.Invoke(root,new object[]{new Packet{Kind=command},new Action<Packet>(p=>reply=p)});
                        Check(reply!=null && reply.Code=="operation_rejected" && !setup.Checking,
                            "a stale display check command cannot start while the session waits for wake input: "+command);
                    }
                    wakeWait.Drain(100,true,true);
                    wakeWait.Drain(1100,true,true);
                    Check(((ViewState)export.Invoke(root,null)).CanRecheck,
                        "recheck permission returns after the restored session leaves the wait");

                    var offOutput=new OffOutputCheck(query=>System.Threading.Tasks.Task.FromResult(query()));
                    Set(session,"offOutput",offOutput);
                    Set(session,"sceneVersion",new Func<long>(()=>setup.TopologyVersion));
                    Set(session,"clock",System.Diagnostics.Stopwatch.StartNew());
                    wakeWait.TryBegin(true,false);
                    wakeWait.BeginSwitch();
                    wakeWait.MarkOff();
                    offOutput.Arm(0,()=>OffOutputReading.External);
                    offOutput.Poll(0,setup.TopologyVersion);
                    offOutput.Poll(1,setup.TopologyVersion);
                    Set(setup,"checking",true);
                    var remote=(ViewState)export.Invoke(root,null);
                    Check(remote.CanRecheck && !remote.CanPrepare && !remote.Checking && !remote.Settling &&
                        remote.StatusZh.Contains("其他显示已接管") && !remote.Ready,
                        "an external output permits a read-only recheck even while the off session still owns recovery");
                    Packet recheckReply=null;
                    displayCommand.Invoke(root,new object[]{new Packet{Kind="recheck"},new Action<Packet>(p=>recheckReply=p)});
                    Check(recheckReply!=null && recheckReply.Code!="operation_rejected" && offOutput.Armed &&
                        !offOutput.CanWake(setup.TopologyVersion) && setup.Checking,
                        "recheck routes to the read-only observer without granting wake or starting preparation");
                    offOutput.Disarm();
                    wakeWait.Complete(0,false);
                    Set(setup,"checking",false);

                    bool startupReported=false;
                    Set(root,"_uiShown",true);
                    Set(root,"_startupConfirmation",new Action<bool,bool>((ready,shown)=>startupReported=!ready && shown));
                    typeof(TrayApplicationContext).GetMethod("CheckStartupConfirmation",Fields).Invoke(root,null);
                    var afterStartup=(ViewState)export.Invoke(root,null);
                    Check(startupReported && !afterStartup.Ready && afterStartup.Applied.Minutes==again.Applied.Minutes &&
                        afterStartup.Applied.Startup==again.Applied.Startup && setup.HasTrustedPreparation,
                        "startup is confirmed with settings visible and prior values intact when the virtual display is unavailable");
                    Set(root,"_uiShown",false);
                    Set(setup,"ready",true);
                    Set(root,"_paused",true);
                    Set(root,"_autoTiming",new AutoOffTiming(()=>0));
                    Set(session,"clock",System.Diagnostics.Stopwatch.StartNew());
                    var observeScene=typeof(TrayApplicationContext).GetMethod("ObserveTrustedScene",Fields);
                    var startOff=typeof(TrayApplicationContext).GetMethod("TryStartDisplayOffSession",Fields);
                    var manualReason=typeof(TrayApplicationContext).GetMethod("ManualOffBlockReason",Fields);
                    Set(root,"_displayRetry",new UnexpectedDisplayRetry());
                    var sceneNotices=new System.Collections.Generic.List<string>();
                    Set(root,"_sceneTrayNoticeSink",new Action<string,string,System.Windows.Forms.ToolTipIcon>((zh,en,icon)=>sceneNotices.Add(en.Contains("manually paused")?"resumed-manually-paused":(zh.Contains("已恢复")?"resumed":"paused"))));
                    setup.SignalTopologyChange();
                    observeScene.Invoke(root,null);
                    var pausedScene=(ViewState)export.Invoke(root,null);
                    Check(pausedScene.UserPaused && !pausedScene.Ready && pausedScene.StatusEn=="Screen-off paused",
                        "manual pause and display-scene suspension are visible independently");
                    Set(setup,"<Result>k__BackingField",new DisplaySetupResult{En="Current display read failed",Zh="显示查询失败"});
                    Set(setup,"settledGeneration",typeof(DisplaySetupState).GetField("generation",Fields).GetValue(setup));
                    observeScene.Invoke(root,null);
                    Set(root,"_initialSetupRequested",false);Set(root,"_initialSetupQueued",false);
                    typeof(TrayApplicationContext).GetMethod("ObserveSetupPresentation",Fields).Invoke(root,null);
                    Check(!(bool)root.GetType().GetField("_initialSetupRequested",Fields).GetValue(root) &&
                        !(bool)root.GetType().GetField("_initialSetupQueued",Fields).GetValue(root),
                        "a settled trusted scene failure does not queue or open the full Settings process");
                    Check((bool)root.GetType().GetField("_sceneTrayNoticeShown",Fields).GetValue(root) &&
                        sceneNotices.Count==1 && sceneNotices[0]=="paused",
                        "a trusted display-scene failure sends one tray notice");
                    observeScene.Invoke(root,null);
                    Check(sceneNotices.Count==1,"repeated observations within one pause episode do not repeat the tray notice");
                    Set(root,"_paused",false);
                    Check(!(bool)startOff.Invoke(root,new object[]{true}) && !(bool)startOff.Invoke(root,new object[]{false}) &&
                        !String.IsNullOrEmpty((string)manualReason.Invoke(root,null)), "untrusted scene blocks automatic, manual and shared retry entry points");
                    setup.Invalidate();
                    var verifying=(ViewState)export.Invoke(root,null);
                    Check(!verifying.Ready && verifying.Settling && !verifying.Checking && !verifying.CanPrepare && !verifying.CanRecheck &&
                        verifying.SceneWarningId==0 && verifying.StatusEn=="Checking displays…" && verifying.StatusZh=="正在核验显示…",
                        "pending verification of a saved layout displays progress and suppresses repeat preparation");
                    var promptHistory=new SetupPromptPolicy(true,"",true);
                    var uiExited=typeof(TrayApplicationContext).GetMethod("UiExited",Fields);
                    var handle=typeof(TrayApplicationContext).GetMethod("HandleUiCommand",Fields);
                    Set(root,"_setupPrompts",promptHistory);
                    using(var verifyingHost=new SettingsPipeHost(a=>a(),(p,c)=>c(new Packet()),delegate{},delegate{})) {
                        Set(root,"_settingsHost",verifyingHost);
                        uiExited.Invoke(root,new object[]{verifyingHost});
                        Check(promptHistory.LastNoticeKey=="" &&
                            promptHistory.Observe(true,false,false,"display-setup-required-v1")==SetupNotice.Attention,
                            "closing during verification preserves the first actual attention notice");
                    }
                    Set(setup,"<Result>k__BackingField",new DisplaySetupResult{En="Current display read failed",Zh="显示查询失败"});
                    Set(setup,"settledGeneration",typeof(DisplaySetupState).GetField("generation",Fields).GetValue(setup));
                    var unseenHistory=new SetupPromptPolicy(true,"",true);
                    Set(root,"_setupPrompts",unseenHistory);
                    Set(root,"_initialSetupQueued",true);
                    using(var unseenHost=new SettingsPipeHost(a=>a(),(p,c)=>c(new Packet()),delegate{},delegate{})) {
                        Set(root,"_settingsHost",unseenHost);
                        Set(root,"_uiShown",true);
                        typeof(TrayApplicationContext).GetMethod("ObserveSetupPresentation",Fields).Invoke(root,null);
                        var warning=(ViewState)export.Invoke(root,null);
                        Check(warning.SceneWarningId!=0 && warning.DetailEn.Contains("read failed"),"an open window retains attention for a failure it has not drawn yet");
                        Packet acknowledgement=null;
                        handle.Invoke(root,new object[]{new Packet{Kind="setupNoticeShown",State=new ViewState{SceneWarningId=warning.SceneWarningId+1}},new Action<Packet>(p=>acknowledgement=p)});
                        Check(acknowledgement!=null && ((ViewState)export.Invoke(root,null)).SceneWarningId==warning.SceneWarningId,"another episode cannot acknowledge the current notice");
                        uiExited.Invoke(root,new object[]{unseenHost});
                        Check(!(bool)root.GetType().GetField("_initialSetupRequested",Fields).GetValue(root) &&
                            unseenHistory.LastNoticeKey=="" && ((ViewState)export.Invoke(root,null)).SceneWarningId==warning.SceneWarningId,
                            "closing a manually opened warning neither marks it seen nor reopens Settings");
                    }
                    Set(root,"_initialSetupRequested",false);Set(root,"_noticeAwaitingPresentation",false);
                    Set(root,"_setupPrompts",new SetupPromptPolicy(true,"",true));
                    Set(root,"_savingPromptHistory",true);
                    using(var visibleHost=new SettingsPipeHost(a=>a(),(p,c)=>c(new Packet()),delegate{},delegate{})) {
                        Set(root,"_settingsHost",visibleHost);
                        var warning=(ViewState)export.Invoke(root,null);
                        Set(root,"_snapshotVersion",warning.Version+1);
                        int generation=(int)typeof(DisplaySetupState).GetField("generation",Fields).GetValue(setup);
                        Set(setup,"settledGeneration",generation-1);
                        Check(((ViewState)export.Invoke(root,null)).Settling,"a newer read may temporarily hide an already displayed warning");
                        handle.Invoke(root,new object[]{new Packet{Kind="setupNoticeShown",State=warning},new Action<Packet>(p=>{})});
                        Set(setup,"settledGeneration",generation);
                        uiExited.Invoke(root,new object[]{visibleHost});
                        Check(((ViewState)export.Invoke(root,null)).SceneWarningId==0 &&
                            !(bool)root.GetType().GetField("_initialSetupRequested",Fields).GetValue(root),
                            "acknowledgement of a visible warning survives view refresh and temporary verification");
                    }
                    var offFlow=new SessionFlow();
                    offFlow.TryBegin(true,false);offFlow.BeginSwitch();offFlow.MarkOff();
                    Set(session,"flow",offFlow);
                    Set(session,"gate",new InputGate());
                    Set(session,"exitNotifications",new ExitNotifications());
                    Set(session,"sceneVersion",new Func<long>(()=>setup.TopologyVersion));
                    var managedOnly=new OffOutputCheck(read=>System.Threading.Tasks.Task.FromResult(read()));
                    managedOnly.Arm(0,()=>OffOutputReading.ManagedOff);
                    Set(session,"offOutput",managedOnly);
                    var checkOff=typeof(TrayApplicationContext).GetMethod("CheckOffOutput",Fields);
                    checkOff.Invoke(root,null);checkOff.Invoke(root,null);
                    Check(sceneNotices.Count==1 && !setup.IsReady && offFlow.Phase==SessionPhase.Off,
                        "return to managed virtual-only off state cannot announce that the physical scene is ready");
                    Set(session,"flow",new SessionFlow());
                    Set(root,"_initialSetupQueued",false);Set(root,"_savingPromptHistory",false);
                    Set(root,"_paused",true); Set(root,"_triggeredForIdlePeriod",true);
                    Action presentScene=delegate{observeScene.Invoke(root,null);};
                    setup.Changed+=presentScene;
                    Action readScene=delegate {
                        sceneClock.Now+=2000;
                        setup.CheckSettlingScene();
                        Action done;
                        if(!System.Threading.SpinWait.SpinUntil(()=>!sceneCallbacks.IsEmpty,3000) || !sceneCallbacks.TryDequeue(out done))
                            throw new Exception("Expected isolated scene check");
                        done();
                    };
                    setup.SignalTopologyChange(); setup.Invalidate();
                    readScene();
                    Check(!setup.IsReady && sceneNotices.Count==1,"the first read of a returning physical display does not notify");
                    sceneClock.Now+=1000;
                    setup.SignalTopologyChange(); setup.Invalidate();
                    readScene();
                    Check(!setup.IsReady && sceneNotices.Count==1,"an intervening topology change restarts the stability check and keeps the tray quiet");
                    readScene();
                    setup.Changed-=presentScene;
                    Check(setup.IsReady && !(bool)root.GetType().GetField("_sceneTrayNoticeShown",Fields).GetValue(root) &&
                        String.Equals((string)root.GetType().GetField("_lastSceneTrayNotice",Fields).GetValue(root),"resumed-manually-paused") &&
                        sceneNotices.Count==2 && sceneNotices[1]=="resumed-manually-paused",
                        "display recovery sends one notice and preserves the user's manual pause");
                    observeScene.Invoke(root,null);
                    Check(sceneNotices.Count==2,"repeated observations of a verified physical scene do not repeat the recovery notification");
                    string trustedProfile=(string)typeof(DisplaySetupState).GetField("completedProfile",Fields).GetValue(setup);
                    bool sceneNotifications=(bool)typeof(DisplaySetupState).GetField("sceneNotificationsAvailable",Fields).GetValue(setup);
                    Set(setup,"completedProfile","");Set(setup,"ready",false);Set(setup,"checking",false);
                    Set(setup,"<Result>k__BackingField",new DisplaySetupResult{En="First setup failed",Zh="首次准备失败"});
                    Set(setup,"settledGeneration",typeof(DisplaySetupState).GetField("generation",Fields).GetValue(setup));
                    Set(setup,"sceneNotificationsAvailable",false);
                    observeScene.Invoke(root,null);
                    Check(sceneNotices.Count==2,"a settled failure without trusted preparation does not use the scene tray notice");
                    Set(setup,"completedProfile",trustedProfile);Set(setup,"ready",true);Set(setup,"sceneNotificationsAvailable",sceneNotifications);
                    var resumedScene=(ViewState)export.Invoke(root,null);
                    Check(resumedScene.Ready && resumedScene.UserPaused && !(bool)startOff.Invoke(root,new object[]{true}),
                        "scene revalidation leaves the user's manual pause in force");
                    Check(!(bool)root.GetType().GetField("_triggeredForIdlePeriod",Fields).GetValue(root) && session.EffectiveIdle(600000) < 600000,
                        "original-scene recovery resets both the idle latch and the session idle epoch");
                    Set(root,"_paused",false);
                    Set(root,"_savingSettings",true);Check(!((ViewState)export.Invoke(root,null)).CanClose,"pending settings transaction keeps close gate");Set(root,"_savingSettings",false);
                    Packet result=null;typeof(TrayApplicationContext).GetMethod("HandleUiCommand",Fields).Invoke(root,new object[]{new Packet{Kind="arbitrary-path-operation"},new Action<Packet>(p=>result=p)});
                    Check(result!=null && result.Code=="unsupported_command","unknown command cannot execute an arbitrary operation");
                    Set(root,"_migrationDone",false);
                    var loading=(ViewState)export.Invoke(root,null);
                    Check(loading.Applied==null && loading.CanClose && !loading.CanPrepare,"Settings opens while loading without an editable stale draft");
                    Set(root,"_migrationDone",true);
                    var flow=(SessionFlow)typeof(OledSession).GetField("flow",Fields).GetValue(session);
                    flow.TryBegin(true,false,false);flow.BeginSwitch();flow.MarkOff();flow.BeginRestore();
                    var restoring=(ViewState)export.Invoke(root,null);
                    Check(restoring.StatusEn=="Restoring" && !restoring.Ready && !restoring.CanPrepare,"Settings shows real recovery state and protects display writes");
                    var retry=new UnexpectedDisplayRetry();
                    Set(root,"_displayRetry",retry);Set(root,"_autoClock",System.Diagnostics.Stopwatch.StartNew());
                    var schedule=typeof(TrayApplicationContext).GetMethod("ScheduleDisplayRetry",Fields);
                    Set(root,"_paused",true);schedule.Invoke(root,new object[]{7u});
                    Check(!retry.Pending,"a manually turned-off display does not schedule automatic retry while paused");
                    Set(root,"_paused",false);schedule.Invoke(root,new object[]{7u});
                    Check(retry.Pending,"unpaused unexpected output can schedule retry");
                    retry.Cancel();
                    Set(session, "recoveryProfile", DisplayReadinessPolicy.MultiProfilePrefix + "fixture");
                    schedule.Invoke(root, new object[] { 7u });
                    Check(!retry.Pending, "a verified multi-screen return waits for the configured idle timeout instead of a 30-second retry");
                    Set(session, "recoveryProfile", null);
                    using(var first=new SettingsPipeHost(a=>a(),(p,c)=>c(new Packet()),delegate{},delegate{},delegate{}))
                    using(var other=new SettingsPipeHost(a=>a(),(p,c)=>c(new Packet()),delegate{},delegate{},delegate{})) {
                        Set(root,"_settingsHost",first);
                        schedule.Invoke(root,new object[]{7u});
                        Check(retry.Pending,"an existing Settings editor permits automatic retry countdown");
                        var trayAudio = new AudioSnapshot { Known = true, Sources = new[] {
                            new AudioSource { ExePath = @"C:\Fixture\Live.exe", DisplayName = "Live", Evidence = AudioPlaybackEvidence.Signal },
                            new AudioSource { ExePath = @"C:\Fixture\Pending.exe", Evidence = AudioPlaybackEvidence.Unconfirmed },
                            new AudioSource { ExePath = @"C:\Fixture\Silent.exe", DisplayName = "Silent", Evidence = AudioPlaybackEvidence.Silent }
                        } };
                        Check(TrayApplicationContext.DescribeTrayPlayback(trayAudio, new UiText("en")) == "Playback activity · Live, Pending (unconfirmed)",
                            "the tray displays live and unconfirmed sources without declaring quiet audio");
                        Check(TrayApplicationContext.DescribeTrayPlayback(AudioSnapshot.Unknown("fixture"), new UiText("zh-CN")) == "",
                            "unknown audio does not add an empty tray row");
                        Check(TrayMenu.IsSettingsDoubleClick(MouseButtons.Left) && !TrayMenu.IsSettingsDoubleClick(MouseButtons.Right),
                            "only left double-click opens Settings");
                        var replies=(System.Collections.Generic.Queue<Packet>)typeof(SettingsPipeHost).GetField("replies",Fields).GetValue(first);
                        typeof(TrayApplicationContext).GetMethod("ShowSettings",Fields).Invoke(root,null);
                        Check(replies.Dequeue().Kind=="activate","double-clicking the tray opens or activates Settings through the existing route, including during recovery");
                        flow.Complete(0,false);flow.TryBegin(true,false);
                        var retryAttempt=new PreparationAttempt(1,0,true);
                        Set(session,"automaticRequest",true);Set(session,"preparation",retryAttempt);
                        Set(session,"clock",System.Diagnostics.Stopwatch.StartNew());
                        Set(session,"swallowed",new System.Collections.Generic.HashSet<int>());
                        Set(session,"hotkeyInput",new HotkeyInputState());
                        Set(session,"exitNotifications",new ExitNotifications());
                        Set(root,"_retryOffSession",true);
                        typeof(TrayApplicationContext).GetMethod("ShowSettings",Fields).Invoke(root,null);
                        Check(replies.Dequeue().Kind=="activate" && flow.Busy && !retryAttempt.Cancelled,
                            "opening Settings without physical input leaves a dispatched retry in progress");
                        retryAttempt.Cancel();flow.Complete(0,false);
                        flow.TryBegin(true,false);flow.BeginSwitch();
                        var committedAttempt=new PreparationAttempt(2,0,true);committedAttempt.Commit();
                        Set(session,"preparation",committedAttempt);Set(root,"_retryOffSession",true);
                        typeof(TrayApplicationContext).GetMethod("ShowSettings",Fields).Invoke(root,null);
                        Check(replies.Dequeue().Kind=="activate" && flow.Phase==SessionPhase.SwitchingOff && !committedAttempt.Cancelled,
                            "Settings opens without interfering with an already committed display switch");
                        var exit=typeof(TrayApplicationContext).GetMethod("UiExited",Fields);exit.Invoke(root,new object[]{other});
                        var hostField=root.GetType().GetField("_settingsHost",Fields);
                        Check(Object.ReferenceEquals(hostField.GetValue(root),first),"late exit from another UI cannot release current editor gate");
                        exit.Invoke(root,new object[]{first});Check(hostField.GetValue(root)==null,"actual matching UI exit releases editor gate");
                    }
                    var detachSuppressed=typeof(TrayApplicationContext).GetMethod("IsDesktopDetachSuppressed",Fields);
                    var observeDetach=typeof(TrayApplicationContext).GetMethod("ObserveDesktopDetach",Fields);
                    Set(root,"_lastDetachProfile","same desktop");
                    Set(root,"_lastDetachVersion",setup.TopologyVersion);
                    Check((bool)detachSuppressed.Invoke(root,new object[]{"same desktop"}),
                        "an attempted desktop detach is suppressed within the same topology event");
                    Set(session,"flow",new SessionFlow());
                    Set(session,"preparation",null);
                    physicalScene=new DisplaySetupResult { Profile="same desktop", DesktopReadOnly=true, ManagedDisplayActive=true, SceneObserved=true };
                    Packet manualProbeReply=null;
                    displayCommand.Invoke(root,new object[]{new Packet{Kind="recheck"},new Action<Packet>(p=>manualProbeReply=p)});
                    Action probeDone;
                    if(!System.Threading.SpinWait.SpinUntil(()=>!sceneCallbacks.IsEmpty,3000) || !sceneCallbacks.TryDequeue(out probeDone))
                        throw new Exception("Expected the explicit isolated display check");
                    probeDone();
                    Check(manualProbeReply!=null && manualProbeReply.Error==null && setup.Result==physicalScene &&
                        (bool)detachSuppressed.Invoke(root,new object[]{"same desktop"}),
                        "an explicit read-only recheck cannot reset the detach suppression for the same topology");
                    setup.SignalTopologyChange();
                    Check(!(bool)detachSuppressed.Invoke(root,new object[]{"same desktop"}),
                        "a subsequent topology event permits the same profile to be tried again");
                    Set(root,"_lastDetachVersion",setup.TopologyVersion);
                    Set(root,"_desktopDetachRunning",true);
                    Set(setup,"<LastAutoOutcome>k__BackingField",new AutoSetupOutcome{Success=true,Detached=true});
                    observeDetach.Invoke(root,null);
                    Check(!(bool)detachSuppressed.Invoke(root,new object[]{"same desktop"}),
                        "successful detach immediately clears suppression even before a physical-only recheck");
                    GC.SuppressFinalize(root);
                }
                Check(!TrayApplicationContext.NeedsShortcutReservation(HotkeyBinding.Default,HotkeyBinding.Default,false,true,false),"unrelated setting save does not retry occupied unchanged shortcut");
                Check(!TrayApplicationContext.NeedsShortcutReservation(HotkeyBinding.Default,HotkeyBinding.Default,false,false,false),"unrelated save does not depend on hook availability");
                Check(TrayApplicationContext.NeedsShortcutReservation(HotkeyBinding.Default,HotkeyBinding.Default,false,true,true),"explicit re-entry can recover an initially unregistered shortcut");
                Check(!TrayApplicationContext.NeedsShortcutReservation(HotkeyBinding.Default,HotkeyBinding.Default,true,true,true),"already active unchanged shortcut is never reregistered");
                Console.WriteLine("Checks="+checks+"; unconstructed coordinator/control, fake stores/registrar; no HWND, product Main, hooks, apply or config reads/writes");return 0;
            }catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
            finally{if(session!=null)GC.SuppressFinalize(session);}
        }
    }
}
