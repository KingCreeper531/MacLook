using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace MacLook
{
    /// <summary>
    /// What Storm Central knows about a place right now: the warnings out for it, today's severe-storm risk,
    /// the storm cells on radar around it (and which are heading for it), the air, and Storm Central's newest story.
    /// The forecast itself comes from the Weather widget's service, so the two share one download.
    /// </summary>
    internal class StormStatus
    {
        public string Place = "";
        public bool Gps, Us;
        public double Lat, Lon;
        public List<Alert> Alerts = new List<Alert>();
        /// <summary>The Storm Prediction Center's Day 1 category at the place: TSTM, MRGL, SLGT, ENH, MDT, HIGH; null for none.</summary>
        public string Risk;
        /// <summary>Storms heading for the place within the hour (Storm Central's storm tracking), soonest first.</summary>
        public List<Storm> Storms = new List<Storm>();
        /// <summary>Every storm cell on radar within StormCentralService.ScopeKm of the place.</summary>
        public List<Cell> Cells = new List<Cell>();
        public AirNow Air;
        public string StoryTitle, StoryId;
        public DateTime Fetched;
        /// <summary>Parts that couldn't be read this time ("warnings", "storm cells"...); the rest still show.</summary>
        public List<string> Missing = new List<string>();

        public class Alert { public string Event = "", Severity = ""; public DateTime? Ends; public int Rank; }

        public class Storm
        {
            public DateTime ArrivesUtc;
            public int Level;               // as Cell.Level
            public double? HailIn;
            public bool Tvs;
            public double DistanceKm, HeadingDeg, SpeedKt;
            public int Minutes(DateTime nowUtc) { return Math.Max(0, (int)Math.Round((ArrivesUtc - nowUtc).TotalMinutes)); }
        }

        /// <summary>A storm cell where the radar scope draws it: bearing and distance from the place.</summary>
        public class Cell
        {
            public double BearingDeg, DistanceKm;
            /// <summary>Storm Central's levels: 0 storm, 1 hail or weak rotation, 2 severe hail likely, 3 mesocyclone, 4 tornado vortex signature.</summary>
            public int Level;
            public double? Dbz, HailIn, HeadingDeg, SpeedKt;
        }

        public class AirNow { public int? Aqi; public double? Pm25, Pm10, Ozone, Uv; }
    }

    /// <summary>
    /// Storm Central's data for the widget. All free and keyless: warnings from the National Weather Service, the
    /// risk from the Storm Prediction Center, storm cells and storm tracking from Storm Central, air quality from
    /// Open-Meteo, stories from Storm Central. All that's sent is the place, rounded to about a kilometre (the storm
    /// cells are one nationwide list, so not even that). Each part is kept for its own time, so a refresh only asks
    /// for what's old, and a part that fails leaves the others showing.
    /// </summary>
    internal static class StormCentralService
    {
        public const string Web = "https://app.stormcentralwx.com/";
        public const string StoryPage = "https://www.stormcentralwx.com/article?id=";
        private const string StoriesUrl = "https://raw.githubusercontent.com/KingCreeper531/StormCentral/stories-data/stories.json";
        private const string OutlookUrl = "https://www.spc.noaa.gov/products/outlook/day1otlk_cat.lyr.geojson";
        /// <summary>How far out storm cells are kept: 100 miles (the scope reaches 100 mi, or 150 km in metric).</summary>
        public const double ScopeKm = 160.9344;
        private const int RefreshMinutes = 2, RetryMinutes = 1;

        public static int Version;
        private static readonly Dictionary<string, StormStatus> latest = new Dictionary<string, StormStatus>();
        private static readonly Dictionary<string, DateTime> asked = new Dictionary<string, DateTime>();
        private static readonly HashSet<string> busy = new HashSet<string>();

        /// <summary>Self-test: made-up conditions, so nothing is ever sent during a test.</summary>
        public static StormStatus Fake { get { return fake; } set { fake = value; Version++; } }
        private static StormStatus fake;

        /// <summary>Every request goes through here (url, Accept header or null); the self-test swaps in saved answers.</summary>
        internal static Func<string, string, string> Download = (url, accept) => WeatherService.Download(url, accept);

        /// <summary>The newest status for a place, refreshing in the background when it's old.</summary>
        public static StormStatus For(StormCentral.Place p)
        {
            if (p == null) return null;
            if (Fake != null) return Fake;
            if (Program.Headless) return null;
            var ci = CultureInfo.InvariantCulture;
            string key = p.Lat.ToString("0.00", ci) + "," + p.Lon.ToString("0.00", ci);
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
                    try { got = Fetch(place); } catch (Exception ex) { Program.Log("storm central: " + ex.Message); }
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

        /// <summary>A part's last good answer while it's fresh; otherwise ask again (an answer up to an hour old beats none).</summary>
        private static T Part<T>(string key, double minutes, Func<T> load) where T : class
        {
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
                // Old storm positions would mislead: those are never reused.
                return h != null && key != "cells" && (DateTime.Now - h.At).TotalMinutes < 60 ? (T)h.Value : null;
            }
        }

        internal static StormStatus Fetch(StormCentral.Place p)
        {
            var ci = CultureInfo.InvariantCulture;
            string lat = p.Lat.ToString("0.00", ci), lon = p.Lon.ToString("0.00", ci), at = lat + "," + lon;
            var s = new StormStatus { Place = p.Name ?? "", Gps = p.Gps, Lat = p.Lat, Lon = p.Lon, Us = InUs(p.Lat, p.Lon), Fetched = DateTime.Now };

            var story = Part("story", 60, () => ParseStory(Download(StoriesUrl, "application/json"), DateTime.UtcNow));
            if (story != null) { s.StoryTitle = story[0]; s.StoryId = story[1]; }

            s.Air = Part("air|" + at, 20, () => ParseAir(Download("https://air-quality-api.open-meteo.com/v1/air-quality?latitude=" + lat + "&longitude=" + lon +
                                                                      "&current=us_aqi,pm2_5,pm10,ozone,uv_index&timezone=auto", null)));
            if (s.Air == null) s.Missing.Add("air quality");
            if (!s.Us) return s;   // warnings, the risk and storm tracking cover the US

            var alerts = Part("alerts|" + at, 2, () => ParseAlerts(Download("https://api.weather.gov/alerts/active?point=" + at, "application/geo+json")));
            if (alerts != null) s.Alerts = alerts; else s.Missing.Add("warnings");

            var outlook = Part("outlook", 15, () => ParseOutlook(Download(OutlookUrl, "application/geo+json")));
            if (outlook != null) s.Risk = RiskAt(outlook, p.Lat, p.Lon); else s.Missing.Add("risk");

            // One nationwide list, shared by every place (Storm Central's CDN keeps it for two minutes).
            var cells = Part("cells", 2, () => ParseCells(Download(Web + "api/storm-cells", "application/json")));
            if (cells != null) s.Cells = Near(cells, p.Lat, p.Lon, ScopeKm); else s.Missing.Add("storm cells");

            var storms = Part("storms|" + at, 2, () => ParseStorms(Download(Web + "api/storm-eta?lat=" + lat + "&lon=" + lon, "application/json")));
            if (storms != null) s.Storms = storms; else s.Missing.Add("storm tracking");
            return s;
        }

        internal static bool InUs(double lat, double lon) { return lat >= 17 && lat <= 72 && lon >= -180 && lon <= -60; }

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
            var list = new List<StormStatus.Alert>();
            foreach (var props in Features(json).Select(f => Dict(f, "properties")).Where(x => x != null))
            {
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

        /// <summary>The outlook's areas: category and rings of lon/lat.</summary>
        internal class Area { public string Label; public List<List<double[]>> Rings = new List<List<double[]>>(); }

        internal static List<Area> ParseOutlook(string json)
        {
            var areas = new List<Area>();
            foreach (var f in Features(json))
            {
                var props = Dict(f, "properties");
                var geom = Dict(f, "geometry");
                string label = props == null ? null : Str(props, "LABEL");
                if (label == null || geom == null || Array.IndexOf(RiskOrder, label) < 0) continue;
                object coords;
                if (!geom.TryGetValue("coordinates", out coords) || !(coords is ArrayList)) continue;
                string type = Str(geom, "type");
                var polygons = type == "MultiPolygon" ? ((ArrayList)coords).Cast<object>() : type == "Polygon" ? new object[] { coords } : new object[0];
                var area = new Area { Label = label };
                foreach (var poly in polygons.OfType<ArrayList>())
                    foreach (var ring in poly.OfType<ArrayList>())
                        area.Rings.Add(ring.OfType<ArrayList>().Where(pt => pt.Count >= 2).Select(pt => new[] { Num(pt[0]), Num(pt[1]) }).ToList());
                areas.Add(area);
            }
            return areas;
        }

        /// <summary>The highest category whose area holds the point (a ring inside another takes it out again).</summary>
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

        // ---- storm cells (Storm Central's /api/storm-cells: every NEXRAD's latest scan) ----

        /// <summary>A cell as the nationwide list has it.</summary>
        internal class RawCell { public double Lat, Lon; public int Level; public double? Dbz, HailIn, HeadingDeg, SpeedKt; }

        internal static List<RawCell> ParseCells(string json)
        {
            var d = Parse(json);
            var list = new List<RawCell>();
            object arr;
            if (!d.TryGetValue("cells", out arr) || !(arr is ArrayList)) return list;
            foreach (var c in ((ArrayList)arr).OfType<Dictionary<string, object>>())
            {
                object la, lo;
                if (!c.TryGetValue("lat", out la) || !c.TryGetValue("lon", out lo) || la == null || lo == null) continue;
                var motion = Dict(c, "motion");
                double? from = motion != null && motion.ContainsKey("fromDeg") ? Num(motion["fromDeg"]) : (double?)null;
                list.Add(new RawCell
                {
                    Lat = Num(la), Lon = Num(lo),
                    Level = LevelOf(Str(c, "tvs"), Opt(c, "meso"), Opt(c, "maxHailIn"), Opt(c, "severeHailProb")),
                    Dbz = Opt(c, "maxDbz"), HailIn = Opt(c, "maxHailIn"),
                    HeadingDeg = from.HasValue ? (from.Value + 180) % 360 : (double?)null,
                    SpeedKt = motion != null && motion.ContainsKey("speedKt") ? Num(motion["speedKt"]) : (double?)null
                });
            }
            return list;
        }

        /// <summary>Storm Central's cell levels (cellSeverity there): a vortex signature, a strong mesocyclone, severe hail, a hint of either.</summary>
        internal static int LevelOf(string tvs, double? meso, double? hailIn, double? severeHailProb)
        {
            if (!string.IsNullOrEmpty(tvs)) return 4;
            if (meso.HasValue && meso.Value >= 5) return 3;
            if ((hailIn ?? 0) >= 1 || (severeHailProb ?? 0) >= 50) return 2;
            if ((severeHailProb ?? 0) >= 30 || (meso ?? 0) > 0) return 1;
            return 0;
        }

        /// <summary>The cells within `km` of the place, as bearing and distance from it, strongest first (at most 40).</summary>
        internal static List<StormStatus.Cell> Near(List<RawCell> cells, double lat, double lon, double km)
        {
            var near = new List<StormStatus.Cell>();
            foreach (var c in cells)
            {
                double dist = Km(lat, lon, c.Lat, c.Lon);
                if (dist > km) continue;
                near.Add(new StormStatus.Cell { BearingDeg = Bearing(lat, lon, c.Lat, c.Lon), DistanceKm = dist, Level = c.Level, Dbz = c.Dbz, HailIn = c.HailIn, HeadingDeg = c.HeadingDeg, SpeedKt = c.SpeedKt });
            }
            return near.OrderByDescending(c => c.Level).ThenBy(c => c.DistanceKm).Take(40).ToList();
        }

        internal static double Km(double lat1, double lon1, double lat2, double lon2)
        {
            double r = Math.PI / 180, dLat = (lat2 - lat1) * r, dLon = (lon2 - lon1) * r;
            double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(lat1 * r) * Math.Cos(lat2 * r) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            return 6371 * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        }

        /// <summary>Compass bearing from the first point to the second, degrees clockwise from north.</summary>
        internal static double Bearing(double lat1, double lon1, double lat2, double lon2)
        {
            double r = Math.PI / 180, dLon = (lon2 - lon1) * r;
            double y = Math.Sin(dLon) * Math.Cos(lat2 * r);
            double x = Math.Cos(lat1 * r) * Math.Sin(lat2 * r) - Math.Sin(lat1 * r) * Math.Cos(lat2 * r) * Math.Cos(dLon);
            return (Math.Atan2(y, x) / r + 360) % 360;
        }

        // ---- storms heading for the place (Storm Central's /api/storm-eta) ----

        internal static List<StormStatus.Storm> ParseStorms(string json)
        {
            var d = Parse(json);
            var list = new List<StormStatus.Storm>();
            object arr;
            if (!d.TryGetValue("storms", out arr) || !(arr is ArrayList)) return list;
            foreach (var s in ((ArrayList)arr).OfType<Dictionary<string, object>>())
            {
                object arrives;
                if (!s.TryGetValue("arrivesAt", out arrives) || arrives == null) continue;
                list.Add(new StormStatus.Storm
                {
                    ArrivesUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(Num(arrives)),
                    Level = (int)(Opt(s, "level") ?? 0),
                    HailIn = Opt(s, "maxHailIn"),
                    Tvs = !string.IsNullOrEmpty(Str(s, "tvs")),
                    DistanceKm = Opt(s, "distanceKm") ?? 0,
                    HeadingDeg = Opt(s, "headingDeg") ?? 0,
                    SpeedKt = Opt(s, "speedKt") ?? 0
                });
            }
            return list.OrderBy(x => x.ArrivesUtc).ToList();
        }

        // ---- air quality (Open-Meteo, as Storm Central's Air quality mode) ----

        internal static StormStatus.AirNow ParseAir(string json)
        {
            var cur = Dict(Parse(json), "current");
            if (cur == null) throw new FormatException("no current air quality");
            var a = new StormStatus.AirNow { Pm25 = Opt(cur, "pm2_5"), Pm10 = Opt(cur, "pm10"), Ozone = Opt(cur, "ozone"), Uv = Opt(cur, "uv_index") };
            var aqi = Opt(cur, "us_aqi");
            if (aqi.HasValue) a.Aqi = (int)Math.Round(aqi.Value);
            return a;
        }

        // ---- Storm Central's newest story ----

        /// <summary>The newest story from the last three days: { headline, id }, or null.</summary>
        internal static string[] ParseStory(string json, DateTime nowUtc)
        {
            object arr;
            if (!Parse(json).TryGetValue("stories", out arr) || !(arr is ArrayList)) return null;
            string[] best = null;
            DateTime bestAt = DateTime.MinValue;
            foreach (var s in ((ArrayList)arr).OfType<Dictionary<string, object>>())
            {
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

        private static Dictionary<string, object> Parse(string json) { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json); }

        private static IEnumerable<Dictionary<string, object>> Features(string json)
        {
            object feats;
            var d = Parse(json);
            return d.TryGetValue("features", out feats) && feats is ArrayList ? ((ArrayList)feats).OfType<Dictionary<string, object>>() : Enumerable.Empty<Dictionary<string, object>>();
        }

        private static Dictionary<string, object> Dict(Dictionary<string, object> d, string k) { object o; return d != null && d.TryGetValue(k, out o) ? o as Dictionary<string, object> : null; }
        private static string Str(Dictionary<string, object> d, string k) { object o; return d.TryGetValue(k, out o) ? o as string : null; }
        private static double? Opt(Dictionary<string, object> d, string k) { object o; return d.TryGetValue(k, out o) && o != null && !(o is string) ? Num(o) : (double?)null; }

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
    /// Storm Central on the desktop, with tabs like its main page: Daily (the forecast), Radar (a live radar scope:
    /// the storm cells around you, lit up as the beam sweeps past, with where they're heading), Alerts (warnings,
    /// storms on their way, today's risk) and Air. On its own it shows Alerts while a warning is out or a storm is
    /// coming, else Daily; pick a tab to keep it there. Click the card to open Storm Central.
    /// </summary>
    internal class StormCentralWidget : WidgetKind
    {
        public override string Id { get { return "stormcentral"; } }
        public override string Name { get { return "Storm Central"; } }
        public override string Description { get { return "The forecast, a live radar scope of storms around you, warnings and air quality, in tabs."; } }
        public override string Glyph { get { return ""; } }
        public override string[] Sizes { get { return new[] { "s", "m", "l" }; } }

        internal static readonly string[] Tabs = { "daily", "radar", "alerts", "air" };
        private static readonly string[] TabNames = { "Daily", "Radar", "Alerts", "Air" };
        private static readonly Brush Card = W.Gradient("#0B1220", "#05070C", 90);
        private static readonly Color Accent = Color.FromRgb(0x38, 0xBD, 0xF8);

        // The widget's data: the tab it keeps ("radar@"), then the place as the Weather widget stores it
        // ("lat,lon,C|F,name", "-" while choosing, or empty for Storm Central's). No tab = automatic.
        internal static string TabOf(WidgetSpec spec)
        {
            string d = spec.Data ?? "";
            int at = d.IndexOf('@');
            return at > 0 && Array.IndexOf(Tabs, d.Substring(0, at)) >= 0 ? d.Substring(0, at) : "";
        }

        private static string PlaceData(WidgetSpec spec)
        {
            string d = spec.Data ?? "";
            return TabOf(spec).Length > 0 ? d.Substring(d.IndexOf('@') + 1) : d;
        }

        private static StormCentral.Place PlaceOf(WidgetSpec spec) { return WeatherWidget.PlaceFor(new WidgetSpec { Kind = spec.Kind, Size = spec.Size, Data = PlaceData(spec) }); }

        /// <summary>A city typed into the widget: it becomes the place, and the tab you picked stays.</summary>
        internal static void KeepCity(WidgetSpec spec, string place) { Keep(spec, TabOf(spec), place); }

        private static void Keep(WidgetSpec spec, string tab, string place)
        {
            spec.Data = (tab.Length > 0 ? tab + "@" : "") + place;
        }

        /// <summary>Automatic: Alerts while a warning is out or a storm is under half an hour away, else Daily.</summary>
        internal static string AutoTab(StormStatus s)
        {
            if (s == null) return "daily";
            var now = DateTime.UtcNow;
            bool warned = s.Alerts.Any(a => a.Event.EndsWith("Warning"));
            bool coming = s.Storms.Any(x => x.ArrivesUtc > now.AddMinutes(-2) && x.ArrivesUtc < now.AddMinutes(30));
            return warned || coming ? "alerts" : "daily";
        }

        public override WidgetBody Build(WidgetSpec spec, bool preview)
        {
            var host = new Border();
            var body = new WidgetBody { Root = host, LightText = true, Background = Card };
            var place = PlaceOf(spec);
            DateTime placeRead = DateTime.Now;
            int located = DeviceLocation.Version;
            string shown = null;
            Action<bool> draw = null;
            Action<string> choose = tab =>
            {
                Keep(spec, tab, PlaceData(spec));
                if (!preview) Widgets.DataChanged(spec, false);
                draw(true);
            };
            draw = force =>
            {
                // Look for the place again now and then, and as soon as Windows has found (or refused) this PC's location.
                if ((DateTime.Now - placeRead).TotalMinutes > 5 || located != DeviceLocation.Version)
                {
                    place = PlaceOf(spec); placeRead = DateTime.Now; located = DeviceLocation.Version;
                }
                var s = StormCentralService.For(place);
                var f = WeatherService.For(place);
                string tab = TabOf(spec);
                if (tab.Length == 0) tab = AutoTab(s);
                // Draw again when the data or the tab changes, and each minute for the countdowns (but the radar
                // scope only when its data changes, so its sweep never jumps, or when an app comes to the front or
                // goes, so the sweep rests behind it).
                string state = (place == null ? "none" : "p") + "|" + tab + "|" + (s == null ? "-" : StormCentralService.Version.ToString(CultureInfo.InvariantCulture)) + "|" +
                               (f == null ? "-" : WeatherService.Version.ToString(CultureInfo.InvariantCulture)) + "|" +
                               (tab == "radar" ? (Widgets.AppInFront ? "rest" : "turn") : DateTime.Now.ToString("HHmm", CultureInfo.InvariantCulture));
                // Asking for a city: only draw it again when there's news about the location, never under your typing.
                if (place == null) state = "none|" + located;
                if (state == shown && !force) return;
                shown = state;
                if (place == null) { host.Background = null; host.Child = WeatherWidget.NoPlace(spec, preview, "Storm Central", city => KeepCity(spec, city)); return; }
                host.Background = Backdrop(tab, s, f);
                host.Child = Compose(spec.Size, tab, TabOf(spec).Length == 0, s, f, place, preview, choose);
            };
            draw(false);
            if (!preview) W.Press(host, () => Open(place));
            host.Tag = "widget-card";   // the whole card can still be dragged
            body.Tick = () => draw(false);
            return body;
        }

        /// <summary>The Storm Central app if it's installed, else its web app at the place, in the mode that matches.</summary>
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
            menu.Items.Add(WidgetWindow.Item("Open Storm Central", () => Open(PlaceOf(spec))));
            var show = new MenuItem { Header = "Show" };
            string current = TabOf(spec);
            var auto = WidgetWindow.Item("Automatic", () => { Keep(spec, "", PlaceData(spec)); Widgets.DataChanged(spec, true); });
            auto.IsChecked = current.Length == 0;
            show.Items.Add(auto);
            for (int i = 0; i < Tabs.Length; i++)
            {
                string t = Tabs[i];
                var mi = WidgetWindow.Item(TabNames[i], () => { Keep(spec, t, PlaceData(spec)); Widgets.DataChanged(spec, true); });
                mi.IsChecked = current == t;
                show.Items.Add(mi);
            }
            menu.Items.Add(show);
            string tab = TabOf(spec);
            if (!string.IsNullOrEmpty(PlaceData(spec)))
                menu.Items.Add(WidgetWindow.Item(StormCentral.Installed ? "Use Storm Central's Location" : "Use My Location", () => { Keep(spec, tab, ""); Widgets.DataChanged(spec, true); }));
            else menu.Items.Add(WidgetWindow.Item("Choose a City…", () => { Keep(spec, tab, "-"); Widgets.DataChanged(spec, true); }));
        }

        // ---- the card: a header with the tabs, the tab's page, and page dots on the small one ----

        private static Brush Backdrop(string tab, StormStatus s, Forecast f)
        {
            if (tab == "daily" && f != null) return WeatherWidget.Sky(f.Code, f.Day);
            if (tab == "alerts" && s != null && s.Alerts.Any(a => a.Event.EndsWith("Warning"))) return W.Gradient("#3A1114", "#0B0D14", 90);
            if (tab == "air" && s != null && s.Air != null && s.Air.Aqi.HasValue)
            {
                var c = AqiColor(s.Air.Aqi.Value);
                return new LinearGradientBrush(Color.FromArgb(255, (byte)(0x0B + c.R / 6), (byte)(0x12 + c.G / 6), (byte)(0x20 + c.B / 6)), Color.FromRgb(0x05, 0x07, 0x0C), 90);
            }
            return Card;
        }

        private static UIElement Compose(string size, string tab, bool auto, StormStatus s, Forecast f, StormCentral.Place place, bool preview, Action<string> choose)
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition());
            if (size == "s") g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            bool small = size == "s";

            var head = new DockPanel { Margin = small ? new Thickness(12, 10, 12, 0) : new Thickness(14, 11, 12, 0), LastChildFill = true };
            if (!small)
            {
                var bar = TabBar(tab, s, preview, choose);
                DockPanel.SetDock(bar, Dock.Right);
                head.Children.Add(bar);
            }
            head.Children.Add(Title(s, place, small ? 120 : 110));
            g.Children.Add(head);

            UIElement page;
            switch (tab)
            {
                case "radar": page = RadarPage(s, size, preview); break;
                case "alerts": page = AlertsPage(s, size, preview); break;
                case "air": page = AirPage(s, size); break;
                default: page = DailyPage(f, size); break;
            }
            var holder = new Border { Child = page, ClipToBounds = true };
            Grid.SetRow(holder, 1);
            g.Children.Add(holder);

            if (small)
            {
                var dots = Dots(tab, preview, choose);
                Grid.SetRow(dots, 2);
                g.Children.Add(dots);
            }
            return g;
        }

        private static FrameworkElement Title(StormStatus s, StormCentral.Place place, double max)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var logo = Logo(16);
            logo.Margin = new Thickness(0, 0, 6, 0);
            row.Children.Add(logo);
            string name = place != null && !string.IsNullOrEmpty(place.Name) ? place.Name : s != null ? s.Place : "";
            var t = W.Text(string.IsNullOrEmpty(name) ? "Storm Central" : name.Split(',')[0], 13, FontWeights.SemiBold);
            t.MaxWidth = max;
            row.Children.Add(t);
            if (place != null && place.Gps) { var gl = W.Glyph("", 9); gl.Margin = new Thickness(4, 1, 0, 0); row.Children.Add(gl); }
            return row;
        }

        /// <summary>Daily · Radar · Alerts · Air, like Storm Central's own modes; a red dot on Alerts while a warning is out.</summary>
        private static FrameworkElement TabBar(string tab, StormStatus s, bool preview, Action<string> choose)
        {
            var bar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            bool warned = s != null && s.Alerts.Any(a => a.Event.EndsWith("Warning"));
            for (int i = 0; i < Tabs.Length; i++)
            {
                string id = Tabs[i];
                bool on = id == tab;
                var label = new StackPanel { Orientation = Orientation.Horizontal };
                label.Children.Add(W.Text(TabNames[i], 11, FontWeights.SemiBold, on ? 1 : 0.62));
                if (id == "alerts" && warned)
                    label.Children.Add(new Ellipse { Width = 5, Height = 5, Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30)), Margin = new Thickness(3, 1, 0, 0), VerticalAlignment = VerticalAlignment.Top });
                var pill = new Border
                {
                    Child = label, CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 2, 7, 3), Margin = new Thickness(2, 0, 0, 0),
                    Background = on ? new SolidColorBrush(Color.FromArgb(0x3A, 255, 255, 255)) : Brushes.Transparent
                };
                if (!preview) W.Press(pill, () => choose(id));
                bar.Children.Add(pill);
            }
            return bar;
        }

        /// <summary>The small widget's page dots: tap one to turn to that page.</summary>
        private static FrameworkElement Dots(string tab, bool preview, Action<string> choose)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
            foreach (var t in Tabs)
            {
                string id = t;
                var dot = new Ellipse { Width = 6, Height = 6, Fill = Brushes.White, Opacity = id == tab ? 1 : 0.35 };
                var hit = new Border { Width = 14, Height = 14, Background = Brushes.Transparent, Child = dot };
                if (!preview) W.Press(hit, () => choose(id));
                row.Children.Add(hit);
            }
            return row;
        }

        private static UIElement Note(string text, double margin = 14)
        {
            var t = W.Text(text, 12, FontWeights.Normal, 0.7);
            t.TextWrapping = TextWrapping.Wrap;
            t.Margin = new Thickness(margin, 8, margin, 8);
            return t;
        }

        // ---- Daily ----

        private static string Deg(double t) { return Math.Round(t, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + "°"; }

        private static UIElement DailyPage(Forecast f, string size)
        {
            if (f == null) return Note("Getting the forecast…");
            if (size == "s")
            {
                var g = new Grid { Margin = new Thickness(12, 2, 12, 0) };
                var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(W.Text(Deg(f.Temp), 40, FontWeights.Light));
                left.Children.Add(W.Text(WeatherWidget.Condition(f.Code, f.Day), 12, FontWeights.SemiBold));
                left.Children.Add(W.Text("H:" + Deg(f.Hi) + "  L:" + Deg(f.Lo), 11.5, FontWeights.Medium, 0.85));
                g.Children.Add(left);
                var icon = WeatherWidget.Icon(f.Code, f.Day, 30);
                icon.HorizontalAlignment = HorizontalAlignment.Right;
                icon.VerticalAlignment = VerticalAlignment.Top;
                icon.Margin = new Thickness(0, 8, 0, 0);
                g.Children.Add(icon);
                return g;
            }
            var st = new StackPanel { Margin = new Thickness(14, 4, 14, 0) };
            var top = new Grid();
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
            top.ColumnDefinitions.Add(new ColumnDefinition());
            var now = new StackPanel();
            var tempRow = new StackPanel { Orientation = Orientation.Horizontal };
            tempRow.Children.Add(W.Text(Deg(f.Temp), 38, FontWeights.Light));
            var icon2 = WeatherWidget.Icon(f.Code, f.Day, 24);
            icon2.Margin = new Thickness(6, 4, 0, 0);
            icon2.VerticalAlignment = VerticalAlignment.Top;
            tempRow.Children.Add(icon2);
            now.Children.Add(tempRow);
            now.Children.Add(W.Text(WeatherWidget.Condition(f.Code, f.Day), 12, FontWeights.SemiBold));
            now.Children.Add(W.Text("H:" + Deg(f.Hi) + "  L:" + Deg(f.Lo) + (Math.Abs(f.Feels - f.Temp) >= 3 ? "  Feels " + Deg(f.Feels) : ""), 11, FontWeights.Medium, 0.8));
            top.Children.Add(now);
            var hours = new System.Windows.Controls.Primitives.UniformGrid { Columns = 5, Margin = new Thickness(6, 4, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            foreach (var h in f.Hours.Take(5))
            {
                var c = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                var l = W.Text(h.Text, 10.5, FontWeights.SemiBold, 0.75);
                l.HorizontalAlignment = HorizontalAlignment.Center;
                c.Children.Add(l);
                var i = WeatherWidget.Icon(h.Code, h.Day, 20);
                i.Margin = new Thickness(0, 4, 0, 4);
                c.Children.Add(i);
                var t = W.Text(Deg(h.Temp), 12.5, FontWeights.SemiBold);
                t.HorizontalAlignment = HorizontalAlignment.Center;
                c.Children.Add(t);
                hours.Children.Add(c);
            }
            Grid.SetColumn(hours, 1);
            top.Children.Add(hours);
            st.Children.Add(top);
            if (size != "l") return st;

            st.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), Margin = new Thickness(0, 12, 0, 6) });
            var days = f.Days.Take(5).ToList();
            if (days.Count == 0) return st;
            double min = days.Min(d => d.Lo), max = days.Max(d => d.Hi), span = Math.Max(1, max - min);
            foreach (var d in days)
            {
                var row = new Grid { Height = 27 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                var name = W.Text(d.Label, 12.5, FontWeights.SemiBold);
                name.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(name);
                var ic = WeatherWidget.Icon(d.Code, true, 18);
                Grid.SetColumn(ic, 1);
                row.Children.Add(ic);
                if (d.Rain >= 20)
                {
                    var rain = W.Text(d.Rain + "%", 11, FontWeights.SemiBold);
                    rain.Foreground = new SolidColorBrush(Color.FromRgb(0x8E, 0xD8, 0xFF));
                    rain.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(rain, 2);
                    row.Children.Add(rain);
                }
                var lo = W.Text(Deg(d.Lo), 12.5, FontWeights.SemiBold, 0.6);
                lo.VerticalAlignment = VerticalAlignment.Center;
                lo.HorizontalAlignment = HorizontalAlignment.Right;
                lo.Margin = new Thickness(0, 0, 8, 0);
                Grid.SetColumn(lo, 3);
                row.Children.Add(lo);
                var track = new Grid { Height = 5, VerticalAlignment = VerticalAlignment.Center };
                track.Children.Add(new Border { CornerRadius = new CornerRadius(2.5), Background = new SolidColorBrush(Color.FromArgb(50, 0, 0, 0)) });
                double a = (d.Lo - min) / span, b = (d.Hi - min) / span;
                var cols = new Grid();
                cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, a), GridUnitType.Star) });
                cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.04, b - a), GridUnitType.Star) });
                cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, 1 - b), GridUnitType.Star) });
                var fill = new Border { CornerRadius = new CornerRadius(2.5), Background = W.Gradient("#8ED8FF", "#FFD60A", 0) };
                Grid.SetColumn(fill, 1);
                cols.Children.Add(fill);
                track.Children.Add(cols);
                Grid.SetColumn(track, 4);
                row.Children.Add(track);
                var hi = W.Text(Deg(d.Hi), 12.5, FontWeights.SemiBold);
                hi.VerticalAlignment = VerticalAlignment.Center;
                hi.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(hi, 5);
                row.Children.Add(hi);
                st.Children.Add(row);
            }
            return st;
        }

        // ---- Radar: a live radar scope ----

        /// <summary>Self-test (--cpu): let the scope turn on the hidden desktop, to see what it costs.</summary>
        internal static bool AnimateInTest;

        private static bool Metric { get { return Settings.TempUnit == "c" || (Settings.TempUnit != "f" && RegionInfo.CurrentRegion.IsMetric); } }
        /// <summary>The scope's reach in the units shown: a round 100 mi, or 150 km.</summary>
        private static double ReachKm { get { return Metric ? 150 : StormCentralService.ScopeKm; } }
        private static string ReachText(int third) { return Metric ? (50 * third) + " km" : (third == 1 ? "33" : third == 2 ? "67" : "100") + " mi"; }
        internal static string Distance(double km) { return Metric ? Math.Round(km).ToString(CultureInfo.InvariantCulture) + " km" : Math.Round(km / 1.609344).ToString(CultureInfo.InvariantCulture) + " mi"; }
        private static string Compass(double deg) { string[] d = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" }; return d[(int)Math.Round(((deg % 360) + 360) % 360 / 45) % 8]; }

        private static UIElement RadarPage(StormStatus s, string size, bool preview)
        {
            if (s == null) return Note("Getting the storms around you…");
            if (!s.Us) return Note("Storm Central's storm tracking covers the United States.");
            // The beam only turns while you can see the desktop: with an app in front it rests (and costs nothing).
            bool animate = !preview && !Widgets.AppInFront && (!Program.Headless || AnimateInTest);
            if (size == "s")
            {
                var scope = Scope(s, 104, false, animate);
                scope.HorizontalAlignment = HorizontalAlignment.Center;
                scope.VerticalAlignment = VerticalAlignment.Center;
                return scope;
            }
            var lines = ScopeLines(s);
            if (size == "m")
            {
                var g = new Grid { Margin = new Thickness(12, 4, 14, 10) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(124) });
                g.ColumnDefinitions.Add(new ColumnDefinition());
                var scope = Scope(s, 116, false, animate);
                scope.VerticalAlignment = VerticalAlignment.Center;
                g.Children.Add(scope);
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                foreach (var l in lines) text.Children.Add(l);
                Grid.SetColumn(text, 1);
                g.Children.Add(text);
                return g;
            }
            var st = new StackPanel { Margin = new Thickness(16, 6, 16, 0) };
            var big = Scope(s, 214, true, animate);
            big.HorizontalAlignment = HorizontalAlignment.Center;
            st.Children.Add(big);
            var under = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var l in lines) under.Children.Add(l);
            st.Children.Add(under);
            st.Children.Add(Legend());
            return st;
        }

        /// <summary>What the scope shows, in words: how many storms, the strongest, and whether one is heading your way.</summary>
        private static List<UIElement> ScopeLines(StormStatus s)
        {
            var lines = new List<UIElement>();
            string reach = ReachText(3);
            var shown = s.Cells.Where(c => c.DistanceKm <= ReachKm).ToList();
            int n = shown.Count;
            lines.Add(W.Text(n == 0 ? "No storms within " + reach : n + (n == 1 ? " storm" : " storms") + " within " + reach, 12.5, FontWeights.SemiBold));
            if (n > 0)
            {
                var top = shown.OrderByDescending(c => c.Level).ThenBy(c => c.DistanceKm).First();
                var t = W.Text(CellText(top) + ", " + Distance(top.DistanceKm) + " " + Compass(top.BearingDeg), 11, FontWeights.Normal, 0.75);
                t.Foreground = new SolidColorBrush(LevelColor(top.Level));
                lines.Add(t);
            }
            var now = DateTime.UtcNow;
            var coming = s.Storms.FirstOrDefault(x => x.ArrivesUtc > now.AddMinutes(-2));
            lines.Add(W.Text(coming == null ? "None heading your way" : "One reaches you in " + Minutes(coming.Minutes(now)), 11, FontWeights.Normal, 0.75));
            if (s.Missing.Contains("storm cells")) lines.Add(W.Text("Couldn't load the storm cells", 11, FontWeights.Normal, 0.6));
            return lines;
        }

        internal static string CellText(StormStatus.Cell c)
        {
            switch (c.Level)
            {
                case 4: return "Tornado signature";
                case 3: return "Rotating storm";
                case 2: return c.HailIn.HasValue && c.HailIn.Value >= 1 ? "Hail to " + c.HailIn.Value.ToString("0.##", CultureInfo.InvariantCulture) + "″" : "Severe hail likely";
                case 1: return "Hail or weak rotation";
            }
            return (c.Dbz ?? 0) >= 50 ? "Strong storm" : "Storm";
        }

        /// <summary>Storm Central's colours for its cell levels (with radar greens for plain storms, which read better on the scope).</summary>
        internal static Color LevelColor(int level)
        {
            switch (level)
            {
                case 4: return Color.FromRgb(0xFF, 0x2D, 0xD4);
                case 3: return Color.FromRgb(0xFF, 0x9F, 0x0A);
                case 2: return Color.FromRgb(0xFF, 0xD6, 0x0A);
                case 1: return Color.FromRgb(0xC7, 0xE8, 0x6A);
            }
            return Color.FromRgb(0x30, 0xD1, 0x58);
        }

        private static UIElement Legend()
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            foreach (var kv in new[] { new KeyValuePair<int, string>(0, "Storm"), new KeyValuePair<int, string>(2, "Hail"), new KeyValuePair<int, string>(3, "Rotation"), new KeyValuePair<int, string>(4, "Tornado sig.") })
            {
                row.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(LevelColor(kv.Key)), Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
                var t = W.Text(kv.Value, 10.5, FontWeights.SemiBold, 0.7);
                t.Margin = new Thickness(0, 0, 11, 0);
                row.Children.Add(t);
            }
            return row;
        }

        private static readonly TimeSpan Sweep = TimeSpan.FromSeconds(4);

        /// <summary>A point on the scope: `deg` clockwise from north, `frac` of the way out.</summary>
        private static Point At(double r, double deg, double frac)
        {
            double a = deg * Math.PI / 180;
            return new Point(r + Math.Sin(a) * r * frac, r - Math.Cos(a) * r * frac);
        }

        /// <summary>
        /// The radar scope: you in the middle, rings every third of the way out to 100 mi (150 km), a beam sweeping
        /// round every 4 seconds, and each storm cell as a blip in its level's colour, flaring as the beam passes
        /// it, with a tail pointing where it's going (half an hour's travel). Animated at a modest frame rate.
        /// </summary>
        internal static FrameworkElement Scope(StormStatus s, double d, bool labels, bool animate)
        {
            double r = d / 2;
            var c = new Canvas { Width = d, Height = d };
            var accent = new SolidColorBrush(Accent);
            c.Children.Add(new Ellipse { Width = d, Height = d, Fill = new RadialGradientBrush(Color.FromRgb(0x0F, 0x2C, 0x3E), Color.FromRgb(0x04, 0x0E, 0x17)), Stroke = new SolidColorBrush(Color.FromArgb(0x90, Accent.R, Accent.G, Accent.B)), StrokeThickness = 1.2 });
            var faint = new SolidColorBrush(Color.FromArgb(0x38, Accent.R, Accent.G, Accent.B));
            for (int i = 1; i <= 2; i++)
            {
                double rr = r * i / 3;
                var ring = new Ellipse { Width = rr * 2, Height = rr * 2, Stroke = faint, StrokeThickness = 0.8 };
                Canvas.SetLeft(ring, r - rr);
                Canvas.SetTop(ring, r - rr);
                c.Children.Add(ring);
            }
            c.Children.Add(new Line { X1 = r, Y1 = 2, X2 = r, Y2 = d - 2, Stroke = faint, StrokeThickness = 0.6 });
            c.Children.Add(new Line { X1 = 2, Y1 = r, X2 = d - 2, Y2 = r, Stroke = faint, StrokeThickness = 0.6 });
            if (labels)
            {
                var north = W.Text("N", 9, FontWeights.SemiBold, 0.55);
                north.Measure(new Size(50, 50));
                Canvas.SetLeft(north, r - north.DesiredSize.Width / 2);
                Canvas.SetTop(north, 3);
                c.Children.Add(north);
                // Each ring's distance just inside it, along the east line.
                for (int i = 1; i <= 3; i++)
                {
                    var t = W.Text(ReachText(i), 8.5, FontWeights.Normal, 0.45);
                    t.Measure(new Size(100, 50));
                    Canvas.SetLeft(t, r + (r - (i == 3 ? 3 : 0)) * i / 3 - t.DesiredSize.Width - 3);
                    Canvas.SetTop(t, r + 1);
                    c.Children.Add(t);
                }
            }

            // The beam: a bright leading edge and a fading trail behind it, turning clockwise from north.
            var beam = new Canvas { Width = d, Height = d, IsHitTestVisible = false };
            const int steps = 12;
            for (int i = 0; i < steps; i++)
            {
                double a0 = -(i + 1) * 4, a1 = -i * 4;
                var fig = new PathFigure { StartPoint = new Point(r, r), IsClosed = true };
                fig.Segments.Add(new LineSegment(At(r, a0, 1), false));
                fig.Segments.Add(new ArcSegment(At(r, a1, 1), new Size(r, r), 0, false, SweepDirection.Clockwise, false));
                var wedge = new Path { Data = new PathGeometry(new[] { fig }), Fill = accent, Opacity = 0.42 * (1 - i / (double)steps) * (1 - i / (double)steps) };
                beam.Children.Add(wedge);
            }
            beam.Children.Add(new Line { X1 = r, Y1 = r, X2 = r, Y2 = 1, Stroke = new SolidColorBrush(Color.FromArgb(0xE0, 0xBF, 0xEC, 0xFF)), StrokeThickness = 1.4 });
            var spin = new RotateTransform(animate ? 0 : 40, r, r);
            beam.RenderTransform = spin;
            c.Children.Add(beam);

            // The storms.
            foreach (var cell in s.Cells.Where(x => x.DistanceKm <= ReachKm).OrderBy(x => x.Level))
            {
                double frac = Math.Min(1, cell.DistanceKm / ReachKm) * (r - 4) / r;
                var p = At(r, cell.BearingDeg, frac);
                var color = LevelColor(cell.Level);
                double size = 4.5 + cell.Level * 1.3 + ((cell.Dbz ?? 0) >= 55 ? 1 : 0);
                if (d < 150) size *= 0.8;
                var blip = new Canvas { IsHitTestVisible = false };
                if (cell.HeadingDeg.HasValue && (cell.SpeedKt ?? 0) >= 5)
                {
                    double km = cell.SpeedKt.Value * 1.852 * 0.5;                    // half an hour's travel
                    double len = Math.Min(r * 0.3, km / ReachKm * r);
                    double a = cell.HeadingDeg.Value * Math.PI / 180;
                    blip.Children.Add(new Line { X1 = p.X, Y1 = p.Y, X2 = p.X + Math.Sin(a) * len, Y2 = p.Y - Math.Cos(a) * len, Stroke = new SolidColorBrush(Color.FromArgb(0xA0, color.R, color.G, color.B)), StrokeThickness = 1.2, StrokeEndLineCap = PenLineCap.Round });
                }
                var halo = new Ellipse { Width = size * 2.4, Height = size * 2.4, Fill = new SolidColorBrush(Color.FromArgb(0x40, color.R, color.G, color.B)) };
                Canvas.SetLeft(halo, p.X - size * 1.2);
                Canvas.SetTop(halo, p.Y - size * 1.2);
                blip.Children.Add(halo);
                var core = new Ellipse { Width = size, Height = size, Fill = new SolidColorBrush(color) };
                Canvas.SetLeft(core, p.X - size / 2);
                Canvas.SetTop(core, p.Y - size / 2);
                blip.Children.Add(core);
                if (animate)
                {
                    // Bright the moment the beam reaches it, then fading back until the next pass.
                    blip.Opacity = 0.4;
                    var flare = new DoubleAnimationUsingKeyFrames { Duration = Sweep, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(Sweep.TotalMilliseconds * cell.BearingDeg / 360) };
                    flare.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                    flare.KeyFrames.Add(new LinearDoubleKeyFrame(0.4, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.6))));
                    flare.KeyFrames.Add(new LinearDoubleKeyFrame(0.4, KeyTime.FromTimeSpan(Sweep)));
                    Timeline.SetDesiredFrameRate(flare, 24);
                    blip.BeginAnimation(UIElement.OpacityProperty, flare);
                }
                else blip.Opacity = 0.95;
                c.Children.Add(blip);
            }

            // You.
            var me = new Ellipse { Width = 8, Height = 8, Fill = Brushes.White, Stroke = accent, StrokeThickness = 2 };
            Canvas.SetLeft(me, r - 4);
            Canvas.SetTop(me, r - 4);
            c.Children.Add(me);

            if (animate)
            {
                var turn = new DoubleAnimation(0, 360, new Duration(Sweep)) { RepeatBehavior = RepeatBehavior.Forever };
                Timeline.SetDesiredFrameRate(turn, 24);
                spin.BeginAnimation(RotateTransform.AngleProperty, turn);
            }
            return new Grid { Width = d, Height = d, Children = { c } };
        }

        // ---- Alerts ----

        private static UIElement AlertsPage(StormStatus s, string size, bool preview)
        {
            if (s == null) return Note("Getting warnings…");
            if (size == "s")
            {
                var foot = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 12, 4) };
                foreach (var r in Rows(s, 3, true, false)) foot.Children.Add(r);
                return foot;
            }
            var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(14, 8, 14, 10) };
            if (size == "l" && !string.IsNullOrEmpty(s.StoryTitle))
            {
                var story = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
                story.Children.Add(W.Text("STORM CENTRAL STORY", 10, FontWeights.SemiBold, 0.6));
                var title = W.Text(s.StoryTitle, 12.5, FontWeights.SemiBold);
                title.TextWrapping = TextWrapping.Wrap;
                title.MaxHeight = 34;
                story.Children.Add(title);
                string id = s.StoryId;
                if (!preview) W.Press(story, () => W.Open(StormCentralService.StoryPage + Uri.EscapeDataString(id)));
                DockPanel.SetDock(story, Dock.Bottom);
                dock.Children.Add(story);
            }
            var list = new StackPanel();
            foreach (var r in Rows(s, size == "l" ? 6 : 3, false, size == "l")) list.Children.Add(r);
            dock.Children.Add(list);
            return dock;
        }

        /// <summary>
        /// What to tell, most urgent first: the warnings out, storms on their way, today's risk, and otherwise that
        /// all is calm. `tight` (the small widget): one line each, as pills; `roomy` (the large one): which way storms move.
        /// </summary>
        private static List<UIElement> Rows(StormStatus s, int max, bool tight, bool roomy)
        {
            var rows = new List<UIElement>();
            var now = DateTime.UtcNow;
            if (!s.Us)
            {
                rows.Add(Row(Color.FromRgb(0x8E, 0x8E, 0x93), "Outside the US", tight ? null : "Warnings and storm tracking cover the United States", tight));
                return rows;
            }
            foreach (var a in s.Alerts.Take(tight ? 1 : roomy ? 3 : 2))
            {
                string more = tight && s.Alerts.Count > 1 ? "  +" + (s.Alerts.Count - 1) : "";
                rows.Add(Row(AlertColor(a.Event), a.Event + more, a.Ends.HasValue && !tight ? "until " + Region.Time(a.Ends.Value.ToLocalTime()) : null, tight));
            }
            var storm = s.Storms.FirstOrDefault(x => x.ArrivesUtc > now.AddMinutes(-2));
            if (storm != null && rows.Count < max)
                rows.Add(Row(LevelColor(storm.Tvs ? 4 : storm.Level), StormText(storm), tight ? null : "in " + Minutes(storm.Minutes(now)) + (roomy ? Moving(storm) : ""), tight, tight ? " · " + Minutes(storm.Minutes(now)) : null));
            if (s.Risk != null && rows.Count < max)
                rows.Add(Row(RiskColor(s.Risk), RiskName(s.Risk), tight ? null : "Storm Prediction Center, today", tight));
            if (rows.Count == 0)
                rows.Add(Row(Color.FromRgb(0x30, 0xD1, 0x58), "No warnings", tight ? null : "and no storms heading your way", tight));
            var missing = s.Missing.Where(m => m != "air quality" && m != "storm cells").ToArray();
            if (missing.Length > 0 && rows.Count < max && !tight)
                rows.Add(Row(Color.FromRgb(0x8E, 0x8E, 0x93), "Couldn't load", string.Join(", ", missing), false));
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
            g.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 0, 0) });
            var st = new StackPanel();
            Grid.SetColumn(st, 1);
            st.Children.Add(W.Text(title, 12.5, FontWeights.SemiBold));
            if (!string.IsNullOrEmpty(detail)) st.Children.Add(W.Text(detail, 11, FontWeights.Normal, 0.65));
            g.Children.Add(st);
            return g;
        }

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
            double speed = Metric ? s.SpeedKt * 1.852 : s.SpeedKt * 1.15078;
            return ", moving " + Compass(s.HeadingDeg) + " at " + Math.Round(speed).ToString(CultureInfo.InvariantCulture) + (Metric ? " km/h" : " mph");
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

        // ---- Air ----

        /// <summary>The EPA's AQI categories and colours.</summary>
        internal static string AqiName(int aqi)
        {
            return aqi <= 50 ? "Good" : aqi <= 100 ? "Moderate" : aqi <= 150 ? "Unhealthy for sensitive groups" : aqi <= 200 ? "Unhealthy" : aqi <= 300 ? "Very unhealthy" : "Hazardous";
        }

        internal static Color AqiColor(int aqi)
        {
            if (aqi <= 50) return Color.FromRgb(0x30, 0xD1, 0x58);
            if (aqi <= 100) return Color.FromRgb(0xFF, 0xD6, 0x0A);
            if (aqi <= 150) return Color.FromRgb(0xFF, 0x9F, 0x0A);
            if (aqi <= 200) return Color.FromRgb(0xFF, 0x45, 0x3A);
            if (aqi <= 300) return Color.FromRgb(0xBF, 0x5A, 0xF2);
            return Color.FromRgb(0xA0, 0x1E, 0x40);
        }

        private static string AqiAdvice(int aqi)
        {
            if (aqi <= 50) return "Air quality is good. A great day to be outside.";
            if (aqi <= 100) return "Fine for most people. Unusually sensitive people may want to take it easier outdoors.";
            if (aqi <= 150) return "People with heart or lung conditions, older adults and children should limit long or heavy exertion outdoors.";
            if (aqi <= 200) return "Everyone should cut back on long or heavy exertion outdoors.";
            if (aqi <= 300) return "Health alert: everyone should avoid long or heavy exertion outdoors.";
            return "Health warning: stay indoors and keep activity low.";
        }

        private static string UvName(double uv) { return uv < 3 ? "Low" : uv < 6 ? "Moderate" : uv < 8 ? "High" : uv < 11 ? "Very high" : "Extreme"; }

        private static UIElement AirPage(StormStatus s, string size)
        {
            if (s == null) return Note("Getting the air quality…");
            var air = s.Air;
            if (air == null || !air.Aqi.HasValue) return Note(s.Missing.Contains("air quality") ? "Couldn't load the air quality." : "No air quality reading here.");
            int aqi = air.Aqi.Value;
            var color = new SolidColorBrush(AqiColor(aqi));
            var big = new StackPanel();
            big.Children.Add(W.Text("AIR QUALITY", 10, FontWeights.SemiBold, 0.6));
            var n = W.Text(aqi.ToString(CultureInfo.InvariantCulture), size == "s" ? 40 : 44, FontWeights.Light);
            n.Margin = new Thickness(-1, -4, 0, -4);
            big.Children.Add(n);
            var cat = W.Text(AqiName(aqi), 12, FontWeights.SemiBold);
            cat.Foreground = color;
            cat.TextWrapping = TextWrapping.Wrap;
            big.Children.Add(cat);
            if (size == "s")
            {
                big.Margin = new Thickness(12, 0, 12, 0);
                big.VerticalAlignment = VerticalAlignment.Center;
                if (air.Uv.HasValue) big.Children.Add(W.Text("UV " + Math.Round(air.Uv.Value).ToString(CultureInfo.InvariantCulture) + " · " + UvName(air.Uv.Value), 11, FontWeights.Medium, 0.75));
                return big;
            }
            var bars = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            bars.Children.Add(Gauge("AQI (US EPA)", aqi, 300, aqi.ToString(CultureInfo.InvariantCulture), AqiColor(aqi)));
            if (air.Pm25.HasValue) bars.Children.Add(Gauge("PM2.5", air.Pm25.Value, 75, Math.Round(air.Pm25.Value, 1).ToString(CultureInfo.InvariantCulture) + " µg/m³", Color.FromRgb(0x8E, 0xD8, 0xFF)));
            if (size == "l" && air.Pm10.HasValue) bars.Children.Add(Gauge("PM10", air.Pm10.Value, 150, Math.Round(air.Pm10.Value).ToString(CultureInfo.InvariantCulture) + " µg/m³", Color.FromRgb(0x8E, 0xD8, 0xFF)));
            if (air.Ozone.HasValue) bars.Children.Add(Gauge("Ozone", air.Ozone.Value, 200, Math.Round(air.Ozone.Value).ToString(CultureInfo.InvariantCulture) + " µg/m³", Color.FromRgb(0x64, 0xD2, 0xFF)));
            if (air.Uv.HasValue) bars.Children.Add(Gauge("UV index", air.Uv.Value, 11, Math.Round(air.Uv.Value).ToString(CultureInfo.InvariantCulture) + " " + UvName(air.Uv.Value), Color.FromRgb(0xFF, 0xD6, 0x0A)));
            if (size == "m")
            {
                var g = new Grid { Margin = new Thickness(14, 6, 14, 10) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
                g.ColumnDefinitions.Add(new ColumnDefinition());
                big.VerticalAlignment = VerticalAlignment.Center;
                g.Children.Add(big);
                Grid.SetColumn(bars, 1);
                g.Children.Add(bars);
                return g;
            }
            var st = new StackPanel { Margin = new Thickness(16, 10, 16, 0) };
            st.Children.Add(big);
            var advice = W.Text(AqiAdvice(aqi), 12, FontWeights.Normal, 0.8);
            advice.TextWrapping = TextWrapping.Wrap;
            advice.Margin = new Thickness(0, 6, 0, 12);
            st.Children.Add(advice);
            st.Children.Add(bars);
            return st;
        }

        /// <summary>A labelled bar: what, how much (as text), and a fill up to `max`.</summary>
        private static UIElement Gauge(string label, double value, double max, string text, Color color)
        {
            var st = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
            var top = new DockPanel();
            var v = W.Text(text, 11, FontWeights.SemiBold, 0.9);
            DockPanel.SetDock(v, Dock.Right);
            top.Children.Add(v);
            top.Children.Add(W.Text(label, 11, FontWeights.SemiBold, 0.65));
            st.Children.Add(top);
            var track = new Grid { Height = 5, Margin = new Thickness(0, 3, 0, 0) };
            track.Children.Add(new Border { CornerRadius = new CornerRadius(2.5), Background = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)) });
            double k = Math.Max(0.02, Math.Min(1, value / max));
            var cols = new Grid();
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(k, GridUnitType.Star) });
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - k, GridUnitType.Star) });
            cols.Children.Add(new Border { CornerRadius = new CornerRadius(2.5), Background = new SolidColorBrush(color) });
            track.Children.Add(cols);
            st.Children.Add(track);
            return st;
        }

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
            c.Children.Add(new Path { Data = Geometry.Parse("M32 32 L49 18 A22 22 0 0 1 54 32 Z"), Fill = new SolidColorBrush(Color.FromArgb(0x8C, 0x38, 0xBD, 0xF8)) });
            c.Children.Add(new Path { Data = Geometry.Parse("M35 14 L26 34 h7 l-4 16 L41 28 h-7 z"), Fill = new SolidColorBrush(Color.FromRgb(0xFD, 0xE0, 0x47)) });
            return new Viewbox { Width = size, Height = size, Child = c, VerticalAlignment = VerticalAlignment.Center };
        }
    }
}
