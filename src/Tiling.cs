using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace MacLook
{
    /// <summary>
    /// macOS-style window tiling: drag a window until the pointer touches the left / right edge of a screen
    /// (or the top, to fill it) and a frosted glass frame springs open where the window will go; let go and
    /// the window snaps there. Also gives a window flung across the screen a small spring when released.
    /// Windows' own Snap is switched off for this session while tiling is on (never saved to the profile).
    /// </summary>
    internal static class Tiling
    {
        private const uint EVENT_SYSTEM_MOVESIZESTART = 0x0A, EVENT_SYSTEM_MOVESIZEEND = 0x0B, WINEVENT_SKIPOWNPROCESS = 2;
        private const uint SPI_GETWINARRANGING = 0x82, SPI_SETWINARRANGING = 0x83;
        private const uint SPI_GETDOCKMOVING = 0x90, SPI_SETDOCKMOVING = 0x91;
        private const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200, SWP_ASYNCWINDOWPOS = 0x4000;
        private const int GWL_STYLE = -16;
        private const long WS_CHILD = 0x40000000, WS_THICKFRAME = 0x40000;

        private const int EdgePx = 4;              // the pointer has to touch the edge ...
        private const int EdgeKeepPx = 14;         // ... but may wobble this far away before the frame closes again
        private const double GapDip = 6;           // tiled windows keep a small margin, like macOS
        private const int SizeChangesForResize = 2;   // one size change is a maximized / snapped window being restored

        // Release spring
        private const double SpringMinSpeed = 700;   // px/s: slower releases just stop
        private const double SpringPxPerSpeed = 0.01; // overshoot per px/s of release speed ...
        private const double SpringMaxPx = 16;        // ... capped here
        private const double SpringMinPx = 2;
        private const double VelocityWindowMs = 70;   // velocity is measured over the last stretch of the drag
        private const double GlideMs = 70, SettleMs = 300;
        private const double SpringOmega = 22, SpringDamping = 0.7;

        private const uint WM_NCHITTEST = 0x84, SMTO_BLOCK = 1, SMTO_ABORTIFHUNG = 2, HitTestTimeoutMs = 50;
        private const int HTCAPTION = 2, VK_ESCAPE = 0x1B;
        private const int SettleCheckMs = 300;     // after tiling, look again once the app has had time to resize

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] private static extern bool SpiGetBool(uint action, uint param, out int pv, uint winIni);
        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] private static extern bool SpiSet(uint action, uint param, IntPtr pv, uint winIni);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        private static extern IntPtr SendMessageTimeoutPtr(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);

        private enum Zone { None, Left, Right, Fill }

        private struct Sample { public double T; public int X, Y; }

        private class Drag
        {
            public IntPtr H;
            public int W, Ht, SizeChanges;
            public bool WasZoomed, Tileable, ByCaption;
            public Native.RECT Start;   // where the window was when the drag began (Esc puts it back there)
            public Zone Zone;
            public Rect ZoneRect;   // Mac Look's own (system-DPI) pixels: where the preview frame goes
            public readonly List<Sample> Samples = new List<Sample>();
            public bool Resizing { get { return SizeChanges >= SizeChangesForResize; } }
            /// <summary>
            /// A move by the title bar. Known from the hit test at the start; if the app didn't answer in time,
            /// guessed the old way (a window whose size keeps changing is being resized).
            /// </summary>
            public bool IsMove { get { return ByCaption || (HitUnknown && !Resizing); } }
            public bool HitUnknown;
        }

        /// <summary>Where a released window goes, in real pixels if Physical, else in Mac Look's own pixels.</summary>
        private class Target
        {
            public Zone Z;
            public Rect Tile, Work;
            public bool Physical;
        }

        private class Spring
        {
            public IntPtr H;
            public int X0, Y0, W, Ht;
            public double Dx, Dy, Start;
        }

        private static Native.WinEventDelegate proc;
        private static IntPtr hook;
        private static bool running, frames;
        private static Drag drag;
        private static Spring spring;
        private static System.Windows.Forms.Screen[] screens;
        private static PreviewWindow preview;
        private static readonly Stopwatch clock = Stopwatch.StartNew();
        private static int originalArranging = -1;
        private static System.Windows.Threading.Dispatcher ui;   // the thread that owns the hook, frame loop and preview

        private static double Now { get { return clock.Elapsed.TotalMilliseconds; } }

        // ------------------------------------------------------------------ start / stop
        /// <summary>
        /// Start, or re-read Settings.TilingPreview / Settings.WindowSpring (safe to call again after a settings change).
        /// </summary>
        public static void Start()
        {
            if (ui == null) ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            if (Settings.TilingPreview) ApplySnapOff(); else RestoreSnap();
            // Always watching drags: even with tiling and the spring off, a window let go under the menu bar comes back down.
            bool want = true;
            if (want && hook == IntPtr.Zero)
            {
                proc = OnEvent;
                hook = Native.SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZEEND, IntPtr.Zero, proc, 0, 0, WINEVENT_SKIPOWNPROCESS);
            }
            else if (!want) Unhook();
            running = want;
        }

        public static void Stop()
        {
            running = false;
            // Windows' own Snap comes back first: whatever goes wrong below, it must not stay off.
            try { RestoreSnap(); } catch (Exception ex) { Program.Log(ex); }
            // The hook, the frame loop and the preview belong to the UI thread. A crash clean-up can run on
            // another thread; touching them from there would only throw (and the process is going anyway).
            if (ui != null && !ui.CheckAccess()) return;
            try { Unhook(); } catch (Exception ex) { Program.Log(ex); }
            try { if (preview != null) preview.Close(); } catch (Exception ex) { Program.Log(ex); }
            preview = null;
        }

        /// <summary>For MacLook.exe --restore after a crash: turn Windows' own Snap back on if Mac Look turned it off.</summary>
        public static void RestoreAfterCrash() { RestoreSnap(); }

        private static void Unhook()
        {
            if (hook != IntPtr.Zero) Native.UnhookWinEvent(hook);
            hook = IntPtr.Zero;
            drag = null;
            spring = null;
            StopFrames();
            if (preview != null) preview.Vanish();
        }

        /// <summary>
        /// Windows' drag-to-edge snapping would fight ours (its own outline), so just that part is paused for this
        /// session: not saved to the profile, and switched back when Mac Look quits. Win+Arrow, Snap layouts and
        /// snapping windows side by side otherwise keep working. The original is remembered on disk, so a
        /// crash can't make "off" look like the user's choice.
        /// </summary>
        private static void ApplySnapOff()
        {
            if (Program.Headless) return;   // self-test: Windows' Snap setting is the user's
            RestoreLegacy();
            if (originalArranging < 0 && Settings.OriginalDockMoving >= 0) originalArranging = Settings.OriginalDockMoving;
            int on;
            if (originalArranging < 0 && SpiGetBool(SPI_GETDOCKMOVING, 0, out on, 0))
            {
                originalArranging = on != 0 ? 1 : 0;
                Settings.OriginalDockMoving = originalArranging;
                try { Settings.Save(); } catch (Exception ex) { Program.Log(ex); }
            }
            if (originalArranging < 0) return;
            SetDockMoving(false);   // a failure is logged; the original stays remembered either way
        }

        private static void RestoreSnap()
        {
            if (Program.Headless) return;
            RestoreLegacy();
            if (originalArranging < 0) originalArranging = Settings.OriginalDockMoving;
            if (originalArranging < 0) return;
            // Only forget the original once Windows really has it back: otherwise keep it (in memory and on
            // disk) so the next start, quit or --restore tries again instead of leaving Snap off for good.
            if (!SetDockMoving(originalArranging != 0)) return;
            originalArranging = -1;
            Settings.OriginalDockMoving = -1;
            try { Settings.Save(); } catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>Mac Look 2.6 switched off all of Windows' window arranging: if that was left behind, put it back.</summary>
        private static void RestoreLegacy()
        {
            if (Settings.OriginalWinArranging < 0) return;
            bool on = Settings.OriginalWinArranging != 0;
            // The docs disagree on whether the flag goes in uiParam or pvParam: pass it in both. fWinIni = 0: session only.
            SpiSet(SPI_SETWINARRANGING, on ? 1u : 0u, new IntPtr(on ? 1 : 0), 0);
            Settings.OriginalWinArranging = -1;
            try { Settings.Save(); } catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>Sets drag-to-edge snapping for this session and reads it back; true if Windows now has that value.</summary>
        private static bool SetDockMoving(bool on)
        {
            // The docs put the value in pvParam, but some builds read uiParam: pass it in both (like RestoreLegacy).
            // fWinIni = 0: this session only, never written to the profile.
            SpiSet(SPI_SETDOCKMOVING, on ? 1u : 0u, new IntPtr(on ? 1 : 0), 0);
            int now;
            if (!SpiGetBool(SPI_GETDOCKMOVING, 0, out now, 0))
            {
                Program.Log("Tiling: couldn't read back Windows' drag-to-edge snapping after setting it " + (on ? "on" : "off"));
                return false;
            }
            if ((now != 0) == on) return true;
            Program.Log("Tiling: Windows' drag-to-edge snapping is still " + (now != 0 ? "on" : "off") + " after setting it " + (on ? "on" : "off"));
            return false;
        }

        // ------------------------------------------------------------------ events
        private static void OnEvent(IntPtr hk, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            // Called from inside the message loop: nothing may escape from here.
            try
            {
                if (!running || idObject != 0 || hwnd == IntPtr.Zero) return;
                if (ev == EVENT_SYSTEM_MOVESIZESTART) BeginDrag(hwnd);
                else if (ev == EVENT_SYSTEM_MOVESIZEEND) EndDrag(hwnd);
            }
            catch (Exception ex) { Program.Log(ex); drag = null; spring = null; }
        }

        private static bool IsCandidate(IntPtr h)
        {
            if (WindowTracker.IsOwn(h) || WindowTracker.IsShellWindow(h)) return false;
            if ((Native.GetWindowLongPtr(h, GWL_STYLE).ToInt64() & WS_CHILD) != 0) return false;
            long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0 && (ex & Native.WS_EX_APPWINDOW) == 0) return false;
            return true;
        }

        private static void BeginDrag(IntPtr h)
        {
            spring = null;   // a new drag always wins over a settling window
            drag = null;
            if (preview != null) preview.Vanish();
            if (!IsCandidate(h)) return;
            Native.RECT r;
            if (!Native.GetWindowRect(h, out r)) return;
            // What did the press land on? A side or corner border means a resize: no tiles, no spring.
            int hit = HitTest(h);
            if (hit != int.MinValue && hit != HTCAPTION) return;
            long style = Native.GetWindowLongPtr(h, GWL_STYLE).ToInt64();
            drag = new Drag
            {
                H = h, W = r.Right - r.Left, Ht = r.Bottom - r.Top, WasZoomed = Native.IsZoomed(h), Start = r,
                ByCaption = hit == HTCAPTION, HitUnknown = hit == int.MinValue,
                // Only windows the user can resize can be tiled; a fixed-size dialog would break.
                Tileable = (style & WS_THICKFRAME) != 0
            };
            screens = System.Windows.Forms.Screen.AllScreens;
            StartFrames();
        }

        /// <summary>
        /// Asks the window what is under the pointer (WM_NCHITTEST), or int.MinValue if it didn't answer within
        /// 50 ms (hung or busy). The point is given in the window's own DPI coordinates, as it expects them.
        /// </summary>
        private static int HitTest(IntPtr h)
        {
            Native.POINT p;
            if (!DpiSpace.CursorFor(h, out p)) return int.MinValue;
            int lp = (p.Y << 16) | (p.X & 0xFFFF);   // MAKELPARAM: negative coordinates (screens left / above) keep their sign
            IntPtr res;
            // SMTO_BLOCK: nothing else (another WinEvent) may run on this thread while it waits.
            if (SendMessageTimeoutPtr(h, WM_NCHITTEST, IntPtr.Zero, new IntPtr(lp), SMTO_BLOCK | SMTO_ABORTIFHUNG, HitTestTimeoutMs, out res) == IntPtr.Zero)
                return int.MinValue;
            return (int)res.ToInt64();
        }

        private static void EndDrag(IntPtr h)
        {
            var d = drag;
            if (d == null || d.H != h) return;
            drag = null;
            bool alive = Native.IsWindow(h);
            // Esc ends the drag with the window back where it started: nothing was asked for, so no tile, no spring.
            bool cancelled = (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0;
            Native.RECT r;
            if (alive && Native.GetWindowRect(h, out r) &&
                r.Left == d.Start.Left && r.Top == d.Start.Top && r.Right == d.Start.Right && r.Bottom == d.Start.Bottom) cancelled = true;

            // Check the edge again with the pointer where it is now: the last frame may be stale.
            Zone z = Zone.None;
            Rect sysTile = Rect.Empty;
            System.Drawing.Rectangle sysWork = System.Drawing.Rectangle.Empty;
            if (!cancelled && alive && d.Zone != Zone.None && Settings.TilingPreview && d.Tileable && d.IsMove)
            {
                Native.POINT p;
                if (Native.GetCursorPos(out p)) z = ZoneAt(p, d.Zone, out sysTile, out sysWork);
            }
            if (z != Zone.None)
            {
                TileTo(h, TargetFor(z, sysTile, sysWork), 0);
                if (preview != null) preview.Settle();
                return;
            }
            if (preview != null) preview.Vanish();
            if (cancelled || !alive) return;
            if (d.IsMove && KeepBelowMenuBar(h)) return;   // pulled up under the menu bar: back down, no spring
            if (Settings.WindowSpring && d.IsMove && !Native.IsZoomed(h) && !Native.IsIconic(h)) StartSpring(d);
        }

        /// <summary>
        /// Like macOS: a window's title bar never stays under the menu bar (or above the top of its screen), where it
        /// couldn't be grabbed again. A window let go there slides down to sit just below it. True if it was moved.
        /// </summary>
        internal static bool KeepBelowMenuBar(IntPtr h)
        {
            if (!Native.IsWindow(h) || Native.IsZoomed(h) || Native.IsIconic(h)) return false;
            // Real pixels where possible, so screens at different scales line up (like TileTo).
            IntPtr old = DpiSpace.Enter();
            try
            {
                Native.RECT wr, fr;
                if (old != IntPtr.Zero)
                {
                    if (!Native.GetWindowRect(h, out wr)) return false;
                    fr = Native.FrameRect(h);
                    if (!DpiSpace.SaneInsets(wr, fr)) fr = wr;
                }
                else if (!DpiSpace.VisibleFrame(h, out wr, out fr)) return false;
                Native.RECT b, wa;
                if (!DpiSpace.Monitor(DpiSpace.MonitorFromRect(ref fr, 2 /* nearest */), out b, out wa)) return false;
                // Only a window whose top is above this screen's work area, but that is still on this screen.
                if (fr.Top >= wa.Top || fr.Bottom <= wa.Top || fr.Right <= wa.Left || fr.Left >= wa.Right) return false;
                // Partly up on a screen above this one: it's on its way across, not stuck.
                if (fr.Top < b.Top && DpiSpace.MonitorFromPoint(new Native.POINT { X = (fr.Left + fr.Right) / 2, Y = b.Top - 2 }, 0 /* none */) != IntPtr.Zero) return false;
                int dy = wa.Top - fr.Top;
                Native.SetWindowPos(h, IntPtr.Zero, wr.Left, wr.Top + dy, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_ASYNCWINDOWPOS);
                return true;
            }
            finally { DpiSpace.Leave(old); }
        }

        // ------------------------------------------------------------------ per-frame loop (drag + spring)
        private static void StartFrames()
        {
            if (frames) return;
            frames = true;
            CompositionTarget.Rendering += OnFrame;
            Smooth.Begin();
        }

        private static void StopFrames()
        {
            if (!frames) return;
            frames = false;
            CompositionTarget.Rendering -= OnFrame;
            Smooth.End();
        }

        private static void OnFrame(object sender, EventArgs e)
        {
            try
            {
                if (drag != null) TickDrag();
                if (spring != null) TickSpring();
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                drag = null; spring = null;
                if (preview != null) preview.Vanish();
            }
            if (drag == null && spring == null) StopFrames();
        }

        private static void TickDrag()
        {
            var d = drag;
            Native.RECT r;
            if (!Native.IsWindow(d.H) || !Native.GetWindowRect(d.H, out r))
            {
                // The window went away mid-drag: MOVESIZEEND may never come.
                drag = null;
                if (preview != null) preview.Vanish();
                return;
            }
            int w = r.Right - r.Left, ht = r.Bottom - r.Top;
            bool zoomed = Native.IsZoomed(d.H);
            if ((w != d.W || ht != d.Ht) && !zoomed && !d.WasZoomed) d.SizeChanges++;
            d.W = w; d.Ht = ht; d.WasZoomed = zoomed;

            double now = Now;
            d.Samples.Add(new Sample { T = now, X = r.Left, Y = r.Top });
            while (d.Samples.Count > 2 && d.Samples[0].T < now - 250) d.Samples.RemoveAt(0);

            Native.POINT p;
            if (!Native.GetCursorPos(out p)) return;
            Rect zr = Rect.Empty;
            System.Drawing.Rectangle work;
            Zone z = Zone.None;
            if (Settings.TilingPreview && d.Tileable && d.IsMove) z = ZoneAt(p, d.Zone, out zr, out work);
            if (z == d.Zone && (z == Zone.None || zr == d.ZoneRect)) return;
            d.Zone = z;
            d.ZoneRect = zr;
            if (z == Zone.None) { if (preview != null) preview.Shrink(p); return; }
            if (preview != null && preview.Dark != Theme.Dark)
            {
                // The theme changed since the frame was built: build it again in the new colours.
                try { preview.Close(); } catch (Exception ex) { Program.Log(ex); }
                preview = null;
            }
            if (preview == null) preview = new PreviewWindow();
            preview.Open(zr, p, d.H);
        }

        /// <summary>
        /// Which tile the pointer asks for, its rectangle and the screen's work area, all in Mac Look's own
        /// (system-DPI) pixels like the pointer and WinForms' screens: the space the preview frame is placed in.
        /// </summary>
        private static Zone ZoneAt(Native.POINT p, Zone current, out Rect rect, out System.Drawing.Rectangle work)
        {
            rect = Rect.Empty;
            work = System.Drawing.Rectangle.Empty;
            if (screens == null) return Zone.None;
            System.Windows.Forms.Screen scr = null;
            foreach (var s in screens) if (s.Bounds.Contains(p.X, p.Y)) { scr = s; break; }
            if (scr == null) return Zone.None;
            var b = scr.Bounds;
            Zone z = Zone.None;
            // An edge shared with another screen is just a way across, not a place to tile.
            if (p.X - b.Left <= Reach(current, Zone.Left) && !ScreenAt(b.Left - 2, p.Y)) z = Zone.Left;
            else if (b.Right - 1 - p.X <= Reach(current, Zone.Right) && !ScreenAt(b.Right + 1, p.Y)) z = Zone.Right;
            else if (p.Y - b.Top <= Reach(current, Zone.Fill) && !ScreenAt(p.X, b.Top - 2)) z = Zone.Fill;
            if (z == Zone.None) return z;

            var wa = scr.WorkingArea;
            rect = TileRect(z, new Rect(wa.Left, wa.Top, wa.Width, wa.Height), DpiScale);
            if (rect.IsEmpty) return Zone.None;
            work = wa;
            return z;
        }

        /// <summary>The tile for zone z in a work area (any pixel space; scale = that screen's pixels per DIP).</summary>
        private static Rect TileRect(Zone z, Rect wa, double scale)
        {
            double g = Math.Round(GapDip * scale), half = Math.Floor(wa.Width / 2.0);
            double x, w;
            if (z == Zone.Left) { x = wa.Left + g; w = half - g - g / 2; }
            else if (z == Zone.Right) { x = wa.Left + half + g / 2; w = wa.Width - half - g - g / 2; }
            else { x = wa.Left + g; w = wa.Width - 2 * g; }
            double ht = wa.Height - 2 * g;
            // Checked before building the Rect: a negative size would throw.
            if (w < 100 || ht < 100) return Rect.Empty;
            return new Rect(x, wa.Top + g, w, ht);
        }

        /// <summary>
        /// The tile for a released window. The zone was chosen in Mac Look's own pixels (matching the preview);
        /// the window is then placed in real pixels, where DWM's visible frame lives, so the two never mix on a
        /// screen whose scale differs from the main one. Older Windows without per-thread DPI: the own-pixel tile.
        /// </summary>
        private static Target TargetFor(Zone z, Rect sysTile, System.Drawing.Rectangle sysWork)
        {
            var fallback = new Target { Z = z, Tile = sysTile, Work = new Rect(sysWork.Left, sysWork.Top, sysWork.Width, sysWork.Height), Physical = false };
            IntPtr old = DpiSpace.Enter();
            if (old == IntPtr.Zero) return fallback;
            try
            {
                Native.POINT p;
                Native.RECT b, w;
                if (!Native.GetCursorPos(out p)) return fallback;
                IntPtr mon = DpiSpace.MonitorFromPoint(p, DpiSpace.MONITOR_DEFAULTTONEAREST);
                if (!DpiSpace.Monitor(mon, out b, out w)) return fallback;
                double s = DpiSpace.MonitorScale(mon);
                var wa = new Rect(w.Left, w.Top, Math.Max(0, w.Right - w.Left), Math.Max(0, w.Bottom - w.Top));
                var tile = TileRect(z, wa, s > 0 ? s : 1);
                if (tile.IsEmpty) return fallback;
                return new Target { Z = z, Tile = tile, Work = wa, Physical = true };
            }
            finally { DpiSpace.Leave(old); }
        }

        private static int Reach(Zone current, Zone z) { return current == z ? EdgeKeepPx : EdgePx; }

        private static bool ScreenAt(int x, int y)
        {
            foreach (var s in screens) if (s.Bounds.Contains(x, y)) return true;
            return false;
        }

        private static double dpiScale;
        private static double DpiScale
        {
            get
            {
                if (dpiScale <= 0)
                {
                    try { using (var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero)) dpiScale = g.DpiX / 96.0; }
                    catch { dpiScale = 1; }
                }
                return dpiScale;
            }
        }

        /// <summary>Launcher.Later that logs instead of letting an exception out of the timer.</summary>
        private static void Later(int ms, Action a)
        {
            Launcher.Later(ms, () => { try { a(); } catch (Exception ex) { Program.Log(ex); } });
        }

        /// <summary>
        /// The window rectangle and its visible frame, in the target's pixel space (the caller has entered the
        /// DPI scope when target.Physical). Outside the scope the inset correction is only used when it looks sane.
        /// </summary>
        private static bool Frame(IntPtr h, bool physical, out Native.RECT wr, out Native.RECT fr)
        {
            if (!physical) return DpiSpace.VisibleFrame(h, out wr, out fr);
            fr = new Native.RECT();
            if (!Native.GetWindowRect(h, out wr)) return false;
            fr = Native.FrameRect(h);
            return true;
        }

        /// <summary>Puts the window's visible frame exactly on the tile (the invisible resize borders hang outside it).</summary>
        private static void TileTo(IntPtr h, Target target, int attempt)
        {
            if (!Native.IsWindow(h)) return;
            if (Native.IsZoomed(h))
            {
                // Posted, not sent: a hung app must not freeze Mac Look. Measure once it has really restored.
                if (attempt == 0) Native.ShowWindowAsync(h, Native.SW_RESTORE);
                if (attempt < 6) Later(50, () => TileTo(h, target, attempt + 1));
                return;
            }
            IntPtr old = IntPtr.Zero;
            if (target.Physical && (old = DpiSpace.Enter()) == IntPtr.Zero) return;
            try
            {
                Native.RECT wr, fr;
                if (!Frame(h, target.Physical, out wr, out fr)) return;
                int l = fr.Left - wr.Left, t = fr.Top - wr.Top, rr = wr.Right - fr.Right, bb = wr.Bottom - fr.Bottom;
                var zone = target.Tile;
                int x = (int)Math.Round(zone.X), y = (int)Math.Round(zone.Y);
                int w = (int)Math.Round(zone.Width), ht = (int)Math.Round(zone.Height);
                // Async: a hung app must not freeze Mac Look.
                Native.SetWindowPos(h, IntPtr.Zero, x - l, y - t, w + l + rr, ht + t + bb, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_ASYNCWINDOWPOS);
            }
            finally { if (target.Physical) DpiSpace.Leave(old); }
            Later(SettleCheckMs, () => FitTile(h, target));
        }

        /// <summary>
        /// A window with a minimum size bigger than the tile comes out larger and would run off the screen edge:
        /// once it has settled, slide it so its screen-edge side sits on the tile and all of it is on the work area.
        /// </summary>
        private static void FitTile(IntPtr h, Target target)
        {
            if (!Native.IsWindow(h) || Native.IsZoomed(h) || Native.IsIconic(h)) return;
            var d = drag;
            if (d != null && d.H == h) return;   // picked up again: the user is in charge
            IntPtr old = IntPtr.Zero;
            if (target.Physical && (old = DpiSpace.Enter()) == IntPtr.Zero) return;
            try
            {
                Native.RECT wr, fr;
                if (!Frame(h, target.Physical, out wr, out fr)) return;
                var tile = target.Tile;
                var wa = target.Work;
                int fw = fr.Right - fr.Left, fh = fr.Bottom - fr.Top;
                bool wide = fw > tile.Width + 1, tall = fh > tile.Height + 1;
                if (!wide && !tall) return;   // it fits: nothing to do
                // Something else moved it since (an app, a snapping tool): leave it alone.
                if (Math.Abs(fr.Left - tile.Left) > 2 || Math.Abs(fr.Top - tile.Top) > 2) return;
                double x = fr.Left, y = fr.Top;
                if (wide) x = target.Z == Zone.Right ? tile.Right - fw : tile.Left;
                // Then onto the work area, the left / top edge winning if it can't all fit.
                if (x + fw > wa.Right) x = wa.Right - fw;
                if (x < wa.Left) x = wa.Left;
                if (y + fh > wa.Bottom) y = wa.Bottom - fh;
                if (y < wa.Top) y = wa.Top;
                int dx = (int)Math.Round(x) - fr.Left, dy = (int)Math.Round(y) - fr.Top;
                if (dx == 0 && dy == 0) return;
                Native.SetWindowPos(h, IntPtr.Zero, wr.Left + dx, wr.Top + dy, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_ASYNCWINDOWPOS);
            }
            finally { if (target.Physical) DpiSpace.Leave(old); }
        }

        // ------------------------------------------------------------------ release spring
        private static void StartSpring(Drag d)
        {
            Native.RECT r;
            if (!Native.GetWindowRect(d.H, out r)) return;
            double now = Now;
            Sample first = new Sample { T = -1 };
            foreach (var s in d.Samples) if (s.T >= now - VelocityWindowMs) { first = s; break; }
            if (first.T < 0) return;
            double dt = (now - first.T) / 1000.0;
            if (dt < 0.02) return;
            double vx = (r.Left - first.X) / dt, vy = (r.Top - first.Y) / dt;
            double speed = Math.Sqrt(vx * vx + vy * vy);
            if (speed < SpringMinSpeed) return;
            double amp = Math.Min(SpringMaxPx, speed * SpringPxPerSpeed);
            if (amp < SpringMinPx) return;
            double dx = vx / speed * amp, dy = vy / speed * amp;

            // Never for a window hanging off a screen (or one the glide would push off it).
            if (!SpringFits(d.H, dx, dy)) return;

            spring = new Spring { H = d.H, X0 = r.Left, Y0 = r.Top, W = r.Right - r.Left, Ht = r.Bottom - r.Top, Dx = dx, Dy = dy, Start = now };
            StartFrames();
        }

        /// <summary>
        /// Is the window's visible frame on one screen's work area, at rest and at the peak of the glide?
        /// Checked in real pixels (DWM's frame and the monitor in the same space); dx / dy are in Mac Look's own
        /// pixels and are scaled by that screen's DPI. Older Windows: own pixels, with a sanity-checked frame.
        /// </summary>
        private static bool SpringFits(IntPtr h, double dx, double dy)
        {
            double sys = DpiScale;   // read before switching: it must be the system DPI
            Native.RECT fr;
            double k = 1;
            IntPtr old = DpiSpace.Enter();
            try
            {
                if (old != IntPtr.Zero)
                {
                    fr = Native.FrameRect(h);
                    double s = DpiSpace.MonitorScale(DpiSpace.MonitorFromRect(ref fr, DpiSpace.MONITOR_DEFAULTTONEAREST));
                    if (s > 0 && sys > 0) k = s / sys;
                }
                else
                {
                    Native.RECT wr;
                    if (!DpiSpace.VisibleFrame(h, out wr, out fr)) return false;
                }
                var peak = fr;
                int ox = (int)Math.Round(dx * k), oy = (int)Math.Round(dy * k);
                peak.Left += ox; peak.Right += ox; peak.Top += oy; peak.Bottom += oy;
                return DpiSpace.InWorkArea(fr) && DpiSpace.InWorkArea(peak);
            }
            finally { DpiSpace.Leave(old); }
        }

        /// <summary>How far along the overshoot the window is (0 = rest, 1 = full overshoot) t ms after release.</summary>
        private static double SpringCurve(double t)
        {
            if (t < GlideMs)
            {
                double q = 1 - t / GlideMs;
                return 1 - q * q;   // keeps gliding, slowing down
            }
            // Then a damped spring pulls it back to where it was let go.
            double s = (t - GlideMs) / 1000.0;
            double wd = SpringOmega * Math.Sqrt(1 - SpringDamping * SpringDamping);
            return Math.Exp(-SpringDamping * SpringOmega * s) * (Math.Cos(wd * s) + SpringDamping * SpringOmega / wd * Math.Sin(wd * s));
        }

        private static void TickSpring()
        {
            var s = spring;
            Native.RECT r;
            if (!Native.IsWindow(s.H) || Native.IsIconic(s.H) || Native.IsZoomed(s.H) || !Native.GetWindowRect(s.H, out r)) { spring = null; return; }
            // Something else resized or moved it (an app, a snapping tool): let go at once.
            if (r.Right - r.Left != s.W || r.Bottom - r.Top != s.Ht ||
                Math.Abs(r.Left - s.X0) > SpringMaxPx + 4 || Math.Abs(r.Top - s.Y0) > SpringMaxPx + 4) { spring = null; return; }
            double t = Now - s.Start;
            int x = s.X0, y = s.Y0;
            bool done = t >= GlideMs + SettleMs;
            if (!done)
            {
                double k = SpringCurve(t);
                x += (int)Math.Round(s.Dx * k);
                y += (int)Math.Round(s.Dy * k);
            }
            if (x != r.Left || y != r.Top)
                Native.SetWindowPos(s.H, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_ASYNCWINDOWPOS);
            if (done) spring = null;
        }

        // ------------------------------------------------------------------ the glass preview frame
        /// <summary>
        /// The frosted frame showing where the window will land. Click-through, never activated, not in Alt+Tab,
        /// and kept just below the dragged window so the window stays on top of it.
        /// </summary>
        private class PreviewWindow : Window
        {
            [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
            private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
            private const long WS_EX_TRANSPARENT = 0x20;
            private const double MarginDip = 56, Radius = 12, Tiny = 0.06;
            private const double OpenMs = 240, CloseMs = 170, SettleFadeMs = 230, FrostFadeMs = 110;

            private readonly Grid panel = new Grid();
            private readonly Border frost;
            private readonly ScaleTransform zoom = new ScaleTransform(Tiny, Tiny);
            private IntPtr hwnd;
            private double scale = 1;
            private Rect zone = Rect.Empty;
            private int generation;
            public readonly bool Dark = Theme.Dark;

            public PreviewWindow()
            {
                WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
                ShowInTaskbar = false; ShowActivated = false; Topmost = false; ResizeMode = ResizeMode.NoResize;
                Focusable = false; IsHitTestVisible = false;

                bool dark = Dark;
                var cr = new CornerRadius(Radius);
                var tint = new Border { CornerRadius = cr, Background = new SolidColorBrush(dark ? Color.FromArgb(150, 40, 40, 44) : Color.FromArgb(120, 250, 250, 252)) };
                frost = new Border { CornerRadius = cr, Opacity = 0 };
                var wash = new Border
                {
                    CornerRadius = cr,
                    Background = new LinearGradientBrush(
                        dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(90, 255, 255, 255),
                        dark ? Color.FromArgb(14, 255, 255, 255) : Color.FromArgb(36, 255, 255, 255), 90)
                };
                var outer = new Border { CornerRadius = cr, BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(dark ? (byte)110 : (byte)40, 0, 0, 0)) };
                var inner = new Border
                {
                    CornerRadius = new CornerRadius(Radius - 1), Margin = new Thickness(1), BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(70, 255, 255, 255) : Color.FromArgb(170, 255, 255, 255))
                };
                panel.Children.Add(frost);
                panel.Children.Add(tint);
                panel.Children.Add(wash);
                panel.Children.Add(outer);
                panel.Children.Add(inner);
                panel.Margin = new Thickness(MarginDip);
                panel.RenderTransform = zoom;
                panel.Opacity = 0;
                panel.Effect = new DropShadowEffect { BlurRadius = 30, ShadowDepth = 8, Direction = 270, Opacity = dark ? 0.45 : 0.28, Color = Colors.Black };
                Content = panel;

                SourceInitialized += (s, e) =>
                {
                    hwnd = new WindowInteropHelper(this).Handle;
                    scale = HwndSource.FromHwnd(hwnd).CompositionTarget.TransformToDevice.M11;
                    long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
                    // Click-through, never focused, not in Alt+Tab.
                    Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));
                    // Our own frame stays out of the screen pictures the frost is made from (Windows 10 2004+).
                    try { if (Native.CanExcludeFromCapture) SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE); } catch { }
                };
                new WindowInteropHelper(this).EnsureHandle();
            }

            /// <summary>Spring open from the pointer to fill the tile (physical pixels), just below the dragged window.</summary>
            public void Open(Rect tile, Native.POINT p, IntPtr below)
            {
                generation++;
                bool fresh = !IsVisible || panel.Opacity < 0.05;
                if (tile != zone)
                {
                    zone = tile;
                    Left = tile.X / scale - MarginDip; Top = tile.Y / scale - MarginDip;
                    Width = tile.Width / scale + 2 * MarginDip; Height = tile.Height / scale + 2 * MarginDip;
                    frost.BeginAnimation(OpacityProperty, null);
                    frost.Opacity = 0;
                    frost.Background = null;
                    LoadFrost(tile);
                    fresh = true;
                }
                double w = tile.Width / scale, h = tile.Height / scale;
                zoom.CenterX = Math.Max(0, Math.Min(w, (p.X - tile.X) / scale));
                zoom.CenterY = Math.Max(0, Math.Min(h, (p.Y - tile.Y) / scale));
                if (fresh)
                {
                    zoom.BeginAnimation(ScaleTransform.ScaleXProperty, null); zoom.ScaleX = Tiny;
                    zoom.BeginAnimation(ScaleTransform.ScaleYProperty, null); zoom.ScaleY = Tiny;
                    panel.BeginAnimation(OpacityProperty, null); panel.Opacity = 0;
                }
                if (!IsVisible) Show();
                // Right under the dragged window: it stays on top of its own preview.
                if (below != IntPtr.Zero)
                    Native.SetWindowPos(hwnd, below, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);

                var ease = new BackEase { Amplitude = 0.22, EasingMode = EasingMode.EaseOut };
                zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(OpenMs)) { EasingFunction = ease });
                zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(OpenMs)) { EasingFunction = ease });
                panel.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(OpenMs * 0.55)));
            }

            /// <summary>The pointer left the edge: shrink back toward it and fade.</summary>
            public void Shrink(Native.POINT p)
            {
                if (!IsVisible) return;
                int gen = ++generation;
                if (!zone.IsEmpty)
                {
                    zoom.CenterX = Math.Max(0, Math.Min(zone.Width / scale, (p.X - zone.X) / scale));
                    zoom.CenterY = Math.Max(0, Math.Min(zone.Height / scale, (p.Y - zone.Y) / scale));
                }
                var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
                zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(Tiny, TimeSpan.FromMilliseconds(CloseMs)) { EasingFunction = ease });
                zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(Tiny, TimeSpan.FromMilliseconds(CloseMs)) { EasingFunction = ease });
                FadeOut(CloseMs, gen);
            }

            /// <summary>The window landed on the tile: the frame just melts away behind it.</summary>
            public void Settle()
            {
                if (!IsVisible) return;
                int gen = ++generation;
                // Finish growing (a quick release can come mid-spring) while fading.
                zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(SettleFadeMs * 0.6)));
                zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(SettleFadeMs * 0.6)));
                FadeOut(SettleFadeMs, gen);
            }

            /// <summary>Gone right now (a new drag started, or tiling was switched off).</summary>
            public void Vanish()
            {
                generation++;
                zone = Rect.Empty;
                panel.BeginAnimation(OpacityProperty, null);
                panel.Opacity = 0;
                if (IsVisible) Hide();
            }

            private void FadeOut(double ms, int gen)
            {
                var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
                a.Completed += (s, e) =>
                {
                    if (gen != generation) return;   // reopened meanwhile
                    zone = Rect.Empty;
                    if (IsVisible) Hide();
                };
                panel.BeginAnimation(OpacityProperty, a);
            }

            /// <summary>
            /// Frost: a heavily blurred picture of what's under the tile. Taken on a worker thread (a big screen
            /// grab takes a few ms) and faded in when ready; until then the plain tint shows.
            /// </summary>
            private void LoadFrost(Rect tile)
            {
                int x = (int)tile.X, y = (int)tile.Y, w = (int)tile.Width, h = (int)tile.Height;
                bool dark = Dark;
                var ui = Dispatcher;
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    BitmapSource img = null;
                    try
                    {
                        var snap = ScreenCapture.CaptureRegion(x, y, w, h);
                        if (snap != null) img = GlassFx.Backdrop(snap, 8, 6, dark ? 0.25 : 0.0);
                    }
                    catch (Exception ex) { Program.Log(ex); }
                    if (img == null) return;
                    ui.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            if (zone != tile) return;   // a different tile by now
                            var brush = new ImageBrush(img) { Stretch = Stretch.Fill };
                            brush.Freeze();
                            frost.Background = brush;
                            frost.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(FrostFadeMs)));
                        }
                        catch (Exception ex) { Program.Log(ex); }
                    }));
                });
            }
        }
    }

    /// <summary>
    /// Mac Look is system-DPI aware. On a screen whose scale differs from the main one, Windows hands it scaled
    /// ("virtualized") window, monitor and pointer coordinates, while DWM's visible-frame rectangle is always in
    /// real pixels, so mixing the two puts windows in the wrong place. Code that needs both switches this thread
    /// to per-monitor awareness for a moment (Enter / Leave), and then every number is in real pixels.
    /// Inside the scope: only plain queries and posted (async) moves. No WPF (it would lay out at the wrong
    /// scale), and no WinForms Screen: its cached list would remember real pixels and confuse everyone else.
    /// </summary>
    internal static class DpiSpace
    {
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr h);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(Native.POINT p, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromRect(ref Native.RECT r, uint flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
        [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int Size; public Native.RECT Monitor, Work; public uint Flags; }

        public const uint MONITOR_DEFAULTTONULL = 0, MONITOR_DEFAULTTONEAREST = 2;
        private static readonly IntPtr PerMonitorV2 = new IntPtr(-4), PerMonitorV1 = new IntPtr(-3);
        private const int MaxInset = 48;   // invisible resize borders are ~7 px per 100 % of scale; more means mixed spaces
        private static bool unavailable;

        /// <summary>
        /// Switches this thread to per-monitor DPI awareness (v2 from Windows 10 1703, else v1 from 1607) and
        /// returns the previous context for Leave, or IntPtr.Zero if that isn't possible (older Windows).
        /// </summary>
        public static IntPtr Enter()
        {
            if (unavailable) return IntPtr.Zero;
            try
            {
                IntPtr old = SetThreadDpiAwarenessContext(PerMonitorV2);
                if (old == IntPtr.Zero) old = SetThreadDpiAwarenessContext(PerMonitorV1);
                if (old == IntPtr.Zero) unavailable = true;
                return old;
            }
            catch (EntryPointNotFoundException) { unavailable = true; return IntPtr.Zero; }
        }

        public static void Leave(IntPtr old)
        {
            if (old == IntPtr.Zero) return;
            try { SetThreadDpiAwarenessContext(old); } catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>The pointer in the coordinates a window expects in its messages (its own DPI awareness).</summary>
        public static bool CursorFor(IntPtr h, out Native.POINT p)
        {
            IntPtr old = IntPtr.Zero;
            if (!unavailable)
            {
                try
                {
                    IntPtr ctx = GetWindowDpiAwarenessContext(h);
                    if (ctx != IntPtr.Zero) old = SetThreadDpiAwarenessContext(ctx);
                }
                catch (EntryPointNotFoundException) { old = IntPtr.Zero; }
            }
            try { return Native.GetCursorPos(out p); }
            finally { Leave(old); }
        }

        /// <summary>A monitor's bounds and work area, in the calling thread's pixel space.</summary>
        public static bool Monitor(IntPtr mon, out Native.RECT bounds, out Native.RECT work)
        {
            bounds = new Native.RECT(); work = new Native.RECT();
            if (mon == IntPtr.Zero) return false;
            var mi = new MONITORINFO { Size = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(mon, ref mi)) return false;
            bounds = mi.Monitor; work = mi.Work;
            return true;
        }

        /// <summary>
        /// A monitor's real scale (1.0 = 96 DPI), or 0 if unknown. Only meaningful inside Enter / Leave:
        /// outside, a system-aware caller is told the system DPI for every monitor.
        /// </summary>
        public static double MonitorScale(IntPtr mon)
        {
            if (mon == IntPtr.Zero) return 0;
            try
            {
                uint x, y;
                return GetDpiForMonitor(mon, 0 /* MDT_EFFECTIVE_DPI */, out x, out y) == 0 && x > 0 ? x / 96.0 : 0;
            }
            catch (DllNotFoundException) { return 0; }
            catch (EntryPointNotFoundException) { return 0; }
        }

        /// <summary>Is r entirely on one monitor's work area (in the calling thread's pixel space)?</summary>
        public static bool InWorkArea(Native.RECT r)
        {
            Native.RECT b, w;
            if (!Monitor(MonitorFromRect(ref r, MONITOR_DEFAULTTONULL), out b, out w)) return false;
            return r.Left >= w.Left && r.Top >= w.Top && r.Right <= w.Right && r.Bottom <= w.Bottom;
        }

        /// <summary>
        /// Window rectangle and visible frame in the calling thread's pixel space. Outside the scope (older
        /// Windows) the frame is real pixels and the rectangle may be scaled: if the insets between them don't
        /// look like resize borders, the screen's scale differs from ours and the frame is not used (fr = wr).
        /// </summary>
        public static bool VisibleFrame(IntPtr h, out Native.RECT wr, out Native.RECT fr)
        {
            fr = new Native.RECT();
            if (!Native.GetWindowRect(h, out wr)) return false;
            fr = Native.FrameRect(h);
            if (!SaneInsets(wr, fr)) fr = wr;
            return true;
        }

        public static bool SaneInsets(Native.RECT wr, Native.RECT fr)
        {
            int l = fr.Left - wr.Left, t = fr.Top - wr.Top, r = wr.Right - fr.Right, b = wr.Bottom - fr.Bottom;
            return l >= 0 && t >= 0 && r >= 0 && b >= 0 && l <= MaxInset && t <= MaxInset && r <= MaxInset && b <= MaxInset;
        }

        /// <summary>
        /// The window's visible frame in Mac Look's own (system-DPI) pixels: the space WPF windows such as
        /// Stage Manager's flights are placed in. Call outside the scope.
        /// </summary>
        public static Rect AppFrame(IntPtr h)
        {
            Native.RECT ws;
            if (!Native.GetWindowRect(h, out ws)) return Rect.Empty;
            Native.RECT wp, fp;
            IntPtr old = Enter();
            if (old == IntPtr.Zero)
            {
                Native.RECT wr, fr;
                VisibleFrame(h, out wr, out fr);
                return Box(fr);
            }
            try
            {
                if (!Native.GetWindowRect(h, out wp)) return Box(ws);
                fp = Native.FrameRect(h);
            }
            finally { Leave(old); }
            return MapFrame(ws, wp, fp);
        }

        /// <summary>
        /// Maps part of a window given in real pixels (wp = its window rectangle there, part = e.g. the visible
        /// frame) into another space where the same window rectangle is ws, by plain proportion.
        /// </summary>
        public static Rect MapFrame(Native.RECT ws, Native.RECT wp, Native.RECT part)
        {
            double pw = wp.Right - wp.Left, ph = wp.Bottom - wp.Top;
            if (pw <= 0 || ph <= 0) return Box(ws);
            double kx = (ws.Right - ws.Left) / pw, ky = (ws.Bottom - ws.Top) / ph;
            return new Rect(ws.Left + (part.Left - wp.Left) * kx, ws.Top + (part.Top - wp.Top) * ky,
                Math.Max(1, (part.Right - part.Left) * kx), Math.Max(1, (part.Bottom - part.Top) * ky));
        }

        public static Rect Box(Native.RECT r)
        {
            return new Rect(r.Left, r.Top, Math.Max(1, r.Right - r.Left), Math.Max(1, r.Bottom - r.Top));
        }
    }
}
