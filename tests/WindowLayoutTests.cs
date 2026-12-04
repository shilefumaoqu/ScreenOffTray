using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using OledPrototype;

internal static class WindowLayoutTests
{
    private const uint NoZOrder = 0x0004;
    private const uint NoActivate = 0x0010;
    private static string output;
    private static int assertions;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 4) return 2;
        output = Path.GetFullPath(args[0]);
        try {
            AssertPrivateDesktop();
            if (SetThreadDpiAwarenessContext(new IntPtr(-4)) == IntPtr.Zero)
                throw new Win32Exception("Could not establish physical-pixel coordinates");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            RunCases();
            bool acrossDisplays = RunAcrossDisplays();
            File.WriteAllText(Path.Combine(output, "result.txt"),
                "PASS " + assertions + " assertions; isolated desktop; owned test window only" +
                Environment.NewLine + (acrossDisplays ? "PASS two-display placement" : "SKIP two-display placement: fewer than two displays"));
            return 0;
        } catch (Exception error) {
            File.WriteAllText(Path.Combine(output, "failure.txt"), error.ToString());
            return 1;
        }
    }

    private static void RunCases()
    {
        var window = new MoveOnProbeForm {
            Text = "ScreenOffTray WindowLayout fixture",
            StartPosition = FormStartPosition.Manual,
            ShowInTaskbar = true,
            Bounds = new Rectangle(110, 130, 430, 270)
        };
        window.Show();
        PumpUntil(delegate { return window.IsHandleCreated && window.Visible; }, "fixture window did not show");
        IntPtr handle = window.Handle;
        Rectangle original = GetBounds(handle);

        WindowLayoutSnapshot ordinary = WindowLayoutSnapshot.Capture();
        Rectangle moved = new Rectangle(original.X + 73, original.Y + 61,
            original.Width + 37, original.Height + 29);
        Move(handle, moved);
        PumpUntil(delegate { return GetBounds(handle) == moved; }, "window did not move for ordinary restore case");
        ordinary.Restore(delegate { return true; });
        PumpUntil(delegate { return GetBounds(handle) == original; }, "ordinary position and size were not restored");
        Check(GetBounds(handle) == original, "ordinary restore returned to original bounds");

        Rectangle cancelledPosition = new Rectangle(original.X + 49, original.Y + 42,
            original.Width + 21, original.Height + 17);
        Move(handle, cancelledPosition);
        PumpUntil(delegate { return GetBounds(handle) == cancelledPosition; }, "window did not move for cancellation case");
        ordinary.Restore(delegate { return false; });
        Pump();
        Check(GetBounds(handle) == cancelledPosition, "stillCurrent=false left the window untouched");

        Rectangle userPosition = new Rectangle(original.X + 122, original.Y + 42,
            original.Width + 21, original.Height + 17);
        window.OnProbe = () => Move(handle, userPosition);
        ordinary.Restore(() => true);
        Check(window.OnProbe == null && GetBounds(handle) == userPosition,
            "a move during the window responsiveness probe has priority over the old snapshot");

        WindowLayoutSnapshot unchanged = WindowLayoutSnapshot.Capture();
        Rectangle beforeNoChange = GetBounds(handle);
        unchanged.Restore(delegate { return true; });
        Pump();
        Check(GetBounds(handle) == beforeNoChange, "restore with no intervening change preserved bounds");

        window.WindowState = FormWindowState.Maximized;
        PumpUntil(delegate { return window.WindowState == FormWindowState.Maximized; }, "window did not maximize");
        WindowLayoutSnapshot maximized = WindowLayoutSnapshot.Capture();
        window.WindowState = FormWindowState.Minimized;
        PumpUntil(delegate { return window.WindowState == FormWindowState.Minimized; }, "window did not minimize");
        maximized.Restore(delegate { return true; });
        PumpUntil(delegate { return window.WindowState == FormWindowState.Maximized; }, "maximized state was not restored");
        Check(window.WindowState == FormWindowState.Maximized, "maximized placement was restored");

        window.WindowState = FormWindowState.Normal;
        Rectangle desktop = SystemInformation.VirtualScreen;
        Move(handle, new Rectangle(desktop.Right + 40, desktop.Bottom + 40, original.Width, original.Height));
        Check(MonitorFromWindow(handle, 0) == IntPtr.Zero,
            "an out-of-bounds window requires relocation before maximizing even on a single display");
        bool deliveredInput = false;
        window.OnProbe = () => { window.OnProbe = () => { deliveredInput = true; }; };
        maximized.Restore(() => true, () => !deliveredInput);
        Pump();
        Check(deliveredInput && window.WindowState == FormWindowState.Maximized,
            "input during the second probe leaves the current window maximized");

        window.WindowState = FormWindowState.Normal;
        Move(handle, new Rectangle(desktop.Right + 40, desktop.Bottom + 40, original.Width, original.Height));
        deliveredInput = false;
        var newerPosition = new Rectangle(userPosition.X + 92, userPosition.Y + 36,
            userPosition.Width + 33, userPosition.Height + 15);
        window.OnProbe = () => {
            window.OnPositionChanged = () => {
                deliveredInput = true;
                Move(handle, newerPosition);
            };
        };
        maximized.Restore(() => true, () => !deliveredInput);
        Pump();
        Check(deliveredInput && window.WindowState == FormWindowState.Normal && GetBounds(handle) == newerPosition,
            "a user move during the first placement survives the attempted maximization");

        window.WindowState = FormWindowState.Normal;
        PumpUntil(delegate { return window.WindowState == FormWindowState.Normal; }, "window did not return to normal state");
        WindowLayoutSnapshot normal = WindowLayoutSnapshot.Capture();
        window.WindowState = FormWindowState.Minimized;
        PumpUntil(delegate { return window.WindowState == FormWindowState.Minimized; }, "window did not minimize for minimized snapshot");
        normal.Restore(delegate { return true; });
        PumpUntil(delegate { return window.WindowState == FormWindowState.Normal; }, "normal state was not restored from minimized snapshot");
        Check(window.WindowState == FormWindowState.Normal, "normal placement was restored from minimized state");

        window.WindowState = FormWindowState.Minimized;
        PumpUntil(delegate { return window.WindowState == FormWindowState.Minimized; }, "window did not minimize for captured minimized state");
        WindowLayoutSnapshot minimized = WindowLayoutSnapshot.Capture();
        window.WindowState = FormWindowState.Normal;
        PumpUntil(delegate { return window.WindowState == FormWindowState.Normal; }, "window did not normalize before minimized restore");
        minimized.Restore(delegate { return true; });
        PumpUntil(delegate { return window.WindowState == FormWindowState.Minimized; }, "minimized state was not restored");
        Check(window.WindowState == FormWindowState.Minimized, "minimized placement was restored");

        WindowLayoutSnapshot closed = WindowLayoutSnapshot.Capture();
        window.Close();
        window.Dispose();
        closed.Restore(delegate { return true; });
        Check(true, "restoring a snapshot after its window closed completed safely");
    }

    private static void AssertPrivateDesktop()
    {
        var name = new StringBuilder(256);
        int needed;
        IntPtr desktop = GetThreadDesktop(GetCurrentThreadId());
        if (desktop == IntPtr.Zero || !GetUserObjectInformation(desktop, 2, name, name.Capacity * 2, out needed))
            throw new Win32Exception("Could not verify the fixture desktop");
        if (!name.ToString().StartsWith("ScreenOffMemory-", StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing to create a window outside the owned private desktop: " + name);
        Check(true, "child process is on its owned private desktop");
    }

    private static bool RunAcrossDisplays()
    {
        Screen[] screens = Screen.AllScreens;
        if (screens.Length < 2) return false;
        Rectangle firstArea = screens[0].WorkingArea, secondArea = screens[1].WorkingArea;
        var firstBounds = new Rectangle(firstArea.Left + 40, firstArea.Top + 50, 420, 265);
        var secondBounds = new Rectangle(secondArea.Left + 65, secondArea.Top + 67, 480, 290);
        using (var first = new Form { StartPosition = FormStartPosition.Manual, Bounds = firstBounds })
        using (var second = new Form { StartPosition = FormStartPosition.Manual, Bounds = secondBounds }) {
            first.Show();
            second.Show();
            IntPtr firstHandle = first.Handle, secondHandle = second.Handle;
            var originalFirst = GetBounds(firstHandle);
            var originalSecond = GetBounds(secondHandle);
            var firstDisplay = Screen.FromHandle(firstHandle).DeviceName;
            var secondDisplay = Screen.FromHandle(secondHandle).DeviceName;
            Check(firstDisplay != secondDisplay, "distinct desktop windows start on different displays");
            var layout = WindowLayoutSnapshot.Capture();
            Move(firstHandle, originalSecond);
            Move(secondHandle, originalFirst);
            PumpUntil(() => Screen.FromHandle(firstHandle).DeviceName == secondDisplay &&
                Screen.FromHandle(secondHandle).DeviceName == firstDisplay, "windows did not swap displays");
            layout.Restore(() => true);
            PumpUntil(() => GetBounds(firstHandle) == originalFirst && GetBounds(secondHandle) == originalSecond,
                "swapped windows did not return to their exact positions and sizes");
            Check(Screen.FromHandle(firstHandle).DeviceName == firstDisplay &&
                Screen.FromHandle(secondHandle).DeviceName == secondDisplay, "two windows return to their own displays");

            first.WindowState = FormWindowState.Maximized;
            PumpUntil(() => first.WindowState == FormWindowState.Maximized, "fixture did not maximize on the original display");
            Rectangle restoredBounds = GetNormalBounds(firstHandle);
            var maximized = WindowLayoutSnapshot.Capture();
            first.WindowState = FormWindowState.Normal;
            Move(firstHandle, originalSecond);
            first.WindowState = FormWindowState.Maximized;
            PumpUntil(() => first.WindowState == FormWindowState.Maximized &&
                Screen.FromHandle(firstHandle).DeviceName == secondDisplay, "fixture did not maximize on the other display");
            maximized.Restore(() => true);
            PumpUntil(() => first.WindowState == FormWindowState.Maximized &&
                Screen.FromHandle(firstHandle).DeviceName == firstDisplay, "maximized window did not return to its original display");
            Check(GetNormalBounds(firstHandle) == restoredBounds,
                "maximized window normal bounds, expected " + restoredBounds + ", actual " + GetNormalBounds(firstHandle));
        }
        return true;
    }

    private sealed class MoveOnProbeForm : Form
    {
        internal Action OnProbe, OnPositionChanged;
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0 && OnProbe != null) {
                Action move = OnProbe;
                OnProbe = null;
                move();
            }
            base.WndProc(ref message);
            if (message.Msg == 0x0047 && OnPositionChanged != null && MonitorFromWindow(Handle, 0) != IntPtr.Zero) {
                Action move = OnPositionChanged;
                OnPositionChanged = null;
                move();
            }
        }
    }

    private static Rectangle GetBounds(IntPtr handle)
    {
        NativeRect rect;
        if (!GetWindowRect(handle, out rect)) throw new Win32Exception("GetWindowRect failed");
        return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }
    private static Rectangle GetNormalBounds(IntPtr handle)
    {
        var placement = new NativePlacement { Size = Marshal.SizeOf(typeof(NativePlacement)) };
        if (!GetWindowPlacement(handle, ref placement)) throw new Win32Exception("GetWindowPlacement failed");
        NativeRect rect = placement.Normal;
        return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    private static void Move(IntPtr handle, Rectangle bounds)
    {
        if (!SetWindowPos(handle, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            NoZOrder | NoActivate)) throw new Win32Exception("SetWindowPos failed");
    }

    private static void PumpUntil(Func<bool> condition, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!condition()) {
            Pump();
            if (watch.ElapsedMilliseconds > 5000) throw new TimeoutException(message);
            Thread.Sleep(10);
        }
        Pump();
    }

    private static void Pump()
    {
        Application.DoEvents();
        Thread.Sleep(20);
        Application.DoEvents();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
        assertions++;
    }

    private struct NativeRect { internal int Left, Top, Right, Bottom; }
    private struct NativePlacement
    {
        internal int Size, Flags, Show, MinX, MinY, MaxX, MaxY;
        internal NativeRect Normal;
    }

    private sealed class Win32Exception : Exception
    {
        internal Win32Exception(string operation) : base(operation + ": " + Marshal.GetLastWin32Error()) { }
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int length, out int needed);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowPlacement(IntPtr handle, ref NativePlacement placement);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
}
