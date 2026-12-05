using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MacLook
{
    /// <summary>
    /// Keeps a glass surface (the Dock, the menu bar, System Settings) refracting what is really behind it,
    /// instead of a photo of the desktop taken when it appeared.
    ///
    /// The trick: for the few milliseconds of a screen grab, our window is excluded from capture
    /// (SetWindowDisplayAffinity WDA_EXCLUDEFROMCAPTURE), so the grab shows what is underneath it. It never
    /// leaves the screen, so nothing flickers for the person in front of it. But screen recorders and
    /// streams use the same capture, so grabs are kept rare: only when a window moves, appears or goes
    /// away near the surface (up to 15 a second while that happens), plus a slow refresh every few seconds
    /// for things that change without moving (a video, a live wallpaper). Mac Look's own screen grabs wait
    /// for ours to finish (ScreenCapture.Gate), so its screenshots always include the bars.
    /// </summary>
    internal class LiveGlass
    {
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
        [DllImport("dwmapi.dll")] private static extern int DwmFlush();
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Native.RECT r);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);

        private const uint WDA_NONE = 0, WDA_EXCLUDEFROMCAPTURE = 0x11;
        private const int TickMs = 66;          // at most ~15 grabs a second, while windows move nearby
        private const int IdleRefreshMs = 3000; // otherwise, now and then (videos, live wallpapers) ...
        private const int MaxIdleRefreshMs = 60000; // ... less and less often while nothing behind changes, down to this
        private const int Margin = 48;          // extra pixels around the surface, for the blur and the bent edge

        private const uint EVENT_SYSTEM_FOREGROUND = 3, EVENT_SYSTEM_MINIMIZEEND = 0x17;
        private const uint EVENT_OBJECT_DESTROY = 0x8001, EVENT_OBJECT_HIDE = 0x8003, EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        private const uint WINEVENT_SKIPOWNPROCESS = 2;

        /// <summary>This Windows can't exclude a window from capture (before Windows 10 2004): use desktop photos.</summary>
        public static bool Unsupported { get { return refused || !Native.CanExcludeFromCapture; } }

        /// <summary>Screen grabs taken so far (each one briefly takes the surfaces out of screen capture).</summary>
        public static int Grabs { get { return grabs; } }
        private static int grabs;
        private static bool refused;

        private static readonly List<LiveGlass> all = new List<LiveGlass>();
        private static readonly List<IntPtr> hooks = new List<IntPtr>();
        private static Native.WinEventDelegate hookProc;

        private readonly Window win;
        private readonly Border target;
        private readonly Func<GlassStyle> style;
        private readonly Func<bool> active;
        private readonly DispatcherTimer timer;
        private IntPtr hwnd;
        private bool busy, dirty = true;
        private long lastSig;          // UI thread only
        private int generation;        // bumped by Invalidate, so a grab already in flight can't undo it
        private Native.RECT placed, grabbedAt;   // where the surface is now / was at the last grab (screen px)
        private DateTime lastGrab = DateTime.MinValue;
        private int idleMs = IdleRefreshMs;   // grows while the idle grabs keep finding the same picture
        private Native.RECT watch;   // screen area whose changes matter to this surface

        public LiveGlass(Window win, Border target, Func<GlassStyle> style, Func<bool> active)
        {
            this.win = win; this.target = target; this.style = style; this.active = active;
            timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(TickMs) };
            timer.Tick += (s, e) => Tick();
        }

        /// <summary>False when live glass can't work on this PC (then the surfaces use a desktop photo).</summary>
        public bool Working { get { return !Unsupported; } }

        /// <summary>Is the glass picture wanted right now (false: only the brightness behind is, see Behind)?</summary>
        public Func<bool> GlassWanted;

        /// <summary>Told (on the UI thread) how bright what's behind the surface is, 0..255, whenever it changes.</summary>
        public Action<double> Behind;

        /// <summary>
        /// Other windows of ours to leave out of the grab too (the desktop widgets leave each other out, so a
        /// neighbour never shows up in a widget's blurred edge).
        /// </summary>
        public Func<IntPtr[]> AlsoExclude;

        /// <summary>
        /// The surface sits under every app window (the desktop widgets): apps moving around are in front of it and
        /// can't change what's behind it, so they don't make it grab again. Every grab briefly takes the surfaces out
        /// of screen capture, which on some PCs shows as a flicker, so the fewer the better.
        /// </summary>
        public bool BehindApps;

        /// <summary>It has put a picture of its own on the surface (until then the surface needs a photo).</summary>
        public bool HasFrame { get; private set; }

        public void Start()
        {
            if (!all.Contains(this)) all.Add(this);
            InstallHooks();
            dirty = true;
            timer.Start();
        }

        public void Stop()
        {
            timer.Stop();
            all.Remove(this);
        }

        /// <summary>Something changed on our side (theme, glass settings, size): render again on the next tick.</summary>
        public void Invalidate() { lastSig = 0; generation++; dirty = true; idleMs = IdleRefreshMs; }

        /// <summary>Re-grab everything soon (e.g. the wallpaper changed).</summary>
        public static void InvalidateAll() { foreach (var g in all) g.Invalidate(); }

        // ------------------------------------------------------------------ what changed nearby
        private static void InstallHooks()
        {
            if (hooks.Count > 0 || Program.Headless) return;
            hookProc = OnWinEvent;
            hooks.Add(Native.SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, hookProc, 0, 0, WINEVENT_SKIPOWNPROCESS));
            hooks.Add(Native.SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE, IntPtr.Zero, hookProc, 0, 0, WINEVENT_SKIPOWNPROCESS));
            hooks.Add(Native.SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, hookProc, 0, 0, WINEVENT_SKIPOWNPROCESS));
        }

        public static void Shutdown()
        {
            foreach (var h in hooks) if (h != IntPtr.Zero) Native.UnhookWinEvent(h);
            hooks.Clear();
            foreach (var g in all.ToArray()) g.timer.Stop();
        }

        // Where app windows last were, so a window that hides or closes (and has no rect any more) can still be
        // placed. Only top-level windows are tracked: controls inside apps don't change what's behind the glass.
        private static readonly Dictionary<IntPtr, Native.RECT> known = new Dictionary<IntPtr, Native.RECT>();
        private const int MaxKnown = 4000;

        private static void OnWinEvent(IntPtr hook, uint ev, IntPtr h, int idObject, int idChild, uint thread, uint time)
        {
            // Called from inside the message loop: nothing may escape from here.
            try
            {
                if (idObject != 0 || h == IntPtr.Zero || all.Count == 0) return;
                Native.RECT r;
                if (ev == EVENT_OBJECT_DESTROY || ev == EVENT_OBJECT_HIDE)
                {
                    // Gone: only windows we saw on screen matter (not tooltips, controls, hidden helpers).
                    if (!known.TryGetValue(h, out r)) return;
                    known.Remove(h);
                }
                else
                {
                    if (GetAncestor(h, 2 /* GA_ROOT */) != h) return;
                    if (!GetWindowRect(h, out r) || r.Right <= r.Left) return;
                    if (known.Count > MaxKnown) known.Clear();
                    known[h] = r;
                }
                foreach (var g in all)
                {
                    if (g.dirty || g.BehindApps) continue;
                    if (r.Left < g.watch.Right && r.Right > g.watch.Left && r.Top < g.watch.Bottom && r.Bottom > g.watch.Top)
                        g.dirty = true;
                }
            }
            catch { }
        }

        // ------------------------------------------------------------------ grabbing and rendering
        private void Tick()
        {
            try
            {
                if (busy || Unsupported || !Settings.LiveGlass || !win.IsVisible || !active()) return;
                if (hwnd == IntPtr.Zero) hwnd = new WindowInteropHelper(win).Handle;
                if (hwnd == IntPtr.Zero) return;
                var src = PresentationSource.FromVisual(target);
                if (src == null || src.CompositionTarget == null || target.ActualWidth < 2 || target.ActualHeight < 2) return;
                var m = src.CompositionTarget.TransformToDevice;
                Point tl;
                try { tl = target.PointToScreen(new Point(0, 0)); } catch { return; }
                int x = (int)Math.Round(tl.X), y = (int)Math.Round(tl.Y);
                int w = (int)Math.Round(target.ActualWidth * m.M11), h = (int)Math.Round(target.ActualHeight * m.M22);
                double radius = target.CornerRadius.TopLeft * m.M11;

                // The surface itself moving (sliding in, zooming open, being dragged): wait until it has stopped,
                // then grab where it ended up. Our own windows raise no events, so this is how we notice.
                var now = new Native.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
                if (!Same(now, placed)) { placed = now; return; }
                bool asked = dirty || !Same(now, grabbedAt);
                if (!asked && (DateTime.Now - lastGrab).TotalMilliseconds < idleMs) return;
                var s = style();

                // Grab a little more than the surface (the blur and the curved edge look past it), kept on screen.
                var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
                int cx = Math.Max(vs.Left, x - Margin), cy = Math.Max(vs.Top, y - Margin);
                int cw = Math.Min(vs.Right, x + w + Margin) - cx, ch = Math.Min(vs.Bottom, y + h + Margin) - cy;
                if (cw < 2 || ch < 2) return;
                watch = new Native.RECT { Left = cx, Top = cy, Right = cx + cw, Bottom = cy + ch };

                // What we draw depends on the place, size and style too, not only on the pixels behind.
                long shape = ((((long)x * 31 + y) * 31 + w) * 31 + h) * 31 + (long)(radius * 10)
                             + (long)(s.Blur * 7919 + s.TintAmount * 100003 + s.Refraction * 1009 + s.Highlight * 101 + s.Tint);
                busy = true;
                dirty = false;
                lastGrab = DateTime.Now;
                grabbedAt = now;
                long prevSig = lastSig;
                int gen = generation;
                bool wantGlass = GlassWanted == null || GlassWanted();
                bool wantBrightness = Behind != null;
                IntPtr me = hwnd;
                IntPtr[] others = AlsoExclude == null ? null : AlsoExclude();
                var ui = win.Dispatcher;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    BitmapSource img = null;
                    bool failed = false;
                    long sig = 0;
                    double brightness = -1;
                    try
                    {
                        Pix pix = null;
                        // One grab at a time across Mac Look: its own screenshots must never see the bars hidden.
                        lock (ScreenCapture.Gate)
                        {
                            try
                            {
                                if (others != null) foreach (var o in others) SetWindowDisplayAffinity(o, WDA_EXCLUDEFROMCAPTURE);
                                if (!SetWindowDisplayAffinity(me, WDA_EXCLUDEFROMCAPTURE)) failed = true;
                                else
                                {
                                    Interlocked.Increment(ref grabs);
                                    DwmFlush();   // wait until the screen is composed without us
                                    pix = ScreenCapture.CaptureRegion(cx, cy, cw, ch);
                                }
                            }
                            finally
                            {
                                SetWindowDisplayAffinity(me, WDA_NONE);
                                if (others != null) foreach (var o in others) SetWindowDisplayAffinity(o, WDA_NONE);
                            }
                        }
                        if (pix != null)
                        {
                            sig = Signature(pix) ^ shape;
                            if (sig != prevSig)
                            {
                                if (wantGlass) img = GlassFx.Render(pix, x, y, w, h, radius, s);
                                if (wantBrightness) brightness = BrightnessBehind(pix, x, y, w, h);
                            }
                        }
                    }
                    catch (Exception ex) { Program.Log(ex); }

                    ui.BeginInvoke(new Action(() =>
                    {
                        busy = false;
                        if (failed)
                        {
                            if (refused) return;
                            // Windows refused: every surface goes back to the desktop photo.
                            refused = true;
                            Program.Log("Live glass isn't supported on this version of Windows; using a desktop photo instead");
                            Program.RefreshGlass();
                            return;
                        }
                        // Remember what's on show, unless an Invalidate came in meanwhile (then render again next time).
                        if (sig != 0 && gen == generation) lastSig = sig;
                        // Nothing changed behind it since last time: look again less often (a video or a live
                        // wallpaper keeps changing, so it stays at the quick refresh).
                        if (sig != 0) idleMs = sig == prevSig ? Math.Min(MaxIdleRefreshMs, idleMs * 2) : IdleRefreshMs;
                        if (brightness >= 0 && Behind != null) { try { Behind(brightness); } catch (Exception ex) { Program.Log(ex); } }
                        if (img == null) return;
                        var brush = new ImageBrush(img) { Stretch = Stretch.Fill };
                        brush.Freeze();
                        target.Background = brush;
                        HasFrame = true;
                    }));
                });
            }
            catch (Exception ex) { busy = false; Program.Log(ex); }
        }

        /// <summary>Average brightness (0..255) of the part of the grab right behind the surface.</summary>
        public static double BrightnessBehind(Pix p, int x, int y, int w, int h)
        {
            double sum = 0;
            int n = 0;
            int stepX = Math.Max(1, w / 160), stepY = Math.Max(1, h / 12);
            for (int j = Math.Max(0, y - p.Y); j < Math.Min(p.H, y - p.Y + h); j += stepY)
                for (int i = Math.Max(0, x - p.X); i < Math.Min(p.W, x - p.X + w); i += stepX)
                {
                    int c = p.D[j * p.W + i];
                    sum += 0.2126 * ((c >> 16) & 0xFF) + 0.7152 * ((c >> 8) & 0xFF) + 0.0722 * (c & 0xFF);
                    n++;
                }
            return n == 0 ? 128 : sum / n;
        }

        private static bool Same(Native.RECT a, Native.RECT b)
        {
            return a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;
        }

        /// <summary>A cheap fingerprint of the grabbed pixels (a few thousand samples).</summary>
        private static long Signature(Pix p)
        {
            long sig = 1469598103934665603L;
            int step = Math.Max(1, p.D.Length / 4096);
            for (int i = 0; i < p.D.Length; i += step)
            {
                // Ignore the lowest bits of each channel, so video noise / dithering doesn't count as a change.
                sig = (sig ^ (p.D[i] & 0xF8F8F8)) * 1099511628211L;
            }
            return sig;
        }
    }
}
