using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

        /// <summary>
        /// --selftest dir --cpu: how much processor time Mac Look takes while you just sit there, with each menu bar
        /// style, without and with a track playing (the waveform redraws). 10 seconds each, on the hidden desktop.
        /// </summary>
        public static void RunCpu(string folder)
        {
            dir = folder;
            Directory.CreateDirectory(dir);
            Program.LogHook = s => { if (s.Contains("Exception") || s.Contains("   at ")) errors.Add(s); };
            keepStyle = Settings.MenuBarStyle;
            keepAutoHide = Settings.DockAutoHide;
            var me = System.Diagnostics.Process.GetCurrentProcess();
            TimeSpan cpu0 = TimeSpan.Zero;
            DateTime t0 = DateTime.UtcNow;
            Action start = () => { me.Refresh(); cpu0 = me.TotalProcessorTime; t0 = DateTime.UtcNow; };
            Func<string, Action> stop = label => () =>
            {
                me.Refresh();
                double used = (me.TotalProcessorTime - cpu0).TotalMilliseconds, wall = (DateTime.UtcNow - t0).TotalMilliseconds;
                report.Add(string.Format("{0,-34} {1,6:0.0}% of one core ({2:0.00}% of all {3})", label, 100 * used / wall, 100 * used / wall / Environment.ProcessorCount, Environment.ProcessorCount));
            };
            // Startup work (the app list, icons) runs first on its own, so it isn't counted against either style.
            Step(4000, () => { Settings.DockAutoHide = false; Program.Dock.ShowDock(); Settings.MenuBarStyle = "transparent"; Program.MenuBar.ApplyGlass(); });
            Step(3000, start);
            Step(10000, stop("(startup, transparent bar)"));
            Step(10, () => { Settings.MenuBarStyle = "glass"; Program.MenuBar.ApplyGlass(); });
            Step(3000, start);
            Step(10000, stop("glass bar, nothing playing"));
            Step(10, () => { Settings.MenuBarStyle = "transparent"; Program.MenuBar.ApplyGlass(); });
            Step(3000, start);
            Step(10000, stop("transparent bar, nothing playing"));
            // The desktop widgets showing (the four you get first, plus a world clock and Ask AI): two clocks tick
            // every second, so this is the one to watch. Kept in the test folder, weather made up.
            Step(10, () =>
            {
                Settings.MenuBarStyle = "glass"; Program.MenuBar.ApplyGlass();
                string file = Path.Combine(dir, "widgets.txt");
                if (File.Exists(file)) File.Delete(file);
                Widgets.UseFile(file);
                WeatherService.Fake = FakeWeather(2, true, false);
                Settings.WidgetsSeeded = false;
                Widgets.Start();
                Widgets.Add("clock", "m");
                Widgets.Add("ai", "m");
            });
            Step(3000, start);
            Step(10000, () => { stop("glass bar, " + Widgets.Placed.Count + " widgets, nothing playing")(); });
            // The same, plus a large Storm Central widget kept on its Radar tab: the scope's beam turns all the time.
            Step(10, () =>
            {
                StormCentralService.Fake = FakeStorm("warning");
                StormCentralWidget.AnimateInTest = true;
                Widgets.Add("stormcentral", "l", "radar@");
            });
            Step(3000, start);
            Step(10000, () => { stop("glass bar, " + Widgets.Placed.Count + " widgets with Storm Central's radar turning")(); });
            // An app comes to the front: the beam rests until you're back on the desktop.
            Step(10, () => Widgets.AppInFront = true);
            Step(3000, start);
            Step(10000, () => { stop("glass bar, " + Widgets.Placed.Count + " widgets, radar resting behind an app")(); });
            Step(10, () => { Widgets.AppInFront = false; StormCentralWidget.AnimateInTest = false; StormCentralService.Fake = null; });
            Step(10, () => Widgets.Stop());
            Step(10, () => { Settings.MenuBarStyle = "glass"; Program.MenuBar.ApplyGlass(); });
            Step(10, () => NowPlaying.FakeForTest("Northern Lights Over the Valley", "The Glass Orchestra", "Liquid Skies", "Music", FakeArt()));
            Step(3000, start);
            Step(10000, stop("glass bar, track playing"));
            Step(10, () => { Settings.MenuBarStyle = "transparent"; Program.MenuBar.ApplyGlass(); });
            Step(3000, start);
            Step(10000, stop("transparent bar, track playing"));
            Step(10, () => { Settings.MenuBarStyle = keepStyle; Program.MenuBar.ApplyGlass(); });
            Next(0);
        }

        // ------------------------------------------------------------------ widgets (--widgets)

        /// <summary>
        /// --selftest dir --widgets: every widget in every size, the gallery, the faded look, and what the Claude
        /// and AI buttons would open (logged, never opened). Widgets are kept in the test folder, and the weather
        /// is made up, so nothing is sent anywhere.
        /// </summary>
        public static void RunWidgets(string folder)
        {
            dir = folder;
            Directory.CreateDirectory(dir);
            foreach (var f in Directory.GetFiles(dir, "*.png")) File.Delete(f);
            Program.LogHook = s =>
            {
                if (s.Contains("Exception") || s.Contains("   at ")) errors.Add(s);
                else report.Add("  log: " + (s.Length > 300 ? s.Substring(0, 300) + "..." : s));
            };
            string file = Path.Combine(dir, "widgets.txt");
            if (File.Exists(file)) File.Delete(file);
            Widgets.UseFile(file);
            var sc = StormCentral.Location();
            report.Add("Storm Central installed: " + StormCentral.Installed + ", location found: " + (sc != null) + (sc != null ? " (" + (sc.Gps ? "GPS" : "picked") + ", " + (sc.Celsius ? "C" : "F") + ")" : ""));
            report.Add("Claude app installed: " + ClaudeWidget.Installed + ", Ollama installed: " + OllamaWidget.Installed);
            Forecast parsed = ParseSavedWeather();
            ParseSavedStormCentral();
            LocalAiAdvice();
            SpotlightJunk();
            {
                var day = new DateTime(2026, 12, 3, 23, 12, 0);
                var parts = new List<string>();
                foreach (var name in new[] { "en-US", "en-GB", "de-DE", "fr-FR", "es-ES", "pt-BR", "ja-JP" })
                {
                    Region.TestCulture = new System.Globalization.CultureInfo(name);
                    parts.Add(name + " \"" + Region.WeekdayDate(day) + "\" / menu bar \"" + Region.MonthDay(day, true, System.Globalization.CultureInfo.InvariantCulture) + "\"");
                }
                Region.TestCulture = null;
                report.Add("dates by region: " + string.Join("; ", parts.ToArray()));
            }
            report.Add("monitors: " + string.Join("; ", Monitors.Read().Select(m => m.Key + " = " + (m.Value.Name ?? "(no name)") + ", " + (Monitors.HzText(m.Value.Hz) ?? "?")).ToArray()) +
                       "; laptop panel reads as \"" + Monitors.Tidy("", 11) + "\", generic monitor as " + (Monitors.Tidy("Generic PnP Monitor", 10) ?? "(Display n)"));
            WeatherService.Fake = FakeWeather(2, true, false);
            StormCentralService.Fake = FakeStorm("warning");
            Step(2500, () => { Settings.WidgetsSeeded = false; Widgets.Start(); });
            Step(1500, () =>
            {
                report.Add("first-start widgets: " + string.Join(", ", Widgets.Placed.Select(w => w.Kind + "/" + w.Size + " at " + Math.Round(w.X) + "," + Math.Round(w.Y))));
                foreach (var w in Widgets.Placed.ToList()) Shot(w.Window, "widget-" + w.Kind + "-" + w.Size);
            });
            // The glass is a live grab of what's behind each widget (other widgets left out), not a wallpaper picture.
            Step(1200, () =>
            {
                var glassy = Widgets.Placed.Where(w => w.Kind != "weather").ToList();
                report.Add("live glass: " + glassy.Count(w => w.Window.ShowsLiveGlass) + " of " + glassy.Count + " glass widgets show what's behind them" +
                           (LiveGlass.Unsupported ? " (this Windows can't, so they use the wallpaper picture)" : ""));
                glassGrabs = LiveGlass.Grabs;
            });
            // Nothing changes behind them for 30 s: each grab briefly takes the widgets out of screen capture (a
            // flicker on some PCs), so they should look again less and less often, not every 3 s.
            Step(30000, () =>
            {
                int n = Widgets.Placed.Count(w => w.Window.ShowsLiveGlass);
                int grabs = LiveGlass.Grabs - glassGrabs;
                report.Add("live glass, 30 s with nothing changing: " + grabs + " grabs for " + n + " widgets (a grab every 3 s would be " + (n * 10) + ")"
                    + (n > 0 && grabs > n * 5 ? "  <-- TOO MANY" : ""));
            });
            // Every other kind and size.
            var more = new[] { "weather s", "weather l", "stormcentral s", "stormcentral m", "stormcentral l", "claude s", "ai m", "ollama m", "ollama l", "clock m", "calendar m", "calendar l" };
            foreach (var m in more)
            {
                var p = m.Split(' ');
                Step(300, () => { var w = Widgets.Add(p[0], p[1]); if (w == null) report.Add("could not add " + m); });
                Step(900, () => { var w = Widgets.Placed.Last(); Shot(w.Window, "widget-" + w.Kind + "-" + w.Size); });
            }
            Step(300, () =>
            {
                var a = AiApps.ByName("File Explorer", "Calculator");
                Widgets.Add("app", "s", a == null ? "" : a.Key);
            });
            Step(900, () => { var w = Widgets.Placed.Last(); Shot(w.Window, "widget-app-s"); });
            // A region whose weeks start on Monday (most of Europe): the calendar follows it.
            Step(10, () =>
            {
                report.Add("region: weeks start " + Region.FirstDay + ", week " + Region.Week(DateTime.Today) + ", 24-hour clock " + Settings.Clock24h);
                Region.TestFirstDay = DayOfWeek.Monday;
                Widgets.DataChanged(Widgets.Placed.First(x => x.Kind == "calendar" && x.Size == "l"), true);
            });
            Step(900, () =>
            {
                Shot(Widgets.Placed.First(x => x.Kind == "calendar" && x.Size == "l").Window, "calendar-monday-first");
                report.Add("  monday-first: week " + Region.Week(DateTime.Today) + ", letters " + string.Join("", Region.Letters()));
                Region.TestFirstDay = null;
                Widgets.DataChanged(Widgets.Placed.First(x => x.Kind == "calendar" && x.Size == "l"), true);
            });
            // Choices people make: a digital clock in 12 and 24 hours, a clock for another city, chosen world
            // cities, and weather hours in 24 hours and °C.
            bool keep24 = Settings.Clock24h;
            string keepUnit = Settings.TempUnit;
            Step(10, () => { Settings.Clock24h = false; Widgets.Add("clock", "s", "digital"); Widgets.Add("clock", "s", "analog,Tokyo"); Widgets.Add("clock", "m", "Mumbai,Berlin,São Paulo"); });
            Step(900, () =>
            {
                var cl = Widgets.Placed.Where(x => x.Kind == "clock").ToList();
                Shot(cl.First(x => x.Data == "digital").Window, "clock-digital-12h");
                Shot(cl.First(x => x.Data == "analog,Tokyo").Window, "clock-tokyo");
                Shot(cl.First(x => x.Data == "Mumbai,Berlin,São Paulo").Window, "clock-chosen-cities");
                Settings.Clock24h = true;
                Settings.TempUnit = "c";
                Widgets.Refresh();
            });
            Step(900, () =>
            {
                Shot(Widgets.Placed.First(x => x.Data == "digital").Window, "clock-digital-24h");
                var wm = Widgets.Placed.First(x => x.Kind == "weather" && x.Size == "m");
                var p = WeatherWidget.PlaceFor(wm);
                report.Add("settings: 24-hour clock, °C -> weather place in " + (p == null ? "?" : p.Celsius ? "C" : "F") +
                           ", digital clock reads " + string.Join(" ", All<TextBlock>(Widgets.Placed.First(x => x.Data == "digital").Window).Select(t => t.Text).Where(t => t.Length > 0).ToArray()));
                var hours = WeatherService.Fake;
                if (parsed != null) { WeatherService.Fake = parsed; }
            });
            Step(1200, () =>
            {
                Shot(Widgets.Placed.First(x => x.Kind == "weather" && x.Size == "m").Window, "weather-24h");
                Settings.Clock24h = keep24; Settings.TempUnit = keepUnit;
                WeatherService.Fake = FakeWeather(2, true, false);
                foreach (var w in Widgets.Placed.Where(x => x.Kind == "clock" && x.Data.Length > 0).ToList()) Widgets.Remove(w);
                Widgets.Refresh();
            });
            Step(600, () => { });
            // Weather with no place yet: the city box.
            Step(300, () => Widgets.Add("weather", "m", "-"));
            Step(900, () => { var w = Widgets.Placed.Last(); Shot(w.Window, "weather-no-place"); Widgets.Remove(w); });
            Step(600, () => { });
            Step(10, () => report.Add("all widgets: " + Widgets.Placed.Count + ", overlapping pairs: " + Overlapping()));

            // Weather in other skies, and with a warning out.
            foreach (var v in new[] { new object[] { 0, false, false, "night-clear" }, new object[] { 73, true, false, "snow" }, new object[] { 95, true, true, "storm-warning" }, new object[] { 63, true, false, "rain" } })
            {
                var vv = v;
                Step(10, () => { WeatherService.Fake = FakeWeather((int)vv[0], (bool)vv[1], (bool)vv[2]); });
                Step(1300, () => { var w = Widgets.Placed.First(x => x.Kind == "weather" && x.Size == "m"); Shot(w.Window, "weather-" + (string)vv[3]); });
            }
            if (parsed != null)
            {
                // The real Open-Meteo and NWS answers for Norman, OK, as the widget draws them.
                Step(10, () => { WeatherService.Fake = parsed; });
                Step(1300, () =>
                {
                    Shot(Widgets.Placed.First(x => x.Kind == "weather" && x.Size == "m").Window, "weather-parsed-m");
                    Shot(Widgets.Placed.First(x => x.Kind == "weather" && x.Size == "l").Window, "weather-parsed-l");
                });
            }
            Step(10, () => { WeatherService.Fake = FakeWeather(2, true, false); });

            // Storm Central: on its own (automatic), then every tab, with a warning out, storms on their way, all calm
            // and a place outside the US.
            foreach (var sv in new[] { "warning", "storms", "calm", "abroad" })
            {
                var v = sv;
                foreach (var tv in new[] { "", "daily", "radar", "alerts", "air" })
                {
                    var tab = tv;
                    if (v != "warning" && (tab == "daily" || tab == "air")) continue;   // the same in every scenario but these
                    Step(10, () =>
                    {
                        StormCentralService.Fake = FakeStorm(v);
                        foreach (var w in Widgets.Placed.Where(x => x.Kind == "stormcentral")) { w.Data = tab.Length > 0 ? tab + "@" : ""; Widgets.DataChanged(w, true); }
                    });
                    Step(1300, () =>
                    {
                        foreach (var w in Widgets.Placed.Where(x => x.Kind == "stormcentral")) Shot(w.Window, "stormcentral-" + v + "-" + (tab.Length > 0 ? tab : "auto") + "-" + w.Size);
                        var m = Widgets.Placed.First(x => x.Kind == "stormcentral" && x.Size == "m");
                        report.Add("  storm central (" + v + ", " + (tab.Length > 0 ? tab : "auto -> " + StormCentralWidget.AutoTab(StormCentralService.Fake)) + ") medium reads: " +
                                   string.Join(" | ", All<TextBlock>(m.Window).Select(t => t.Text).Where(t => t.Length > 0).ToArray()));
                    });
                }
            }
            // A tab chosen by clicking it on the card is kept.
            Step(10, () =>
            {
                StormCentralService.Fake = FakeStorm("warning");
                var m = Widgets.Placed.First(x => x.Kind == "stormcentral" && x.Size == "m");
                m.Data = "";
                Widgets.DataChanged(m, true);
            });
            Step(600, () =>
            {
                var m = Widgets.Placed.First(x => x.Kind == "stormcentral" && x.Size == "m");
                Click(m.Window, "Radar");
                report.Add("  storm central: after clicking Radar the medium keeps \"" + m.Data + "\" (expected radar@)");
            });

            // What the buttons do (logged, not opened).
            Step(500, () =>
            {
                var claude = Widgets.Placed.First(x => x.Kind == "claude" && x.Size == "m");
                TypeInto(claude.Window, "How do tornadoes form?");
                var ai = Widgets.Placed.First(x => x.Kind == "ai");
                TypeInto(ai.Window, "Plan a weekend trip");
                Click(ai.Window, "ChatGPT");
                TypeInto(ai.Window, "Explain radar");
                Click(ai.Window, "Gemini");
                // Typed but not sent, then Copilot clicked: no link takes a question, so it's copied.
                All<System.Windows.Controls.TextBox>(ai.Window).First().Text = "Summarize this week's storms";
                Click(ai.Window, "Copilot");
                var note = All<TextBlock>(ai.Window).FirstOrDefault(x => x.Text.StartsWith("Copied"));
                report.Add("  ask ai note after Copilot: " + (note == null ? "(none)" : note.Text));
                Click(ai.Window, "Perplexity");
                var ol = Widgets.Placed.First(x => x.Kind == "ollama" && x.Size == "l");
                TypeInto(ol.Window, "Write a haiku about rain");
                Click(claude.Window, "Claude Code");
                Click(Widgets.Placed.First(x => x.Kind == "app").Window, null);
                Click(Widgets.Placed.First(x => x.Kind == "weather").Window, null);
                Click(Widgets.Placed.First(x => x.Kind == "stormcentral").Window, null);
            });
            Step(900, () =>
            {
                Shot(Widgets.Placed.First(x => x.Kind == "ollama" && x.Size == "l").Window, "widget-ollama-answer");
                Shot(Widgets.Placed.First(x => x.Kind == "ai").Window, "widget-ai-after");
            });
            // Local AI, step by step: no Ollama, Ollama stopped, no model yet, then the download (faked) with a
            // question waiting for it, and the advice again from the menu.
            foreach (var stv in new[] { "missing", "stopped", "nomodels" })
            {
                var st = stv;
                Step(10, () =>
                {
                    OllamaWidget.TestState = st;
                    OllamaWidget.TestModels = new List<string>();
                    foreach (var w in Widgets.Placed.Where(x => x.Kind == "ollama")) Widgets.DataChanged(w, true);
                });
                Step(900, () =>
                {
                    Shot(Widgets.Placed.First(x => x.Kind == "ollama" && x.Size == "l").Window, "localai-" + st + "-l");
                    Shot(Widgets.Placed.First(x => x.Kind == "ollama" && x.Size == "m").Window, "localai-" + st + "-m");
                });
            }
            Step(10, () =>
            {
                var ol = Widgets.Placed.First(x => x.Kind == "ollama" && x.Size == "l");
                var pick = ModelAdvice.For(Hardware.Current);
                OllamaWidget.AskIn(ol, "What can you do offline?");
                OllamaWidget.TestState = "ready";
                OllamaWidget.TestModels = new List<string> { pick.Tag };
                Click(ol.Window, "Download " + pick.Name);
            });
            Step(350, () => Shot(Widgets.Placed.First(x => x.Kind == "ollama" && x.Size == "l").Window, "localai-downloading"));
            Step(1500, () =>
            {
                var ol = Widgets.Placed.First(x => x.Kind == "ollama" && x.Size == "l");
                Shot(ol.Window, "localai-ready-answer");
                report.Add("  local ai model after download: " + ol.Data + ", waiting question answered: " + All<TextBlock>(ol.Window).Any(t => t.Text.StartsWith("You asked: What can you do offline?")));
                OllamaWidget.ShowAdvice(ol);
            });
            Step(900, () => Shot(Widgets.Placed.First(x => x.Kind == "ollama" && x.Size == "l").Window, "localai-advice"));
            Step(10, () =>
            {
                OllamaWidget.TestState = null; OllamaWidget.TestModels = null;
                foreach (var w in Widgets.Placed.Where(x => x.Kind == "ollama")) Widgets.DataChanged(w, true);
            });
            // An app comes to the front: they fade back. Then the desktop is clicked: they come up.
            Step(10, () => Widgets.SetDimmed(true));
            Step(700, () => { var w = Widgets.Placed.First(); Shot(w.Window, "widget-faded"); report.Add("  faded opacity: " + w.Window.Opacity.ToString("0.00")); });
            Step(10, () => Widgets.SetDimmed(false));
            Step(700, () => report.Add("  back up opacity: " + Widgets.Placed.First().Window.Opacity.ToString("0.00")));
            // Resize, move by dragging is live-only; remove, then the file must match.
            Step(10, () => { var w = Widgets.Placed.First(x => x.Kind == "clock" && x.Size == "s"); Widgets.Resize(w, "m"); });
            Step(800, () => { var w = Widgets.Placed.First(x => x.Kind == "clock" && x.Size == "m"); Shot(w.Window, "widget-clock-resized"); });
            Step(10, () => { var w = Widgets.Placed.First(x => x.Kind == "calendar" && x.Size == "l"); Widgets.Remove(w); });
            Step(600, () =>
            {
                var lines = File.ReadAllLines(file).Where(l => !l.StartsWith("#")).ToList();
                report.Add("widgets.txt: " + lines.Count + " widgets saved, " + Widgets.Placed.Count + " placed, calendar/l removed: " + !lines.Any(l => l.StartsWith("calendar | l")));
            });
            // The gallery: weather, Claude, then picking an app.
            Step(10, () => Gallery.Show("weather"));
            Step(1200, () => Shot(Gallery.Window, "gallery-weather"));
            Step(10, () => Gallery.Show("claude"));
            Step(900, () => Shot(Gallery.Window, "gallery-claude"));
            Step(10, () => Gallery.Show("ai"));
            Step(900, () => Shot(Gallery.Window, "gallery-ai"));
            Step(10, () => Gallery.PickApp(null));
            Step(1500, () => Shot(Gallery.Window, "gallery-pick-app"));
            Step(10, () => Gallery.Close());
            Step(600, () =>
            {
                report.Add("gallery closed: " + !Gallery.IsOpen);
                var ca = AiApps.ByName("Claude");
                report.Add("Claude in the app list: " + (ca == null ? "no" : (ca.Path.Contains("!") ? "Store package" : "desktop shortcut") + ", own logo from the package: " + (ca.Path.Contains("!") && AiApps.PackageLogo(ca.Path) != null)));
            });
            // A PC without Claude, Ollama or Storm Central: what you get first, and where Claude's buttons go.
            Step(10, () =>
            {
                Widgets.Stop();
                AiApps.PretendMissing.UnionWith(new[] { "claude", "ollama", "stormcentral" });
                string bare = Path.Combine(dir, "widgets-bare.txt");
                if (File.Exists(bare)) File.Delete(bare);
                Widgets.UseFile(bare);
                Settings.WidgetsSeeded = false;
                Widgets.Start();
            });
            Step(1500, () =>
            {
                report.Add("without Claude, Ollama, Storm Central: first-start widgets " + string.Join(", ", Widgets.Placed.Select(w => w.Kind + "/" + w.Size)) +
                           "; gallery offers " + string.Join(", ", Widgets.Kinds.Where(k => k.Available).Select(k => k.Id)));
                var wx = Widgets.Placed.FirstOrDefault(x => x.Kind == "weather");
                if (wx != null) Shot(wx.Window, "weather-without-storm-central");
                Gallery.Show("ollama");
                Widgets.Add("claude", "m");
            });
            Step(900, () =>
            {
                var c = Widgets.Placed.Last();
                Shot(c.Window, "claude-without-app");
                Shot(Gallery.Window, "gallery-local-ai-without-ollama");
                Gallery.Close();
                TypeInto(c.Window, "Hello there");
                Click(c.Window, "Claude Code");
            });
            // Still no Storm Central, but Windows knows where this PC is (made up here: nothing is asked of Windows).
            Step(10, () =>
            {
                DeviceLocation.Fake = new StormCentral.Place { Lat = 51.51, Lon = -0.13, Name = "London, England", Gps = true, Celsius = true, Kmh = true };
                Widgets.Add("weather", "s");
                Widgets.Add("stormcentral", "m", "air@");
            });
            Step(1500, () =>
            {
                var wx = Widgets.Placed.Last(x => x.Kind == "weather");
                var scw = Widgets.Placed.Last(x => x.Kind == "stormcentral");
                var p = WeatherWidget.PlaceFor(wx);
                report.Add("without Storm Central, with Windows location on: weather uses " + (p == null ? "NOTHING" : p.Name + " (" + (p.Celsius ? "C" : "F") + ")") +
                           "; storm central reads: " + string.Join(" | ", All<TextBlock>(scw.Window).Select(t => t.Text).Where(t => t.Length > 0).Take(6).ToArray()));
                if (p == null || p.Name != "London, England") errors.Add("weather widget didn't use Windows' location");
                Shot(scw.Window, "stormcentral-windows-location");
                // Place names from the reverse geocoder (answers written for the test, in its documented shape).
                string n, cc;
                DeviceLocation.Name("{\"city\":\"Paducah\",\"locality\":\"Paducah\",\"principalSubdivision\":\"Kentucky\",\"countryName\":\"United States of America\",\"countryCode\":\"US\"}", out n, out cc);
                string a = n + " [" + cc + "]";
                DeviceLocation.Name("{\"city\":\"\",\"locality\":\"Bergamo\",\"principalSubdivision\":\"Lombardy\",\"countryCode\":\"IT\"}", out n, out cc);
                string b = n + " [" + cc + "]";
                DeviceLocation.Name("{\"city\":\"\",\"locality\":\"\",\"principalSubdivision\":\"\",\"countryName\":\"\",\"countryCode\":\"\"}", out n, out cc);
                report.Add("  place names: " + a + ", " + b + ", nothing known -> " + (n ?? "(My Location)") + "; asks " + DeviceLocation.NameUrl(37.0834, -88.6001));
                DeviceLocation.Fake = null;
            });
            Step(300, () => { Widgets.Stop(); AiApps.PretendMissing.Clear(); });
            Next(0);
        }

        private static int Overlapping()
        {
            int n = 0;
            var all = Widgets.Placed;
            for (int i = 0; i < all.Count; i++)
                for (int j = i + 1; j < all.Count; j++)
                {
                    var a = WidgetSizes.Of(all[i].Size);
                    var ra = new Rect(all[i].X, all[i].Y, a.Width, a.Height);
                    var b = WidgetSizes.Of(all[j].Size);
                    if (ra.IntersectsWith(new Rect(all[j].X, all[j].Y, b.Width, b.Height))) n++;
                }
            return n;
        }

        /// <summary>
        /// The widget's real parsing, run on answers Open-Meteo and the NWS gave for Norman, Oklahoma (saved in
        /// tests\weather), and the exact requests it would make. Nothing is sent.
        /// </summary>
        private static Forecast ParseSavedWeather()
        {
            string fx = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tests", "weather");
            if (!Directory.Exists(fx)) { report.Add("weather samples not found (" + fx + "), real parsing not checked"); return null; }
            var keep = WeatherService.Download;
            var asked = new List<string>();
            string alerts = "alerts-norman-ok.json";
            WeatherService.Download = (url, accept) =>
            {
                asked.Add(url + (accept != null ? "  [" + accept + "]" : ""));
                string f = url.Contains("geocoding-api.") ? "geocode-norman.json" : url.Contains("api.weather.gov") ? alerts : "forecast-norman-ok.json";
                return File.ReadAllText(Path.Combine(fx, f));
            };
            Forecast last = null;
            try
            {
                var p = WeatherService.Geocode("Norman");
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                report.Add("weather, saved answers: city search found " + (p == null ? "nothing" : p.Name + " at " + p.Lat.ToString("0.0000", ci) + "," + p.Lon.ToString("0.0000", ci) + (p.Celsius ? " in C" : " in F")));
                if (p == null) return null;
                foreach (var a in new[] { "alerts-norman-ok.json", "alerts-with-warnings.json" })
                {
                    alerts = a;
                    var f = WeatherService.Fetch(p);
                    report.Add(string.Format(ci, "  {0}: now {1:0}° code {2} {3}, feels {4:0}°, H {5:0}° L {6:0}°, hours [{7}], days [{8}], alerts [{9}] level {10}",
                        a, f.Temp, f.Code, f.Day ? "day" : "night", f.Feels, f.Hi, f.Lo,
                        string.Join(" ", f.Hours.Select(h => h.Label + "=" + Math.Round(h.Temp) + "/" + h.Code).ToArray()),
                        string.Join(" ", f.Days.Select(d => d.Label + "=" + Math.Round(d.Lo) + ".." + Math.Round(d.Hi) + "/" + d.Rain + "%").ToArray()),
                        string.Join(", ", f.Alerts.ToArray()), f.AlertLevel ?? "-"));
                    last = f;
                }
                report.Add("  requests it would make: " + string.Join("  |  ", asked.Distinct().ToArray()));
            }
            catch (Exception ex) { report.Add("weather parsing FAILED: " + ex.GetType().Name + ": " + ex.Message); errors.Add(ex.ToString()); }
            finally { WeatherService.Download = keep; }
            return last;
        }

        /// <summary>
        /// The Local AI advice: for this PC, and for a range of other PCs, so it's right for everybody, not just here.
        /// </summary>
        /// <summary>Spotlight and Launchpad drop junk (Python consoles, manuals, uninstallers…) from anyone's Start menu, not just this PC's.</summary>
        private static void SpotlightJunk()
        {
            // name | path | expected: "app" (everywhere), "tool" (Spotlight only) or "junk" (hidden)
            string[] cases =
            {
                "Firefox|{x}/Mozilla Firefox/firefox.exe|app", "Git Bash|{x}/Git/git-bash.exe|app", "Blender 5.2|{x}/blender-launcher.exe|app",
                "Python 3.12 (64-bit)|{x}/Python312/python.exe|junk", "Python 3.14|PythonSoftwareFoundation.PythonManager!Python|junk",
                "IDLE (Python 3.12 64-bit)|{x}/Python312/Lib/idlelib/idle.pyw|junk", "PyDoc (Python 3.14)|PythonSoftwareFoundation!PyDoc|junk",
                "Python 3.14 Manuals|{x}/python314.chm|junk", "Python install manager|PythonSoftwareFoundation!PyManager|junk",
                "Node.js|{x}/nodejs/node.exe|junk", "Node.js command prompt|{x}/nodevars.bat|junk",
                "x64 Native Tools Command Prompt for VS 2022|{x}/cmd.exe|junk", "AutoHotkey Setup|{x}/AutoHotkey/Installer.ahk|junk",
                "New folder (2)|{x}/New folder (2)|junk", "Uninstall Audacity 4.0|{x}/unins000.exe|junk", "7-Zip Help|{x}/7-zip.chm|junk",
                "Call of Duty Modern Warfare 3 - Dedicated Server|steam://rungameid/1|junk",
                "Registry Editor|{x}/regedit.exe|tool", "Event Viewer|{x}/eventvwr.msc|tool", "Visual Studio 2022|{x}/devenv.exe|app",
                "Pythonista Garden|{x}/garden.exe|app", "Node Runner|{x}/noderunner.exe|app",
                "Sampler|{x}/sampler.exe|app", "HelpDesk|{x}/helpdesk.exe|app", "Manual Camera|{x}/cam.exe|app", "Setup Wizard Studio|{x}/sws.exe|app",
                "Tools for Desktop Apps|{x}/tools.exe|junk", "AutoHotkey Help File|{x}/AutoHotkey.chm|junk", "Python 3.12 Manuals (64-bit)|{x}/m.exe|junk",
                "Sample UWP Apps|{x}/s.exe|junk", "Git FAQs (Frequently Asked Questions)|{x}/faq.exe|junk",
            };
            int bad = 0;
            foreach (var c in cases)
            {
                var b = c.Split('|');
                var a = new AppEntry { Name = b[0], Path = b[1] };
                string got = AppCatalog.IsJunk(a) ? "junk" : AppCatalog.IsSystemTool(a) ? "tool" : "app";
                if (got != b[2]) { bad++; report.Add("  spotlight filter WRONG: " + b[0] + " -> " + got + " (want " + b[2] + ")"); }
            }
            report.Add("spotlight junk filter: " + (cases.Length - bad) + "/" + cases.Length + " right");
            if (bad > 0) errors.Add("spotlight junk filter got " + bad + " wrong");
            if (AppCatalog.Loaded)
                report.Add("  hidden from Spotlight on this PC: " + string.Join(", ", AppCatalog.All.Where(AppCatalog.IsJunk).Select(x => x.Name).OrderBy(x => x).ToArray()));
        }

        private static void LocalAiAdvice()
        {
            var pc = Hardware.Current;
            var me = ModelAdvice.For(pc);
            report.Add("local ai, this PC: " + string.Join(", ", pc.Gpus.Select(g => g.Name + " " + ModelAdvice.Gb(g.Gb) + (g.Usable ? " (usable)" : " (" + g.Note + ")")).ToArray()) +
                       "; memory " + ModelAdvice.Gb(pc.RamGb) + "; free " + (pc.FreeGb >= 0 ? ModelAdvice.Gb(pc.FreeGb) + " on " + pc.Drive : "?") +
                       " -> " + me.Tag + (me.OnGpu ? " on the GPU" : " on the CPU") + (me.Warning != null ? " [" + me.Warning + "]" : ""));
            var samples = new[]
            {
                new object[] { "laptop, Intel graphics, 8 GB",        8,  500, new[] { "Intel(R) UHD Graphics 620|0.1" } },
                new object[] { "office PC, Intel Iris Xe, 16 GB",     16, 300, new[] { "Intel(R) Iris(R) Xe Graphics|0.1" } },
                new object[] { "laptop, AMD built-in, 16 GB",         16, 300, new[] { "AMD Radeon(TM) Graphics|0.5" } },
                new object[] { "tablet, 4 GB",                        4,  40,  new string[0] },
                new object[] { "old PC, GTX 1050 2 GB, 8 GB",         8,  200, new[] { "NVIDIA GeForce GTX 1050|2" } },
                new object[] { "GTX 1660 Super 6 GB, 16 GB",          16, 200, new[] { "NVIDIA GeForce GTX 1660 SUPER|6" } },
                new object[] { "RTX 3060 12 GB, 16 GB",               16, 400, new[] { "NVIDIA GeForce RTX 3060|12" } },
                new object[] { "RX 580 8 GB, 16 GB",                  16, 400, new[] { "Radeon RX 580 Series|8" } },
                new object[] { "RX 7800 XT 16 GB, 32 GB",             32, 900, new[] { "AMD Radeon RX 7800 XT|16" } },
                new object[] { "RTX 4090 24 GB + Intel, 64 GB",       64, 2000, new[] { "Intel(R) UHD Graphics 770|0.1", "NVIDIA GeForce RTX 4090|24" } },
                new object[] { "workstation, no GPU, 64 GB",          64, 900, new[] { "Microsoft Basic Display Adapter|0" } },
                new object[] { "RTX 4070 12 GB, 32 GB, 4 GB free",    32, 4,   new[] { "NVIDIA GeForce RTX 4070|12" } },
            };
            foreach (var smp in samples)
            {
                var p = new PcInfo { RamGb = (int)smp[1], FreeGb = (int)smp[2], Drive = "C:" };
                foreach (var g in (string[])smp[3]) { var bits = g.Split('|'); p.Gpus.Add(Hardware.Classify(bits[0], double.Parse(bits[1], System.Globalization.CultureInfo.InvariantCulture))); }
                var a = ModelAdvice.For(p);
                report.Add(string.Format("  {0,-36} -> {1,-11} {2} {3}", (string)smp[0], a.Tag, a.OnGpu ? "GPU" : "CPU", a.Warning != null ? "[" + a.Warning + "]" : ""));
                report.Add("      " + a.Why);
            }
        }

        /// <summary>
        /// Storm Central's parsers on saved answers (tests\stormcentral, and the NWS warnings saved for Weather): the
        /// warnings in order, today's risk at places inside, outside and in a hole of the outlook, the storm cells
        /// around a place (bearing, distance, level), the storms heading in, the air, and the newest story. Nothing is sent.
        /// </summary>
        private static void ParseSavedStormCentral()
        {
            string fx = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tests", "stormcentral");
            string wx = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tests", "weather");
            if (!Directory.Exists(fx)) { report.Add("storm central samples not found (" + fx + "), parsing not checked"); return; }
            try
            {
                var alerts = StormCentralService.ParseAlerts(File.ReadAllText(Path.Combine(wx, "alerts-with-warnings.json")));
                report.Add("storm central, saved answers: warnings in order [" + string.Join(", ", alerts.Select(a => a.Event + " (" + a.Severity + ")").ToArray()) + "]");
                var outlook = StormCentralService.ParseOutlook(File.ReadAllText(Path.Combine(fx, "spc-day1.geojson")));
                var spots = new[] { new object[] { "Norman", 35.22, -97.44 }, new object[] { "Moore (a hole in the Slight)", 35.33, -97.49 }, new object[] { "Kansas City", 39.10, -94.58 },
                                    new object[] { "Dallas", 32.78, -96.80 }, new object[] { "Miami", 25.76, -80.19 }, new object[] { "Seattle", 47.61, -122.33 } };
                report.Add("  today's risk: " + string.Join(", ", spots.Select(x => (string)x[0] + " " + (StormCentralService.RiskAt(outlook, (double)x[1], (double)x[2]) ?? "none")).ToArray()) +
                           "  (expected Norman SLGT, Moore MRGL, Kansas City TSTM, Dallas TSTM, Miami TSTM, Seattle none)");
                var cells = StormCentralService.Near(StormCentralService.ParseCells(File.ReadAllText(Path.Combine(fx, "storm-cells.json"))), 37.07, -88.98, StormCentralService.ScopeKm);
                report.Add("  storm cells around La Center: " + string.Join("; ", cells.Select(c => StormCentralWidget.CellText(c) + " L" + c.Level + " at " + Math.Round(c.BearingDeg) + "° " + Math.Round(c.DistanceKm) + " km" +
                           (c.HeadingDeg.HasValue ? " heading " + Math.Round(c.HeadingDeg.Value) + "°" : "")).ToArray()) +
                           "  (expected 6 of 7, strongest first: tornado signature 225° 40 km heading 70°, rotating 185° 60 km, hail to 1.75\u2033 270° 25 km, hail or weak rotation 320° 95 km, then two storms)");
                var at = new DateTime(2025, 5, 16, 21, 40, 0, DateTimeKind.Utc);
                var storms = StormCentralService.ParseStorms(File.ReadAllText(Path.Combine(fx, "storm-eta.json")));
                report.Add("  storms heading in: " + string.Join("; ", storms.Select(x => StormCentralWidget.StormText(x) + " in " + StormCentralWidget.Minutes(x.Minutes(at)) + " (level " + x.Level + ")").ToArray()));
                var air = StormCentralService.ParseAir(File.ReadAllText(Path.Combine(fx, "air.json")));
                report.Add("  air: AQI " + air.Aqi + " " + StormCentralWidget.AqiName(air.Aqi ?? 0) + ", PM2.5 " + air.Pm25 + ", PM10 " + air.Pm10 + ", ozone " + air.Ozone + ", UV " + air.Uv);
                var story = StormCentralService.ParseStory(File.ReadAllText(Path.Combine(fx, "stories.json")), new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc));
                report.Add("  newest story: " + (story == null ? "(none)" : story[0] + " [" + story[1] + "]"));
                report.Add("  outside the US: " + !StormCentralService.InUs(51.5, -0.13) + ", Honolulu in: " + StormCentralService.InUs(21.31, -157.86) +
                           ", tab data: \"radar@-\" -> " + StormCentralWidget.TabOf(new WidgetSpec { Data = "radar@-" }) + ", \"35.2,-97.4,F,Norman\" -> " + (StormCentralWidget.TabOf(new WidgetSpec { Data = "35.2,-97.4,F,Norman" }) == "" ? "automatic" : "?"));
                // Typing a city while on the Radar tab: the city is stored and the tab stays.
                var typed = new WidgetSpec { Kind = "stormcentral", Data = "radar@-" };
                StormCentralWidget.KeepCity(typed, WeatherWidget.CityData(new StormCentral.Place { Lat = 35.2226, Lon = -97.4395, Celsius = false, Name = "Norman, Oklahoma" }));
                report.Add("  city typed on the Radar tab: \"" + typed.Data + "\" -> tab " + StormCentralWidget.TabOf(typed));
                if (StormCentralWidget.TabOf(typed) != "radar") errors.Add("typing a city lost the Storm Central widget's tab");
            }
            catch (Exception ex) { report.Add("storm central parsing FAILED: " + ex.GetType().Name + ": " + ex.Message); errors.Add(ex.ToString()); }
        }

        /// <summary>Made-up Storm Central conditions: "warning", "storms" (on their way, no warning yet), "calm" or "abroad".</summary>
        private static StormStatus FakeStorm(string kind)
        {
            var s = new StormStatus { Place = "La Center, KY", Gps = true, Us = kind != "abroad", Lat = 37.07, Lon = -88.98, Fetched = DateTime.Now };
            if (kind == "abroad") { s.Place = "London, England"; s.Lat = 51.5; s.Lon = -0.13; s.Gps = false; }
            s.Air = new StormStatus.AirNow { Aqi = kind == "storms" ? 128 : 42, Pm25 = kind == "storms" ? 46.2 : 8.4, Pm10 = 15, Ozone = 61, Uv = 2.4 };
            if (kind == "warning")
            {
                s.Alerts.Add(new StormStatus.Alert { Event = "Tornado Warning", Severity = "Extreme", Ends = DateTime.UtcNow.AddMinutes(35), Rank = StormCentralService.RankOf("Tornado Warning", "Extreme") });
                s.Alerts.Add(new StormStatus.Alert { Event = "Tornado Watch", Severity = "Severe", Ends = DateTime.UtcNow.AddHours(5), Rank = StormCentralService.RankOf("Tornado Watch", "Severe") });
            }
            if (kind == "warning" || kind == "storms")
            {
                s.Storms.Add(new StormStatus.Storm { ArrivesUtc = DateTime.UtcNow.AddMinutes(18), Level = 2, HailIn = 1.75, DistanceKm = 24, HeadingDeg = 95, SpeedKt = 38 });
                s.Storms.Add(new StormStatus.Storm { ArrivesUtc = DateTime.UtcNow.AddMinutes(41), Level = 4, Tvs = true, DistanceKm = 51, HeadingDeg = 70, SpeedKt = 45 });
                s.Risk = "ENH";
                string fx = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tests", "stormcentral", "storm-cells.json");
                if (File.Exists(fx)) s.Cells = StormCentralService.Near(StormCentralService.ParseCells(File.ReadAllText(fx)), s.Lat, s.Lon, StormCentralService.ScopeKm);
            }
            else if (kind == "calm") s.Cells.Add(new StormStatus.Cell { BearingDeg = 300, DistanceKm = 120, Level = 0, Dbz = 42, HeadingDeg = 70, SpeedKt = 20 });
            s.StoryTitle = "Two large Oregon and Colorado wildfires are nearly fully contained";
            s.StoryId = "2026-12-03-two-large-oregon-and-colorado-wildfires-are-nearly-fully-contained";
            return s;
        }

        private static Forecast FakeWeather(int code, bool day, bool warning)
        {
            var f = new Forecast { Place = "Cupertino, CA", Gps = true, Temp = code >= 71 && code <= 77 ? 28 : day ? 64 : 49, Hi = 68, Lo = 47, Code = code, Day = day, Fetched = DateTime.Now };
            f.Feels = f.Temp - 3;   // a real forecast always has it
            string[] hrs = { "Now", "8PM", "9PM", "10PM", "11PM", "12AM" };
            for (int i = 0; i < 6; i++) f.Hours.Add(new Forecast.Hour { Label = hrs[i], Code = i < 2 ? code : (i % 2 == 0 ? 2 : 3), Day = day && i < 3, Temp = f.Temp - i });
            string[] days = { "Today", "Fri", "Sat", "Sun", "Mon" };
            int[] codes = { code, 61, 0, 3, 95 };
            for (int i = 0; i < 5; i++) f.Days.Add(new Forecast.DayF { Label = days[i], Code = codes[i], Lo = 44 + i, Hi = 60 + i * 3, Rain = i == 1 ? 70 : i == 4 ? 40 : 0 });
            if (warning) { f.Alerts.Add("Tornado Warning"); f.Alerts.Add("Flood Watch"); f.AlertLevel = "Extreme"; }
            return f;
        }

        private static IEnumerable<T> All<T>(DependencyObject d) where T : DependencyObject
        {
            if (d == null) yield break;
            var t = d as T;
            if (t != null) yield return t;
            int n = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n; i++)
                foreach (var c in All<T>(VisualTreeHelper.GetChild(d, i))) yield return c;
        }

        /// <summary>Type into the widget's text box and press Enter.</summary>
        private static void TypeInto(Window w, string text)
        {
            var tb = All<System.Windows.Controls.TextBox>(w).FirstOrDefault();
            if (tb == null) { report.Add("  no text box in " + w.Title); return; }
            tb.Text = text;
            var e = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(w), Environment.TickCount, System.Windows.Input.Key.Enter) { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent };
            tb.RaiseEvent(e);
        }

        /// <summary>Press and release the button showing this text (null: the widget itself).</summary>
        private static void Click(Window w, string label)
        {
            FrameworkElement target = null;
            if (label == null) target = All<FrameworkElement>(w).FirstOrDefault(x => x.Tag as string == "widget-card") ?? All<FrameworkElement>(w).FirstOrDefault(x => x.Tag as string == "widget-button" && !(x is System.Windows.Controls.ScrollViewer));
            else
            {
                var t = All<TextBlock>(w).FirstOrDefault(x => x.Text == label);
                for (DependencyObject d = t; d != null; d = VisualTreeHelper.GetParent(d))
                {
                    var fe = d as FrameworkElement;
                    if (fe != null && fe.Tag as string == "widget-button") { target = fe; break; }
                }
            }
            if (target == null) { report.Add("  nothing to click for " + (label ?? "the widget") + " in " + w.Title); return; }
            var dn = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
            target.RaiseEvent(dn);
            var up = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent };
            target.RaiseEvent(up);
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

        private static int glassGrabs;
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
            // Both menu bar styles, and the Dock with auto-hide on (nothing covers it on the test desktop, so it stays up).
            Step(10, () => { keepStyle = Settings.MenuBarStyle; Settings.MenuBarStyle = "glass"; Program.MenuBar.ApplyGlass(); });
            Step(1200, () => Shot(Program.MenuBar, "menubar-glass"));
            Step(10, () => { Settings.MenuBarStyle = "transparent"; Program.MenuBar.ApplyGlass(); });
            Step(1200, () => Shot(Program.MenuBar, "menubar-transparent"));
            Step(10, () => { Settings.MenuBarStyle = keepStyle; Program.MenuBar.ApplyGlass(); Settings.DockAutoHide = true; Program.Dock.HideDock(); Program.Dock.ShowDock(); });
            Step(1500, () => Shot(Program.Dock, "dock-autohide"));
            Step(10, () => { Settings.DockAutoHide = false; Program.Dock.ShowDock(); });
            // Every icon style on the Dock (Tahoe's Clear and Tinted too).
            foreach (var style in new[] { "clear", "tinted", "original" })
            {
                string st = style;
                Step(10, () => { if (keepIcons == null) keepIcons = Settings.IconStyle; Settings.IconStyle = st; IconStyler.ClearCache(); Program.Dock.Rebuild(); Program.Dock.ShowDock(); });
                Step(1500, () => Shot(Program.Dock, "dock-icons-" + st));
            }
            Step(10, () => { Settings.IconStyle = keepIcons; IconStyler.ClearCache(); Program.Dock.Rebuild(); Program.Dock.ShowDock(); });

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
            Step(10, () => { report.Add("  launchpad pages: " + Program.Launchpad.PageCount); Program.Launchpad.GoToPage(1); });
            Step(2500, () => { LaunchpadState("after GoToPage(1)"); Shot(Program.Launchpad, "launchpad-page2"); });
            // The handlers people use: a wheel notch and the arrow keys.
            Step(10, () => RaiseWheel(Program.Launchpad, -120));
            Step(1500, () => LaunchpadState("after wheel down"));
            Step(10, () => RaiseKey(Program.Launchpad, Key.Left));
            Step(1500, () => LaunchpadState("after Left arrow"));
            Step(10, () => RaiseKey(Program.Launchpad, Key.PageDown));
            Step(1500, () => LaunchpadState("after Page Down"));
            // Every other page, opened straight on it (no slide), to see each page's own layout.
            for (int pg = 1; pg < 4; pg++)
            {
                int n = pg;
                Step(300, () => { if (Program.Launchpad.IsVisible) Program.Launchpad.Toggle(); });
                Step(800, () => { Program.Launchpad.GoToPage(n); Program.Launchpad.Toggle(); });
                Step(3000, () => { LaunchpadState("opened on page " + (n + 1)); Shot(Program.Launchpad, "launchpad-open-page" + (n + 1)); });
            }
            Step(200, () => Program.Launchpad.Toggle());
            Step(700, () => Program.MissionControl.Toggle());
            Step(900, () =>
            {
                Shot(Program.MissionControl, "mission-control");
                var d = VirtualDesktops.List();
                report.Add("  desktops: " + d.Count + ", current index " + VirtualDesktops.CurrentIndex(d) + " (-1 = Windows doesn't say)");
            });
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
                Step(3000, () => ShotSavers("saver-aerial-" + l));
            }
            Step(300, () => { ScreenSaver.TestHold = false; ScreenSaver.Dismiss(); });
            Step(1500, () => { ScreenSaver.TestHold = true; ScreenSaver.Preview("retro", "auto"); });
            Step(2000, () => ShotSavers("saver-retro"));
            Step(300, () => { ScreenSaver.TestHold = false; ScreenSaver.Dismiss(); });
            Step(1500, () => { Shot(Program.MenuBar, "menubar-after-saver"); Shot(Program.Dock, "dock-after-saver"); });

            // Mac lock screen: the picture made for Windows' lock screen (nothing is changed: the planned steps are
            // logged), then the Mac lock screen Lock Screen fades into, and its fade away on unlock.
            Step(200, () =>
            {
                MacLock.TestOut = dir;
                MacLock.SyncNow(true);
                string pic = MacLock.PicturePath;
                string size = "missing";
                if (File.Exists(pic)) using (var img = System.Drawing.Image.FromFile(pic)) size = img.Width + "x" + img.Height;
                report.Add("lock screen picture: " + Path.GetFileName(pic) + " " + size + "; would " + string.Join("; ", MacLock.TestLog.ToArray()));
                Power.Lock();   // headless: shows the Mac lock screen without locking anything
            });
            Step(900, () => { foreach (var c in MacLock.Covers) { Shot(c, "lock-screen"); break; } if (!MacLock.CoverUp) report.Add("lock screen: NOT SHOWN"); });
            Step(10, () => MacLock.Away());
            Step(200, () => { foreach (var c in MacLock.Covers) { Shot(c, "lock-screen-unlocking"); break; } });
            Step(900, () =>
            {
                report.Add("lock screen after unlock: " + (MacLock.CoverUp ? "STILL UP" : "gone"));
                if (MacLock.CoverUp) { errors.Add("lock screen stayed up after unlock"); MacLock.CloseCovers(); }
                // Turning it off: the kept original picture and tip settings go back, and only then are they forgotten.
                MacLock.TestLog.Clear();
                Settings.LockScreenOriginal = MacLock.PicturePath;
                Settings.LockScreenOriginalTips = "RotatingLockScreenEnabled=1;RotatingLockScreenOverlayEnabled=1;SubscribedContent-338387Enabled=-;";
                bool back = MacLock.RestoreNow();
                report.Add("lock screen turned off: " + (back ? "ok" : "FAILED") + ", " + string.Join("; ", MacLock.TestLog.ToArray()) +
                           ", originals forgotten: " + (Settings.LockScreenOriginal == "" && Settings.LockScreenOriginalTips == ""));
                MacLock.TestOut = null;
                report.Add("hidden from Spotlight on this PC (" + AppCatalog.All.Count(AppCatalog.IsJunk) + "): " +
                           string.Join(", ", AppCatalog.All.Where(AppCatalog.IsJunk).Select(x => x.Name).OrderBy(x => x).ToArray()));
            });
            MacPieces();
        }

        /// <summary>The menu bar battery (made-up laptops), Dock Stacks and Quick Look, on files made up for the test.</summary>
        private static void MacPieces()
        {
            var states = new[]
            {
                new object[] { 76, false, false, 192, true, "battery-76" },
                new object[] { 14, false, false, 25, false, "battery-low" },
                new object[] { 54, true, true, -1, true, "battery-charging" },
                new object[] { 100, false, true, -1, false, "battery-full" },
            };
            foreach (var st in states)
            {
                var v = st;
                Step(10, () =>
                {
                    PowerState.Fake = new PowerState { HasBattery = true, Percent = (int)v[0], Charging = (bool)v[1], PluggedIn = (bool)v[2], MinutesLeft = (int)v[3] };
                    Settings.BatteryPercent = (bool)v[4];
                    Program.MenuBar.ApplySettings();
                });
                Step(500, () =>
                {
                    Shot(Program.MenuBar, "menubar-" + (string)v[5]);
                    report.Add("  " + (string)v[5] + ": shown " + Program.MenuBar.BatteryShown + ", menu: " + string.Join(" | ", Program.MenuBar.BatteryMenuText()));
                });
            }
            Step(10, () => { PowerState.Fake = new PowerState { HasBattery = false }; Program.MenuBar.ApplySettings(); });
            Step(300, () =>
            {
                report.Add("battery on a desktop PC: " + (Program.MenuBar.BatteryShown ? "SHOWN" : "hidden"));
                if (Program.MenuBar.BatteryShown) errors.Add("battery shown on a PC without one");
                PowerState.Fake = null; Settings.BatteryPercent = false; Program.MenuBar.ApplySettings();
            });

            // Made-up files: a few for a fan, many for a grid.
            string files = Path.Combine(dir, "files");
            string few = Path.Combine(files, "Downloads"), many = Path.Combine(files, "Documents");
            Step(10, () =>
            {
                Directory.CreateDirectory(few); Directory.CreateDirectory(many);
                var made = new List<string>
                {
                    FakePicture(Path.Combine(few, "Sunset over the bay.png"), 1600, 1000, Colors.OrangeRed, Colors.MidnightBlue),
                    FakeText(Path.Combine(few, "notes.txt"), "Groceries\n- oat milk\n- coffee beans\n- lemons\n\nCall the dentist on Thursday.\n"),
                    FakeText(Path.Combine(few, "Program.cs"), "using System;\n\nnamespace Hello\n{\n    internal static class Program\n    {\n        private static void Main()\n        {\n            Console.WriteLine(\"Hello, world!\");\n        }\n    }\n}\n"),
                    FakeBytes(Path.Combine(few, "Invoice 2026-11.pdf"), 48213),
                    FakeBytes(Path.Combine(few, "Project Files.zip"), 3400000),
                    FakeWave(Path.Combine(few, "Voice memo.wav")),
                    FakePicture(Path.Combine(few, "Mountains.jpg"), 1200, 1600, Colors.SeaGreen, Colors.LightSkyBlue),
                };
                made.Add(Path.Combine(few, "Photos"));
                Directory.CreateDirectory(made.Last());
                FakePicture(Path.Combine(made.Last(), "a.png"), 300, 200, Colors.Gold, Colors.Purple);
                FakeBytes(Path.Combine(few, "big-download.zip.crdownload"), 100);   // half-finished: never shown
                var t = DateTime.UtcNow.AddHours(-2);
                for (int i = 0; i < made.Count; i++)
                {
                    if (Directory.Exists(made[i])) Directory.SetCreationTimeUtc(made[i], t.AddMinutes(i));
                    else File.SetCreationTimeUtc(made[i], t.AddMinutes(i));
                }
                for (int i = 0; i < 26; i++)
                {
                    string f = i % 3 == 0 ? FakePicture(Path.Combine(many, "Scan " + (i + 1) + ".png"), 400, 300, Color.FromRgb((byte)(40 + i * 8), 90, 160), Colors.White)
                             : i % 3 == 1 ? FakeText(Path.Combine(many, "Chapter " + (i + 1) + ".md"), "# Chapter " + (i + 1) + "\n\nOnce upon a time…\n")
                             : FakeBytes(Path.Combine(many, "Spreadsheet " + (i + 1) + ".xlsx"), 20000 + i * 1000);
                    File.SetCreationTimeUtc(f, t.AddMinutes(i));
                }
                var recent = StackPopup.Recent(few, 60);
                report.Add("stack Downloads, newest first: " + string.Join(", ", recent.Select(x => x.Name).ToArray()));
                if (recent.Any(x => x.Name.EndsWith(".crdownload"))) errors.Add("stack shows a half-finished download");
            });
            StackPopup stack = null;
            Func<Rect> dockIcon = () =>
            {
                var d = Program.Dock;
                return new Rect(d.Left + d.ActualWidth / 2 - 28, d.Top + d.ActualHeight - 76, 56, 56);
            };
            Step(10, () => { stack = new StackPopup(); StackPopup.TestView = null; stack.ShowFor(few, "Downloads", dockIcon()); });
            Step(1600, () => { Shot(stack, "stack-fan"); report.Add("stack Downloads: " + (stack.IsFan ? "fan" : "grid")); stack.HidePanel(); });
            Step(400, () => stack.ShowFor(many, "Documents", dockIcon()));
            Step(1800, () => { Shot(stack, "stack-grid"); report.Add("stack Documents: " + (stack.IsFan ? "fan" : "grid")); stack.HidePanel(); });
            Step(400, () => { StackPopup.TestView = "grid"; stack.ShowFor(few, "Downloads", dockIcon()); });
            Step(1600, () => { Shot(stack, "stack-few-as-grid"); stack.HidePanel(); StackPopup.TestView = null; });
            Step(400, () => { var empty = Path.Combine(files, "Empty"); Directory.CreateDirectory(empty); stack.ShowFor(empty, "Empty", dockIcon()); });
            Step(900, () => { Shot(stack, "stack-empty"); stack.HidePanel(); });

            // A real Dock click on its folder (Downloads): the stack stands on that icon. Only positions are written down.
            Step(10, () =>
            {
                var it = Program.Dock.FolderItem();
                if (it == null) { report.Add("dock folder stack: no folder in the Dock"); return; }
                stack = Program.Dock.OpenStack(it);
            });
            Step(1200, () =>
            {
                var it = Program.Dock.FolderItem();
                if (it == null || stack == null || !stack.IsVisible) { if (it != null) errors.Add("dock folder click opened no stack"); return; }
                var src = PresentationSource.FromVisual(it.Img);
                double sc = src == null ? 1 : src.CompositionTarget.TransformToDevice.M11;
                var p0 = it.Img.PointToScreen(new Point(0, 0));
                double cx = p0.X / sc + it.Img.ActualWidth / 2, top = p0.Y / sc;
                bool over = cx > stack.Left && cx < stack.Left + stack.ActualWidth, above = stack.Top + stack.ActualHeight <= top + 40;
                report.Add("dock folder stack (" + it.Name + ", " + (stack.IsFan ? "fan" : "grid") + "): icon centre " + cx.ToString("0") + ", stack " +
                           stack.Left.ToString("0") + ".." + (stack.Left + stack.ActualWidth).ToString("0") + ", bottom " + (stack.Top + stack.ActualHeight).ToString("0") +
                           " vs icon top " + top.ToString("0") + (over && above ? " - on the icon" : " - OFF THE ICON"));
                if (!(over && above)) errors.Add("dock folder stack not standing on its icon");
                stack.HidePanel();
            });

            // Quick Look on each kind of file.
            var looks = new[]
            {
                new[] { "Sunset over the bay.png", "quicklook-picture", "1" },
                new[] { "Mountains.jpg", "quicklook-tall-picture", "3" },
                new[] { "Program.cs", "quicklook-code", "1" },
                new[] { "notes.txt", "quicklook-text", "1" },
                new[] { "Invoice 2026-11.pdf", "quicklook-pdf", "1" },
                new[] { "Project Files.zip", "quicklook-zip", "1" },
                new[] { "Voice memo.wav", "quicklook-sound", "1" },
                new[] { "Photos", "quicklook-folder", "1" },
            };
            foreach (var l in looks)
            {
                var v = l;
                Step(10, () => QuickLook.Show(Path.Combine(few, v[0]), int.Parse(v[2])));
                Step(900, () => { Shot(QuickLook.Window, v[1]); report.Add("  " + v[1] + ": " + QuickLook.Window.ActualWidth.ToString("0") + "x" + QuickLook.Window.ActualHeight.ToString("0")); });
            }
            // Keys: with no Explorer in front, Space is never taken; an open preview just closes and the key goes on.
            Step(10, () =>
            {
                var ui = Application.Current.Dispatcher;
                bool taken = QuickLook.Key(0x20, true, false, (uint)Environment.TickCount, ui);
                report.Add("quick look, Space outside Explorer while open: " + (taken ? "TAKEN" : "passed on"));
                if (taken) errors.Add("quick look took a Space outside File Explorer");
            });
            Step(400, () =>
            {
                QuickLook.Key(0x20, false, true, (uint)Environment.TickCount, Application.Current.Dispatcher);   // Space let go
                report.Add("  and it closed: " + !QuickLook.IsOpen);
                if (QuickLook.IsOpen) errors.Add("quick look stayed open after Space elsewhere");
                bool taken = QuickLook.Key(0x20, true, false, (uint)Environment.TickCount, Application.Current.Dispatcher);
                report.Add("quick look, Space outside Explorer while closed: " + (taken ? "TAKEN" : "passed on"));
                if (taken) errors.Add("quick look took a Space outside File Explorer");
                QuickLook.Show(Path.Combine(few, "notes.txt"));
            });
            Step(400, () => QuickLook.Close());
            Step(600, () =>
            {
                report.Add("quick look after close: " + (QuickLook.IsOpen ? "STILL OPEN" : "closed"));
                if (QuickLook.IsOpen) errors.Add("quick look stayed open");
                report.Add("quick look kinds: " + QuickLookWindow.Readable("CompressedFolder") + ", " + QuickLookWindow.Readable("PDF Document") + ", " + QuickLookWindow.Readable("JPEG"));
                report.Add("quick look sizes: " + QuickLookWindow.Size(512) + ", " + QuickLookWindow.Size(48213) + ", " + QuickLookWindow.Size(3400000) + ", " + QuickLookWindow.Size(7300000000));
            });
        }

        private static string FakePicture(string path, int w, int h, Color a, Color b)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new LinearGradientBrush(a, b, 90), null, new Rect(0, 0, w, h));
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(200, 255, 230, 160)), null, new Point(w * 0.68, h * 0.4), w * 0.11, w * 0.11);
                var hill = new StreamGeometry();
                using (var g = hill.Open())
                {
                    g.BeginFigure(new Point(0, h), true, true);
                    g.LineTo(new Point(0, h * 0.7), false, false);
                    g.BezierTo(new Point(w * 0.3, h * 0.5), new Point(w * 0.6, h * 0.85), new Point(w, h * 0.62), false, false);
                    g.LineTo(new Point(w, h), false, false);
                }
                dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(220, 20, 30, 40)), null, hill);
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            BitmapEncoder enc = path.EndsWith(".jpg") ? (BitmapEncoder)new JpegBitmapEncoder { QualityLevel = 90 } : new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(path)) enc.Save(fs);
            return path;
        }

        private static string FakeText(string path, string text) { File.WriteAllText(path, text); return path; }

        private static string FakeBytes(string path, int n)
        {
            var b = new byte[n];
            new Random(n).NextBytes(b);
            File.WriteAllBytes(path, b);
            return path;
        }

        private static string FakeWave(string path)
        {
            const int rate = 8000, n = rate;   // one second of a quiet tone
            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + n * 2); w.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
                w.Write(System.Text.Encoding.ASCII.GetBytes("data")); w.Write(n * 2);
                for (int i = 0; i < n; i++) w.Write((short)(Math.Sin(i * 2 * Math.PI * 440 / rate) * 3000));
            }
            return path;
        }

        private static void Panel(GlassPanel p, string name)
        {
            Step(300, () => p.Open());
            Step(700, () => Shot(p, name));
            Step(100, () => p.HidePanel());
        }

        private static void LaunchpadState(string label)
        {
            var lp = Program.Launchpad;
            var t = typeof(LaunchpadWindow);
            var slide = (TranslateTransform)t.GetField("slide", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(lp);
            int page = (int)t.GetField("page", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(lp);
            bool sliding = (bool)t.GetField("sliding", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(lp);
            var pw = t.GetField("pageW", BindingFlags.NonPublic | BindingFlags.Instance);
            report.Add("  launchpad " + label + ": page " + page + ", slide.X " + slide.X.ToString("0") + (pw != null ? " (page width " + Convert.ToDouble(pw.GetValue(lp)).ToString("0") + ")" : "") + ", sliding " + sliding);
        }

        private static void RaiseWheel(Window w, int delta)
        {
            var e = new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
            w.RaiseEvent(e);
            if (!e.Handled) { e.RoutedEvent = UIElement.MouseWheelEvent; w.RaiseEvent(e); }
        }

        private static void RaiseKey(Window w, System.Windows.Input.Key key)
        {
            var src = PresentationSource.FromVisual(w);
            var e = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, src, Environment.TickCount, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
            w.RaiseEvent(e);
            if (!e.Handled) { e.RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent; w.RaiseEvent(e); }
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
            // A window Windows never draws (non-transparent ones on the hidden desktop) also never gets its layout
            // refreshed, so moves made with a RenderTransform wouldn't show in the picture: refresh it first.
            w.UpdateLayout();
            var src = PresentationSource.FromVisual(w);
            double s = src == null ? 1 : src.CompositionTarget.TransformToDevice.M11;
            int pw = (int)Math.Ceiling(w.ActualWidth * s), ph = (int)Math.Ceiling(w.ActualHeight * s);
            double k = Math.Min(1, Math.Min(4000.0 / pw, 3000.0 / ph));
            int ow = (int)(pw * k), oh = (int)(ph * k);
            var dv = new DrawingVisual();
            bool direct = k >= 1;   // full size: draw the window itself (a VisualBrush can show stale moves)
            using (var dc = dv.RenderOpen())
            {
                // The made-up background where the window sits, then the whole window (margins and all) on top.
                var bg = ScreenCapture.CaptureRegion((int)Math.Round(w.Left * s), (int)Math.Round(w.Top * s), pw, ph);
                if (bg != null) dc.DrawImage(BitmapSource.Create(bg.W, bg.H, 96, 96, PixelFormats.Bgr32, null, bg.D, bg.W * 4), new Rect(0, 0, ow / s, oh / s));
                if (!direct)
                {
                    var vb = new VisualBrush(w) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, w.ActualWidth, w.ActualHeight) };
                    dc.DrawRectangle(vb, null, new Rect(0, 0, ow / s, oh / s));
                }
            }
            var rtb = new RenderTargetBitmap(ow, oh, 96 * s, 96 * s, PixelFormats.Pbgra32);
            rtb.Render(dv);
            if (direct) rtb.Render(w);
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

        // ------------------------------------------------------------------ window tests (--windows <TestWin.exe>)
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetLayeredWindowAttributes(IntPtr h, out uint key, out byte alpha, out uint flags);

        /// <summary>
        /// Opens and closes a test app's window again and again on the hidden desktop, with the real open/close
        /// animations and Mac buttons running, and records what happened to it every few milliseconds.
        /// </summary>
        public static void RunWindows(string folder, string testExe, int rounds)
        {
            dir = folder;
            Directory.CreateDirectory(dir);
            Program.LogHook = s => { lock (report) { if (s.Contains("Exception") || s.Contains("   at ")) errors.Add(s); else report.Add("  log: " + s); } };
            var ui = Application.Current.Dispatcher;
            var t = new System.Threading.Thread(() =>
            {
                try
                {
                    System.Threading.Thread.Sleep(1500);
                    for (int i = 1; i <= rounds; i++) Round(testExe, i);
                }
                catch (Exception ex) { lock (report) errors.Add("window test: " + ex); }
                ui.BeginInvoke(new Action(Finish));
            }) { IsBackground = true };
            t.Start();
        }

        private static void Round(string exe, int n)
        {
            uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            var p = System.Diagnostics.Process.Start(exe, n.ToString());
            var clock = System.Diagnostics.Stopwatch.StartNew();
            IntPtr win = IntPtr.Zero;
            while (win == IntPtr.Zero && clock.ElapsedMilliseconds < 8000) { win = FindTestWindow((uint)p.Id); if (win == IntPtr.Zero) System.Threading.Thread.Sleep(2); }
            if (win == IntPtr.Zero) { lock (report) report.Add("round " + n + ": test window never appeared"); try { p.Kill(); } catch { } return; }

            // Opening: 2.5 s of samples.
            long t0 = clock.ElapsedMilliseconds, hiddenFrom = -1, hiddenTo = -1, ovFrom = -1, ovTo = -1, btnFrom = -1;
            bool everHidden = false, buttonsWhileHidden = false;
            while (clock.ElapsedMilliseconds - t0 < 2500)
            {
                long t = clock.ElapsedMilliseconds - t0;
                bool hid = IsHidden(win), ov = OverlayUp(me, win), btn = ButtonsUp(me, win);
                if (hid) { everHidden = true; if (hiddenFrom < 0) hiddenFrom = t; hiddenTo = t; }
                if (ov) { if (ovFrom < 0) ovFrom = t; ovTo = t; }
                if (btn && btnFrom < 0) btnFrom = t;
                if (hid && btn && !ov) buttonsWhileHidden = true;
                System.Threading.Thread.Sleep(4);
            }
            bool endVisible = Native.IsWindowVisible(win) && !IsHidden(win);
            bool layered = (Native.GetWindowLongPtr(win, Native.GWL_EXSTYLE).ToInt64() & 0x80000) != 0;
            string cover = Coverage(me, win);
            string open = everHidden ? ("hidden " + hiddenFrom + "-" + hiddenTo + "ms") : "never hidden";
            open += ovFrom >= 0 ? ", zoom " + ovFrom + "-" + ovTo + "ms" : ", NO zoom";
            open += ", buttons from " + btnFrom + "ms" + (buttonsWhileHidden ? " (WHILE HIDDEN)" : "");
            open += ", end visible=" + endVisible + " layered=" + layered + ", " + cover;

            // Closing: even rounds like the Mac red button (picture held first), odd rounds like the app's own close.
            if (n % 2 == 0) Application.Current.Dispatcher.Invoke(new Action(() => WindowAnimator.CloseClicked(win)));
            Native.PostMessage(win, 0x0112 /* WM_SYSCOMMAND */, new IntPtr(0xF060) /* SC_CLOSE */, IntPtr.Zero);
            long c0 = clock.ElapsedMilliseconds, gone = -1, cFrom = -1, cTo = -1;
            while (clock.ElapsedMilliseconds - c0 < 900)
            {
                long t = clock.ElapsedMilliseconds - c0;
                if (gone < 0 && (!Native.IsWindow(win) || !Native.IsWindowVisible(win))) gone = t;
                if (CloseOverlayUp(me)) { if (cFrom < 0) cFrom = t; cTo = t; }
                System.Threading.Thread.Sleep(3);
            }
            string close = cFrom >= 0 ? "close picture " + cFrom + "-" + cTo + "ms (window gone at " + gone + "ms)" : "NO close animation (window gone at " + gone + "ms)";
            lock (report) report.Add("round " + n + ": " + open + " | " + (n % 2 == 0 ? "red button: " : "app close: ") + close);
            try { if (!p.WaitForExit(2000)) p.Kill(); } catch { }
            System.Threading.Thread.Sleep(400);
        }

        /// <summary>
        /// Stage Manager on three test windows: tuck, switch, then both ways of turning it off. Records which windows
        /// are minimized at each step; at the end none may be.
        /// </summary>
        public static void RunStage(string folder, string testExe)
        {
            dir = folder;
            Directory.CreateDirectory(dir);
            Program.LogHook = s => { lock (report) { if (s.Contains("Exception") || s.Contains("   at ")) errors.Add(s); else report.Add("  log: " + s); } };
            var ui = Application.Current.Dispatcher;
            var t = new System.Threading.Thread(() =>
            {
                var procs = new List<System.Diagnostics.Process>();
                var wins = new List<IntPtr>();
                try
                {
                    System.Threading.Thread.Sleep(1500);
                    for (int i = 1; i <= 3; i++)
                    {
                        // Three different apps (copies of the test app under other names): windows of one app share the stage.
                        string copy = Path.Combine(Path.GetDirectoryName(testExe), "TestApp" + (char)('A' + i - 1) + ".exe");
                        if (!File.Exists(copy)) File.Copy(testExe, copy);
                        var p = System.Diagnostics.Process.Start(copy, (10 + i).ToString());
                        procs.Add(p);
                        IntPtr w = IntPtr.Zero;
                        var clock = System.Diagnostics.Stopwatch.StartNew();
                        while (w == IntPtr.Zero && clock.ElapsedMilliseconds < 8000) { w = FindTestWindow((uint)p.Id); System.Threading.Thread.Sleep(5); }
                        wins.Add(w);
                        System.Threading.Thread.Sleep(1200);
                    }
                    Action<string> state = label =>
                    {
                        var parts = new List<string>();
                        for (int i = 0; i < wins.Count; i++)
                            parts.Add("W" + (i + 1) + "=" + (!Native.IsWindow(wins[i]) ? "gone" : Native.IsIconic(wins[i]) ? "minimized" : Native.IsWindowVisible(wins[i]) ? "shown" : "HIDDEN"));
                        lock (report) report.Add(label + ": " + string.Join(", ", parts.ToArray()));
                    };
                    state("before");
                    // Both switcher styles while three apps are open (live previews don't show in pictures).
                    foreach (var style in new[] { "windows", "apps" })
                    {
                        string st = style;
                        ui.Invoke(new Action(() => { keepSwitcher = Settings.SwitcherStyle; Settings.SwitcherStyle = st; Program.Switcher.Open(false); }));
                        System.Threading.Thread.Sleep(700);
                        ui.Invoke(new Action(() => { Shot(Program.Switcher, "switcher-" + st); Program.Switcher.Next(); }));
                        System.Threading.Thread.Sleep(400);
                        ui.Invoke(new Action(() => { Shot(Program.Switcher, "switcher-" + st + "-next"); Program.Switcher.Cancel(); Settings.SwitcherStyle = keepSwitcher; }));
                    }
                    ui.Invoke(new Action(() => { Settings.StageManager = true; StageManager.Start(); }));
                    System.Threading.Thread.Sleep(2500);
                    state("Stage Manager on");
                    ui.Invoke(new Action(() => ShotStrip("stage-strip")));
                    for (int i = 0; i < wins.Count; i++)
                    {
                        IntPtr w = wins[i];
                        ui.Invoke(new Action(() =>
                        {
                            Native.ShowWindow(w, 9 /* SW_RESTORE */);
                            Native.SetForegroundWindow(w);
                            StageManager.TestForeground = w;
                            // A hidden desktop never becomes "foreground", so Windows won't announce the switch: pass
                            // Stage Manager the same notification Windows sends when a window comes to the front.
                            typeof(StageManager).GetMethod("OnEvent", BindingFlags.NonPublic | BindingFlags.Static)
                                .Invoke(null, new object[] { IntPtr.Zero, 3u /* EVENT_SYSTEM_FOREGROUND */, w, 0, 0, 0u, 0u });
                        }));
                        System.Threading.Thread.Sleep(1800);
                        state("switched to W" + (i + 1));
                    }
                    ui.Invoke(new Action(() => ShotStrip("stage-strip-after-switching")));
                    ui.Invoke(new Action(StageManager.Toggle));   // off, animated (Control Center)
                    System.Threading.Thread.Sleep(3000);
                    state("turned off (animated)");
                    ui.Invoke(new Action(() => { Settings.StageManager = true; StageManager.Start(); }));
                    System.Threading.Thread.Sleep(2000);
                    state("on again");
                    ui.Invoke(new Action(StageManager.Stop));       // off at once (quitting)
                    System.Threading.Thread.Sleep(1500);
                    state("stopped (quit)");
                }
                catch (Exception ex) { lock (report) errors.Add("stage test: " + ex); }
                foreach (var w in wins) if (w != IntPtr.Zero) Native.PostMessage(w, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                foreach (var p in procs) { try { if (!p.WaitForExit(2000)) p.Kill(); } catch { } }
                ui.BeginInvoke(new Action(Finish));
            }) { IsBackground = true };
            t.Start();
        }

        // ------------------------------------------------------------------ Mac buttons (--windows <TestWin.exe> --buttons)
        /// <summary>
        /// The Mac buttons up close in every state and at every screen scale, then on a test window that is
        /// maximized, restored, tiled to fill, pulled up under the top of the screen, and made borderless fullscreen.
        /// </summary>
        public static void RunButtons(string folder, string testExe)
        {
            dir = folder;
            Directory.CreateDirectory(dir);
            Program.LogHook = s => { lock (report) { if (s.Contains("Exception") || s.Contains("   at ")) errors.Add(s); else report.Add("  log: " + s); } };
            var ui = Application.Current.Dispatcher;
            ui.Invoke(new Action(ButtonSheet));
            var t = new System.Threading.Thread(() =>
            {
                var procs = new List<System.Diagnostics.Process>();
                try
                {
                    System.Threading.Thread.Sleep(1500);
                    uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                    var p = System.Diagnostics.Process.Start(testExe, "1");
                    procs.Add(p);
                    IntPtr w = IntPtr.Zero;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    while (w == IntPtr.Zero && clock.ElapsedMilliseconds < 8000) { w = FindTestWindow((uint)p.Id); System.Threading.Thread.Sleep(5); }
                    if (w == IntPtr.Zero) { lock (report) report.Add("buttons: test window never appeared"); return; }
                    System.Threading.Thread.Sleep(2500);
                    lock (report) report.Add("open: " + Coverage(me, w));

                    // The real overlay on the real window, in each state.
                    var states = new object[][] {
                        new object[] { "active", true, false, -1 }, new object[] { "inactive", false, false, -1 },
                        new object[] { "hover", true, true, -1 }, new object[] { "hover-inactive", false, true, -1 },
                        new object[] { "press-close", true, true, 0 }, new object[] { "press-minimize", true, true, 1 }, new object[] { "press-zoom", true, true, 2 } };
                    foreach (var st in states) ShootOverlay(ui, w, "overlay-" + (string)st[0], (bool)st[1], (bool)st[2], (int)st[3]);
                    // Gray buttons (the setting on) on a light and on a dark app title bar.
                    bool grayWas = Settings.GrayInactiveButtons;
                    Settings.GrayInactiveButtons = true;
                    foreach (var bc in new[] { Color.FromRgb(0xF3, 0xF3, 0xF3), Color.FromRgb(0x20, 0x20, 0x20) })
                    {
                        ui.Invoke(new Action(() => { var o = OverlayOf(w); if (o != null) Field<Border>(o, "patch").Background = new SolidColorBrush(bc); }));
                        ShootOverlay(ui, w, "overlay-gray-on-" + (MacButtons.IsDark(bc) ? "dark" : "light"), false, false, -1);
                    }
                    Settings.GrayInactiveButtons = grayWas;

                    var wa = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
                    var before = Native.FrameRect(w);
                    Watch(me, w, "maximize (green)", () => ui.Invoke(new Action(() => OverlayOf(w).Press(2))));
                    ShootOverlay(ui, w, "overlay-maximized-hover", true, true, -1);
                    bool menuFs = (bool)ui.Invoke(new Func<bool>(() => MenuBarWindow.IsFullscreen(w)));
                    lock (report) report.Add("  maximized window counts as fullscreen (hides menu bar, Dock, buttons): " + menuFs + (menuFs ? "  <-- WRONG" : ""));
                    Native.RECT mr; Native.GetWindowRect(w, out mr);
                    var sb = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
                    bool oldRule = mr.Left <= sb.Left && mr.Top <= sb.Top && mr.Right >= sb.Right && mr.Bottom >= sb.Bottom;
                    lock (report) report.Add("  (the old check, frame covers the screen, said: " + oldRule + "; work area " + wa + ")");
                    Watch(me, w, "restore (green)", () => ui.Invoke(new Action(() => OverlayOf(w).Press(2))));
                    var after = Native.FrameRect(w);
                    lock (report) report.Add("  back where it was: " + (Same(before, after) ? "yes" : "NO, " + Show(before) + " -> " + Show(after)));
                    ShootOverlay(ui, w, "overlay-restored-hover", true, true, -1);

                    // Tiled to fill (what dragging to the top edge does).
                    var tiling = typeof(Tiling);
                    var targetType = tiling.GetNestedType("Target", BindingFlags.NonPublic);
                    var zone = Enum.Parse(tiling.GetNestedType("Zone", BindingFlags.NonPublic), "Fill");
                    var work = new Rect(wa.Left, wa.Top, wa.Width, wa.Height);
                    var tile = (Rect)tiling.GetMethod("TileRect", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { zone, work, 1.0 });
                    object target = Activator.CreateInstance(targetType, true);
                    targetType.GetField("Z").SetValue(target, zone);
                    targetType.GetField("Tile").SetValue(target, tile);
                    targetType.GetField("Work").SetValue(target, work);
                    targetType.GetField("Physical").SetValue(target, false);
                    var tileTo = tiling.GetMethod("TileTo", BindingFlags.NonPublic | BindingFlags.Static);
                    Watch(me, w, "fill (dragged to the top)", () => ui.Invoke(new Action(() => tileTo.Invoke(null, new object[] { w, target, 0 }))));

                    // Let go with the title bar above the top of the work area (under the menu bar).
                    Native.RECT wr; Native.GetWindowRect(w, out wr);
                    var fr0 = Native.FrameRect(w);
                    Native.SetWindowPos(w, IntPtr.Zero, wr.Left, wr.Top - (fr0.Top - wa.Top) - 20, 0, 0, 1 | 4 | 0x10);
                    System.Threading.Thread.Sleep(300);
                    var up = Native.FrameRect(w);
                    Watch(me, w, "let go under the menu bar", () => ui.Invoke(new Action(() => Tiling.KeepBelowMenuBar(w))));
                    var down = Native.FrameRect(w);
                    lock (report) report.Add("  title bar top " + up.Top + " -> " + down.Top + " (work area top " + wa.Top + ")" + (down.Top >= wa.Top ? " ok" : "  <-- STILL UNDER"));

                    // A borderless window covering the screen (a game or video) still counts as fullscreen.
                    var p2 = System.Diagnostics.Process.Start(testExe, "2 borderless");
                    procs.Add(p2);
                    IntPtr w2 = IntPtr.Zero;
                    clock.Restart();
                    while (w2 == IntPtr.Zero && clock.ElapsedMilliseconds < 8000) { w2 = FindTestWindow((uint)p2.Id); System.Threading.Thread.Sleep(5); }
                    System.Threading.Thread.Sleep(1200);
                    bool gameFs = w2 != IntPtr.Zero && (bool)ui.Invoke(new Func<bool>(() => MenuBarWindow.IsFullscreen(w2)));
                    lock (report) report.Add("borderless fullscreen window counts as fullscreen: " + gameFs + (gameFs ? "" : "  <-- WRONG"));
                    foreach (var h in new[] { w, w2 }) if (h != IntPtr.Zero) Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                }
                catch (Exception ex) { lock (report) errors.Add("buttons test: " + ex); }
                foreach (var p in procs) { try { if (!p.WaitForExit(2000)) p.Kill(); } catch { } }
                ui.BeginInvoke(new Action(Finish));
            }) { IsBackground = true };
            t.Start();
        }

        // ------------------------------------------------------------------ flicker (--windows <TestWin.exe> --flicker)
        private class Watcher
        {
            public string Phase = "start";
            public readonly List<string> Order = new List<string>();
            public readonly Dictionary<string, Dictionary<string, int>> Counts = new Dictionary<string, Dictionary<string, int>>();
            public readonly Dictionary<string, string> Last = new Dictionary<string, string>();
            public int GrabsAtPhase;
            public List<string> Log = new List<string>();
            public System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

            public void Note(string what, string state)
            {
                string was;
                if (Last.TryGetValue(what, out was) && was == state) return;
                bool first = was == null;
                Last[what] = state;
                if (first) return;
                if (Log != null && what.StartsWith("Mac buttons")) Log.Add(Phase.Substring(0, 1) + " +" + Clock.ElapsedMilliseconds + "ms " + what + " -> " + state);
                if (!Counts.ContainsKey(Phase)) { Counts[Phase] = new Dictionary<string, int>(); Order.Add(Phase); }
                int n; Counts[Phase].TryGetValue(what, out n); Counts[Phase][what] = n + 1;
            }
        }

        /// <summary>
        /// The menu bar, Dock, widgets and Mac buttons running together while a test app is used like a person would:
        /// idle, opened, maximized and restored, dragged across the widgets, switched with another app, and a
        /// borderless fullscreen "game". Counts, per phase, every time one of them hides, shows, fades or moves,
        /// and every live glass grab. Only the game should make the bars and widgets go away (once) and come back.
        /// </summary>
        public static void RunFlicker(string folder, string testExe)
        {
            dir = folder;
            Directory.CreateDirectory(dir);
            Program.LogHook = s => { lock (report) { if (s.Contains("Exception") || s.Contains("   at ")) errors.Add(s); else if (!s.StartsWith("Launchpad leaves out")) report.Add("  log: " + s); } };
            var ui = Application.Current.Dispatcher;
            string file = Path.Combine(dir, "widgets-flicker.txt");
            if (File.Exists(file)) File.Delete(file);
            Widgets.UseFile(file);
            WeatherService.Fake = FakeWeather(2, true, false);
            StormCentralService.Fake = FakeStorm("none");
            var watch = new Watcher();
            var tick = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(15) };
            IntPtr[] apps = new IntPtr[3];
            tick.Tick += (s, e) =>
            {
                try
                {
                    watch.Note("menu bar shown", Program.MenuBar.IsVisible.ToString());
                    watch.Note("Dock shown", Program.Dock.IsVisible.ToString());
                    watch.Note("menu bar moved", Program.MenuBar.Left + "," + Program.MenuBar.Top + " " + Program.MenuBar.ActualWidth + "x" + Program.MenuBar.ActualHeight);
                    watch.Note("Dock moved", Program.Dock.Left + "," + Program.Dock.Top + " " + Program.Dock.ActualWidth + "x" + Program.Dock.ActualHeight);
                    watch.Note("fullscreen mode", Program.IsFullscreen.ToString());
                    watch.Note("widgets faded", Widgets.Dimmed.ToString());
                    watch.Note("widgets raised above apps", Widgets.Raised.ToString());
                    int i = 0;
                    foreach (var w in Widgets.Placed)
                    {
                        if (w.Window == null) continue;
                        watch.Note("widget " + (i++) + " shown", w.Window.IsVisible.ToString());
                        watch.Note("widget opacity " + w.Kind + w.Size, (w.Window.Opacity < 0.99 ? "dim" : "full"));
                    }
                    for (int a = 0; a < apps.Length; a++)
                        if (apps[a] != IntPtr.Zero && Native.IsWindow(apps[a]))
                        {
                            var o = OverlayOf(apps[a]);
                            watch.Note("Mac buttons of app " + (a + 1) + " shown", (o != null && o.IsVisible).ToString());
                        }
                    watch.Note("menu bar text", (Program.MenuBar.Resources.Contains("BarFg") ? Program.MenuBar.Resources["BarFg"].ToString() : "-"));
                }
                catch (Exception ex) { errors.Add("flicker watch: " + ex.Message); tick.Stop(); }
            };
            Action<string> phase = name => ui.Invoke(new Action(() =>
            {
                int grabs = LiveGlass.Grabs - watch.GrabsAtPhase;
                if (grabs > 0) { if (!watch.Counts.ContainsKey(watch.Phase)) { watch.Counts[watch.Phase] = new Dictionary<string, int>(); watch.Order.Add(watch.Phase); } watch.Counts[watch.Phase]["live glass grabs"] = grabs; }
                watch.GrabsAtPhase = LiveGlass.Grabs;
                watch.Phase = name;
                watch.Log.Add("-- " + name + " at +" + watch.Clock.ElapsedMilliseconds + "ms");
            }));
            var t = new System.Threading.Thread(() =>
            {
                var procs = new List<System.Diagnostics.Process>();
                Func<string, IntPtr> open = args =>
                {
                    var p = System.Diagnostics.Process.Start(testExe, args);
                    procs.Add(p);
                    IntPtr h = IntPtr.Zero;
                    var c = System.Diagnostics.Stopwatch.StartNew();
                    while (h == IntPtr.Zero && c.ElapsedMilliseconds < 8000) { h = FindTestWindow((uint)p.Id); System.Threading.Thread.Sleep(5); }
                    return h;
                };
                try
                {
                    System.Threading.Thread.Sleep(2500);   // the menu bar and Dock come up
                    ui.Invoke(new Action(() => { Settings.WidgetsSeeded = false; Widgets.Start(); }));
                    System.Threading.Thread.Sleep(3000);
                    ui.Invoke(new Action(() => { tick.Start(); watch.GrabsAtPhase = LiveGlass.Grabs; report.Add("widgets: " + Widgets.Placed.Count + ", live glass on: " + Settings.LiveGlass + (LiveGlass.Unsupported ? " (unsupported here)" : "") + ", fade behind apps: " + Settings.WidgetsDim); }));

                    phase("1 idle, nothing open (20 s)");
                    System.Threading.Thread.Sleep(20000);

                    phase("2 an app opens (5 s)");
                    apps[0] = open("1");
                    Front(ui, apps[0]);
                    System.Threading.Thread.Sleep(5000);

                    phase("3 app sits there in front (15 s)");
                    System.Threading.Thread.Sleep(15000);

                    phase("4 maximize, wait, restore (green)");
                    ui.Invoke(new Action(() => OverlayOf(apps[0]).Press(2)));
                    System.Threading.Thread.Sleep(3000);
                    ui.Invoke(new Action(() => OverlayOf(apps[0]).Press(2)));
                    System.Threading.Thread.Sleep(3000);

                    phase("5 dragged across the widgets and the Dock (3 s)");
                    var wa = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
                    for (int i = 0; i <= 60; i++)
                    {
                        int x = wa.Left + (wa.Width - 900) * i / 60, y = wa.Top + 40 + (wa.Height - 700) * ((i * 7) % 60) / 60;
                        Native.SetWindowPos(apps[0], IntPtr.Zero, x, y, 0, 0, 1 | 4 | 0x10);
                        System.Threading.Thread.Sleep(50);
                    }
                    System.Threading.Thread.Sleep(2000);

                    phase("6 switching between two apps (10 times)");
                    apps[1] = open("2");
                    System.Threading.Thread.Sleep(1500);
                    int took = 0;
                    for (int i = 0; i < 10; i++)
                    {
                        IntPtr to = apps[i % 2];
                        ui.Invoke(new Action(() => Native.ActivateWindow(to)));
                        if (Native.GetForegroundWindow() == to) took++;
                        Front(ui, to);
                        System.Threading.Thread.Sleep(600);
                    }
                    lock (report) report.Add("app switches that took: " + took + " of 10");

                    phase("7 a borderless fullscreen game (4 s)");
                    apps[2] = open("3 borderless");
                    if (apps[2] != IntPtr.Zero) { ui.Invoke(new Action(() => Native.ActivateWindow(apps[2]))); Front(ui, apps[2]); }
                    System.Threading.Thread.Sleep(4000);

                    phase("8 game closed (4 s)");
                    if (apps[2] != IntPtr.Zero) Native.PostMessage(apps[2], Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    Front(ui, apps[1]);
                    System.Threading.Thread.Sleep(4000);
                    phase("end");
                }
                catch (Exception ex) { lock (report) errors.Add("flicker test: " + ex); }
                ui.Invoke(new Action(() =>
                {
                    MenuBarWindow.TestForeground = IntPtr.Zero;
                    tick.Stop();
                    foreach (var ph in watch.Order)
                        report.Add(ph + ": " + string.Join(", ", watch.Counts[ph].OrderBy(kv => kv.Key).Select(kv => kv.Key + " x" + kv.Value).ToArray()));
                    report.Add("(phases not listed: nothing changed)");
                    report.AddRange(watch.Log);
                }));
                foreach (var h in apps) if (h != IntPtr.Zero && Native.IsWindow(h)) Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                foreach (var p in procs) { try { if (!p.WaitForExit(2000)) p.Kill(); } catch { } }
                ui.BeginInvoke(new Action(Finish));
            }) { IsBackground = true };
            t.Start();
        }

        /// <summary>
        /// Tell the menu bar, widgets and Mac buttons that this window came to the front, as Windows would (the hidden
        /// test desktop can't hand focus to another window).
        /// </summary>
        private static void Front(System.Windows.Threading.Dispatcher ui, IntPtr h)
        {
            ui.Invoke(new Action(() =>
            {
                MenuBarWindow.TestForeground = h;
                typeof(Widgets).GetMethod("OnForeground", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { h });
                typeof(WindowButtons).GetMethod("SetActive", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { h });
            }));
        }

        private static ButtonsOverlay OverlayOf(IntPtr w)
        {
            var map = (Dictionary<IntPtr, ButtonsOverlay>)typeof(WindowButtons).GetField("overlays", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            ButtonsOverlay o;
            return map.TryGetValue(w, out o) ? o : null;
        }

        private static void ShootOverlay(System.Windows.Threading.Dispatcher ui, IntPtr w, string name, bool active, bool hover, int pressed)
        {
            ui.Invoke(new Action(() =>
            {
                var o = OverlayOf(w);
                if (o == null) { report.Add(name + ": NO OVERLAY"); return; }
                o.TestState(active, hover, pressed);
            }));
            System.Threading.Thread.Sleep(120);
            ui.Invoke(new Action(() =>
            {
                var o = OverlayOf(w);
                if (o == null) return;
                Shot(o, name);
                Zoomed(name, 6);
                o.TestState(true, false, -1);
            }));
        }

        /// <summary>The last picture taken, blown up n times with hard pixels, saved next to it as name-x{n}.png.</summary>
        private static void Zoomed(string name, int n)
        {
            string file = Path.Combine(dir, shotNo.ToString("00") + "-" + name + ".png");
            if (!File.Exists(file)) return;
            using (var src = new System.Drawing.Bitmap(file))
            using (var big = new System.Drawing.Bitmap(src.Width * n, src.Height * n))
            using (var g = System.Drawing.Graphics.FromImage(big))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                g.DrawImage(src, 0, 0, big.Width, big.Height);
                big.Save(Path.Combine(dir, shotNo.ToString("00") + "-" + name + "-x" + n + ".png"));
            }
        }

        /// <summary>
        /// Does something to the window, then watches it for 1.5 s: where its Mac buttons are each frame, when they
        /// first cover the app's own buttons again, and whether they were ever left behind or hidden.
        /// </summary>
        private static void Watch(uint me, IntPtr w, string what, Action act)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            act();
            long coveredAt = -1, hiddenFrom = -1, hiddenTo = -1, winAt = -1, frameAt = -1;
            int moves = 0;
            Native.RECT wr0; Native.GetWindowRect(w, out wr0);
            var fr0 = Native.FrameRect(w);
            Native.RECT last = new Native.RECT();
            while (clock.ElapsedMilliseconds < 1500)
            {
                long t = clock.ElapsedMilliseconds;
                bool up = ButtonsUp(me, w);
                if (!up) { if (hiddenFrom < 0) hiddenFrom = t; hiddenTo = t; }
                string c = Coverage(me, w);
                if (c.EndsWith("(covered)")) { if (coveredAt < 0) coveredAt = t; }
                else coveredAt = -1;   // must stay covered from then on
                var o = PatchRect(me, w);
                if (!Same(o, last)) { moves++; last = o; }
                Native.RECT wrn; Native.GetWindowRect(w, out wrn);
                if (winAt < 0 && !Same(wrn, wr0)) winAt = t;
                if (frameAt < 0 && !Same(Native.FrameRect(w), fr0)) frameAt = t;
                System.Threading.Thread.Sleep(10);
            }
            lock (report) report.Add(what + ": zoomed=" + Native.IsZoomed(w) + ", frame " + Show(Native.FrameRect(w)) + ", buttons " + Show(PatchRect(me, w))
                + ", covered from " + (coveredAt < 0 ? "NEVER" : coveredAt + "ms") + " (window rect changed " + winAt + "ms, DWM frame " + frameAt + "ms), moved " + moves + "x"
                + (hiddenFrom >= 0 ? ", hidden " + hiddenFrom + "-" + hiddenTo + "ms" : "") + " | " + Coverage(me, w));
            if (coveredAt < 0)
                Application.Current.Dispatcher.Invoke(new Action(() =>
                {
                    var o = OverlayOf(w);
                    if (o == null) { report.Add("  no overlay"); return; }
                    var lr = Field<Native.RECT>(o, "lastRect");
                    report.Add("  overlay thinks: placed at " + Field<int>(o, "px") + "," + Field<int>(o, "py") + " " + Field<int>(o, "pw") + "x" + Field<int>(o, "ph")
                        + ", window last seen " + Show(lr) + ", visible " + o.IsVisible + ", measuring " + Field<bool>(o, "measuring") + ", measured " + Field<double>(o, "measuredWidth"));
                }));
        }

        private static Native.RECT PatchRect(uint me, IntPtr win)
        {
            var r = new Native.RECT();
            Native.EnumWindows((h, l) =>
            {
                uint p;
                Native.GetWindowThreadProcessId(h, out p);
                if (p == me && Native.IsWindowVisible(h) && Native.GetWindow(h, 4) == win) { r = Rect(h); return false; }
                return true;
            }, IntPtr.Zero);
            return r;
        }

        private static bool Same(Native.RECT a, Native.RECT b) { return a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom; }
        private static string Show(Native.RECT r) { return r.Left + "," + r.Top + " " + (r.Right - r.Left) + "x" + (r.Bottom - r.Top); }

        /// <summary>
        /// The buttons alone, drawn at 100 / 125 / 150 / 200 % on a light and a dark title bar, in every state,
        /// at their true pixels and blown up 8 times, so their shape can be checked pixel by pixel.
        /// </summary>
        private static void ButtonSheet()
        {
            var bars = new[] { Color.FromRgb(0xE8, 0xE8, 0xE8), Color.FromRgb(0x2B, 0x2B, 0x2E) };
            // name, colored, symbols, pressed button, zoomed
            var states = new object[][] {
                new object[] { "normal", true, false, -1, false }, new object[] { "hover", true, true, -1, false },
                new object[] { "press-close", true, true, 0, false }, new object[] { "zoomed-hover", true, true, -1, true },
                new object[] { "gray", false, false, -1, false } };
            foreach (double s in new[] { 1.0, 1.25, 1.5, 2.0 })
            {
                var stack = new StackPanel { Background = Brushes.White, UseLayoutRounding = true };
                foreach (var bar in bars)
                    foreach (var st in states)
                    {
                        var line = new StackPanel { Orientation = Orientation.Horizontal, Background = new SolidColorBrush(bar) };
                        var rowP = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 6, 8, 6) };
                        for (int i = 0; i < 3; i++)
                        {
                            System.Windows.Shapes.Ellipse dot; System.Windows.Shapes.Path glyph;
                            var g = MacButtons.Light(i, out dot, out glyph);
                            g.Margin = new Thickness(i == 0 ? 0 : MacButtons.Gap, 0, 0, 0);
                            MacButtons.Paint(i, dot, glyph, (bool)st[1], (bool)st[2], (int)st[3] == i, (bool)st[4], MacButtons.IsDark(bar), s);
                            rowP.Children.Add(g);
                        }
                        line.Children.Add(rowP);
                        stack.Children.Add(line);
                    }
                stack.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                stack.Arrange(new Rect(stack.DesiredSize));
                stack.UpdateLayout();
                int pw = (int)Math.Ceiling(stack.ActualWidth * s), ph = (int)Math.Ceiling(stack.ActualHeight * s);
                var rtb = new RenderTargetBitmap(pw, ph, 96 * s, 96 * s, PixelFormats.Pbgra32);
                rtb.Render(stack);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                string name = "buttons-" + (int)(s * 100);
                string file = (++shotNo).ToString("00") + "-" + name + ".png";
                using (var fs = File.Create(Path.Combine(dir, file))) enc.Save(fs);
                report.Add(file + ": " + pw + "x" + ph);
                Zoomed(name, 8);

                // The same buttons as the window pictures draw them (GDI+), on the same light bar: should match row 1.
                int gw = (int)Math.Ceiling(stack.ActualWidth * s), gh = (int)Math.Ceiling(24 * s);
                using (var bmp = new System.Drawing.Bitmap(gw, gh))
                using (var gg = System.Drawing.Graphics.FromImage(bmp))
                {
                    gg.Clear(System.Drawing.Color.FromArgb(0xE8, 0xE8, 0xE8));
                    MacButtons.DrawPicture(gg, (float)(8 * s), (float)(6 * s), (float)s);
                    string pname = "buttons-picture-" + (int)(s * 100);
                    bmp.Save(Path.Combine(dir, (++shotNo).ToString("00") + "-" + pname + ".png"));
                    Zoomed(pname, 8);
                }
            }
        }

        /// <summary>Tiling placement: left / right / fill on a normal window, and right on one that can't shrink to half.</summary>
        public static void RunTiling(string folder, string testExe)
        {
            dir = folder;
            Directory.CreateDirectory(dir);
            Program.LogHook = s => { lock (report) { if (s.Contains("Exception") || s.Contains("   at ")) errors.Add(s); else report.Add("  log: " + s); } };
            var ui = Application.Current.Dispatcher;
            var t = new System.Threading.Thread(() =>
            {
                var procs = new List<System.Diagnostics.Process>();
                try
                {
                    System.Threading.Thread.Sleep(1500);
                    var tiling = typeof(Tiling);
                    var targetType = tiling.GetNestedType("Target", BindingFlags.NonPublic);
                    var zoneType = tiling.GetNestedType("Zone", BindingFlags.NonPublic);
                    var tileRect = tiling.GetMethod("TileRect", BindingFlags.NonPublic | BindingFlags.Static);
                    var tileTo = tiling.GetMethod("TileTo", BindingFlags.NonPublic | BindingFlags.Static);
                    var wa = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
                    var work = new Rect(wa.Left, wa.Top, wa.Width, wa.Height);
                    lock (report) report.Add("work area " + wa);
                    foreach (var kind in new[] { "normal", "wide" })
                    {
                        var p = System.Diagnostics.Process.Start(testExe, "20 " + kind);
                        procs.Add(p);
                        IntPtr w = IntPtr.Zero;
                        var clock = System.Diagnostics.Stopwatch.StartNew();
                        while (w == IntPtr.Zero && clock.ElapsedMilliseconds < 8000) { w = FindTestWindow((uint)p.Id); System.Threading.Thread.Sleep(5); }
                        System.Threading.Thread.Sleep(1200);
                        foreach (var zname in kind == "normal" ? new[] { "Left", "Right", "Fill" } : new[] { "Right", "Left" })
                        {
                            object zone = Enum.Parse(zoneType, zname);
                            var tile = (Rect)tileRect.Invoke(null, new object[] { zone, work, 1.0 });
                            object target = Activator.CreateInstance(targetType, true);
                            targetType.GetField("Z").SetValue(target, zone);
                            targetType.GetField("Tile").SetValue(target, tile);
                            targetType.GetField("Work").SetValue(target, work);
                            targetType.GetField("Physical").SetValue(target, false);
                            ui.Invoke(new Action(() => tileTo.Invoke(null, new object[] { w, target, 0 })));
                            System.Threading.Thread.Sleep(900);
                            var fr = Native.FrameRect(w);
                            bool onTile = Math.Abs(fr.Left - tile.Left) <= 2 && Math.Abs(fr.Top - tile.Top) <= 2 && Math.Abs(fr.Right - tile.Right) <= 2 && Math.Abs(fr.Bottom - tile.Bottom) <= 2;
                            bool inWork = fr.Left >= wa.Left - 1 && fr.Top >= wa.Top - 1 && fr.Right <= wa.Right + 1 && fr.Bottom <= wa.Bottom + 1;
                            lock (report) report.Add(kind + " window, " + zname + ": tile " + tile + " -> frame " + fr.Left + "," + fr.Top + "," + (fr.Right - fr.Left) + "," + (fr.Bottom - fr.Top)
                                + (onTile ? " ON TILE" : "") + (inWork ? " (on screen)" : " (OFF SCREEN)"));
                        }
                        Native.PostMessage(w, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    }
                }
                catch (Exception ex) { lock (report) errors.Add("tiling test: " + ex); }
                foreach (var p in procs) { try { if (!p.WaitForExit(2000)) p.Kill(); } catch { } }
                ui.BeginInvoke(new Action(Finish));
            }) { IsBackground = true };
            t.Start();
        }

        private static void ShotStrip(string name)
        {
            var f = typeof(StageManager).GetField("strip", BindingFlags.NonPublic | BindingFlags.Static);
            Shot(f == null ? null : (Window)f.GetValue(null), name);
        }

        private static IntPtr FindTestWindow(uint pid)
        {
            IntPtr found = IntPtr.Zero;
            Native.EnumWindows((h, l) =>
            {
                uint p;
                Native.GetWindowThreadProcessId(h, out p);
                if (p == pid && Native.IsWindowVisible(h) && Native.GetWindowTextLength(h) > 0) { found = h; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static bool IsHidden(IntPtr h)
        {
            if ((Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64() & 0x80000) == 0) return false;
            uint k, f; byte a;
            return GetLayeredWindowAttributes(h, out k, out a, out f) && a == 0;
        }

        private static Native.RECT Rect(IntPtr h) { Native.RECT r; Native.GetWindowRect(h, out r); return r; }

        /// <summary>One of our animation pictures about the size of the window (not its button overlay).</summary>
        private static bool OverlayUp(uint me, IntPtr win)
        {
            var w = Rect(win);
            int ww = w.Right - w.Left;
            bool up = false;
            Native.EnumWindows((h, l) =>
            {
                uint p;
                Native.GetWindowThreadProcessId(h, out p);
                if (p != me || !Native.IsWindowVisible(h) || Native.GetWindow(h, 4) == win) return true;
                var r = Rect(h);
                int rw = r.Right - r.Left, rh = r.Bottom - r.Top;
                if (rw >= ww * 0.8 && rw < ww * 1.3 && rh > 200) { up = true; return false; }
                return true;
            }, IntPtr.Zero);
            return up;
        }

        private static bool CloseOverlayUp(uint me)
        {
            bool up = false;
            Native.EnumWindows((h, l) =>
            {
                uint p;
                Native.GetWindowThreadProcessId(h, out p);
                if (p != me || !Native.IsWindowVisible(h)) return true;
                var r = Rect(h);
                if (r.Right - r.Left > 600 && r.Bottom - r.Top > 400 && r.Right - r.Left < 2000) { up = true; return false; }
                return true;
            }, IntPtr.Zero);
            return up;
        }

        private static bool ButtonsUp(uint me, IntPtr win)
        {
            bool up = false;
            Native.EnumWindows((h, l) =>
            {
                uint p;
                Native.GetWindowThreadProcessId(h, out p);
                if (p == me && Native.IsWindowVisible(h) && Native.GetWindow(h, 4) == win) { up = true; return false; }
                return true;
            }, IntPtr.Zero);
            return up;
        }

        /// <summary>Does the Mac button patch cover the app's own caption buttons (as Windows reports them)?</summary>
        private static string Coverage(uint me, IntPtr win)
        {
            Native.RECT cb;
            var w = Rect(win);
            if (Native.DwmGetWindowAttribute(win, 5, out cb, 16) != 0) return "no caption bounds";
            int bl = w.Left + cb.Left, br = w.Left + cb.Right, bt = Math.Max(w.Top + cb.Top, Native.FrameRect(win).Top);   // a maximized frame hangs past the screen top
            IntPtr patch = IntPtr.Zero;
            Native.EnumWindows((h, l) =>
            {
                uint p;
                Native.GetWindowThreadProcessId(h, out p);
                if (p == me && Native.IsWindowVisible(h) && Native.GetWindow(h, 4) == win) { patch = h; return false; }
                return true;
            }, IntPtr.Zero);
            if (patch == IntPtr.Zero) return "NO Mac buttons";
            var r = Rect(patch);
            return "patch x " + r.Left + "-" + r.Right + " vs app buttons " + bl + "-" + br + (r.Left <= bl + 1 && r.Right >= br - 1 && r.Top <= bt + 1 ? " (covered)" : " (NOT COVERED)");
        }

        private static bool keepAutoHide = true;
        private static string keepStyle = "transparent";
        private static string keepSwitcher = "windows";
        private static string keepIcons;

        private static void Finish()
        {
            Settings.DockAutoHide = keepAutoHide;
            if (keepIcons != null) Settings.IconStyle = keepIcons;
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
