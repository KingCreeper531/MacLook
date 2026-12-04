using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace MacLook
{
    /// <summary>
    /// What Storm Central knows about a place right now: the warnings out for it, today's severe-storm risk,
    /// storms on radar heading for it, the radar around it, and Storm Central's newest story.
    /// </summary>
    internal class StormStatus
    {
        public string Place = "";
        public bool Gps, Us;
        public double Lat, Lon;
        public List<Alert> Alerts = new List<Alert>();
        /// <summary>The Storm Prediction Center's Day 1 category at the place: TSTM, MRGL, SLGT, ENH, MDT, HIGH; null for none.</summary>
        public string Risk;
        public List<Storm> Storms = new List<Storm>();
        public string StoryTitle, StoryId;
        public BitmapSource Radar;      // the radar around the place, centred on it (frozen)
        public DateTime RadarTime;
        public DateTime Fetched;
        /// <summary>Parts that couldn't be read this time ("warnings", "radar"...); the rest still show.</summary>
        public List<string> Missing = new List<string>();

        public class Alert { public string Event = "", Severity = ""; public DateTime? Ends; public int Rank; }

        /// <summary>A storm cell on radar heading for the place within the hour (Storm Central's storm tracking).</summary>
        public class Storm
        {
            public DateTime ArrivesUtc;
            public int Level;               // 0 strong, 1 hail or weak rotation likely, 2 severe hail, 3 rotation, 4 tornado signature
            public double? HailIn;
            public bool Tvs;
            public double DistanceKm, HeadingDeg, SpeedKt;
            public int Minutes(DateTime nowUtc) { return Math.Max(0, (int)Math.Round((ArrivesUtc - nowUtc).TotalMinutes)); }
        }
    }

    /// <summary>
    /// Storm Central's data for the widget. Everything is free and needs no account: warnings from the National
    /// Weather Service, the risk from the Storm Prediction Center, storms heading your way from Storm Central's
    /// storm tracking, radar from the Iowa Environmental Mesonet, and stories from Storm Central. All that's sent
    /// is the place, rounded to about a kilometre. Each part is kept for its own time, so a refresh only asks for
    /// what's old, and a part that fails leaves the others showing.
    /// </summary>
    internal static class StormCentralService
    {
        public const string Web = "https://app.stormcentralwx.com/";
        public const string StoryPage = "https://www.stormcentralwx.com/article?id=";
        private const string StoriesUrl = "https://raw.githubusercontent.com/KingCreeper531/StormCentral/stories-data/stories.json";
        private const string OutlookUrl = "https://www.spc.noaa.gov/products/outlook/day1otlk_cat.lyr.geojson";
        private const int RefreshMinutes = 2, RetryMinutes = 1;

        public static int Version;
        private static readonly Dictionary<string, StormStatus> latest = new Dictionary<string, StormStatus>();
        private static readonly Dictionary<string, DateTime> asked = new Dictionary<string, DateTime>();
        private static readonly HashSet<string> busy = new HashSet<string>();

        /// <summary>Self-test: made-up conditions, so nothing is ever sent during a test.</summary>
        public static StormStatus Fake { get { return fake; } set { fake = value; Version++; } }
        private static StormStatus fake;

        /// <summary>Every text request goes through here (url, Accept header or null); the self-test swaps in saved answers.</summary>
        internal static Func<string, string, string> Download = (url, accept) => WeatherService.Download(url, accept);

        /// <summary>Pictures (the radar).</summary>
        internal static Func<string, byte[]> DownloadBytes = url =>
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "MacLook-StormCentral-Widget";
                return wc.DownloadData(url);
            }
        };

        /// <summary>The newest status for a place (radar sized for `size`), refreshing in the background when it's old.</summary>
        public static StormStatus For(StormCentral.Place p, string size)
        {
            if (p == null) return null;
            if (Fake != null) return Fake;
            if (Program.Headless) return null;
            var ci = CultureInfo.InvariantCulture;
            string key = p.Lat.ToString("0.00", ci) + "," + p.Lon.ToString("0.00", ci) + "|" + size;
            StormStatus s;
            latest.TryGetValue(key, out s);
            DateTime last;
            asked.TryGetValue(key, out last);
            bool stale = s == null || (DateTime.Now - s.Fetched).TotalMinutes >= RefreshMinutes;
            if (stale && !busy.Contains(key) && (DateTime.Now - last).TotalMinutes >= RetryMinutes)
            {
                busy.Add(key);
                asked[key] = DateTime.Now;
                var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                var place = new StormCentral.Place { Lat = p.Lat, Lon = p.Lon, Name = p.Name, Gps = p.Gps };
                ThreadPool.QueueUserWorkItem(x =>
                {
                    StormStatus got = null;
                    try { got = Fetch(place, size); } catch (Exception ex) { Program.Log("storm central: " + ex.Message); }
                    ui.BeginInvoke(new Action(() =>
                    {
                        busy.Remove(key);
                        if (got != null) { latest[key] = got; Version++; }
                    }));
                });
            }
            return s;
        }

        // ---- each part, kept for its own time ----

        private class Held { public object Value; public DateTime At; }
        private static readonly Dictionary<string, Held> held = new Dictionary<string, Held>();

        /// <summary>A part's last good answer while it's fresh; otherwise ask again (and keep the old one if that fails).</summary>
        private static T Part<T>(string key, double minutes, Func<T> load, out bool failed) where T : class
        {
            failed = false;
            Held h;
            lock (held) held.TryGetValue(key, out h);
            if (h != null && (DateTime.Now - h.At).TotalMinutes < minutes) return (T)h.Value;
            try
            {
                var v = load();
                lock (held) held[key] = new Held { Value = v, At = DateTime.Now };
                return v;
            }
            catch (Exception ex)
            {
                Program.Log("storm central " + key.Split('|')[0] + ": " + ex.Message);
                failed = true;
                // An answer up to an hour old beats none (an hour-old radar would mislead, so not for that).
                return h != null && !key.StartsWith("radar") && (DateTime.Now - h.At).TotalMinutes < 60 ? (T)h.Value : null;
            }
        }

        internal static StormStatus Fetch(StormCentral.Place p, string size)
        {
            var ci = CultureInfo.InvariantCulture;
            string lat = p.Lat.ToString("0.00", ci), lon = p.Lon.ToString("0.00", ci), at = lat + "," + lon;
            var s = new StormStatus { Place = p.Name ?? "", Gps = p.Gps, Lat = p.Lat, Lon = p.Lon, Us = InUs(p.Lat, p.Lon), Fetched = DateTime.Now };
            bool failed;

            var story = Part("story", 60, () => ParseStory(Download(StoriesUrl, "application/json"), DateTime.UtcNow), out failed);
            if (story != null) { s.StoryTitle = story[0]; s.StoryId = story[1]; }
            if (!s.Us) return s;   // the warnings, risk, storm tracking and radar cover the US

            var alerts = Part("alerts|" + at, 2, () => ParseAlerts(Download("https://api.weather.gov/alerts/active?point=" + at, "application/geo+json")), out failed);
            if (alerts != null) s.Alerts = alerts; else s.Missing.Add("warnings");

            var outlook = Part("outlook", 15, () => ParseOutlook(Download(OutlookUrl, "application/geo+json")), out failed);
            if (outlook != null) s.Risk = RiskAt(outlook, p.Lat, p.Lon); else s.Missing.Add("risk");

            var storms = Part("storms|" + at, 2, () => ParseStorms(Download(Web + "api/storm-eta?lat=" + lat + "&lon=" + lon, "application/json")), out failed);
            if (storms != null) s.Storms = storms; else s.Missing.Add("storm tracking");

            var px = RadarPixels(size);
            var radar = Part("radar|" + at + "|" + size, 4.5, () => DecodeRadar(DownloadBytes(RadarUrl(p.Lat, p.Lon, px.Width, px.Height))), out failed);
            if (radar != null) { s.Radar = radar; s.RadarTime = DateTime.Now; } else s.Missing.Add("radar");
            return s;
        }

        internal static bool InUs(double lat, double lon) { return lat >= 17 && lat <= 72 && lon >= -180 && lon <= -60; }

        // ---- radar: IEM's RadMap, the national mosaic with county lines and the warnings in effect ----

        /// <summary>
        /// RadMap draws its map over the whole picture, then its title bar (36 px) and logo (to about 60 px) on top.
        /// It's asked for this much taller at both ends and cut back, so the title is gone and the place stays in the
        /// very middle, where the widget puts its pin.
        /// </summary>
        internal const int Cut = 64;

        /// <summary>Pixels to ask for, about 1.5× the widget's own size so it stays sharp on scaled screens.</summary>
        internal static Int32Rect RadarPixels(string size)
        {
            var dips = RadarSize(size);
            return new Int32Rect(0, 0, (int)Math.Round(dips.Width * 1.5), (int)Math.Round(dips.Height * 1.5));
        }

        /// <summary>The radar's place in each size of widget, in DIPs.</summary>
        internal static Size RadarSize(string size)
        {
            if (size == "l") return new Size(2 * WidgetSizes.Unit + WidgetSizes.Gap, 168);
            return new Size(WidgetSizes.Unit, WidgetSizes.Unit);
        }

        /// <summary>
        /// The current radar centred on the place, about 130 km from top to bottom of what's shown. RadMap draws in
        /// plain degrees (a pixel is as many degrees across as down), so the box has the picture's exact shape and
        /// isn't widened around a different centre.
        /// </summary>
        internal static string RadarUrl(double lat, double lon, int width, int height)
        {
            var ci = CultureInfo.InvariantCulture;
            int full = height + 2 * Cut;
            double degPerPx = 1.2 / height, halfLat = degPerPx * full / 2, halfLon = degPerPx * width / 2;
            string bbox = string.Join(",", new[] { lon - halfLon, lat - halfLat, lon + halfLon, lat + halfLat }.Select(v => v.ToString("0.0000", ci)).ToArray());
            return "https://mesonet.agron.iastate.edu/GIS/radmap.php?width=" + width + "&height=" + full + "&bbox=" + bbox +
                   "&layers[]=nexrad&layers[]=uscounties&layers[]=sbw";
        }

        internal static BitmapSource DecodeRadar(byte[] png)
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = new MemoryStream(png);
            bi.EndInit();
            bi.Freeze();
            if (bi.PixelHeight <= 2 * Cut + 20) throw new InvalidDataException("radar picture too small");
            var c = new CroppedBitmap(bi, new Int32Rect(0, Cut, bi.PixelWidth, bi.PixelHeight - 2 * Cut));
            c.Freeze();
            return c;
        }

        // ---- warnings (api.weather.gov) ----

        /// <summary>How much each matters (Storm Central's own order); unlisted ones by type.</summary>
        private static readonly Dictionary<string, int> Ranks = new Dictionary<string, int>
        {
            { "Tornado Warning", 90 }, { "Tsunami Warning", 88 }, { "Extreme Wind Warning", 85 }, { "Hurricane Warning", 80 },
            { "Storm Surge Warning", 78 }, { "Flash Flood Warning", 70 }, { "Severe Thunderstorm Warning", 65 }, { "Snow Squall Warning", 60 },
            { "Blizzard Warning", 58 }, { "Tornado Watch", 55 }, { "Severe Thunderstorm Watch", 50 }, { "Dust Storm Warning", 45 },
            { "Ice Storm Warning", 44 }, { "Winter Storm Warning", 42 }, { "Extreme Heat Warning", 40 }, { "Excessive Heat Warning", 40 },
            { "Flood Warning", 38 }, { "High Wind Warning", 36 }, { "Red Flag Warning", 34 }, { "Special Weather Statement", 20 }
        };

        internal static int RankOf(string ev, string severity)
        {
            int r;
            if (!Ranks.TryGetValue(ev, out r)) r = ev.EndsWith("Warning") ? 32 : ev.EndsWith("Watch") ? 24 : ev.EndsWith("Advisory") ? 14 : 8;
            int sev;
            switch (severity) { case "Extreme": sev = 3; break; case "Severe": sev = 2; break; case "Moderate": sev = 1; break; default: sev = 0; break; }
            return r * 10 + sev;
        }

        /// <summary>The warnings, watches and advisories out for the place, most important first, one per kind.</summary>
        internal static List<StormStatus.Alert> ParseAlerts(string json)
        {
            var d = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json);
            var list = new List<StormStatus.Alert>();
            object feats;
            if (!d.TryGetValue("features", out feats) || !(feats is ArrayList)) return list;
            foreach (var f in (ArrayList)feats)
            {
                var fd = f as Dictionary<string, object>;
                object po;
                if (fd == null || !fd.TryGetValue("properties", out po)) continue;
                var props = po as Dictionary<string, object>;
                if (props == null) continue;
                string ev = Str(props, "event"), sev = Str(props, "severity") ?? "";
                if (string.IsNullOrEmpty(ev) || Str(props, "status") == "Test") continue;
                DateTime? ends = Time(Str(props, "ends")) ?? Time(Str(props, "expires"));
                if (ends.HasValue && ends.Value < DateTime.UtcNow) continue;
                var a = new StormStatus.Alert { Event = ev, Severity = sev, Ends = ends, Rank = RankOf(ev, sev) };
                var same = list.FirstOrDefault(x => x.Event == ev);
                if (same == null) list.Add(a);
                else if (a.Ends.HasValue && (!same.Ends.HasValue || a.Ends > same.Ends)) same.Ends = a.Ends;   // the latest end of that kind
            }
            return list.OrderByDescending(x => x.Rank).ToList();
        }

        // ---- today's severe-storm risk (SPC's Day 1 categorical outlook) ----

        internal static readonly string[] RiskOrder = { "TSTM", "MRGL", "SLGT", "ENH", "MDT", "HIGH" };

        /// <summary>The outlook's areas: category and polygons (rings of lon/lat).</summary>
        internal class Area { public string Label; public List<List<double[]>> Rings = new List<List<double[]>>(); }

        internal static List<Area> ParseOutlook(string json)
        {
            var d = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json);
            var areas = new List<Area>();
            object feats;
            if (!d.TryGetValue("features", out feats) || !(feats is ArrayList)) return areas;
            foreach (var f in (ArrayList)feats)
            {
                var fd = f as Dictionary<string, object>;
                if (fd == null) continue;
                object po, go;
                var props = fd.TryGetValue("properties", out po) ? po as Dictionary<string, object> : null;
                var geom = fd.TryGetValue("geometry", out go) ? go as Dictionary<string, object> : null;
                string label = props == null ? null : Str(props, "LABEL");
                if (label == null || geom == null || Array.IndexOf(RiskOrder, label) < 0) continue;
                var area = new Area { Label = label };
                object coords;
                if (!geom.TryGetValue("coordinates", out coords) || !(coords is ArrayList)) continue;
                string type = Str(geom, "type");
                var polygons = type == "MultiPolygon" ? ((ArrayList)coords).Cast<object>() : type == "Polygon" ? new object[] { coords } : new object[0];
                foreach (var poly in polygons.OfType<ArrayList>())
                    foreach (var ring in poly.OfType<ArrayList>())
                        area.Rings.Add(ring.OfType<ArrayList>().Where(pt => pt.Count >= 2).Select(pt => new[] { Num(pt[0]), Num(pt[1]) }).ToList());
                areas.Add(area);
            }
            return areas;
        }

        /// <summary>The highest category whose area holds the point (holes count: a ring inside another takes it out again).</summary>
        internal static string RiskAt(List<Area> areas, double lat, double lon)
        {
            string best = null;
            foreach (var a in areas)
            {
                int inside = a.Rings.Count(r => Inside(r, lon, lat));
                if (inside % 2 == 1 && (best == null || Array.IndexOf(RiskOrder, a.Label) > Array.IndexOf(RiskOrder, best))) best = a.Label;
            }
            return best;
        }

        private static bool Inside(List<double[]> ring, double x, double y)
        {
            bool c = false;
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
            {
                double xi = ring[i][0], yi = ring[i][1], xj = ring[j][0], yj = ring[j][1];
                if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) c = !c;
            }
            return c;
        }

        // ---- storms heading for the place (Storm Central's /api/storm-eta) ----

        internal static List<StormStatus.Storm> ParseStorms(string json)
        {
            var d = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json);
            var list = new List<StormStatus.Storm>();
            object arr;
            if (!d.TryGetValue("storms", out arr) || !(arr is ArrayList)) return list;
            foreach (var o in (ArrayList)arr)
            {
                var s = o as Dictionary<string, object>;
                if (s == null) continue;
                object arrives, hail, tvs;
                if (!s.TryGetValue("arrivesAt", out arrives)) continue;
                list.Add(new StormStatus.Storm
                {
                    ArrivesUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(Num(arrives)),
                    Level = (int)Num(s.ContainsKey("level") ? s["level"] : 0),
                    HailIn = s.TryGetValue("maxHailIn", out hail) && hail != null ? Num(hail) : (double?)null,
                    Tvs = s.TryGetValue("tvs", out tvs) && tvs is string && ((string)tvs).Length > 0,
                    DistanceKm = Num(s.ContainsKey("distanceKm") ? s["distanceKm"] : 0),
                    HeadingDeg = Num(s.ContainsKey("headingDeg") ? s["headingDeg"] : 0),
                    SpeedKt = Num(s.ContainsKey("speedKt") ? s["speedKt"] : 0)
                });
            }
            return list.OrderBy(x => x.ArrivesUtc).ToList();
        }

        // ---- Storm Central's newest story ----

        /// <summary>The newest story from the last three days: { headline, id }, or null.</summary>
        internal static string[] ParseStory(string json, DateTime nowUtc)
        {
            var d = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json);
            object arr;
            if (!d.TryGetValue("stories", out arr) || !(arr is ArrayList)) return null;
            string[] best = null;
            DateTime bestAt = DateTime.MinValue;
            foreach (var o in (ArrayList)arr)
            {
                var s = o as Dictionary<string, object>;
                if (s == null) continue;
                string title = Str(s, "headline"), id = Str(s, "id");
                var at = Time(Str(s, "published"));
                if (string.IsNullOrEmpty(title) || id == null || !System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9_-]{1,120}$") || !at.HasValue) continue;
                if ((nowUtc - at.Value).TotalDays > 3 || at.Value <= bestAt) continue;
                best = new[] { title, id };
                bestAt = at.Value;
            }
            return best;
        }

        // ---- small readers ----

        private static string Str(Dictionary<string, object> d, string k) { object o; return d.TryGetValue(k, out o) ? o as string : null; }

        private static DateTime? Time(string s)
        {
            DateTime t;
            if (string.IsNullOrEmpty(s) || !DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t)) return null;
            return DateTime.SpecifyKind(t, DateTimeKind.Utc);
        }

        internal static double Num(object o)
        {
            if (o == null) return 0;
            if (o is int) return (int)o;
            if (o is long) return (long)o;
            if (o is decimal) return (double)(decimal)o;
            if (o is double) return (double)o;
            double v;
            double.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
            return v;
        }
    }

    /// <summary>
    /// Storm Central on the desktop: live radar around your place, the warnings out for it, today's severe-storm
    /// risk, and storms on radar heading your way with when they'll arrive. Uses the place picked in Storm Central
    /// (or a city you type in); click it to open Storm Central.
    /// </summary>
    internal class StormCentralWidget : WidgetKind
    {
        public override string Id { get { return "stormcentral"; } }
        public override string Name { get { return "Storm Central"; } }
        public override string Description { get { return "Live radar, warnings, today's severe-storm risk and storms heading your way."; } }
        public override string Glyph { get { return ""; } }
        public override string[] Sizes { get { return new[] { "s", "m", "l" }; } }

        private static readonly Brush Card = W.Gradient("#0B1220", "#05070C", 90);
        private static readonly Color Accent = Color.FromRgb(0x38, 0xBD, 0xF8);

        public override WidgetBody Build(WidgetSpec spec, bool preview)
        {
            var host = new Border();
            var body = new WidgetBody { Root = host, LightText = true, Background = Card };
            var place = WeatherWidget.PlaceFor(spec);
            DateTime placeRead = DateTime.Now;
            string shown = null;
            Action draw = () =>
            {
                if ((DateTime.Now - placeRead).TotalMinutes > 5) { place = WeatherWidget.PlaceFor(spec); placeRead = DateTime.Now; }
                var s = StormCentralService.For(place, spec.Size);
                // Draw again when the data changes, and each minute (the arrival times count down).
                string state = (s == null ? (place == null ? "none" : "wait") : StormCentralService.Version.ToString(CultureInfo.InvariantCulture)) + "|" + DateTime.Now.ToString("HHmm", CultureInfo.InvariantCulture);
                if (state == shown) return;
                shown = state;
                if (s == null) { host.Child = place == null ? WeatherWidget.NoPlace(spec, preview, "Storm Central") : Waiting(place); return; }
                host.Child = spec.Size == "l" ? Large(s, preview) : spec.Size == "m" ? Medium(s) : Small(s);
            };
            draw();
            if (!preview) W.Press(host, () => Open(place));
            host.Tag = "widget-card";   // the whole card can still be dragged
            body.Tick = draw;
            return body;
        }

        /// <summary>The Storm Central app if it's installed, else its radar on the web at the place.</summary>
        private static void Open(StormCentral.Place p)
        {
            if (StormCentral.Installed) { StormCentral.Open(); return; }
            string url = StormCentralService.Web;
            if (p != null)
            {
                var ci = CultureInfo.InvariantCulture;
                url += "?mode=severe&lat=" + p.Lat.ToString("0.00", ci) + "&lon=" + p.Lon.ToString("0.00", ci) + "&name=" + Uri.EscapeDataString(p.Name ?? "");
            }
            W.Open(url);
        }

        public override void AddMenuItems(ContextMenu menu, WidgetSpec spec)
        {
            menu.Items.Add(WidgetWindow.Item("Open Storm Central", () => Open(WeatherWidget.PlaceFor(spec))));
            if (!string.IsNullOrEmpty(spec.Data))
                menu.Items.Add(WidgetWindow.Item(StormCentral.Installed ? "Use Storm Central's Location" : "Choose Another City", () => { spec.Data = ""; Widgets.DataChanged(spec, true); }));
            else menu.Items.Add(WidgetWindow.Item("Choose a City…", () => { spec.Data = "-"; Widgets.DataChanged(spec, true); }));
        }

        // ---- layouts ----

        private static UIElement Small(StormStatus s)
        {
            var g = new Grid();
            g.Children.Add(RadarView(s, true));
            g.Children.Add(Shade(true, true));
            var top = Header(s, false);
            top.Margin = new Thickness(12, 10, 12, 0);
            top.VerticalAlignment = VerticalAlignment.Top;
            g.Children.Add(top);
            var foot = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 12, 11) };
            var rows = Rows(s, 2, true);
            foreach (var r in rows) foot.Children.Add(r);
            g.Children.Add(foot);
            return g;
        }

        private static UIElement Medium(StormStatus s)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(WidgetSizes.Unit) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var radar = new Grid();
            radar.Children.Add(RadarView(s, true));
            radar.Children.Add(TimeTag(s));
            g.Children.Add(radar);
            var right = new DockPanel { Margin = new Thickness(14, 12, 14, 12), LastChildFill = false };
            Grid.SetColumn(right, 1);
            var head = Header(s, true);
            DockPanel.SetDock(head, Dock.Top);
            right.Children.Add(head);
            var list = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(list, Dock.Top);
            foreach (var r in Rows(s, 3, false)) list.Children.Add(r);
            right.Children.Add(list);
            g.Children.Add(right);
            return g;
        }

        private static UIElement Large(StormStatus s, bool preview)
        {
            var st = new DockPanel { LastChildFill = true };
            var radarSize = StormCentralService.RadarSize("l");
            var radar = new Grid { Height = radarSize.Height };
            radar.Children.Add(RadarView(s, false));
            radar.Children.Add(Shade(true, false));
            var head = Header(s, false);
            head.Margin = new Thickness(14, 12, 14, 0);
            head.VerticalAlignment = VerticalAlignment.Top;
            radar.Children.Add(head);
            radar.Children.Add(TimeTag(s));
            DockPanel.SetDock(radar, Dock.Top);
            st.Children.Add(radar);

            if (!string.IsNullOrEmpty(s.StoryTitle))
            {
                var story = new StackPanel { Margin = new Thickness(16, 0, 16, 12) };
                var label = W.Text("STORM CENTRAL STORY", 10, FontWeights.SemiBold, 0.6);
                story.Children.Add(label);
                var title = W.Text(s.StoryTitle, 12.5, FontWeights.SemiBold);
                title.TextWrapping = TextWrapping.Wrap;
                title.TextTrimming = TextTrimming.CharacterEllipsis;
                title.MaxHeight = 34;
                story.Children.Add(title);
                string id = s.StoryId;
                if (!preview) W.Press(story, () => W.Open(StormCentralService.StoryPage + Uri.EscapeDataString(id)));
                DockPanel.SetDock(story, Dock.Bottom);
                st.Children.Add(story);
            }
            var list = new StackPanel { Margin = new Thickness(16, 10, 16, 6) };
            foreach (var r in Rows(s, string.IsNullOrEmpty(s.StoryTitle) ? 4 : 3, false, true)) list.Children.Add(r);
            st.Children.Add(list);
            return st;
        }

        /// <summary>The logo, "Storm Central" (in the roomy sizes) and the place.</summary>
        private static FrameworkElement Header(StormStatus s, bool withName)
        {
            var sp = new StackPanel();
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var logo = Logo(16);
            logo.Margin = new Thickness(0, 0, 6, 0);
            row.Children.Add(logo);
            var place = W.Text(string.IsNullOrEmpty(s.Place) ? "Storm Central" : s.Place.Split(',')[0], 13, FontWeights.SemiBold);
            place.MaxWidth = withName ? 150 : 140;
            row.Children.Add(place);
            if (s.Gps) { var g = W.Glyph("", 9); g.Margin = new Thickness(4, 1, 0, 0); row.Children.Add(g); }
            sp.Children.Add(row);
            if (withName) { var n = W.Text("Storm Central", 10.5, FontWeights.SemiBold, 0.55); n.Margin = new Thickness(22, -1, 0, 0); sp.Children.Add(n); }
            return sp;
        }

        /// <summary>
        /// What to tell, most urgent first: the warnings out, storms on their way, today's risk, and otherwise that
        /// all is calm. `tight` (the small widget): one line each, as pills; `roomy` (the large one): which way storms move.
        /// </summary>
        private static List<UIElement> Rows(StormStatus s, int max, bool tight, bool roomy = false)
        {
            var rows = new List<UIElement>();
            var now = DateTime.UtcNow;
            if (!s.Us)
            {
                rows.Add(Row(Color.FromRgb(0x8E, 0x8E, 0x93), "Outside the US", tight ? null : "Radar and warnings cover the United States", tight));
                return rows;
            }
            var alerts = s.Alerts.Take(tight ? 1 : 3).ToList();
            foreach (var a in alerts)
            {
                string more = tight && s.Alerts.Count > 1 ? "  +" + (s.Alerts.Count - 1) : "";
                rows.Add(Row(AlertColor(a.Event), a.Event + more, a.Ends.HasValue && !tight ? "until " + Region.Time(a.Ends.Value.ToLocalTime()) : null, tight));
            }
            var storm = s.Storms.FirstOrDefault(x => x.ArrivesUtc > now.AddMinutes(-2));
            if (storm != null && rows.Count < max)
                rows.Add(Row(StormColor(storm), StormText(storm), tight ? null : "in " + Minutes(storm.Minutes(now)) + (roomy ? Moving(storm) : ""), tight, tight ? " · " + Minutes(storm.Minutes(now)) : null));
            if (s.Risk != null && rows.Count < max)
                rows.Add(Row(RiskColor(s.Risk), RiskName(s.Risk), tight ? null : "Storm Prediction Center, today", tight));
            if (rows.Count == 0)
                rows.Add(Row(Color.FromRgb(0x30, 0xD1, 0x58), "No warnings", tight ? null : "and no storms heading your way", tight));
            if (s.Missing.Count > 0 && rows.Count < max && !tight)
                rows.Add(Row(Color.FromRgb(0x8E, 0x8E, 0x93), "Couldn't load", string.Join(", ", s.Missing.ToArray()), false));
            return rows.Take(max).ToList();
        }

        private static UIElement Row(Color color, string title, string detail, bool tight, string suffix = null)
        {
            if (tight)
            {
                // A pill in the warning's colour (dark text on light colours like a watch's yellow).
                var t = W.Text(title + (suffix ?? ""), 11.5, FontWeights.SemiBold);
                t.Foreground = Light(color) ? new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E)) : Brushes.White;
                t.MaxWidth = 140;
                return new Border { Background = new SolidColorBrush(color), CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 2, 8, 3), Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Child = t };
            }
            var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(13) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var dot = new Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 0, 0) };
            g.Children.Add(dot);
            var st = new StackPanel();
            Grid.SetColumn(st, 1);
            st.Children.Add(W.Text(title, 12.5, FontWeights.SemiBold));
            if (!string.IsNullOrEmpty(detail)) st.Children.Add(W.Text(detail, 11, FontWeights.Normal, 0.65));
            g.Children.Add(st);
            return g;
        }

        /// <summary>The radar, filling its space, with a pin on the place at the centre (or a quiet placeholder).</summary>
        private static UIElement RadarView(StormStatus s, bool square)
        {
            var g = new Grid { ClipToBounds = true, Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2E, 0x35)) };
            if (s.Radar != null)
            {
                var img = new Image { Source = s.Radar, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                g.Children.Add(img);
            }
            else
            {
                var note = W.Text(s.Us ? "Radar unavailable" : "", 11, FontWeights.SemiBold, 0.6);
                note.HorizontalAlignment = HorizontalAlignment.Center;
                note.VerticalAlignment = VerticalAlignment.Center;
                g.Children.Add(note);
            }
            if (s.Us)
            {
                var pin = new Grid { Width = 14, Height = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
                pin.Children.Add(new Ellipse { Fill = new SolidColorBrush(Accent), Stroke = Brushes.White, StrokeThickness = 2.5 });
                pin.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 6, ShadowDepth = 0, Opacity = 0.7 };
                g.Children.Add(pin);
            }
            return g;
        }

        /// <summary>Darkens the radar under the text (top for the place, bottom for the status).</summary>
        private static UIElement Shade(bool top, bool bottom)
        {
            var g = new Grid { IsHitTestVisible = false };
            if (top) g.Children.Add(new Border { Height = 46, VerticalAlignment = VerticalAlignment.Top, Background = W.Gradient("#B0000000", "#00000000", 90) });
            if (bottom) g.Children.Add(new Border { Height = 82, VerticalAlignment = VerticalAlignment.Bottom, Background = W.Gradient("#00000000", "#C8000000", 90) });
            return g;
        }

        private static UIElement TimeTag(StormStatus s)
        {
            if (s.Radar == null) return new Grid();
            var t = W.Text("Radar " + Region.Time(s.RadarTime), 10, FontWeights.SemiBold, 0.9);
            return new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), CornerRadius = new CornerRadius(6), Padding = new Thickness(6, 1, 6, 2),
                Margin = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Child = t, IsHitTestVisible = false
            };
        }

        private static UIElement Waiting(StormCentral.Place p)
        {
            var st = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var logo = Logo(16);
            logo.Margin = new Thickness(0, 0, 6, 0);
            row.Children.Add(logo);
            row.Children.Add(W.Text((p.Name ?? "").Split(',')[0], 14, FontWeights.SemiBold));
            st.Children.Add(row);
            var t = W.Text("Getting radar and warnings…", 12, FontWeights.Normal, 0.75);
            t.Margin = new Thickness(0, 6, 0, 0);
            st.Children.Add(t);
            return st;
        }

        // ---- words and colours ----

        internal static string Minutes(int m) { return m <= 1 ? "a minute" : m < 60 ? m + " min" : "about an hour"; }

        internal static string StormText(StormStatus.Storm s)
        {
            if (s.Tvs || s.Level >= 4) return "Possible tornado";
            if (s.Level == 3) return "Rotating storm";
            if (s.HailIn.HasValue && s.HailIn.Value >= 0.75) return "Hail to " + s.HailIn.Value.ToString("0.##", CultureInfo.InvariantCulture) + "″";
            return s.Level >= 1 ? "Severe storm" : "Strong storm";
        }

        private static string Moving(StormStatus.Storm s)
        {
            if (s.SpeedKt < 1) return "";
            string[] dirs = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
            string to = dirs[(int)Math.Round(((s.HeadingDeg % 360) + 360) % 360 / 45) % 8];
            // Metric with °C (chosen in Settings, or the region's own when it's left on automatic).
            bool metric = Settings.TempUnit == "c" || (Settings.TempUnit != "f" && RegionInfo.CurrentRegion.IsMetric);
            double speed = metric ? s.SpeedKt * 1.852 : s.SpeedKt * 1.15078;
            return ", moving " + to + " at " + Math.Round(speed).ToString(CultureInfo.InvariantCulture) + (metric ? " km/h" : " mph");
        }

        internal static string RiskName(string cat)
        {
            switch (cat)
            {
                case "TSTM": return "Thunderstorms possible";
                case "MRGL": return "Marginal risk (1 of 5)";
                case "SLGT": return "Slight risk (2 of 5)";
                case "ENH": return "Enhanced risk (3 of 5)";
                case "MDT": return "Moderate risk (4 of 5)";
                case "HIGH": return "High risk (5 of 5)";
            }
            return cat;
        }

        /// <summary>SPC's own colours for its categories.</summary>
        private static Color RiskColor(string cat)
        {
            switch (cat)
            {
                case "MRGL": return Color.FromRgb(0x7F, 0xC5, 0x7F);
                case "SLGT": return Color.FromRgb(0xF6, 0xF6, 0x7F);
                case "ENH": return Color.FromRgb(0xE6, 0xC2, 0x7F);
                case "MDT": return Color.FromRgb(0xE6, 0x7F, 0x7F);
                case "HIGH": return Color.FromRgb(0xFF, 0x7F, 0xFF);
            }
            return Color.FromRgb(0xC0, 0xE8, 0xC0);
        }

        private static Color StormColor(StormStatus.Storm s)
        {
            if (s.Tvs || s.Level >= 4) return Color.FromRgb(0xFF, 0x3B, 0x30);
            if (s.Level == 3) return Color.FromRgb(0xFF, 0x95, 0x00);
            if (s.Level >= 1) return Color.FromRgb(0xFF, 0xCC, 0x00);
            return Color.FromRgb(0x64, 0xD2, 0xFF);
        }

        /// <summary>The National Weather Service's colours for the common ones (as on Storm Central's map); others by type.</summary>
        private static readonly Dictionary<string, string> NwsColors = new Dictionary<string, string>
        {
            { "Tornado Warning", "#FF0000" }, { "Extreme Wind Warning", "#FF8C00" }, { "Severe Thunderstorm Warning", "#FFA500" },
            { "Flash Flood Warning", "#8B0000" }, { "Hurricane Warning", "#DC143C" }, { "Blizzard Warning", "#FF4500" },
            { "Snow Squall Warning", "#C71585" }, { "Ice Storm Warning", "#8B008B" }, { "Winter Storm Warning", "#FF69B4" },
            { "Flood Warning", "#00FF00" }, { "Extreme Heat Warning", "#C71585" }, { "Excessive Heat Warning", "#C71585" },
            { "Tornado Watch", "#FFFF00" }, { "Severe Thunderstorm Watch", "#DB7093" }, { "Winter Weather Advisory", "#7B68EE" },
            { "Heat Advisory", "#FF7F50" }, { "Dense Fog Advisory", "#708090" }, { "Wind Advisory", "#D2B48C" },
            { "Special Weather Statement", "#FFE4B5" }, { "Red Flag Warning", "#FF1493" }, { "High Wind Warning", "#DAA520" },
            { "Flood Watch", "#2E8B57" }, { "Winter Storm Watch", "#4682B4" }, { "Flood Advisory", "#00FF7F" }
        };

        internal static Color AlertColor(string ev)
        {
            string hex;
            if (!NwsColors.TryGetValue(ev, out hex)) hex = ev.EndsWith("Warning") ? "#FF3B30" : ev.EndsWith("Watch") ? "#FFD60A" : ev.EndsWith("Advisory") ? "#8E8EF0" : "#A0A4AB";
            return (Color)ColorConverter.ConvertFromString(hex);
        }

        private static bool Light(Color c) { return 0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 160; }

        /// <summary>Storm Central's icon: a radar sweep and a lightning bolt on black.</summary>
        internal static FrameworkElement Logo(double size)
        {
            var c = new Canvas { Width = 64, Height = 64 };
            c.Children.Add(new Rectangle { Width = 64, Height = 64, RadiusX = 14, RadiusY = 14, Fill = Brushes.Black });
            var glow = new RadialGradientBrush(Color.FromArgb(0x5A, 0x38, 0xBD, 0xF8), Color.FromArgb(0x5A, 0x0B, 0x12, 0x20));
            var disc = new Ellipse { Width = 44, Height = 44, Fill = glow, Stroke = new SolidColorBrush(Color.FromArgb(0x80, 0x38, 0xBD, 0xF8)), StrokeThickness = 1.5 };
            Canvas.SetLeft(disc, 10); Canvas.SetTop(disc, 10);
            c.Children.Add(disc);
            var ring = new Ellipse { Width = 28, Height = 28, Stroke = new SolidColorBrush(Color.FromArgb(0x5A, 0x38, 0xBD, 0xF8)), StrokeThickness = 1.5 };
            Canvas.SetLeft(ring, 18); Canvas.SetTop(ring, 18);
            c.Children.Add(ring);
            c.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M32 32 L49 18 A22 22 0 0 1 54 32 Z"), Fill = new SolidColorBrush(Color.FromArgb(0x8C, 0x38, 0xBD, 0xF8)) });
            c.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse("M35 14 L26 34 h7 l-4 16 L41 28 h-7 z"), Fill = new SolidColorBrush(Color.FromRgb(0xFD, 0xE0, 0x47)) });
            return new Viewbox { Width = size, Height = size, Child = c, VerticalAlignment = VerticalAlignment.Center };
        }
    }
}
