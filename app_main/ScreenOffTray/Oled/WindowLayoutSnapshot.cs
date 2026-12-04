using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace OledPrototype
{
    // One snapshot per screen-off session. Placement keeps Windows workspace
    // coordinates. Visible normal-window bounds are stored separately in pixels.
    internal sealed class WindowLayoutSnapshot
    {
        private const int ToolWindow = 0x80, ExtendedStyle = -20;
        private const int ShowNormal = 1, ShowMinimized = 2, ShowMaximized = 3, ShowNoActivate = 4, MinimizeNoActivate = 7;
        private const uint RestoreToMaximized = 2;
        private const uint NoActivate = 0x10, NoZOrder = 0x4, NoOwnerZOrder = 0x200;
        private const uint AbortIfHung = 2, WaitForMessage = 1;
        private const int DwmCloaked = 14;
        private readonly List<Window> windows = new List<Window>();
        internal int Count { get { return windows.Count; } }
        internal readonly int InteractionVersion;

        private WindowLayoutSnapshot(int interactionVersion)
        { InteractionVersion = interactionVersion; }

        internal static WindowLayoutSnapshot Capture(int interactionVersion = 0)
        {
            var layout = new WindowLayoutSnapshot(interactionVersion);
            IntPtr prior = SetThreadDpiAwarenessContext(new IntPtr(-4)); // Per-monitor aware v2
            if (prior == IntPtr.Zero) return layout;
            try {
                IntPtr shell = GetShellWindow();
                EnumWindows(delegate(IntPtr handle, IntPtr unused) {
                    if (handle == shell || !IsWindowVisible(handle) ||
                        (GetWindowLong(handle, ExtendedStyle) & ToolWindow) != 0) return true;
                    uint processId;
                    uint threadId = GetWindowThreadProcessId(handle, out processId);
                    string windowClass = ReadClass(handle);
                    if (threadId == 0 || processId == 0 || !IsApplicationClass(windowClass)) return true;
                    int cloaked;
                    if (DwmGetWindowAttribute(handle, DwmCloaked, out cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
                    var placement = Placement.Create();
                    Rect bounds;
                    if (!GetWindowPlacement(handle, ref placement) || !GetWindowRect(handle, out bounds) ||
                        !IsPlacementState(placement.Show) || !placement.Normal.HasArea) return true;
                    layout.windows.Add(new Window(handle, processId, threadId, windowClass, placement, bounds));
                    return true;
                }, IntPtr.Zero);
                return layout;
            } finally { SetThreadDpiAwarenessContext(prior); }
        }

        internal int Restore(Func<bool> layoutIsCurrent, Func<bool> interactionIsCurrent = null)
        {
            Func<bool> canStart = () => layoutIsCurrent() && (interactionIsCurrent == null || interactionIsCurrent());
            if (windows.Count == 0 || !canStart()) return 0;
            IntPtr prior = SetThreadDpiAwarenessContext(new IntPtr(-4));
            if (prior == IntPtr.Zero) return 0;
            try {
                int submitted = 0;
                foreach (Window window in windows) {
                    if (!canStart()) break;
                    if (RestoreWindow(window, canStart, layoutIsCurrent)) submitted++;
                }
                return submitted;
            } finally { SetThreadDpiAwarenessContext(prior); }
        }

        private static bool RestoreWindow(Window saved, Func<bool> canStart, Func<bool> layoutIsCurrent)
        {
            if (!IsWindowVisible(saved.Handle) || !IsSameWindow(saved)) return false;
            int cloaked;
            if (DwmGetWindowAttribute(saved.Handle, DwmCloaked, out cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
            var current = Placement.Create();
            Rect bounds;
            if (!GetWindowPlacement(saved.Handle, ref current) || !GetWindowRect(saved.Handle, out bounds) ||
                !IsPlacementState(current.Show)) return false;

            Placement desired = saved.Placement;
            if (desired.Show == ShowNormal && current.Show == ShowNormal) {
                // Pixel bounds preserve snapped and ordinary windows without
                // changing activation, z-order, or converting workspace coordinates.
                return saved.Bounds.HasArea && !bounds.Matches(saved.Bounds) &&
                    CanMoveUnchanged(saved, current, bounds, canStart) &&
                    SetWindowPos(saved.Handle, IntPtr.Zero, saved.Bounds.Left, saved.Bounds.Top,
                        saved.Bounds.Right - saved.Bounds.Left, saved.Bounds.Bottom - saved.Bounds.Top,
                        NoActivate | NoZOrder | NoOwnerZOrder);
            }
            if (desired.Show == current.Show && desired.Normal.Matches(current.Normal) &&
                (desired.Flags & RestoreToMaximized) == (current.Flags & RestoreToMaximized) &&
                (desired.Show == ShowMinimized || bounds.Matches(saved.Bounds))) return false;
            if (!CanMoveUnchanged(saved, current, bounds, canStart)) return false;
            desired.Flags &= RestoreToMaximized;
            if (desired.Show == ShowMinimized) desired.Show = MinimizeNoActivate;
            else if (desired.Show == ShowNormal) desired.Show = ShowNoActivate;
            else {
                Rect originalBounds = saved.Bounds;
                IntPtr expectedMonitor = MonitorFromRect(ref originalBounds, 0);
                if (expectedMonitor != IntPtr.Zero && MonitorFromWindow(saved.Handle, 0) != expectedMonitor) {
                    // Maximizing an already maximized window may keep it on its
                    // current monitor. Place its normal rectangle there first.
                    Placement normal = desired;
                    normal.Show = ShowNoActivate;
                    normal.Flags = 0;
                    if (!SetWindowPlacement(saved.Handle, ref normal)) return false;
                    // A new input cancels the next window. Complete the placement
                    // already started if this window and display layout still agree.
                    var relocated = Placement.Create();
                    Rect relocatedBounds;
                    if (!GetWindowPlacement(saved.Handle, ref relocated) || !GetWindowRect(saved.Handle, out relocatedBounds) ||
                        relocated.Show != ShowNormal || !relocated.Normal.Matches(normal.Normal) ||
                        !CanMoveUnchanged(saved, relocated, relocatedBounds, layoutIsCurrent)) return false;
                }
            }
            IntPtr foreground = GetForegroundWindow();
            bool restored = SetWindowPlacement(saved.Handle, ref desired);
            if (desired.Show == ShowMaximized && restored && foreground != IntPtr.Zero && foreground != saved.Handle &&
                layoutIsCurrent() && GetForegroundWindow() == saved.Handle) SetForegroundWindow(foreground);
            return restored;
        }

        private static bool CanMoveUnchanged(Window saved, Placement observed, Rect bounds, Func<bool> stillCurrent)
        {
            if (!CanMove(saved, stillCurrent)) return false;
            // A window can move or resize while its thread answers the probe.
            var current = Placement.Create();
            Rect currentBounds;
            return GetWindowPlacement(saved.Handle, ref current) && GetWindowRect(saved.Handle, out currentBounds) &&
                current.Show == observed.Show && current.Normal.Matches(observed.Normal) &&
                (current.Flags & RestoreToMaximized) == (observed.Flags & RestoreToMaximized) &&
                currentBounds.Matches(bounds) && stillCurrent();
        }

        private static bool CanMove(Window saved, Func<bool> stillCurrent)
        {
            // Keep blocked application threads away from display work and avoid
            // posting an unguarded move that could run in a later display scene.
            UIntPtr ignored;
            return stillCurrent() && SendMessageTimeout(saved.Handle, 0, UIntPtr.Zero, IntPtr.Zero,
                AbortIfHung | WaitForMessage, 80, out ignored) != IntPtr.Zero &&
                stillCurrent() && IsSameWindow(saved);
        }

        private static bool IsSameWindow(Window saved)
        {
            uint processId;
            return GetWindowThreadProcessId(saved.Handle, out processId) == saved.ThreadId &&
                processId == saved.ProcessId && ReadClass(saved.Handle) == saved.Class;
        }

        private static string ReadClass(IntPtr handle)
        {
            var value = new StringBuilder(256);
            return GetClassName(handle, value, value.Capacity) == 0 ? "" : value.ToString();
        }

        private static bool IsApplicationClass(string name)
        {
            return name.Length != 0 && name != "Progman" && name != "WorkerW" &&
                name != "Shell_TrayWnd" && name != "Shell_SecondaryTrayWnd";
        }

        private static bool IsPlacementState(int state)
        { return state == ShowNormal || state == ShowMaximized || state == ShowMinimized; }

        private sealed class Window
        {
            internal readonly IntPtr Handle;
            internal readonly uint ProcessId, ThreadId;
            internal readonly string Class;
            internal readonly Placement Placement;
            internal readonly Rect Bounds;
            internal Window(IntPtr handle, uint processId, uint threadId, string windowClass, Placement placement, Rect bounds)
            {
                Handle = handle; ProcessId = processId; ThreadId = threadId; Class = windowClass;
                Placement = placement; Bounds = bounds;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point { internal int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            internal int Left, Top, Right, Bottom;
            internal bool HasArea { get { return Right > Left && Bottom > Top; } }
            internal bool Matches(Rect other)
            { return Left == other.Left && Top == other.Top && Right == other.Right && Bottom == other.Bottom; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Placement
        {
            internal int Size;
            internal uint Flags;
            internal int Show;
            internal Point Min, Max;
            internal Rect Normal;
            internal static Placement Create() { return new Placement { Size = Marshal.SizeOf(typeof(Placement)) }; }
        }

        private delegate bool EnumWindow(IntPtr window, IntPtr data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, IntPtr data);
        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder value, int length);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr window, ref Placement placement);
        [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr window, ref Placement placement);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref Rect rect, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr result);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    }
}
