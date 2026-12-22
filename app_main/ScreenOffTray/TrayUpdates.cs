using System;
using System.Threading;
using System.Threading.Tasks;
using ScreenOffTray.SettingsTransport;

namespace ScreenOffTray
{
    internal sealed partial class TrayApplicationContext
    {
        private const int UpdateActionCheck=0;
        private const int UpdateActionDownload=1;
        private const int UpdateActionManual=2;
        private UpdatePackage _updatePackage;
        private CancellationTokenSource _downloadCancellation;
        private string _updatePhase="",_downloadError;
        private int _downloadPercent;
        private bool _updateApplying,_updateHandedOff;
        private bool _downloadingWhileIdle;
        private bool _idleDownloadInterrupted;
        private UpdateCheckResult _idleDownloadAttempt;

        private async void DownloadUpdate(Func<bool> idlePermission = null)
        {
            if(_exiting || _updateApplying || _downloadCancellation!=null || _updatePackage!=null)return;
            if(_updateResult==null || !_updateResult.CanDownload){
                string error=OpenManualUpdateError();
                if(error!=null){_updatePhase="failed";_downloadError=error;RefreshUpdatePanel();}
                return;
            }
            var cancellation=new CancellationTokenSource();_downloadCancellation=cancellation;_downloadingWhileIdle=idlePermission!=null;
            _downloadError=null;_downloadPercent=0;_updatePhase="downloading";RefreshUpdatePanel();
            // One queued progress callback at a time; the UI never retains the download history.
            DownloadProgress pending=null;int queued=0;
            try {
                var package=await UpdateDownload.Fetch(_updateResult,delegate(DownloadProgress value) {
                    Interlocked.Exchange(ref pending,value);
                    if(Interlocked.Exchange(ref queued,1)!=0)return;
                    Post(delegate {
                        // Release the slot first so a report racing this drain is
                        // either consumed below or schedules its own callback.
                        Interlocked.Exchange(ref queued,0);
                        var latest=Interlocked.Exchange(ref pending,null);
                        if(_exiting || _downloadCancellation!=cancellation || cancellation.IsCancellationRequested || latest==null)return;
                        ShowDownloadProgress(latest);
                    });
                },cancellation.Token);
                if (idlePermission != null && !cancellation.IsCancellationRequested && !idlePermission()) {
                    _idleDownloadInterrupted = true;
                    cancellation.Cancel();
                }
                if(_exiting || cancellation.IsCancellationRequested){package.Cleanup();return;}
                _updatePackage=package;_updatePhase="ready";_downloadPercent=100;
            }catch(Exception ex) {
                if (!cancellation.IsCancellationRequested) {
                    _updatePhase="failed";
                    _downloadError=ex.Message;
                }
            }finally {
                if (cancellation.IsCancellationRequested && _updatePackage == null) {
                    _updatePhase = _idleDownloadInterrupted ? "" : "cancelled";
                    if (_idleDownloadInterrupted) _idleDownloadAttempt = null;
                }
                _idleDownloadInterrupted=false;
                _downloadCancellation=null;_downloadingWhileIdle=false;cancellation.Dispose();if(!_exiting)RefreshUpdatePanel();
            }
        }
        private void ShowDownloadProgress(DownloadProgress latest)
        {
            int percent = (int)(100 * latest.Received / Math.Max(1, latest.Total));
            if (_updatePhase == latest.Stage && _downloadPercent == percent) return;
            _updatePhase = latest.Stage;
            _downloadPercent = percent;
            // Download counters do not affect tray actions, icon or audio timing.
            RefreshSettingsPanel();
        }
        private void CancelDownload()
        {if(_downloadCancellation!=null)_downloadCancellation.Cancel();}

        private int SettingsUpdateAction()
        {
            if(_updateResult==null || _updateResult.Status!=UpdateCheckStatus.Available)return UpdateActionCheck;
            return _updateResult.CanDownload?UpdateActionDownload:UpdateActionManual;
        }

        private string OpenManualUpdateError()
        {
            return OpenUpdateRelease()?null:"无法打开下载页面 / Could not open the download page";
        }

        private string UpdateBlockReason(bool english)
        {
            if(_exiting)
                return english?"ScreenOffTray is exiting. Reopen it to check for updates.":"ScreenOffTray 正在退出。请重新打开软件检查更新。";

            string reason;
            if(_session.IsBusy)
                reason=LocalizeSession(_session.StateText,english);
            else if(_setup.Preparing)
                reason=english?"Display preparation is in progress":"正在准备显示";
            else if(_savingSettings)
                reason=english?"Settings are being saved":"正在保存设置";
            else if(_savingWhitelist)
                reason=english?"The playback allowlist is being saved":"正在保存播放保护白名单";
            else
                return null;

            return reason+(english?". The downloaded installer is still available. When this finishes, select Save and restart to update again."
                :"。安装包已保留，完成后请再次点击「保存并重启更新」。");
        }

        private async Task<string> ApplyUpdate(FormValues values)
        {
            string language=values==null?null:values.Language;
            bool english=String.IsNullOrEmpty(language)?_text.English:language=="en";
            if(_updateApplying)
                return english?"An update is already being prepared.":"正在准备更新，请稍候。";
            if(_updatePackage==null)
                return english?"Check for updates and download the installer first.":"请先检查更新并下载安装包。";
            string blocked=UpdateBlockReason(english);
            if(blocked!=null)return blocked;
            _updateApplying=true;_updatePhase="applying";RefreshUpdatePanel();
            try {
                string error=await SaveUiValues(values);if(error!=null)return error;
                using(var handoff=await UpdateInstall.Prepare(_updatePackage,_text.English?"en":"zh-CN")) {
                    blocked=UpdateBlockReason(english);
                    if(blocked!=null)return blocked;
                    handoff.Commit();_updateHandedOff=true;ExitApplication();return null;
                }
            }catch(Exception ex){
                // A rejected release/installer must not trap the user in a ready-package retry loop.
                _downloadError=ex.Message;_updatePackage.Cleanup();_updatePackage=null;_updateResult=null;return ex.Message;
            }
            finally{if(!_updateHandedOff){_updateApplying=false;_updatePhase=_updatePackage==null?"failed":"ready";RefreshUpdatePanel();}}
        }
        private void StopUpdateTransfer()
        {
            CancelDownload();
            if(!_updateHandedOff && _updatePackage!=null){_updatePackage.Cleanup();_updatePackage=null;}
        }
    }
}
