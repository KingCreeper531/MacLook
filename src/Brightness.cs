using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace MacLook
{
    /// <summary>
    /// Screen brightness, like the Display slider on a Mac. Laptop panels go through WMI, external monitors
    /// through DDC/CI. Many monitors don't speak DDC/CI, so anything that fails is simply "not controllable".
    /// Nothing here ever throws, and nothing changes the brightness unless Set is called.
    /// </summary>
    public static class Brightness
    {
        private class Display
        {
            public IntPtr Handle;      // DDC/CI physical monitor; IntPtr.Zero means the laptop panel (WMI)
            public bool Primary;
            public uint Min, Max;
            public int Applied = -1;   // last level known to be on the screen, so repeats are skipped
        }

        // One lock owns every hardware call: re-detecting destroys DDC handles, which must never happen mid-call.
        private static readonly object hw = new object();
        private static List<Display> displays = new List<Display>();
        private static volatile bool dirty = true;
        private static bool known, hooked;
        private static double cached = 1;

        // Latest-value-wins hand-off to the worker thread, so dragging never waits on slow monitors.
        private static readonly object pendLock = new object();
        private static readonly AutoResetEvent wake = new AutoResetEvent(false);
        private static double pending = -1;
        private static volatile bool busy;
        private static Thread worker;
        private const int EveryMs = 60;   // at most one call per display per 60 ms while dragging

        /// <summary>True when at least one display's brightness can be changed. May read hardware the first time.</summary>
        public static bool Available
        {
            get
            {
                try { lock (hw) { EnsureDetected(); return displays.Count > 0; } }
                catch (Exception ex) { Program.Log(ex); return false; }
            }
        }

        /// <summary>Brightness of the main display (or the first controllable one), 0..1.</summary>
        public static double Get()
        {
            // While a drag is still being applied the hardware lags behind; the target is the truer answer.
            if (busy) return cached;
            try
            {
                lock (hw)
                {
                    EnsureDetected();
                    double v;
                    if (!busy && ReadMain(out v)) cached = v;
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            return cached;
        }

        /// <summary>Sets every controllable display to v (0..1). Returns at once; the work happens on a background thread.</summary>
        public static void Set(double v)
        {
            try
            {
                if (double.IsNaN(v)) return;
                v = Math.Max(0, Math.Min(1, v));
                lock (pendLock)
                {
                    pending = v;
                    cached = v;
                    busy = true;
                    if (worker == null)
                    {
                        worker = new Thread(Work) { IsBackground = true, Name = "MacLook brightness" };
                        worker.Start();
                    }
                }
                wake.Set();
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>True once displays have been looked at and nothing has changed since.</summary>
        internal static bool Known { get { return known && !dirty; } }

        /// <summary>What the last detection found, without touching hardware.</summary>
        internal static bool CachedAvailable { get { return displays.Count > 0; } }

        /// <summary>Last brightness read or asked for, without touching hardware.</summary>
        internal static double Cached { get { return cached; } }

        /// <summary>Starts watching for display changes and looks at the displays in the background, so the first open is instant.</summary>
        internal static void Prime()
        {
            try
            {
                Hook();
                ThreadPool.QueueUserWorkItem(x => { bool b = Available; if (b) Get(); });
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        private static void Hook()
        {
            lock (pendLock)
            {
                if (hooked) return;
                hooked = true;
            }
            try
            {
                // Monitors plugged in or out: look again next time someone asks (cheap, and never mid-call).
                SystemEvents.DisplaySettingsChanged += (s, e) => { dirty = true; };
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        private static void Work()
        {
            while (true)
            {
                try
                {
                    wake.WaitOne();
                    while (true)
                    {
                        double v;
                        lock (pendLock)
                        {
                            v = pending;
                            pending = -1;
                            if (v < 0) { busy = false; break; }
                        }
                        int start = Environment.TickCount;
                        lock (hw)
                        {
                            EnsureDetected();
                            foreach (var d in displays) Apply(d, v);
                        }
                        int left = EveryMs - (Environment.TickCount - start);
                        if (left > 0) Thread.Sleep(left);
                    }
                }
                catch (Exception ex) { Program.Log(ex); busy = false; }
            }
        }

        // ---- detection (caller holds hw) ----

        private static void EnsureDetected()
        {
            Hook();
            if (!dirty) return;
            dirty = false;   // cleared first, so a change that arrives during detection triggers another pass
            Release();
            var found = new List<Display>();
            try { FindDdc(found); } catch (Exception ex) { Program.Log(ex); }
            try { FindWmi(found); } catch (Exception ex) { Program.Log("Brightness: no WMI brightness (" + ex.Message + ")"); }
            displays = found;
            known = true;
            double v;
            if (ReadMain(out v)) cached = v;
        }

        private static void Release()
        {
            foreach (var d in displays)
                if (d.Handle != IntPtr.Zero)
                    try { DestroyPhysicalMonitor(d.Handle); } catch (Exception ex) { Program.Log(ex); }
            displays = new List<Display>();
        }

        private static void FindDdc(List<Display> found)
        {
            var mons = new List<KeyValuePair<IntPtr, bool>>();
            MonitorEnumProc cb = (IntPtr m, IntPtr dc, ref RECT r, IntPtr data) =>
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                bool primary = GetMonitorInfo(m, ref mi) && (mi.dwFlags & 1) != 0;
                mons.Add(new KeyValuePair<IntPtr, bool>(m, primary));
                return true;
            };
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
            GC.KeepAlive(cb);

            foreach (var mon in mons)
            {
                uint n;
                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(mon.Key, out n) || n == 0 || n > 16) continue;
                var arr = new PHYSICAL_MONITOR[n];
                if (!GetPhysicalMonitorsFromHMONITOR(mon.Key, n, arr)) continue;
                foreach (var pm in arr)
                {
                    if (pm.hPhysicalMonitor == IntPtr.Zero) continue;
                    // Read-only capability test. DDC/CI is flaky on some monitors, so give it a second chance.
                    uint min = 0, cur = 0, max = 0;
                    bool ok = false;
                    for (int i = 0; i < 2 && !ok; i++)
                    {
                        ok = GetMonitorBrightness(pm.hPhysicalMonitor, out min, out cur, out max) && max > min;
                        if (!ok && i == 0) Thread.Sleep(40);
                    }
                    if (ok)
                        found.Add(new Display { Handle = pm.hPhysicalMonitor, Primary = mon.Value, Min = min, Max = max, Applied = (int)cur });
                    else
                        DestroyPhysicalMonitor(pm.hPhysicalMonitor);
                }
            }
        }

        private static void FindWmi(List<Display> found)
        {
            int pct;
            // Desktops have no WMI brightness class at all; the query throws and we just skip it.
            if (WmiRead(out pct)) found.Add(new Display { Handle = IntPtr.Zero, Min = 0, Max = 100, Applied = pct });
        }

        /// <summary>Primary-screen DDC monitor first, then the laptop panel, then any DDC monitor.</summary>
        private static Display MainDisplay()
        {
            foreach (var d in displays) if (d.Handle != IntPtr.Zero && d.Primary) return d;
            foreach (var d in displays) if (d.Handle == IntPtr.Zero) return d;
            return displays.Count > 0 ? displays[0] : null;
        }

        private static bool ReadMain(out double v)
        {
            v = 0;
            try
            {
                var d = MainDisplay();
                if (d == null) return false;
                if (d.Handle == IntPtr.Zero)
                {
                    int pct;
                    if (!WmiRead(out pct)) return false;
                    d.Applied = pct;
                    v = pct / 100.0;
                }
                else
                {
                    uint min, cur, max;
                    if (!GetMonitorBrightness(d.Handle, out min, out cur, out max) || max <= min) return false;
                    d.Min = min; d.Max = max; d.Applied = (int)cur;
                    v = (cur - (double)min) / (max - min);
                }
                v = Math.Max(0, Math.Min(1, v));
                return true;
            }
            catch (Exception ex) { Program.Log(ex); return false; }
        }

        private static void Apply(Display d, double v)
        {
            try
            {
                if (d.Handle == IntPtr.Zero)
                {
                    int pct = (int)Math.Round(v * 100);
                    if (pct == d.Applied) return;
                    if (WmiWrite(pct)) d.Applied = pct;
                }
                else
                {
                    int level = (int)Math.Round(d.Min + v * (d.Max - d.Min));
                    if (level == d.Applied) return;
                    if (SetMonitorBrightness(d.Handle, (uint)level)) d.Applied = level;
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        // ---- WMI, late-bound through the scripting COM objects so no System.Management reference is needed ----

        private static dynamic Wmi()
        {
            Type t = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (t == null) return null;
            dynamic locator = Activator.CreateInstance(t);
            return locator.ConnectServer(".", "root\\WMI");
        }

        private static bool WmiRead(out int pct)
        {
            pct = 0;
            dynamic svc = Wmi();
            if (svc == null) return false;
            dynamic set = svc.ExecQuery("SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE Active=TRUE");
            foreach (dynamic o in set)
            {
                pct = Math.Max(0, Math.Min(100, Convert.ToInt32((object)o.CurrentBrightness)));
                return true;
            }
            return false;
        }

        private static bool WmiWrite(int pct)
        {
            dynamic svc;
            try { svc = Wmi(); }
            catch (Exception ex) { Program.Log(ex); return false; }
            if (svc == null) return false;
            bool any = false;
            try
            {
                dynamic set = svc.ExecQuery("SELECT * FROM WmiMonitorBrightnessMethods WHERE Active=TRUE");
                // WmiSetBrightness(Timeout, Brightness): timeout in seconds, brightness 0..100 percent.
                foreach (dynamic o in set) { o.WmiSetBrightness(1, (byte)pct); any = true; }
            }
            catch (Exception ex) { Program.Log(ex); }
            return any;
        }

        // ---- native ----

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PHYSICAL_MONITOR
        {
            public IntPtr hPhysicalMonitor;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szPhysicalMonitorDescription;
        }

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

        [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO mi);
        [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);
        [DllImport("dxva2.dll")] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint size, [Out] PHYSICAL_MONITOR[] monitors);
        [DllImport("dxva2.dll")] private static extern bool GetMonitorBrightness(IntPtr monitor, out uint min, out uint cur, out uint max);
        [DllImport("dxva2.dll")] private static extern bool SetMonitorBrightness(IntPtr monitor, uint value);
        [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitor(IntPtr monitor);
    }
}
