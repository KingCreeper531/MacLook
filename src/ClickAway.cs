using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace MacLook
{
    /// <summary>
    /// Closes a popover-style window when you click or tap anywhere outside it, like macOS menus and panels.
    /// A low-level mouse hook is installed only while at least one such window is open (so even a quick
    /// touchpad or touch tap is seen), and removed again as soon as they're all closed. The hook lives on a
    /// thread of its own: every mouse move on the PC waits for a low-level hook to answer, so it must never
    /// wait behind Mac Look's busy UI thread (glass rendering, animations).
    /// </summary>
    internal static class ClickAway
    {
        [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public Native.POINT pt; public uint mouseData, flags, time; public IntPtr extra; }
        private delegate IntPtr LowLevelProc(int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, LowLevelProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Native.POINT p);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Native.RECT r);

        private const int WH_MOUSE_LL = 14;
        private const int WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207, WM_XBUTTONDOWN = 0x20B;
        private const uint GA_ROOT = 2, GW_OWNER = 4;
        private static readonly uint ownPid = (uint)Process.GetCurrentProcess().Id;

        private class Watched { public Window W; public Action Close; public int OpenedAt; }
        private static readonly List<Watched> watched = new List<Watched>();
        private static IntPtr hook;
        private static LowLevelProc proc;   // kept alive: the hook calls it from native code
        private static Dispatcher hookThread, ui;

        public static void Watch(Window w, Action close)
        {
            var item = new Watched { W = w, Close = close };
            watched.Add(item);
            w.IsVisibleChanged += (s, e) => { if (w.IsVisible) item.OpenedAt = Environment.TickCount; Update(); };
        }

        private static void Update()
        {
            if (Program.Headless) return;
            bool any = watched.Exists(x => x.W.IsVisible);
            if (ui == null) ui = Dispatcher.CurrentDispatcher;
            var t = HookThread();
            if (t == null) return;
            t.BeginInvoke(new Action(() =>
            {
                // Runs on the hook thread: the hook belongs to the thread that installs it.
                if (any && hook == IntPtr.Zero)
                {
                    proc = OnMouse;
                    hook = SetWindowsHookEx(WH_MOUSE_LL, proc, GetModuleHandle(null), 0);
                    if (hook == IntPtr.Zero) Program.Log("Click-away: mouse hook unavailable (" + Marshal.GetLastWin32Error() + ")");
                }
                else if (!any && hook != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(hook);
                    hook = IntPtr.Zero;
                }
            }));
        }

        /// <summary>A background thread with its own message loop, made on first use.</summary>
        private static Dispatcher HookThread()
        {
            if (hookThread != null) return hookThread;
            try
            {
                var ready = new System.Threading.ManualResetEvent(false);
                var t = new System.Threading.Thread(() =>
                {
                    hookThread = Dispatcher.CurrentDispatcher;
                    ready.Set();
                    Dispatcher.Run();
                }) { IsBackground = true, Name = "Click-away hook" };
                t.SetApartmentState(System.Threading.ApartmentState.STA);
                t.Start();
                ready.WaitOne(2000);
            }
            catch (Exception ex) { Program.Log(ex); }
            return hookThread;
        }

        private static IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                int msg = wParam.ToInt32();
                if (code >= 0 && (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN || msg == WM_XBUTTONDOWN))
                {
                    var info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                    var pt = info.pt;
                    int when = unchecked((int)info.time);
                    // Decide and close after the hook returns: a low-level hook must answer quickly, and the click
                    // itself must go through untouched.
                    var d = ui;
                    if (d != null) d.BeginInvoke(new Action(() => Pressed(pt, when)), DispatcherPriority.Normal);
                }
            }
            catch { }
            return CallNextHookEx(hook, code, wParam, lParam);
        }

        private static void Pressed(Native.POINT p, int when)
        {
            try
            {
                IntPtr root = GetAncestor(WindowFromPoint(p), GA_ROOT);
                foreach (var item in watched.ToArray())
                {
                    if (!item.W.IsVisible) continue;
                    if (unchecked(when - item.OpenedAt) < 0) continue;   // the press that opened it
                    IntPtr me = new WindowInteropHelper(item.W).Handle;
                    if (Inside(p, root, me)) continue;
                    item.Close();
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>The click landed on the panel, or on one of its own menus / popups.</summary>
        private static bool Inside(Native.POINT p, IntPtr root, IntPtr me)
        {
            Native.RECT r;
            if (root == me && GetWindowRect(me, out r) && p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom) return true;
            uint pid;
            Native.GetWindowThreadProcessId(root, out pid);
            if (pid != ownPid) return false;
            // A right-click menu, a combo box's list: WPF shows those in a popup window of their own.
            var src = HwndSource.FromHwnd(root);
            if (src != null && src.RootVisual != null && src.RootVisual.GetType().Name == "PopupRoot") return true;
            // A window the panel owns (a dialog it opened).
            for (IntPtr o = Native.GetWindow(root, GW_OWNER); o != IntPtr.Zero; o = Native.GetWindow(o, GW_OWNER))
                if (o == me) return true;
            return false;
        }
    }
}
