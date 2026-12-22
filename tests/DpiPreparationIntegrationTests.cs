using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OledPrototype;
using ScreenOffTray;
using ScreenOffTray.Playback;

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
   internal readonly List<bool> ApplyStages=new List<bool>();
   public bool IsAlive{get{return Alive;}}
   public void Arm(){} public void Pulse(){} public void Stop(){Stops++;}
   public void MarkApply(bool physicalOnly){ApplyStages.Add(physicalOnly);}
   public Task<bool> StopAsync(){Stops++;return Task.FromResult(true);}
   public void Relinquish(){Relinquished++;}
  }
  sealed class Evidence:IDisplayEvidenceStore {
   internal DisplayEvidence Value;internal int Saves;
   internal Action Saved;
   public DisplayEvidence Load(){return Value;}
   public void Save(DisplayEvidence value){Saves++;Value=value;if(Saved!=null)Saved();}
  }
  sealed class Topology {
   internal DisplayBackend.Snapshot Snapshot;
   internal readonly List<DisplayBackend.Route> Routes=new List<DisplayBackend.Route>();
  }
  static DisplayBackend.ModeInfo SourceModeInfo(uint id,uint adapterLow,uint width,uint height,int x,int y){
   return new DisplayBackend.ModeInfo{InfoType=1,Id=id,Adapter=new DisplayBackend.Luid{Low=adapterLow},
    Source=new DisplayBackend.SourceMode{Width=width,Height=height,PixelFormat=4,X=x,Y=y}};
  }
  static DisplayBackend.ModeInfo TargetModeInfo(uint id,uint adapterLow){
   return new DisplayBackend.ModeInfo{InfoType=2,Id=id,Adapter=new DisplayBackend.Luid{Low=adapterLow}};
  }
  static DisplayBackend.PathInfo MakePath(uint sourceAdapter,uint sourceId,uint targetAdapter,uint targetId,
      uint sourceMode,uint targetMode,uint technology){
   return new DisplayBackend.PathInfo{
    Source=new DisplayBackend.PathSource{Adapter=new DisplayBackend.Luid{Low=sourceAdapter},Id=sourceId,ModeIndex=sourceMode},
    Target=new DisplayBackend.PathTarget{Adapter=new DisplayBackend.Luid{Low=targetAdapter},Id=targetId,
     ModeIndex=targetMode,Technology=technology,Rotation=1,Scaling=1,Available=1},
    Flags=DisplayBackend.Active
   };
  }
  static DisplayBackend.Route Route(DisplayBackend.PathInfo path,string device,string adapter,string name){
   return new DisplayBackend.Route{Path=path,Device=new DisplayTarget{Name=name,DevicePath=device,
    AdapterPath=adapter,Technology=path.Target.Technology,Available=true,Active=true}};
  }
  const string ManagedVirtualAdapter=@"\\?\ROOT#DISPLAY#MTTVDD#5b45201d-f2f2-4f3b-85bb-30ff1f953599";
  const string ForeignVirtualAdapter=@"\\?\ROOT#DISPLAY#FOREIGN#5b45201d-f2f2-4f3b-85bb-30ff1f953599";
  static DisplayBackend.SourceMode Source(DisplayBackend.Snapshot snapshot,int pathIndex){
   return snapshot.Modes[DisplayBackend.SourceIndex(snapshot.Paths[pathIndex])].Source;
  }
  static Topology ManyPhysical(int count){
   uint[] widths={1920,2560,1280,1600,1366,1024,1280,1600};
   var paths=new DisplayBackend.PathInfo[count];var modes=new DisplayBackend.ModeInfo[count*2];
   var devices=new string[count];var adapters=new string[count];var result=new Topology();
   int x=0;
   for(int i=0;i<count;i++){
    uint id=(uint)i+1;uint width=widths[i%widths.Length];
    uint height=width==1920?1080u:width==2560?1440u:width==1280?720u:900u;
    var path=MakePath(10,id,10,id,(uint)(i*2),(uint)(i*2+1),5);
    paths[i]=path;
    modes[i*2]=SourceModeInfo(id,10,width,height,x,0);modes[i*2+1]=TargetModeInfo(id,10);
    devices[i]="display-"+id;adapters[i]="physical-adapter-"+id;
    result.Routes.Add(Route(path,devices[i],adapters[i],devices[i]));
    x=checked(x+(int)width);
   }
   result.Snapshot=new DisplayBackend.Snapshot{Paths=paths,Modes=modes,DevicePaths=devices,AdapterPaths=adapters};
   return result;
  }
  static Topology AddVirtual(Topology source,string device){
   return AddVirtual(source,device,ManagedVirtualAdapter);
  }
  static Topology AddVirtual(Topology source,string device,string virtualAdapter){
   var old=source.Snapshot;int mode=old.Modes.Length;int virtualX=0;
   for(int i=0;i<old.Paths.Length;i++){
    var current=Source(old,i);
    virtualX=Math.Max(virtualX,checked(current.X+(int)current.Width));
   }
   var path=MakePath(20,1,20,2,(uint)mode,(uint)mode+1,17);
   var paths=new DisplayBackend.PathInfo[old.Paths.Length+1];Array.Copy(old.Paths,paths,old.Paths.Length);paths[paths.Length-1]=path;
   var modes=new DisplayBackend.ModeInfo[mode+2];Array.Copy(old.Modes,modes,mode);
   modes[mode]=SourceModeInfo(1,20,1920,1080,virtualX,0);modes[mode+1]=TargetModeInfo(2,20);
   var devices=new string[old.DevicePaths.Length+1];Array.Copy(old.DevicePaths,devices,old.DevicePaths.Length);devices[devices.Length-1]=device;
   var adapters=new string[old.AdapterPaths.Length+1];Array.Copy(old.AdapterPaths,adapters,old.AdapterPaths.Length);adapters[adapters.Length-1]=virtualAdapter;
   var result=new Topology{Snapshot=new DisplayBackend.Snapshot{Paths=paths,Modes=modes,DevicePaths=devices,AdapterPaths=adapters}};
   result.Routes.AddRange(source.Routes);
   result.Routes.Add(Route(path,device,virtualAdapter,device));
   return result;
  }
  static Topology AddVirtualRoute(Topology source,string device){
   var path=MakePath(20,1,20,2,0,DisplayBackend.Invalid,17);path.Flags=0;
   var result=new Topology{Snapshot=source.Snapshot};
   result.Routes.AddRange(source.Routes);
   result.Routes.Add(Route(path,device,ManagedVirtualAdapter,device));
   return result;
  }
  static DisplayBackend.Snapshot Clone(DisplayBackend.Snapshot source){
   return new DisplayBackend.Snapshot{Paths=(DisplayBackend.PathInfo[])source.Paths.Clone(),
    Modes=(DisplayBackend.ModeInfo[])source.Modes.Clone(),DevicePaths=(string[])source.DevicePaths.Clone(),
    AdapterPaths=(string[])source.AdapterPaths.Clone()};
  }
  static DisplayBackend.Snapshot WithoutPrimary(DisplayBackend.Snapshot source){
   return new DisplayBackend.Snapshot{Paths=new[]{source.Paths[1]},Modes=(DisplayBackend.ModeInfo[])source.Modes.Clone(),
    DevicePaths=new[]{source.DevicePaths[1]},AdapterPaths=new[]{source.AdapterPaths[1]}};
  }
  static DisplayBackend.Snapshot RoundTrip(DisplayBackend.Snapshot source){
   using(var stream=new MemoryStream()){
    DisplayBackend.WriteSnapshot(stream,source);stream.Position=0;
    return DisplayBackend.ReadSnapshot(stream);
   }
  }
  static bool Throws(Action action){try{action();}catch{return true;}return false;}
  sealed class Scene:IAutoSetupPlatform,IAutoSetupRecoveryCompletion {
   internal readonly Clock Clock=new Clock();internal readonly Guard Guard=new Guard();
   internal readonly AutoSetupPlan Plan;internal readonly DisplayBackend.Plan VirtualOnly;internal DisplayBackend.Snapshot Current;
   internal readonly List<string> Events=new List<string>();
   internal int Applies,Probes,Archives,Rollbacks,Saves;internal string Recorded;
   internal bool SaveOk=true,CommitOk=true;internal Action<int> ProbeReturned,ApplyReturned;
   internal Exception PlanFailure;
   internal Func<AutoSetupPlan> CurrentPlan;
   internal Action GuardianBeforeApply;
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
    VirtualOnly=new DisplayBackend.Plan{Paths=new[]{virtualPath},Modes=new[]{new DisplayBackend.ModeInfo{InfoType=1,Id=1,Adapter=virtualPath.Source.Adapter,Source=original.Modes[0].Source}},DevicePath="virtual",AdapterPath=ManagedVirtualAdapter};
    Plan=DisplayAutoCcd.Build(original,VirtualOnly);
    Current=original;
   }
   public AutoSetupPlan PlanCheck(){if(PlanFailure!=null)throw PlanFailure;return CurrentPlan==null?Plan:CurrentPlan();}
   public DisplayBackend.Snapshot Capture(){return Current;}
   public void Validate(DisplayBackend.Snapshot snapshot){}
   public void Apply(DisplayBackend.Snapshot expected,DisplayBackend.Snapshot desired,Action before){
    var activePlan = CurrentPlan == null ? Plan : CurrentPlan();
    bool recoveringDetach = activePlan.Extended == null && Object.ReferenceEquals(desired,activePlan.Original);
    DisplayBackend.VerifySwitchSnapshot(expected,Current,true,recoveringDetach);
    if(GuardianBeforeApply!=null)GuardianBeforeApply();
    DisplayBackend.VerifySwitchSnapshot(expected,Current,true,recoveringDetach);before();Applies++;
    if(Object.ReferenceEquals(desired,Plan.Extended)){
     Events.Add("extend");var paths=(DisplayBackend.PathInfo[])desired.Paths.Clone();var modes=new DisplayBackend.ModeInfo[desired.Modes.Length+1];Array.Copy(desired.Modes,modes,desired.Modes.Length);
     paths[1].Target.ModeIndex=(uint)desired.Modes.Length;
     modes[modes.Length-1]=new DisplayBackend.ModeInfo{InfoType=2,Id=paths[1].Target.Id,Adapter=paths[1].Target.Adapter};
     Current=new DisplayBackend.Snapshot{Paths=paths,Modes=modes,DevicePaths=desired.DevicePaths,AdapterPaths=desired.AdapterPaths};
    }else{Events.Add(Object.ReferenceEquals(desired,Plan.Original)?"original":"physical");Current=desired;}
    if(ApplyReturned!=null)ApplyReturned(Applies);
   }
   public DisplaySetupResult Probe(){
    Probes++;Clock.Now+=20;bool physical=Current.Paths.Length==1;Events.Add(physical?"proof-physical":"proof-extended");
     var result=new DisplaySetupResult{Profile="profile-"+Reading.PhysicalDpi,PhysicalOnly=physical,Compatible=physical,MatchingLive=!physical && Reading.PhysicalDpi==Reading.VirtualDpi,
      SceneObserved=true,PhysicalWidth=1920,PhysicalHeight=1080,PhysicalDpi=Reading.PhysicalDpi,VirtualWidth=1920,VirtualHeight=1080,VirtualDpi=Reading.VirtualDpi};
     if(ProbeReturned!=null)ProbeReturned(Probes);
     return result;
   }
   public string SaveRecovery(AutoSetupPlan plan){Events.Add("snapshot");return "fake-recovery-no-file";}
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
  static DisplaySetupResult PreparationScene(string profile,bool observed,bool unusable,bool modeMissing){
   return new DisplaySetupResult{Profile=profile,PhysicalOnly=true,Compatible=true,SceneObserved=observed,SceneUnusable=unusable,
    VirtualModeMissing=modeMissing,PhysicalWidth=1920,PhysicalHeight=1080,PhysicalDpi=120,VirtualWidth=1920,VirtualHeight=1080,VirtualDpi=120};
  }
  static DisplaySetupState CreateAutomaticState(Scene scene,ConcurrentQueue<Action> callbacks,Evidence evidence){
   return new DisplaySetupState(a=>callbacks.Enqueue(a),evidence,
    ()=>new DpiMatchedAutoSetup(scene,gate=>new Dpi(scene,gate)),scene.Probe,scene.Clock,new Scheduler());
  }
  static DisplaySetupResult SettleAutomaticScene(DisplaySetupState state,ConcurrentQueue<Action> callbacks,string name){
   state.Recheck();Pump(callbacks,()=>state.HasSettledResult);
   var scene=state.SettledScene;Check(scene!=null,name);return scene;
  }
  static void AutomaticPreparationPolicy(){
   var valid=PreparationScene("physical",true,false,false);
   var first=new AutomaticDisplayPreparation(true);
   Check(first.FirstInstallPending && !first.IsPendingFor(valid,true) && !first.FirstInstallPending,
    "first install with an already ready scene reuses it and clears pending");
   var unknown=PreparationScene("",false,false,false);
   var remote=PreparationScene("remote",true,true,false);
   var multiple=PreparationScene("multiple",true,true,false);
   var missing=PreparationScene("physical",true,false,true);
   Check(!AutomaticDisplayPreparation.CanUseScene(unknown) && !AutomaticDisplayPreparation.CanUseScene(remote) &&
    !AutomaticDisplayPreparation.CanUseScene(multiple) && !AutomaticDisplayPreparation.CanUseScene(missing),
    "unknown, remote, multiple-output and mode-missing scenes are not eligible");
   var repeat=new AutomaticDisplayPreparation(false);
   Check(!repeat.IsPendingFor(valid,false),"ordinary startup observes the baseline without automatically changing it");
   repeat.DisplayChanged();
   Check(!repeat.IsPendingFor(valid,false),"a duplicate notification for the unchanged baseline does not start preparation");
   repeat.DisplayChanged();
   var changed=PreparationScene("physical-new",true,false,false);
   Check(repeat.IsPendingFor(changed,false) && repeat.IsPendingFor(changed,false),
    "a new stable scene remains pending until the automatic request is accepted");
   repeat.MarkAttempt(changed);
   repeat.DisplayChanged();
   Check(!repeat.IsPendingFor(changed,false),"a repeated notification for the attempted scene does not retry");
   var firstChange=new AutomaticDisplayPreparation(true);
   Check(firstChange.StartsWithoutIdle,"finishing first install permits the initial attempt immediately");
   firstChange.DisplayChanged();
   Check(firstChange.FirstInstallPending && !firstChange.StartsWithoutIdle && firstChange.IsPendingFor(changed,false),
    "a display change during the first guide applies the normal idle requirement");
   Check(AutomaticDisplayPreparation.IdleMilliseconds==5000,"automatic scene changes retain the five-second idle gate");
   var closed=new AutomaticDisplayPreparation(true);
   closed.CloseFirstInstallGuide();
   closed.DisplayChanged();
   Check(!closed.IsPendingFor(valid,false),"closing the first-install guide suppresses its layout even if the first observation arrives late");
   closed.DisplayChanged();
   Check(!closed.IsPendingFor(valid,false),"a duplicate display notification cannot undo closing the first guide");
   closed.DisplayChanged();
   Check(closed.IsPendingFor(changed,false),"an actual later layout change may start a fresh idle-gated attempt");
  }
  static void DesktopReadinessDoesNotStartPreparationAfterMonitorChange(){
   var multi = new DisplaySetupResult { Profile = DisplayReadinessPolicy.MultiProfilePrefix + "physical-2",
    DesktopReadOnly = true, PhysicalOnly = true, SceneObserved = true, Compatible = true,
    PhysicalCount = 2, MultiScreenTrial = true, MultiScreenReady = true };
   var single = new DisplaySetupResult { Profile = "desktop-v1|physical-1",
    DesktopReadOnly = true, PhysicalOnly = true, SceneObserved = true, Compatible = true, PhysicalCount = 1 };
   var current = multi;
   var callbacks = new ConcurrentQueue<Action>();
   var evidence = new Evidence();
   var clock = new Clock();
   using (var state = new DisplaySetupState(a => callbacks.Enqueue(a), evidence,
    () => { throw new Exception("Physical-only desktop changes must be read-only"); }, () => current, clock, new Scheduler())) {
    foreach (var layout in new[] { multi, single }) {
     current = layout;
     state.SignalTopologyChange();
     state.Invalidate();
     clock.Now += 2000;
     state.CheckSettlingScene();
     Pump(callbacks, () => state.HasSettledResult);
     Check(!state.IsReady, layout.PhysicalCount + " physical displays wait for a current stable result");
     clock.Now += 2000;
     state.CheckSettlingScene();
     Pump(callbacks, () => state.IsReady);
     var scene = state.SettledScene;
     Check(scene == layout && state.MultiScreenReady == layout.MultiScreenTrial &&
      !state.TryDetachManagedDisplay(scene, () => AutomaticPreparationAdmission.Allowed) &&
      !state.TryPrepareAutomatically(scene, () => AutomaticPreparationAdmission.Allowed) &&
      !state.Preparing && evidence.Saves == 0,
      layout.PhysicalCount + " physical-only displays use readiness without starting a display transition");
    }
   }
  }
  static void AutomaticPreparationPreservesActiveVirtualDisplay(){
   foreach(bool activeAtStart in new[]{true,false}){
    var fake=new Scene();var callbacks=new ConcurrentQueue<Action>();var evidence=new Evidence();
    var active=AddVirtual(ManyPhysical(1),"virtual").Snapshot;
    if(activeAtStart)fake.Current=active;
    using(var state=CreateAutomaticState(fake,callbacks,evidence)){
     var scene=SettleAutomaticScene(state,callbacks,"the display scene settles before the active virtual screen check");
     if(activeAtStart){
      var requests=new AutomaticDisplayPreparation(true);
      Check(!scene.PhysicalOnly && !requests.IsPendingFor(scene,false) &&
       !state.TryPrepareAutomatically(scene,()=>AutomaticPreparationAdmission.Allowed),
       "first install and the automatic state entry both reject an already active managed virtual screen");
     }else{
      Check(state.TryPrepareAutomatically(scene,delegate{
       fake.Current=active;
       return AutomaticPreparationAdmission.Allowed;
      }),"an initially physical-only scene reaches the automatic worker");
      Pump(callbacks,()=>!state.Preparing && state.LastAutoOutcome!=null);
      Check(!state.LastAutoOutcome.Success,"the worker rejects an active managed virtual screen found on recheck");
     }
     Check(Object.ReferenceEquals(active,fake.Current) && fake.Applies==0 && evidence.Saves==0 &&
      !fake.Events.Contains("guardian"),"automatic preparation leaves the active virtual screen and evidence untouched");
    }
   }
  }
  static void AutomaticPreparationRechecksPlaybackBeforeFirstApply(){
   var fake=new Scene();var callbacks=new ConcurrentQueue<Action>();var evidence=new Evidence();
   var requests=new AutomaticDisplayPreparation(true);
   var audio=new AudioSnapshot{Known=true};
   var playing=new AudioSnapshot{Known=true,Sources=new[]{new AudioSource{ExePath=@"C:\Player.exe"}}};
   var options=new PlaybackOptions{WhitelistPaths=new[]{@"C:\Player.exe"},PlaybackLimitMinutes=1};
   Func<bool,uint,AutomaticPreparationAdmission> check=(startsWithoutIdle,desktopIdle)=>
    AutomaticDisplayPreparation.CheckActivity(startsWithoutIdle,desktopIdle,audio,options,0);
   Check(check(true,0)==AutomaticPreparationAdmission.Allowed &&
    AutomaticDisplayPreparation.CheckActivity(true,0,playing,options,0)==AutomaticPreparationAdmission.WaitForIdle &&
    AutomaticDisplayPreparation.CheckActivity(true,0,playing,options,60000)==AutomaticPreparationAdmission.Allowed &&
    AutomaticDisplayPreparation.CheckActivity(true,0,AudioSnapshot.Unknown("unknown"),options,60000)==AutomaticPreparationAdmission.WaitForIdle,
    "first install skips desktop idle only and still honors playback, its physical idle cap and unknown audio");
   using(var state=CreateAutomaticState(fake,callbacks,evidence)){
    var scene=SettleAutomaticScene(state,callbacks,"the first-install scene settles before the playback check");
    bool startsWithoutIdle=requests.StartsWithoutIdle;
    Check(requests.IsPendingFor(scene,false) && state.TryPrepareAutomatically(scene,delegate{
     if(fake.Events.Contains("guardian"))audio=playing;
     return check(startsWithoutIdle,0);
    }),"first-install preparation starts before protected playback begins");
    requests.MarkAttempt(scene);
    Pump(callbacks,()=>!state.Preparing && state.LastAutoOutcome!=null);
    Check(state.WaitingForDesktopIdle && !state.LastAutoOutcome.RecoveryUnresolved && fake.Applies==0 && evidence.Saves==0,
     "playback appearing after the guardian starts defers before the first APPLY and preserves evidence");
    requests.WaitForIdleAgain();
    fake.Clock.Now+=2000;state.CheckSettlingScene();
    Pump(callbacks,()=>state.SettledScene!=null && state.SettledScene.SceneObserved);
    scene=state.SettledScene;
    Check(requests.IsPendingFor(scene,false) && !requests.StartsWithoutIdle &&
     check(false,5000)==AutomaticPreparationAdmission.WaitForIdle,
     "the same scene stays queued while playback is protected");
    audio=new AudioSnapshot{Known=true};
    Check(check(false,4999)==AutomaticPreparationAdmission.WaitForIdle &&
     state.TryPrepareAutomatically(scene,()=>check(false,5000)),
     "the queued retry starts after playback ends and five seconds of desktop idle");
    requests.MarkAttempt(scene);
    Pump(callbacks,()=>!state.Preparing && state.IsReady);
    Check(fake.Applies==2 && evidence.Saves==1 && state.LastAutoOutcome.Success,
     "only the idle retry writes the display sequence and completed evidence");
   }
  }
  static void AutomaticPreparationSuccess(){
   var fake=new Scene();var callbacks=new ConcurrentQueue<Action>();var evidence=new Evidence();
   using(var state=CreateAutomaticState(fake,callbacks,evidence)){
    var scene=SettleAutomaticScene(state,callbacks,"real state chain exposes one settled automatic scene");
    Check(AutomaticDisplayPreparation.CanUseScene(scene) && state.TryPrepareAutomatically(scene,()=>AutomaticPreparationAdmission.Allowed),
     "the production automatic entry accepts the settled scene");
    Pump(callbacks,()=>!state.Preparing && state.LastAutoOutcome!=null && state.IsReady);
    Check(state.LastAutoOutcome.Success && state.IsReady && evidence.Value.Completed==state.Result.Profile && fake.Applies==2 && evidence.Saves==1,
     "real state completion runs the protected fake preparation and stores only final readiness");
   }
  }
  static void AutomaticPreparationFailure(int failAt,string name){
   var fake=new Scene();var callbacks=new ConcurrentQueue<Action>();
   var evidence=new Evidence{Value=new DisplayEvidence{Observed="old-observed",Checked="old-checked",Completed="old-completed"}};
   int gateCalls=0;
   using(var state=CreateAutomaticState(fake,callbacks,evidence)){
    var scene=SettleAutomaticScene(state,callbacks,name+": state settles before automatic preparation");
    Check(state.TryPrepareAutomatically(scene,delegate{return ++gateCalls!=failAt ? AutomaticPreparationAdmission.Allowed : AutomaticPreparationAdmission.Blocked;}),
     name+": automatic admission begins");
    Pump(callbacks,()=>!state.Preparing && state.LastAutoOutcome!=null);
    Check(!state.LastAutoOutcome.Success && gateCalls==failAt && fake.Applies==0,
     name+": rejection stops before every fake APPLY");
    Check(evidence.Saves==0 && evidence.Value.Observed=="old-observed" && evidence.Value.Checked=="old-checked" &&
     evidence.Value.Completed=="old-completed",
     name+": old evidence remains untouched");
   }
  }
  static void NativeEventAfterAutomaticConfirmation(){
   var fake=new Scene();var callbacks=new ConcurrentQueue<Action>();
   var evidence=new Evidence{Value=new DisplayEvidence{Observed="old-observed",Checked="old-checked",Completed="old-completed"}};
   DisplaySetupState state=null;
   fake.ProbeReturned=delegate(int count){if(count==2)state.SignalTopologyChange();};
   using(state=CreateAutomaticState(fake,callbacks,evidence)){
    var scene=SettleAutomaticScene(state,callbacks,"native topology test settles the original scene");
    Check(state.TryPrepareAutomatically(scene,()=>AutomaticPreparationAdmission.Allowed),"same original scene reaches the automatic confirmation read");
    Pump(callbacks,()=>!state.Preparing && state.LastAutoOutcome!=null);
    Check(!state.LastAutoOutcome.Success && state.TopologyVersion==1 && fake.Applies==0,
     "a native event after the same scene read invalidates admission before fake APPLY");
    Check(evidence.Saves==0 && evidence.Value.Observed=="old-observed" && evidence.Value.Completed=="old-completed",
     "stale automatic admission preserves the previous evidence");
   }
  }
  static void MissingModeNeedsManualPreparation(){
   var fake=new Scene{PlanFailure=new AutoSetupUnsupportedException("Windows has no exact mode",modeMissing:true)};
   var callbacks=new ConcurrentQueue<Action>();
   var previous=new DisplayEvidence{Observed="old",Completed="old",Checked=DateTime.UtcNow.ToString("o")};
   var evidence=new Evidence{Value=previous};
   using(var state=CreateAutomaticState(fake,callbacks,evidence)){
    var scene=SettleAutomaticScene(state,callbacks,"physical-only read has not confirmed the virtual mode yet");
    Check(state.TryPrepareAutomatically(scene,()=>AutomaticPreparationAdmission.Allowed),"automatic preparation asks the native plan for the exact mode");
    Pump(callbacks,()=>!state.Preparing && state.LastAutoOutcome!=null);
    Check(state.Detail(true).Contains("Choose Prepare") && state.CanPrepareDisplay && !state.IsReady,
     "missing exact mode exposes the manual confirmation and leaves display-off paused");
    Check(fake.Applies==0 && !fake.Events.Contains("snapshot") && !fake.Events.Contains("guardian") &&
     evidence.Saves==0 && Object.ReferenceEquals(previous,evidence.Value),
     "missing mode stops automatic preparation before recovery, display changes or replacing previous evidence");
   }
  }
  static void PlanCannotSwitchToAnUnreportedScene(){
   var fake=new Scene();var callbacks=new ConcurrentQueue<Action>();var evidence=new Evidence();
   var original=fake.Plan.Original;
   var newLayout=new DisplayBackend.Snapshot{Paths=original.Paths,Modes=original.Modes,DevicePaths=new[]{"different-physical"},AdapterPaths=original.AdapterPaths};
   fake.CurrentPlan=delegate{fake.Current=newLayout;return DisplayAutoCcd.Build(newLayout,fake.VirtualOnly);};
   using(var state=CreateAutomaticState(fake,callbacks,evidence)){
    var scene=SettleAutomaticScene(state,callbacks,"the original physical layout settles before preparation");
    Check(state.TryPrepareAutomatically(scene,()=>AutomaticPreparationAdmission.Allowed),"the original scene is admitted to planning");
    Pump(callbacks,()=>!state.Preparing && state.LastAutoOutcome!=null);
    Check(state.TopologyVersion==0 && !state.LastAutoOutcome.Success && evidence.Saves==0 && fake.Applies==0 &&
     !fake.Events.Contains("snapshot") && !fake.Events.Contains("guardian"),
     "an unreported layout encountered during planning is rejected before recovery or display submission");
   }
  }
  static void AutomaticPreparationWaitsForIdleAgain(){
   var fake=new Scene();var callbacks=new ConcurrentQueue<Action>();var evidence=new Evidence();
   var requests=new AutomaticDisplayPreparation(false);
   requests.IsPendingFor(PreparationScene("previous-physical",true,false,false),false);
   requests.DisplayChanged();
   int admissionReads=0;
   using(var state=CreateAutomaticState(fake,callbacks,evidence)){
    var scene=SettleAutomaticScene(state,callbacks,"the changed scene settles for an idle-gated request");
    Check(requests.IsPendingFor(scene,false) && state.TryPrepareAutomatically(scene,delegate{
     return ++admissionReads==4 ? AutomaticPreparationAdmission.WaitForIdle : AutomaticPreparationAdmission.Allowed;
    }),"the confirmed changed scene begins preparation");
    requests.MarkAttempt(scene);
    Pump(callbacks,()=>!state.Preparing && state.LastAutoOutcome!=null);
    Check(state.WaitingForDesktopIdle && !state.LastAutoOutcome.RecoveryUnresolved && fake.Applies==0 && evidence.Saves==0,
     "input immediately before the first switch defers the request with no display or evidence writes");
    requests.DisplayChanged();
    requests.WaitForIdleAgain();
    fake.Clock.Now+=2000;state.CheckSettlingScene();
    Pump(callbacks,()=>state.SettledScene!=null && state.SettledScene.SceneObserved);
    scene=state.SettledScene;
    Check(requests.IsPendingFor(scene,false) && state.TryPrepareAutomatically(scene,()=>AutomaticPreparationAdmission.Allowed),
     "a duplicate notification does not consume the idle retry of the same confirmed layout");
    requests.MarkAttempt(scene);
    Pump(callbacks,()=>!state.Preparing && state.IsReady);
    Check(fake.Applies==2 && evidence.Saves==1 && state.LastAutoOutcome.Success,
     "only the completed attempt submits the guarded display sequence and stores readiness");
   }
  }
  static void CancelQueuedIdleRetry(){
   var fake=new Scene();var callbacks=new ConcurrentQueue<Action>();var evidence=new Evidence();
   using(var state=CreateAutomaticState(fake,callbacks,evidence)){
    var scene=SettleAutomaticScene(state,callbacks,"the scene settles before deferred cancellation");
    Check(state.TryPrepareAutomatically(scene,()=>AutomaticPreparationAdmission.WaitForIdle),
     "desktop input defers a request before starting the native plan");
    Check(SpinWait.SpinUntil(()=>state.LastAutoOutcome!=null && state.LastAutoOutcome.DeferredByDesktopInput,3000) &&
     !state.WaitingForDesktopIdle,"an unprocessed worker result cannot requeue an automatic request");
    state.CancelPreparation();
    if(!SpinWait.SpinUntil(()=>callbacks.Count>=3,3000))throw new Exception("Deferred completion was not dispatched");
    Pump(callbacks,()=>!state.Preparing);
    Check(!state.WaitingForDesktopIdle && fake.Applies==0 && evidence.Saves==0,
     "closing or cancelling before completion cannot requeue a deferred request");
   }
  }
  static void MultiScreenPlanIsManualAndUsesPrimaryMode(){
   foreach(int count in new[]{3,4,6}){
    var physical=ManyPhysical(count);
    Check(Throws(()=>DisplayBackend.ValidateSnapshot(physical.Snapshot)) &&
     !Throws(()=>DisplayBackend.ValidateSnapshot(physical.Snapshot,true)),
     count+" independent extended physical displays require the explicit multi-screen flag");
    var topology=AddVirtual(physical,"vdd");
    Check(!Throws(()=>DisplayBackend.ValidateSnapshot(topology.Snapshot,true)),
     count+" physical displays plus one managed virtual display form a valid multi-screen baseline");
    var planning=AddVirtualRoute(physical,"vdd");
    var plan=DisplayBackend.BuildPlan(planning.Snapshot,planning.Routes,"vdd",true);
    var source=plan.Modes[0].Source;
    Check(plan.MultiScreen && plan.Paths.Length==1 && source.Width==1920 && source.Height==1080 &&
     source.X==0 && source.Y==0,
     count+" physical displays produce one virtual source copied from the original 1920x1080 primary");
    Check(Throws(()=>DisplayBackend.BuildPlan(planning.Snapshot,planning.Routes,"vdd")),
     count+" physical displays stay single-screen-only unless allowMultiScreen is explicit");
   }
   var single=AddVirtualRoute(ManyPhysical(1),"vdd");
   var singlePlan=DisplayBackend.BuildPlan(single.Snapshot,single.Routes,"vdd");
   Check(!singlePlan.MultiScreen && singlePlan.Paths.Length==1 && singlePlan.Modes.Length==1 &&
    singlePlan.Modes[0].Source.X==0 && singlePlan.Modes[0].Source.Y==0,
    "the default single-screen call still builds one virtual source at the physical origin");
  }
  static void MultiScreenSnapshotsPreserveFullTopology() {
   foreach(int count in new[]{3,4,6}){
    var physical=ManyPhysical(count);
    var read=RoundTrip(physical.Snapshot);
    bool sources=true;
    for(int i=0;i<count;i++)sources=sources && Source(read,i).X==Source(physical.Snapshot,i).X &&
     Source(read,i).Width==Source(physical.Snapshot,i).Width;
    Check(read.Paths.Length==count && read.Modes.Length==count*2 && sources &&
     DisplayBackend.HasRestoredSnapshot(physical.Snapshot,read),
     count+" physical displays round-trip with every source, device and relative position intact");
    var changed=Clone(read);changed.Paths[count-1].Target.Rotation++;
    Check(!DisplayBackend.HasRestoredSnapshot(read,changed),
     count+" physical displays require exact readback of every output");
   }
   var full=AddVirtual(ManyPhysical(4),"vdd");
   var fullRead=RoundTrip(full.Snapshot);
   Check(fullRead.Paths.Length==5 && fullRead.DevicePaths[4]=="vdd" &&
    fullRead.AdapterPaths[4]==ManagedVirtualAdapter &&
    DisplayBackend.HasRestoredSnapshot(full.Snapshot,fullRead),
    "a four-screen original preserves all physical outputs and one already-active managed virtual output");
   var atLimit=AddVirtual(ManyPhysical(DisplayBackend.MaxPaths-1),"vdd").Snapshot;
   var limitRead=RoundTrip(atLimit);
   Check(limitRead.Paths.Length==DisplayBackend.MaxPaths &&
    DisplayBackend.HasRestoredSnapshot(atLimit,limitRead),
    "the original snapshot round-trips up to the existing CCD path limit");
   var legacy=ManyPhysical(1).Snapshot;
   var legacyRead=RoundTrip(legacy);
   Check(legacyRead.Paths.Length==1 && !Throws(()=>DisplayBackend.ValidateSnapshot(legacyRead)) &&
    DisplayBackend.HasRestoredSnapshot(legacy,legacyRead),
    "the existing single-screen recovery file remains readable and restorable");
  }
  static void MultiScreenRestoreRequiresExactTopology(){
   var baseline=ManyPhysical(4).Snapshot;
   var partial=WithoutPrimary(baseline);
   var resized=Clone(baseline);resized.Modes[0].Source.Width=1600;
   var replaced=Clone(baseline);replaced.DevicePaths[0]="other-main";
   var auxiliaryChanged=Clone(baseline);auxiliaryChanged.Modes[2].Source.Height=1200;
   Check(partial.Paths.Length==1 && !DisplayBackend.HasRestoredSnapshot(baseline,partial),
    "one restored screen cannot stand in for the complete four-screen snapshot");
   Check(!DisplayBackend.HasRestoredSnapshot(baseline,resized) &&
    !DisplayBackend.HasRestoredSnapshot(baseline,replaced),
    "a missing primary, changed primary size or changed primary device cannot be claimed as restored");
   Check(!DisplayBackend.HasRestoredSnapshot(baseline,auxiliaryChanged),
    "a changed auxiliary display keeps the original recovery snapshot unresolved");
  }
  static void ChangedPhysicalLayoutCanBeObservedWithoutReplayingOriginal(){
   var original=ManyPhysical(2);
   var active=AddVirtual(original,"virtual");
   var plan=DisplayBackend.BuildPlan(original.Snapshot,active.Routes,"virtual",true);
   var changed=active.Snapshot;
   changed.Modes[0].Source.X=2560;
   changed.Modes[2].Source.X=0;
   int probes=0;
   string firstIdentity, resizedIdentity;
   Check(DisplayBackend.ObserveOffOutput(original.Snapshot,plan,null,changed,()=>changed,()=>{probes++;return true;},out firstIdentity)
    ==DisplayBackend.OriginalOutput.ActiveWithDifferentLayout && probes==0 && !String.IsNullOrEmpty(firstIdentity),
    "two original physical displays with a changed primary and the managed output are a physical handback, not exact recovery");
   var resized=Clone(changed);
   resized.Modes[0].Source.Width--;
   Check(DisplayBackend.ObserveOffOutput(original.Snapshot,plan,null,resized,()=>resized,null,out resizedIdentity)
    ==DisplayBackend.OriginalOutput.ActiveWithDifferentLayout && !String.IsNullOrEmpty(resizedIdentity) && firstIdentity!=resizedIdentity,
    "an unannounced change in the active geometry changes the physical handback identity");
   var foreign=Clone(changed);
   foreign.DevicePaths[2]="remote";
   foreign.AdapterPaths[2]=ForeignVirtualAdapter;
   Check(DisplayBackend.ObserveOffOutput(original.Snapshot,plan,null,()=>foreign,()=>{probes++;return true;})
    ==DisplayBackend.OriginalOutput.External && probes==0,
    "two original physical displays with a foreign output remain an external scene");
   int reads=0;
   Check(DisplayBackend.ObserveOffOutput(original.Snapshot,plan,null,()=>reads++==0?original.Snapshot:foreign,()=>false)
    ==DisplayBackend.OriginalOutput.External && reads==2,
    "the final read sees a remote takeover even when the earlier scene check failed");
  }
  static void MultiScreenRejectsUnsupportedTopologies(){
   var copied=ManyPhysical(2);copied.Snapshot.Paths[1]=copied.Snapshot.Paths[0];
   Check(Throws(()=>DisplayBackend.ValidateSnapshot(copied.Snapshot,true)),
    "a cloned physical layout at one desktop coordinate is rejected");
   var threePhysical=ManyPhysical(3).Snapshot;
   Check(!Throws(()=>DisplayBackend.ValidateSnapshot(threePhysical,true)),
    "three independent active physical sources are accepted only as extended outputs");
   foreach(string activeAdapter in new[]{ManagedVirtualAdapter,ForeignVirtualAdapter}){
    var active=AddVirtual(ManyPhysical(2),"active",activeAdapter);
    Check(!Throws(()=>DisplayBackend.ValidateSnapshot(active.Snapshot,true)),
     "shared snapshot validation preserves the known-virtual CCD category");
    active.Routes.Add(Route(MakePath(21,1,21,2,0,DisplayBackend.Invalid,17),
     "selected","selected-adapter","selected"));
    Check(Throws(()=>DisplayBackend.BuildPlan(active.Snapshot,active.Routes,"selected",true)),
     "BuildPlan rejects an active virtual output that differs from the selected target");
   }
   var twoVirtual=AddVirtual(AddVirtual(ManyPhysical(2),"vdd-a"),"vdd-b");
   Check(Throws(()=>DisplayBackend.ValidateSnapshot(twoVirtual.Snapshot,true)),
    "more than one managed or foreign virtual output is rejected");
  }
  static void MultiScreenFallbackPreservesEveryVerifiedPhysicalOutput()
  {
   var topology = ManyPhysical(4);
   var original = topology.Snapshot;
   var survivors = new List<DisplayBackend.Route> { topology.Routes[1], topology.Routes[2], topology.Routes[3] };
   var fallback = DisplayBackend.BuildAvailablePhysicalRestore(original, survivors);
   Check(fallback.Paths.Length == 3 && fallback.DevicePaths[0] == "display-2" &&
       fallback.DevicePaths[1] == "display-3" && fallback.DevicePaths[2] == "display-4" &&
       Source(fallback,0).X == 0 && Source(fallback,1).X == 2560 && Source(fallback,2).X == 3840 &&
       !DisplayBackend.HasRestoredSnapshot(original, fallback),
       "a lost primary keeps every surviving physical output and normalizes their original relative positions");
   string fallbackKey = DisplayBackend.PhysicalFallbackKey(original, fallback);
   Check(!String.IsNullOrEmpty(fallbackKey) &&
       DisplayBackend.PhysicalFallbackKey(original,fallback)==fallbackKey,
       "the exact survivor set produces a stable fallback identity");
   var cropped = Clone(fallback);
   uint desktop = (uint)cropped.Modes.Length;
   Array.Resize(ref cropped.Modes, cropped.Modes.Length + 1);
   cropped.Modes[desktop] = new DisplayBackend.ModeInfo { InfoType = 3 };
   uint sourceMode = DisplayBackend.SourceIndex(cropped.Paths[0]);
   uint targetMode = cropped.Paths[0].Target.ModeIndex;
   cropped.Paths[0].Flags |= DisplayBackend.VirtualMode;
   cropped.Paths[0].Source.ModeIndex = (sourceMode << 16) | 0xffff;
   cropped.Paths[0].Target.ModeIndex = (targetMode << 16) | desktop;
   string beforeCrop = DisplayBackend.PhysicalFallbackKey(original, cropped);
   cropped.Modes[desktop].Desktop.Clip.Right++;
   string afterClip = DisplayBackend.PhysicalFallbackKey(original, cropped);
   cropped.Modes[desktop].Desktop.Region.Left++;
   string afterRegion = DisplayBackend.PhysicalFallbackKey(original, cropped);
   Check(!String.IsNullOrEmpty(beforeCrop) && !String.IsNullOrEmpty(afterClip) &&
       !String.IsNullOrEmpty(afterRegion) && beforeCrop != fallbackKey && afterClip != beforeCrop && afterRegion != afterClip,
       "a changing desktop clip or region on the same original monitors requires a new stability interval");
   var wrongPrimary = Clone(fallback);
   int shift = Source(wrongPrimary,1).X;
   foreach (var path in wrongPrimary.Paths)
       wrongPrimary.Modes[DisplayBackend.SourceIndex(path)].Source.X -= shift;
   Check(DisplayBackend.PhysicalFallbackKey(original, wrongPrimary) == null,
       "a translated survivor layout that made a different screen primary does not prove recovery");
   var wrongOutput = Clone(fallback);
   wrongOutput.DevicePaths[0] = "replacement";
   Check(DisplayBackend.PhysicalFallbackKey(original, wrongOutput) == null &&
       DisplayBackend.PhysicalFallbackKey(fallback, fallback) == null,
       "fallback identity rejects a replacement monitor and never treats the survivor snapshot as its own original");
   var primaryAndFourth = new List<DisplayBackend.Route> { topology.Routes[0], topology.Routes[3] };
   fallback = DisplayBackend.BuildAvailablePhysicalRestore(original, primaryAndFourth);
   string primaryFallbackKey = DisplayBackend.PhysicalFallbackKey(original, fallback);
   Check(fallback.Paths.Length == 2 && fallback.DevicePaths[0] == "display-1" &&
       fallback.DevicePaths[1] == "display-4" && Source(fallback,0).X == 0 && Source(fallback,1).X == 1920 &&
       !String.IsNullOrEmpty(primaryFallbackKey) && primaryFallbackKey != fallbackKey,
       "screens separated by missing outputs can return side by side with a distinct fallback identity");
   var replacement = Route(topology.Routes[0].Path, "replacement",
       topology.Routes[0].Device.AdapterPath, "replacement");
   Check(DisplayBackend.BuildAvailablePhysicalRestore(original, new List<DisplayBackend.Route> { replacement }) == null &&
       DisplayBackend.BuildAvailablePhysicalRestore(original, topology.Routes) == null &&
       DisplayBackend.BuildAvailablePhysicalRestore(original, new List<DisplayBackend.Route>()) == null,
       "unknown replacements, an unchanged full set and a disconnected set never claim a physical fallback");
   var onePhysical=ManyPhysical(1);
   var legacy=AddVirtual(onePhysical,"vdd").Snapshot;
   Check(DisplayBackend.BuildAvailablePhysicalRestore(legacy,
       new List<DisplayBackend.Route>{onePhysical.Routes[0]})==null,
       "a one-physical-plus-optional-VDD legacy snapshot is not treated as multi-screen partial recovery");
  }

  static void LostMiddleDisplayKeepsBothSurvivors()
  {
   var topology = ManyPhysical(3);
   var original = topology.Snapshot;
   var available = new List<DisplayBackend.Route> { topology.Routes[0], topology.Routes[2] };
   var fallback = DisplayBackend.BuildAvailablePhysicalRestore(original, available);
   string key = DisplayBackend.PhysicalFallbackKey(original, fallback);
   Check(fallback.Paths.Length == 2 && fallback.DevicePaths[1] == "display-3" &&
       Source(fallback,1).X == Source(fallback,0).Width && Source(original,2).X == 4480 &&
       !String.IsNullOrEmpty(key) && !DisplayBackend.HasRestoredSnapshot(original,fallback),
       "losing the middle display closes the gap, restores both survivors and retains the full original snapshot");
   var rearranged = Clone(fallback);
   Array.Reverse(rearranged.Paths);
   Array.Reverse(rearranged.DevicePaths);
   Array.Reverse(rearranged.AdapterPaths);
   Check(DisplayBackend.PhysicalFallbackKey(original,rearranged) == key,
       "row fallback verification is insensitive to the order returned by Windows");
   rearranged.Modes[2].Source.X++;
   Check(DisplayBackend.PhysicalFallbackKey(original,rearranged) == null,
       "a different or disconnected row is not accepted as the verified fallback");
  }

  static void MultiScreenPreflightChecksDesktopImage()
  {
   var original = ManyPhysical(4).Snapshot;
   Array.Resize(ref original.Modes, 9);
   original.Modes[8] = new DisplayBackend.ModeInfo { InfoType = 3 };
   original.Modes[8].Desktop.Clip.Right = 1920;
   original.Paths[0].Flags |= DisplayBackend.VirtualMode;
   original.Paths[0].Source.ModeIndex = 0x0000ffffU;
   original.Paths[0].Target.ModeIndex = 0x00010008U;
   var changed = Clone(original);
   changed.Modes[8].Desktop.Clip.Right--;
   Check(!Throws(() => DisplayBackend.VerifySwitchSnapshot(original, original, true)),
       "a four-screen desktop image can be read back exactly");
   Check(Throws(() => DisplayBackend.VerifySwitchSnapshot(original, changed, true)),
       "multi-screen submission rejects a changed desktop clip");
   Check(!Throws(() => DisplayBackend.VerifySnapshot(original, changed)),
       "the existing single-screen comparison remains independent of desktop-image checking");
  }

  sealed class GuardianStop: IRecoveryStop
  {
   internal readonly List<int> Waits = new List<int>();
   internal int FirstWaitAdvance, StopOnWait;
   public bool Requested { get; internal set; }
   public long Milliseconds { get; private set; }
   public bool Wait(int milliseconds)
   {
    Waits.Add(milliseconds);
    Milliseconds += Waits.Count == 1 && FirstWaitAdvance > 0 ? FirstWaitAdvance : milliseconds;
    if (Waits.Count == StopOnWait) Requested = true;
    return Requested;
   }
  }

  sealed class ExitedPreparationParent : IRecoveryParent
  {
   public int Id { get { return 1; } }
   public long StartTicks { get { return 2; } }
   public bool HasExited { get { return true; } }
   public void Kill() { throw new Exception("An already exited parent must not be killed."); }
   public bool WaitForExit(int milliseconds) { throw new Exception("An already exited parent must not be waited on."); }
  }

  static void PreparationGuardianRecovery()
  {
   var scene = new Scene();
   scene.Apply(scene.Plan.Original, scene.Plan.Extended, () => {});
   var extended = scene.Current;
   int desktopIndex = extended.Modes.Length;
   Array.Resize(ref extended.Modes, desktopIndex + 1);
   extended.Modes[desktopIndex] = new DisplayBackend.ModeInfo { InfoType = 3 };
   extended.Modes[desktopIndex].Desktop.Clip.Right = 1920;
   extended.Paths[0].Flags |= DisplayBackend.VirtualMode;
   extended.Paths[0].Source.ModeIndex = 0x0000ffffU;
   extended.Paths[0].Target.ModeIndex = (1U << 16) | (uint)desktopIndex;
   var mixed = Clone(extended);
   mixed.Modes[DisplayBackend.SourceIndex(mixed.Paths[1])].Source.X = -1920;
   var route = scene.VirtualOnly;
   var routeProof = new DisplayBackend.Snapshot { Paths = route.Paths, Modes = route.Modes,
       DevicePaths = new[] { route.DevicePath }, AdapterPaths = new[] { route.AdapterPath } };
   string path = Path.Combine(Path.GetTempPath(), "preparation-test-" + Guid.NewGuid().ToString("N") + ".bin");
   string planPath = RuntimeMaintenance.OffProofPlanPath(path);
   try {
    using (var stream = new FileStream(path, FileMode.CreateNew)) DisplayBackend.WriteSnapshot(stream, mixed);
    Check(Throws(() => Guardian.LoadPreparationPlan(path)), "preparation guardian refuses missing proof before Ready");
    DisplayBackend.SaveOffPlan(planPath, routeProof);
    var plan = Guardian.LoadPreparationPlan(path);
    var log = new List<string>();
    var stop = new GuardianStop();
    var parent = new ExitedPreparationParent();
    Func<bool, bool, int> recover = (first, second) => RecoveryTermination.Run(parent, 1, 2, stop,
        () => Guardian.RecoverPreparation(plan, first, second, stop, scene, log.Add), log.Add);
    scene.Applies = 0;
    scene.Current = mixed;
    Check(recover(true, false) == 0 && scene.Applies == 0, "already-original layout needs no recovery APPLY");
    scene.Current = extended;
    Check(recover(false, false) == 1 && scene.Applies == 0, "parent death before the first submission confers no ownership");
    Check(recover(true, false) == 0 && scene.Applies == 1, "parent death after first submission restores the owned extension");
    DisplayBackend.VerifySnapshot(mixed, scene.Current);
    scene.Current = plan.PhysicalOnly;
    Check(recover(true, false) == 1 && scene.Applies == 1, "physical-only does not belong to the first submission of a mixed baseline");
    Check(recover(true, true) == 0 && scene.Applies == 2, "parent death after second submission restores the owned physical-only layout");
    DisplayBackend.VerifySnapshot(mixed, scene.Current);

    var foreign = Clone(extended);
    Array.Resize(ref foreign.Paths, 3);
    Array.Resize(ref foreign.DevicePaths, 3);
    Array.Resize(ref foreign.AdapterPaths, 3);
    int sourceIndex = foreign.Modes.Length;
    Array.Resize(ref foreign.Modes, sourceIndex + 2);
    var extra = extended.Paths[0];
    extra.Flags = DisplayBackend.Active;
    extra.Source.Id++;
    extra.Target.Id++;
    extra.Source.ModeIndex = (uint)sourceIndex;
    extra.Target.ModeIndex = (uint)sourceIndex + 1;
    foreign.Modes[sourceIndex] = extended.Modes[0];
    foreign.Modes[sourceIndex].Id = extra.Source.Id;
    foreign.Modes[sourceIndex].Source.X = 3840;
    foreign.Modes[sourceIndex + 1] = extended.Modes[1];
    foreign.Modes[sourceIndex + 1].Id = extra.Target.Id;
    foreign.Paths[2] = extra;
    foreign.DevicePaths[2] = "new-external-output";
    foreign.AdapterPaths[2] = extended.AdapterPaths[0];
    DisplayBackend.ValidateSnapshot(foreign, true);
    scene.Current = foreign;
    Check(recover(true, true) == 1 && scene.Applies == 2 && Object.ReferenceEquals(foreign, scene.Current),
        "guardian leaves the new external layout untouched");
    var moved = Clone(extended);
    moved.Modes[DisplayBackend.SourceIndex(moved.Paths[1])].Source.X++;
    scene.Current = moved;
    Check(recover(true, false) == 1 && scene.Applies == 2 && Object.ReferenceEquals(moved, scene.Current),
        "guardian does not reclaim the same virtual route at an external position");
    scene.Current = extended;
    scene.GuardianBeforeApply = () => scene.Current = foreign;
    Check(recover(true, false) == 1 && scene.Applies == 2 && Object.ReferenceEquals(foreign, scene.Current),
        "external change during validation prevents recovery APPLY");
    scene.Current = extended;
    var cropped = Clone(extended);
    cropped.Modes[desktopIndex].Desktop.Clip.Right--;
    scene.Current = cropped;
    Check(recover(true, false) == 1 && scene.Applies == 2 && Object.ReferenceEquals(cropped, scene.Current),
        "a changed physical clip disowns the temporary extension");
    var changedRegion = Clone(plan.PhysicalOnly);
    changedRegion.Modes[desktopIndex].Desktop.Region.Left++;
    scene.Current = changedRegion;
    Check(recover(true, true) == 1 && scene.Applies == 2 && Object.ReferenceEquals(changedRegion, scene.Current),
        "a changed desktop region disowns the physical-only phase");
    scene.Current = extended;
    scene.GuardianBeforeApply = () => scene.Current = cropped;
    Check(recover(true, false) == 1 && scene.Applies == 2 && Object.ReferenceEquals(cropped, scene.Current),
        "a physical crop change during final validation prevents recovery APPLY");
    scene.Current = extended;
    scene.GuardianBeforeApply = () => stop.Requested = true;
    Check(recover(true, false) == 0 && scene.Applies == 2, "guardian stop at submission cancels recovery APPLY");
    Check(File.Exists(path) && File.Exists(planPath) && log.Exists(line => line.Contains("snapshot_retained")),
        "unverified independent recovery preserves the original snapshot and plan");
    File.WriteAllText(planPath, "invalid proof");
    Check(Throws(() => Guardian.LoadPreparationPlan(path)), "corrupt preparation proof never falls through to legacy recovery");
   } finally {
    File.Delete(planPath);
    File.Delete(path);
   }
   Check(Program.SelectMode(new[] { Guardian.PreparationCommand, "1", "2", "snapshot", "events", "45" }) == Program.EntryMode.Watchdog &&
       Program.SelectMode(new[] { Guardian.PreparationCommand, "1", "2", "snapshot", "events", "45", "profile" }) == Program.EntryMode.Invalid,
       "preparation guardian has its own fail-closed command shape");
  }

  static void CheckGuardianReturn(DisplayBackend.Snapshot original, DisplayBackend.Snapshot[] samples,
      GuardianStop stop, int expectedExit, string expectedLog, string expectedWaits, string name)
  {
   int reads = 0, recoveryAttempts = 0;
   var log = new List<string>();
   DisplayBackend.Snapshot current = null;
   int exit = Guardian.VerifyOwnedRecovery(stop, () => {
    current = samples[reads++];
    if (current == null) throw new IOException("unknown topology");
    return DisplayBackend.PhysicalFallbackKey(original, current);
   }, () => DisplayBackend.HasRestoredSnapshot(original, current), applying => {
    recoveryAttempts++;
    return false;
   }, log.Add);
   Check(exit == expectedExit && reads == samples.Length && recoveryAttempts == 0 &&
       String.Join(",", stop.Waits) == expectedWaits &&
       (expectedLog == null ? log.Count == 0 : log.Count != 0 && log[log.Count - 1] == expectedLog), name);
  }

  static void GuardianNeedsStableOriginalReadings()
  {
   var topology = ManyPhysical(3);
   var original = topology.Snapshot;
   var first = DisplayBackend.BuildAvailablePhysicalRestore(original,
       new List<DisplayBackend.Route> { topology.Routes[0], topology.Routes[1] });
   var second = DisplayBackend.BuildAvailablePhysicalRestore(original,
       new List<DisplayBackend.Route> { topology.Routes[1], topology.Routes[2] });
   const string partial = "watchdog_physical_fallback_verified; full_snapshot_retained";
   const string full = "watchdog_original_already_restored";
   CheckGuardianReturn(original, new[] { first, first }, new GuardianStop(), 1, partial, "2000",
       "guardian retains the full snapshot after two stable readings of the same physical fallback");
   CheckGuardianReturn(original, new[] { first, first, first }, new GuardianStop { FirstWaitAdvance = 1999 },
       1, partial, "2000,1", "guardian cannot verify a physical fallback after only 1999 ms");
   CheckGuardianReturn(original, new[] { first, second, second }, new GuardianStop(), 1, partial, "2000,2000",
       "guardian restarts the stability window when the surviving screens change");
   CheckGuardianReturn(original, new[] { first, null, first, first }, new GuardianStop(), 1, partial, "2000,15000,2000",
       "guardian clears the fallback sample on unknown and uses the existing retry interval");
   CheckGuardianReturn(original, new[] { first, original, original }, new GuardianStop(), 0, full, "2000,2000",
       "guardian verifies the complete original with its own stability window after partial recovery");
   CheckGuardianReturn(original, new[] { first }, new GuardianStop { StopOnWait = 1 }, 0, null, "2000",
       "guardian shutdown interrupts fallback confirmation before another read");
  }

  static void PhysicalFallbackNeedsAStableReading()
  {
   OffOutputSample reading = new OffOutputSample(OffOutputReading.PhysicalFallback,"display-2|display-3");
   var check = new OffOutputCheck(query => Task.FromResult(query()));
   check.Arm(0, () => reading);
   check.Poll(0,7);
   Check(check.Poll(0,7) == null && !check.CanWake(7),
    "a multi-screen physical fallback does not finish on the first sample");
   reading = new OffOutputSample(OffOutputReading.PhysicalFallback,"display-3|display-4");
   check.Poll(2000,7);
   Check(check.Poll(2000,7) == null,
    "a different survivor set at the same topology version resets fallback stability");
   check.Poll(4000,7);
   Check(check.Poll(4000,7) == OffOutputReading.PhysicalFallback && !check.CanWake(7),
    "the complete survivor identity resolves after its own two-second stability window");
   reading = OffOutputReading.PhysicalActive;
   check.CheckSoon(4000);
   check.Poll(4000,7);
   Check(check.Poll(4000,7) == null,
    "a full layout cannot inherit the fallback sample's stability");
   check.Poll(6000,7);
   Check(check.Poll(6000,7) == OffOutputReading.PhysicalActive,
    "a stable full restore resolves after its own identity window");
   reading = new OffOutputSample(OffOutputReading.PhysicalFallback,"");
   check.Arm(20000, () => reading);
   check.Poll(20000,8);
   Check(check.Poll(20000,8) == OffOutputReading.Unknown,
    "a physical fallback without a complete survivor identity is unknown");
  }

  static void MultiScreenReadinessIsTemporary()
  {
   const string singleProfile = "saved-physical-layout";
   foreach(int count in new[]{3,4}){
    var evidence = new Evidence { Value = new DisplayEvidence {
     Observed = singleProfile, Completed = singleProfile, Checked = DateTime.UtcNow.ToString("o")
    }};
    var callbacks = new ConcurrentQueue<Action>();
    var clock = new Clock();
    var multi = new DisplaySetupResult {
     Profile = DisplayReadinessPolicy.MultiProfilePrefix + "physical-"+count, Compatible = true, SceneObserved = true,
     MultiScreenTrial = true, MultiScreenReady = true, PhysicalOnly = true, PhysicalCount = count
    };
    var current = multi;
    using (var state = new DisplaySetupState(a => callbacks.Enqueue(a), evidence,
        () => { throw new InvalidOperationException("Native preparation is outside the multi-screen trial."); },
        () => current, clock, new Scheduler()))
    {
     state.Recheck();
     Pump(callbacks, () => state.HasSettledResult);
     Check(!state.IsReady && state.SceneSettling && !state.CanPrepareDisplay && !state.AutoPrepare(),
         count+"-screen input waits for stability and never starts display preparation");
     clock.Now += 2000;
     state.CheckSettlingScene();
     Pump(callbacks, () => state.IsReady);
     var verifyScene = state.CaptureOffSceneCheck();
     Check(state.MultiScreenReady && state.TrustedOffProfile == multi.Profile && verifyScene() != null &&
         evidence.Saves == 0 && evidence.Value.Completed == singleProfile &&
         DisplayReadinessPolicy.IsMultiProfile(state.TrustedOffProfile) &&
         DisplayReadinessPolicy.CanCompleteMulti(multi) && multi.PhysicalCount == count,
         count+" stable physical displays admit the multi dialogue without modifying single-screen evidence");
     Check(!DisplayReadinessPolicy.CanCompleteMulti(PreparationScene(singleProfile,true,false,false)),
         "single-screen ready input cannot be mislabeled as multi-screen readiness");

     current = new DisplaySetupResult { SceneObserved = true, SceneUnusable = true };
     Check(verifyScene() == null, count+"-screen scene refuses a foreign display before commit");
     state.SignalTopologyChange();
     state.Invalidate();
     clock.Now += 2000;
     state.CheckSettlingScene();
     Pump(callbacks, () => state.HasSettledResult);
     Check(!state.IsReady, "a remote output cannot inherit "+count+"-screen readiness");

     current = PreparationScene(singleProfile, true, false, false);
     state.SignalTopologyChange();
     state.Invalidate();
     clock.Now += 2000;
     state.CheckSettlingScene();
     Pump(callbacks, () => state.HasSettledResult);
     clock.Now += 2000;
     state.CheckSettlingScene();
     Pump(callbacks, () => state.IsReady);
     Check(!state.MultiScreenReady && state.TrustedOffProfile == singleProfile && state.CaptureOffSceneCheck()() != null,
         "the original single-screen evidence remains usable after leaving the "+count+"-screen trial");
    }
   }
  }

  static DisplayBackend.Snapshot ActiveOwnedDesktop(int count) {
   var original = AddVirtual(ManyPhysical(count), "vdd").Snapshot;
   for (int i = 0; i < count; i++) original.AdapterPaths[i] = @"\\?\PCI#physical" + i;
   return original;
  }

  static void ReusedVirtualOutputIsOnlyEligibleWhileInactive()
  {
   const string reused = "reused-mtt";
   const string owned = "owned-mtt";
   Func<string,bool> owns = adapter => adapter == owned;
   Func<string,bool> exact = adapter => adapter == reused || adapter == owned;
   var physical = new DisplaySetupProbe.Output { Physical = true, Active = true };
   var external = new DisplaySetupProbe.Output { Active = true };
   var virtualOutput = new DisplaySetupProbe.Output { Mtt = true, Adapter = reused };
   var outputs = new List<DisplaySetupProbe.Output> { physical, virtualOutput };
   var target = new DisplayTarget { Available = true, AdapterPath = reused };
   var targets = new List<DisplayTarget> { target, new DisplayTarget { Available = true, AdapterPath = "other-virtual" } };

   Check(DisplaySetupProbe.SelectDesktopVirtualOutput(outputs, owns) == virtualOutput &&
       DisplaySetupProbe.SelectScreenOffTarget(targets, exact) == target,
       "an inactive exact MttVDD reused by the old installer is eligible for preflight and screen-off");

   outputs.Add(external);
   Check(Throws(() => DisplaySetupProbe.SelectDesktopVirtualOutput(outputs, owns)),
       "an unrelated active virtual output still pauses the desktop");
   outputs.Remove(external);
   virtualOutput.Active = target.Active = true;
   Check(Throws(() => DisplaySetupProbe.SelectDesktopVirtualOutput(outputs, owns)) &&
       Throws(() => DisplaySetupProbe.SelectScreenOffTarget(targets, exact)),
       "an active reused output is never eligible for desktop detachment or a new off session");

   virtualOutput.Adapter = owned;
   Check(DisplaySetupProbe.SelectDesktopVirtualOutput(outputs, owns) == virtualOutput && virtualOutput.Active,
       "an active product-owned MttVDD still enters guarded desktop detachment");
   outputs.Add(new DisplaySetupProbe.Output { Mtt = true, Adapter = reused });
   targets.Add(new DisplayTarget { Available = true, AdapterPath = owned });
   target.Active = false;
   Check(Throws(() => DisplaySetupProbe.SelectDesktopVirtualOutput(outputs, owns)) &&
       Throws(() => DisplaySetupProbe.SelectScreenOffTarget(targets, exact)),
       "multiple eligible MttVDD outputs remain ambiguous");
  }

  static void DesktopDetachPreservesPhysicalOutputs() {
   foreach (int count in new[] { 1, 2, 3, 6, DisplayBackend.MaxPaths-1 }) {
    var original = ActiveOwnedDesktop(count);
    int desktop = original.Modes.Length;
    Array.Resize(ref original.Modes, desktop + 1);
    original.Modes[desktop] = new DisplayBackend.ModeInfo { InfoType = 3 };
    original.Modes[desktop].Desktop.Clip.Right = 1920;
    original.Paths[0].Flags |= DisplayBackend.VirtualMode;
    original.Paths[0].Source.ModeIndex = 0x0000ffffU;
    original.Paths[0].Target.ModeIndex = 0x00010000U | (uint)desktop;
    Func<string,bool> owns = adapter => adapter == ManagedVirtualAdapter;
    var physical = AutoSetupNative.BuildPhysicalDesktop(original, owns);
    var expected = Clone(original);
    Array.Resize(ref expected.Paths, count);
    Array.Resize(ref expected.DevicePaths, count);
    Array.Resize(ref expected.AdapterPaths, count);
    Check(physical.Paths.Length == count && physical.Modes.Length == count * 2 + 1 &&
     !Throws(() => DisplayBackend.VerifySwitchSnapshot(expected, physical, true)),
     count + " physical outputs keep their exact routes, positions, timings and desktop image");
    Check(Throws(() => AutoSetupNative.BuildPhysicalDesktop(original, adapter => false)),
     count + " physical outputs refuse an unowned virtual adapter");
    var scene = new Scene { Current = original };
    scene.CurrentPlan = () => new AutoSetupPlan { Original = original, PhysicalOnly = physical };
    Dpi dpi;
    var result = Run(scene, null, out dpi);
    Check(result.Success && result.Detached && scene.Applies == 1 && scene.Saves == 0 && dpi == null &&
     scene.Probes == 0 && String.Join(",", scene.Guard.ApplyStages) == "True" &&
     result.GuardianStopConfirmation.Result && result.SafeToArchive,
     count + " physical outputs detach in one guarded transition without activation, DPI or evidence writes");
    scene = new Scene { Current = original, CommitOk = false };
    scene.CurrentPlan = () => new AutoSetupPlan { Original = original, PhysicalOnly = physical };
    result = Run(scene, null, out dpi);
    Check(!result.Success && result.OriginalVerified && scene.Applies == 2 && scene.Current == original,
     count + " physical outputs restore the exact original layout if commit fails");
    var foreign = Clone(physical);
    foreign.DevicePaths[0] = "foreign output";
    Check(Throws(() => DisplayAutoCcd.CheckRecoveryScope(scene.CurrentPlan(), foreign, true)),
     count + " physical outputs refuse rollback over a changed display");
   }
   var gap = ActiveOwnedDesktop(2);
   gap.Modes[2].Source.X += 1920;
   gap.Modes[4].Source.X = 1920;
   Check(Throws(() => AutoSetupNative.BuildPhysicalDesktop(gap, adapter => adapter == ManagedVirtualAdapter)),
    "a virtual display bridging the physical screens is refused when removing it leaves a gap");
  }

  static void DetachRecoversOnlyItsOwnIntermediateOutput() {
   foreach (string variant in new[] { "owned mode changed", "physical position changed", "foreign target" }) {
    var original = ActiveOwnedDesktop(2);
    var physical = AutoSetupNative.BuildPhysicalDesktop(original, adapter => adapter == ManagedVirtualAdapter);
    var intermediate = Clone(original);
    intermediate.Modes[4].Source.Width /= 2;
    intermediate.Modes[4].Source.X = 0;
    if (variant == "physical position changed") intermediate.Modes[2].Source.X++;
    if (variant == "foreign target") intermediate.DevicePaths[2] = "another virtual monitor";
    var scene = new Scene { Current = original };
    scene.CurrentPlan = () => new AutoSetupPlan { Original = original, PhysicalOnly = physical };
    scene.ApplyReturned = applied => { if (applied == 1) scene.Current = intermediate; };
    Dpi dpi;
    var outcome = Run(scene, null, out dpi);
    if (variant == "owned mode changed") {
     Check(!outcome.Success && outcome.OriginalVerified && !outcome.RecoveryUnresolved &&
      scene.Applies == 2 && scene.Current == original && scene.Guard.Stops == 1,
      "a changed virtual mode can be rolled back when only the original managed route and exact physical outputs remain");
    } else {
     Check(!outcome.Success && outcome.RecoveryUnresolved && !outcome.OriginalVerified &&
      !outcome.SafeToArchive && scene.Applies == 1 && scene.Guard.Relinquished == 1,
      "desktop detach refuses to overwrite an intermediate scene with " + variant);
    }

    scene.Current = intermediate;
    scene.Applies = 0;
    scene.ApplyReturned = null;
    var plan = scene.CurrentPlan();
    var stop = new GuardianStop();
    var log = new List<string>();
    Check(Guardian.RecoverPreparation(plan, false, false, stop, scene, log.Add) == 1 && scene.Applies == 0,
     "detach watchdog has no recovery ownership before submission: " + variant);
    int recovered = Guardian.RecoverPreparation(plan, false, true, stop, scene, log.Add);
    bool owned = variant == "owned mode changed";
    Check(recovered == (owned ? 0 : 1) && scene.Applies == (owned ? 1 : 0) &&
     scene.Current == (owned ? original : intermediate), "detach watchdog respects recovery scope: " + variant);
   }
  }

  static void SingleDesktopReadinessNeedsNoSavedDpi() {
   foreach (bool existing in new[] { false, true }) {
    var evidence = new Evidence();
    if (existing) evidence.Value = new DisplayEvidence { Observed = "old", Completed = "old", Checked = DateTime.UtcNow.ToString("o") };
    var actions = new ConcurrentQueue<Action>();
    var clock = new Clock();
    var current = new DisplaySetupResult { Profile = "desktop-v1|fixture", PhysicalOnly = true, Compatible = true,
     DesktopReadOnly = true, SceneObserved = true, PhysicalCount = 1 };
    using (var state = new DisplaySetupState(a => actions.Enqueue(a), evidence,
     () => { throw new Exception("Read-only readiness must never call automatic preparation"); }, () => current, clock, new Scheduler())) {
     state.Recheck();
     Pump(actions, () => state.HasSettledResult);
     Check(state.SceneSettling && !state.IsReady && !state.AutoPrepare(),
      "single physical display waits for stability with existing DPI proof=" + existing);
     clock.Now += 2000;
     state.CheckSettlingScene();
     Pump(actions, () => state.IsReady);
     var verify = state.CaptureOffSceneCheck();
     Check(state.HasTrustedPreparation && state.TrustedOffProfile == current.Profile && verify() != null &&
      !state.MultiScreenReady && evidence.Saves == 0, "single-display readiness uses only the current read-only check");
     var version = state.TopologyVersion;
     Check(state.TryAcceptVerifiedReturn(new VerifiedDisplayReturn(current, version)), "matching physical-only return restores readiness");
     current = new DisplaySetupResult { Profile = current.Profile, DesktopReadOnly = true, SceneObserved = true,
      Compatible = true, PhysicalCount = 1, ManagedDisplayActive = true };
     Check(verify() == null && !state.TryAcceptVerifiedReturn(new VerifiedDisplayReturn(current, version)),
      "an active virtual display cannot satisfy the original return profile");
     clock.Now += 2000;
     state.CheckSettlingScene();
     Pump(actions, () => state.HasSettledResult);
     Check(!state.IsReady && !state.AutoPrepare(), "the same profile cannot keep readiness while its virtual output is active");
    }
   }
  }

  static void DisplaySessionAccessRecovers()
  {
   var clock = new Clock();
   var callbacks = new ConcurrentQueue<Action>();
   var evidence = new Evidence { Value = new DisplayEvidence() };
   var normal = new DisplaySetupResult {
    Profile = DisplayReadinessPolicy.MultiProfilePrefix + "access-fixture", DesktopReadOnly = true,
    MultiScreenTrial = true, MultiScreenReady = true, Compatible = true, SceneObserved = true,
    PhysicalOnly = true, PhysicalCount = 2
   };
   var denied = DisplaySetupResult.ForAccessDenied(new DisplayConfigAccessDeniedException("SetDisplayConfig(SDC_VALIDATE)"), 2);
   DisplaySetupResult current = normal;
   int probes = 0;
   using (var state = new DisplaySetupState(a => callbacks.Enqueue(a), evidence,
    () => { throw new Exception("No display writes"); }, () => { Interlocked.Increment(ref probes); return current; },
    clock, new Scheduler())) {
    state.Recheck();
    Pump(callbacks, () => state.HasSettledResult);
    clock.Now = 2000;
    state.CheckSettlingScene();
    Pump(callbacks, () => state.IsReady);
    Check(state.TryAcceptVerifiedReturn(new VerifiedDisplayReturn(normal, state.TopologyVersion)),
     "a verified wake schedules an audit of the restored layout");
    current = denied;
    clock.Now = 4000;
    state.CheckSettlingScene();
    Pump(callbacks, () => state.DesktopAccessDenied);
    Check(!state.IsReady && state.CanRecheck && !state.SceneSettling &&
     denied.Zh.Contains("错误 5") && !denied.Zh.Contains("分辨率"),
     "the wake audit revokes readiness and reports temporary desktop access separately from modes");

    clock.Now = 8999;
    state.CheckSettlingScene();
    Check(!state.Checking && probes == 3, "desktop access retry waits for the normal retry interval");
    current = normal;
    clock.Now = 9000;
    state.CheckSettlingScene();
    Pump(callbacks, () => state.HasSettledResult);
    Check(!state.IsReady && !state.DesktopAccessDenied && probes == 4,
     "a retry without a Windows notification starts fresh stability verification");
    clock.Now = 11000;
    state.CheckSettlingScene();
    Pump(callbacks, () => state.IsReady);
    Check(probes == 5 && evidence.Saves == 0, "verified physical layout re-enables screen-off without altering settings");

    current = denied;
    state.Recheck();
    Pump(callbacks, () => state.DesktopAccessDenied);
    current = normal;
    state.RecheckRequested();
    Pump(callbacks, () => state.HasSettledResult);
    Check(!state.DesktopAccessDenied && !state.IsReady && probes == 7,
     "an explicit recheck immediately starts a fresh read during an access retry interval");
   }
   current = denied;
   probes = 0;
   clock.Now = 0;
   using (var state = new DisplaySetupState(a => callbacks.Enqueue(a), evidence,
    () => { throw new Exception("No display writes"); }, () => { Interlocked.Increment(ref probes); return current; },
    clock, new Scheduler())) {
    state.Recheck();
    Pump(callbacks, () => state.DesktopAccessDenied);
    for (clock.Now = 5000; clock.Now <= 25000; clock.Now += 5000) {
     state.CheckSettlingScene();
     Pump(callbacks, () => state.DesktopAccessDenied);
    }
    clock.Now = 35000; // The UI was suspended when the last retry became due.
    state.CheckSettlingScene();
    Check(probes == 6 && !state.Checking && state.DesktopAccessDenied && state.CanRecheck,
     "a retry delayed past the transition window is discarded and leaves recheck available");
   }
  }

  static void TemporaryDesktopProbeFailureRecovers()
  {
   foreach (int code in new[] { 21, 1167 }) {
    var temporary = DisplaySetupResult.ForDesktopProbeFailure(
     VirtualModeNotReadyException.CcdError("Cannot verify display identity", code), 2);
    Check(!temporary.SceneObserved && temporary.DesktopReadOnly && !temporary.DesktopAccessDenied &&
     !temporary.Compatible && temporary.PhysicalCount == 2,
     "identity lookup CCD error " + code + " is a temporary unread desktop scene");
   }

   var unsupported = DisplaySetupResult.ForDesktopProbeFailure(
    VirtualModeNotReadyException.CcdError("GetDisplayConfigBufferSizes", 50), 2);
   var externalOutput = DisplaySetupResult.ForDesktopProbeFailure(
    new InvalidOperationException("存在活动的远程或其他输出 / A remote or other output is active."), 2);
   Check(unsupported.SceneObserved && externalOutput.SceneObserved,
    "unsupported CCD errors and external-output failures remain observed scenes");
   var sharedBackendTemporary = DisplaySetupResult.ForDesktopProbeFailure(
    new DisplayConfigNotReadyException("CCD access remained temporarily unstable."), 2);
   Check(!sharedBackendTemporary.SceneObserved && sharedBackendTemporary.DesktopReadOnly &&
    !sharedBackendTemporary.Compatible && sharedBackendTemporary.PhysicalCount == 2,
    "the shared-backend temporary exception remains an unread, read-only desktop result");

   var clock = new Clock();
   var callbacks = new ConcurrentQueue<Action>();
   var evidence = new Evidence { Value = new DisplayEvidence() };
   var normal = new DisplaySetupResult {
    Profile = DisplayReadinessPolicy.MultiProfilePrefix + "temporary-recovery", DesktopReadOnly = true,
    MultiScreenTrial = true, MultiScreenReady = true, Compatible = true, SceneObserved = true,
    PhysicalOnly = true, PhysicalCount = 2
   };
   Exception failure = new DisplayConfigNotReadyException("CCD access remained temporarily unstable.");
   int probes = 0;
   using (var state = new DisplaySetupState(a => callbacks.Enqueue(a), evidence,
    () => { throw new Exception("No display writes"); }, () => {
     Interlocked.Increment(ref probes);
     if (failure != null) return DisplaySetupResult.ForDesktopProbeFailure(failure, 2);
     return normal;
    }, clock, new Scheduler())) {
    state.Recheck();
    Pump(callbacks, () => state.HasSettledResult);
    Check(probes == 1 && !state.IsReady && !state.Result.SceneObserved &&
     state.Result.DesktopReadOnly && state.CanRecheck,
     "a shared-backend temporary failure pauses readiness while retaining a retryable result");

    clock.Now = 4999;
    state.CheckSettlingScene();
    Check(probes == 1, "temporary probe retry waits the full five-second interval");
    failure = null;
    clock.Now = 5000;
    state.CheckSettlingScene();
    Pump(callbacks, () => state.HasSettledResult && probes == 2);
    Check(!state.IsReady, "one successful probe after an identity failure is not enough for readiness");
    clock.Now = 7000;
    state.CheckSettlingScene();
    Pump(callbacks, () => state.IsReady);
    Check(probes == 3 && state.IsReady,
     "two stable successful probes restore readiness without a topology event");
   }

   clock = new Clock();
   callbacks = new ConcurrentQueue<Action>();
   evidence = new Evidence { Value = new DisplayEvidence() };
   failure = VirtualModeNotReadyException.CcdError("Cannot verify display identity", 1167);
   probes = 0;
   using (var state = new DisplaySetupState(a => callbacks.Enqueue(a), evidence,
    () => { throw new Exception("No display writes"); }, () => {
     Interlocked.Increment(ref probes);
     return DisplaySetupResult.ForDesktopProbeFailure(failure, 2);
    }, clock, new Scheduler())) {
    state.Recheck();
    Pump(callbacks, () => state.HasSettledResult);
    for (clock.Now = 5000; clock.Now <= 30000; clock.Now += 5000) {
     state.CheckSettlingScene();
     Pump(callbacks, () => !state.Checking && state.HasSettledResult);
    }
    Check(probes == 7 && !state.IsReady && !state.Checking,
     "persistent identity failures are retried only within the thirty-second transition window");
    clock.Now = 35000;
    state.CheckSettlingScene();
    Check(probes == 7 && !state.Checking,
     "a persistent temporary failure stops automatic retries after the transition window");
   }

   clock = new Clock();
   callbacks = new ConcurrentQueue<Action>();
   evidence = new Evidence { Value = new DisplayEvidence() };
   probes = 0;
   using (var state = new DisplaySetupState(a => callbacks.Enqueue(a), evidence,
    () => { throw new Exception("No display writes"); }, () => {
     Interlocked.Increment(ref probes);
     return unsupported;
    }, clock, new Scheduler())) {
    state.Recheck();
    Pump(callbacks, () => state.HasSettledResult);
    clock.Now = 5000;
    state.CheckSettlingScene();
    Check(probes == 1 && state.HasSettledResult,
     "a confirmed unsupported CCD error does not schedule an automatic retry");
   }
  }

  static void DesktopModeSamplingUsesOneEnumerationPerRead()
  {
   var physical = new List<DisplaySetupProbe.Output> {
    new DisplaySetupProbe.Output { Source = @"\\.\DISPLAY1", Width = 1920, Height = 1080 },
    new DisplaySetupProbe.Output { Source = @"\\.\DISPLAY2", Width = 2560, Height = 1440 },
    new DisplaySetupProbe.Output { Source = @"\\.\display1", Width = 1920, Height = 1080 }
   };
   int enumerations = 0, measurements = 0;
   bool enumerationSucceeded = true;
   Func<Action<IntPtr, DisplaySetupProbe.MonitorInfo>, bool> enumerate = visit => {
    enumerations++;
    visit(new IntPtr(2), new DisplaySetupProbe.MonitorInfo { Device = @"\\.\display2" });
    visit(new IntPtr(1), new DisplaySetupProbe.MonitorInfo { Device = @"\\.\display1", Flags = 1 });
    visit(new IntPtr(3), new DisplaySetupProbe.MonitorInfo { Device = @"\\.\DISPLAY1", Flags = 1 });
    visit(new IntPtr(4), new DisplaySetupProbe.MonitorInfo { Device = @"\\.\DISPLAY4" });
    return enumerationSucceeded;
   };
   Action<IntPtr, DisplaySetupProbe.MonitorInfo, DisplaySetupProbe.ActiveModeSample> measure = (monitor, info, sample) => {
    measurements++;
    sample.Primary = (info.Flags & 1) != 0;
    sample.Dpi = (uint)(96 + (monitor.ToInt32() + enumerations) * 12);
   };
   DisplaySetupProbe.ReadDesktopModes(physical, enumerate, measure);
   Check(enumerations == 1 && measurements == 3 && physical[0].Dpi == 144 &&
       physical[1].Dpi == 132 && physical[2].Dpi == 144 && physical[0].Primary && !physical[1].Primary && physical[2].Primary,
       "one enumeration samples each matching monitor once, including duplicate names, and shares the result across cloned paths");
   DisplaySetupProbe.ReadDesktopModes(physical, enumerate, measure);
   Check(enumerations == 2 && measurements == 6 && physical[0].Dpi == 156 && physical[2].Dpi == 156,
       "a second desktop read independently enumerates and samples changed DPI");

   enumerationSucceeded = false;
   Check(Throws(() => DisplaySetupProbe.ReadDesktopModes(physical, enumerate, measure)),
       "monitor enumeration failure rejects the desktop even after successful monitor samples");
   enumerationSucceeded = true;
   physical[1].Width = 0;
   Check(Throws(() => DisplaySetupProbe.ReadDesktopModes(physical, enumerate, measure)),
       "zero CCD resolution rejects the desktop even with a valid DPI sample");
   physical[1].Width = 2560;
   physical[1].Source = @"\\.\DISPLAY5";
   try {
    DisplaySetupProbe.ReadDesktopModes(physical, enumerate, measure);
    throw new Exception("Missing monitor must reject the desktop");
   } catch (InvalidOperationException ex) {
    Check(ex.Message.Contains("No active monitor matched source " + physical[1].Source),
        "missing matching monitor fails with its GDI source name");
   }
  }

  static int InspectDesktop() {
   var before = new AutoSetupNative().Capture();
   var result = DisplaySetupProbe.Probe();
   Console.WriteLine("physical_count=" + result.PhysicalCount + "; physical_only=" + result.PhysicalOnly +
    "; owned_active=" + result.ManagedDisplayActive + "; compatible=" + result.Compatible);
   Console.WriteLine(result.Diagnostics);
   if (result.ManagedDisplayActive) {
    var plan = AutoSetupNative.ValidateDesktopDetach();
    Console.WriteLine("detach_original_paths=" + plan.Original.Paths.Length + "; planned_physical_paths=" + plan.PhysicalOnly.Paths.Length);
   }
   DisplayBackend.VerifySwitchSnapshot(before, new AutoSetupNative().Capture(), true);
   Console.WriteLine("unchanged_exact_desktop_snapshot=true");
   return result.SceneUnusable ? 2 : 0;
  }
  static int Main(string[] args){try{
   if (args.Length == 1 && args[0] == "--inspect-desktop") return InspectDesktop();
   DesktopModeSamplingUsesOneEnumerationPerRead();
   DisplaySessionAccessRecovers();
   TemporaryDesktopProbeFailureRecovers();
   ReusedVirtualOutputIsOnlyEligibleWhileInactive();
   DesktopDetachPreservesPhysicalOutputs();
   DetachRecoversOnlyItsOwnIntermediateOutput();
   SingleDesktopReadinessNeedsNoSavedDpi();
   MultiScreenReadinessIsTemporary();
   MultiScreenFallbackPreservesEveryVerifiedPhysicalOutput();
   LostMiddleDisplayKeepsBothSurvivors();
   MultiScreenPreflightChecksDesktopImage();
   GuardianNeedsStableOriginalReadings();
   PreparationGuardianRecovery();
   PhysicalFallbackNeedsAStableReading();
   MultiScreenRejectsUnsupportedTopologies();
   MultiScreenPlanIsManualAndUsesPrimaryMode();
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
   MultiScreenSnapshotsPreserveFullTopology();
   MultiScreenRestoreRequiresExactTopology();
   ChangedPhysicalLayoutCanBeObservedWithoutReplayingOriginal();
   var output=new Scene();
   Check(DisplayBackend.HasOriginalPhysicalOutput(output.Plan.Original,output.VirtualOnly,output.Current),"physical-only output matches the original physical display");
   var virtualRoute=output.VirtualOnly.Paths[0];
   virtualRoute.Flags=DisplayBackend.VirtualMode;
   var offPlan=DisplayBackend.BuildPlan(output.Current,new List<DisplayBackend.Route>{new DisplayBackend.Route{
       Path=virtualRoute,Device=new DisplayTarget{Available=true,Technology=17,DevicePath="virtual",AdapterPath=ManagedVirtualAdapter}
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
       "an unexpected physical output with the managed virtual cannot prove an exact restoration");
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
       recoveryLog.Clear();
       using (var oversized = File.OpenRead(proofPath))
       using (var added = new FileStream(proofPath+".oversized",FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
           oversized.CopyTo(added);
           added.SetLength(DisplayBackend.MaxFileBytes+1);
       }
       File.Replace(proofPath+".oversized",proofPath,proofPath+".valid");
       Check(DisplayBackend.PublishOffProofReady(proofPath) &&
           Guardian.LoadOffRecoveryProof(recoveryPath,out exactProof,recoveryLog.Add)==null &&
           exactProof && recoveryLog.Count==1,
           "a matching ready hash never admits oversized exact proof or falls back to the plan");
       File.Replace(proofPath+".valid",proofPath,null);
       File.WriteAllText(proofPath+".ready",savedMarker);
       using(var replacementStream=new FileStream(proofPath,FileMode.Open,FileAccess.Read,FileShare.Read)) {
               var stored=DisplayBackend.ReadSnapshot(replacementStream,DisplayBackend.SnapshotKind.OffProof);
               Check(stored.Paths[0].Target.Refresh.Numerator==plannedFallback.Paths[0].Target.Refresh.Numerator &&
                   stored.Modes[2].Desktop.Clip.Right==plannedFallback.Modes[2].Desktop.Clip.Right,
                   "replacement proof contains the newer topology rather than the stale snapshot");
           }
       } finally {
           try{if(File.Exists(proofPath+".oversized"))File.Delete(proofPath+".oversized");}catch{}
           try{if(File.Exists(proofPath+".valid"))File.Delete(proofPath+".valid");}catch{}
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
   Check(String.Join(",", good.Guard.ApplyStages)=="False,True","only the two APPLY submissions publish stages, including through DPI gate rechecks");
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
    AutomaticPreparationPolicy();
    DesktopReadinessDoesNotStartPreparationAfterMonitorChange();
    AutomaticPreparationPreservesActiveVirtualDisplay();
    AutomaticPreparationRechecksPlaybackBeforeFirstApply();
    AutomaticPreparationSuccess();
    AutomaticPreparationFailure(1,"preflight user activity");
    AutomaticPreparationFailure(4,"final automatic gate user activity");
    NativeEventAfterAutomaticConfirmation();
    MissingModeNeedsManualPreparation();
    PlanCannotSwitchToAnUnreportedScene();
    AutomaticPreparationWaitsForIdleAgain();
    CancelQueuedIdleRetry();
   Console.WriteLine("RESULT checks="+checks+" failures=0; real state machine with fake clock/platform/store only; no native setter/APPLY/hooks/product Main.");return 0;
  }catch(Exception ex){Console.WriteLine("FAIL "+ex);return 1;}}
 }
}
