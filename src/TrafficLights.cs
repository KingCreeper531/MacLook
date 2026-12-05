using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace MacLook
{
    /// <summary>
    /// Mac-style close / minimize / zoom buttons on every app window.
    /// Each window gets its own small overlay that is *owned* by that window, so it sits right above it,
    /// moves up and down the stack with it, and is hidden by whatever covers the window.
    /// No code goes into other apps; clicks send the window its own close / minimize / maximize command.
    /// </summary>
    internal static class WindowButtons
    {
        private const uint EVENT_SYSTEM_FOREGROUND = 3, EVENT_SYSTEM_MOVESIZESTART = 0x0A, EVENT_SYSTEM_MOVESIZEEND = 0x0B, EVENT_SYSTEM_MINIMIZESTART = 0x16, EVENT_SYSTEM_MINIMIZEEND = 0x17;
        private const int TrackAfterMoveMs = 300;   // keep following a little after a window stops (snap / maximize settle)
        private const uint EVENT_OBJECT_DESTROY = 0x8001, EVENT_OBJECT_SHOW = 0x8002, EVENT_OBJECT_HIDE = 0x8003, EVENT_OBJECT_LOCATIONCHANGE = 0x800B, EVENT_OBJECT_NAMECHANGE = 0x800C;
        private const uint WINEVENT_SKIPOWNPROCESS = 2;
        private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
        private const int GWL_STYLE = -16;
        private const long WS_CHILD = 0x40000000;
        private const int SyncEveryMs = 300, SyncSoonMs = 15;

        private static readonly Dictionary<IntPtr, ButtonsOverlay> overlays = new Dictionary<IntPtr, ButtonsOverlay>();
        private static DispatcherTimer timer, soon;
        private static Native.WinEventDelegate proc;
        private static IntPtr sysHook, showHook, moveHook;
        private static bool running;

        // Windows being dragged, resized, snapped or maximized: their buttons are re-placed on every screen refresh.
        private static readonly Dictionary<ButtonsOverlay, DateTime> tracking = new Dictionary<ButtonsOverlay, DateTime>();
        private static bool frameLoop;

        private static void Track(IntPtr h, DateTime until)
        {
            ButtonsOverlay o;
            if (!overlays.TryGetValue(h, out o)) return;
            DateTime cur;
            if (!tracking.TryGetValue(o, out cur) || cur < until) tracking[o] = until;
            if (!frameLoop) { frameLoop = true; CompositionTarget.Rendering += OnFrame; Smooth.Begin(); }
        }

        private static void OnFrame(object sender, EventArgs e)
        {
            try
            {
                var now = DateTime.Now;
                foreach (var kv in tracking.ToList())
                {
                    if (kv.Key.IsClosed || now > kv.Value) { tracking.Remove(kv.Key); continue; }
                    kv.Key.Follow();
                }
            }
            catch (Exception ex) { Program.Log(ex); tracking.Clear(); }
            if (tracking.Count == 0) StopFrames();
        }

        private static void StopFrames()
        {
            if (!frameLoop) return;
            frameLoop = false;
            CompositionTarget.Rendering -= OnFrame;
            Smooth.End();
        }

        public static void Start()
        {
            if (running) Stop();
            running = true;
            proc = OnEvent;
            sysHook = Native.SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, proc, 0, 0, WINEVENT_SKIPOWNPROCESS);
            showHook = Native.SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE, IntPtr.Zero, proc, 0, 0, WINEVENT_SKIPOWNPROCESS);
            // Moves of ANY window, whoever moves it (the app itself, snapping tools, FancyZones...).
            // Filtered to windows with Mac buttons right at the top of OnEvent, so it stays cheap.
            moveHook = Native.SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_NAMECHANGE, IntPtr.Zero, proc, 0, 0, WINEVENT_SKIPOWNPROCESS);
            timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(SyncEveryMs) };
            timer.Tick += (s, e) => Sync();
            timer.Start();
            soon = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(SyncSoonMs) };
            soon.Tick += (s, e) => { soon.Stop(); Sync(); };
            SetActive(Native.GetForegroundWindow());
            Sync();
        }

        public static void Stop()
        {
            // After this nothing may touch other apps' windows again (a queued Sync would re-add overlays).
            running = false;
            if (timer != null) timer.Stop();
            if (soon != null) soon.Stop();
            foreach (var h in new[] { sysHook, showHook, moveHook }) if (h != IntPtr.Zero) Native.UnhookWinEvent(h);
            sysHook = showHook = moveHook = IntPtr.Zero;
            tracking.Clear();
            StopFrames();
            foreach (var h in overlays.Keys.ToList()) Remove(h);
        }

        /// <summary>Settings changed (Replace / Left / Off).</summary>
        public static void Refresh()
        {
            foreach (var h in overlays.Keys.ToList()) Remove(h);
            Sync();
        }

        private static void SyncSoon() { if (soon != null) { soon.Stop(); soon.Start(); } }

        /// <summary>A game or video left (or entered) fullscreen: the buttons follow right away, with the bars.</summary>
        public static void FullscreenChanged() { if (running) Sync(); }

        /// <summary>A window just became visible again (e.g. after its opening animation): place its buttons now.</summary>
        /// <summary>Mac buttons cover this window right now (Windows' own open/close animation stays off for it).</summary>
        public static bool Covers(IntPtr h) { return overlays.ContainsKey(h); }

        public static void Poke(IntPtr h)
        {
            if (!running) return;
            ButtonsOverlay o;
            if (overlays.TryGetValue(h, out o)) o.Position();
            SyncSoon();
        }

        private static void OnEvent(IntPtr hook, uint ev, IntPtr h, int idObject, int idChild, uint thread, uint time)
        {
            if (!running || idObject != 0 || h == IntPtr.Zero) return;
            if (ev == EVENT_OBJECT_LOCATIONCHANGE && !overlays.ContainsKey(h)) return;   // most move events: not ours
            if (ev == EVENT_OBJECT_NAMECHANGE && overlays.ContainsKey(h)) return;      // already covered
            // Called from inside the message loop: nothing may escape from here.
            try
            {
                ButtonsOverlay o;
                switch (ev)
                {
                    case EVENT_SYSTEM_FOREGROUND:
                        SetActive(h);
                        if (overlays.TryGetValue(h, out o)) o.Follow();   // be there the moment it comes forward
                        SyncSoon();
                        break;
                    case EVENT_OBJECT_NAMECHANGE:
                        // Some windows only get their title a moment after opening: cover them as soon as they do.
                        if ((Native.GetWindowLongPtr(h, GWL_STYLE).ToInt64() & WS_CHILD) == 0) SyncSoon();
                        break;
                    case EVENT_SYSTEM_MINIMIZESTART:
                        if (overlays.TryGetValue(h, out o)) o.HideOverlay();
                        break;
                    case EVENT_OBJECT_SHOW:
                        // Child controls appear all the time in every app; only top-level windows matter here.
                        if ((Native.GetWindowLongPtr(h, GWL_STYLE).ToInt64() & WS_CHILD) != 0) break;
                        SyncSoon();   // a new window: cover its buttons right away
                        break;
                    case EVENT_SYSTEM_MINIMIZEEND:
                        if (overlays.TryGetValue(h, out o)) o.Position();   // restored: buttons back immediately
                        SyncSoon();
                        break;
                    case EVENT_OBJECT_HIDE:
                    case EVENT_OBJECT_DESTROY:
                        if (overlays.ContainsKey(h)) Remove(h);
                        break;
                    case EVENT_OBJECT_LOCATIONCHANGE:
                        if (overlays.TryGetValue(h, out o)) { o.Follow(); Track(h, DateTime.Now.AddMilliseconds(TrackAfterMoveMs)); SettleLater(h); }
                        break;
                    case EVENT_SYSTEM_MOVESIZESTART:
                        Track(h, DateTime.MaxValue);   // follow every frame for the whole drag / resize
                        break;
                    case EVENT_SYSTEM_MOVESIZEEND:
                        if (overlays.TryGetValue(h, out o)) { o.Follow(); Track(h, DateTime.Now.AddMilliseconds(TrackAfterMoveMs)); }
                        ButtonsOverlay done;
                        if (overlays.TryGetValue(h, out done) && tracking.ContainsKey(done)) tracking[done] = DateTime.Now.AddMilliseconds(TrackAfterMoveMs);
                        SettleLater(h);
                        break;
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        // Moves per window: a window that has been still for a moment gets its buttons fully placed once more.
        private static readonly Dictionary<IntPtr, int> moveCount = new Dictionary<IntPtr, int>();
        private const int SettleMs = 90, SettleAgainMs = 350;

        /// <summary>
        /// After a window moves (dragged, maximized, tiled, snapped): once it has stopped, place its buttons again
        /// from scratch, and once more a little later. The per-frame follow only runs while the screen is redrawing
        /// and can miss the last step of a jump; without this the buttons could wait for the next round-up, or be
        /// left at the window's old spot.
        /// </summary>
        private static void SettleLater(IntPtr h)
        {
            int n; moveCount.TryGetValue(h, out n);
            moveCount[h] = ++n;
            foreach (int ms in new[] { SettleMs, SettleAgainMs })
                Launcher.Later(ms, () =>
                {
                    int now; ButtonsOverlay o;
                    if (!running || !moveCount.TryGetValue(h, out now) || now != n || !overlays.TryGetValue(h, out o)) return;
                    try { o.Position(); } catch (Exception ex) { Program.Log(ex); }
                    if (ms == SettleAgainMs) moveCount.Remove(h);
                });
        }

        private static void SetActive(IntPtr h)
        {
            if (h == IntPtr.Zero || WindowTracker.IsOwn(h)) return;   // our own menus / panels don't count
            foreach (var kv in overlays) kv.Value.SetActive(kv.Key == h);
        }

        private static void Sync()
        {
            if (!running) return;
            if (Settings.WindowButtons == "off")
            {
                foreach (var h in overlays.Keys.ToList()) Remove(h);
                return;
            }
            if (Program.IsFullscreen)
            {
                // Just hide them during a game / fullscreen video. Removing them meant rebuilding every one
                // afterwards, and Windows' own buttons showed meanwhile.
                foreach (var o2 in overlays.Values) o2.HideOverlay();
                return;
            }
            List<AppWindow> wins;
            try { wins = WindowTracker.Enumerate(); } catch { return; }
            IntPtr fg = Native.GetForegroundWindow();
            var alive = new HashSet<IntPtr>();
            foreach (var w in wins)
            {
                if (Native.IsIconic(w.Hwnd) || !Eligible(w.Hwnd)) continue;
                alive.Add(w.Hwnd);
                ButtonsOverlay o;
                if (!overlays.TryGetValue(w.Hwnd, out o))
                {
                    try
                    {
                        o = new ButtonsOverlay(w.Hwnd);
                        overlays[w.Hwnd] = o;
                        // Windows' own close animation would replay a picture with its old buttons; Mac Look's shows the Mac ones.
                        int on = 1;
                        Native.DwmSetWindowAttribute(w.Hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref on, 4);
                        IntPtr key = w.Hwnd;
                        // Closed on its own (e.g. its app window was destroyed, which destroys owned windows too):
                        // forget it, unless a newer overlay has already taken its place.
                        o.Closed += (s, e) =>
                        {
                            ButtonsOverlay cur;
                            if (overlays.TryGetValue(key, out cur) && cur == s) { overlays.Remove(key); RestoreTransitions(key); }
                        };
                    }
                    catch (Exception ex) { Program.Log(ex); continue; }
                }
                o.SetActive(w.Hwnd == fg);
                o.Position();
            }
            foreach (var h in overlays.Keys.ToList()) if (!alive.Contains(h)) Remove(h);
        }

        private static void Remove(IntPtr h)
        {
            ButtonsOverlay o;
            if (!overlays.TryGetValue(h, out o)) return;
            overlays.Remove(h);
            RestoreTransitions(h);
            try { o.Close(); } catch (Exception ex) { Program.Log(ex); }
        }

        private static void RestoreTransitions(IntPtr h)
        {
            if (!Native.IsWindow(h)) return;
            int off = 0;
            Native.DwmSetWindowAttribute(h, DWMWA_TRANSITIONS_FORCEDISABLED, ref off, 4);
        }

        public static bool Eligible(IntPtr h)
        {
            if (WindowTracker.IsOwn(h) || WindowTracker.IsShellWindow(h) || !Native.IsWindowVisible(h)) return false;
            long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return false;
            if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero && (ex & Native.WS_EX_APPWINDOW) == 0) return false;
            long style = Native.GetWindowLongPtr(h, GWL_STYLE).ToInt64();
            const long WS_CAPTION = 0xC00000, WS_SYSMENU = 0x80000;
            if ((style & WS_SYSMENU) == 0 && (style & WS_CAPTION) != WS_CAPTION) return false;
            return Native.GetWindowTextLength(h) > 0;
        }
    }

    /// <summary>
    /// What the Mac window buttons look like and where they go, shared by the live overlay and by the
    /// window pictures used for animations (WindowAnimator), so both always match.
    /// </summary>
    internal static class MacButtons
    {
        public const double Diameter = 12, Gap = 8, RightMargin = 14;
        public static readonly Color[] Fill = { Color.FromRgb(0xFF, 0x5F, 0x57), Color.FromRgb(0xFE, 0xBC, 0x2E), Color.FromRgb(0x28, 0xC8, 0x40) };
        public static readonly Color[] Rim = { Color.FromRgb(0xE0, 0x44, 0x3E), Color.FromRgb(0xDE, 0xA1, 0x23), Color.FromRgb(0x1A, 0xAB, 0x29) };
        /// <summary>The symbols shown on hover: each a deep shade of its own button, like macOS.</summary>
        public static readonly Color[] Glyph = { Color.FromRgb(0x4D, 0x00, 0x00), Color.FromRgb(0x99, 0x57, 0x00), Color.FromRgb(0x00, 0x65, 0x00) };

        /// <summary>Gray buttons of a background window, on a light or a dark title bar.</summary>
        public static Color InactiveFill(bool darkBar) { return darkBar ? Color.FromRgb(0x4D, 0x4D, 0x50) : Color.FromRgb(0xD3, 0xD3, 0xD6); }
        public static Color InactiveRim(bool darkBar) { return darkBar ? Color.FromRgb(0x40, 0x40, 0x43) : Color.FromRgb(0xC2, 0xC2, 0xC6); }

        /// <summary>A button held down: about a quarter darker.</summary>
        public static Color Pressed(Color c) { return Color.FromRgb((byte)(c.R * 0.74), (byte)(c.G * 0.74), (byte)(c.B * 0.74)); }

        /// <summary>Is a title bar of this colour dark (so the gray buttons on it should be the dark gray)?</summary>
        public static bool IsDark(Color c) { return 0.299 * c.R + 0.587 * c.G + 0.114 * c.B < 128; }

        // Symbols, drawn in a 12 x 12 box like the button (macOS Big Sur and later), on whole pixels at 100 %:
        // × close, − minimize, two arrows apart = full screen, two arrows together = back from full screen.
        // The × runs through pixel centres (3.5 to 8.5), so at 100 % each stroke is six whole pixels, even about the middle.
        private static readonly Geometry CloseShape = Frozen("M3.5,3.5 L8.5,8.5 M8.5,3.5 L3.5,8.5");
        private static readonly Geometry FullShape = Frozen("M3,3 L7.5,3 L3,7.5 Z M9,9 L4.5,9 L9,4.5 Z");
        private static readonly Geometry UnfullShape = Frozen("M5,5 L5,2 L2,5 Z M7,7 L7,10 L10,7 Z");
        private static readonly Dictionary<double, Geometry> minimizeAt = new Dictionary<double, Geometry>();

        private static Geometry Frozen(string s) { var g = Geometry.Parse(s); g.Freeze(); return g; }

        /// <summary>The minimize bar, one point thick, laid exactly on whole pixels at this screen scale.</summary>
        private static Geometry MinimizeShape(double scale)
        {
            if (scale <= 0) scale = 1;
            Geometry g;
            if (minimizeAt.TryGetValue(scale, out g)) return g;
            double px = Math.Max(1, Math.Round(scale));           // thickness in real pixels
            double top = Math.Floor(Diameter / 2 * scale - px / 2); // centred, the odd half pixel going up
            g = new RectangleGeometry(new Rect(3, top / scale, 6, px / scale));
            g.Freeze();
            minimizeAt[scale] = g;
            return g;
        }

        /// <summary>One button: a circle with its rim, and its symbol on top (hidden until hovered).</summary>
        public static Grid Light(int i, out Ellipse dot, out Path glyph)
        {
            var g = new Grid { Width = Diameter, Height = Diameter, Background = Brushes.Transparent, SnapsToDevicePixels = true };
            dot = new Ellipse { StrokeThickness = 0.5 };
            g.Children.Add(dot);
            glyph = new Path { Width = Diameter, Height = Diameter, Stretch = Stretch.None, Opacity = 0, IsHitTestVisible = false };
            if (i == 0) { glyph.StrokeThickness = 1.05; glyph.StrokeStartLineCap = PenLineCap.Round; glyph.StrokeEndLineCap = PenLineCap.Round; }
            g.Children.Add(glyph);
            return g;
        }

        /// <summary>
        /// Paints one button. color: red / yellow / green (else gray); symbol: show its symbol (the pointer is over the
        /// buttons); pressed: held down; zoomed: the window is maximized (green offers the way back); darkBar: the
        /// title bar underneath is dark (only matters for gray); scale: the screen's pixels per point.
        /// </summary>
        public static void Paint(int i, Ellipse dot, Path glyph, bool color, bool symbol, bool pressed, bool zoomed, bool darkBar, double scale)
        {
            Color fill = color ? Fill[i] : InactiveFill(darkBar), rim = color ? Rim[i] : InactiveRim(darkBar);
            if (pressed) { fill = Pressed(fill); rim = Pressed(rim); }
            dot.Fill = new SolidColorBrush(fill);
            dot.Stroke = new SolidColorBrush(rim);
            var ink = new SolidColorBrush(pressed ? Pressed(Glyph[i]) : Glyph[i]);
            glyph.Data = i == 0 ? CloseShape : i == 1 ? MinimizeShape(scale) : zoomed ? UnfullShape : FullShape;
            if (i == 0) { glyph.Stroke = ink; glyph.Fill = null; } else { glyph.Fill = ink; glyph.Stroke = null; }
            glyph.Opacity = symbol && color ? 1 : 0;
        }

        /// <summary>The three buttons in a window picture (GDI+), matching the live ones: fill and rim.</summary>
        public static void DrawPicture(System.Drawing.Graphics g, float x, float y, float s)
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var offsetWas = g.PixelOffsetMode;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;   // pixel centres, like WPF: same size, no halo
            float d = (float)(Diameter * s), gap = (float)(Gap * s), rim = Math.Max(0.5f, 0.5f * s);
            for (int i = 0; i < 3; i++)
            {
                float left = x + i * (d + gap);
                using (var br = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(Fill[i].R, Fill[i].G, Fill[i].B)))
                    g.FillEllipse(br, left, y, d, d);
                using (var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(Rim[i].R, Rim[i].G, Rim[i].B), rim))
                    g.DrawEllipse(pen, left + rim / 2, y + rim / 2, d - rim, d - rim);
            }
            g.PixelOffsetMode = offsetWas;
        }

        /// <summary>Where the three buttons start (left edge) in a caption area of x..x+w at scale s.</summary>
        public static float RowLeft(float x, float w, float s) { return x + w - (float)(RightMargin * s) - 3 * (float)(Diameter * s) - 2 * (float)(Gap * s); }

        // Title bar samples: this far left of the buttons (DIPs) ...
        private static readonly int[] SampleLeft = { 4, 16, 34 };
        // ... and this far above / below their middle.
        private static readonly int[] SampleDown = { -8, 0, 8 };
        public const int SampleReach = 34, SampleSpread = 8;

        /// <summary>Reads one pixel (any packed 0x??RRGGBB-style int); false when it can't be read.</summary>
        public delegate bool PixelReader(int x, int y, out int rgb);

        /// <summary>
        /// Most common of nine samples just left of the buttons (x = their left edge, y = their middle,
        /// scale = DPI factor), so an icon or hover highlight can't throw it off. The top byte is dropped.
        /// Returns false when no sample could be read.
        /// </summary>
        public static bool SampleTitleBar(int x, int y, double scale, PixelReader read, out int rgb)
        {
            rgb = 0;
            var counts = new Dictionary<int, int>();
            foreach (int ox in SampleLeft)
                foreach (int oy in SampleDown)
                {
                    int c;
                    if (!read(x - (int)(ox * scale), y + (int)(oy * scale), out c)) continue;
                    c &= 0xFFFFFF;
                    int n; counts.TryGetValue(c, out n); counts[c] = n + 1;
                }
            if (counts.Count == 0) return false;
            rgb = counts.OrderByDescending(kv => kv.Value).First().Key;
            return true;
        }
    }

    /// <summary>The red / yellow / green buttons for one window (gray when that window isn't active, like macOS).</summary>
    internal class ButtonsOverlay : Window
    {
        private const int SC_CLOSE = 0xF060, SC_MINIMIZE = 0xF020, SC_MAXIMIZE = 0xF030, SC_RESTORE = 0xF120;
        private const uint WM_SYSCOMMAND = 0x0112;
        private const int DWMWA_CAPTION_BUTTON_BOUNDS = 5, GWLP_HWNDPARENT = -8;

        private readonly IntPtr target;
        private readonly IntPtr self;
        private readonly double scale = 1;
        private int px, py, pw, ph;   // where the overlay currently is (physical pixels)
        private const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200, SWP_NOSENDCHANGING = 0x400;
        private readonly Ellipse[] dots = new Ellipse[3];
        private readonly Path[] symbols = new Path[3];
        private readonly StackPanel row;
        private readonly Border patch;
        private bool isActive, hover, sampled, closed, zoomed, pressedInside;
        private int pressed = -1;
        private Native.RECT lastRect;
        private DateTime lastSample = DateTime.MinValue, lastMove = DateTime.MinValue;

        public ButtonsOverlay(IntPtr target)
        {
            this.target = target;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;

            UseLayoutRounding = true;   // the circles land on whole pixels at every scale
            // Almost-clear background: the gaps between the buttons are part of the row, so the symbols don't blink
            // off while the pointer crosses from one button to the next (and a click there doesn't reach the app).
            row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) };
            patch = new Border { Child = row };
            for (int i = 0; i < 3; i++) row.Children.Add(Light(i));
            row.MouseEnter += (s, e) => { hover = true; Paint(); };
            row.MouseLeave += (s, e) => { if (pressed >= 0) return; hover = false; Paint(); };
            Content = patch;

            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            self = hwnd;
            scale = HwndSource.FromHwnd(hwnd).CompositionTarget.TransformToDevice.M11;
            long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));
            // Owned by the app window: always directly above it, never above other windows.
            Native.SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, target);
            Paint();
        }

        protected override void OnClosed(EventArgs e)
        {
            closed = true;
            base.OnClosed(e);
        }

        /// <summary>Hide() that is safe after the window was closed (e.g. destroyed together with its app window).</summary>
        public void HideOverlay()
        {
            if (!closed && IsVisible) Hide();
        }

        public bool IsClosed { get { return closed; } }

        private UIElement Light(int i)
        {
            Ellipse dot; Path glyph;
            var g = MacButtons.Light(i, out dot, out glyph);
            dots[i] = dot; symbols[i] = glyph;
            g.Margin = new Thickness(i == 0 ? 0 : MacButtons.Gap, 0, 0, 0);
            int index = i;
            // Like a Mac button: it darkens while held, lets go without acting if the pointer slides off first.
            g.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                pressed = index; pressedInside = true;
                g.CaptureMouse();
                Paint();
            };
            g.MouseMove += (s, e) =>
            {
                if (pressed != index) return;
                bool inside = Inside(g, e.GetPosition(g));
                if (inside != pressedInside) { pressedInside = inside; Paint(); }
            };
            g.LostMouseCapture += (s, e) => { if (pressed == index) { pressed = -1; hover = row.IsMouseOver; Paint(); } };
            g.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                bool act = pressed == index && Inside(g, e.GetPosition(g));
                pressed = -1;
                if (g.IsMouseCaptured) g.ReleaseMouseCapture();
                hover = row.IsMouseOver;
                Paint();
                if (act) Press(index);
            };
            return g;
        }

        private static bool Inside(FrameworkElement g, Point p) { return p.X >= 0 && p.Y >= 0 && p.X <= g.ActualWidth && p.Y <= g.ActualHeight; }

        /// <summary>What a click on button i does: close, minimize, or maximize / restore.</summary>
        internal void Press(int i)
        {
            int sc = i == 0 ? SC_CLOSE : i == 1 ? SC_MINIMIZE : (Native.IsZoomed(target) ? SC_RESTORE : SC_MAXIMIZE);
            if (sc == SC_CLOSE) WindowAnimator.CloseClicked(target);         // its picture goes up now: no gap when it vanishes
            else if (sc == SC_MINIMIZE) WindowAnimator.SnapshotNow(target);  // the animation shows it as it is right now
            Native.PostMessage(target, WM_SYSCOMMAND, new IntPtr(sc), IntPtr.Zero);
        }

        /// <summary>
        /// Colored, or (with "Gray buttons on background windows", like macOS) only on the active or hovered window.
        /// The symbols show while the pointer is anywhere over the three; the gray matches the app's own title bar.
        /// </summary>
        private void Paint()
        {
            bool color = isActive || hover || pressed >= 0 || !Settings.GrayInactiveButtons;
            var bar = patch.Background as SolidColorBrush;
            bool darkBar = bar != null && bar.Color.A > 0 ? MacButtons.IsDark(bar.Color) : Theme.Dark;
            zoomed = Native.IsZoomed(target);
            for (int i = 0; i < 3; i++)
                MacButtons.Paint(i, dots[i], symbols[i], color, hover || pressed >= 0, pressed == i && pressedInside, zoomed, darkBar, scale);
        }

        /// <summary>Self-test: paint as if active / hovered / holding button p (-1 none), without a mouse.</summary>
        internal void TestState(bool active, bool hovered, int p)
        {
            isActive = active; hover = hovered; pressed = p; pressedInside = p >= 0;
            Paint();
        }

        public void SetActive(bool a)
        {
            if (a == isActive) return;
            isActive = a;
            Paint();
            // The title bar changes colour when a window gains / loses focus. Re-check right away and again as
            // it finishes repainting, so the patch never sits there in the old colour.
            sampled = false;
            Position();
            Launcher.Later(40, () => { sampled = false; Position(); });
            Launcher.Later(160, () => { sampled = false; Position(); });
        }

        public void Position()
        {
            if (closed) return;   // e.g. a delayed re-sample arriving after Remove()
            // A game or video is fullscreen: stay hidden (the window behind it may get focus as it closes; showing
            // the buttons then would only have them hidden again a moment later, a blink). They all come back at
            // once when fullscreen ends.
            if (Program.IsFullscreen) { HideOverlay(); return; }
            if (WindowAnimator.IsOpening(target)) { HideOverlay(); return; }   // window still invisible: no floating buttons
            if (!Native.IsWindow(target) || Native.IsIconic(target) || !Native.IsWindowVisible(target)) { HideOverlay(); return; }
            var r = Native.FrameRect(target);
            if (r.Right - r.Left < 200 || r.Bottom - r.Top < 80) { HideOverlay(); return; }
            bool resized = (r.Right - r.Left) != (lastRect.Right - lastRect.Left) || (r.Bottom - r.Top) != (lastRect.Bottom - lastRect.Top);
            if (r.Left != lastRect.Left || r.Top != lastRect.Top || resized) lastMove = DateTime.Now;
            lastRect = r;
            if (Native.IsZoomed(target) != zoomed) Paint();   // green's symbol: full screen, or back from it

            if (Settings.WindowButtons == "left")
            {
                patch.Background = Brushes.Transparent;
                row.HorizontalAlignment = HorizontalAlignment.Left;
                row.Margin = new Thickness(2);
                Place((int)(r.Left + 10 * scale), (int)(r.Top + (Native.IsZoomed(target) ? 8 : 9) * scale), (int)(70 * scale), (int)(18 * scale));
                return;
            }

            // Replace: cover exactly where Windows draws minimize / maximize / close for this window.
            Native.RECT wr, cb;
            Native.GetWindowRect(target, out wr);
            double bx, by, bw, bh;
            if (Native.DwmGetWindowAttribute(target, DWMWA_CAPTION_BUTTON_BOUNDS, out cb, 16) == 0 && cb.Right - cb.Left > 20 && cb.Bottom - cb.Top > 10)
            {
                bx = wr.Left + cb.Left; by = wr.Top + cb.Top; bw = cb.Right - cb.Left; bh = cb.Bottom - cb.Top;
                if (bx + bw > r.Right) bw = r.Right - bx;
                if (by < r.Top) { bh -= r.Top - by; by = r.Top; }
            }
            else
            {
                // No caption buttons as far as Windows knows (Discord, Electron apps...): assume the usual place.
                bw = 138 * scale; bh = 32 * scale;
                bx = r.Right - bw; by = r.Top;
            }
            // Apps that draw their own (often smaller) buttons: the assumed area would cover their other
            // title bar icons. Use the measured width of their real buttons instead.
            int width = r.Right - r.Left;
            // Measure when the size changes; if a measurement found nothing (the app hadn't drawn its title bar
            // yet), try again a little later, a few times.
            if (width != measuredFor || (measuredWidth == 0 && measureTries < MeasureRetries && DateTime.Now >= measureAgainAt))
                MeasureSoon((int)bx, (int)by, (int)bw, (int)bh, width);
            if (measuredWidth > 0 && measuredWidth < bw) { bx += bw - measuredWidth; bw = measuredWidth; }

            // Re-check the title bar colour now and then (apps finish painting, switch themes, gain or lose focus),
            // but never mid-drag, when the pixels next to the buttons may not be the window yet.
            bool still = (DateTime.Now - lastMove).TotalMilliseconds > 200;
            double every = isActive ? 0.5 : 1.5;
            if (!sampled || (still && (DateTime.Now - lastSample).TotalSeconds > every))
            {
                var cur = patch.Background as SolidColorBrush;
                var col = SampleTitleBar((int)(bx - 6 * scale), (int)(by + bh / 2));
                // Unreadable (e.g. the screen is locked): keep what we had rather than flashing gray.
                if (col == null) col = cur != null ? cur.Color : DefaultPatch;
                if (cur == null || cur.Color != col.Value) { patch.Background = new SolidColorBrush(col.Value); Paint(); }
                sampled = true;
                lastSample = DateTime.Now;
            }
            row.HorizontalAlignment = HorizontalAlignment.Right;
            row.Margin = new Thickness(0, 0, MacButtons.RightMargin, 0);
            double pwNew = Math.Max(76 * scale, bw);
            Place((int)(bx + bw - pwNew), (int)by, (int)pwNew, (int)Math.Max(20 * scale, bh));
        }

        // ---- measuring the app's real caption buttons ----
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
        [DllImport("dwmapi.dll")] private static extern int DwmFlush();
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        private const uint WM_NCHITTEST = 0x84, SMTO_ABORTIFHUNG = 0x2;
        private const int HTMINBUTTON = 8, HTMAXBUTTON = 9, HTCLOSE = 20;

        private int measuredFor = -1;      // window width the measurement belongs to
        private double measuredWidth;      // physical px from the right edge of the caption area; 0 = use Windows' area
        private bool measuring;
        private int measureTries;
        private DateTime measureAgainAt;
        private const int MeasureRetries = 3, MeasureRetryMs = 1500;

        /// <summary>
        /// Find how wide the app's minimize / maximize / close really are, on a worker thread:
        /// 1. ask the window (apps with real caption buttons answer HTMINBUTTON / HTMAXBUTTON / HTCLOSE);
        /// 2. otherwise it draws its own (Discord, VS Code...): look at the title bar, with our patch hidden
        ///    from the capture, and take the three evenly spaced glyphs furthest right.
        /// </summary>
        private void MeasureSoon(int x, int y, int w, int h, int width)
        {
            if (measuring || closed) return;
            measuring = true;
            measureTries = width == measuredFor ? measureTries + 1 : 0;
            measuredFor = width;
            IntPtr win = target, me = self;
            double sc = scale;
            var ui = Dispatcher;
            Native.RECT at;
            Native.GetWindowRect(win, out at);   // the measurement only counts if the window is still here
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                double result = 0;
                try { result = MeasureButtons(win, me, x, y, w, h, sc, at); }
                catch (Exception ex) { Program.Log(ex); }
                ui.BeginInvoke(new Action(() =>
                {
                    measuring = false;
                    if (closed) return;
                    measureAgainAt = DateTime.Now.AddMilliseconds(MeasureRetryMs);
                    if (Math.Abs(result - measuredWidth) > 1) { measuredWidth = result; Position(); }
                }));
            });
        }

        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Native.POINT p);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);

        private static bool StillAt(IntPtr win, Native.RECT at)
        {
            Native.RECT now;
            return Native.GetWindowRect(win, out now) && now.Left == at.Left && now.Top == at.Top && now.Right == at.Right && now.Bottom == at.Bottom;
        }

        /// <summary>Nothing else covers this point of the title bar (only the app window or our own patch).</summary>
        private static bool Uncovered(int px, int py, IntPtr win, IntPtr me)
        {
            IntPtr root = GetAncestor(WindowFromPoint(new Native.POINT { X = px, Y = py }), 2 /* GA_ROOT */);
            return root == win || root == me;
        }

        private static double MeasureButtons(IntPtr win, IntPtr me, int x, int y, int w, int h, double sc, Native.RECT at)
        {
            if (!StillAt(win, at)) return 0;   // moved since we were asked: try again later
            int midY = y + h / 2, right = x + w;
            // 1. Real caption buttons (the app answers "minimize", "maximize" or "close" somewhere in the area): keep
            // the area Windows reports. Don't measure them by hit-testing: Windows answers with old-style button
            // sizes (about 104 px for three) while it draws 46 px buttons (146 px), so a measured patch would leave
            // the left part of the real minimize button showing.
            for (int px = x; px < right; px += Math.Max(2, (int)(3 * sc)))
            {
                IntPtr hit;
                if (SendMessageTimeout(win, WM_NCHITTEST, IntPtr.Zero, new IntPtr((midY << 16) | (px & 0xFFFF)), SMTO_ABORTIFHUNG, 60, out hit) == IntPtr.Zero) return 0;
                int code = hit.ToInt32();
                if (code == HTMINBUTTON || code == HTMAXBUTTON || code == HTCLOSE) return 0;
            }

            // 2. Drawn by the app: read the strip without our patch on it (only possible on Windows 10 2004+),
            // and only if no other window covers it right now.
            if (!Native.CanExcludeFromCapture) return 0;
            if (!Uncovered(x + 2, midY, win, me) || !Uncovered(right - 2, midY, win, me)) return 0;
            Pix strip;
            lock (ScreenCapture.Gate)   // no other grab of ours may catch the patch excluded
            {
                try
                {
                    SetWindowDisplayAffinity(me, 0x11);   // WDA_EXCLUDEFROMCAPTURE: our patch stays on screen, just not in the picture
                    DwmFlush();
                    strip = ScreenCapture.CaptureRegion(x, y, w, h);
                }
                finally { SetWindowDisplayAffinity(me, 0); }
            }
            if (strip == null || !StillAt(win, at)) return 0;

            // Background = the most common colour; a column has "ink" where it clearly differs from it.
            var counts = new Dictionary<int, int>();
            foreach (int c in strip.D) { int k = c & 0xF0F0F0; int n; counts.TryGetValue(k, out n); counts[k] = n + 1; }
            int bg = counts.OrderByDescending(kv => kv.Value).First().Key;
            int br = (bg >> 16) & 0xFF, bgg = (bg >> 8) & 0xFF, bb = bg & 0xFF;
            var ink = new bool[strip.W];
            // Leave out the edges: the window's own 1 px border would count as a "glyph".
            int edge = Math.Max(3, (int)(4 * sc));
            for (int i = edge; i < strip.W - edge; i++)
                for (int j = strip.H / 5; j < strip.H * 4 / 5; j++)
                {
                    int c = strip.D[j * strip.W + i];
                    int d = Math.Abs(((c >> 16) & 0xFF) - br) + Math.Abs(((c >> 8) & 0xFF) - bgg) + Math.Abs((c & 0xFF) - bb);
                    if (d > 90) { ink[i] = true; break; }
                }
            // Glyphs = runs of inked columns (small gaps bridged); keep their centres.
            var centres = new List<double>();
            int gap = (int)(3 * sc), start = -1, last = -1;
            for (int i = 0; i <= strip.W; i++)
            {
                bool on = i < strip.W && ink[i];
                if (on) { if (start < 0) start = i; last = i; }
                else if (start >= 0 && i - last > gap)
                {
                    if (last - start + 1 >= Math.Max(2, (int)(3 * sc))) centres.Add((start + last) / 2.0);   // a glyph, not a stray line
                    start = -1;
                }
            }
            if (centres.Count < 3) return 0;
            double c3 = centres[centres.Count - 1], c2 = centres[centres.Count - 2], c1 = centres[centres.Count - 3];
            double d1 = c2 - c1, d2 = c3 - c2;
            // Evenly spaced, button-sized cells (Windows' are 46 px at 100%, custom ones ~28-48).
            if (Math.Abs(d1 - d2) > 5 * sc || d1 < 22 * sc || d1 > 60 * sc) return 0;
            double cell = (d1 + d2) / 2;
            return Math.Max(0, strip.W - (c1 - cell / 2));
        }

        /// <summary>
        /// Move / size the overlay with one direct call (no WPF layout pass), only when something changed,
        /// and show it only if it is hidden: no flicker from repeated Show()/resize.
        /// </summary>
        private void Place(int x, int y, int w, int h)
        {
            if (closed || w <= 0 || h <= 0) return;
            if (!IsVisible)
            {
                // Showing: let WPF place it, so it doesn't apply its own default size/position on Show().
                Left = x / scale; Top = y / scale; Width = w / scale; Height = h / scale;
                Show();
                px = x; py = y; pw = w; ph = h;
                return;
            }
            // Compared with where the overlay really is, not where we last put it: a move that didn't take (or that
            // WPF undid) must not leave the buttons behind at the window's old spot.
            Native.RECT cur;
            bool known = Native.GetWindowRect(self, out cur);
            bool sizeChanged = known ? (cur.Right - cur.Left != w || cur.Bottom - cur.Top != h) : (w != pw || h != ph);
            bool moved = known ? (cur.Left != x || cur.Top != y) : (x != px || y != py);
            if (moved || sizeChanged)
            {
                uint flags = SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING | (sizeChanged ? 0 : SWP_NOSIZE);
                Native.SetWindowPos(self, IntPtr.Zero, x, y, w, h, flags);
                px = x; py = y; pw = w; ph = h;
            }
        }

        /// <summary>Called every frame while the window moves: just re-place, no colour sampling.</summary>
        public void Follow()
        {
            if (closed) return;
            if (Program.IsFullscreen) { HideOverlay(); return; }
            if (WindowAnimator.IsOpening(target)) { HideOverlay(); return; }
            if (!Native.IsWindow(target) || Native.IsIconic(target) || !Native.IsWindowVisible(target)) { HideOverlay(); return; }
            var r = Native.FrameRect(target);
            if (r.Right - r.Left < 200 || r.Bottom - r.Top < 80) { HideOverlay(); return; }
            if (r.Left != lastRect.Left || r.Top != lastRect.Top || r.Right != lastRect.Right || r.Bottom != lastRect.Bottom) lastMove = DateTime.Now;
            bool resized = (r.Right - r.Left) != (lastRect.Right - lastRect.Left) || (r.Bottom - r.Top) != (lastRect.Bottom - lastRect.Top);
            lastRect = r;
            if (resized) { Position(); return; }   // size changed: caption buttons may have moved; do the full layout
            if (Settings.WindowButtons == "left")
            {
                Place((int)(r.Left + 10 * scale), (int)(r.Top + (Native.IsZoomed(target) ? 8 : 9) * scale), pw, ph);
                return;
            }
            Native.RECT wr, cb;
            Native.GetWindowRect(target, out wr);
            if (Native.DwmGetWindowAttribute(target, DWMWA_CAPTION_BUTTON_BOUNDS, out cb, 16) == 0 && cb.Right - cb.Left > 20)
            {
                int by = Math.Max(wr.Top + cb.Top, r.Top);
                int right = Math.Min(wr.Left + cb.Right, r.Right);
                Place(right - pw, by, pw, ph);   // right-aligned, so a measured (narrower) patch stays put
            }
            else Place(r.Right - pw, r.Top, pw, ph);
        }

        private static readonly Color DefaultPatch = Color.FromRgb(32, 32, 32);

        /// <summary>
        /// The title bar colour just left of the buttons, or null if the screen can't be read.
        /// The small area around all nine sample points is copied in one go: GetPixel on the screen
        /// costs a full screen read per pixel, and this runs for every window several times a second.
        /// </summary>
        private Color? SampleTitleBar(int x, int y)
        {
            int reach = (int)(MacButtons.SampleReach * scale), spread = (int)(MacButtons.SampleSpread * scale);
            var area = new System.Drawing.Rectangle(x - reach, y - spread, reach + 1, 2 * spread + 1);
            area.Intersect(System.Windows.Forms.SystemInformation.VirtualScreen);   // samples off-screen are skipped
            if (area.Width <= 0 || area.Height <= 0) return DefaultPatch;
            try
            {
                using (var bmp = new System.Drawing.Bitmap(area.Width, area.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    using (var g = System.Drawing.Graphics.FromImage(bmp))
                        g.CopyFromScreen(area.Left, area.Top, 0, 0, area.Size, System.Drawing.CopyPixelOperation.SourceCopy);
                    int rgb;
                    bool ok = MacButtons.SampleTitleBar(x, y, scale, (int px, int py, out int c) =>
                    {
                        c = 0;
                        if (!area.Contains(px, py)) return false;
                        c = bmp.GetPixel(px - area.Left, py - area.Top).ToArgb();
                        return true;
                    }, out rgb);
                    if (!ok) return DefaultPatch;
                    return Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
                }
            }
            catch (Exception) { return null; }   // locked / secure desktop: not worth logging several times a second
        }
    }
}
