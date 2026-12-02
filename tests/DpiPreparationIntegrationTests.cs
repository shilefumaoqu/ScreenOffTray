using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OledPrototype;
using ScreenOffTray;

namespace ScreenOffTray.Tests {
 internal static class DpiPreparationIntegrationTests {
  static int checks;
  static void Check(bool ok,string name){if(!ok)throw new Exception(name);checks++;Console.WriteLine("PASS "+name);}
  sealed class Clock:IAutoSetupClock {internal long Now;public long Milliseconds{get{return Now;}}}
  sealed class Scheduler:IAutoSetupScheduler {
   sealed class Empty:IDisposable{public void Dispose(){}}
   public IDisposable Schedule(Action action,int milliseconds){return new Empty();}
  }
  sealed class Guard:IAutoSetupGuardian {
   internal bool Alive=true;internal int Stops,Relinquished;
   public bool IsAlive{get{return Alive;}}
   public void Arm(){} public void Pulse(){} public void Stop(){Stops++;}
   public Task<bool> StopAsync(){Stops++;return Task.FromResult(true);}
   public void Relinquish(){Relinquished++;}
  }
  sealed class Evidence:IDisplayEvidenceStore {
   internal DisplayEvidence Value;
   internal Action Saved;
   public DisplayEvidence Load(){return Value;}
   public void Save(DisplayEvidence value){Value=value;if(Saved!=null)Saved();}
  }
  sealed class Scene:IAutoSetupPlatform,IAutoSetupRecoveryCompletion {
   internal readonly Clock Clock=new Clock();internal readonly Guard Guard=new Guard();
   internal readonly AutoSetupPlan Plan;internal readonly DisplayBackend.Plan VirtualOnly;internal DisplayBackend.Snapshot Current;
   internal readonly List<string> Events=new List<string>();
   internal int Applies,Probes,Archives,Rollbacks,Saves;internal string Recorded;
   internal bool SaveOk=true,CommitOk=true;
   internal DpiReading Reading=new DpiReading{PhysicalDevice="physical",VirtualDevice="virtual",PhysicalSource="10:1",VirtualSource="20:1",Width=1920,Height=1080,VirtualWidth=1920,VirtualHeight=1080,PhysicalDpi=120,VirtualDpi=168,Min=0,Current=3,Max=3,ExactVirtual=true};
   internal Scene(){
    var physical=new DisplayBackend.PathInfo{Flags=1};
    physical.Source.Adapter.Low=10;physical.Source.Id=1;physical.Source.ModeIndex=0;
    physical.Target.Adapter.Low=10;physical.Target.Id=1;physical.Target.ModeIndex=1;physical.Target.Rotation=1;physical.Target.Scaling=1;physical.Target.Available=1;
    var original=new DisplayBackend.Snapshot{Paths=new[]{physical},Modes=new[]{
     new DisplayBackend.ModeInfo{InfoType=1,Id=1,Adapter=physical.Source.Adapter,Source=new DisplayBackend.SourceMode{Width=1920,Height=1080,PixelFormat=4}},
     new DisplayBackend.ModeInfo{InfoType=2,Id=1,Adapter=physical.Target.Adapter}},DevicePaths=new[]{"physical"},AdapterPaths=new[]{"physical-adapter"}};
    var virtualPath=new DisplayBackend.PathInfo{Flags=1};virtualPath.Source.Adapter.Low=20;virtualPath.Source.Id=1;
    virtualPath.Target.Adapter.Low=20;virtualPath.Target.Id=2;virtualPath.Target.ModeIndex=DisplayBackend.Invalid;virtualPath.Target.Technology=17;virtualPath.Target.Rotation=1;virtualPath.Target.Scaling=1;virtualPath.Target.Available=1;
    VirtualOnly=new DisplayBackend.Plan{Paths=new[]{virtualPath},Modes=new[]{new DisplayBackend.ModeInfo{InfoType=1,Id=1,Adapter=virtualPath.Source.Adapter,Source=original.Modes[0].Source}},DevicePath="virtual",AdapterPath="virtual-adapter"};
    Plan=DisplayAutoCcd.Build(original,VirtualOnly);
    Current=original;
   }
   public AutoSetupPlan PlanCheck(){return Plan;}
   public DisplayBackend.Snapshot Capture(){return Current;}
   public void Validate(DisplayBackend.Snapshot snapshot){}
   public void Apply(DisplayBackend.Snapshot expected,DisplayBackend.Snapshot desired,Action before){
    DisplayBackend.VerifySnapshot(expected,Current);before();Applies++;
    if(Object.ReferenceEquals(desired,Plan.Extended)){
     Events.Add("extend");var paths=(DisplayBackend.PathInfo[])desired.Paths.Clone();var modes=new DisplayBackend.ModeInfo[desired.Modes.Length+1];Array.Copy(desired.Modes,modes,desired.Modes.Length);
     paths[1].Target.ModeIndex=(uint)desired.Modes.Length;
     modes[modes.Length-1]=new DisplayBackend.ModeInfo{InfoType=2,Id=paths[1].Target.Id,Adapter=paths[1].Target.Adapter};
     Current=new DisplayBackend.Snapshot{Paths=paths,Modes=modes,DevicePaths=desired.DevicePaths,AdapterPaths=desired.AdapterPaths};
    }else{Events.Add(Object.ReferenceEquals(desired,Plan.Original)?"original":"physical");Current=desired;}
   }
   public DisplaySetupResult Probe(){
    Probes++;Clock.Now+=20;bool physical=Current.Paths.Length==1;Events.Add(physical?"proof-physical":"proof-extended");
    return new DisplaySetupResult{Profile="profile-"+Reading.PhysicalDpi,PhysicalOnly=physical,Compatible=physical,MatchingLive=!physical && Reading.PhysicalDpi==Reading.VirtualDpi,
     PhysicalWidth=1920,PhysicalHeight=1080,PhysicalDpi=Reading.PhysicalDpi,VirtualWidth=1920,VirtualHeight=1080,VirtualDpi=Reading.VirtualDpi};
   }
   public string SaveRecovery(DisplayBackend.Snapshot original){Events.Add("snapshot");return "fake-recovery-no-file";}
   public IAutoSetupGuardian StartGuardian(string path){Events.Add("guardian");return Guard;}
   public void Record(string path,string detail){Recorded=detail;}
   public Task<bool> CompleteRecoveryAsync(Task<bool> stopped,bool safe){Archives++;return Task.FromResult(stopped.Result && safe);}
  }
  sealed class Dpi:IDpiPlatform {
   internal readonly Scene Scene;internal readonly Action Gate;internal int Sets,Reads;internal bool NoAck;internal Action BeforeSet;internal int FirstReadDelay;
   internal Dpi(Scene scene,Action gate){Scene=scene;Gate=gate;}
   public DpiReading Read(){
    if(++Reads==1)Scene.Clock.Now+=FirstReadDelay;
    var r=Scene.Reading;return new DpiReading{PhysicalDevice=r.PhysicalDevice,VirtualDevice=r.VirtualDevice,PhysicalSource=r.PhysicalSource,VirtualSource=r.VirtualSource,Width=r.Width,Height=r.Height,VirtualWidth=r.VirtualWidth,VirtualHeight=r.VirtualHeight,PhysicalDpi=r.PhysicalDpi,VirtualDpi=r.VirtualDpi,Min=r.Min,Current=r.Current,Max=r.Max,ExactVirtual=r.ExactVirtual,Cloned=r.Cloned};
   }
   public void SetVirtual(DpiReading expected,int relative){
    if(BeforeSet!=null)BeforeSet();Gate();Sets++;Scene.Events.Add("dpi");if(!NoAck){Scene.Reading.Current=relative;Scene.Reading.VirtualDpi=Scene.Reading.PhysicalDpi;}
   }
   public void Delay(int milliseconds){Scene.Clock.Now+=milliseconds;}
  }
  static AutoSetupOutcome Run(Scene scene,Action<Dpi,AutoSetupAttempt> configure,out Dpi dpi){
   Dpi created=null;using(var attempt=new AutoSetupAttempt(0,scene.Clock,new Scheduler())){
    var platform=new DpiMatchedAutoSetup(scene,gate=>{created=new Dpi(scene,gate);if(configure!=null)configure(created,attempt);return created;});
    var result=DisplayAutoSetup.Run(platform,attempt,a=>a(),(live,final)=>{scene.Saves++;return scene.SaveOk;},()=>scene.CommitOk,()=>{scene.Rollbacks++;return true;});
    dpi=created;return result;
   }
  }
  static void Pump(ConcurrentQueue<Action> callbacks, Func<bool> finished){
   if(!SpinWait.SpinUntil(()=>{
    Action callback;while(callbacks.TryDequeue(out callback))callback();
    return finished();
   },5000))throw new Exception("State did not settle");
  }
  static void ChangeDuringPreparation(){
   var scene=new Scene();
   var callbacks=new ConcurrentQueue<Action>();var evidence=new Evidence();
   using(var state=new DisplaySetupState(a=>callbacks.Enqueue(a),evidence,
       ()=>new DpiMatchedAutoSetup(scene,gate=>new Dpi(scene,gate)),scene.Probe,scene.Clock,new Scheduler())){
    evidence.Saved=state.SignalTopologyChange;
    Check(state.AutoPrepare(),"protected preparation begins with fake native operations");
    Pump(callbacks,()=>!state.Preparing);
    Check(state.LastAutoOutcome.Success && state.HasTrustedPreparation && !state.IsReady,
        "a topology signal during the successful evidence save holds readiness without interrupting preparation");
    Check(state.SceneSettling && state.HasSettledResult && !state.HasPresentableResult && !state.CanPrepareDisplay,
        "successful preparation with an outstanding settling check does not allow duplicate preparation or an attention notice");
    scene.Clock.Now+=2000;state.CheckSettlingScene();Pump(callbacks,()=>!state.Checking);
    Check(!state.IsReady,"preparation completion does not skip the settling confirmation");
    scene.Clock.Now+=2000;state.CheckSettlingScene();Pump(callbacks,()=>state.IsReady);
    Check(state.IsReady && evidence.Value.Completed==evidence.Value.Observed,"settled original layout reuses successful preparation");
   }
  }
  static int Main(){try{
   Check(DisplaySetupState.CreateDefaultAutoPlatform() is DpiMatchedAutoSetup,"actual production factory selects the preparation-only DPI adapter without starting product Main");
   Check(DisplayBackend.IsQueryBufferWithinLimits(DisplayBackend.QueryAll,582,1746),
       "all-paths query accepts the buffer size that blocked an upgrade");
   Check(DisplayBackend.IsQueryBufferWithinLimits(DisplayBackend.QueryAll,8192,7168) &&
       !DisplayBackend.IsQueryBufferWithinLimits(DisplayBackend.QueryAll,8192,7169) &&
       !DisplayBackend.IsQueryBufferWithinLimits(DisplayBackend.QueryAll,uint.MaxValue,uint.MaxValue),
       "all-paths query enforces the combined byte budget without count overflow");
   Check(DisplayBackend.IsQueryBufferWithinLimits(DisplayBackend.QueryActive,256,1024) &&
       !DisplayBackend.IsQueryBufferWithinLimits(DisplayBackend.QueryActive,257,1024) &&
       !DisplayBackend.IsQueryBufferWithinLimits(DisplayBackend.QueryActive,256,1025),
       "active path queries retain their existing path and mode bounds");
   var output=new Scene();
   Check(DisplayBackend.HasOriginalPhysicalOutput(output.Plan.Original,output.VirtualOnly,output.Current),"physical-only output matches the original physical display");
   var virtualRoute=output.VirtualOnly.Paths[0];
   virtualRoute.Flags=DisplayBackend.VirtualMode;
   var offPlan=DisplayBackend.BuildPlan(output.Current,new List<DisplayBackend.Route>{new DisplayBackend.Route{
       Path=virtualRoute,Device=new DisplayTarget{Available=true,Technology=17,DevicePath="virtual",AdapterPath="virtual-adapter"}
   }},"virtual");
   var planned=new DisplayBackend.Snapshot{Paths=offPlan.Paths,Modes=offPlan.Modes,DevicePaths=new[]{offPlan.DevicePath},AdapterPaths=new[]{offPlan.AdapterPath}};
   var virtualPaths=(DisplayBackend.PathInfo[])planned.Paths.Clone();
   virtualPaths[0].Flags |= DisplayBackend.VirtualMode;
   virtualPaths[0].Source.ModeIndex=0xffff;
   virtualPaths[0].Target.ModeIndex=0x10002;
   var targetMode=new DisplayBackend.ModeInfo{InfoType=2,Id=virtualPaths[0].Target.Id,Adapter=virtualPaths[0].Target.Adapter};
   var desktopMode=new DisplayBackend.ModeInfo{InfoType=3,Desktop=new DisplayBackend.DesktopImage{SourceWidth=1920,SourceHeight=1080}};
   desktopMode.Desktop.Region.Right=desktopMode.Desktop.Clip.Right=1920;
   var onlyVirtual=new DisplayBackend.Snapshot{Paths=virtualPaths,Modes=new[]{planned.Modes[0],targetMode,desktopMode},
       DevicePaths=planned.DevicePaths,AdapterPaths=planned.AdapterPaths};
   Check(!DisplayBackend.HasOriginalPhysicalOutput(output.Plan.Original,output.VirtualOnly,onlyVirtual),"expected virtual-only output is not an unexpected wake");
   var both=output.Plan.Extended;
   Check(DisplayBackend.HasOriginalPhysicalOutput(output.Plan.Original,output.VirtualOnly,both),"the original physical display is recognized with the expected virtual display");
   Check(DisplayBackend.HasRestoredSnapshot(output.Plan.Original,output.Current) &&
       !DisplayBackend.HasRestoredSnapshot(output.Plan.Original,both),
       "an unexpected physical output can release recovery ownership only after an exact readback");
   var foreignOutput = new DisplayBackend.Snapshot{Paths=onlyVirtual.Paths,Modes=onlyVirtual.Modes,
       DevicePaths=new[]{"foreign-virtual"},AdapterPaths=new[]{"foreign-adapter"}};
   int work=0, calls=0;
   Action changed=()=>work++;
   Func<Func<bool>,bool> submit=apply=>apply();
   Check(DisplayBackend.ObserveOffOutput(output.Plan.Original,output.VirtualOnly,onlyVirtual,()=>foreignOutput,()=>true)==DisplayBackend.OriginalOutput.External,
       "an unrelated output is external even if it reuses the virtual target numbers");
   var rotated = new DisplayBackend.Snapshot { Paths=(DisplayBackend.PathInfo[])onlyVirtual.Paths.Clone(),
       Modes=onlyVirtual.Modes,DevicePaths=onlyVirtual.DevicePaths,AdapterPaths=onlyVirtual.AdapterPaths };
   rotated.Paths[0].Target.Rotation++;
   Check(!DisplayBackend.TryApplyManagedRestore(onlyVirtual,()=>foreignOutput,changed,changed,submit,()=>true) &&
       !DisplayBackend.TryApplyManagedRestore(onlyVirtual,()=>both,changed,changed,submit,()=>true) &&
       !DisplayBackend.TryApplyManagedRestore(onlyVirtual,()=>rotated,changed,changed,submit,()=>true) &&
       !DisplayBackend.TryApplyManagedRestore(planned,()=>onlyVirtual,changed,changed,submit,()=>true) &&
       !DisplayBackend.TryApplyManagedRestore(onlyVirtual,()=>output.Current,changed,changed,submit,()=>true) && work==0,
       "restore never validates or writes a foreign, mixed, or already returned layout");
   Check(!DisplayBackend.TryApplyManagedRestore(onlyVirtual,()=>calls++==0?onlyVirtual:foreignOutput,changed,changed,submit,()=>true) && work==1,
       "scene change during native validation prevents APPLY");
   Check(!DisplayBackend.TryApplyManagedRestore(onlyVirtual,()=>onlyVirtual,changed,changed,apply=>false,()=>true) && work==2,
       "scene epoch failure at submission prevents APPLY");
   bool versionCurrent = true; calls = 0;
   Check(!DisplayBackend.TryApplyManagedRestore(onlyVirtual, () => {
       if (++calls == 2) versionCurrent = false;
       return onlyVirtual;
   }, changed, changed, submit, () => versionCurrent) && work == 3,
       "a topology notification during the last read inside admission prevents APPLY");
   Check(DisplayBackend.TryApplyManagedRestore(onlyVirtual,()=>onlyVirtual,changed,changed,submit,()=>true) && work==5,
       "owned display permits one validated restoration");
   using (var proof = new MemoryStream()) {
       DisplayBackend.WriteSnapshot(proof,onlyVirtual,DisplayBackend.SnapshotKind.OffProof);
       proof.Position = 0;
       var guardProof = DisplayBackend.ReadSnapshot(proof,DisplayBackend.SnapshotKind.OffProof);
       Check(DisplayBackend.MatchesManagedOff(guardProof,onlyVirtual),"watchdog can read the verified virtual-only layout");
       onlyVirtual.Paths[0].Target.Refresh = new DisplayBackend.Rational { Numerator=60000,Denominator=1001 };
       Check(!DisplayBackend.MatchesManagedOff(guardProof,onlyVirtual),"watchdog rejects timing changes with unchanged connector identity");
       onlyVirtual.Paths[0].Target.Refresh = guardProof.Paths[0].Target.Refresh;
       onlyVirtual.Modes[2].Desktop.Clip.Right--;
       Check(!DisplayBackend.MatchesManagedOff(guardProof,onlyVirtual),"watchdog rejects a desktop clip change on the same route");
       onlyVirtual.Modes[2].Desktop.Clip.Right++;
       var plannedFallback=new DisplayBackend.Snapshot{Paths=(DisplayBackend.PathInfo[])onlyVirtual.Paths.Clone(),
           Modes=(DisplayBackend.ModeInfo[])onlyVirtual.Modes.Clone(),DevicePaths=onlyVirtual.DevicePaths,AdapterPaths=onlyVirtual.AdapterPaths};
       plannedFallback.Paths[0].Target.Refresh=new DisplayBackend.Rational{Numerator=60000,Denominator=1001};
       plannedFallback.Modes[2].Desktop.Clip.Right--;
       Check(DisplayBackend.MatchesDeferredManagedOff(plannedFallback,onlyVirtual),
           "a delayed read can seal a proof when route identity matches while refresh and desktop image settle to live values");
       string proofPath=Path.Combine(Path.GetTempPath(),"screenoff-proof-"+Guid.NewGuid().ToString("N")+".off");
       try {
           Check(!DisplayBackend.SaveOffProof(proofPath,onlyVirtual,()=>false) && !File.Exists(proofPath),
               "a changed topology version prevents credential publication");
           Check(DisplayBackend.SaveOffPlan(proofPath+".plan",planned) && File.Exists(proofPath+".plan"),
               "the real BuildPlan output persists before APPLY without a target mode");
           bool exactProof;
       string recoveryPath=proofPath.Substring(0,proofPath.Length-4);
       var recoveryLog=new System.Collections.Generic.List<string>();
       var plannedProof=Guardian.LoadOffRecoveryProof(recoveryPath,out exactProof,recoveryLog.Add);
       Check(plannedProof!=null && !exactProof && DisplayBackend.MatchesDeferredManagedOff(plannedProof,onlyVirtual),
           "watchdog can use the source-only plan after reading back the exact managed route");
       var outputScaled=new DisplayBackend.Snapshot{Paths=(DisplayBackend.PathInfo[])onlyVirtual.Paths.Clone(),
           Modes=onlyVirtual.Modes,DevicePaths=onlyVirtual.DevicePaths,AdapterPaths=onlyVirtual.AdapterPaths};
       outputScaled.Paths[0].Target.Scaling=3;
       Check(DisplayBackend.MatchesDeferredManagedOff(plannedProof,outputScaled) &&
           !DisplayBackend.MatchesManagedOff(guardProof,outputScaled),
           "Windows-selected output scaling can match the source-only plan but cannot override verified scaling");
       var changedSource=new DisplayBackend.Snapshot{Paths=outputScaled.Paths,
           Modes=(DisplayBackend.ModeInfo[])outputScaled.Modes.Clone(),DevicePaths=outputScaled.DevicePaths,AdapterPaths=outputScaled.AdapterPaths};
       changedSource.Modes[0].Source.Width--;
       Check(!DisplayBackend.MatchesDeferredManagedOff(plannedProof,foreignOutput) &&
           !DisplayBackend.MatchesDeferredManagedOff(plannedProof,both) &&
           !DisplayBackend.MatchesDeferredManagedOff(plannedProof,rotated) &&
           !DisplayBackend.MatchesDeferredManagedOff(plannedProof,changedSource) &&
           !DisplayBackend.MatchesDeferredManagedOff(plannedProof,planned),
           "the source-only plan rejects a foreign, mixed, rotated, resized or incomplete live layout");
       File.Copy(proofPath+".plan",proofPath);
       Check(DisplayBackend.PublishOffProofReady(proofPath) &&
           Guardian.LoadOffRecoveryProof(recoveryPath,out exactProof,recoveryLog.Add)==null &&
           exactProof && recoveryLog.Count==1,
           "a matching ready hash does not let an incomplete plan stand in for exact proof");
       File.Delete(proofPath+".ready");
       recoveryLog.Clear();
       Check(DisplayBackend.SaveOffProof(proofPath,onlyVirtual) && DisplayBackend.SaveOffProof(proofPath,plannedFallback),
               "a newer verified off proof atomically replaces the earlier proof");
           Check(DisplayBackend.PublishOffProofReady(proofPath) && File.Exists(proofPath+".ready"),
               "only a post-version-check ready marker exposes the proof to the watchdog");
           var exactSnapshot=Guardian.LoadOffRecoveryProof(recoveryPath,out exactProof,recoveryLog.Add);
       Check(exactProof && exactSnapshot!=null && !DisplayBackend.MatchesManagedOff(exactSnapshot,onlyVirtual) &&
           DisplayBackend.MatchesDeferredManagedOff(plannedProof,onlyVirtual),
           "a published exact proof wins over a plan that would accept the changed timing or clip");
       int exactAttempts=0, planAttempts=0, applyAttempts=0;
       Check(!Guardian.TryRecoverOffProof(exactSnapshot,exactProof,
           exact => {
               exactAttempts++;
               return DisplayBackend.TryApplyManagedRestore(exact,()=>onlyVirtual,()=>{},()=>applyAttempts++,submit,()=>true);
           }, plan => { planAttempts++; applyAttempts++; return true; }) &&
           exactAttempts==1 && planAttempts==0 && applyAttempts==0,
           "the real watchdog selection never attempts plan recovery after an exact mismatch");
       string savedMarker=File.ReadAllText(proofPath+".ready");
       File.WriteAllText(proofPath+".ready","invalid hash");
       Check(Guardian.LoadOffRecoveryProof(recoveryPath,out exactProof,recoveryLog.Add)==null &&
           exactProof && recoveryLog.Count==1,
           "invalid published exact proof cannot fall back to the weaker plan");
       File.WriteAllText(proofPath+".ready",savedMarker);
       using(var replacementStream=new FileStream(proofPath,FileMode.Open,FileAccess.Read,FileShare.Read)) {
               var stored=DisplayBackend.ReadSnapshot(replacementStream,DisplayBackend.SnapshotKind.OffProof);
               Check(stored.Paths[0].Target.Refresh.Numerator==plannedFallback.Paths[0].Target.Refresh.Numerator &&
                   stored.Modes[2].Desktop.Clip.Right==plannedFallback.Modes[2].Desktop.Clip.Right,
                   "replacement proof contains the newer topology rather than the stale snapshot");
           }
       } finally {
           try{if(File.Exists(proofPath+".ready"))File.Delete(proofPath+".ready");}catch{}
           try{if(File.Exists(proofPath+".plan"))File.Delete(proofPath+".plan");}catch{}
           try{if(File.Exists(proofPath))File.Delete(proofPath);}catch{}
       }
       Check(!DisplayBackend.CanSealDeferredOffProof("proof",1,2,plannedFallback,onlyVirtual),
           "a delayed read cannot seal after a newer topology notification");
       plannedFallback.DevicePaths=new[]{"foreign"};
       Check(!DisplayBackend.MatchesDeferredManagedOff(plannedFallback,onlyVirtual),
           "a delayed read still rejects a different managed route");
   }
   var physicalPaths = (DisplayBackend.PathInfo[])output.Current.Paths.Clone();
   physicalPaths[0].Flags |= DisplayBackend.VirtualMode; physicalPaths[0].Source.ModeIndex = 0xffff;
   physicalPaths[0].Target.ModeIndex = 0x10002;
   var originalDesktop = new DisplayBackend.Snapshot { Paths=physicalPaths, DevicePaths=output.Current.DevicePaths,
       AdapterPaths=output.Current.AdapterPaths,Modes=new[]{output.Current.Modes[0],output.Current.Modes[1],desktopMode} };
   var changedDesktop = new DisplayBackend.Snapshot { Paths=physicalPaths, DevicePaths=originalDesktop.DevicePaths,
       AdapterPaths=originalDesktop.AdapterPaths,Modes=(DisplayBackend.ModeInfo[])originalDesktop.Modes.Clone() };
   changedDesktop.Modes[2].Desktop.Region.Bottom++;
   Check(!DisplayBackend.HasRestoredSnapshot(originalDesktop,changedDesktop),
       "original desktop image region must match before releasing recovery ownership");
   var profile = DisplaySetupProbe.FormatProfile("physical","adapter",1920,1080,120,1,"vdd","vdd-adapter","driver|1.2");
   var scaled = DisplaySetupProbe.FormatProfile("physical","adapter",1920,1080,144,1,"vdd","vdd-adapter","driver|1.2");
   Check(DisplayReadinessPolicy.DescribeChange(profile,scaled,false).Contains("缩放"),
       "real nine-part fingerprint reports changed DPI");
   var newTiming = new DisplayBackend.Snapshot{Paths=(DisplayBackend.PathInfo[])output.Current.Paths.Clone(),
       Modes=output.Current.Modes,DevicePaths=output.Current.DevicePaths,AdapterPaths=output.Current.AdapterPaths};
   newTiming.Paths[0].Target.Refresh.Numerator++;
   int observations=0;
   Check(DisplayBackend.ObserveOffOutput(output.Plan.Original,output.VirtualOnly,onlyVirtual,()=>observations++==0?output.Current:newTiming,()=>true)
       ==DisplayBackend.OriginalOutput.ActiveWithDifferentLayout && observations==2,
       "matching DPI proof cannot release recovery if CCD timing changed before the final readback");
   ChangeDuringPreparation();
   var replaced=new DisplayBackend.Snapshot{Paths=both.Paths,Modes=both.Modes,DevicePaths=new[]{"another-physical","virtual"},AdapterPaths=both.AdapterPaths};
   Check(!DisplayBackend.HasOriginalPhysicalOutput(output.Plan.Original,output.VirtualOnly,replaced),"a different device with reused target id cannot trigger automatic retry");
   var readOnly=new Scene();int factories=0;var readOnlyAdapter=new DpiMatchedAutoSetup(readOnly,gate=>{factories++;throw new Exception("Read-only probe must not create a write-capable platform");});
   readOnlyAdapter.Probe();readOnlyAdapter.Probe();Check(factories==0 && readOnly.Applies==0,"ordinary Probe remains read-only and never creates DPI write capability");
   Dpi dpi;var good=new Scene();var result=Run(good,(d,a)=>d.FirstReadDelay=3200,out dpi);
   Check(result.Success && result.Live.MatchingLive && result.Final.PhysicalOnly && result.Final.Compatible,"real preparation state machine reaches committed readiness with fake DPI and display platforms");
   Check(dpi.Sets==1 && good.Reading.VirtualDpi==120 && good.Probes==4,"one virtual-only setter precedes two extended and two physical-only proofs");
   Check(good.Events.IndexOf("snapshot")<good.Events.IndexOf("guardian") && good.Events.IndexOf("guardian")<good.Events.IndexOf("extend") && good.Events.IndexOf("extend")<good.Events.IndexOf("dpi") && good.Events.IndexOf("dpi")<good.Events.IndexOf("proof-extended"),"snapshot and guardian own recovery before adjustment; slow adjustment is outside read-only proof budget");
   Check(good.Guard.Stops==1 && good.Guard.Relinquished==0 && result.ArchiveConfirmation.Result && good.Archives==1,"adapter forwards successful guardian stop and owned snapshot completion exactly once");
   Check(good.Recorded.Contains("virtual_dpi_matching=verified") && good.Recorded.Contains("physical_dpi=120"),"final bounded preparation diagnostic includes actual scale outcome");
   foreach(uint physical in new[]{120u,144u}){
    var fresh=new Scene();fresh.Reading.PhysicalDpi=physical;result=Run(fresh,null,out dpi);
    Check(result.Success && dpi.Sets==1 && fresh.Reading.VirtualDpi==physical,"separate explicit attempt reads and matches current physical DPI "+physical);
   }
   var same=new Scene();same.Reading.VirtualDpi=120;same.Reading.Current=1;result=Run(same,null,out dpi);
   Check(result.Success && dpi.Sets==0,"already matching scaling is still measured but never rewritten");
   foreach(string failure in new[]{"cancel","deadline","guardian","layout"}){
    var scene=new Scene();result=Run(scene,(d,a)=>d.BeforeSet=()=>{
     if(failure=="cancel")a.Cancel();if(failure=="deadline")scene.Clock.Now=30000;if(failure=="guardian")scene.Guard.Alive=false;if(failure=="layout")scene.Current=scene.Plan.PhysicalOnly;
    },out dpi);
    Check(!result.Success && dpi.Sets==0 && result.OriginalVerified && !result.RecoveryUnresolved,failure+" at final submission gate prevents write and confirms original layout");
    Check(scene.Saves==0 && scene.Rollbacks==0 && scene.Guard.Stops==1,failure+" does not save readiness or bypass guardian cleanup");
   }
   var noAck=new Scene();result=Run(noAck,(d,a)=>d.NoAck=true,out dpi);
   Check(!result.Success && dpi.Sets==1 && result.OriginalVerified && noAck.Probes==0,"unconfirmed adjustment is never repeated or passed to stable proof; original layout recovers");
   var failedSave=new Scene{SaveOk=false};result=Run(failedSave,null,out dpi);
   Check(!result.Success && result.OriginalVerified && failedSave.Rollbacks==1 && dpi.Sets==1,"failed evidence save rolls back settings and layout without adjusting DPI during recovery");
   var rejectedCommit=new Scene{CommitOk=false};result=Run(rejectedCommit,null,out dpi);
   Check(!result.Success && result.Live.MatchingLive && result.Final.Compatible && result.OriginalVerified && rejectedCommit.Rollbacks==1 && dpi.Sets==1,"late commit cancellation retains original recovery and does not treat proof as product success");
   var foreign=new Scene();result=Run(foreign,(d,a)=>d.BeforeSet=()=>{
    var current=foreign.Current;foreign.Current=new DisplayBackend.Snapshot{Paths=current.Paths,Modes=current.Modes,AdapterPaths=current.AdapterPaths,DevicePaths=new[]{"another-physical","virtual"}};
   },out dpi);
   Check(!result.Success && dpi.Sets==0 && result.RecoveryUnresolved && !result.OriginalVerified,"foreign display identity prevents DPI write and is not overwritten as a claimed recovery");
   Check(foreign.Guard.Relinquished==1 && foreign.Guard.Stops==0 && !result.ArchiveConfirmation.Result,"unresolved scope change retains recovery responsibility and fault material");
   Console.WriteLine("RESULT checks="+checks+" failures=0; real state machine with fake clock/platform/store only; no native setter/APPLY/hooks/product Main.");return 0;
  }catch(Exception ex){Console.WriteLine("FAIL "+ex);return 1;}}
 }
}
