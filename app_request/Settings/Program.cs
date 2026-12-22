using System;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using ScreenOffTray.SettingsTransport;

namespace ScreenOffTray.SettingsUi
{
    internal static class Program
    {
        private static Application application;
        private static SettingsClient client;
        private static SettingsWindow window;
        private static ViewState state;
        private static bool saving,closing,closingFromBackend,disconnected,listChanging;
        private static bool ListBusy { get { return !disconnected && (listChanging || (state != null && state.SavingWhitelist)); } }
        private static string language;
        private static bool rendered,presented;
        private static long announcedSceneWarning;
        [STAThread] private static int Main(string[] args)
        {
            bool tray = args.Length == 7 && args[0] == "--tray";
            if (!tray && (args.Length != 5 || args[0] != "--connect")) return 2;
            int x = 0, y = 0;
            if (tray && (!Int32.TryParse(args[5], out x) || !Int32.TryParse(args[6], out y))) return 2;
#if !TEMPLATE_UI
            if (tray) return 2;
#endif
            int parent;long ticks;if(!Int32.TryParse(args[2],out parent) || !Int64.TryParse(args[3],out ticks))return 2;
            BackendLifetime lifetime;
            try{lifetime=new BackendLifetime(parent,ticks);}catch{return 1;}
            language=args[4]=="en"?"en":"zh-CN";
            try {
                if(Environment.GetEnvironmentVariable("SCREENOFF_WPF_SOFTWARE_ONLY")=="1")
                    System.Windows.Media.RenderOptions.ProcessRenderMode=System.Windows.Interop.RenderMode.SoftwareOnly;
                application=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
                client=new SettingsClient(args[1],parent,ticks);
#if TEMPLATE_UI
                if (tray || (!SystemParameters.HighContrast &&
                    Environment.GetEnvironmentVariable("SCREENOFF_WPF_SOFTWARE_ONLY") != "1")) {
                    application.Startup += async delegate {
                        if (!await OpenTemplate(tray, x, y)) {
                            if (tray) application.Shutdown(1);
                            else StartWpf();
                        }
                    };
                    return application.Run();
                }
#endif
                StartWpf();
                return application.Run();
            }catch(Exception ex){if(lifetime.IsAlive && !tray)MessageBox.Show(ex.Message,"ScreenOffTray",MessageBoxButton.OK,MessageBoxImage.Warning);return 1;}
            finally {if(client!=null)client.Dispose();lifetime.Dispose();}
        }
#if TEMPLATE_UI
        private static async System.Threading.Tasks.Task<bool> OpenTemplate(bool tray, int x, int y)
        {
            TemplateWindow surface;
            try { surface = new TemplateWindow(client, tray, x, y); }
            catch (Exception) { return false; }
            surface.Closed += delegate { if (surface.WasPresented) application.Shutdown(); };
            if (!await surface.Open(language)) {
                state = surface.LastState;
                disconnected = surface.IsDisconnected;
                return false;
            }
            if (!application.Dispatcher.HasShutdownStarted) application.MainWindow = surface;
            return true;
        }
#endif
        private static void StartWpf()
        {
            var artwork = SettingsWindow.PreloadArtwork();
            client.Received+=Receive;
            client.Disconnected+=delegate {application.Dispatcher.BeginInvoke(new Action(delegate {disconnected=true;if(window!=null){window.SetDisconnected();window.SetError("连接已断开，请关闭后重新打开设置。 / Connection lost. Close and reopen Settings.");}}));};
            client.StartReceiving();artwork.GetAwaiter().GetResult();Build();
            if (disconnected && window != null) { window.SetDisconnected(); window.SetError("连接已断开，请关闭后重新打开设置。 / Connection lost. Close and reopen Settings."); }
        }
        private static void Receive(Packet packet)
        {
            application.Dispatcher.BeginInvoke(new Action(async delegate {
                if(window==null)return;
                if(packet.Kind=="probeShortcut") {
                    try {
                        await window.Dispatcher.InvokeAsync(delegate { }, DispatcherPriority.ApplicationIdle);
                        if(!disconnected && !closing && window.IsActive && !window.IsCaptureFocused)
                            await client.Command(new Packet {Kind="shortcutOff",ShortcutTicket=packet.ShortcutTicket});
                    } catch (IOException) { } catch (OperationCanceledException) { }
                    return;
                }
                if(packet.Kind=="error"){window.SetError(packet.Error);return;}
                if(packet.Kind=="reconnected"){
                    client.Notify(new Packet{Kind="capture",Flag=window.IsCaptureFocused});
                    announcedSceneWarning=0;AnnounceSetupNotice();return;
                }
                if(packet.Kind=="state"){
                    var previous = state;
                    if(packet.State==null || (previous!=null && packet.State.Version<=previous.Version))return;
                    state=packet.State;
                    if (state.Applied != null && (previous == null || previous.Applied == null))
                        ApplyValues(state.Applied);
                    Present(previous);
                    AnnouncePresented();
                    if(closing && state.CanClose && !ListBusy){window.CloseFromBackend();}
                } else if(packet.Kind=="key")window.ObserveKey(packet.Key,packet.Modifiers,packet.Up);
                else if(packet.Kind=="activate"){if(window.WindowState==WindowState.Minimized)window.WindowState=WindowState.Normal;window.Activate();}
                else if(packet.Kind=="close"){closingFromBackend=true;window.CloseFromBackend();}
            }));
        }
        private static void Build()
        {
            var next=new SettingsWindow(language=="en");rendered=false;window=next;application.MainWindow=next;
            next.SaveRequested+=Save;
            next.AddPathRequested+=Add;
            next.PlaybackPageShown+=PresentPlayback;
            next.RemovePathRequested+=RemovePath;
            next.WhitelistRemoveRequested+=Remove;
            next.RecheckRequested+=delegate {Send("recheck");};
            next.RefreshRequested+=delegate {Send("refresh");};
            next.MigrationRequested+=ChooseMigration;
            next.DisplaySettingsRequested+=delegate {Send("displaySettings");};
            next.PrepareRequested+=delegate {
                if(state!=null && state.ModePreparationId!=0)
                    Send("prepare",new ViewState{ModePreparationId=state.ModePreparationId});
            };
            next.CancelPrepareRequested+=delegate {Send("cancelPrepare");};
            next.UpdateRequested+=UpdateAction;
            next.CancelUpdateRequested+=delegate {Send("cancelUpdate");};
            next.ManualUpdateRequested+=delegate {Send("manualUpdate");};
            next.CaptureChanged+=focus=>client.Notify(new Packet{Kind="capture",Flag=focus});
            next.LanguageRequested+=delegate {
                if(window!=next)return;
                language=next.UiLanguage;
                if(state!=null)Present();
            };
            next.Closing+=Closing;
            next.Closed+=delegate {if(window==next){client.Notify(new Packet{Kind="capture",Flag=false});window=null;application.Shutdown();}};
            next.ContentRendered+=delegate {if(window==next){rendered=true;AnnouncePresented();}};
            next.Activated+=delegate {AnnounceSetupNotice();};
            next.SetupNotice.IsVisibleChanged+=delegate {AnnounceSetupNotice();};
            next.PageScroll.ScrollChanged+=delegate {AnnounceSetupNotice();};
            if(state!=null && state.Applied!=null)ApplyValues(state.Applied);
            if(state!=null)Present();
            else{next.SetBusy(true,true);next.SetStatus(language=="en"?"Loading settings…":"正在读取设置…","",false);}
            next.Show();
        }
        private static void AnnouncePresented()
        {
            if(!presented && rendered && state!=null && window!=null){presented=true;client.Notify(new Packet{Kind="shown"});}
            AnnounceSetupNotice();
        }
        private static void AnnounceSetupNotice()
        {
            var shownWindow=window;
            long warning=state==null?0:state.SceneWarningId;
            if(disconnected || !rendered || shownWindow==null || warning==0 || announcedSceneWarning==warning)return;
            shownWindow.Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(async delegate {
                if(disconnected || window!=shownWindow || state.SceneWarningId!=warning || !shownWindow.IsSetupNoticeVisible || announcedSceneWarning==warning)return;
                announcedSceneWarning=warning;
                try { await client.Command(new Packet{Kind="setupNoticeShown",State=new ViewState{SceneWarningId=warning}}); }
                catch(IOException) { }
                catch(OperationCanceledException) { }
            }));
        }
        private static FormValues Draft()
        {return new FormValues{Minutes=window.Minutes,Hotkey=window.Shortcut,HotkeyEdited=window.ShortcutEdited,Language=window.UiLanguage,Startup=window.Startup,AutomaticUpdates=window.Updates,IdleUpdateDownloads=window.IdleUpdateDownloads,LimitEnabled=window.Cap,LimitMinutes=window.ProtectionMinutes,InterfaceTheme=window.InterfaceTheme};}
        private static void ApplyValues(FormValues values)
        {window.SetValues(values.Minutes,values.Hotkey,values.Language,values.Startup,values.AutomaticUpdates,values.LimitEnabled,values.LimitMinutes,values.InterfaceTheme,values.IdleUpdateDownloads);}
        private static void PresentPlayback()
        {
            if (state == null || !window.IsPlaybackPage) return;
            window.SetPlaybackState(state.PlaybackLimitReached, state.UserPaused);
            window.SetList(state.Whitelist);
            window.SetSources(state.Sources, state.AudioKnown);
        }

        private static void Present(ViewState previous = null)
        {
            bool en=language=="en";
            window.SetEffectiveMinutes(state.Applied == null ? (int?)null : state.Applied.Minutes);
            if (previous == null || previous.StatusEn != state.StatusEn || previous.StatusZh != state.StatusZh ||
                previous.ProtectionEn != state.ProtectionEn || previous.ProtectionZh != state.ProtectionZh ||
                previous.AutoOffBlocked != state.AutoOffBlocked)
                window.SetStatus(en?state.StatusEn:state.StatusZh,en?state.ProtectionEn:state.ProtectionZh,state.AutoOffBlocked);
            PresentPlayback();
            string update = en ? state.UpdateEn : state.UpdateZh;
            if (previous == null || previous.UpdateAvailable != state.UpdateAvailable ||
                previous.UpdatePhase != state.UpdatePhase || previous.UpdateCanDownload != state.UpdateCanDownload ||
                previous.UpdateUpToDate != state.UpdateUpToDate)
                window.SetUpdate(update,state.UpdateAvailable,state.UpdatePhase,state.UpdatePercent,state.UpdateCanDownload,state.UpdateUpToDate);
            else {
                if (update != (en ? previous.UpdateEn : previous.UpdateZh))
                    window.SetUpdateStatus(update,state.UpdateUpToDate);
                if (previous.UpdatePercent != state.UpdatePercent)
                    window.SetUpdateProgress(state.UpdatePercent);
            }
            bool migrationChanged = window.SetMigrationChoices(state.MigrationChoices);
            window.SetListBusy(ListBusy);
            if (previous == null || migrationChanged || previous.Ready != state.Ready || previous.Checking != state.Checking ||
                previous.Preparing != state.Preparing || previous.CanPrepare != state.CanPrepare ||
                previous.DetailEn != state.DetailEn || previous.DetailZh != state.DetailZh ||
                previous.Diagnostics != state.Diagnostics || previous.Settling != state.Settling ||
                previous.CanRecheck != state.CanRecheck)
                window.ShowSetup(state.Ready,state.Checking,state.Preparing,state.CanPrepare,en?state.DetailEn:state.DetailZh,state.Diagnostics,state.Settling,state.CanRecheck);
            if(disconnected)window.SetDisconnected();
            else if (previous == null || previous.Saving != state.Saving || (previous.Applied == null) != (state.Applied == null))
                window.SetBusy(saving || state.Saving || state.Applied==null,state.Applied==null);
        }
        private static async void ChooseMigration(int minutes)
        {
            if(saving || disconnected)return;saving=true;window.SetBusy(true);
            try{var result=await client.Command(new Packet{Kind="migrationChoice",Values=new FormValues{Minutes=minutes}});
                if(window!=null){if(!String.IsNullOrEmpty(result.Error))window.SetError(result.Error);else if(state!=null)ApplyValues(state.Applied);}
            }catch(Exception ex){if(window!=null)window.SetError(ex.Message);}
            finally{saving=false;if(window!=null)Present();}
        }
        private static async void Save()
        {
            if(saving || disconnected || state==null)return;FormValues draft=Draft();saving=true;window.SetBusy(true);
            try {
                var result = await client.Command(new Packet { Kind = "save", Values = draft });
                if (window == null) return;
                if (!String.IsNullOrEmpty(result.Error)) { window.SetError(result.Error); return; }
                var saved = result.Values ?? draft;
                state.Applied = saved;
                ApplyValues(saved);
                window.SetEffectiveMinutes(saved.Minutes);
                window.SetError("");
            }
            catch(Exception ex){if(window!=null)window.SetError(ex.Message);}
            finally{saving=false;if(window!=null){if(disconnected)window.SetDisconnected();else window.SetBusy(state.Saving);}}
        }
        private static async void UpdateAction()
        {
            if(saving || disconnected || state==null)return;
            window.SetError("");
            if(state.UpdatePhase!="ready")
            {
                if(state.UpdateAvailable && !state.UpdateCanDownload)Send("manualUpdate");
                else Send("checkUpdate");
                return;
            }
            var draft=Draft();saving=true;window.SetBusy(true);
            try {var result=await client.Command(new Packet{Kind="applyUpdate",Values=draft});if(window!=null && !String.IsNullOrEmpty(result.Error))window.SetError(result.Error);}
            catch(Exception ex){if(window!=null)window.SetError(ex.Message);}
            finally{saving=false;if(window!=null && state!=null)Present();}
        }
        private static void Add(string path)
        {if(state==null || state.Sources==null || state.Sources.Length==0)return;ChangeList("whitelistAdd",path);}
        private static void Remove()
        {if(state==null || window.SelectedPath==null)return;ChangeList("whitelistRemove",window.SelectedPath);}
        private static void RemovePath(string path)
        {if(state==null || String.IsNullOrEmpty(path))return;ChangeList("whitelistRemove",path);}
        private static async void ChangeList(string kind,string path)
        {
            if(ListBusy || disconnected || closing || saving || state.Saving)return;
            listChanging=true;
            window.SetListBusy(true);
            window.SetError("");
            try {
                var result=await client.Command(new Packet{Kind=kind,Paths=new[]{path}});
                if(window!=null && !String.IsNullOrEmpty(result.Error))window.SetError(result.Error);
            }
            catch(Exception ex){if(window!=null && !disconnected)window.SetError(ex.Message);}
            finally{listChanging=false;if(window!=null)window.SetListBusy(ListBusy);}
        }
        private static async void Send(string kind,ViewState context=null)
        {try{var result=await client.Command(new Packet{Kind=kind,State=context});if(window!=null && !String.IsNullOrEmpty(result.Error))window.SetError(result.Error);}catch(Exception ex){if(window!=null)window.SetError(ex.Message);}}
        private static void Closing(object sender,CancelEventArgs args)
        {
            if(sender!=window || closingFromBackend || disconnected)return;
            if(saving || ListBusy){args.Cancel=true;return;}
            if(state!=null && state.UpdatePhase=="applying"){args.Cancel=true;return;}
            if(state!=null && !state.CanClose){args.Cancel=true;if(!closing){closing=true;Send("cancelPrepare");}window.SetError("正在安全结束准备，请稍候。 / Finishing preparation safely.");}
        }
    }
}
