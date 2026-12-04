using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace MacLook
{
    /// <summary>What the battery is doing, from Windows (or made up by the self-test).</summary>
    internal sealed class PowerState
    {
        public bool HasBattery, Charging, PluggedIn;
        public int Percent;           // 0..100
        public int MinutesLeft = -1;  // on battery, when Windows knows

        /// <summary>Self-test: pretend to be this laptop.</summary>
        internal static PowerState Fake;

        public static PowerState Now()
        {
            if (Fake != null) return Fake;
            var p = System.Windows.Forms.SystemInformation.PowerStatus;
            var s = new PowerState();
            var flags = p.BatteryChargeStatus;
            s.HasBattery = (flags & System.Windows.Forms.BatteryChargeStatus.NoSystemBattery) == 0 && (flags & System.Windows.Forms.BatteryChargeStatus.Unknown) == 0;
            s.Percent = (int)Math.Round(Math.Max(0, Math.Min(1, p.BatteryLifePercent)) * 100);
            s.PluggedIn = p.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
            s.Charging = (flags & System.Windows.Forms.BatteryChargeStatus.Charging) != 0;
            s.MinutesLeft = p.BatteryLifeRemaining > 0 ? p.BatteryLifeRemaining / 60 : -1;
            return s;
        }

        /// <summary>"3:25 remaining", "Fully charged", "Charging" … like the Mac's battery menu.</summary>
        public string Status()
        {
            if (PluggedIn) return Percent >= 99 ? "Fully Charged" : Charging ? "Charging" : "Not Charging";
            if (MinutesLeft > 0) return (MinutesLeft / 60) + ":" + (MinutesLeft % 60).ToString("00") + " remaining";
            return "Calculating…";
        }
    }

    /// <summary>
    /// The Mac menu bar battery: a rounded outline with a nub, filled to the charge (red when low), a bolt while charging,
    /// and optionally the percentage beside it. Only shown on PCs that have a battery.
    /// </summary>
    internal sealed class BatteryIcon : StackPanel
    {
        private readonly TextBlock pct = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0), FontSize = 12 };
        private readonly Border shell, fill;
        private readonly Path bolt;
        private int lastPct = -1; private bool lastCharging, lastPlugged, lastShowPct;

        public BatteryIcon()
        {
            Orientation = Orientation.Horizontal;
            VerticalAlignment = VerticalAlignment.Center;
            Children.Add(pct);
            var body = new Grid { Width = 25, Height = 12, VerticalAlignment = VerticalAlignment.Center };
            shell = new Border { CornerRadius = new CornerRadius(3.5), BorderThickness = new Thickness(1.1), Opacity = 0.55 };
            shell.SetResourceReference(Border.BorderBrushProperty, "BarFg");
            body.Children.Add(shell);
            fill = new Border { CornerRadius = new CornerRadius(2), Margin = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Left };
            body.Children.Add(fill);
            bolt = new Path
            {
                Data = Geometry.Parse("M 7,0 L 1,7 L 5,7 L 3,12 L 10,4 L 6,4 Z"), Stretch = Stretch.Uniform, Height = 10,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
            };
            bolt.SetResourceReference(Shape.FillProperty, "BarFg");
            body.Children.Add(bolt);
            Children.Add(body);
            var nub = new Border { Width = 1.6, Height = 4, CornerRadius = new CornerRadius(0, 1, 1, 0), Margin = new Thickness(0.8, 0, 0, 0), Opacity = 0.55, VerticalAlignment = VerticalAlignment.Center };
            nub.SetResourceReference(Border.BackgroundProperty, "BarFg");
            Children.Add(nub);
        }

        /// <summary>Redraw from the current power state; returns whether there's a battery to show.</summary>
        public bool Update()
        {
            var s = PowerState.Now();
            if (!s.HasBattery) return false;
            if (s.Percent == lastPct && s.Charging == lastCharging && s.PluggedIn == lastPlugged && Settings.BatteryPercent == lastShowPct) return true;
            lastPct = s.Percent; lastCharging = s.Charging; lastPlugged = s.PluggedIn; lastShowPct = Settings.BatteryPercent;
            pct.Text = s.Percent + "%";
            pct.Visibility = Settings.BatteryPercent ? Visibility.Visible : Visibility.Collapsed;
            fill.Width = Math.Max(1.5, 21 * s.Percent / 100.0);
            if (s.Percent <= 20 && !s.PluggedIn) fill.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
            else fill.SetResourceReference(Border.BackgroundProperty, "BarFg");
            bolt.Visibility = s.PluggedIn ? Visibility.Visible : Visibility.Collapsed;
            fill.Opacity = s.PluggedIn ? 0.35 : 1;   // the bolt reads on top of a dimmed charge
            ToolTip = s.Percent + "% · " + s.Status();
            return true;
        }
    }
}
