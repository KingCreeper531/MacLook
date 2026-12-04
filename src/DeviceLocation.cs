using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Web.Script.Serialization;
using Windows.Devices.Geolocation;

namespace MacLook
{
    /// <summary>
    /// Where this PC is, from Windows' own location service (Wi-Fi and, on some PCs, GPS), for the weather widgets
    /// when Storm Central isn't there to say. Only works with location turned on in Windows (Settings → Privacy &amp;
    /// security → Location, "Let desktop apps access your location"); otherwise the widgets ask for a city.
    /// The place's name comes from BigDataCloud's free reverse geocoder, sent the place rounded to about a kilometre,
    /// like every other weather request. Looked up again every half hour, or a couple of minutes after a failure.
    /// </summary>
    internal static class DeviceLocation
    {
        /// <summary>Self-test: this place, and nothing is asked of Windows or sent anywhere.</summary>
        internal static StormCentral.Place Fake;

        private static StormCentral.Place found;
        private static DateTime askedAt = DateTime.MinValue;
        private static volatile bool busy;
        private const int RefreshMinutes = 30, RetryMinutes = 2;

        /// <summary>Windows said no: location is off for this PC or for desktop apps.</summary>
        public static bool TurnedOff { get { return off; } private set { if (off != value) { off = value; version++; } } }
        private static volatile bool off;

        /// <summary>Goes up whenever the place or TurnedOff changes, so a widget knows to look again.</summary>
        public static int Version { get { return version; } }
        private static volatile int version;

        /// <summary>Still finding the place for the first time.</summary>
        public static bool Looking { get { return busy && found == null; } }

        /// <summary>The place, if it's known yet; asks Windows in the background when it's old. Call on the UI thread.</summary>
        public static StormCentral.Place Current()
        {
            if (Fake != null) return Fake;
            if (Program.Headless) return null;
            double wait = found == null ? RetryMinutes : RefreshMinutes;
            if (!busy && (DateTime.Now - askedAt).TotalMinutes >= wait)
            {
                busy = true;
                askedAt = DateTime.Now;
                ThreadPool.QueueUserWorkItem(x => { try { Look(); } finally { busy = false; } });
            }
            return found;
        }

        private static void Look()
        {
            BasicGeoposition at;
            try
            {
                var g = new Geolocator { DesiredAccuracy = PositionAccuracy.Default };
                if (g.LocationStatus == PositionStatus.Disabled) { TurnedOff = true; return; }
                var pos = Wait(g.GetGeopositionAsync(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(20)));
                at = pos.Coordinate.Point.Position;
                TurnedOff = false;
            }
            catch (UnauthorizedAccessException) { TurnedOff = true; return; }
            catch (Exception ex) { Program.Log("location: " + ex.Message); return; }

            double lat = Math.Round(at.Latitude, 2), lon = Math.Round(at.Longitude, 2);
            var old = found;
            // Still in the same spot: keep the name we have, and send nothing.
            if (old != null && Math.Abs(old.Lat - lat) < 0.02 && Math.Abs(old.Lon - lon) < 0.02) return;
            string name = null, country = null;
            try { Name(WeatherService.Download(NameUrl(lat, lon), "application/json"), out name, out country); }
            catch (Exception ex) { Program.Log("location name: " + ex.Message); }
            bool metric = country != null ? country != "US" && country != "LR" && country != "MM" : RegionInfo.CurrentRegion.IsMetric;
            found = new StormCentral.Place { Lat = lat, Lon = lon, Name = string.IsNullOrEmpty(name) ? "My Location" : name, Gps = true, Celsius = metric, Kmh = metric };
            version++;
        }

        internal static string NameUrl(double lat, double lon)
        {
            var ci = CultureInfo.InvariantCulture;
            return "https://api.bigdatacloud.net/data/reverse-geocode-client?latitude=" + lat.ToString("0.00", ci) + "&longitude=" + lon.ToString("0.00", ci) + "&localityLanguage=en";
        }

        /// <summary>"Town, State" (or "Town, Country") and the country code from the reverse geocoder's answer.</summary>
        internal static void Name(string json, out string name, out string country)
        {
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            Func<string, string> get = k => { object o; return d.TryGetValue(k, out o) ? (o as string ?? "").Trim() : ""; };
            string town = get("city");
            if (town.Length == 0) town = get("locality");
            string area = get("principalSubdivision");
            if (area.Length == 0) area = get("countryName");
            country = get("countryCode");
            if (country.Length == 0) country = null;
            name = town.Length == 0 ? (area.Length == 0 ? null : area) : area.Length == 0 || area == town ? town : town + ", " + area;
        }

        private static T Wait<T>(Windows.Foundation.IAsyncOperation<T> op)
        {
            using (var done = new ManualResetEvent(false))
            {
                op.Completed = (o, s) => done.Set();
                if (!done.WaitOne(30000)) { try { op.Cancel(); } catch { } throw new TimeoutException("no location in 30 s"); }
                return op.GetResults();   // Windows' own error if it failed (access denied when location is off)
            }
        }
    }
}
