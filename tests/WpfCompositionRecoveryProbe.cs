using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using ScreenOffTray;
using ScreenOffTray.SettingsTransport;

namespace OledPrototype
{
    internal static class Program
    {
        internal static void Log(string value) { }
    }
}

internal static class WpfCompositionRecoveryProbe
{
    private static Form pump;
    private static SettingsPipeHost host;
    private static string output;
    private static bool started;
    private static long version;

    [STAThread]
    private static int Main(string[] args)
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        if (args.Length != 2) return 2;
        string executable = Path.GetFullPath(args[0]);
        output = Path.GetFullPath(args[1]);
        if (Path.GetFileName(executable) != "ScreenOffTray.Settings.exe") return 3;
        if (!File.Exists(executable)) return 4;
        if (Directory.Exists(output) && Directory.GetFileSystemEntries(output).Length != 0) return 5;
        Directory.CreateDirectory(output);

        Application.EnableVisualStyles();
        pump = new Form { ShowInTaskbar = false, Opacity = 0, Size = new Size(1, 1) };
        pump.Shown += delegate { Start(executable); };
        Application.Run(pump);
        return Environment.ExitCode;
    }

    private static void Start(string executable)
    {
        try
        {
            SettingsPipeHost current = null;
            current = new SettingsPipeHost(
                action => pump.BeginInvoke(action),
                delegate(Packet request, Action<Packet> complete)
                {
                    complete(new Packet());
                },
                delegate { Showed(current); },
                delegate { pump.BeginInvoke(new Action(() => pump.Close())); },
                value => File.AppendAllText(Path.Combine(output, "pipe.log"), value + Environment.NewLine));
            host = current;
            host.Start(executable, "zh-CN");
            host.Publish(State());
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private static void Showed(SettingsPipeHost shownHost)
    {
        if (started || !Object.ReferenceEquals(host, shownHost)) return;
        started = true;
        var worker = new Thread(delegate() { Probe(); });
        worker.IsBackground = true;
        worker.Start();
    }

    private static void Probe()
    {
        try
        {
            Thread.Sleep(1200);
            int processId = ChildId();
            IntPtr window = WaitForWindow(processId, 5000);
            if (window == IntPtr.Zero) throw new TimeoutException("Product settings HWND was not found");

            // Keep only the isolated fixture above unrelated windows so desktop
            // sampling cannot accidentally measure another app covering it.
            if (!SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, 0x13))
                throw new InvalidOperationException("Could not expose the isolated settings window");
            int before = WaitForBrand(window, "before.png");
            host.Send(new Packet { Kind = "displayReturned" });
            // Wait for the new compositor surface to produce the brand icon again.
            Thread.Sleep(1200);
            int resume = WaitForBrand(window, "after-simulated-wake.png");

            bool sameHwnd = IsWindow(window);
            bool passed = sameHwnd && before >= 8 && resume >= 8;
            File.WriteAllText(Path.Combine(output, "results.txt"),
                "BeforeBrandPixels=" + before + Environment.NewLine +
                "AfterResumeBrandPixels=" + resume + Environment.NewLine +
                "SameHWND=" + sameHwnd + Environment.NewLine +
                "Passed=" + passed + Environment.NewLine +
                "Scope=WebView settings HWND and desktop pixels; simulated backend displayReturned packet; no display-off, install or settings write" +
                Environment.NewLine);
            Environment.ExitCode = passed ? 0 : 1;
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
        finally
        {
            try { host.Close(); } catch { }
            try { pump.BeginInvoke(new Action(() => pump.Close())); } catch { }
        }
    }

    private static int ChildId()
    {
        var field = typeof(SettingsPipeHost).GetField("childId",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return (int)field.GetValue(host);
    }

    private static IntPtr WaitForWindow(int processId, int timeout)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows(delegate(IntPtr window, IntPtr ignored)
            {
                uint owner;
                GetWindowThreadProcessId(window, out owner);
                if (owner == (uint)processId && IsWindowVisible(window))
                {
                    var title = new StringBuilder(64);
                    GetWindowText(window, title, title.Capacity);
                    if (title.ToString() != "ScreenOffTray") return true;
                    found = window;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            if (found != IntPtr.Zero) return found;
            Thread.Sleep(100);
        } while (clock.ElapsedMilliseconds < timeout);
        return IntPtr.Zero;
    }

    private static int WaitForBrand(IntPtr window, string file)
    {
        var deadline = Stopwatch.StartNew();
        int pixels;
        do {
            pixels = Sample(window, deadline.ElapsedMilliseconds >= 5000, file);
            if (pixels >= 8) break;
            Thread.Sleep(120);
        } while (deadline.ElapsedMilliseconds < 5250);
        return pixels;
    }

    private static int Sample(IntPtr handle, bool saveEvenIfBlank, string file)
    {
        Rect bounds;
        if (!GetWindowRect(handle, out bounds)) throw new InvalidOperationException("GetWindowRect failed");
        using (var bitmap = new Bitmap(bounds.Right - bounds.Left, bounds.Bottom - bounds.Top))
        {
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bitmap.Size);
            int count = 0;
            for (int y = 10; y < bitmap.Height / 6; y += 3)
                for (int x = 10; x < bitmap.Width / 7; x += 3)
                {
                    Color color = bitmap.GetPixel(x, y);
                    if (color.B - color.R > 35 && color.B - color.G > 12)
                        count++;
                }
            if (count >= 8 || saveEvenIfBlank)
                bitmap.Save(Path.Combine(output, file), System.Drawing.Imaging.ImageFormat.Png);
            return count;
        }
    }

    private static ViewState State()
    {
        return new ViewState
        {
            Version = ++version,
            Ready = true,
            CanRecheck = true,
            CanClose = true,
            AudioKnown = true,
            StatusZh = "显示已就绪",
            StatusEn = "Display ready",
            Applied = new FormValues
            {
                Minutes = 3,
                Hotkey = "Ctrl+Alt+F10",
                Language = "zh-CN",
                Startup = true,
                AutomaticUpdates = true,
                LimitEnabled = true,
                LimitMinutes = 60,
                InterfaceTheme = "light-solid"
            },
            Whitelist = new[] { @"C:\Fixture\Microsoft Edge.exe", @"C:\Fixture\VLC.exe" },
            Sources = new[]
            {
                new PlayingSource { Name = "Spotify", Path = @"C:\Fixture\Spotify.exe" }
            }
        };
    }

    private static void Fail(Exception ex)
    {
        File.WriteAllText(Path.Combine(output, "failure.txt"), ex.ToString());
        Environment.ExitCode = 1;
        try { if (host != null) host.Close(); } catch { }
        try { pump.BeginInvoke(new Action(() => pump.Close())); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}
