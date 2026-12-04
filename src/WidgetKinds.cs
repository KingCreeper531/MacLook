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

        private static readonly string[][] Cities =
        {
            new[] { "New York", "Eastern Standard Time" }, new[] { "London", "GMT Standard Time" },
            new[] { "Tokyo", "Tokyo Standard Time" }, new[] { "Los Angeles", "Pacific Standard Time" },
            new[] { "Sydney", "AUS Eastern Standard Time" }, new[] { "Paris", "Romance Standard Time" }
        };

        public override WidgetBody Build(WidgetSpec spec, bool preview)
        {
            if (spec.Size == "m") return World();
            var face = new Face(132, true);
            var g = new Grid();
            face.Root.HorizontalAlignment = HorizontalAlignment.Center;
            face.Root.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(face.Root);
            face.Set(DateTime.Now);
            return new WidgetBody { Root = g, Tick = () => face.Set(DateTime.Now) };
        }

        private static WidgetBody World()
        {
            var here = TimeZoneInfo.Local;
            var zones = new List<KeyValuePair<string, TimeZoneInfo>> { new KeyValuePair<string, TimeZoneInfo>(LocalName(), here) };
            var now = DateTime.UtcNow;
            foreach (var c in Cities)
            {
                if (zones.Count == 4) break;
                TimeZoneInfo z;
                try { z = TimeZoneInfo.FindSystemTimeZoneById(c[1]); } catch { continue; }
                if (zones.Any(x => x.Value.GetUtcOffset(now) == z.GetUtcOffset(now))) continue;
                zones.Add(new KeyValuePair<string, TimeZoneInfo>(c[0], z));
            }
            var grid = new UniformGrid { Columns = 4, Margin = new Thickness(10, 12, 10, 10) };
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
        /// <summary>Self-test: pretend the region starts weeks on this day.</summary>
        internal static DayOfWeek? TestFirstDay;

        public static DayOfWeek FirstDay { get { return TestFirstDay ?? CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek; } }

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
            var rule = TestFirstDay.HasValue ? (TestFirstDay == DayOfWeek.Monday ? CalendarWeekRule.FirstFourDayWeek : CalendarWeekRule.FirstDay) : f.CalendarWeekRule;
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
