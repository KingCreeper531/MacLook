using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MacLook
{
    /// <summary>
    /// A Mac lock screen for Windows, as far as Windows allows.
    ///
    /// Windows draws its password screen on a protected desktop that no app can draw on (that's what keeps it safe), and
    /// replacing it would mean swapping Windows' own sign-in files. So Mac Look does everything around it instead:
    ///  - Windows' lock screen picture becomes your wallpaper (a live wallpaper's still), like a Mac's lock screen, and
    ///    Windows' "fun facts and tips" overlay is turned off. The originals are kept and put back when you turn it off.
    ///  - Locking fades into a Mac lock screen (big clock, date, your name) before Windows takes over, and unlocking
    ///    fades that lock screen away into your desktop, so it feels like a Mac both ways.
    /// Windows' own picture is set with its public LockScreen API.
    /// </summary>
    internal static class MacLock
    {
        private const string Cdm = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
        // Windows Spotlight on the lock screen, its "fun facts, tips, tricks" overlay, and the newer switch for the same tips.
        private static readonly string[] TipValues = { "RotatingLockScreenEnabled", "RotatingLockScreenOverlayEnabled", "SubscribedContent-338387Enabled" };

        /// <summary>Self-test: where the picture and the planned Windows changes go instead of changing anything.</summary>
        internal static string TestOut;
        internal static readonly List<string> TestLog = new List<string>();

        public static string PicturePath { get { return Path.Combine(TestOut ?? Config.Dir, "MacLook-lockscreen.jpg"); } }
        private static string BackupPath { get { return Path.Combine(Config.Dir, "lockscreen-original"); } }

        private static int busy;

        // ------------------------------------------------------------------ Windows' lock screen picture

        /// <summary>Bring Windows' lock screen in line with the wallpaper (in the background; quick when nothing changed).</summary>
        public static void Sync(bool force = false)
        {
            if (!Settings.MacLockScreen) return;
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            var t = new Thread(() =>
            {
                try { SyncNow(force); }
                catch (Exception ex) { Program.Log(ex); }
                finally { Interlocked.Exchange(ref busy, 0); }
            }) { IsBackground = true, Name = "Lock screen" };
            t.Start();
        }

        internal static void SyncNow(bool force)
        {
            var b = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            string src = Wallpaper.CurrentImagePath();
            string stamp = (src ?? "mac") + "|" + (src != null && File.Exists(src) ? File.GetLastWriteTimeUtc(src).Ticks : 0) + "|" + b.Width + "x" + b.Height;
            if (!force && stamp == Settings.LockScreenApplied && File.Exists(PicturePath)) return;

            if (!Render(src, b.Width, b.Height, PicturePath)) return;
            if (TestOut == null) BackUpOriginal();
            bool ok = SetWindowsPicture(PicturePath);
            SetTips(false);
            if (ok) OnUi(() => { Settings.LockScreenApplied = stamp; Settings.Save(); });
        }

        /// <summary>The wallpaper, filling the screen (a Mac-style picture when there's none), as a JPEG Windows can use.</summary>
        internal static bool Render(string src, int w, int h, string dest)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                if (src == null || !File.Exists(src))
                {
                    string tmp = Path.Combine(Path.GetDirectoryName(dest), "MacLook-lockscreen-src.png");
                    OnUi(() => Wallpaper.Generate(w, h, tmp));
                    src = tmp;
                }
                using (var img = System.Drawing.Image.FromFile(src))
                using (var bmp = new System.Drawing.Bitmap(w, h))
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    double k = Math.Max((double)w / img.Width, (double)h / img.Height);   // fill, like the desktop does
                    int dw = (int)Math.Ceiling(img.Width * k), dh = (int)Math.Ceiling(img.Height * k);
                    if (k > 2.2)
                    {
                        // A small picture (a live wallpaper's preview is often a dithered GIF) blown up to the screen shows
                        // every pixel: soften it first, so it reads as a calm blurred backdrop instead of a grainy one.
                        int sw = Math.Max(8, img.Width / 3), sh = Math.Max(8, img.Height / 3);
                        using (var small = new System.Drawing.Bitmap(sw, sh))
                        {
                            using (var sg = System.Drawing.Graphics.FromImage(small))
                            {
                                sg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                                sg.DrawImage(img, 0, 0, sw, sh);
                            }
                            using (var ia = new System.Drawing.Imaging.ImageAttributes())
                            {
                                ia.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);   // no dark fringe at the edges
                                g.DrawImage(small, new System.Drawing.Rectangle((w - dw) / 2, (h - dh) / 2, dw, dh), 0, 0, sw, sh, System.Drawing.GraphicsUnit.Pixel, ia);
                            }
                        }
                    }
                    else g.DrawImage(img, (w - dw) / 2, (h - dh) / 2, dw, dh);
                    var enc = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/jpeg");
                    var p = new System.Drawing.Imaging.EncoderParameters(1);
                    p.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
                    bmp.Save(dest, enc, p);
                }
                return true;
            }
            catch (Exception ex) { Program.Log(ex); return false; }
        }

        /// <summary>Keep Windows' own picture and tip settings once, so turning this off puts everything back.</summary>
        private static void BackUpOriginal()
        {
            if (!string.IsNullOrEmpty(Settings.LockScreenOriginal)) return;
            string saved = "none";
            try
            {
                Uri u = Windows.System.UserProfile.LockScreen.OriginalImageFile;
                string current = u != null && u.IsFile ? u.LocalPath : null;
                if (current != null && File.Exists(current) && !current.Equals(PicturePath, StringComparison.OrdinalIgnoreCase))
                {
                    saved = BackupPath + Path.GetExtension(current);
                    File.Copy(current, saved, true);
                }
            }
            catch (Exception ex) { Program.Log(ex); saved = "none"; }
            var tips = new StringBuilder();
            using (var k = Registry.CurrentUser.OpenSubKey(Cdm))
                foreach (var name in TipValues)
                {
                    object v = k == null ? null : k.GetValue(name);
                    tips.Append(name).Append('=').Append(v == null ? "-" : v.ToString()).Append(';');
                }
            OnUi(() => { Settings.LockScreenOriginal = saved; Settings.LockScreenOriginalTips = tips.ToString(); Settings.Save(); });
        }

        /// <summary>Turned off: Windows' own lock screen picture and tips come back (in the background).</summary>
        public static void Restore()
        {
            var t = new Thread(() => { try { RestoreNow(); } catch (Exception ex) { Program.Log(ex); } }) { IsBackground = true, Name = "Lock screen restore" };
            t.Start();
        }

        /// <summary>Uninstalling: put Windows' lock screen back before Mac Look's folder goes (waits up to a few seconds).</summary>
        public static void RestoreBlocking()
        {
            var t = new Thread(() => { try { RestoreNow(); } catch (Exception ex) { Program.Log(ex); } }) { IsBackground = true, Name = "Lock screen restore" };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            t.Join(15000);
        }

        /// <summary>The saved originals are only forgotten once they're really back, so a failure can be retried.</summary>
        internal static bool RestoreNow()
        {
            string original = Settings.LockScreenOriginal, tips = Settings.LockScreenOriginalTips;
            bool ok = true;
            if (!string.IsNullOrEmpty(original) && original != "none" && File.Exists(original)) ok = SetWindowsPicture(original);
            if (!string.IsNullOrEmpty(tips))
            {
                if (TestOut != null) TestLog.Add("restore tips: " + tips);
                else
                    try
                    {
                        using (var k = Registry.CurrentUser.CreateSubKey(Cdm))
                            foreach (var pair in tips.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                var kv = pair.Split('=');
                                if (kv.Length != 2 || Array.IndexOf(TipValues, kv[0]) < 0) continue;
                                int n;
                                if (kv[1] == "-") k.DeleteValue(kv[0], false);
                                else if (int.TryParse(kv[1], out n)) k.SetValue(kv[0], n, RegistryValueKind.DWord);
                            }
                    }
                    catch (Exception ex) { Program.Log(ex); ok = false; }
            }
            if (ok) OnUi(() => { Settings.LockScreenApplied = ""; Settings.LockScreenOriginal = ""; Settings.LockScreenOriginalTips = ""; Settings.Save(); });
            return ok;
        }

        private static void SetTips(bool on)
        {
            if (TestOut != null) { TestLog.Add("tips " + (on ? "on" : "off") + ": " + string.Join(", ", TipValues)); return; }
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(Cdm))
                    foreach (var name in TipValues) k.SetValue(name, on ? 1 : 0, RegistryValueKind.DWord);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>Windows' own LockScreen API (the same one the Settings app's "Personalize your lock screen" uses).</summary>
        private static bool SetWindowsPicture(string path)
        {
            if (TestOut != null) { TestLog.Add("set Windows lock screen picture: " + Path.GetFileName(path)); return true; }
            try
            {
                var file = Wait(Windows.Storage.StorageFile.GetFileFromPathAsync(path));
                Wait(Windows.System.UserProfile.LockScreen.SetImageFileAsync(file));
                return true;
            }
            catch (Exception ex) { Program.Log(new Exception("Lock screen picture not set", ex)); return false; }
        }

        private static T Wait<T>(Windows.Foundation.IAsyncOperation<T> op)
        {
            using (var done = new ManualResetEvent(false))
            {
                op.Completed = (o, s) => done.Set();
                if (!done.WaitOne(30000)) throw new TimeoutException();
                return op.GetResults();   // throws Windows' own error if it failed
            }
        }

        private static void Wait(Windows.Foundation.IAsyncAction op)
        {
            using (var done = new ManualResetEvent(false))
            {
                op.Completed = (o, s) => done.Set();
                if (!done.WaitOne(30000)) throw new TimeoutException();
                op.GetResults();
            }
        }

        private static void OnUi(Action a)
        {
            var d = Application.Current != null ? Application.Current.Dispatcher : null;
            if (d == null || d.CheckAccess()) a(); else d.Invoke(a);
        }

        // ------------------------------------------------------------------ the Mac lock screen around Windows' one

        private static readonly List<LockCover> covers = new List<LockCover>();
        private static DispatcherTimer failsafe;
        private static int unlockedTicks;
        private static bool started;

        public static bool CoverUp { get { return covers.Count > 0; } }
        internal static IEnumerable<Window> Covers { get { return covers; } }

        public static void Start()
        {
            if (started) return;
            started = true;
            SystemEvents.SessionSwitch += OnSessionSwitch;
            Sync();
        }

        public static void Stop()
        {
            if (!started) return;
            started = false;
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            CloseCovers();
        }

        /// <summary>The Lock Screen command: fade into the Mac lock screen, then let Windows lock.</summary>
        public static void Lock()
        {
            if (Program.Headless) { ShowCovers(true); return; }   // the self-test never locks the PC
            if (!Settings.MacLockScreen) { Native.LockWorkStation(); return; }
            ShowCovers(true);
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
            t.Tick += (s, e) =>
            {
                t.Stop();
                if (!Native.LockWorkStation()) Away();   // locking is turned off on this PC: don't leave the cover up
            };
            t.Start();
        }

        private static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            var d = Application.Current != null ? Application.Current.Dispatcher : null;
            if (d == null) return;
            d.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (!Settings.MacLockScreen) return;
                    if (e.Reason == SessionSwitchReason.SessionLock) ShowCovers(false);        // already there when you come back
                    else if (e.Reason == SessionSwitchReason.SessionUnlock) { Away(); Sync(); }   // and catch up if the wallpaper changed
                }
                catch (Exception ex) { Program.Log(ex); }
            }));
        }

        /// <summary>Mac lock screens on every display (the clock on the main one).</summary>
        internal static void ShowCovers(bool fadeIn)
        {
            if (covers.Count > 0) return;
            ImageSource pic = LoadPicture();
            double scale = 1;
            try { using (var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96.0; } catch { }
            foreach (var s in System.Windows.Forms.Screen.AllScreens)
            {
                var c = new LockCover(s.Bounds, scale, s.Primary, pic);
                covers.Add(c);
                c.Show();
                c.Enter(fadeIn);
            }
            unlockedTicks = 0;
            if (failsafe == null)
            {
                // If an unlock is ever missed, never leave a cover over the desktop: it leaves once the PC is unlocked.
                failsafe = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                failsafe.Tick += (s, e) =>
                {
                    if (covers.Count == 0) { failsafe.Stop(); return; }
                    if (Program.Headless) return;
                    unlockedTicks = SessionLocked() ? 0 : unlockedTicks + 1;
                    if (unlockedTicks >= 3) Away();
                };
            }
            failsafe.Start();
        }

        /// <summary>Unlocked: the lock screen fades away into the desktop, the clock lifting off first, like a Mac.</summary>
        internal static void Away()
        {
            foreach (var c in covers.ToArray()) c.Leave(() => { covers.Remove(c); c.Close(); });
        }

        internal static void CloseCovers()
        {
            foreach (var c in covers.ToArray()) c.Close();
            covers.Clear();
        }

        private static ImageSource LoadPicture()
        {
            try
            {
                string p = File.Exists(PicturePath) ? PicturePath : Wallpaper.CurrentImagePath();
                if (p == null || !File.Exists(p)) return null;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;   // don't keep the file open
                bi.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bi.UriSource = new Uri(p);
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
            catch (Exception ex) { Program.Log(ex); return null; }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr h);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool GetUserObjectInformation(IntPtr h, int index, StringBuilder info, int len, out int needed);

        /// <summary>While Windows' lock screen is up, the desktop taking input is Winlogon's, which we can't open (or isn't "Default").</summary>
        private static bool SessionLocked()
        {
            IntPtr d = OpenInputDesktop(0, false, 0x0001 /* DESKTOP_READOBJECTS */);
            if (d == IntPtr.Zero) return true;
            try
            {
                var sb = new StringBuilder(64); int n;
                return GetUserObjectInformation(d, 2 /* UOI_NAME */, sb, sb.Capacity * 2, out n) && !sb.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
            }
            finally { CloseDesktop(d); }
        }

        /// <summary>"Alex Morgan" from the account's display name, else the user name.</summary>
        internal static string UserName()
        {
            try
            {
                var sb = new StringBuilder(256);
                uint n = (uint)sb.Capacity;
                if (GetUserNameEx(3 /* NameDisplay */, sb, ref n) && sb.Length > 0) return sb.ToString();
            }
            catch { }
            return Environment.UserName;
        }

        /// <summary>Your Windows account picture (the one on Windows' sign-in screen), if you've set one.</summary>
        internal static ImageSource AccountPicture()
        {
            try
            {
                string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AccountPicture\Users\" + sid))
                {
                    if (k == null) return null;
                    foreach (var size in new[] { "Image192", "Image208", "Image240", "Image424", "Image448", "Image96" })
                    {
                        string p = k.GetValue(size) as string;
                        if (string.IsNullOrEmpty(p) || !File.Exists(p)) continue;
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.DecodePixelWidth = 192;
                        bi.UriSource = new Uri(p);
                        bi.EndInit();
                        bi.Freeze();
                        return bi;
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            return null;
        }

        [System.Runtime.InteropServices.DllImport("secur32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool GetUserNameEx(int format, StringBuilder name, ref uint size);
    }

    /// <summary>One display's Mac lock screen: the wallpaper, the date and a big clock, and your name at the bottom.</summary>
    internal sealed class LockCover : Window
    {
        private readonly Grid root = new Grid();
        private readonly ScaleTransform zoom;
        private readonly TranslateTransform clockLift = new TranslateTransform();
        private readonly FrameworkElement clock, user;
        private readonly TextBlock time, date;
        private readonly DispatcherTimer tick;
        private bool leaving;

        public LockCover(System.Drawing.Rectangle bounds, double scale, bool primary, ImageSource picture)
        {
            Title = "Lock Screen";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            FontFamily = new FontFamily(Theme.UiFont);
            double w = bounds.Width / scale, h = bounds.Height / scale;
            Left = bounds.X / scale; Top = bounds.Y / scale; Width = w; Height = h;

            root.Background = Brushes.Black;
            if (picture != null) root.Children.Add(new Image { Source = picture, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            else
            {
                var g = new LinearGradientBrush(Color.FromRgb(0x2B, 0x3A, 0x6B), Color.FromRgb(0x7A, 0x4E, 0x8C), 90);
                g.Freeze();
                root.Background = g;
            }
            // Legible on any wallpaper: a soft shade behind the clock and at the bottom, like macOS.
            var shade = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            shade.GradientStops.Add(new GradientStop(Color.FromArgb(70, 0, 0, 0), 0));
            shade.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.38));
            shade.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.72));
            shade.GradientStops.Add(new GradientStop(Color.FromArgb(60, 0, 0, 0), 1));
            shade.Freeze();
            root.Children.Add(new System.Windows.Shapes.Rectangle { Fill = shade, IsHitTestVisible = false });

            zoom = new ScaleTransform(1, 1, w / 2, h / 2);
            root.RenderTransform = zoom;

            if (primary)
            {
                date = new TextBlock
                {
                    FontFamily = new FontFamily("Segoe UI Variable Display Semibold, Segoe UI Semibold, Segoe UI"), FontWeight = FontWeights.SemiBold,
                    FontSize = Math.Round(h * 0.024), Foreground = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)), HorizontalAlignment = HorizontalAlignment.Center
                };
                time = new TextBlock
                {
                    // macOS Tahoe's lock screen clock: huge, rounded and heavy.
                    FontFamily = new FontFamily("Segoe UI Variable Display Semibold, Segoe UI Semibold, Segoe UI"), FontWeight = FontWeights.SemiBold,
                    FontSize = Math.Round(h * 0.17), Foreground = new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)),
                    HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -h * 0.03, 0, 0)
                };
                var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                stack.Children.Add(date);
                stack.Children.Add(time);
                stack.Effect = new DropShadowEffect { BlurRadius = 30, ShadowDepth = 2, Direction = 270, Opacity = 0.28, Color = Colors.Black };
                clock = new Border { Child = stack, Padding = new Thickness(40), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, h * 0.06 - 40, 0, 0), RenderTransform = clockLift };
                root.Children.Add(clock);

                // Your picture and name at the bottom, like the Mac's login window.
                string name = MacLock.UserName();
                var avatar = new Border
                {
                    Width = 64, Height = 64, CornerRadius = new CornerRadius(32), HorizontalAlignment = HorizontalAlignment.Center,
                    Background = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), BorderThickness = new Thickness(1),
                    Child = new TextBlock { Text = Initials(name), FontSize = 24, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                };
                var face = MacLock.AccountPicture();
                if (face != null) { avatar.Child = null; avatar.Background = new ImageBrush(face) { Stretch = Stretch.UniformToFill }; }
                var who = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, h * 0.07) };
                who.Children.Add(avatar);
                who.Children.Add(new TextBlock { Text = name, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 2) });
                who.Children.Add(new TextBlock { Text = "Locked", FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)), HorizontalAlignment = HorizontalAlignment.Center });
                who.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 1, Direction = 270, Opacity = 0.3, Color = Colors.Black };
                user = who;
                root.Children.Add(who);
                UpdateClock();
            }
            Content = root;
            root.Opacity = 0;

            tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            tick.Tick += (s, e) => UpdateClock();
            tick.Start();
            Closed += (s, e) => tick.Stop();
            // Clicking or typing on it (only possible once Windows is unlocked) also sends it away.
            MouseDown += (s, e) => MacLock.Away();
            KeyDown += (s, e) => MacLock.Away();
        }

        private static string Initials(string name)
        {
            var parts = (name ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return "?";
            string s = parts[0].Substring(0, 1);
            if (parts.Length > 1) s += parts[parts.Length - 1].Substring(0, 1);
            return s.ToUpperInvariant();
        }

        private void UpdateClock()
        {
            if (time == null) return;
            var now = DateTime.Now;
            string t = now.ToString(Settings.Clock24h ? "H:mm" : "h:mm", System.Globalization.CultureInfo.CurrentCulture);
            string d = Region.WeekdayDate(now);
            if (time.Text != t) time.Text = t;
            if (date.Text != d) date.Text = d;
        }

        public void Enter(bool fade)
        {
            if (!fade) { root.Opacity = 1; return; }
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
            zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.03, 1, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease });
            zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.03, 1, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease });
        }

        /// <summary>The clock and name lift away, then the picture fades and settles into the desktop.</summary>
        public void Leave(Action done)
        {
            if (leaving) return;
            leaving = true;
            var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
            var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
            if (clock != null)
            {
                clockLift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -Height * 0.05, TimeSpan.FromMilliseconds(280)) { EasingFunction = easeIn });
                clock.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240)));
                user.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200)));
            }
            var fade = new DoubleAnimation(root.Opacity, 0, TimeSpan.FromMilliseconds(420)) { BeginTime = TimeSpan.FromMilliseconds(120), EasingFunction = easeOut };
            fade.Completed += (s, e) => done();
            zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 1.04, TimeSpan.FromMilliseconds(540)) { EasingFunction = easeOut });
            zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 1.04, TimeSpan.FromMilliseconds(540)) { EasingFunction = easeOut });
            root.BeginAnimation(OpacityProperty, fade);
        }

        internal bool Leaving { get { return leaving; } }
    }
}
