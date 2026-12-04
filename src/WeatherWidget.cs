using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace MacLook
{
    /// <summary>Storm Central, the weather app: where it's installed and the place you picked in it.</summary>
    internal static class StormCentral
    {
        private static readonly string Exe = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\stormcentral-desktop\StormCentral.exe");
        private static readonly string Storage = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"StormCentral\Local Storage\leveldb");

        public static bool Installed { get { return !AiApps.PretendMissing.Contains("stormcentral") && (File.Exists(Exe) || AiApps.ByName("Storm Central") != null); } }

        public static void Open()
        {
            var app = AiApps.ByName("Storm Central");
            if (Program.Headless) { Program.Log("widget would open: Storm Central"); return; }
            if (app != null) AppCatalog.Launch(app);
            else if (File.Exists(Exe)) Launcher.Open(Exe);
        }

        public class Place { public double Lat, Lon; public string Name; public bool Gps; public bool Celsius; public bool Kmh; }

        /// <summary>
        /// The location saved in Storm Central (its settings live in the app's local storage, written as plain
        /// JSON): the newest one wins. Null if Storm Central isn't set up.
        /// </summary>
        public static Place Location()
        {
            try
            {
                if (AiApps.PretendMissing.Contains("stormcentral") || !Directory.Exists(Storage)) return null;
                var files = new DirectoryInfo(Storage).GetFiles().Where(f => f.Extension == ".log" || f.Extension == ".ldb").OrderByDescending(f => f.LastWriteTimeUtc);
                var re = new Regex("\"location\":\\{\"lat\":(-?[0-9.]+),\"lon\":(-?[0-9.]+),\"name\":\"([^\"]*)\",\"source\":\"([a-z]*)\"\\},\"units\":\\{\"temp\":\"([FC])\",\"wind\":\"([a-z/]+)\"");
                foreach (var f in files)
                {
                    string text;
                    // Storm Central may be running and holding the file open: share it.
                    using (var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var r = new StreamReader(fs, Encoding.GetEncoding(28591)))
                        text = r.ReadToEnd();
                    var all = re.Matches(text);
                    if (all.Count == 0) continue;
                    var m = all[all.Count - 1];
                    var ci = CultureInfo.InvariantCulture;
                    return new Place
                    {
                        Lat = double.Parse(m.Groups[1].Value, ci), Lon = double.Parse(m.Groups[2].Value, ci),
                        Name = m.Groups[3].Value, Gps = m.Groups[4].Value == "gps",
                        Celsius = m.Groups[5].Value == "C", Kmh = m.Groups[6].Value.StartsWith("km")
                    };
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            return null;
        }
    }

    /// <summary>A forecast, from the same open data Storm Central uses (Open-Meteo, and the National Weather Service for US alerts).</summary>
    internal class Forecast
    {
        public string Place = "";
        public bool Gps, Celsius;
        public double Temp, Feels, Hi, Lo;
        public int Code;
        public bool Day = true;
        public List<Hour> Hours = new List<Hour>();
        public List<DayF> Days = new List<DayF>();
        public List<string> Alerts = new List<string>();
        public string AlertLevel = "";   // Extreme | Severe | Moderate | Minor
        public DateTime Fetched;

        public class Hour
        {
            public string Label; public int Code; public bool Day; public double Temp;
            public DateTime Time;    // drawn as "8PM" or "20" by the 12/24-hour setting at the time it's shown
            public string Text { get { return Label == "Now" || Time == default(DateTime) ? Label : Settings.Clock24h ? Time.ToString("HH", CultureInfo.InvariantCulture) : Time.ToString("htt", CultureInfo.InvariantCulture).ToUpperInvariant(); } }
        }
        public class DayF { public string Label; public int Code; public double Lo, Hi; public int Rain; }
    }

    internal static class WeatherService
    {
        private static readonly Dictionary<string, Forecast> cache = new Dictionary<string, Forecast>();
        private static readonly Dictionary<string, DateTime> asked = new Dictionary<string, DateTime>();
        private static readonly HashSet<string> busy = new HashSet<string>();
        public static int Version;
        private const int RefreshMinutes = 15, RetryMinutes = 2;

        /// <summary>Self-test: made-up weather, so no request ever leaves the PC during a test.</summary>
        public static Forecast Fake { get { return fake; } set { fake = value; Version++; } }
        private static Forecast fake;

        /// <summary>The latest forecast for a place, starting a refresh in the background when it's old.</summary>
        public static Forecast For(StormCentral.Place p)
        {
            if (p == null) return null;
            if (Fake != null) return Fake;
            if (Program.Headless) return null;
            var ci = CultureInfo.InvariantCulture;
            // Two decimals (about a kilometre) is plenty for a forecast, and all the place we send.
            string key = p.Lat.ToString("0.00", ci) + "," + p.Lon.ToString("0.00", ci) + (p.Celsius ? "C" : "F") + (p.Kmh ? "k" : "m");
            Forecast f;
            cache.TryGetValue(key, out f);
            DateTime last;
            asked.TryGetValue(key, out last);
            bool stale = f == null || (DateTime.Now - f.Fetched).TotalMinutes > RefreshMinutes;
            if (stale && !busy.Contains(key) && (DateTime.Now - last).TotalMinutes > RetryMinutes)
            {
                busy.Add(key);
                asked[key] = DateTime.Now;
                var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                ThreadPool.QueueUserWorkItem(x =>
                {
                    Forecast got = null;
                    try { got = Fetch(p); } catch (Exception ex) { Program.Log("weather: " + ex.Message); }
                    ui.BeginInvoke(new Action(() =>
                    {
                        busy.Remove(key);
                        if (got != null) { cache[key] = got; Version++; }
                    }));
                });
            }
            return f;
        }

        /// <summary>
        /// Every request the widget makes goes through here (url, Accept header or null). The self-test swaps it
        /// for saved answers, so the real parsing is checked without anything being sent.
        /// </summary>
        internal static Func<string, string, string> Download = (url, accept) =>
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
            using (var wc = new WebClient())
            {
                wc.Encoding = Encoding.UTF8;
                wc.Headers[HttpRequestHeader.UserAgent] = "MacLook-Weather-Widget";
                if (accept != null) wc.Headers[HttpRequestHeader.Accept] = accept;
                return wc.DownloadString(url);
            }
        };

        internal static Forecast Fetch(StormCentral.Place p)
        {
            var ci = CultureInfo.InvariantCulture;
            string lat = p.Lat.ToString("0.00", ci), lon = p.Lon.ToString("0.00", ci);
            string url = "https://api.open-meteo.com/v1/forecast?latitude=" + lat + "&longitude=" + lon +
                "&current=temperature_2m,apparent_temperature,weather_code,is_day" +
                "&hourly=temperature_2m,weather_code,is_day&forecast_hours=24" +
                "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max" +
                "&temperature_unit=" + (p.Celsius ? "celsius" : "fahrenheit") + "&timezone=auto&forecast_days=6";
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Download(url, null));
            var f = new Forecast { Place = p.Name, Gps = p.Gps, Celsius = p.Celsius, Fetched = DateTime.Now };
            var cur = (Dictionary<string, object>)d["current"];
            f.Temp = Num(cur["temperature_2m"]);
            f.Feels = Num(cur["apparent_temperature"]);
            f.Code = (int)Num(cur["weather_code"]);
            f.Day = Num(cur["is_day"]) > 0;

            var h = (Dictionary<string, object>)d["hourly"];
            var ht = (ArrayList)h["time"];
            var htemp = (ArrayList)h["temperature_2m"];
            var hcode = (ArrayList)h["weather_code"];
            var hday = (ArrayList)h["is_day"];
            for (int i = 0; i < ht.Count && f.Hours.Count < 6; i++)
            {
                DateTime t;
                if (!DateTime.TryParse((string)ht[i], ci, DateTimeStyles.None, out t)) continue;
                f.Hours.Add(new Forecast.Hour { Label = f.Hours.Count == 0 ? "Now" : "", Time = t, Temp = Num(htemp[i]), Code = (int)Num(hcode[i]), Day = Num(hday[i]) > 0 });
            }
            var dd = (Dictionary<string, object>)d["daily"];
            var dt = (ArrayList)dd["time"];
            var dhi = (ArrayList)dd["temperature_2m_max"];
            var dlo = (ArrayList)dd["temperature_2m_min"];
            var dcode = (ArrayList)dd["weather_code"];
            var drain = (ArrayList)dd["precipitation_probability_max"];
            for (int i = 0; i < dt.Count; i++)
            {
                DateTime t;
                DateTime.TryParse((string)dt[i], ci, DateTimeStyles.None, out t);
                f.Days.Add(new Forecast.DayF { Label = i == 0 ? "Today" : t.ToString("ddd", ci), Hi = Num(dhi[i]), Lo = Num(dlo[i]), Code = (int)Num(dcode[i]), Rain = (int)Num(drain[i]) });
            }
            if (f.Days.Count > 0) { f.Hi = f.Days[0].Hi; f.Lo = f.Days[0].Lo; }
            try { Alerts(p, f); } catch (Exception ex) { Program.Log("weather alerts: " + ex.Message); }
            return f;
        }

        /// <summary>Active watches and warnings from the National Weather Service (US only, as in Storm Central).</summary>
        private static void Alerts(StormCentral.Place p, Forecast f)
        {
            if (p.Lat < 17 || p.Lat > 72 || p.Lon > -60 || p.Lon < -180) return;
            var ci = CultureInfo.InvariantCulture;
            string url = "https://api.weather.gov/alerts/active?point=" + p.Lat.ToString("0.00", ci) + "," + p.Lon.ToString("0.00", ci);
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Download(url, "application/geo+json"));
            var rank = new Dictionary<string, int> { { "Extreme", 4 }, { "Severe", 3 }, { "Moderate", 2 }, { "Minor", 1 } };
            var found = new List<KeyValuePair<int, string>>();
            foreach (var feat in (ArrayList)d["features"])
            {
                var props = (Dictionary<string, object>)((Dictionary<string, object>)feat)["properties"];
                string ev = props["event"] as string, sev = props["severity"] as string ?? "";
                int r;
                rank.TryGetValue(sev, out r);
                if (ev != null && !found.Any(x => x.Value == ev)) found.Add(new KeyValuePair<int, string>(r, ev));
            }
            foreach (var a in found.OrderByDescending(x => x.Key)) f.Alerts.Add(a.Value);
            if (found.Count > 0)
            {
                int top = found.Max(x => x.Key);
                f.AlertLevel = rank.FirstOrDefault(x => x.Value == top).Key ?? "Minor";
            }
        }

        /// <summary>Find a typed city (Open-Meteo's geocoder, the same one Storm Central uses).</summary>
        public static StormCentral.Place Geocode(string city)
        {
            string url = "https://geocoding-api.open-meteo.com/v1/search?count=1&language=en&format=json&name=" + Uri.EscapeDataString(city);
            {
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Download(url, null));
                object res;
                if (!d.TryGetValue("results", out res) || ((ArrayList)res).Count == 0) return null;
                var r = (Dictionary<string, object>)((ArrayList)res)[0];
                string name = r["name"] as string;
                object admin;
                if (r.TryGetValue("admin1", out admin) && admin is string) name += ", " + admin;
                string country = r.ContainsKey("country_code") ? r["country_code"] as string : null;
                return new StormCentral.Place { Lat = Num(r["latitude"]), Lon = Num(r["longitude"]), Name = name, Celsius = country != null && country != "US" && country != "LR" && country != "MM" };
            }
        }

        private static double Num(object o)
        {
            if (o == null) return 0;
            if (o is int) return (int)o;
            if (o is decimal) return (double)(decimal)o;
            if (o is double) return (double)o;
            double v;
            double.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
            return v;
        }
    }

    /// <summary>
    /// Weather like the macOS widget (a sky that matches the weather, the hours ahead, the week), using the
    /// place you picked in Storm Central, with its severe-weather alerts. Click it to open Storm Central.
    /// </summary>
    internal class WeatherWidget : WidgetKind
    {
        public override string Id { get { return "weather"; } }
        public override string Name { get { return "Weather"; } }
        public override string Description
        {
            get
            {
                return StormCentral.Installed ? "Storm Central's forecast and severe-weather alerts for your location."
                                              : "The forecast where you are, or for a city you choose.";
            }
        }
        public override string Glyph { get { return "\uE9CA"; } }
        public override string[] Sizes { get { return new[] { "s", "m", "l" }; } }

        /// <summary>A city typed into the widget ("lat,lon,name,C|F") wins; otherwise Storm Central's place, or where Windows says this PC is.</summary>
        internal static StormCentral.Place PlaceFor(WidgetSpec spec)
        {
            var p = PlaceFromData(spec);
            // °F or °C chosen in Settings wins over Storm Central's and the city's own.
            if (p != null && Settings.TempUnit != "auto")
                p = new StormCentral.Place { Lat = p.Lat, Lon = p.Lon, Name = p.Name, Gps = p.Gps, Kmh = p.Kmh, Celsius = Settings.TempUnit == "c" };
            return p;
        }

        private static StormCentral.Place PlaceFromData(WidgetSpec spec)
        {
            if (spec.Data == "-") return null;   // "Choose a City…": show the box to type one
            if (!string.IsNullOrEmpty(spec.Data))
            {
                var p = spec.Data.Split(new[] { ',' }, 4);
                double lat, lon;
                var ci = CultureInfo.InvariantCulture;
                if (p.Length == 4 && double.TryParse(p[0], NumberStyles.Float, ci, out lat) && double.TryParse(p[1], NumberStyles.Float, ci, out lon))
                    return new StormCentral.Place { Lat = lat, Lon = lon, Celsius = p[2] == "C", Name = p[3] };
            }
            return StormCentral.Location() ?? DeviceLocation.Current();
        }

        public override WidgetBody Build(WidgetSpec spec, bool preview)
        {
            var host = new Border();
            var body = new WidgetBody { Root = host, LightText = true };
            int shown = -1;
            var place = PlaceFor(spec);
            DateTime placeRead = DateTime.Now;
            int located = DeviceLocation.Version;
            Action draw = () =>
            {
                // Storm Central's place may change while we run: look again now and then, and as soon as Windows
                // has found (or refused) this PC's location.
                if ((DateTime.Now - placeRead).TotalMinutes > 5 || located != DeviceLocation.Version)
                {
                    place = PlaceFor(spec); placeRead = DateTime.Now; located = DeviceLocation.Version;
                }
                var f = WeatherService.For(place);
                int version = f == null ? (place == null ? -3 - located : -2) : WeatherService.Version;
                if (version == shown) return;
                shown = version;
                if (f == null)
                {
                    host.Background = Sky(3, true);
                    host.Child = place == null ? NoPlace(spec, preview) : Waiting(place);
                    return;
                }
                host.Background = Sky(f.Code, f.Day);
                host.Child = spec.Size == "l" ? Large(f) : spec.Size == "m" ? Medium(f) : Small(f);
            };
            draw();
            if (!preview) W.Press(host, () => { if (place != null) StormCentral.Open(); });
            host.Tag = "widget-card";   // not "widget-button", so the whole card may still be dragged
            body.Background = Brushes.Transparent;
            body.Tick = draw;
            return body;
        }

        // ---- layouts ----

        private static string Deg(double t) { return Math.Round(t, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + "°"; }   // 56.5 shows as 57, as weather apps do

        private static UIElement PlaceLine(Forecast f, double size)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(W.Text(f.Place.Split(',')[0], size, FontWeights.SemiBold));
            if (f.Gps) { var g = W.Glyph("\uE707", size * 0.7); g.Margin = new Thickness(5, 2, 0, 0); sp.Children.Add(g); }
            return sp;
        }

        private static UIElement Summary(Forecast f, bool small)
        {
            var st = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
            if (f.Alerts.Count > 0) st.Children.Add(AlertPill(f));
            else
            {
                var icon = Icon(f.Code, f.Day, 18);
                icon.HorizontalAlignment = HorizontalAlignment.Left;
                icon.Margin = new Thickness(0, 0, 0, 3);
                if (small) st.Children.Add(icon);
                st.Children.Add(W.Text(Condition(f.Code, f.Day), 12, FontWeights.SemiBold));
            }
            st.Children.Add(W.Text("H:" + Deg(f.Hi) + "  L:" + Deg(f.Lo), 12, FontWeights.Medium));
            return st;
        }

        private static Border AlertPill(Forecast f)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(W.Glyph("\uE7BA", 11));
            var t = W.Text(f.Alerts[0] + (f.Alerts.Count > 1 ? "  +" + (f.Alerts.Count - 1) : ""), 11, FontWeights.SemiBold);
            t.Margin = new Thickness(5, 0, 0, 0);
            t.MaxWidth = 280;
            sp.Children.Add(t);
            var color = f.AlertLevel == "Extreme" || f.AlertLevel == "Severe" ? Color.FromRgb(0xFF, 0x3B, 0x30) : Color.FromRgb(0xFF, 0x9F, 0x0A);
            return new Border { Background = new SolidColorBrush(color), CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 3, 8, 4), Margin = new Thickness(0, 0, 0, 4), HorizontalAlignment = HorizontalAlignment.Left, Child = sp };
        }

        private static UIElement Small(Forecast f)
        {
            var g = new Grid { Margin = new Thickness(16, 14, 14, 14) };
            var top = new StackPanel();
            top.Children.Add(PlaceLine(f, 14));
            var temp = W.Text(Deg(f.Temp), 44, FontWeights.Light);
            temp.Margin = new Thickness(-2, -4, 0, 0);
            top.Children.Add(temp);
            g.Children.Add(top);
            g.Children.Add(Summary(f, true));
            return g;
        }

        private static UIElement Medium(Forecast f)
        {
            var st = new StackPanel { Margin = new Thickness(16, 14, 16, 12) };
            var top = new DockPanel();
            var right = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(right, Dock.Right);
            var icon = Icon(f.Code, f.Day, 22);
            icon.HorizontalAlignment = HorizontalAlignment.Right;
            right.Children.Add(icon);
            if (f.Alerts.Count > 0) { var a = AlertPill(f); a.Margin = new Thickness(0, 4, 0, 0); right.Children.Add(a); }
            else { var c = W.Text(Condition(f.Code, f.Day), 12, FontWeights.SemiBold); c.HorizontalAlignment = HorizontalAlignment.Right; c.Margin = new Thickness(0, 3, 0, 0); right.Children.Add(c); }
            var hl = W.Text("H:" + Deg(f.Hi) + "  L:" + Deg(f.Lo), 12, FontWeights.Medium);
            hl.HorizontalAlignment = HorizontalAlignment.Right;
            right.Children.Add(hl);
            top.Children.Add(right);
            var left = new StackPanel();
            left.Children.Add(PlaceLine(f, 14));
            var temp = W.Text(Deg(f.Temp), 40, FontWeights.Light);
            temp.Margin = new Thickness(-2, -4, 0, 0);
            left.Children.Add(temp);
            top.Children.Add(left);
            st.Children.Add(top);
            st.Children.Add(Hours(f));
            return st;
        }

        private static UIElement Hours(Forecast f)
        {
            var row = new System.Windows.Controls.Primitives.UniformGrid { Columns = 6, Margin = new Thickness(0, 8, 0, 0) };
            foreach (var h in f.Hours.Take(6))
            {
                var c = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                var l = W.Text(h.Text, 11, FontWeights.SemiBold, 0.75);
                l.HorizontalAlignment = HorizontalAlignment.Center;
                c.Children.Add(l);
                var i = Icon(h.Code, h.Day, 20);
                i.Margin = new Thickness(0, 4, 0, 4);
                c.Children.Add(i);
                var t = W.Text(Deg(h.Temp), 13, FontWeights.SemiBold);
                t.HorizontalAlignment = HorizontalAlignment.Center;
                c.Children.Add(t);
                row.Children.Add(c);
            }
            return row;
        }

        private static UIElement Large(Forecast f)
        {
            var st = new StackPanel();
            st.Children.Add(Medium(f));
            var line = new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), Margin = new Thickness(16, 0, 16, 6) };
            st.Children.Add(line);
            var days = f.Days.Take(5).ToList();
            if (days.Count == 0) return st;
            double min = days.Min(d => d.Lo), max = days.Max(d => d.Hi), span = Math.Max(1, max - min);
            foreach (var d in days)
            {
                var g = new Grid { Margin = new Thickness(16, 3, 16, 3), Height = 26 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
                var name = W.Text(d.Label, 13, FontWeights.SemiBold);
                name.VerticalAlignment = VerticalAlignment.Center;
                g.Children.Add(name);
                var icon = Icon(d.Code, true, 18);
                Grid.SetColumn(icon, 1);
                g.Children.Add(icon);
                if (d.Rain >= 20)
                {
                    var rain = W.Text(d.Rain + "%", 11, FontWeights.SemiBold);
                    rain.Foreground = new SolidColorBrush(Color.FromRgb(0x8E, 0xD8, 0xFF));
                    rain.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(rain, 2);
                    g.Children.Add(rain);
                }
                var lo = W.Text(Deg(d.Lo), 13, FontWeights.SemiBold, 0.6);
                lo.VerticalAlignment = VerticalAlignment.Center;
                lo.HorizontalAlignment = HorizontalAlignment.Right;
                lo.Margin = new Thickness(0, 0, 8, 0);
                Grid.SetColumn(lo, 3);
                g.Children.Add(lo);
                var track = new Grid { Height = 5, VerticalAlignment = VerticalAlignment.Center };
                track.Children.Add(new Border { CornerRadius = new CornerRadius(2.5), Background = new SolidColorBrush(Color.FromArgb(50, 0, 0, 0)) });
                var bar = new Border { CornerRadius = new CornerRadius(2.5), Background = W.Gradient("#8ED8FF", "#FFD60A", 0), HorizontalAlignment = HorizontalAlignment.Stretch };
                double a = (d.Lo - min) / span, b = (d.Hi - min) / span;
                var cols = new Grid();
                cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, a), GridUnitType.Star) });
                cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.04, b - a), GridUnitType.Star) });
                cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, 1 - b), GridUnitType.Star) });
                Grid.SetColumn(bar, 1);
                cols.Children.Add(bar);
                track.Children.Add(cols);
                Grid.SetColumn(track, 4);
                g.Children.Add(track);
                var hi = W.Text(Deg(d.Hi), 13, FontWeights.SemiBold);
                hi.VerticalAlignment = VerticalAlignment.Center;
                hi.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(hi, 5);
                g.Children.Add(hi);
                st.Children.Add(g);
            }
            return st;
        }

        private static UIElement Waiting(StormCentral.Place p)
        {
            var st = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
            st.Children.Add(W.Text(p.Name.Split(',')[0], 14, FontWeights.SemiBold));
            st.Children.Add(W.Text("Getting the forecast…", 12, FontWeights.Normal, 0.75));
            return st;
        }

        /// <summary>A found city as a widget stores it: "lat,lon,C|F,name".</summary>
        internal static string CityData(StormCentral.Place p)
        {
            var ci = CultureInfo.InvariantCulture;
            return p.Lat.ToString("0.00", ci) + "," + p.Lon.ToString("0.00", ci) + "," + (p.Celsius ? "C" : "F") + "," + p.Name.Replace("|", " ");   // the name is the last part: its commas are fine
        }

        /// <summary>
        /// No place yet: point at Storm Central, or let you type a city. (The Storm Central widget asks the same way,
        /// and stores the city with its own `keep`, which holds on to the rest of its data, like the tab it shows.)
        /// </summary>
        internal static UIElement NoPlace(WidgetSpec spec, bool preview, string title = "Weather", Action<string> keep = null)
        {
            var st = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
            st.Children.Add(W.Text(title, 15, FontWeights.SemiBold));
            // Asked for a city on purpose ("Choose a City…"), or nothing told us where this PC is.
            bool choosing = (spec.Data ?? "").EndsWith("-");
            string ask = choosing ? "Type a city:"
                       : DeviceLocation.Looking ? "Finding where you are… or type a city:"
                       : DeviceLocation.TurnedOff ? (StormCentral.Installed ? "Pick a place in Storm Central, turn on location in Windows, or type a city:"
                                                                            : "Turn on location in Windows (Settings › Privacy & security › Location), or type a city:")
                       : StormCentral.Installed ? "Pick a place in Storm Central, or type a city:" : "Type a city:";
            var hint = W.Text(ask, 12, FontWeights.Normal, 0.8);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, 4, 0, 8);
            st.Children.Add(hint);
            TextBox box;
            var field = W.Field("City", city =>
            {
                if (preview || Program.Headless) return;
                hint.Text = "Looking for " + city + "…";
                var ui = hint.Dispatcher;
                ThreadPool.QueueUserWorkItem(x =>
                {
                    StormCentral.Place p = null;
                    try { p = WeatherService.Geocode(city); } catch (Exception ex) { Program.Log("weather: " + ex.Message); }
                    ui.BeginInvoke(new Action(() =>
                    {
                        if (p == null) { hint.Text = "Couldn't find " + city + ". Try another spelling:"; return; }
                        string data = CityData(p);
                        if (keep != null) keep(data); else spec.Data = data;
                        Widgets.DataChanged(spec, true);
                    }));
                });
            }, out box);
            field.TextElementForeground();
            st.Children.Add(field);
            return st;
        }

        public override void AddMenuItems(ContextMenu menu, WidgetSpec spec)
        {
            if (StormCentral.Installed) menu.Items.Add(WidgetWindow.Item("Open Storm Central", StormCentral.Open));
            if (!string.IsNullOrEmpty(spec.Data))
                menu.Items.Add(WidgetWindow.Item(StormCentral.Installed ? "Use Storm Central's Location" : "Use My Location", () => { spec.Data = ""; Widgets.DataChanged(spec, true); }));
            else menu.Items.Add(WidgetWindow.Item("Choose a City…", () => { spec.Data = "-"; Widgets.DataChanged(spec, true); }));
        }

        // ---- the sky behind it, and the icons ----

        internal static Brush Sky(int code, bool day)
        {
            string a, b;
            if (code >= 95) { a = "#2A2D45"; b = "#4A3E66"; }
            else if (code >= 71 && code <= 86 && code != 80 && code != 81 && code != 82) { a = day ? "#6F8DAD" : "#26344A"; b = day ? "#A9BED3" : "#4A5D78"; }
            else if (code >= 51) { a = day ? "#3D5266" : "#18212E"; b = day ? "#61758A" : "#2E3B4C"; }
            else if (code == 45 || code == 48) { a = day ? "#6F7D8A" : "#2B323A"; b = day ? "#9AA6B1" : "#4A535D"; }
            else if (code == 3) { a = day ? "#56708C" : "#1E2633"; b = day ? "#8DA2B8" : "#3A4556"; }
            else { a = day ? "#1E6FD9" : "#0B1A3A"; b = day ? "#63A9F0" : "#1F3160"; }
            return W.Gradient(a, b, 90);
        }

        public static string Condition(int code, bool day)
        {
            switch (code)
            {
                case 0: return day ? "Sunny" : "Clear";
                case 1: return day ? "Mostly Sunny" : "Mostly Clear";
                case 2: return "Partly Cloudy";
                case 3: return "Cloudy";
                case 45: case 48: return "Fog";
                case 51: case 53: case 55: return "Drizzle";
                case 56: case 57: return "Freezing Drizzle";
                case 61: return "Light Rain";
                case 63: return "Rain";
                case 65: return "Heavy Rain";
                case 66: case 67: return "Freezing Rain";
                case 71: return "Light Snow";
                case 73: return "Snow";
                case 75: return "Heavy Snow";
                case 77: return "Snow Grains";
                case 80: case 81: return "Showers";
                case 82: return "Heavy Showers";
                case 85: case 86: return "Snow Showers";
                case 95: return "Thunderstorms";
                case 96: case 99: return "Storms with Hail";
            }
            return "—";
        }

        private static readonly Brush Sun = Frozen(Color.FromRgb(0xFF, 0xD6, 0x0A)), Cloud = Frozen(Colors.White), DarkCloud = Frozen(Color.FromRgb(0xD1, 0xD1, 0xD6)),
                                      Rain = Frozen(Color.FromRgb(0x64, 0xD2, 0xFF)), MoonC = Frozen(Color.FromRgb(0xF2, 0xF2, 0xF7));
        private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        /// <summary>A small drawn weather symbol (sun, moon, cloud, rain, snow, lightning, fog) on a 32×32 grid.</summary>
        public static FrameworkElement Icon(int code, bool day, double size)
        {
            var c = new Canvas { Width = 32, Height = 32 };
            bool clear = code <= 1, partly = code == 2, cloudy = code == 3, fog = code == 45 || code == 48;
            bool storm = code >= 95, snow = (code >= 71 && code <= 77) || code == 85 || code == 86, rain = !storm && !snow && code >= 51;
            if (clear) { if (day) SunAt(c, 16, 16, 7, true); else Moon(c, 16, 16, 9); }
            else if (partly)
            {
                if (day) SunAt(c, 12, 11, 5.5, true); else Moon(c, 12, 11, 6.5);
                CloudAt(c, 3, 8, 0.85, Cloud);
            }
            else if (fog)
            {
                for (int i = 0; i < 4; i++)
                    c.Children.Add(new Line { X1 = 5 + (i % 2) * 3, X2 = 27 - (i % 2) * 3, Y1 = 9 + i * 5, Y2 = 9 + i * 5, Stroke = DarkCloud, StrokeThickness = 2.4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            }
            else
            {
                CloudAt(c, 0, cloudy ? 3 : 0, 1, cloudy ? Cloud : DarkCloud);
                if (rain)
                    for (int i = 0; i < 3; i++)
                        c.Children.Add(new Line { X1 = 11 + i * 5, X2 = 9 + i * 5, Y1 = 24, Y2 = 30, Stroke = Rain, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                if (snow)
                    for (int i = 0; i < 3; i++)
                    {
                        var dot = new Ellipse { Width = 3.6, Height = 3.6, Fill = Cloud };
                        Canvas.SetLeft(dot, 9 + i * 5.5);
                        Canvas.SetTop(dot, 24 + (i % 2) * 3);
                        c.Children.Add(dot);
                    }
                if (storm)
                    c.Children.Add(new Polygon { Points = new PointCollection { new Point(17, 20), new Point(12, 27), new Point(16, 27), new Point(14, 32), new Point(21, 24), new Point(17, 24), new Point(19, 20) }, Fill = Sun });
            }
            return new Viewbox { Width = size, Height = size, Child = c };
        }

        private static void SunAt(Canvas c, double x, double y, double r, bool rays)
        {
            if (rays)
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    c.Children.Add(new Line { X1 = x + Math.Cos(a) * (r + 2.2), Y1 = y + Math.Sin(a) * (r + 2.2), X2 = x + Math.Cos(a) * (r + 4.6), Y2 = y + Math.Sin(a) * (r + 4.6), Stroke = Sun, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                }
            var e = new Ellipse { Width = r * 2, Height = r * 2, Fill = Sun };
            Canvas.SetLeft(e, x - r);
            Canvas.SetTop(e, y - r);
            c.Children.Add(e);
        }

        private static void Moon(Canvas c, double x, double y, double r)
        {
            var g = new CombinedGeometry(GeometryCombineMode.Exclude, new EllipseGeometry(new Point(x, y), r, r), new EllipseGeometry(new Point(x + r * 0.55, y - r * 0.45), r * 0.85, r * 0.85));
            c.Children.Add(new System.Windows.Shapes.Path { Data = g, Fill = MoonC });
        }

        private static void CloudAt(Canvas c, double dx, double dy, double k, Brush fill)
        {
            var g = new GeometryGroup { FillRule = FillRule.Nonzero };
            g.Children.Add(new EllipseGeometry(new Point(11, 17), 6, 6));
            g.Children.Add(new EllipseGeometry(new Point(18, 13), 8, 8));
            g.Children.Add(new EllipseGeometry(new Point(25, 18), 5, 5));
            g.Children.Add(new RectangleGeometry(new Rect(10, 16, 16, 7), 3.5, 3.5));
            g.Transform = new TransformGroup { Children = { new ScaleTransform(k, k, 16, 16), new TranslateTransform(dx * k, dy) } };
            c.Children.Add(new System.Windows.Shapes.Path { Data = g, Fill = fill });
        }
    }

    internal static class WidgetTextExtensions
    {
        /// <summary>Text boxes on Weather's dark sky: white text and caret, whatever the theme.</summary>
        public static void TextElementForeground(this Border field)
        {
            field.Background = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255));
            var g = field.Child as Grid;
            if (g == null) return;
            foreach (var ch in g.Children)
            {
                var tb = ch as TextBox;
                if (tb != null) { tb.Foreground = Brushes.White; tb.CaretBrush = Brushes.White; }
                var hint = ch as TextBlock;
                if (hint != null) hint.Foreground = Brushes.White;
            }
        }
    }
}
