using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacLook
{
    /// <summary>
    /// MacLook.exe --selftest &lt;folder&gt;: opens every part of Mac Look one after another and saves a picture of
    /// each into the folder, drawn over a made-up background (ScreenCapture.TestPattern), so the pictures never
    /// contain anything from the real screen. Errors logged while it runs are listed in report.txt. Then it quits.
    /// For checking the look of things without anyone clicking through them.
    /// </summary>
    internal static class SelfTest
    {
        private static string dir;
        private static int shotNo;
        private static readonly List<string> report = new List<string>();
        private static readonly List<string> errors = new List<string>();
        private static readonly List<KeyValuePair<int, Action>> steps = new List<KeyValuePair<int, Action>>();

        public static void Run(string folder)
        {
            dir = folder;
            Directory.CreateDirectory(dir);
            foreach (var f in Directory.GetFiles(dir, "*.png")) File.Delete(f);
            report.Add("background: " + (ScreenCapture.TestBackdrop ?? "made-up pattern"));
            Program.LogHook = s =>
            {
                if (s.Contains("Exception") || s.Contains("   at ")) errors.Add(s);
                else report.Add("  log: " + (s.Length > 300 ? s.Substring(0, 300) + "..." : s));
            };
            // Why does a panel close? Note what took the focus.
            foreach (var w in new Window[] { Program.ControlCenter, Program.Spotlight, Program.AboutWin, Program.WifiMenu, Program.SoundMenu, Program.NotificationCenter, Program.ForceQuitWin })
            {
                var win = w;
                win.Deactivated += (s, e) => report.Add("  [" + win.Title + " lost focus to " + Foreground() + "]");
                win.IsVisibleChanged += (s, e) => { if (!win.IsVisible) report.Add("  [" + win.Title + " hidden]"); };
            }
            Plan();
            Next(0);
        }

        private static string Foreground()
        {
            IntPtr h = Native.GetForegroundWindow();
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            string name = "?";
            try { name = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { }
            var t = new System.Text.StringBuilder(256);
            return name + (pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id ? " (Mac Look: " + Title(h) + ")" : "");
        }

        private static string Title(IntPtr h)
        {
            foreach (Window w in Application.Current.Windows)
                if (new System.Windows.Interop.WindowInteropHelper(w).Handle == h) return w.GetType().Name + " '" + w.Title + "'";
            return "other";
        }

        private static void Step(int waitMs, Action a) { steps.Add(new KeyValuePair<int, Action>(waitMs, a)); }

        private static void Next(int i)
        {
            if (i >= steps.Count) { Finish(); return; }
            Launcher.Later(steps[i].Key, () =>
            {
                try { steps[i].Value(); }
                catch (Exception ex) { errors.Add("step " + i + ": " + ex); }
                Next(i + 1);
            });
        }

        private static void Plan()
        {
            // The bars, once live glass has had a few frames.
            // Keep the Dock up for the pictures (put back before quitting, so it's never saved).
            Step(2500, () => { keepAutoHide = Settings.DockAutoHide; Settings.DockAutoHide = false; Program.Dock.ShowDock(); });
            Step(900, () => { Shot(Program.MenuBar, "menubar"); Shot(Program.Dock, "dock"); });

            // Panels.
            Panel(Program.ControlCenter, "control-center");
            Panel(Program.WifiMenu, "wifi-menu");
            Panel(Program.SoundMenu, "sound-menu");
            Panel(Program.NotificationCenter, "notification-center");
            Panel(Program.AboutWin, "about");
            Panel(Program.ForceQuitWin, "force-quit");

            // Spotlight, every tab, then a search.
            Step(10, () =>
            {
                ClipboardHistory.AddForTest("https://github.com/KingCreeper531/MacLook");
                ClipboardHistory.AddForTest("Meeting moved to 3:30 tomorrow.\nBring the slides.");
                ClipboardHistory.AddForTest("12 * (3 + 4) = 84");
            });
            Step(300, () => Program.Spotlight.Open());
            for (int t = 0; t < 4; t++)
            {
                int tab = t;
                Step(500, () => Call(Program.Spotlight, "SelectTab", tab));
                Step(600, () => Shot(Program.Spotlight, "spotlight-tab" + tab));
            }
            Step(300, () => { Call(Program.Spotlight, "SelectTab", 0); Field<TextBox>(Program.Spotlight, "box").Text = "set"; });
            Step(700, () => Shot(Program.Spotlight, "spotlight-search"));
            Step(300, () => { Field<TextBox>(Program.Spotlight, "box").Text = "12*(3+4)"; });
            Step(500, () => Shot(Program.Spotlight, "spotlight-calc"));
            Step(200, () => Program.Spotlight.HidePanel());

            // Every Settings page.
            var sections = (string[][])typeof(SettingsWindow).GetField("Sections", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            foreach (var s in sections.Where(x => x.Length > 1))
            {
                string name = s[0];
                Step(450, () => Program.SettingsWin.Open(name));
                Step(450, () => Shot(Program.SettingsWin, "settings-" + Slug(name)));
            }
            Step(200, () => Program.SettingsWin.Close());

            // Launchpad and Mission Control.
            Step(600, () => Program.Launchpad.Toggle());
            Step(4000, () => Shot(Program.Launchpad, "launchpad"));   // icons arrive a few at a time
            Step(200, () => Program.Launchpad.Toggle());
            Step(700, () => Program.MissionControl.Toggle());
            Step(900, () => Shot(Program.MissionControl, "mission-control"));
            Step(200, () => Program.MissionControl.Toggle());

            // Live Activity: a timer, then (fake) music, each closed and opened.
            Step(800, () => LiveTimer.Start(5));
            Step(900, () => Shot(Program.MenuBar, "menubar-timer"));
            Step(200, () => OpenActivity());
            Step(900, () => Shot(Activity(), "activity-timer"));
            Step(200, () => { var a = Activity(); if (a != null) a.Retract(); LiveTimer.Cancel(); LiveTimer.Dismiss(); });
            Step(800, () => NowPlaying.FakeForTest("Northern Lights Over the Valley", "The Glass Orchestra", "Liquid Skies", "Music", FakeArt()));
            Step(1500, () => Shot(Program.MenuBar, "menubar-music"));
            Step(200, () => OpenActivity());
            Step(900, () => Shot(Activity(), "activity-music"));
            Step(1500, () =>
            {
                Shot(Activity(), "activity-music-later");
                var a = Activity();
                var isl = (Border)typeof(LiveActivityWindow).GetField("island", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(a);
                var clip = (RectangleGeometry)isl.Clip;
                var morph = (Spring)typeof(LiveActivityWindow).GetField("morph", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(a);
                report.Add("  music card: island " + isl.Width + "x" + isl.Height + " (actual " + isl.ActualWidth + "x" + isl.ActualHeight + "), clip " + clip.Rect + ", morph " + morph.Value + " running=" + morph.Running + ", window " + a.ActualWidth + "x" + a.ActualHeight);
            });
            Step(200, () => { var a = Activity(); if (a != null) a.Retract(); });
            Step(600, () => MiniPlayer.Toggle());
            Step(1000, () => Shot(MiniWindow(), "mini-player"));
            Step(200, () => MiniPlayer.Toggle());

            // Screen savers in every lighting, then the exit with the bars gliding back in.
            Step(10, () => ScreenSaver.TestHold = true);
            foreach (var light in new[] { "morning", "day", "evening", "night" })
            {
                string l = light;
                Step(700, () => ScreenSaver.Preview("aerial", l));
                Step(1600, () => ShotSavers("saver-aerial-" + l));
            }
            Step(300, () => { ScreenSaver.TestHold = false; ScreenSaver.Dismiss(); });
            Step(1500, () => { ScreenSaver.TestHold = true; ScreenSaver.Preview("retro", "auto"); });
            Step(2000, () => ShotSavers("saver-retro"));
            Step(300, () => { ScreenSaver.TestHold = false; ScreenSaver.Dismiss(); });
            Step(1500, () => { Shot(Program.MenuBar, "menubar-after-saver"); Shot(Program.Dock, "dock-after-saver"); });
        }

        private static void Panel(GlassPanel p, string name)
        {
            Step(300, () => p.Open());
            Step(700, () => Shot(p, name));
            Step(100, () => p.HidePanel());
        }

        private static void OpenActivity()
        {
            var pill = Field<LivePill>(Program.MenuBar, "livePill");
            var win = (LiveActivityWindow)typeof(LivePill).GetMethod("Expanded", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(pill, null);
            win.Open(pill, false);
        }

        private static LiveActivityWindow Activity()
        {
            var pill = Field<LivePill>(Program.MenuBar, "livePill");
            return (LiveActivityWindow)typeof(LivePill).GetField("expanded", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pill);
        }

        private static Window MiniWindow()
        {
            return (Window)typeof(MiniPlayer).GetField("win", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        }

        private static void ShotSavers(string name)
        {
            var list = (System.Collections.IEnumerable)typeof(ScreenSaver).GetField("windows", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            int n = 0;
            foreach (Window w in list) Shot(w, name + (n++ == 0 ? "" : "-" + n));
            if (n == 0) report.Add(name + ": no screen saver window");
        }

        /// <summary>A made-up album cover: a bold gradient with a sun, as PNG bytes.</summary>
        private static byte[] FakeArt()
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x2B, 0x1E, 0x6B), Color.FromRgb(0xF2, 0x5C, 0x54), 60), null, new Rect(0, 0, 300, 300));
                dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xFF, 0xD1, 0x66)), null, new Point(190, 120), 55, 55);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(160, 0x10, 0x10, 0x30)), null, new Rect(0, 200, 300, 100));
            }
            var rtb = new RenderTargetBitmap(300, 300, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var ms = new MemoryStream()) { enc.Save(ms); return ms.ToArray(); }
        }

        /// <summary>Picture of one of our windows, composited over the made-up background where it sits on screen.</summary>
        private static void Shot(Window w, string name)
        {
            string file = (++shotNo).ToString("00") + "-" + name + ".png";
            if (w == null || !w.IsVisible) { report.Add(file + ": NOT VISIBLE"); return; }
            if (w.ActualWidth < 1 || w.ActualHeight < 1) { report.Add(file + ": empty window"); return; }
            var src = PresentationSource.FromVisual(w);
            double s = src == null ? 1 : src.CompositionTarget.TransformToDevice.M11;
            int pw = (int)Math.Ceiling(w.ActualWidth * s), ph = (int)Math.Ceiling(w.ActualHeight * s);
            double k = Math.Min(1, Math.Min(4000.0 / pw, 3000.0 / ph));
            int ow = (int)(pw * k), oh = (int)(ph * k);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                // The made-up background where the window sits, then the whole window (margins and all) on top.
                var bg = ScreenCapture.CaptureRegion((int)Math.Round(w.Left * s), (int)Math.Round(w.Top * s), pw, ph);
                if (bg != null) dc.DrawImage(BitmapSource.Create(bg.W, bg.H, 96, 96, PixelFormats.Bgr32, null, bg.D, bg.W * 4), new Rect(0, 0, ow, oh));
                var vb = new VisualBrush(w) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, w.ActualWidth, w.ActualHeight) };
                dc.DrawRectangle(vb, null, new Rect(0, 0, ow, oh));
            }
            var rtb = new RenderTargetBitmap(ow, oh, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(Path.Combine(dir, file))) enc.Save(fs);
            report.Add(file + ": " + ow + "x" + oh);
        }

        private static void Call(object o, string method, params object[] args)
        {
            o.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public).Invoke(o, args);
        }

        private static T Field<T>(object o, string name)
        {
            return (T)o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(o);
        }

        private static string Slug(string s) { return new string(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()); }

        private static bool keepAutoHide = true;

        private static void Finish()
        {
            Settings.DockAutoHide = keepAutoHide;
            ScreenSaver.TestHold = false;
            Program.LogHook = null;
            var lines = new List<string>(report);
            lines.Add("");
            lines.Add("Errors logged: " + errors.Count);
            lines.AddRange(errors);
            File.WriteAllLines(Path.Combine(dir, "report.txt"), lines.ToArray());
            Program.Quit();
        }
    }
}
