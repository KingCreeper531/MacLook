using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Microsoft.Win32;

namespace MacLook
{
    /// <summary>A floating window made of liquid-glass cards that refract whatever was on screen when it opened.</summary>
    internal class GlassPanel : Window
    {
        protected Pix Snapshot;
        private readonly List<KeyValuePair<Border, GlassStyle>> parts = new List<KeyValuePair<Border, GlassStyle>>();
        private DateTime lastHidden = DateTime.MinValue;

        public GlassPanel()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            UseLayoutRounding = true;
            FontFamily = new FontFamily(Theme.UiFont);
            FontSize = 13;
            SetResourceReference(ForegroundProperty, "MenuFg");
            Deactivated += (s, e) => HidePanel();
            // Windows doesn't always let us take focus, and then we'd never hear "Deactivated":
            // also close when a click lands anywhere outside the panel.
            ClickAway.Watch(this, HidePanel);
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) { HidePanel(); e.Handled = true; } };
        }

        protected Border GlassCard(GlassStyle style, double radius)
        {
            var b = new Border { CornerRadius = new CornerRadius(radius), UseLayoutRounding = true };
            b.SetResourceReference(Border.BackgroundProperty, "MenuBg");
            parts.Add(new KeyValuePair<Border, GlassStyle>(b, style));
            b.SizeChanged += (s, e) => { if (IsVisible && Snapshot != null) GlassFx.Apply(b, Snapshot, GlassStyles.Fresh(style)); };
            return b;
        }

        protected void ClearGlassCards() { parts.Clear(); }

        /// <summary>Re-render this panel's glass (e.g. while the Liquid Glass slider moves), with fresh styles.</summary>
        protected void ReapplyGlass()
        {
            if (Snapshot == null) return;
            foreach (var p in parts) GlassFx.Apply(p.Key, Snapshot, GlassStyles.Fresh(p.Value));
        }

        protected static FrameworkElement WithShadow(Border glass, double radius)
        {
            var g = new Grid();
            g.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(radius),
                Background = new SolidColorBrush(Color.FromArgb(50, 0, 0, 0)),
                Effect = new DropShadowEffect { BlurRadius = 30, ShadowDepth = 8, Direction = 270, Opacity = 0.32 }
            });
            g.Children.Add(glass);
            return g;
        }

        public void Toggle()
        {
            if (IsVisible && !closing) { HidePanel(); return; }
            if ((DateTime.Now - lastHidden).TotalMilliseconds < ReopenDebounceMs) return;   // the click that closed us
            Open();
        }

        protected virtual void OnOpening() { }
        /// <summary>Where the panel grows from as it opens: the top (menu bar panels) or the bottom (Dock stacks).</summary>
        protected virtual Point GrowFrom { get { return new Point(0.5, 0); } }
        protected virtual void Place() { }
        protected virtual void OnShown() { }

        /// <summary>Speaker icon for the current master volume / mute state.</summary>
        protected static string VolumeGlyph()
        {
            float v = Audio.GetVolume();
            return Audio.GetMute() || v < 0.01f ? "" : v < 0.34f ? "" : v < 0.67f ? "" : "";
        }

        /// <summary>Hang from the menu bar at the right edge of the main screen.</summary>
        protected void PlaceTopRight()
        {
            Left = SystemParameters.PrimaryScreenWidth - ActualWidth + 6;
            Top = MenuBarWindow.BarHeight - 2;
        }

        public void Open()
        {
            closing = false;
            OnOpening();
            if (IsVisible) Hide();
            // Hiding an active window raises Deactivated, which may have started a close; cancel it.
            closing = false;
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            Show();
            Activate();
            Native.SetForegroundWindow(new WindowInteropHelper(this).Handle);
            OnShown();
            // Lay out and place while still invisible, then photograph only the area behind the panel
            // (a fully transparent window isn't in the picture). Much faster than the whole screen.
            UpdateLayout();
            Place();
            UpdateLayout();
            var src = PresentationSource.FromVisual(this);
            double s = src == null ? 1 : src.CompositionTarget.TransformToDevice.M11;
            int x = (int)(Left * s), y = (int)(Top * s), w = (int)(ActualWidth * s), h = (int)(ActualHeight * s);
            var b = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            int capX = Math.Max(b.Left, x), capY = Math.Max(b.Top, y);
            int capW = Math.Min(x + w, b.Right) - capX;
            int capH = Math.Min(b.Bottom - capY, h + (int)(GrowRoom * s));   // room to grow (e.g. Spotlight results)
            Snapshot = ScreenCapture.CaptureRegion(capX, capY, Math.Max(1, capW), Math.Max(1, capH)) ?? ScreenCapture.Capture();
            foreach (var p in parts) GlassFx.Apply(p.Key, Snapshot, GlassStyles.Fresh(p.Value));
            Entrance();
        }

        private bool closing;
        private const int FadeMs = 110;               // open / close fade length
        private const int ReopenDebounceMs = 350;     // ignore a Toggle this soon after hiding
        private const double GrowRoom = 700;          // extra height (DIPs) photographed below the panel

        /// <summary>Shrink slightly toward the top and fade out, then hide.</summary>
        public void HidePanel()
        {
            if (!IsVisible || closing) return;
            lastHidden = DateTime.Now;
            closing = true;
            var dur = TimeSpan.FromMilliseconds(FadeMs);
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fe = Content as FrameworkElement;
            if (fe != null)
            {
                var st = new ScaleTransform(1, 1);
                fe.RenderTransformOrigin = new Point(0.5, 0);
                fe.RenderTransform = st;
                st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.95, dur) { EasingFunction = ease });
                st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.95, dur) { EasingFunction = ease });
            }
            var fade = new DoubleAnimation(Opacity, 0, dur) { EasingFunction = ease };
            fade.Completed += (s, e) =>
            {
                if (!closing) return;
                closing = false;
                Hide();
                Snapshot = null;
            };
            BeginAnimation(OpacityProperty, fade);
        }

        /// <summary>A short fade with a small springy drop (no blur effect, which is slow to render).</summary>
        private void Entrance()
        {
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(FadeMs)));
            var fe = Content as FrameworkElement;
            if (fe == null) return;
            var st = new ScaleTransform(0.96, 0.96);
            double d0 = GrowFrom.Y > 0.5 ? 8 : -8;
            var drop = new TranslateTransform(0, d0);
            var group = new TransformGroup();
            group.Children.Add(st);
            group.Children.Add(drop);
            fe.RenderTransformOrigin = GrowFrom;
            fe.RenderTransform = group;
            var ease = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(190);
            drop.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(d0, 0, dur) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1, dur) { EasingFunction = ease });
            st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, dur) { EasingFunction = ease });
        }

        // ---- small building blocks shared by panels ----
        protected static Border Module(UIElement child, double radius = 18)
        {
            var b = new Border { CornerRadius = new CornerRadius(radius), Padding = new Thickness(12), Child = child };
            b.SetResourceReference(Border.BackgroundProperty, "ModuleBg");
            return b;
        }

        protected static TextBlock Label(string s, double size = 13, bool bold = false, double opacity = 1)
        {
            return new TextBlock
            {
                Text = s, FontSize = size, Opacity = opacity, VerticalAlignment = VerticalAlignment.Center,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis
            };
        }

        protected static Border Circle(string glyph, bool active, double size = 30)
        {
            var tb = new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily(Theme.IconFont), FontSize = size * 0.47,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            if (active) tb.Foreground = Brushes.White;
            var b = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Child = tb };
            b.SetResourceReference(Border.BackgroundProperty, active ? "Accent" : "Inactive");
            return b;
        }

        /// <summary>
        /// A tactile button: it squishes down when pressed and springs back (with a tiny overshoot) when
        /// released, like macOS toolbar buttons.
        /// </summary>
        protected static void Clickable(FrameworkElement e, Action a)
        {
            e.Cursor = Cursors.Hand;
            var press = new ScaleTransform(1, 1);
            e.RenderTransformOrigin = new Point(0.5, 0.5);
            e.RenderTransform = press;
            Action<double, double, IEasingFunction> to = (target, ms, ease) =>
            {
                press.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
                press.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
            };
            var down = new CubicEase { EasingMode = EasingMode.EaseOut };
            var up = new ElasticEase { Oscillations = 1, Springiness = 5, EasingMode = EasingMode.EaseOut };
            e.MouseLeftButtonDown += (s, ev) => { e.Opacity = 0.8; to(0.93, 90, down); ev.Handled = true; };
            e.MouseLeave += (s, ev) => { e.Opacity = 1; to(1, 260, up); };
            e.MouseLeftButtonUp += (s, ev) => { e.Opacity = 1; to(1, 320, up); ev.Handled = true; a(); };
        }
    }

    /// <summary>Slider that rubber-bands past its ends (idea from React Bits' ElasticSlider).</summary>
    internal class ElasticSlider : Grid
    {
        private readonly Border fill, track;
        private readonly ScaleTransform stretch = new ScaleTransform(1, 1);
        private double value;
        public event Action<double> ValueChanged;
        public readonly TextBlock Icon;

        public double Value
        {
            get { return value; }
            set { this.value = Math.Max(0, Math.Min(1, value)); UpdateFill(); }
        }

        public ElasticSlider(string glyph)
        {
            Height = 28;
            track = new Border { CornerRadius = new CornerRadius(14), ClipToBounds = true };
            track.SetResourceReference(Border.BackgroundProperty, "TrackBg");
            fill = new Border { CornerRadius = new CornerRadius(14), HorizontalAlignment = HorizontalAlignment.Left };
            fill.SetResourceReference(Border.BackgroundProperty, "TrackFill");
            Icon = new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily(Theme.IconFont), FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0x4A, 0x50))
            };
            var inner = new Grid();
            inner.Children.Add(fill);
            inner.Children.Add(Icon);
            track.Child = inner;
            Children.Add(track);
            RenderTransform = stretch;
            Cursor = Cursors.Hand;
            SizeChanged += (s, e) => UpdateFill();
            MouseLeftButtonDown += (s, e) => { CaptureMouse(); Drag(e.GetPosition(this).X); e.Handled = true; };
            MouseMove += (s, e) => { if (IsMouseCaptured) Drag(e.GetPosition(this).X); };
            MouseLeftButtonUp += (s, e) => { ReleaseMouseCapture(); SpringBack(); e.Handled = true; };
            LostMouseCapture += (s, e) => SpringBack();
        }

        private void Drag(double x)
        {
            double w = Math.Max(1, ActualWidth);
            double raw = x / w;
            Value = raw;
            if (ValueChanged != null) ValueChanged(Value);
            double over = raw < 0 ? -raw * w : raw > 1 ? (raw - 1) * w : 0;
            double s = 1 + Math.Min(0.08, Math.Sqrt(over) * 0.008);
            RenderTransformOrigin = new Point(raw < 0 ? 1 : 0, 0.5);
            stretch.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            stretch.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            stretch.ScaleX = s;
            stretch.ScaleY = 1 - (s - 1) * 0.6;
        }

        private void SpringBack()
        {
            var ease = new ElasticEase { Oscillations = 2, Springiness = 6, EasingMode = EasingMode.EaseOut };
            stretch.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(450)) { EasingFunction = ease });
            stretch.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(450)) { EasingFunction = ease });
        }

        private void UpdateFill()
        {
            double w = ActualWidth;
            fill.Width = Math.Max(Height, value * w);
        }
    }

    internal class ControlCenterWindow : GlassPanel
    {
        private ElasticSlider volume;
        private Border darkCircle, wifiCircle;
        private TextBlock wifiStatus;

        public ControlCenterWindow()
        {
            Title = "Control Center";
            var card = GlassCard(GlassStyles.Panel, 26);
            card.Padding = new Thickness(12);
            card.Width = 330;
            card.Child = Build();
            var outer = WithShadow(card, 26);
            outer.Margin = new Thickness(14, 6, 16, 30);
            Content = outer;
        }

        private UIElement Build()
        {
            var stack = new StackPanel();

            // Row 1: connectivity + two toggles
            var row1 = new Grid();
            row1.ColumnDefinitions.Add(new ColumnDefinition());
            row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            row1.ColumnDefinitions.Add(new ColumnDefinition());

            var conn = new StackPanel();
            wifiCircle = Circle("", true);
            wifiStatus = Label("", 11, false, 0.6);
            conn.Children.Add(ConnRow(wifiCircle, "Wi-Fi", wifiStatus, () => Launcher.Open("ms-settings:network")));
            conn.Children.Add(ConnRow(Circle("", true), "Bluetooth", Label("Settings", 11, false, 0.6), () => Launcher.Open("ms-settings:bluetooth")));
            conn.Children.Add(ConnRow(Circle("", true), "Nearby Share", Label("Settings", 11, false, 0.6), () => Launcher.Open("ms-settings:crossdevice")));
            var connModule = Module(conn);
            row1.Children.Add(connModule);

            var right = new StackPanel();
            var focus = Module(Tile(Circle("", false), "Focus"));
            Clickable(focus, () => { HidePanel(); Launcher.Open("ms-settings:notifications"); });
            var mirror = Module(Tile(Circle("", false), "Screen Mirroring"));
            mirror.Margin = new Thickness(0, 10, 0, 0);
            Clickable(mirror, () => { HidePanel(); Native.PressKeys(Native.VK_WIN, (byte)'K'); });
            right.Children.Add(focus);
            right.Children.Add(mirror);
            Grid.SetColumn(right, 2);
            row1.Children.Add(right);
            stack.Children.Add(row1);

            // Row 2: small square tiles
            var row2 = new UniformGrid { Columns = 3, Margin = new Thickness(0, 10, 0, 0) };
            darkCircle = Circle("", Theme.Dark, 34);
            row2.Children.Add(SmallTile(darkCircle, "Dark Mode", () => { ThemeSwitch.SetDark(!Theme.Dark); }, new Thickness(0, 0, 5, 0)));
            row2.Children.Add(SmallTile(Circle("", false, 34), "Screenshot", () => { HidePanel(); Launcher.Later(250, () => Native.PressKeys(Native.VK_WIN, Native.VK_SHIFT, (byte)'S')); }, new Thickness(5, 0, 5, 0)));
            row2.Children.Add(SmallTile(Circle("", false, 34), "Night Light", () => { HidePanel(); Launcher.Open("ms-settings:nightlight"); }, new Thickness(5, 0, 0, 0)));
            stack.Children.Add(row2);

            // Row 3: desktop features
            row3 = new UniformGrid { Columns = 3, Margin = new Thickness(0, 10, 0, 0) };
            stageCircle = Circle("", Settings.StageManager, 34);
            row3.Children.Add(SmallTile(stageCircle, "Stage Manager", () =>
            {
                StageManager.Toggle();
                stageCircle.SetResourceReference(Border.BackgroundProperty, Settings.StageManager ? "Accent" : "Inactive");
            }, new Thickness(0, 0, 5, 0)));
            row3.Children.Add(SmallTile(Circle("", false, 34), "Screen Saver", () => { HidePanel(); Launcher.Later(250, ScreenSaver.Show); }, new Thickness(5, 0, 5, 0)));
            row3.Children.Add(SmallTile(Circle("", false, 34), "Mini Player", () => { HidePanel(); MiniPlayer.Show(); }, new Thickness(5, 0, 0, 0)));
            stack.Children.Add(row3);

            // Display: a brightness slider like the Mac. Screens we can't dim keep the slider (greyed out)
            // plus a way into Windows' own display settings, so the panel looks the same everywhere.
            var disp = new StackPanel();
            disp.Children.Add(Label("Display", 13, true));
            brightSlider = new ElasticSlider("") { Margin = new Thickness(0, 8, 0, 0) };
            brightSlider.ValueChanged += v => { brightTicket++; Brightness.Set(v); };
            disp.Children.Add(brightSlider);
            dispSettings = new DockPanel { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            dispSettings.Children.Add(Pill("Display Settings…", () => { HidePanel(); Launcher.Open("ms-settings:display"); }));
            disp.Children.Add(dispSettings);
            Brightness.Prime();   // look at the monitors now, in the background, so opening the panel never waits
            var dispModule = Module(disp);
            dispModule.Margin = new Thickness(0, 10, 0, 0);
            stack.Children.Add(dispModule);

            // Liquid Glass: drag from crystal-clear refractive glass to frosted, and every glass surface follows live.
            var lg = new StackPanel();
            var lgHead = new DockPanel();
            glassName = Label("", 11, false, 0.6);
            DockPanel.SetDock(glassName, Dock.Right);
            lgHead.Children.Add(glassName);
            lgHead.Children.Add(Label("Liquid Glass", 13, true));
            lg.Children.Add(lgHead);
            glassSlider = new ElasticSlider("") { Margin = new Thickness(0, 8, 0, 0) };
            glassSlider.ValueChanged += v => { Settings.GlassClarity = v; glassName.Text = ClarityName(v); MorphGlass(); };
            lg.Children.Add(glassSlider);
            var lgModule = Module(lg);
            lgModule.Margin = new Thickness(0, 10, 0, 0);
            stack.Children.Add(lgModule);

            // Sound
            var sound = new StackPanel();
            sound.Children.Add(Label("Sound", 13, true));
            volume = new ElasticSlider("") { Margin = new Thickness(0, 8, 0, 0) };
            volume.ValueChanged += v => { Audio.SetVolume((float)v); UpdateVolumeGlyph(); };
            // Preview + Handled: the slider captures the mouse on press, so the icon would never see its own button-up.
            volume.Icon.PreviewMouseLeftButtonDown += (s, e) => { Audio.SetMute(!Audio.GetMute()); UpdateVolumeGlyph(); e.Handled = true; };
            sound.Children.Add(volume);
            var soundModule = Module(sound);
            soundModule.Margin = new Thickness(0, 10, 0, 0);
            stack.Children.Add(soundModule);

            // Now playing: what's playing in any app; click it for the mini player.
            var media = new DockPanel();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(MediaButton("", 0xB1, NowPlaying.Previous));
            buttons.Children.Add(MediaButton("", 0xB3, NowPlaying.PlayPause));
            buttons.Children.Add(MediaButton("", 0xB0, NowPlaying.Next));
            DockPanel.SetDock(buttons, Dock.Right);
            media.Children.Add(buttons);
            var info = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent };
            nowArt = new Image { Width = 34, Height = 34, Margin = new Thickness(0, 0, 10, 0), Visibility = Visibility.Collapsed, Clip = new RectangleGeometry(new Rect(0, 0, 34, 34), 7, 7) };
            RenderOptions.SetBitmapScalingMode(nowArt, BitmapScalingMode.HighQuality);
            info.Children.Add(nowArt);
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 170 };
            nowTitle = Label("Now Playing", 13, true);
            nowArtist = Label("", 11, false, 0.6);
            nowArtist.Visibility = Visibility.Collapsed;
            words.Children.Add(nowTitle);
            words.Children.Add(nowArtist);
            info.Children.Add(words);
            Clickable(info, () => { HidePanel(); MiniPlayer.Show(); });
            media.Children.Add(info);
            NowPlaying.Changed += UpdateNowPlaying;
            var mediaModule = Module(media);
            mediaModule.Margin = new Thickness(0, 10, 0, 0);
            stack.Children.Add(mediaModule);
            return stack;
        }

        private UniformGrid row3;
        private Border stageCircle;
        private ElasticSlider brightSlider;
        private DockPanel dispSettings;
        private int brightTicket;   // bumped on every drag, so a slow hardware read never yanks the slider back

        /// <summary>Slider live and no settings pill when we can dim the screen; greyed out with the pill when we can't.</summary>
        private void ShowBrightnessState(bool can)
        {
            brightSlider.IsEnabled = can;   // a disabled Grid gets no mouse input, so it can't be dragged
            brightSlider.Opacity = can ? 1 : 0.4;
            brightSlider.Cursor = can ? Cursors.Hand : Cursors.Arrow;
            if (!can) brightSlider.Value = 1;
            dispSettings.Visibility = can ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>Paint from what we already know, then ask the hardware off the UI thread (DDC/CI reads can take 100 ms).</summary>
        private void RefreshBrightness()
        {
            bool knownCan = Brightness.Known && Brightness.CachedAvailable;
            ShowBrightnessState(knownCan);
            if (knownCan) brightSlider.Value = Brightness.Cached;
            int ticket = brightTicket;
            System.Threading.ThreadPool.QueueUserWorkItem(x =>
            {
                try
                {
                    bool can = Brightness.Available;
                    double v = can ? Brightness.Get() : 1;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            ShowBrightnessState(can);
                            if (can && ticket == brightTicket && !brightSlider.IsMouseCaptured) brightSlider.Value = v;
                        }
                        catch (Exception ex) { Program.Log(ex); }
                    }));
                }
                catch (Exception ex) { Program.Log(ex); }
            });
        }
        private ElasticSlider glassSlider;
        private TextBlock glassName;
        private bool morphQueued;
        private int saveTicket;
        private const int MorphEveryMs = 40, SaveAfterMs = 600;

        private static string ClarityName(double v) { return v < 0.2 ? "Clear" : v < 0.4 ? "Light" : v < 0.65 ? "Balanced" : v < 0.85 ? "Tinted" : "Frosted"; }

        /// <summary>Re-render the glass everywhere at most every 40 ms while the slider moves, and save once it rests.</summary>
        private void MorphGlass()
        {
            if (!morphQueued)
            {
                morphQueued = true;
                Launcher.Later(MorphEveryMs, () =>
                {
                    morphQueued = false;
                    try { ReapplyGlass(); Program.RefreshGlass(); } catch (Exception ex) { Program.Log(ex); }
                });
            }
            int ticket = ++saveTicket;
            Launcher.Later(SaveAfterMs, () => { if (ticket == saveTicket) { try { Settings.Save(); } catch (Exception ex) { Program.Log(ex); } } });
        }

        private static UIElement ConnRow(Border circle, string title, TextBlock sub, Action a)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3), Background = Brushes.Transparent };
            circle.Margin = new Thickness(0, 0, 9, 0);
            row.Children.Add(circle);
            var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            t.Children.Add(Label(title, 13, true));
            t.Children.Add(sub);
            row.Children.Add(t);
            Clickable(row, a);
            return row;
        }

        private static UIElement Tile(Border circle, string title)
        {
            var row = new DockPanel();
            circle.Margin = new Thickness(0, 0, 9, 0);
            row.Children.Add(circle);
            // Long names ("Screen Mirroring") wrap onto two lines like macOS instead of being cut off.
            var l = Label(title, 13, true);
            l.TextTrimming = TextTrimming.None;
            l.TextWrapping = TextWrapping.Wrap;
            l.LineHeight = 15;
            row.Children.Add(l);
            return row;
        }

        private static UIElement SmallTile(Border circle, string title, Action a, Thickness margin)
        {
            var st = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            circle.HorizontalAlignment = HorizontalAlignment.Center;
            st.Children.Add(circle);
            var l = Label(title, 11, false, 0.85);
            l.HorizontalAlignment = HorizontalAlignment.Center;
            l.Margin = new Thickness(0, 6, 0, 0);
            st.Children.Add(l);
            var m = Module(st);
            m.Padding = new Thickness(6, 10, 6, 8);
            m.Margin = margin;
            Clickable(m, a);
            return m;
        }

        private static Border Pill(string text, Action a)
        {
            var b = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 5, 12, 6), Child = Label(text, 12) };
            b.SetResourceReference(Border.BackgroundProperty, "TrackBg");
            Clickable(b, a);
            return b;
        }

        private Image nowArt;
        private TextBlock nowTitle, nowArtist;

        private void UpdateNowPlaying()
        {
            bool has = NowPlaying.HasSession && NowPlaying.Title.Length > 0;
            nowTitle.Text = has ? NowPlaying.Title : "Now Playing";
            nowArtist.Text = has ? NowPlaying.Artist : "";
            nowArtist.Visibility = has && NowPlaying.Artist.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            nowArt.Source = has ? NowPlaying.Art : null;
            nowArt.Visibility = nowArt.Source != null ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>Uses the app's own media controls when Windows shares them, the media keys otherwise.</summary>
        private static UIElement MediaButton(string glyph, byte vk, Action smtc)
        {
            var t = new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily(Theme.IconFont), FontSize = 16,
                Margin = new Thickness(8, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent
            };
            Clickable(t, () => { if (NowPlaying.Available && NowPlaying.HasSession) smtc(); else Native.PressKeys(vk); });
            return t;
        }

        private void UpdateVolumeGlyph()
        {
            volume.Icon.Text = VolumeGlyph();
        }

        protected override void OnOpening()
        {
            volume.Value = Audio.GetVolume();
            UpdateVolumeGlyph();
            RefreshBrightness();
            stageCircle.SetResourceReference(Border.BackgroundProperty, Settings.StageManager ? "Accent" : "Inactive");
            NowPlaying.Start();   // harmless if already running
            UpdateNowPlaying();
            glassSlider.Value = Settings.GlassClarity;
            glassName.Text = ClarityName(Settings.GlassClarity);
            darkCircle.SetResourceReference(Border.BackgroundProperty, Theme.Dark ? "Accent" : "Inactive");
            wifiStatus.Text = NetStatus();
        }

        private static string NetStatus()
        {
            try
            {
                foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211) return "Connected";
                    if (n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet) return "Ethernet";
                }
            }
            catch { }
            return "Not connected";
        }

        protected override void Place() { PlaceTopRight(); }
    }

    internal class NotificationCenterWindow : GlassPanel
    {
        private readonly StackPanel stack = new StackPanel { Width = 350 };

        public NotificationCenterWindow()
        {
            Title = "Notification Center";
            stack.Margin = new Thickness(14, 6, 16, 30);
            Content = stack;
        }

        protected override void OnOpening()
        {
            // Rebuilt each time so the date is always current.
            stack.Children.Clear();
            ClearGlassCards();
            var now = DateTime.Now;
            var ci = CultureInfo.InvariantCulture;

            var dateCard = GlassCard(GlassStyles.Panel, 24);
            dateCard.Padding = new Thickness(18, 14, 18, 16);
            var d = new StackPanel();
            var day = Label(now.ToString("dddd", ci).ToUpperInvariant(), 12, true);
            day.SetResourceReference(TextBlock.ForegroundProperty, "Red");
            d.Children.Add(day);
            d.Children.Add(Label(Region.MonthDay(now, false, ci), 30, true));
            d.Children.Add(Label(Region.Time(now), 15, false, 0.7));
            dateCard.Child = d;
            stack.Children.Add(Spaced(WithShadow(dateCard, 24)));

            var calCard = GlassCard(GlassStyles.Panel, 24);
            calCard.Padding = new Thickness(16, 14, 16, 14);
            calCard.Child = Calendar(now);
            stack.Children.Add(Spaced(WithShadow(calCard, 24)));

            var actions = GlassCard(GlassStyles.Panel, 24);
            actions.Padding = new Thickness(10);
            var grid = new UniformGrid { Columns = 2 };
            grid.Children.Add(ActionTile("", "Notifications", () => Native.PressKeys(Native.VK_WIN, (byte)'N'), new Thickness(0, 0, 5, 0)));
            grid.Children.Add(ActionTile("", "Edit Widgets", () => Gallery.Show(), new Thickness(5, 0, 0, 0)));
            actions.Child = grid;
            stack.Children.Add(Spaced(WithShadow(actions, 24)));
        }

        private static FrameworkElement Spaced(FrameworkElement e) { e.Margin = new Thickness(0, 0, 0, 10); return e; }

        private UIElement ActionTile(string glyph, string text, Action a, Thickness margin)
        {
            var row = new DockPanel();
            var c = Circle(glyph, false, 30);
            c.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(c);
            row.Children.Add(Label(text, 13, true));
            var m = Module(row, 16);
            m.Padding = new Thickness(8);
            m.Margin = margin;
            Clickable(m, () => { HidePanel(); Launcher.Later(150, a); });
            return m;
        }

        private static UIElement Calendar(DateTime now)
        {
            var ci = CultureInfo.InvariantCulture;
            var st = new StackPanel();
            var head = Label(now.ToString("MMMM", ci).ToUpperInvariant(), 12, true);
            head.SetResourceReference(TextBlock.ForegroundProperty, "Red");
            head.Margin = new Thickness(4, 0, 0, 8);
            st.Children.Add(head);
            var grid = new UniformGrid { Columns = 7 };
            foreach (var w in Region.Letters())
            {
                var t = Label(w, 11, true, 0.5);
                t.HorizontalAlignment = HorizontalAlignment.Center;
                grid.Children.Add(t);
            }
            var first = new DateTime(now.Year, now.Month, 1);
            for (int i = 0; i < Region.Offset(first); i++) grid.Children.Add(new Border());
            int days = DateTime.DaysInMonth(now.Year, now.Month);
            for (int dd = 1; dd <= days; dd++)
            {
                var t = Label(dd.ToString(), 12, dd == now.Day);
                t.HorizontalAlignment = HorizontalAlignment.Center;
                var cell = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Margin = new Thickness(1), Child = t };
                if (dd == now.Day) { cell.SetResourceReference(Border.BackgroundProperty, "Red"); t.Foreground = Brushes.White; }
                grid.Children.Add(cell);
            }
            st.Children.Add(grid);
            return st;
        }

        protected override void Place() { PlaceTopRight(); }
    }

    internal static class ThemeSwitch
    {
        public static void SetDark(bool dark)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                k.SetValue("AppsUseLightTheme", dark ? 0 : 1, RegistryValueKind.DWord);
                k.SetValue("SystemUsesLightTheme", dark ? 0 : 1, RegistryValueKind.DWord);
            }
            UIntPtr r;
            Native.SendMessageTimeout(new IntPtr(0xFFFF), 0x1A, UIntPtr.Zero, "ImmersiveColorSet", 2, 1000, out r);
        }
    }
}
