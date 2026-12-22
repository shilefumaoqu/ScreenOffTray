using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using ScreenOffTray.Playback;
using ScreenOffTray.Properties;
using ScreenOffTray.SettingsTransport;
using ScreenOffTray.Shared;
using ScreenOffTray.Ui;

namespace ScreenOffTray
{
    internal sealed partial class TrayApplicationContext
    {
        private SettingsPipeHost _settingsHost;
        private bool _uiShown,_startupEnabled,_savingWhitelist,_noticeAwaitingPresentation;
        private int[] _migrationChoices;
        private string _uiFailure;
        private readonly bool _forceStartupGuide;
        private Action<bool,bool> _startupConfirmation;
        private void CheckStartupConfirmation()
        {
            if(_startupConfirmation==null || _exiting)return;
            bool ready=_migrationDone && _settingsFailure==null && _session.Supported && _session.CanStartSession && _setup.IsReady;
            if((ready && (!_forceStartupGuide || _uiShown)) || _uiShown) {
                var report=_startupConfirmation;_startupConfirmation=null;report(ready,_uiShown);return;
            }
            if(_autoClock.ElapsedMilliseconds>=5000 && _settingsHost==null){_initialSetupRequested=true;QueueInitialSetup();}
        }

        private void ObserveSetupPresentation()
        {
            if(_settingsHost!=null) {
                if(_migrationDone && _setup.HasPresentableResult && (_setup.IsReady || (_uiShown && !_setup.HasTrustedPreparation))){
                    _setupPrompts.AcknowledgeVisibleState(_setup.IsReady,SetupPromptPolicy.AttentionKey(_setup.Result,_setup.LastPreparationError));
                    SavePromptHistory();
                }
                return;
            }
            if(_initialSetupRequested){QueueInitialSetup();return;}
            // Once preparation is trusted, a display-scene transition is a tray
            // notification. Opening the full Settings process here made ordinary
            // screen-off, wake and remote-display handoffs look like random popups.
            if(_setup.HasTrustedPreparation && !_forceStartupGuide) return;
            var notice=_setupPrompts.Observe(_setup.HasPresentableResult,_setup.IsReady,
                !_migrationDone || _session.IsBusy || SettingsOpen || _exiting || _noticeAwaitingPresentation,
                SetupPromptPolicy.AttentionKey(_setup.Result,_setup.LastPreparationError),!_setup.HasTrustedPreparation);
            if(notice==SetupNotice.Introduction || notice==SetupNotice.Attention){
                _noticeAwaitingPresentation=true;_initialSetupRequested=true;QueueInitialSetup();
            }
            else SavePromptHistory();
        }
        private void QueueInitialSetup()
        {
            if(_initialSetupQueued || _settingsHost!=null || (!_migrationDone && _migrationChoices==null && _settingsFailure==null) || _exiting || _session.IsBusy)return;
            _initialSetupQueued=true;
            Post(delegate {
                _initialSetupQueued=false;
                if(!_initialSetupRequested || _exiting)return;
                ShowSettings();
            });
        }
        private void ShowInitialSetup(){ShowSettings();}
        private void ShowSettings()
        {
            if(_exiting)return;
            if(_settingsHost!=null){_settingsHost.Activate();return;}
            SettingsPipeHost host=null;
            host=new SettingsPipeHost(PostSetupCompletion,delegate(Packet request, Action<Packet> complete) {
                if (request.Kind == "shortcutOff") {
                    if (Object.ReferenceEquals(_settingsHost, host) && host.AcceptShortcut(request.ShortcutTicket, _session.PressVersion))
                        TurnOffDisplaysNow();
                    complete(new Packet());
                    return;
                }
                HandleUiCommand(request,complete);
            },delegate{UiShown(host);},delegate{UiExited(host);});
            _settingsHost=host;_uiShown=false;_uiFailure=null;_initialSetupRequested=false;
            _session.SettingsKey+=ObserveSettingsKey;
            try {
                host.Start(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"ScreenOffTray.Settings.exe"),_text.English?"en":"zh-CN");
                _initialSetupRequested=false;UpdateMenuState();
            }catch(Exception ex){
                _uiFailure=ex.Message;OledPrototype.Program.Log("settings_process_start_failed: "+ex);
                if(!host.IsAlive)UiExited(host);
                if(!_exiting)_trayIcon.ShowBalloonTip(5000,_text.Title,_text.Pick("设置窗口未能打开，请重试。","Could not open Settings. Please retry."),ToolTipIcon.Warning);
            }
        }
        private void UiShown(SettingsPipeHost host)
        {
            if(!Object.ReferenceEquals(host,_settingsHost) || _uiShown)return;
            _uiShown=true;_noticeAwaitingPresentation=false;
            if (_migrationDone && !_session.IsBusy) {
                _setupPrompts.MarkIntroductionShown();
                if(_setup.HasPresentableResult && (_setup.IsReady || !_setup.HasTrustedPreparation))
                    _setupPrompts.AcknowledgeVisibleState(_setup.IsReady,SetupPromptPolicy.AttentionKey(_setup.Result,_setup.LastPreparationError));
                SavePromptHistory();
            }
            PollDesktopDetach();
            UpdateMenuState();
        }
        private void UiExited(SettingsPipeHost host)
        {
            if(!Object.ReferenceEquals(host,_settingsHost))return;
            _settingsHost=null;_uiShown=false;_session.SettingsKey-=ObserveSettingsKey;
            host.Dispose();
            if(_exiting){ContinueExit();return;}
            if (_migrationDone && !_session.IsBusy) {
                if(_setup.HasTrustedPreparation) {
                    if(_setup.HasPresentableResult)ObserveSetupPresentation();
                } else if(_setup.HasPresentableResult) {
                    _setupPrompts.AcknowledgeVisibleState(_setup.IsReady,SetupPromptPolicy.AttentionKey(_setup.Result,_setup.LastPreparationError));
                } else _setupPrompts.DeferPendingCheck();
            }
            UpdateMenuState();
        }
        private void ObserveSettingsKey(int key,uint modifiers,bool up)
        {var host=_settingsHost;if(host!=null)host.ForwardKey(key,modifiers,up);}
        private void RefreshSettingsPanel()
        {
            if (!SettingsOpen) return;
            ++_snapshotVersion;
            PublishUiState();
        }
        private void RefreshUpdatePanel(){UpdateMenuState();}
        private void PublishUiState()
        {var host=_settingsHost;if(host!=null)host.Publish(CreateUiState(), skipUnchanged: true);}

        private long SceneWarningForSettings()
        {
            if(!_migrationDone || _settingsFailure!=null || !_displayOffSupported || !_session.CanStartSession ||
                !_setup.HasTrustedPreparation || _setup.IsReady || !_setup.HasPresentableResult)return 0;
            return _setupPrompts.OfferSceneWarning(SetupPromptPolicy.AttentionKey(_setup.Result,_setup.LastPreparationError));
        }

        private bool CanRecheckDisplay()
        {
            return _migrationDone && !_exiting && !_savingSettings && !_savingWhitelist && !_updateApplying &&
                _settingsFailure==null && (_session.CanRecheckOffOutput ||
                    (_session.CanStartSession && !_setup.SceneSettling && _setup.CanRecheck));
        }

        private long DisplayModePreparationId()
        {
            return _displayOffSupported && _session.CanStartSession && CanRecheckDisplay() ? _setup.ModePreparationId : 0;
        }

        private bool TryPrepareMissingDisplayMode(ViewState request)
        {
            if (request == null || request.ModePreparationId == 0 ||
                request.ModePreparationId != DisplayModePreparationId()) return false;
            ReleaseIdlePowerRequest();
            return _setup.PrepareDesktopMode(() => ReadDesktopDetachAdmission() == AutomaticPreparationAdmission.Allowed);
        }

        private bool TryRecheckDisplay()
        {
            if (!CanRecheckDisplay()) return false;
            if (_session.CanRecheckOffOutput) return _session.TryRecheckOffOutput();
            _setup.RecheckRequested();
            return true;
        }

        private ViewState CreateUiState()
        {
            var panel=ReadPlaybackPanel();
            bool ready=_setup.HasVerifiedProfile && _displayOffSupported && _settingsFailure==null && _migrationDone && _session.CanStartSession;
            bool canRecheckRecovery=_session.CanRecheckOffOutput;
            bool settling=_setup.SceneSettling && !canRecheckRecovery;
            bool loading=!_migrationDone && _migrationChoices==null && _settingsFailure==null;
            string[] whitelist=panel.AppliedOptions==null || panel.AppliedOptions.WhitelistPaths==null?new string[0]:(string[])panel.AppliedOptions.WhitelistPaths.Clone();
            bool playbackBlocks=panel.Timing.PauseReason==AutoOffPauseReason.Playback;
            string theme;
            try { theme=ThemeMode.Normalize(Settings.Default.InterfaceTheme); }
            catch { theme="system"; }
            Func<bool,string> heading=en=>_settingsFailure!=null?(en?"Settings need attention":"设置需要处理"):
                _migrationChoices!=null?(en?"Choose previous settings":"请选择旧设置"):
                loading?(en?"Loading settings…":"正在读取设置…"):
                !_session.CanStartSession?LocalizeSession(_session.StateText,en):
                !_displayOffSupported?(en?"Display off unavailable":"关屏暂不可用"):
                _setup.Preparing?(en?"Preparing displays…":"正在准备显示…"):
                ready?(_setup.Checking?(en?"✓ Ready · refreshing":"✓ 显示已就绪 · 复检中"):(en?"✓ Display ready":"✓ 显示已就绪")):
                settling?(en?"Checking displays…":"正在核验显示…"):
                _setup.ScenePaused?(en?"Screen-off paused":"显示场景变化 · 关屏暂停"):
                _setup.Checking?(en?"Checking displays…":"正在核验显示…"):(en?"Display off is not enabled":"关屏未启用");
            Func<bool,string> detail=en=>_settingsFailure!=null?_settingsFailure:!_displayOffSupported?LocalizeSession(_displayOffUnavailableReason,en):
                !_session.CanStartSession || loading?heading(en):SetupDetail(en);
            long modePreparationId=DisplayModePreparationId();
            return new ViewState{
                Version=_snapshotVersion,StatusZh=heading(false),StatusEn=heading(true),Ready=ready,Checking=_setup.Checking && !canRecheckRecovery,Settling=settling,Preparing=_setup.Preparing,
                SceneWarningId=SceneWarningForSettings(),
                CanPrepare=modePreparationId!=0,ModePreparationId=modePreparationId,
                CanRecheck=CanRecheckDisplay(),
                CanClose=!_savingSettings && !_setup.Preparing && !_updateApplying,Saving=_savingSettings || _updateApplying,SavingWhitelist=_savingWhitelist,
                DetailZh=detail(false),DetailEn=detail(true),Diagnostics=String.Join("\r\n",new[]{_setup.Diagnostics,panel.SettingsWarning,panel.Audio!=null && !panel.Audio.Known?panel.Audio.Error:null,_uiFailure}).Trim(),
                ProtectionZh=panel.Timing.Blocked || panel.Timing.PlaybackLimitReached?AutoOffStatusText.Format(panel.Timing,_timeoutMinutes,false):"",
                ProtectionEn=panel.Timing.Blocked || panel.Timing.PlaybackLimitReached?AutoOffStatusText.Format(panel.Timing,_timeoutMinutes,true):"",
                AudioKnown=panel.Audio!=null && panel.Audio.Known,
                PlaybackLimitReached=panel.Timing.PlaybackLimitReached,
                UserPaused=_paused,
                AutoOffBlocked=panel.Timing.Blocked,
                Sources=panel.Audio==null || !panel.Audio.Known || panel.Audio.Sources==null?new PlayingSource[0]:panel.Audio.Sources.Select(s=>{
                    bool listed=whitelist.Any(path=>String.Equals(path,s.ExePath,StringComparison.OrdinalIgnoreCase));
                    return new PlayingSource{Path=s.ExePath,Name=s.DisplayName,Whitelisted=listed,Protected=playbackBlocks && listed,PlaybackUnconfirmed=s.Evidence!=AudioPlaybackEvidence.Signal};
                }).ToArray(),
                Whitelist=whitelist,MigrationChoices=_migrationChoices==null?new int[0]:(int[])_migrationChoices.Clone(),
                UpdateZh=UpdateText(false),UpdateEn=UpdateText(true),
                UpdateUpToDate=!_updateChecking && String.IsNullOrEmpty(_updatePhase) &&
                    _updateResult!=null && _updateResult.Status==UpdateCheckStatus.UpToDate,
                UpdateAvailable=_updateResult!=null && _updateResult.Status==UpdateCheckStatus.Available,
                UpdateCanDownload=_updateResult!=null && _updateResult.CanDownload,UpdatePhase=_updateChecking?"checking":_updatePhase,UpdatePercent=_downloadPercent,
                Applied=loading?null:new FormValues{Minutes=_timeoutMinutes,Hotkey=_session.Hotkey.Serialize(),Language=_text.English?"en":"zh-CN",Startup=_startupEnabled,
                    AutomaticUpdates=_autoUpdatesEnabled,IdleUpdateDownloads=_idleUpdateDownloads,LimitEnabled=_playbackOptions.PlaybackLimitEnabled,LimitMinutes=_playbackOptions.PlaybackLimitMinutes,
                    InterfaceTheme=theme}
            };
        }
        private async void HandleUiCommand(Packet request,Action<Packet> completed)
        {
            string error=null,code=null;
            try {
                if(_exiting){completed(new Packet{Error="程序正在退出 / Application is exiting",Code="closing"});return;}
                if(_updateApplying){completed(new Packet{Error="正在准备更新 / Preparing update",Code="busy"});return;}
                switch(request.Kind) {
                    case "setupNoticeShown":
                        if(request.State!=null && _settingsHost!=null && _setup.HasTrustedPreparation && !_setup.IsReady &&
                            _setupPrompts.AcknowledgeSceneWarning(request.State.SceneWarningId))SavePromptHistory();
                        completed(new Packet());return;
                    case "save":
                        error=await SaveUiValues(request.Values);break;
                    case "whitelistAdd":case "whitelistRemove":
                        if(request.Paths==null || request.Paths.Length!=1){error="Invalid allowlist operation";break;}
                        string path=ExeIdentity.Normalize(request.Paths[0]);if(path==null){error="Invalid executable identity";break;}
                        string[] paths=request.Kind=="whitelistAdd"?_playbackOptions.WhitelistPaths.Concat(new[]{path}).ToArray():_playbackOptions.WhitelistPaths.Where(p=>!String.Equals(p,path,StringComparison.OrdinalIgnoreCase)).ToArray();
                        error=await SaveWhitelistAsync(paths);break;
                    case "migrationChoice":
                        if(request.Values==null || _migrationChoices==null || !_migrationChoices.Contains(request.Values.Minutes)){error="请选择一个旧关闭时间 / Select one previous timeout";break;}
                        if(_savingSettings){error="正在保存 / Saving";break;}
                        _savingSettings=true;UpdateMenuState();
                        try{await Task.Run(delegate{SettingsMigration.Finish(request.Values.Minutes);});_migrationChoices=null;_timeoutMinutes=LoadTimeoutMinutes();_migrationDone=true;if(!_exiting)_setup.Recheck();}
                        finally{_savingSettings=false;if(_exiting)ContinueExit();}break;
                    case "prepare":
                        if(!TryPrepareMissingDisplayMode(request.State))error="当前无法补齐虚拟分辨率，请在本机桌面重新检查。 / The virtual mode cannot be added now. Recheck from the local desktop.";
                        break;
                    case "recheck":if(!TryRecheckDisplay())error="当前无法重新检查显示，请稍后再试。 / Displays cannot be checked right now. Try again shortly.";break;
                    case "cancelPrepare":_setup.CancelPreparation();break;
                    case "refresh":_audioMonitor.RequestRefresh();break;
                    case "checkUpdate":
                        int updateAction=SettingsUpdateAction();
                        if(updateAction==UpdateActionManual)error=OpenManualUpdateError();
                        else if(updateAction==UpdateActionDownload)DownloadUpdate();
                        else CheckForUpdates(false);
                        break;
                    case "cancelUpdate":CancelDownload();break;
                    case "manualUpdate":error=OpenManualUpdateError();break;
                    case "applyUpdate":error=await ApplyUpdate(request.Values);break;
                    case "displaySettings":System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:display"){UseShellExecute=true});break;
                    default:error="Unsupported settings command";code="unsupported_command";break;
                }
            }catch(Exception ex){error=ex.Message;code="operation_failed";OledPrototype.Program.Log("settings_command_failed; kind="+request.Kind+"; "+ex.GetType().Name);}
            if (!_finishingExit && !_session.IsDisposed) UpdateMenuState();
            completed(new Packet {
                Error = error, Code = error == null ? null : code ?? "operation_rejected",
                Values = error == null && request.Kind == "save" ? CreateUiState().Applied : null
            });
        }
        private string UpdateText(bool en)
        {
            if(_updatePhase=="applying")return en?"Saving settings and preparing a safe restart…":"正在保存设置并准备安全重启…";
            if(_updatePhase=="downloading")return (en?"Downloading installer… ":"正在下载安装包… ")+_downloadPercent+"%";
            if(_updatePhase=="verifying")return en?"Verifying installer SHA256…":"正在校验安装包 SHA256…";
            if(_updatePhase=="ready")return (en?"Installer verified. Save and restart to update.":"安装包已校验。保存设置并重启以更新。")+(String.IsNullOrEmpty(_downloadError)?"":"\n"+_downloadError);
            if(_updatePhase=="failed")return (en?"Update could not continue. Check again or download manually. ":"更新未能继续，可重新检查或手动下载。 ")+_downloadError;
            if(_updatePhase=="cancelled")return en?"Download cancelled. You can retry.":"下载已取消，可重新下载。";
            if(!_updates.IsConfigured)return en?"The update source is not configured yet.":"更新源尚未配置。";
            if(_updateChecking)return en?"Checking…":"正在检查…";
            if(_updateResult==null)return "";
            switch(_updateResult.Status){
                case UpdateCheckStatus.Available:return (en?"Version ":"发现新版本 v")+_updateResult.LatestVersion+(en?" is available.":"")+(_updateResult.CanDownload?"":(en?" Verification data unavailable; use manual download.":" 缺少校验信息，请手动下载。"));
                case UpdateCheckStatus.UpToDate:return en?"You’re up to date.":"已是最新版本。";
                case UpdateCheckStatus.NoRelease:return en?"No stable release is available yet.":"暂未发布可用的正式版本。";
                case UpdateCheckStatus.Failed:return en?"Could not check for updates. Try again later.":"检查失败，请稍后重试。";
                default:return "";
            }
        }
        private Task<string> SaveUiValues(FormValues values)
        {
            if(values==null)return Task.FromResult("Invalid settings");
            HotkeyBinding binding;string reason;
            if(!HotkeyBinding.TryParse(values.Hotkey,out binding,out reason))return Task.FromResult(reason);
            return SaveSettingsAsync(new SettingsValues{TimeoutMinutes=values.Minutes,Hotkey=binding,HotkeyEdited=values.HotkeyEdited,Language=values.Language,
                Startup=values.Startup,AutomaticUpdateChecks=values.AutomaticUpdates,IdleUpdateDownloads=values.IdleUpdateDownloads,
                PlaybackLimitEnabled=values.LimitEnabled,PlaybackLimitMinutes=values.LimitMinutes,InterfaceTheme=values.InterfaceTheme});
        }
        private void QueueExitPromptHistory()
        {
            if(!_migrationDone || (_noticeAwaitingPresentation && !_setup.IsReady))return;
            bool shown=_setupPrompts.IntroShown;string key=_setupPrompts.LastNoticeKey;
            SerializedSettingsWriter.Default.UpdateAsync(delegate{Settings.Default.SetupIntroShown=shown;Settings.Default.SetupLastNoticeKey=key;})
                .ContinueWith(task=>OledPrototype.Program.Log("exit_prompt_history_failed: "+task.Exception),System.Threading.CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted,TaskScheduler.Default);
        }
        private async void SavePromptHistory()
        {
            if(!_migrationDone || _savingPromptHistory || (_noticeAwaitingPresentation && !_setup.IsReady))return;
            bool shown=_setupPrompts.IntroShown;string key=_setupPrompts.LastNoticeKey;_savingPromptHistory=true;
            try{await SerializedSettingsWriter.Default.UpdateAsync(delegate{Settings.Default.SetupIntroShown=shown;Settings.Default.SetupLastNoticeKey=key;});}
            catch(Exception ex){if(!_historySaveWarning){_historySaveWarning=true;OledPrototype.Program.Log("setup_prompt_history_save_failed: "+ex.Message);}}
            finally{_savingPromptHistory=false;}
            if(!_exiting && (shown!=_setupPrompts.IntroShown || key!=_setupPrompts.LastNoticeKey))SavePromptHistory();
        }
        private void FinishMigration(SettingsMigrationResult migration)
        {
            if(_exiting)return;
            if(!migration.CanFinish){_settingsFailure=migration.Warning;_initialSetupRequested=true;QueueInitialSetup();UpdateMenuState();return;}
            if(migration.NeedsChoice){_migrationChoices=migration.Choices.ToArray();_initialSetupRequested=true;QueueInitialSetup();UpdateMenuState();return;}
            _timeoutMinutes=LoadTimeoutMinutes();_migrationDone=true;
            if(_initialSetupRequested)QueueInitialSetup();_setup.Recheck();UpdateMenuState();
            PollAutomaticUpdates();
        }
    }
}
