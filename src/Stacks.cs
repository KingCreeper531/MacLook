using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace MacLook
{
    /// <summary>
    /// Dock Stacks, like a Mac: click a folder in the Dock (Downloads) and its newest files spring up from it as a fan,
    /// or open as a glass grid when there are many. Click a file to open it; "Open in File Explorer" opens the folder.
    /// </summary>
    internal sealed class StackPopup : GlassPanel
    {
        private const int FanMax = 10;          // a fan shows up to this many, newest nearest the Dock
        private const int GridMax = 60;
        private const double FanIcon = 52, FanRow = 60, FanLabelW = 250;

        private static readonly string[] Partial = { ".crdownload", ".part", ".partial", ".download", ".tmp", ".!ut", ".opdownload" };

        private string folder, title;
        private Rect anchor;                    // the Dock icon, in screen DIPs
        private bool fan;
        private Canvas fanCanvas;
        private readonly List<FrameworkElement> fanRows = new List<FrameworkElement>();
        private double fanIconX;                // where the newest file's icon centre sits in the fan

        /// <summary>Self-test: "fan", "grid" or null (automatic, by count).</summary>
        internal static string TestView;

        public StackPopup() { Title = "Stack"; }

        /// <summary>The folder's newest entries, newest first, without hidden files and half-finished downloads.</summary>
        internal static List<FileSystemInfo> Recent(string folder, int max)
        {
            try
            {
                return new DirectoryInfo(folder).EnumerateFileSystemInfos()
                    .Where(f => (f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0
                                && !f.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
                                && !Partial.Any(x => f.Name.EndsWith(x, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(f => f.CreationTimeUtc)   // "Date Added", like the Mac's Downloads stack
                    .Take(max).ToList();
            }
            catch (Exception ex) { Program.Log(ex); return new List<FileSystemInfo>(); }
        }

        public void ShowFor(string path, string name, Rect iconRect)
        {
            folder = path; title = name; anchor = iconRect;
            var items = Recent(folder, GridMax);
            string view = TestView ?? Settings.StackView;
            fan = view == "fan" || (view == "auto" && items.Count <= FanMax);
            if (items.Count == 0) fan = false;
            ClearGlassCards();
            pending.Clear();
            Content = fan ? BuildFan(items.Take(FanMax).ToList()) : BuildGrid(items);
            Open();
            LoadPending();
        }

        protected override Point GrowFrom { get { return new Point(0.5, 1); } }

        protected override void Place()
        {
            double sw = SystemParameters.VirtualScreenWidth, left = SystemParameters.VirtualScreenLeft;
            double cx = anchor.Left + anchor.Width / 2;
            double x = fan ? cx - fanIconX : cx - ActualWidth / 2;
            Left = Math.Max(left + 4, Math.Min(left + sw - ActualWidth - 4, x));
            Top = Math.Max(MenuBarWindow.BarHeight + 4, anchor.Top - ActualHeight - 6);   // standing on the Dock icon
        }

        protected override void OnShown()
        {
            if (!fan) return;
            // Each file springs up out of the Dock icon, the nearest first, like the Mac's fan.
            for (int i = 0; i < fanRows.Count; i++)
            {
                var tt = (TranslateTransform)((TransformGroup)fanRows[i].RenderTransform).Children[1];
                double from = (i + 1) * FanRow * 0.55;
                var a = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(260 + i * 18))
                { EasingFunction = new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut } };
                tt.BeginAnimation(TranslateTransform.YProperty, a);
                fanRows[i].BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140 + i * 18)));
            }
        }

        // ------------------------------------------------------------------ fan

        private FrameworkElement BuildFan(List<FileSystemInfo> items)
        {
            fanRows.Clear();
            int n = items.Count + 1;   // + "Open in File Explorer" at the top
            double curve = 1.9;        // how far right the fan leans as it rises
            double width = FanLabelW + FanIcon + 24 + curve * n * n + 30;
            double height = n * FanRow + 16;
            fanCanvas = new Canvas { Width = width, Height = height, Background = null };
            fanIconX = FanLabelW + 12 + FanIcon / 2;
            for (int i = 0; i < n; i++)
            {
                bool more = i == items.Count;
                FrameworkElement row = more ? OpenRow() : FanRow_(items[i]);
                double dx = curve * i * i, y = height - (i + 1) * FanRow - 4;
                Canvas.SetLeft(row, dx);
                Canvas.SetTop(row, y);
                var g = new TransformGroup();
                g.Children.Add(new RotateTransform(i * 1.4, fanIconX, FanRow / 2));   // tilting as it climbs
                g.Children.Add(new TranslateTransform());
                row.RenderTransform = g;
                fanCanvas.Children.Add(row);
                fanRows.Add(row);
            }
            return fanCanvas;
        }

        private FrameworkElement FanRow_(FileSystemInfo f)
        {
            var row = new Grid { Width = FanLabelW + 12 + FanIcon, Height = FanRow, Cursor = Cursors.Hand, Background = Brushes.Transparent };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(FanLabelW + 12) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(FanIcon) });
            var label = new Border
            {
                CornerRadius = new CornerRadius(7), Padding = new Thickness(9, 3, 9, 4), Margin = new Thickness(0, 0, 10, 0),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(200, 30, 30, 32)),
                Child = new TextBlock { Text = f.Name, Foreground = Brushes.White, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = FanLabelW - 20 }
            };
            row.Children.Add(label);
            var img = new Image { Width = FanIcon, Height = FanIcon, Stretch = Stretch.Uniform };
            img.Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Direction = 270, Opacity = 0.35 };
            Grid.SetColumn(img, 1);
            row.Children.Add(img);
            LoadThumb(f.FullName, img, 104);
            Hover(row, label);
            string path = f.FullName;
            row.MouseLeftButtonUp += (s, e) => { e.Handled = true; HidePanel(); Launcher.Open(path); };
            return row;
        }

        private FrameworkElement OpenRow()
        {
            var row = new Grid { Width = FanLabelW + 12 + FanIcon, Height = FanRow, Cursor = Cursors.Hand, Background = Brushes.Transparent };
            var pill = new Border
            {
                CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 5, 12, 6), HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0),
                Background = new SolidColorBrush(Color.FromArgb(210, 30, 30, 32)),
                Child = new TextBlock { Text = "Open in File Explorer  ↗", Foreground = Brushes.White, FontSize = 12 }
            };
            row.Children.Add(pill);
            Hover(row, pill);
            row.MouseLeftButtonUp += (s, e) => { e.Handled = true; HidePanel(); Launcher.Open(folder); };
            return row;
        }

        private static void Hover(FrameworkElement row, Border label)
        {
            var normal = label.Background;
            row.MouseEnter += (s, e) => label.SetResourceReference(Border.BackgroundProperty, "Accent");
            row.MouseLeave += (s, e) => label.Background = normal;
        }

        // ------------------------------------------------------------------ grid

        private FrameworkElement BuildGrid(List<FileSystemInfo> items)
        {
            const int cols = 5;
            const double tileW = 100, tileH = 108;
            var card = GlassCard(GlassStyles.Panel, 22);
            var root = new DockPanel { Margin = new Thickness(16, 12, 16, 12) };
            var head = new DockPanel { Margin = new Thickness(4, 0, 4, 8) };
            var open = new Border
            {
                CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 3, 10, 4), Cursor = Cursors.Hand,
                Child = new TextBlock { Text = "Open in File Explorer", FontSize = 12 }
            };
            open.SetResourceReference(Border.BackgroundProperty, "ModuleBg");
            open.MouseLeftButtonUp += (s, e) => { e.Handled = true; HidePanel(); Launcher.Open(folder); };
            DockPanel.SetDock(open, Dock.Right);
            head.Children.Add(open);
            head.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            DockPanel.SetDock(head, Dock.Top);
            root.Children.Add(head);

            if (items.Count == 0)
            {
                root.Children.Add(new TextBlock { Text = "No Items", Opacity = 0.6, FontSize = 14, Margin = new Thickness(0, 30, 0, 36), HorizontalAlignment = HorizontalAlignment.Center, Width = cols * tileW });
            }
            else
            {
                var wrap = new WrapPanel { Width = cols * tileW };
                foreach (var f in items) wrap.Children.Add(Tile(f, tileW, tileH));
                var scroll = new ScrollViewer
                {
                    Content = wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Focusable = false,
                    MaxHeight = tileH * 3.5, CanContentScroll = false
                };
                root.Children.Add(scroll);
            }
            card.Child = root;
            return WithShadow(card, 22);
        }

        private FrameworkElement Tile(FileSystemInfo f, double w, double h)
        {
            var b = new Border { Width = w, Height = h, CornerRadius = new CornerRadius(10), Padding = new Thickness(4), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            var st = new StackPanel();
            var img = new Image { Width = 60, Height = 60, Stretch = Stretch.Uniform, Margin = new Thickness(0, 2, 0, 4) };
            st.Children.Add(img);
            st.Children.Add(new TextBlock
            {
                Text = f.Name, FontSize = 11, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 30, LineHeight = 14
            });
            b.Child = st;
            LoadThumb(f.FullName, img, 120);
            b.MouseEnter += (s, e) => b.SetResourceReference(Border.BackgroundProperty, "ModuleBg");
            b.MouseLeave += (s, e) => b.Background = Brushes.Transparent;
            string path = f.FullName;
            b.MouseLeftButtonUp += (s, e) => { e.Handled = true; HidePanel(); Launcher.Open(path); };
            return b;
        }

        // ------------------------------------------------------------------ pictures

        private readonly List<KeyValuePair<string, Image>> pending = new List<KeyValuePair<string, Image>>();

        /// <summary>Photos show themselves, other files their icon; made off the UI thread so the stack opens at once.</summary>
        private void LoadThumb(string path, Image img, int px)
        {
            var quick = IconLoader.CachedThumb(path, px);
            if (quick != null) img.Source = quick;
            else pending.Add(new KeyValuePair<string, Image>(path, img));
            img.Tag = px;
        }

        private void LoadPending()
        {
            var work = pending.ToList();
            pending.Clear();
            if (work.Count == 0) return;
            var d = Dispatcher;
            var t = new Thread(() =>
            {
                foreach (var w in work)
                {
                    var img = w.Value;
                    int px = 0;
                    d.Invoke(new Action(() => px = (int)img.Tag));
                    var bs = IconLoader.Thumb(w.Key, px);
                    if (bs != null) d.BeginInvoke(new Action(() => img.Source = bs));
                }
            }) { IsBackground = true, Name = "Stack thumbnails" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        internal bool IsFan { get { return fan; } }
    }
}
