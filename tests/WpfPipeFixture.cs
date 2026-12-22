using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ScreenOffTray;
using ScreenOffTray.SettingsTransport;

namespace OledPrototype {internal static class Program {internal static void Log(string text){throw new Exception("Fixture must inject its logger");}}}
internal static class WpfPipeFixture
{
    private static string output;
    private static int failed;
    private const long ModePreparationId = 41;
    private static bool PrepareFixture { get { return Environment.GetEnvironmentVariable("SCREENOFF_PREPARE_FIXTURE")=="1"; } }
    [STAThread] private static int Main(string[] args)
    {
        if(args.Length==5 && args[0]=="--connect")return Peer(args);
        if(args.Length!=4)return 2;output=Path.GetFullPath(args[0]);
        try {
            var commands=new BlockingCollection<Action>();var owner=new Thread(delegate(){foreach(var command in commands.GetConsumingEnumerable())command();}){IsBackground=true};owner.Start();
            string external=Environment.GetEnvironmentVariable("SCREENOFF_UI_BENCH_BINARY");
            bool update=Environment.GetEnvironmentVariable("SCREENOFF_UPDATE_FIXTURE")=="1";
            int saved=0,shown=0,downloads=0,cancels=0,updates=0,prepares=0;Environment.SetEnvironmentVariable("SCREENOFF_WPF_FIXTURE_OUTPUT",output);var clock=Stopwatch.StartNew();
            using(var ended=new ManualResetEvent(false)) {
                SettingsPipeHost host=null;
                string playingPath=Environment.GetFolderPath(Environment.SpecialFolder.System)+@"\notepad.exe";
                var state=new ViewState{Version=1,Ready=true,CanClose=true,AudioKnown=true,StatusZh="✓ 显示已就绪",StatusEn="✓ Display ready",
                    Whitelist=Enumerable.Range(0,10).Select(x=>@"C:\Fixture\app"+x+".exe").ToArray(),
                    Sources=new[]{new PlayingSource{Path=playingPath,Name="Fixture icon reader",Whitelisted=false,Protected=false}},
                    Applied=new FormValues{Minutes=3,Hotkey="Ctrl+Alt+F10",Language=args[1]=="en"?"en":"zh-CN",AutomaticUpdates=true,LimitEnabled=true,LimitMinutes=60,InterfaceTheme="system"}};
                using(host=new SettingsPipeHost(a=>commands.Add(a),delegate(Packet packet,Action<Packet> result){
                    if(PrepareFixture) {
                        if(packet.Kind=="prepare" && packet.State!=null && packet.State.ModePreparationId==ModePreparationId) prepares++;
                        else failed=1;
                        result(new Packet());
                        System.Threading.Tasks.Task.Delay(150).ContinueWith(_=>host.Close());
                        return;
                    }
                    if(update) {
                        if(packet.Kind=="checkUpdate") {
                            downloads++;
                            if (downloads==1) {
                                state.UpdatePhase="downloading";state.UpdatePercent=42;
                                state.UpdateZh="正在下载安装包… 42%";state.UpdateEn="Downloading installer… 42%";
                            } else {
                                state.UpdatePhase="ready";state.UpdatePercent=100;
                                state.UpdateZh="安装包已校验。保存设置并重启以更新。";state.UpdateEn="Installer verified. Save and restart to update.";
                            }
                        }
                        else if(packet.Kind=="cancelUpdate") {
                            cancels++;state.UpdatePhase="cancelled";
                            state.UpdateZh="下载已取消，可重新下载。";state.UpdateEn="Download cancelled. You can retry.";
                        }
                        else if(packet.Kind=="applyUpdate") {
                            updates++;if(packet.Values.Minutes!=4 || packet.Values.LimitMinutes!=87 || packet.Values.InterfaceTheme!="system")failed=1;
                            state.UpdatePhase="applying";state.Saving=true;state.CanClose=false;
                            state.UpdateZh="正在保存设置并准备安全重启…";state.UpdateEn="Saving settings and preparing a safe restart…";
                            System.Threading.Tasks.Task.Delay(300).ContinueWith(_=>host.Close());
                        }else failed=1;
                        state.Version++;host.Publish(state);result(new Packet());return;
                    }
                    if(packet.Kind=="save") {
                        if(packet.Values.Minutes!=4 || packet.Values.LimitMinutes!=87 || packet.Values.InterfaceTheme!="dark-solid")failed=1;
                        saved++;state.Applied=packet.Values;state.Applied.Minutes=6;state.Version++;host.Publish(state);result(new Packet{Values=state.Applied});
                    }else result(new Packet{Error="Unexpected fixture command"});
                },delegate{Interlocked.Increment(ref shown);File.WriteAllText(Path.Combine(output,"ready-ms.txt"),clock.Elapsed.TotalMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture));if(!String.IsNullOrEmpty(external))System.Threading.Tasks.Task.Delay(250).ContinueWith(_=>host.Close());},()=>ended.Set(),delegate{})) {
                    if(update){state.UpdateAvailable=true;state.UpdateCanDownload=true;state.UpdateZh="发现新版本，准备下载";state.UpdateEn="New release available";}
                    if(PrepareFixture){
                        state.Ready=false;state.CanPrepare=true;state.CanRecheck=true;state.ModePreparationId=ModePreparationId;
                        state.StatusZh="关屏未启用";state.StatusEn="Screen-off is paused";
                        state.DetailZh="虚拟屏缺少 2880 × 1800。";state.DetailEn="The virtual display is missing 2880 × 1800.";
                    }
                    host.Start(String.IsNullOrEmpty(external)?typeof(WpfPipeFixture).Assembly.Location:external,args[1]);host.Publish(state);
                    if(!ended.WaitOne(12000))throw new Exception("UI fixture did not exit normally");
                    int expectedSaves=!update && !PrepareFixture && String.IsNullOrEmpty(external)?1:0;
                    if(expectedSaves==1 && !File.Exists(Path.Combine(output,"save-stayed-open.txt")))throw new Exception("Save did not leave an editable window open");
                    if(saved!=expectedSaves || shown!=1 || failed!=0 || (update && (downloads!=2 || cancels!=1 || updates!=1)) ||
                        (PrepareFixture && prepares!=1))throw new Exception("Unexpected saves/shown/result/update/prepare commands: "+saved+"/"+shown+"/"+failed+"/"+downloads+"/"+cancels+"/"+updates+"/"+prepares);
                }
            }
            commands.CompleteAdding();owner.Join(1000);commands.Dispose();
            string scenario=PrepareFixture?"clicking Prepare sends the displayed probe ID":update?"download/cancel/retry/save-draft-and-apply command exchange":"successful save leaves the window open and clears the draft";
            File.WriteAllText(Path.Combine(output,"fixture-result.txt"),"PASS real UI Program, fake owner and ten-entry state; "+scenario+"; private non-input desktop; no product Main, hooks, display, installer or formal writes");return 0;
        }catch(Exception ex){File.WriteAllText(Path.Combine(output,"failure.txt"),ex.ToString());return 1;}
    }
    private static int Peer(string[] args)
    {
        // Never create a window until this inherited private desktop is verified.
        string desktop=DesktopName();if(!desktop.StartsWith("ScreenOffMemory-",StringComparison.Ordinal))return 9;
        ThreadPool.QueueUserWorkItem(delegate {
            var until=Stopwatch.StartNew();while(Application.Current==null && until.ElapsedMilliseconds<5000)Thread.Sleep(10);
            var app=Application.Current;if(app==null)return;
            app.Dispatcher.BeginInvoke(new Action(delegate {
                var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(20)};int attempts=0,updateStep=0;
                timer.Tick+=delegate {
                    var type=typeof(ScreenOffTray.SettingsUi.Program);var flags=BindingFlags.NonPublic|BindingFlags.Static;
                    var state=type.GetField("state",flags).GetValue(null) as ViewState;
                    var window=app.MainWindow as ScreenOffTray.SettingsUi.SettingsWindow;
                    if(state==null || window==null){if(attempts++>200){timer.Stop();app.Shutdown(8);}return;}
                    try {
                        if (!PrepareFixture && Environment.GetEnvironmentVariable("SCREENOFF_UPDATE_FIXTURE") != "1" && updateStep == 1) {
                            if (window.HasUnsavedChanges) {
                                if (attempts++ > 200) throw new Exception("Saved draft did not become clean");
                                return;
                            }
                            if (!window.IsVisible || window.Minutes != 6) throw new Exception("Saved window or backend-confirmed value was lost");
                            File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("SCREENOFF_WPF_FIXTURE_OUTPUT"),"save-stayed-open.txt"),"PASS save cleared draft and kept the real Settings window open");
                            timer.Stop();
                            window.Close();
                            return;
                        }
                        if(PrepareFixture) {
                            timer.Stop();
                            Click(window,"NoticeAction");
                            return;
                        }
                        if(Environment.GetEnvironmentVariable("SCREENOFF_UPDATE_FIXTURE")=="1") {
                            if(updateStep==0) {window.SetValues(4,"Ctrl+Alt+F10",state.Applied.Language,false,true,true,87,"system");ShowPage(window,"about");updateStep++;Click(window,"UpdateButton");}
                            else if(updateStep==1 && state.UpdatePhase=="downloading") {Capture((FrameworkElement)window.Content,"update-downloading.png");updateStep++;Click(window,"CancelUpdateButton");}
                            else if(updateStep==2 && state.UpdatePhase=="cancelled") {updateStep++;Click(window,"UpdateButton");}
                            else if(updateStep==3 && state.UpdatePhase=="ready") {Capture((FrameworkElement)window.Content,"update-ready.png");updateStep++;Click(window,"UpdateButton");timer.Stop();}
                            else if(attempts++>300)throw new Exception("Update UI fixture stalled at "+updateStep);
                            return;
                        }
                        var icons=window.GetType().GetField("icons",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(window) as ScreenOffTray.SettingsUi.ApplicationIcons;
                        // Real local icon extraction runs through the production cache;
                        // the executable identity and all player/settings data are fake.
                        var image=icons.Read(Environment.GetFolderPath(Environment.SpecialFolder.System)+@"\notepad.exe");
                        if(image==null){if(attempts++>250)throw new Exception("Real icon load timeout");return;}
                        if(!image.IsFrozen)throw new Exception("UI icon must be frozen");
                        File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("SCREENOFF_WPF_FIXTURE_OUTPUT"),"icon-result.txt"),"PASS actual local notepad executable icon loaded and frozen");timer.Stop();
                        var content=(FrameworkElement)window.Content;
                        window.SetValues(4,"Ctrl+Alt+F10",state.Applied.Language,false,true,true,87,"light");Capture(content,"settings-light.png");
                        ShowPage(window,"playback");Capture(content,"settings-playback.png");
                        ShowPage(window,"about");Capture(content,"settings-about.png");
                        ShowPage(window,"general");
                        window.SetValues(4,"Ctrl+Alt+F10",state.Applied.Language,false,true,true,87,"dark");
                        if(window.InterfaceTheme!="dark")throw new Exception("Dark appearance was not applied");
                        Capture(content,"settings-dark.png");
                        window.SetValues(4,"Ctrl+Alt+F10",state.Applied.Language,false,true,true,87,"dark-solid");
                        if(window.InterfaceTheme!="dark-solid")throw new Exception("Solid appearance did not survive draft update");
                        Capture(content,"settings-dark-solid.png");
                        window.SetValues(3,"Ctrl+Alt+F10",state.Applied.Language,false,true,true,87,"dark-solid");
                        ((TextBox)window.FindName("MinutesInput")).Text = "4";
                        if (!window.HasUnsavedChanges) throw new Exception("Test edit did not set the draft");
                        updateStep = 1;
                        attempts = 0;
                        type.GetMethod("Save",flags).Invoke(null,null);
                        timer.Start();
                    }catch(Exception ex){timer.Stop();File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("SCREENOFF_WPF_FIXTURE_OUTPUT"),"peer-failure.txt"),ex.ToString());app.Shutdown(7);}
                };timer.Start();
            }),DispatcherPriority.Background);
        });
        var main=typeof(ScreenOffTray.SettingsUi.Program).GetMethod("Main",BindingFlags.NonPublic|BindingFlags.Static);
        return (int)main.Invoke(null,new object[]{args});
    }
    private static string DesktopName()
    {var name=new StringBuilder(256);int needed;if(!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()),2,name,name.Capacity*2,out needed))throw new System.ComponentModel.Win32Exception();return name.ToString();}
    private static void ShowPage(ScreenOffTray.SettingsUi.SettingsWindow window,string page){window.GetType().GetMethod("ShowPage",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(window,new object[]{page});}
    private static void Click(Window window,string name){((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}
    private static void Capture(FrameworkElement content,string name)
    {
        var frame=new DispatcherFrame();
        content.Dispatcher.BeginInvoke(new Action(delegate {
            var target=PresentationSource.FromVisual(content).CompositionTarget;double scale=target.TransformToDevice.M11;
            var rendered=new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth*scale),(int)Math.Ceiling(content.ActualHeight*scale),96*scale,96*scale,System.Windows.Media.PixelFormats.Pbgra32);rendered.Render(content);
            var png=new System.Windows.Media.Imaging.PngBitmapEncoder();png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rendered));using(var file=File.Create(Path.Combine(Environment.GetEnvironmentVariable("SCREENOFF_WPF_FIXTURE_OUTPUT"),name)))png.Save(file);
            frame.Continue=false;
        }),DispatcherPriority.ApplicationIdle);
        Dispatcher.PushFrame(frame);
    }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint id);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern bool GetUserObjectInformation(IntPtr handle,int index,StringBuilder value,int length,out int needed);
}
