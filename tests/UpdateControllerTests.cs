// Executes the production TrayUpdates partial with fake persistence/display/installer peers.
using System;
using System.IO;
using System.Threading.Tasks;
using ScreenOffTray.SettingsTransport;
namespace ScreenOffTray
{
    internal sealed class UpdateHandoff : IDisposable
    {internal bool Committed,Disposed;internal void Commit(){Committed=true;}public void Dispose(){Disposed=true;}}
    internal static class UpdateInstall
    {internal static Task<UpdateHandoff> Next;internal static Task<UpdateHandoff> Prepare(UpdatePackage package,string language){return Next;}}
    internal sealed partial class TrayApplicationContext
    {
        private sealed class Session
        {
            internal bool IsBusy;
            internal string StateText="显示场景已变化 · 等待原屏 / Waiting for the original display scene";
        }
        private sealed class Setup {internal bool Preparing;}
        private sealed class Text {internal bool English=false;}
        private static string LocalizeSession(string status,bool english)
        {return status.Split(new[]{" / "},StringSplitOptions.None)[english?1:0];}
        private readonly Session _session=new Session();private readonly Setup _setup=new Setup();private readonly Text _text=new Text();
        private bool _exiting,_savingSettings,_savingWhitelist;
        private UpdateCheckResult _updateResult;
        private int saves,exits;private Task<string> saveResult=Task.FromResult<string>(null);
        private int manualOpenAttempts;private bool manualOpenResult;
        private Task<string> SaveUiValues(FormValues values){saves++;return saveResult;}
        private int panelChanges, fullChanges;
        private void RefreshSettingsPanel(){panelChanges++;}
        private void RefreshUpdatePanel(){fullChanges++;} private void Post(Action action){action();}private bool OpenUpdateRelease(){manualOpenAttempts++;return manualOpenResult;}
        private void ExitApplication(){if(!_updateHandedOff)throw new Exception("Exit before commit");exits++;_exiting=true;StopUpdateTransfer();}
        private static int checks;
        private static void Check(bool value,string name){if(!value)throw new Exception(name);checks++;Console.WriteLine("PASS "+name);}
        private static TrayApplicationContext Owner(){return new TrayApplicationContext{_updatePackage=new UpdatePackage{Directory="unused by fake installer"},_updatePhase="ready"};}
        private static UpdateCheckResult Release(bool canDownload)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Available,new Version("1.2.3"),
                new Uri("https://github.com/shilefumaoqu/ScreenOffTray/releases/tag/v1.2.3"),null,
                canDownload?new Uri("https://github.com/shilefumaoqu/ScreenOffTray/releases/download/v1.2.3/ScreenOffTray-1.2.3-Setup-x64.exe"):null,
                canDownload?1024:0,canDownload?new string('A',64):null);
        }
        private static async Task Run()
        {
            var check=new TrayApplicationContext();
            var progress = new TrayApplicationContext { _updatePhase="downloading" };
            for (int i = 1; i <= 1000; i++)
                progress.ShowDownloadProgress(new DownloadProgress { Stage="downloading", Received=i, Total=1000 });
            Check(progress.panelChanges == 100 && progress.fullChanges == 0 && progress._downloadPercent == 100,
                "one settings refresh per visible percent without refreshing tray state");
            progress.ShowDownloadProgress(new DownloadProgress { Stage="verifying", Received=1000, Total=1000 });
            Check(progress.panelChanges == 101 && progress._updatePhase == "verifying",
                "a phase change is visible even at the same percent");
            Check(check.SettingsUpdateAction()==UpdateActionCheck,"missing release keeps the normal check action");
            check._updateResult=Release(false);
            Check(check.SettingsUpdateAction()==UpdateActionManual,"unverifiable release selects manual download");
            check._updateResult=Release(true);
            Check(check.SettingsUpdateAction()==UpdateActionDownload,"verified release keeps the in-app download action");
            check.manualOpenResult=true;
            Check(check.OpenManualUpdateError()==null && check.manualOpenAttempts==1,"manual download reports success after opening the official release");
            check.manualOpenResult=false;
            Check(check.OpenManualUpdateError()!=null && check.manualOpenAttempts==2,"manual download reports a visible error when the browser cannot open");
            var manualFailure=new TrayApplicationContext{_updateResult=Release(false)};
            manualFailure.DownloadUpdate();
            Check(manualFailure.manualOpenAttempts==1 && manualFailure._updatePhase=="failed" && !String.IsNullOrEmpty(manualFailure._downloadError),
                "download fallback failure is not silently ignored");
            var manualSuccess=new TrayApplicationContext{_updateResult=Release(false),manualOpenResult=true};
            manualSuccess.DownloadUpdate();
            Check(manualSuccess.manualOpenAttempts==1 && manualSuccess._updatePhase!="failed" && String.IsNullOrEmpty(manualSuccess._downloadError),
                "download fallback success opens the official release without entering the installer path");
            var empty=new TrayApplicationContext();Check(await empty.ApplyUpdate(new FormValues())!=null && empty.saves==0 && empty.exits==0,"no package cannot save or exit");
            var reasons=new[]{"等待原屏","正在准备显示","正在保存设置","正在保存播放保护白名单"};
            for(int i=0;i<reasons.Length;i++) {
                var owner=Owner();
                owner._session.IsBusy=i==0;owner._setup.Preparing=i==1;owner._savingSettings=i==2;owner._savingWhitelist=i==3;
                var package=owner._updatePackage;
                string message=await owner.ApplyUpdate(new FormValues{Language="zh-CN"});
                Check(message.Contains(reasons[i]) && message.Contains("安装包已保留") && owner.saves==0 &&
                    owner.exits==0 && owner._updatePackage==package,"blocked update reports the active reason and retains its package: "+i);
            }
            var display=Owner();display._session.IsBusy=true;
            string english=await display.ApplyUpdate(new FormValues{Language="en"});
            Check(english.StartsWith("Waiting for the original display scene.",StringComparison.Ordinal) &&
                english.Contains("Save and restart to update again") && !english.Contains("等待原屏"),
                "update block follows the current settings window language");
            var saving=Owner();var saved=new TaskCompletionSource<string>();saving.saveResult=saved.Task;
            var pending=saving.ApplyUpdate(new FormValues());Check(saving._updateApplying && saving.saves==1,"saving closes update gate before yielding");
            Check(await saving.ApplyUpdate(new FormValues())!=null && saving.saves==1,"duplicate apply never repeats a save or handoff");
            saved.SetResult("save failed");Check(await pending=="save failed" && !saving._updateApplying && saving._updatePhase=="ready" && saving.exits==0,"save failure preserves program and verified package");
            var failure=Owner();var rejected=new TaskCompletionSource<UpdateHandoff>();rejected.SetException(new IOException("helper rejected"));UpdateInstall.Next=rejected.Task;
            Check(await failure.ApplyUpdate(new FormValues())=="helper rejected" && failure.exits==0 && !failure._updateApplying && failure._updatePackage==null && failure._updateResult==null && failure._updatePhase=="failed","rejected package releases cache and allows a fresh update check without exiting");
            var race=Owner();var prepared=new TaskCompletionSource<UpdateHandoff>();UpdateInstall.Next=prepared.Task;
            var racing=race.ApplyUpdate(new FormValues{Language="en"});race._setup.Preparing=true;var handoff=new UpdateHandoff();prepared.SetResult(handoff);
            string blocked=await racing;
            Check(blocked.StartsWith("Display preparation is in progress.",StringComparison.Ordinal) && !handoff.Committed &&
                handoff.Disposed && race.exits==0 && race._updatePackage!=null,"late display change reports its reason and releases uncommitted handoff");
            var success=Owner();handoff=new UpdateHandoff();UpdateInstall.Next=Task.FromResult(handoff);
            Check(await success.ApplyUpdate(new FormValues())==null && handoff.Committed && handoff.Disposed && success.exits==1 && success._updateHandedOff && success._updatePackage!=null,"commit precedes normal exit and preserves installer ownership");
            Console.WriteLine("Checks="+checks+"; actual TrayUpdates control flow, fake collaborators only; no product host, UAC, installation or real settings");
        }
        private static int Main(){try{Run().GetAwaiter().GetResult();return 0;}catch(Exception ex){Console.WriteLine(ex);return 1;}}
    }
}
