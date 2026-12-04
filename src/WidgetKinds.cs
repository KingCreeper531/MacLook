using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace MacLook
{
    /// <summary>An analog clock (small), or four cities around the world (medium), like macOS's Clock widget.</summary>
    internal class ClockWidget : WidgetKind
    {
        public override string Id { get { return "clock"; } }
        public override string Name { get { return "Clock"; } }
        public override string Description { get { return "The time here, or in cities around the world."; } }
        public override string Glyph { get { return ""; } }

        // Cities to choose from, with their Windows time zones. Data for a small clock: "analog" or "digital",
        // then a city (",Tokyo"); for the world clock: up to three cities ("Tokyo,London,Sydney"), or empty for
        // three picked automatically in other time zones.
        internal static readonly string[][] Cities =
        {
            new[] { "Honolulu", "Hawaiian Standard Time" }, new[] { "Anchorage", "Alaskan Standard Time" },
            new[] { "Los Angeles", "Pacific Standard Time" }, new[] { "Denver", "Mountain Standard Time" },
            new[] { "Chicago", "Central Standard Time" }, new[] { "Mexico City", "Central Standard Time (Mexico)" },
            new[] { "New York", "Eastern Standard Time" }, new[] { "Toronto", "Eastern Standard Time" },
            new[] { "São Paulo", "E. South America Standard Time" }, new[] { "London", "GMT Standard Time" },
            new[] { "Paris", "Romance Standard Time" }, new[] { "Berlin", "W. Europe Standard Time" },
            new[] { "Prague", "Central Europe Standard Time" }, new[] { "Cairo", "Egypt Standard Time" },
            new[] { "Johannesburg", "South Africa Standard Time" }, new[] { "Moscow", "Russian Standard Time" },
            new[] { "Dubai", "Arabian Standard Time" }, new[] { "Mumbai", "India Standard Time" },
            new[] { "Bangkok", "SE Asia Standard Time" }, new[] { "Singapore", "Singapore Standard Time" },
            new[] { "Beijing", "China Standard Time" }, new[] { "Seoul", "Korea Standard Time" },
            new[] { "Tokyo", "Tokyo Standard Time" }, new[] { "Sydney", "AUS Eastern Standard Time" },
            new[] { "Auckland", "New Zealand Standard Time" }
        };
        private static readonly string[] AutoPicks = { "New York", "London", "Tokyo", "Los Angeles", "Sydney", "Paris" };

        public override string DefaultData { get { return ""; } }

        private static TimeZoneInfo Zone(string city)
        {
            var c = Cities.FirstOrDefault(x => x[0] == city);
            if (c == null) return null;
            try { return TimeZoneInfo.FindSystemTimeZoneById(c[1]); } catch { return null; }
        }

        private static bool Digital(WidgetSpec spec) { return (spec.Data ?? "").StartsWith("digital"); }
        private static string SmallCity(WidgetSpec spec) { var p = (spec.Data ?? "").Split(','); return p.Length > 1 && p[1].Length > 0 ? p[1] : null; }
        private static List<string> WorldCities(WidgetSpec spec)
        {
            return (spec.Data ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0 && Zone(x) != null).Take(3).ToList();
        }

        public override WidgetBody Build(WidgetSpec spec, bool preview)
        {
            if (spec.Size == "m") return World(WorldCities(spec));
            string city = SmallCity(spec);
            var zone = city == null ? null : Zone(city);
            Func<DateTime> now = () => zone == null ? DateTime.Now : TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
            if (Digital(spec)) return DigitalFace(city, now);
            var face = new Face(132, true);
            var g = new Grid();
            face.Root.HorizontalAlignment = HorizontalAlignment.Center;
            face.Root.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(face.Root);
            if (city != null)
            {
                face.Root.VerticalAlignment = VerticalAlignment.Top;
                face.Root.Margin = new Thickness(0, 6, 0, 0);
                face.Root.Width = face.Root.Height = 132;
                var label = W.Text(city, 11.5, FontWeights.SemiBold, 0.9);
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.VerticalAlignment = VerticalAlignment.Bottom;
                label.Margin = new Thickness(0, 0, 0, 4);
                g.Children.Add(label);
                face.Root.LayoutTransform = new ScaleTransform(0.86, 0.86);
            }
            face.Set(now());
            return new WidgetBody { Root = g, Tick = () => face.Set(now()) };
        }

        /// <summary>A big digital time ("14:05", or "2:05" with "PM"), by the 12/24-hour setting.</summary>
        private static WidgetBody DigitalFace(string city, Func<DateTime> now)
        {
            var st = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            var top = W.Text("", 13, FontWeights.SemiBold);
            top.SetResourceReference(TextBlock.ForegroundProperty, "Red");
            top.HorizontalAlignment = HorizontalAlignment.Center;
            st.Children.Add(top);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            var time = W.Text("", 46, FontWeights.Light);
            var ampm = W.Text("", 15, FontWeights.SemiBold, 0.7);
            ampm.VerticalAlignment = VerticalAlignment.Bottom;
            ampm.Margin = new Thickness(4, 0, 0, 10);
            row.Children.Add(time);
            row.Children.Add(ampm);
            st.Children.Add(row);
            var date = W.Text("", 12, FontWeights.Normal, 0.6);
            date.HorizontalAlignment = HorizontalAlignment.Center;
            st.Children.Add(date);
            Action set = () =>
            {
                var t = now();
                var ci = CultureInfo.InvariantCulture;
                top.Text = (city ?? t.ToString("dddd", ci)).ToUpperInvariant();
                time.Text = t.ToString(Settings.Clock24h ? "HH:mm" : "h:mm", ci);
                ampm.Text = Settings.Clock24h ? "" : t.ToString("tt", ci);
                date.Text = city != null ? t.ToString("ddd", ci) + ", " + Region.MonthDay(t, true, ci) + Offset(t) : Region.MonthDay(t, false, ci);
            };
            set();
            return new WidgetBody { Root = st, Tick = set };
        }

        private static string Offset(DateTime there)
        {
            double hrs = Math.Round((there - DateTime.Now).TotalMinutes / 15) * 15 / 60.0;
            return Math.Abs(hrs) < 0.01 ? "" : " · " + (hrs > 0 ? "+" : "") + hrs.ToString("0.##", CultureInfo.InvariantCulture) + "H";
        }

        private static WidgetBody World(List<string> chosen)
        {
            var here = TimeZoneInfo.Local;
            var zones = new List<KeyValuePair<string, TimeZoneInfo>> { new KeyValuePair<string, TimeZoneInfo>(LocalName(), here) };
            var now = DateTime.UtcNow;
            foreach (var city in chosen.Count > 0 ? chosen : AutoPicks.ToList())
            {
                if (zones.Count == 4) break;
                var z = Zone(city);
                if (z == null) continue;
                // Picked automatically: only cities in other time zones. Chosen ones always show.
                if (chosen.Count == 0 && zones.Any(x => x.Value.GetUtcOffset(now) == z.GetUtcOffset(now))) continue;
                zones.Add(new KeyValuePair<string, TimeZoneInfo>(city, z));
            }
            var grid = new UniformGrid { Columns = Math.Max(2, zones.Count), Margin = new Thickness(10, 12, 10, 10) };
            var faces = new List<Action>();
            foreach (var z in zones)
            {
                var zone = z.Value;
                var st = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                var face = new Face(66, false);
                face.Root.HorizontalAlignment = HorizontalAlignment.Center;
                st.Children.Add(face.Root);
                var name = W.Text(z.Key, 12, FontWeights.SemiBold);
                name.HorizontalAlignment = HorizontalAlignment.Center;
                name.Margin = new Thickness(0, 8, 0, 0);
                st.Children.Add(name);
                var when = W.Text("", 10.5, FontWeights.Normal, 0.6);
                when.HorizontalAlignment = HorizontalAlignment.Center;
                st.Children.Add(when);
                Action set = () =>
                {
                    var t = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
                    face.Set(t);
                    int dayDiff = (t.Date - DateTime.Now.Date).Days;
                    double hrs = (zone.GetUtcOffset(DateTime.UtcNow) - TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow)).TotalHours;
                    string day = dayDiff == 0 ? "Today" : dayDiff > 0 ? "Tomorrow" : "Yesterday";
                    when.Text = Math.Abs(hrs) < 0.01 ? "Today" : day + " " + (hrs > 0 ? "+" : "") + hrs.ToString("0.#", CultureInfo.InvariantCulture) + "H";
                };
                set();
                faces.Add(set);
                grid.Children.Add(st);
            }
            return new WidgetBody { Root = grid, Tick = () => { foreach (var f in faces) f(); } };
        }

        public override void AddMenuItems(ContextMenu menu, WidgetSpec spec)
        {
            if (spec.Size == "s")
            {
                string city = SmallCity(spec);
                var analog = WidgetWindow.Item("Analog", () => { spec.Data = "analog" + (city != null ? "," + city : ""); Widgets.DataChanged(spec, true); });
                analog.IsChecked = !Digital(spec);
                var digital = WidgetWindow.Item("Digital", () => { spec.Data = "digital" + (city != null ? "," + city : ""); Widgets.DataChanged(spec, true); });
                digital.IsChecked = Digital(spec);
                menu.Items.Add(analog);
                menu.Items.Add(digital);
                var where = new MenuItem { Header = "City" };
                var here = WidgetWindow.Item("Here (" + LocalName() + ")", () => { spec.Data = Digital(spec) ? "digital" : "analog"; Widgets.DataChanged(spec, true); });
                here.IsChecked = city == null;
                where.Items.Add(here);
                foreach (var c in Cities)
                {
                    string name = c[0];
                    var mi = WidgetWindow.Item(name, () => { spec.Data = (Digital(spec) ? "digital" : "analog") + "," + name; Widgets.DataChanged(spec, true); });
                    mi.IsChecked = city == name;
                    where.Items.Add(mi);
                }
                menu.Items.Add(where);
            }
            else
            {
                // Up to three cities next to yours; choosing a fourth replaces the last one.
                var chosen = WorldCities(spec);
                var parent = new MenuItem { Header = "Cities" };
                var auto = WidgetWindow.Item("Automatic", () => { spec.Data = ""; Widgets.DataChanged(spec, true); });
                auto.IsChecked = chosen.Count == 0;
                parent.Items.Add(auto);
                foreach (var c in Cities)
                {
                    string name = c[0];
                    var mi = WidgetWindow.Item(name, () =>
                    {
                        var list = WorldCities(spec);
                        if (list.Contains(name)) list.Remove(name);
                        else { if (list.Count == 3) list.RemoveAt(2); list.Add(name); }
                        spec.Data = string.Join(",", list.ToArray());
                        Widgets.DataChanged(spec, true);
                    });
                    mi.IsChecked = chosen.Contains(name);
                    parent.Items.Add(mi);
                }
                menu.Items.Add(parent);
            }
        }

        /// <summary>Your city if Windows names one in the time zone ("(UTC-06:00) Central Time (US & Canada)" → "Central").</summary>
        private static string LocalName()
        {
            string n = TimeZoneInfo.Local.StandardName;
            n = n.Replace(" Standard Time", "").Replace(" Time", "");
            return n.Length > 12 ? "Local" : n;
        }

        /// <summary>A Mac-style analog face: white by day, black by night, an orange second hand.</summary>
        private class Face
        {
            public readonly Grid Root;
            private readonly RotateTransform hour = new RotateTransform(), minute = new RotateTransform(), second = new RotateTransform();
            private readonly double size;
            private readonly Ellipse disc;
            private readonly List<TextBlock> numbers = new List<TextBlock>();
            private readonly List<Shape> hands = new List<Shape>();
            private readonly TextBlock dayLabel;
            private bool? night;

            public Face(double size, bool withDay)
            {
                this.size = size;
                Root = new Grid { Width = size, Height = size };
                disc = new Ellipse { Width = size, Height = size };
                Root.Children.Add(disc);
                var canvas = new Canvas { Width = size, Height = size };
                double c = size / 2;
                for (int i = 1; i <= 12; i++)
                {
                    double a = i * Math.PI / 6;
                    var t = new TextBlock { Text = i.ToString(), FontSize = size * 0.11, FontWeight = FontWeights.Medium };
                    t.Measure(new Size(100, 100));
                    Canvas.SetLeft(t, c + Math.Sin(a) * c * 0.78 - t.DesiredSize.Width / 2);
                    Canvas.SetTop(t, c - Math.Cos(a) * c * 0.78 - t.DesiredSize.Height / 2);
                    canvas.Children.Add(t);
                    numbers.Add(t);
                }
                if (withDay)
                {
                    dayLabel = new TextBlock { FontSize = size * 0.085, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)) };
                    canvas.Children.Add(dayLabel);
                }
                canvas.Children.Add(Hand(size * 0.055, size * 0.27, hour));
                canvas.Children.Add(Hand(size * 0.04, size * 0.4, minute));
                var sec = new Rectangle { Width = Math.Max(1, size * 0.012), Height = size * 0.46, Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)) };
                Canvas.SetLeft(sec, c - sec.Width / 2);
                Canvas.SetTop(sec, c - size * 0.38);
                sec.RenderTransformOrigin = new Point(0.5, (size * 0.38) / sec.Height);
                sec.RenderTransform = second;
                canvas.Children.Add(sec);
                var pin = new Ellipse { Width = size * 0.045, Height = size * 0.045, Fill = sec.Fill };
                Canvas.SetLeft(pin, c - pin.Width / 2);
                Canvas.SetTop(pin, c - pin.Height / 2);
                canvas.Children.Add(pin);
                Root.Children.Add(canvas);
            }

            private Shape Hand(double width, double length, RotateTransform rt)
            {
                double c = size / 2;
                var r = new Rectangle { Width = width, Height = length + width / 2, RadiusX = width / 2, RadiusY = width / 2 };
                Canvas.SetLeft(r, c - width / 2);
                Canvas.SetTop(r, c - length);
                r.RenderTransformOrigin = new Point(0.5, length / r.Height);
                r.RenderTransform = rt;
                hands.Add(r);
                return r;
            }

            public void Set(DateTime t)
            {
                bool isNight = t.Hour < 6 || t.Hour >= 18;
                if (night != isNight)
                {
                    night = isNight;
                    disc.Fill = new SolidColorBrush(isNight ? Color.FromRgb(0x1C, 0x1C, 0x1E) : Color.FromRgb(0xF5, 0xF5, 0xF7));
                    Brush ink = new SolidColorBrush(isNight ? Color.FromRgb(0xF5, 0xF5, 0xF7) : Color.FromRgb(0x1C, 0x1C, 0x1E));
                    foreach (var n in numbers) n.Foreground = ink;
                    foreach (var h in hands) h.Fill = ink;
                }
                hour.Angle = (t.Hour % 12 + t.Minute / 60.0) * 30;
                minute.Angle = (t.Minute + t.Second / 60.0) * 6;
                second.Angle = t.Second * 6;
                if (dayLabel != null)
                {
                    dayLabel.Text = t.ToString("ddd", CultureInfo.InvariantCulture).ToUpperInvariant();
                    dayLabel.Measure(new Size(200, 200));
                    Canvas.SetLeft(dayLabel, size / 2 - dayLabel.DesiredSize.Width / 2);
                    Canvas.SetTop(dayLabel, size * 0.62);
                }
            }
        }
    }

    /// <summary>Today's date (small), with the month beside it (medium), or the whole month (large).</summary>
    /// <summary>
    /// The calendar conventions of the PC's region (Windows' Region settings): which day a week starts on and how
    /// weeks are numbered. Sunday and US week numbers in the US, Monday and ISO weeks in most of Europe, and so on.
    /// </summary>
    internal static class Region
    {
        /// <summary>
        /// "Thursday, December 3" in the US, "Thursday 3 December" in the UK, "Donnerstag, 3. Dezember" in Germany:
        /// the weekday and the region's own month-day order, without the year, like a Mac's lock screen.
        /// </summary>
        public static string WeekdayDate(DateTime d, System.Globalization.CultureInfo c = null)
        {
            c = c ?? OrderCulture;
            string sep = OrderCulture.DateTimeFormat.LongDatePattern.StartsWith("dddd,") ? ", " : " ";
            return d.ToString("dddd", c) + sep + MonthDay(d, false, c);
        }

        /// <summary>Self-test: pretend to be in this region (date order).</summary>
        internal static System.Globalization.CultureInfo TestCulture;
        internal static System.Globalization.CultureInfo OrderCulture { get { return TestCulture ?? System.Globalization.CultureInfo.CurrentCulture; } }

        /// <summary>"December 3" / "3 December" (or "Dec 3" / "3 Dec" when short), in the region's own order.</summary>
        public static string MonthDay(DateTime d, bool shortMonth = false, System.Globalization.CultureInfo c = null)
        {
            // The order comes from the region; the names from c (Mac Look passes English to match its own text).
            c = c ?? OrderCulture;
            string native = OrderCulture.DateTimeFormat.MonthDayPattern;
            string p;
            if (c.Name == OrderCulture.Name)
                p = System.Text.RegularExpressions.Regex.Replace(native, "(?<!d)dd(?!d)", "d");   // the region's own words: "3 de diciembre"
            else
            {
                // Other names (Mac Look's English): only the order, so Spain gets "3 Dec", never "3 de Dec".
                int di = native.IndexOf('d'), mi = native.IndexOf('M');
                p = di >= 0 && mi >= 0 && di < mi ? "d MMMM" : "MMMM d";
            }
            if (shortMonth) p = p.Replace("MMMM", "MMM");
            return d.ToString(p, c);
        }

        /// <summary>Self-test: pretend the region starts weeks on this day.</summary>
        internal static DayOfWeek? TestFirstDay;

        public static DayOfWeek FirstDay
        {
            get
            {
                if (TestFirstDay.HasValue) return TestFirstDay.Value;
                switch (Settings.FirstDayOfWeek)
                {
                    case "sunday": return DayOfWeek.Sunday;
                    case "monday": return DayOfWeek.Monday;
                    case "saturday": return DayOfWeek.Saturday;
                    default: return CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
                }
            }
        }

        /// <summary>A time as the user wants it: "14:05" or "2:05 PM".</summary>
        public static string Time(DateTime t, bool seconds = false)
        {
            var ci = CultureInfo.InvariantCulture;
            return Settings.Clock24h ? t.ToString(seconds ? "HH:mm:ss" : "HH:mm", ci) : t.ToString(seconds ? "h:mm:ss tt" : "h:mm tt", ci);
        }

        /// <summary>One-letter weekday names in the order the region's week runs.</summary>
        public static string[] Letters()
        {
            var l = new[] { "S", "M", "T", "W", "T", "F", "S" };
            return Enumerable.Range(0, 7).Select(i => l[((int)FirstDay + i) % 7]).ToArray();
        }

        /// <summary>Empty cells before day 1 of the month.</summary>
        public static int Offset(DateTime firstOfMonth) { return ((int)firstOfMonth.DayOfWeek - (int)FirstDay + 7) % 7; }

        public static int Week(DateTime d)
        {
            var f = CultureInfo.CurrentCulture.DateTimeFormat;
            // A first day chosen in Settings gets that day's usual numbering (Monday: ISO weeks).
            bool chosen = TestFirstDay.HasValue || Settings.FirstDayOfWeek != "auto";
            var rule = chosen ? (FirstDay == DayOfWeek.Monday ? CalendarWeekRule.FirstFourDayWeek : CalendarWeekRule.FirstDay) : f.CalendarWeekRule;
            return CultureInfo.InvariantCulture.Calendar.GetWeekOfYear(d, rule, FirstDay);
        }
    }

    internal class CalendarWidget : WidgetKind
    {
        public override string Id { get { return "calendar"; } }
        public override string Name { get { return "Calendar"; } }
        public override string Description { get { return "Today's date and the month at a glance."; } }
        public override string Glyph { get { return ""; } }
        public override string[] Sizes { get { return new[] { "s", "m", "l" }; } }

        public override WidgetBody Build(WidgetSpec spec, bool preview)
        {
            var host = new Border();
            DateTime shown = DateTime.MinValue;
            Action draw = () =>
            {
                var now = DateTime.Now;
                if (now.Date == shown) return;
                shown = now.Date;
                host.Child = spec.Size == "l" ? Large(now) : spec.Size == "m" ? Medium(now) : Small(now);
            };
            draw();
            return new WidgetBody { Root = host, Tick = draw };   // turns the page at midnight
        }

        private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

        private static UIElement Today(DateTime now, double big)
        {
            var st = new StackPanel();
            var day = W.Text(now.ToString("dddd", Ci).ToUpperInvariant(), 13, FontWeights.SemiBold);
            day.SetResourceReference(TextBlock.ForegroundProperty, "Red");
            st.Children.Add(day);
            var num = W.Text(now.Day.ToString(), big, FontWeights.Light);
            num.Margin = new Thickness(-2, -6, 0, 0);
            st.Children.Add(num);
            return st;
        }

        private static UIElement Small(DateTime now)
        {
            var g = new Grid { Margin = new Thickness(16, 14, 14, 14) };
            g.Children.Add(Today(now, 58));
            var foot = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
            foot.Children.Add(W.Text(now.ToString("MMMM", Ci), 13, FontWeights.SemiBold));
            foot.Children.Add(W.Text("Week " + Region.Week(now), 12, FontWeights.Normal, 0.6));
            g.Children.Add(foot);
            return g;
        }

        private static UIElement Medium(DateTime now)
        {
            var g = new Grid { Margin = new Thickness(16, 14, 14, 12) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var left = new Grid();
            left.Children.Add(Today(now, 58));
            var foot = W.Text("Week " + Region.Week(now), 12, FontWeights.Normal, 0.6);
            foot.VerticalAlignment = VerticalAlignment.Bottom;
            left.Children.Add(foot);
            g.Children.Add(left);
            var month = Month(now, 11, 19);
            Grid.SetColumn(month, 1);
            g.Children.Add(month);
            return g;
        }

        private static UIElement Large(DateTime now)
        {
            var st = new DockPanel { Margin = new Thickness(20, 16, 20, 18), LastChildFill = true };
            var head = new DockPanel();
            DockPanel.SetDock(head, Dock.Top);
            var year = W.Text(now.Year.ToString(), 20, FontWeights.Light, 0.5);
            DockPanel.SetDock(year, Dock.Right);
            head.Children.Add(year);
            var m = W.Text(now.ToString("MMMM", Ci), 20, FontWeights.SemiBold);
            m.SetResourceReference(TextBlock.ForegroundProperty, "Red");
            head.Children.Add(m);
            st.Children.Add(head);
            var grid = Month(now, 13, 38, false, true);   // the weeks spread over the whole card
            grid.Margin = new Thickness(0, 8, 0, 0);
            st.Children.Add(grid);
            return st;
        }

        private static FrameworkElement Month(DateTime now, double font, double cell, bool title = true, bool fill = false)
        {
            Panel st = fill ? (Panel)new DockPanel() : new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            if (title)
            {
                var head = W.Text(now.ToString("MMMM", Ci).ToUpperInvariant(), 11, FontWeights.SemiBold);
                head.SetResourceReference(TextBlock.ForegroundProperty, "Red");
                head.Margin = new Thickness(4, 0, 0, 2);
                DockPanel.SetDock(head, Dock.Top);
                st.Children.Add(head);
            }
            var grid = new UniformGrid { Columns = 7 };
            // Filling the card: the weekday letters stay a short row on top, the weeks share the rest.
            var letters = fill ? new UniformGrid { Columns = 7, Rows = 1 } : grid;
            if (fill)
            {
                grid.Rows = (Region.Offset(new DateTime(now.Year, now.Month, 1)) + DateTime.DaysInMonth(now.Year, now.Month) + 6) / 7;
                DockPanel.SetDock(letters, Dock.Top);
                st.Children.Add(letters);
            }
            foreach (var w in Region.Letters())
            {
                var t = W.Text(w, font - 1, FontWeights.SemiBold, 0.5);
                t.HorizontalAlignment = HorizontalAlignment.Center;
                t.Margin = new Thickness(0, 0, 0, 2);
                letters.Children.Add(t);
            }
            var first = new DateTime(now.Year, now.Month, 1);
            for (int i = 0; i < Region.Offset(first); i++) grid.Children.Add(new Border());
            int days = DateTime.DaysInMonth(now.Year, now.Month);
            for (int d = 1; d <= days; d++)
            {
                bool today = d == now.Day;
                var t = W.Text(d.ToString(), font, today ? FontWeights.SemiBold : FontWeights.Normal);
                t.HorizontalAlignment = HorizontalAlignment.Center;
                t.VerticalAlignment = VerticalAlignment.Center;
                var cellB = new Border { Width = cell, Height = cell, CornerRadius = new CornerRadius(cell / 2), Child = t, HorizontalAlignment = HorizontalAlignment.Center };
                if (today) { cellB.SetResourceReference(Border.BackgroundProperty, "Red"); t.Foreground = Brushes.White; }
                else if (new DateTime(now.Year, now.Month, d).DayOfWeek == DayOfWeek.Sunday || new DateTime(now.Year, now.Month, d).DayOfWeek == DayOfWeek.Saturday) t.Opacity = 0.6;
                grid.Children.Add(cellB);
            }
            st.Children.Add(grid);
            return st;
        }
    }

    /// <summary>Any app you choose, as a big icon that opens it (Discord, a game, Spotify...).</summary>
    internal class AppWidget : WidgetKind
    {
        public override string Id { get { return "app"; } }
        public override string Name { get { return "App Shortcut"; } }
        public override string Description { get { return "Any app you choose, one click away."; } }
        public override string Glyph { get { return ""; } }
        public override string[] Sizes { get { return new[] { "s" }; } }

        public static AppEntry Find(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            return AppCatalog.All.FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.OrdinalIgnoreCase));
        }

        public override WidgetBody Build(WidgetSpec spec, bool preview)
        {
            var host = new Border();
            bool waiting = false;
            Action draw = () =>
            {
                var a = Find(spec.Data);
                waiting = a == null && !string.IsNullOrEmpty(spec.Data) && !AppCatalog.Loaded;
                var st = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
                string name = a != null ? AppCatalog.DisplayName(a) : string.IsNullOrEmpty(spec.Data) ? "Choose an App" : waiting ? "" : "App not found";
                ImageSource icon = a != null ? (AiApps.IconFor(a, 128) ?? IconStyler.Placeholder(name)) : null;
                if (icon != null) st.Children.Add(W.Picture(icon, 84));
                else { var g = W.Glyph("", 44, 0.6); g.HorizontalAlignment = HorizontalAlignment.Center; g.Margin = new Thickness(0, 10, 0, 10); st.Children.Add(g); }
                var label = W.Text(name, 13, FontWeights.SemiBold);
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.MaxWidth = 140;
                label.Margin = new Thickness(0, 10, 0, 0);
                st.Children.Add(label);
                var grid = new Grid { Background = Brushes.Transparent };
                grid.Children.Add(st);
                if (!preview)
                    W.Press(grid, () =>
                    {
                        var app = Find(spec.Data);
                        if (app == null) Gallery.PickApp(spec);
                        else if (Program.Headless) Program.Log("widget would open app: " + AppCatalog.DisplayName(app));
                        else AppCatalog.Launch(app);
                    });
                host.Child = grid;
            };
            draw();
            // The list of apps loads in the background after start: draw again once it's there.
            return new WidgetBody { Root = host, Tick = () => { if (waiting && AppCatalog.Loaded) draw(); } };
        }

        public override void AddMenuItems(ContextMenu menu, WidgetSpec spec)
        {
            menu.Items.Add(WidgetWindow.Item("Choose App…", () => Gallery.PickApp(spec)));
        }
    }
}
