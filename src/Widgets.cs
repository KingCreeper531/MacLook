using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace MacLook
{
    /// <summary>One widget you placed: what it is, how big, where (top-left of the card, in DIPs) and its own data.</summary>
    internal class WidgetSpec
    {
        public string Kind = "", Size = "s", Data = "";
        public double X, Y;
        public WidgetWindow Window;

        public string ToLine()
        {
            var ci = CultureInfo.InvariantCulture;
            return Kind + " | " + Size + " | " + Math.Round(X).ToString(ci) + " | " + Math.Round(Y).ToString(ci) + " | " + (Data ?? "").Replace('\r', ' ').Replace('\n', ' ');
        }

        public static WidgetSpec Parse(string line)
        {
            var p = line.Split(new[] { '|' }, 5).Select(s => s.Trim()).ToArray();
            if (p.Length < 4) return null;
            double x, y;
            var ci = CultureInfo.InvariantCulture;
            if (!double.TryParse(p[2], NumberStyles.Float, ci, out x) || !double.TryParse(p[3], NumberStyles.Float, ci, out y)) return null;
            return new WidgetSpec { Kind = p[0], Size = p[1], X = x, Y = y, Data = p.Length > 4 ? p[4] : "" };
        }
    }

    /// <summary>What a widget kind builds: its content, plus what to do every second and when it goes away.</summary>
    internal class WidgetBody
    {
        public FrameworkElement Root;
        public Action Tick;               // once a second while it is on screen
        public Action Closed;
        public Brush Background;          // its own background (Weather's sky); null = liquid glass
        public bool LightText;            // white text whatever the theme (on its own dark background)
    }

    /// <summary>A kind of widget, as the gallery lists it.</summary>
    internal abstract class WidgetKind
    {
        public abstract string Id { get; }
        public abstract string Name { get; }
        public abstract string Description { get; }
        public virtual string[] Sizes { get { return new[] { "s", "m" }; } }
        public virtual bool Available { get { return true; } }
        public virtual string DefaultData { get { return ""; } }
        /// <summary>Gallery list icon (null = a glyph).</summary>
        public virtual ImageSource Icon { get { return null; } }
        public virtual string Glyph { get { return ""; } }
        public abstract WidgetBody Build(WidgetSpec spec, bool preview);
        public virtual void AddMenuItems(ContextMenu menu, WidgetSpec spec) { }
    }

    internal static class WidgetSizes
    {
        public const double Unit = 170, Gap = 18, Radius = 24;
        public static Size Of(string s)
        {
            if (s == "m") return new Size(2 * Unit + Gap, Unit);
            if (s == "l") return new Size(2 * Unit + Gap, 2 * Unit + Gap);
            return new Size(Unit, Unit);
        }
        public static string Name(string s) { return s == "l" ? "Large" : s == "m" ? "Medium" : "Small"; }
    }

    /// <summary>
    /// Desktop widgets, like macOS: glass cards that sit on the desktop under every window, stay where you put
    /// them, and fade back while an app is in front. Each one is a small window of its own (a big see-through
    /// window over the whole screen would cost far more to redraw).
    /// </summary>
    internal static class Widgets
    {
        public static readonly List<WidgetKind> Kinds = new List<WidgetKind>();
        public static readonly List<WidgetSpec> Placed = new List<WidgetSpec>();
        private static string filePath = Path.Combine(Config.Dir, "widgets.txt");
        private static DispatcherTimer ticker;
        private static bool started, dimmed;
        public static bool Raised;   // the desktop has the focus: widgets may sit above the desktop's own window
        /// <summary>An app is in front (whether or not widgets fade for it): anything that moves on its own can rest.</summary>
        public static bool AppInFront { get; internal set; }

        static Widgets()
        {
            Kinds.Add(new WeatherWidget());
            Kinds.Add(new StormCentralWidget());
            Kinds.Add(new ClaudeWidget());
            Kinds.Add(new AiWidget());
            Kinds.Add(new OllamaWidget());
            Kinds.Add(new ClockWidget());
            Kinds.Add(new CalendarWidget());
            Kinds.Add(new AppWidget());
        }

        public static WidgetKind Kind(string id) { return Kinds.FirstOrDefault(k => k.Id == id); }

        /// <summary>Self-test: keep its widgets in its own folder, never in the user's file.</summary>
        public static void UseFile(string path) { filePath = path; }

        public static void Start()
        {
            if (started) return;
            started = true;
            Load();
            if (!Settings.WidgetsSeeded)
            {
                Settings.WidgetsSeeded = true;
                Settings.Save();
                if (Placed.Count == 0) { Seed(); Save(); }
            }
            ticker = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1) };
            ticker.Tick += (s, e) => TickAll();
            ticker.Start();
            if (!Program.Headless) WatchForeground();
            Apply();
        }

        /// <summary>Show or hide them all to match the setting.</summary>
        public static void Apply()
        {
            if (!started) return;
            if (!Settings.WidgetsDim) SetDimmed(false);
            foreach (var w in Placed)
            {
                if (Settings.ShowWidgets && !Program.IsFullscreen) Open(w);
                else if (w.Window != null) w.Window.Hide();
            }
        }

        private static void Open(WidgetSpec w)
        {
            var k = Kind(w.Kind);
            if (k == null) return;
            if (w.Window == null) w.Window = new WidgetWindow(w, k);
            if (!w.Window.IsVisible) w.Window.ShowWidget();
            w.Window.SetDim(dimmed, false);
        }

        private static bool appsSeen;

        private static void TickAll()
        {
            // Widgets start before the app list has loaded; once it has, draw them again with the apps' own icons.
            if (!appsSeen && AppCatalog.Loaded) { appsSeen = true; foreach (var w in Placed) if (w.Window != null && w.Window.IsVisible && (w.Kind == "claude" || w.Kind == "ai" || w.Kind == "app")) w.Window.Rebuild(); }
            foreach (var w in Placed)
                if (w.Window != null && w.Window.IsVisible) w.Window.Tick();
            if (Gallery.IsOpen) Gallery.Tick();
        }

        // ---- add / move / resize / remove ----

        public static WidgetSpec Add(string kind, string size, string data = null)
        {
            var k = Kind(kind);
            if (k == null) return null;
            var sz = WidgetSizes.Of(size);
            var spot = FreeSpot(sz);
            var w = new WidgetSpec { Kind = kind, Size = size, X = spot.X, Y = spot.Y, Data = data ?? k.DefaultData };
            Placed.Add(w);
            Save();
            if (Settings.ShowWidgets) { Open(w); w.Window.PopIn(); }
            return w;
        }

        public static void Remove(WidgetSpec w)
        {
            Placed.Remove(w);
            Save();
            if (w.Window != null) w.Window.CloseAnimated();
        }

        public static void Resize(WidgetSpec w, string size)
        {
            w.Size = size;
            var sz = WidgetSizes.Of(size);
            var wa = Area();
            w.X = Math.Max(wa.Left, Math.Min(w.X, wa.Right - sz.Width));
            w.Y = Math.Max(wa.Top, Math.Min(w.Y, wa.Bottom - sz.Height));
            Save();
            if (w.Window != null) w.Window.Rebuild();
        }

        /// <summary>The widget's own data changed (a note, a chosen app): save it and redraw.</summary>
        public static void DataChanged(WidgetSpec w, bool rebuild)
        {
            Save();
            if (rebuild && w.Window != null) w.Window.Rebuild();
        }

        public static void Moved(WidgetSpec w) { Save(); }

        /// <summary>Where widgets may go: the main screen below the menu bar.</summary>
        public static Rect Area()
        {
            var wa = SystemParameters.WorkArea;
            double top = Math.Max(wa.Top, MenuBarWindow.BarHeight) + 14;
            return new Rect(wa.Left + 14, top, Math.Max(200, wa.Width - 28), Math.Max(200, wa.Bottom - top - 14));
        }

        /// <summary>The first free place, in columns from the top-right corner (desktop icons start at the left).</summary>
        private static Point FreeSpot(Size sz)
        {
            var a = Area();
            double step = WidgetSizes.Unit + WidgetSizes.Gap;
            for (double x = a.Right - sz.Width; x >= a.Left; x -= step)
                for (double y = a.Top; y + sz.Height <= a.Bottom; y += step)
                {
                    var r = new Rect(x, y, sz.Width, sz.Height);
                    if (!Placed.Any(p => Overlaps(r, p))) return new Point(x, y);
                }
            return new Point(a.Left + (a.Width - sz.Width) / 2, a.Top + (a.Height - sz.Height) / 2);
        }

        public static bool Overlaps(Rect r, WidgetSpec p)
        {
            var s = WidgetSizes.Of(p.Size);
            var o = new Rect(p.X - WidgetSizes.Gap / 2, p.Y - WidgetSizes.Gap / 2, s.Width + WidgetSizes.Gap, s.Height + WidgetSizes.Gap);
            return o.IntersectsWith(r);
        }

        /// <summary>First start: weather from Storm Central (when it's installed), Claude (when it's installed) and a calendar.</summary>
        private static void Seed()
        {
            if (Kind("weather").Available) Add("weather", "m");
            if (ClaudeWidget.Installed) Add("claude", "m");
            Add("calendar", "s");
            Add("clock", "s");
        }

        // ---- the file ----

        private static void Load()
        {
            Placed.Clear();
            try
            {
                if (!File.Exists(filePath)) return;
                foreach (var raw in File.ReadAllLines(filePath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    var w = WidgetSpec.Parse(line);
                    if (w != null && Kind(w.Kind) != null) Placed.Add(w);
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        private static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath));
                var sb = new StringBuilder();
                sb.AppendLine("# Mac Look desktop widgets, one per line:   kind | size (s, m, l) | x | y | its own data");
                foreach (var w in Placed) sb.AppendLine(w.ToLine());
                File.WriteAllText(filePath, sb.ToString());
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static bool Dimmed { get { return dimmed; } }

        /// <summary>Every widget window that's showing, except one (for leaving them out of each other's glass).</summary>
        public static IntPtr[] WindowsExcept(Window me)
        {
            return Placed.Where(w => w.Window != null && w.Window != me && w.Window.IsVisible)
                         .Select(w => new WindowInteropHelper(w.Window).Handle).Where(h => h != IntPtr.Zero).ToArray();
        }

        // ---- glass: a picture of the wallpaper, until live glass has a real grab of what's behind ----

        private static Pix backdrop;
        private static string backdropKey;

        public static Pix Backdrop()
        {
            if (ScreenCapture.TestPattern) return backdrop ?? (backdrop = ScreenCapture.Capture());
            string path = null;
            try { path = Wallpaper.CurrentImagePath(); } catch (Exception ex) { Program.Log(ex); }
            string key = path == null ? "" : path + "|" + SafeTime(path);
            if (backdrop != null && key == backdropKey) return backdrop;
            backdropKey = key;
            backdrop = path == null ? null : ScreenCapture.FillScreen(path);
            return backdrop;
        }

        private static long SafeTime(string p) { try { return File.GetLastWriteTimeUtc(p).Ticks; } catch { return 0; } }

        /// <summary>The wallpaper or theme changed: repaint every widget's glass.</summary>
        public static void Refresh()
        {
            if (!started) return;
            backdropKey = null;
            foreach (var w in Placed) if (w.Window != null && w.Window.IsVisible) w.Window.Rebuild();
        }

        // ---- staying on the desktop, and fading back while an app is in front ----

        private static Native.WinEventDelegate fgProc;
        private const uint EVENT_SYSTEM_FOREGROUND = 3, WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;

        private static void WatchForeground()
        {
            fgProc = (hook, ev, hwnd, obj, child, thread, time) =>
            {
                try { OnForeground(hwnd); } catch (Exception ex) { Program.Log(ex); }
            };
            Native.SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, fgProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            OnForeground(Native.GetForegroundWindow());
        }

        private static void OnForeground(IntPtr fg)
        {
            if (fg == IntPtr.Zero || WindowTracker.IsOwn(fg)) return;   // the Dock, a menu: nothing changes
            string cls = Native.GetClass(fg);
            bool desktop = cls == "Progman" || cls == "WorkerW";
            Raised = desktop;
            AppInFront = !desktop;
            SetDimmed(!desktop && Settings.WidgetsDim);
            foreach (var w in Placed)
                if (w.Window != null && w.Window.IsVisible) w.Window.Restack();
        }

        /// <summary>Self-test and settings: fade all widgets back (an app is in front) or bring them up.</summary>
        public static void SetDimmed(bool on)
        {
            if (dimmed == on) return;
            dimmed = on;
            foreach (var w in Placed) if (w.Window != null) w.Window.SetDim(on, true);
        }

        private static IntPtr iconsWindow;

        /// <summary>The window holding the desktop icons (Progman, or a WorkerW after Win+Tab / live wallpapers).</summary>
        public static IntPtr DesktopIconsWindow()
        {
            if (iconsWindow != IntPtr.Zero && Native.IsWindow(iconsWindow) && Native.FindWindowEx(iconsWindow, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                return iconsWindow;
            iconsWindow = IntPtr.Zero;
            Native.EnumWindows((h, l) =>
            {
                if (Native.FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) { iconsWindow = h; return false; }
                return true;
            }, IntPtr.Zero);
            return iconsWindow;
        }

        public static void Stop()
        {
            if (ticker != null) ticker.Stop();
            foreach (var w in Placed) if (w.Window != null) { try { w.Window.Close(); } catch { } w.Window = null; }
            started = false;
        }
    }

    /// <summary>One desktop widget: the glass card, its shadow, dragging, the right-click menu.</summary>
    internal class WidgetWindow : Window
    {
        private const double Pad = 28;             // room around the card for its shadow
        private const double Snap = 10;            // positions snap to this grid
        private const double DimOpacity = 0.62;    // faded back while an app is in front

        public readonly WidgetSpec Spec;
        private readonly WidgetKind kind;
        private WidgetBody body;
        private Border card;
        private Grid frame;
        private IntPtr hwnd;

        public WidgetWindow(WidgetSpec spec, WidgetKind kind)
        {
            Spec = spec;
            this.kind = kind;
            Title = "Widget: " + kind.Name;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            UseLayoutRounding = true;
            FontFamily = new FontFamily(Theme.UiFont);
            FontSize = 13;
            ShowActivated = false;
            SetResourceReference(ForegroundProperty, "MenuFg");
            SourceInitialized += (s, e) =>
            {
                hwnd = new WindowInteropHelper(this).Handle;
                long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
                Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr((ex | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW));
                HwndSource.FromHwnd(hwnd).AddHook(Hook);
            };
            PreviewMouseLeftButtonDown += OnPress;
            PreviewMouseMove += OnDragMove;
            PreviewMouseLeftButtonUp += OnRelease;
            LostMouseCapture += (s, e) => { if (dragging) EndDrag(); };
            MouseRightButtonUp += (s, e) => { e.Handled = true; ShowMenu(); };
            Build();
        }

        public void Tick() { if (body != null && body.Tick != null) { try { body.Tick(); } catch (Exception ex) { Program.Log(ex); } } }

        private void Build()
        {
            if (body != null && body.Closed != null) { try { body.Closed(); } catch (Exception ex) { Program.Log(ex); } }
            var size = WidgetSizes.Of(Spec.Size);
            body = kind.Build(Spec, false);
            card = Frame(body, size);
            frame = new Grid { Margin = new Thickness(Pad) };
            frame.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(WidgetSizes.Radius),
                Background = new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)),
                Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 6, Direction = 270, Opacity = 0.28 }
            });
            frame.Children.Add(card);
            Content = frame;
            Width = size.Width + 2 * Pad;
            Height = size.Height + 2 * Pad;
            Left = Spec.X - Pad;
            Top = Spec.Y - Pad;
        }

        /// <summary>The rounded card around a widget's content (shared with the gallery's previews).</summary>
        public static Border Frame(WidgetBody body, Size size)
        {
            var card = new Border
            {
                Width = size.Width, Height = size.Height, CornerRadius = new CornerRadius(WidgetSizes.Radius),
                Clip = new RectangleGeometry(new Rect(0, 0, size.Width, size.Height), WidgetSizes.Radius, WidgetSizes.Radius),
                Child = body.Root
            };
            if (body.Background != null) card.Background = body.Background;
            else card.SetResourceReference(Border.BackgroundProperty, "MenuBg");
            if (body.LightText) System.Windows.Documents.TextElement.SetForeground(card, Brushes.White);
            return card;
        }

        public void ShowWidget()
        {
            Show();
            Restack();
            Glass();
            StartLive();
        }

        public void Rebuild()
        {
            Build();
            if (IsVisible) { UpdateLayout(); Glass(); StartLive(); }
        }

        private LiveGlass live;

        /// <summary>Live glass has drawn what's really behind this widget (not the stand-in wallpaper picture).</summary>
        public bool ShowsLiveGlass { get { return live != null && live.HasFrame; } }

        /// <summary>
        /// The glass follows what's really behind the widget, like the Dock's: a live wallpaper (Wallpaper Engine,
        /// Lively, a video) as it looks right now, not a preview picture of it. The wallpaper picture is only a
        /// stand-in until the first grab, and where Windows can't do live glass.
        /// </summary>
        private void StartLive()
        {
            if (live != null) { live.Stop(); live = null; }
            if (body == null || body.Background != null || LiveGlass.Unsupported) return;   // weather draws its own sky
            live = new LiveGlass(this, card, () => GlassStyles.Fresh(GlassStyles.Widget), () => !Widgets.Dimmed);
            live.AlsoExclude = () => Widgets.WindowsExcept(this);
            live.BehindApps = true;   // under every app: apps moving in front of it don't change what's behind
            live.Start();
        }

        protected override void OnClosed(EventArgs e)
        {
            if (live != null) { live.Stop(); live = null; }
            base.OnClosed(e);
        }

        private void Glass()
        {
            if (body == null || body.Background != null) return;
            var snap = Widgets.Backdrop();
            if (snap == null) return;
            UpdateLayout();
            GlassFx.Apply(card, snap, GlassStyles.Fresh(GlassStyles.Widget));
        }

        /// <summary>A springy grow-in when it is added from the gallery.</summary>
        public void PopIn()
        {
            var st = new ScaleTransform(0.6, 0.6);
            frame.RenderTransformOrigin = new Point(0.5, 0.5);
            frame.RenderTransform = st;
            var ease = new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(360);
            st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.6, 1, dur) { EasingFunction = ease });
            st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.6, 1, dur) { EasingFunction = ease });
            frame.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        }

        public void CloseAnimated()
        {
            var st = new ScaleTransform(1, 1);
            frame.RenderTransformOrigin = new Point(0.5, 0.5);
            frame.RenderTransform = st;
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var dur = TimeSpan.FromMilliseconds(200);
            st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.7, dur) { EasingFunction = ease });
            st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.7, dur) { EasingFunction = ease });
            var fade = new DoubleAnimation(1, 0, dur);
            fade.Completed += (s, e) => { if (body != null && body.Closed != null) body.Closed(); Close(); };
            frame.BeginAnimation(OpacityProperty, fade);
        }

        public void SetDim(bool on, bool animate)
        {
            if (frame == null) return;
            double to = on ? DimOpacity : 1;
            if (animate) BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(260)));
            else { BeginAnimation(OpacityProperty, null); Opacity = to; }
        }

        // ---- z-order: just above the desktop icons, under every app window ----

        private const int WM_WINDOWPOSCHANGING = 0x46;
        private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
        private static readonly IntPtr HWND_TOP = IntPtr.Zero, HWND_BOTTOM = new IntPtr(1);

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

        private IntPtr Hook(IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled)
        {
            if (msg == WM_WINDOWPOSCHANGING && lp != IntPtr.Zero)
            {
                var pos = (WINDOWPOS)Marshal.PtrToStructure(lp, typeof(WINDOWPOS));
                if ((pos.flags & SWP_NOZORDER) == 0)
                {
                    IntPtr after = Below();
                    if (after == h) pos.flags |= SWP_NOZORDER;
                    else pos.hwndInsertAfter = after;
                    Marshal.StructureToPtr(pos, lp, false);
                }
            }
            return IntPtr.Zero;
        }

        /// <summary>Where it belongs in the stack: on top while you're on the desktop, else right above the desktop icons.</summary>
        private IntPtr Below()
        {
            if (Widgets.Raised) return HWND_TOP;
            IntPtr icons = Widgets.DesktopIconsWindow();
            if (icons == IntPtr.Zero) return HWND_BOTTOM;
            IntPtr above = Native.GetWindow(icons, 3 /* GW_HWNDPREV */);
            // Another widget already sits there: go right under it (still above the icons).
            return above == IntPtr.Zero ? HWND_TOP : above;
        }

        public void Restack()
        {
            if (hwnd == IntPtr.Zero) return;
            Native.SetWindowPos(hwnd, Below(), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        // ---- dragging (anywhere but a button or a text box), snapped to a grid ----

        private bool pressed, dragging;
        private Point pressAt, startPos;
        private const double DragStart = 5;

        private static bool Interactive(DependencyObject d)
        {
            for (; d != null; d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            {
                if (d is TextBox || d is ButtonBase || d is ScrollBar) return true;
                var fe = d as FrameworkElement;
                if (fe != null && fe.Tag as string == "widget-button") return true;
                if (d is WidgetWindow) return false;
            }
            return false;
        }

        private Point Cursor()
        {
            Native.POINT p;
            Native.GetCursorPos(out p);
            var src = PresentationSource.FromVisual(this);
            double s = src == null ? 1 : src.CompositionTarget.TransformToDevice.M11;
            return new Point(p.X / s, p.Y / s);
        }

        private void OnPress(object sender, MouseButtonEventArgs e)
        {
            if (Interactive(e.OriginalSource as DependencyObject)) return;
            pressed = true;
            pressAt = Cursor();
            startPos = new Point(Spec.X, Spec.Y);
        }

        private void OnDragMove(object sender, MouseEventArgs e)
        {
            if (!pressed || e.LeftButton != MouseButtonState.Pressed) { pressed = pressed && e.LeftButton == MouseButtonState.Pressed; return; }
            var c = Cursor();
            if (!dragging)
            {
                if (Math.Abs(c.X - pressAt.X) < DragStart && Math.Abs(c.Y - pressAt.Y) < DragStart) return;
                dragging = true;
                CaptureMouse();
                frame.BeginAnimation(OpacityProperty, new DoubleAnimation(0.9, TimeSpan.FromMilliseconds(120)));
            }
            Spec.X = startPos.X + c.X - pressAt.X;
            Spec.Y = startPos.Y + c.Y - pressAt.Y;
            Left = Spec.X - Pad;
            Top = Spec.Y - Pad;
            e.Handled = true;
        }

        private void OnRelease(object sender, MouseButtonEventArgs e)
        {
            pressed = false;
            if (!dragging) return;
            e.Handled = true;   // a drag is not a click on what's under the pointer
            EndDrag();
        }

        private void EndDrag()
        {
            dragging = false;
            if (IsMouseCaptured) ReleaseMouseCapture();
            frame.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
            var a = Widgets.Area();
            var sz = WidgetSizes.Of(Spec.Size);
            double x = Math.Round(Spec.X / Snap) * Snap, y = Math.Round(Spec.Y / Snap) * Snap;
            x = Math.Max(a.Left, Math.Min(x, a.Right - sz.Width));
            y = Math.Max(a.Top, Math.Min(y, a.Bottom - sz.Height));
            SlideTo(x, y);
            Widgets.Moved(Spec);
        }

        /// <summary>Settle into the snapped spot with a short ease, then repaint the glass there.</summary>
        private void SlideTo(double x, double y)
        {
            double fromX = Spec.X, fromY = Spec.Y;
            Spec.X = x; Spec.Y = y;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            EventHandler frameStep = null;
            frameStep = (s, e) =>
            {
                double t = Math.Min(1, clock.ElapsedMilliseconds / 160.0);
                double k = 1 - Math.Pow(1 - t, 3);
                Left = fromX + (x - fromX) * k - Pad;
                Top = fromY + (y - fromY) * k - Pad;
                if (t >= 1)
                {
                    CompositionTarget.Rendering -= frameStep;
                    Glass();
                }
            };
            CompositionTarget.Rendering += frameStep;
        }

        // ---- right-click menu ----

        private void ShowMenu()
        {
            var m = new ContextMenu();
            kind.AddMenuItems(m, Spec);
            if (m.Items.Count > 0) m.Items.Add(new Separator());
            if (kind.Sizes.Length > 1)
            {
                foreach (var s in kind.Sizes)
                {
                    string size = s;
                    var mi = Item(WidgetSizes.Name(s), () => Widgets.Resize(Spec, size));
                    mi.IsChecked = s == Spec.Size;
                    m.Items.Add(mi);
                }
                m.Items.Add(new Separator());
            }
            m.Items.Add(Item("Edit Widgets…", () => Gallery.Show()));
            m.Items.Add(Item("Remove Widget", () => Widgets.Remove(Spec)));
            GlassFx.PrepareMenu(m);
            m.PlacementTarget = this;
            m.IsOpen = true;
        }

        public static MenuItem Item(string text, Action a)
        {
            var mi = new MenuItem { Header = text };
            if (a == null) mi.IsEnabled = false;
            else mi.Click += (s, e) => { try { a(); } catch (Exception ex) { Program.Log(ex); } };
            return mi;
        }
    }

    /// <summary>Small building blocks the widget kinds share.</summary>
    internal static class W
    {
        public static TextBlock Text(string s, double size, FontWeight weight, double opacity = 1)
        {
            return new TextBlock { Text = s, FontSize = size, FontWeight = weight, Opacity = opacity, TextTrimming = TextTrimming.CharacterEllipsis };
        }

        public static TextBlock Glyph(string g, double size, double opacity = 1)
        {
            return new TextBlock { Text = g, FontFamily = new FontFamily(Theme.IconFont), FontSize = size, Opacity = opacity, VerticalAlignment = VerticalAlignment.Center };
        }

        /// <summary>A round-cornered pill button that squishes when pressed; never starts a drag.</summary>
        public static Border Button(UIElement content, Action a, double radius = 12, Thickness? pad = null)
        {
            var b = new Border { CornerRadius = new CornerRadius(radius), Padding = pad ?? new Thickness(10, 5, 10, 6), Child = content, Tag = "widget-button", Cursor = Cursors.Hand };
            b.SetResourceReference(Border.BackgroundProperty, "ModuleBg");
            Press(b, a);
            return b;
        }

        public static void Press(FrameworkElement e, Action a)
        {
            e.Tag = "widget-button";
            e.Cursor = Cursors.Hand;
            var st = new ScaleTransform(1, 1);
            e.RenderTransformOrigin = new Point(0.5, 0.5);
            e.RenderTransform = st;
            Action<double, int> to = (v, ms) =>
            {
                var ease = v < 1 ? (IEasingFunction)new CubicEase { EasingMode = EasingMode.EaseOut } : new ElasticEase { Oscillations = 1, Springiness = 5, EasingMode = EasingMode.EaseOut };
                st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(v, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
                st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(v, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
            };
            bool down = false;
            e.MouseLeftButtonDown += (s, ev) => { down = true; to(0.92, 90); ev.Handled = true; };
            e.MouseLeave += (s, ev) => { down = false; to(1, 260); };
            e.MouseLeftButtonUp += (s, ev) =>
            {
                ev.Handled = true;
                to(1, 320);
                if (!down) return;
                down = false;
                try { a(); } catch (Exception ex) { Program.Log(ex); }
            };
        }

        /// <summary>A one-line text box with a placeholder, in a soft rounded field; Enter runs the action.</summary>
        public static Border Field(string placeholder, Action<string> enter, out TextBox box)
        {
            var tb = new TextBox
            {
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), FontSize = 13,
                VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(0)
            };
            tb.SetResourceReference(TextBox.ForegroundProperty, "MenuFg");
            tb.SetResourceReference(TextBox.CaretBrushProperty, "MenuFg");
            var hint = new TextBlock { Text = placeholder, FontSize = 13, Opacity = 0.5, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
            tb.TextChanged += (s, e) => hint.Visibility = tb.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            tb.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter && tb.Text.Trim().Length > 0) { e.Handled = true; string t = tb.Text.Trim(); tb.Text = ""; enter(t); }
                else if (e.Key == Key.Escape) { tb.Text = ""; Keyboard.ClearFocus(); }
            };
            var g = new Grid();
            g.Children.Add(hint);
            g.Children.Add(tb);
            var b = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 7, 12, 7), Child = g, Cursor = Cursors.IBeam };
            b.SetResourceReference(Border.BackgroundProperty, "ModuleBg");
            b.MouseLeftButtonDown += (s, e) => { tb.Focus(); e.Handled = true; };
            box = tb;
            return b;
        }

        public static Image Picture(ImageSource src, double size, double radius = 0)
        {
            var img = new Image { Source = src, Width = size, Height = size, Stretch = Stretch.Uniform };
            if (radius > 0) img.Clip = new RectangleGeometry(new Rect(0, 0, size, size), radius, radius);
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }

        /// <summary>Open a link or app from a widget. In the self-test it is only written down, never opened.</summary>
        public static void Open(string target, string args = "")
        {
            if (Program.Headless) { Program.Log("widget would open: " + target + (string.IsNullOrEmpty(args) ? "" : " " + args)); return; }
            Launcher.Open(target, args);
        }

        /// <summary>Put text on the clipboard (not in the self-test).</summary>
        public static void Copy(string text)
        {
            if (Program.Headless) { Program.Log("widget would copy " + text.Length + " characters"); return; }
            try { Clipboard.SetText(text); } catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>A coloured circle with a letter or glyph, for assistants that have no app on this PC.</summary>
        public static Border Badge(string letter, Brush fill, double size, Brush fg = null)
        {
            var t = new TextBlock
            {
                Text = letter, FontSize = size * 0.5, FontWeight = FontWeights.SemiBold, Foreground = fg ?? Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.28), Background = fill, Child = t };
        }

        public static Brush Gradient(string a, string b, double angle = 90)
        {
            var g = new LinearGradientBrush((Color)ColorConverter.ConvertFromString(a), (Color)ColorConverter.ConvertFromString(b), angle);
            g.Freeze();
            return g;
        }
    }
}
