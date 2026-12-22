using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using ScreenOffTray.SettingsTransport;

namespace ScreenOffTray
{
    // Local, per-launch channel. All callbacks only dispatch to the controller;
    // no stream wait or serialization is performed on its input thread.
    internal sealed class SettingsPipeHost : IDisposable
    {
        private readonly object sync=new object();
        private readonly Queue<Packet> replies=new Queue<Packet>();
        private readonly AutoResetEvent signal=new AutoResetEvent(false);
        private readonly Action<Action> post;
        private readonly Action<Packet,Action<Packet>> command;
        private readonly Action shown,exited;
        private readonly Action<string> log;
        private readonly string pipeName="ScreenOffTray.Settings."+Guid.NewGuid().ToString("N");
        private readonly Dictionary<long,Packet> outcomes=new Dictionary<long,Packet>();
        private readonly Queue<long> completed=new Queue<long>();
        private NamedPipeServerStream pipe;
        private Process child;
        private int childId;
        private IntPtr trayWindow;
        private long nextShortcutTicket, pendingShortcutTicket, shortcutDeadline;
        private uint shortcutPress;
        private Packet latest;
        private ViewState lastState;
        private bool disposed,connected,writerStarted,childExited,writerExited;
        private volatile bool captureFocused;
        private int inFlight;
        private long lastRequest;
        internal bool CaptureFocused {get{return captureFocused;} private set{captureFocused=value;}}
        internal bool IsAlive {get {lock(sync){try{return child!=null && !childExited && !child.HasExited;}catch{return child!=null && !childExited;}}}}
        internal SettingsPipeHost(Action<Action> post,Action<Packet,Action<Packet>> command,Action shown,Action exited,Action<string> log=null)
        {this.post=post;this.command=command;this.shown=shown;this.exited=exited;this.log=log??OledPrototype.Program.Log;}
        internal void Start(string executable,string language) { Start(executable, language, null, null); }
        internal void StartTray(string executable, string language, int x, int y) { Start(executable, language, x, y); }
        private void Start(string executable, string language, int? x, int? y)
        {
            pipe=CreatePipe();
            try {
                using(var parent=Process.GetCurrentProcess()) {
                    string arguments = (x.HasValue ? "--tray " : "--connect ") + pipeName + " " + parent.Id + " " +
                        parent.StartTime.ToUniversalTime().Ticks + " " + (language == "en" ? "en" : "zh-CN");
                    if (x.HasValue) arguments += String.Format(System.Globalization.CultureInfo.InvariantCulture, " {0} {1}", x.Value, y.Value);
                    var info=new ProcessStartInfo(executable,arguments){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(executable)};
                    child=Process.Start(info);if(child==null)throw new InvalidOperationException("Settings process did not start");
                    childId = child.Id;
                    if (x.HasValue) AllowSetForegroundWindow(childId);
                }
                new Thread(Read){IsBackground=true,Name="ScreenOffTray.UiPipeRead"}.Start();
                new Thread(Write){IsBackground=true,Name="ScreenOffTray.UiPipeWrite"}.Start();writerStarted=true;
                new Thread(ObserveChildExit){IsBackground=true,Name="ScreenOffTray.UiLifetime"}.Start();
            }catch{Dispose();throw;}
        }
        private NamedPipeServerStream CreatePipe()
        {
            var security=new PipeSecurity();var owner=WindowsIdentity.GetCurrent().User;
            security.SetAccessRuleProtection(true,false);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),PipeAccessRights.FullControl,AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(owner,PipeAccessRights.FullControl,AccessControlType.Allow));
            return new NamedPipeServerStream(pipeName,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous,4096,4096,security);
        }
        private void ObserveChildExit()
        {
            bool confirmed=false;
            try{child.WaitForExit();confirmed=true;}catch(Exception ex){TryLog("settings_wait_failed: "+ex.GetType().Name);try{confirmed=child.HasExited;}catch{}}
            if(!confirmed)return;
            bool notify;lock(sync){childExited=true;CaptureFocused=false;notify=!disposed;}
            try{child.Dispose();}catch(Exception ex){TryLog("settings_process_release_failed: "+ex.GetType().Name);}
            // Dispose detaches notifications. A callback already selected before
            // disposal still cannot escape a concurrently closed dispatcher.
            if(notify)try{post(exited);}catch(Exception ex){TryLog("settings_exit_dispatch_failed: "+ex.GetType().Name);}
        }
        internal bool Publish(ViewState state, bool skipUnchanged = false)
        {
            lock (sync) {
                if (disposed) return false;
                // The controller publishes complete, independent snapshots. Keep the
                // newest version for a fresh handshake even when no repaint is needed.
                bool skip = skipUnchanged && SameSettings(lastState, state);
                lastState = state;
                if (skip) return false;
                latest = new Packet { Kind = "state", State = state };
                signal.Set();
                return true;
            }
        }

        // Compare before waking the writer or serializing JSON. Version orders
        // deliveries only. Tray windows and explicit replays always get a full frame.
        internal static bool SameSettings(ViewState a, ViewState b)
        {
            return a != null && b != null && a.Tray == null && b.Tray == null &&
                a.StatusZh == b.StatusZh && a.StatusEn == b.StatusEn && a.Ready == b.Ready &&
                a.Checking == b.Checking && a.Settling == b.Settling && a.SceneWarningId == b.SceneWarningId &&
                a.Preparing == b.Preparing && a.CanPrepare == b.CanPrepare && a.ModePreparationId == b.ModePreparationId &&
                a.CanRecheck == b.CanRecheck && a.CanClose == b.CanClose &&
                a.Saving == b.Saving && a.SavingWhitelist == b.SavingWhitelist &&
                a.AudioKnown == b.AudioKnown && a.PlaybackLimitReached == b.PlaybackLimitReached &&
                a.UserPaused == b.UserPaused && a.AutoOffBlocked == b.AutoOffBlocked &&
                a.DetailZh == b.DetailZh && a.DetailEn == b.DetailEn && a.Diagnostics == b.Diagnostics &&
                a.ProtectionZh == b.ProtectionZh && a.ProtectionEn == b.ProtectionEn &&
                a.UpdateZh == b.UpdateZh && a.UpdateEn == b.UpdateEn && a.UpdateUpToDate == b.UpdateUpToDate &&
                a.UpdateAvailable == b.UpdateAvailable && a.UpdateCanDownload == b.UpdateCanDownload &&
                a.UpdatePhase == b.UpdatePhase && a.UpdatePercent == b.UpdatePercent &&
                SameForm(a.Applied, b.Applied) && SameItems(a.MigrationChoices, b.MigrationChoices) &&
                SameItems(a.Whitelist, b.Whitelist) && SameSources(a.Sources, b.Sources);
        }

        private static bool SameForm(FormValues a, FormValues b)
        {
            return a == b || (a != null && b != null && a.Minutes == b.Minutes && a.Hotkey == b.Hotkey &&
                a.HotkeyEdited == b.HotkeyEdited && a.Language == b.Language && a.Startup == b.Startup &&
                a.AutomaticUpdates == b.AutomaticUpdates && a.IdleUpdateDownloads == b.IdleUpdateDownloads &&
                a.LimitEnabled == b.LimitEnabled && a.LimitMinutes == b.LimitMinutes && a.InterfaceTheme == b.InterfaceTheme);
        }

        private static bool SameItems<T>(T[] a, T[] b)
        {
            if (a == b) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (!EqualityComparer<T>.Default.Equals(a[i], b[i])) return false;
            return true;
        }

        private static bool SameSources(PlayingSource[] a, PlayingSource[] b)
        {
            if (a == b) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) {
                var x = a[i]; var y = b[i];
                if (x == y) continue;
                if (x == null || y == null || x.Path != y.Path || x.Name != y.Name ||
                    x.Whitelisted != y.Whitelisted || x.Protected != y.Protected ||
                    x.PlaybackUnconfirmed != y.PlaybackUnconfirmed) return false;
            }
            return true;
        }
        internal void Send(Packet packet)
        {lock(sync){if(disposed)return;if(replies.Count>=64){BreakConnection();return;}replies.Enqueue(packet);signal.Set();}}
        internal void Activate(){Send(new Packet{Kind="activate"});}
        internal void Close(){Send(new Packet{Kind="close"});}
        internal bool RegisterTrayWindow(long handle)
        {
            if (handle == 0 || trayWindow != IntPtr.Zero) return false;
            IntPtr window = new IntPtr(handle);
            uint owner;
            GetWindowThreadProcessId(window, out owner);
            if (childId == 0 || owner != (uint)childId) return false;
            trayWindow = window;
            return true;
        }
        internal bool IsOutsideTray(int x, int y)
        {
            if (trayWindow == IntPtr.Zero) return true;
            int cloaked;
            if (DwmGetWindowAttribute(trayWindow, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            Rect bounds;
            // Extended frame bounds share the mouse hook's physical screen coordinates.
            if (DwmGetWindowAttribute(trayWindow, 9, out bounds, Marshal.SizeOf(typeof(Rect))) != 0) return false;
            if (x < bounds.Left || x >= bounds.Right || y < bounds.Top || y >= bounds.Bottom) return true;

            // Older Windows uses an explicit rounded region, which can exclude the corners of the bounds.
            IntPtr region = CreateRectRgn(0, 0, 0, 0);
            if (region == IntPtr.Zero) return false;
            try {
                if (GetWindowRgn(trayWindow, region) == 0) return false;
                IntPtr previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-3)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE
                if (previousDpi == IntPtr.Zero) return false;
                try {
                    Rect wholeWindow;
                    return GetWindowRect(trayWindow, out wholeWindow) && !PtInRegion(region, x - wholeWindow.Left, y - wholeWindow.Top);
                } finally { SetThreadDpiAwarenessContext(previousDpi); }
            } finally { DeleteObject(region); }
        }
        internal void ForwardKey(int key,uint modifiers,bool up)
        {
            if(!CaptureFocused || !OwnsForeground())return;
            Send(new Packet{Kind="key",Key=key,Modifiers=modifiers,Up=up});
        }
        internal bool OwnsForeground()
        {uint pid;GetWindowThreadProcessId(GetForegroundWindow(),out pid);return childId!=0 && pid==(uint)childId;}
        internal void ProbeShortcut(uint press)
        {
            lock (sync) {
                if (disposed || !connected || !OwnsForeground()) return;
                pendingShortcutTicket = ++nextShortcutTicket;
                shortcutPress = press;
                shortcutDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                Send(new Packet { Kind = "probeShortcut", ShortcutTicket = pendingShortcutTicket });
            }
        }
        internal bool AcceptShortcut(long ticket, uint press)
        {
            lock (sync) {
                if (disposed || !connected || ticket == 0 || ticket != pendingShortcutTicket) return false;
                pendingShortcutTicket = 0;
                return press == shortcutPress && Stopwatch.GetTimestamp() <= shortcutDeadline && OwnsForeground();
            }
        }
        private void Read()
        {
            // At most one reconnect, on this same read thread. A write operation
            // survives transport loss; the peer may query its existing ID only.
            for(int connection=0;connection<2;connection++) {
                NamedPipeServerStream current;lock(sync){if(disposed)return;current=pipe;}
                try {
                    current.WaitForConnection();uint pid;
                    if(!GetNamedPipeClientProcessId(current.SafePipeHandle.DangerousGetHandle(),out pid) || child==null || pid!=(uint)child.Id || child.HasExited)
                        throw new IOException("Settings client identity mismatch");
                    Packet hello=Frames.Read(current);if(hello.Kind!="hello")throw new IOException("Expected settings handshake");
                    lock(sync){if(disposed)return;connected=true;if(lastState!=null)latest=new Packet{Kind="state",State=lastState};signal.Set();}
                    for(;;) {
                        Packet packet=Frames.Read(current);
                        if(packet.Kind=="shown"){post(shown);continue;}
                        if(packet.Kind=="capture"){CaptureFocused=packet.Flag;continue;}
                        if(packet.RequestId<=0)throw new InvalidDataException("Settings command requires an ID");
                        bool dispatch=false;Packet previous;
                        lock(sync) {
                            if(outcomes.TryGetValue(packet.RequestId,out previous)){ }
                            else if(packet.Kind=="queryResult")previous=new Packet{Kind="result",RequestId=packet.RequestId,Error="No retained result. No write was resubmitted; read current state."};
                            else if(packet.RequestId<=lastRequest)previous=new Packet{Kind="result",RequestId=packet.RequestId,Error="Result expired; read current state before retrying."};
                            else {
                                lastRequest=packet.RequestId;
                                if(inFlight>=32)previous=new Packet{Kind="result",RequestId=packet.RequestId,Error="Settings command queue is busy."};
                                else {inFlight++;outcomes.Add(packet.RequestId,null);previous=null;dispatch=true;}
                            }
                        }
                        if(!dispatch){Send(previous??new Packet{Kind="pending",RequestId=packet.RequestId});continue;}
                        int completedOnce=0;
                        Action<Packet> finish=delegate(Packet result) {
                            if(Interlocked.Exchange(ref completedOnce,1)!=0)return;
                            result=result??new Packet{Error="No operation result"};result.RequestId=packet.RequestId;result.Kind="result";
                            lock(sync){inFlight--;outcomes[packet.RequestId]=result;completed.Enqueue(packet.RequestId);while(completed.Count>128)outcomes.Remove(completed.Dequeue());}
                            Send(result);
                        };
                        try{post(delegate {try{command(packet,finish);}catch(Exception ex){finish(new Packet{Error=ex.Message});}});}
                        catch(Exception ex){finish(new Packet{Error=ex.Message});}
                    }
                }catch(Exception ex){TryLog("settings_pipe_closed: "+ex.GetType().Name);lock(sync){BreakConnection(current);}}
                try{lock(sync){if(disposed || childExited || connection!=0)return;pipe=CreatePipe();}}catch(Exception ex){TryLog("settings_pipe_reopen_failed: "+ex.GetType().Name);return;}
            }
        }
        private void Write()
        {
            try {
                for(;;) {
                    signal.WaitOne();
                    for(;;) {
                        Packet packet;NamedPipeServerStream current;
                        lock(sync){if(disposed)return;if(!connected)break;current=pipe;if(latest!=null){packet=latest;latest=null;}else packet=replies.Count!=0?replies.Dequeue():null;if(packet==null)break;}
                        try{Frames.Write(current,packet);}
                        catch(InvalidDataException){Frames.Write(current,new Packet{Kind="error",Code="message_too_large",Error="Settings message exceeds the 4 MiB limit."});}
                        catch(Exception ex){TryLog("settings_pipe_write_failed: "+ex.GetType().Name);lock(sync){BreakConnection(current);}break;}
                    }
                }
            }catch(Exception ex){TryLog("settings_pipe_writer_stopped: "+ex.GetType().Name);}
            finally{lock(sync){writerExited=true;if(disposed)signal.Dispose();}}
        }
        private void TryLog(string value){try{log(value);}catch{}}
        private void BreakConnection(){BreakConnection(pipe);}
        private void BreakConnection(NamedPipeServerStream expected){if(!Object.ReferenceEquals(pipe,expected))return;connected=false;CaptureFocused=false;pendingShortcutTicket=0;replies.Clear();try{if(expected!=null)expected.Dispose();}catch{}}
        public void Dispose()
        {
            lock(sync){if(disposed)return;disposed=true;BreakConnection();if(writerStarted && !writerExited)signal.Set();else signal.Dispose();replies.Clear();latest=null;lastState=null;}
            // The wait threads own no UI or recovery state; closing the pipe ends
            // stream waits. Process lifetime is observed, never killed here.
        }
        [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect bounds, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect bounds);
        [DllImport("user32.dll")] private static extern int GetWindowRgn(IntPtr window, IntPtr region);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")] private static extern bool PtInRegion(IntPtr region, int x, int y);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr region);
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("kernel32.dll",SetLastError=true)] private static extern bool GetNamedPipeClientProcessId(IntPtr pipe,out uint pid);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window,out uint pid);
    }
}
