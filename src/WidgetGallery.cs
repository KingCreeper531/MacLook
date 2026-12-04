using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MacLook
{
    /// <summary>"Edit Widgets", like macOS: the kinds of widget on the left, live previews in each size on the right.</summary>
    internal static class Gallery
    {
        private static GalleryWindow win;
        public static bool IsOpen { get { return win != null && win.IsVisible; } }

        public static void Show(string kind = null)
        {
            if (win == null) win = new GalleryWindow();
            win.Select(kind);
            if (!win.IsVisible) win.Open();
        }

        public static void Close() { if (win != null) win.HidePanel(); }

        public static void Tick() { if (win != null) win.Tick(); }

        /// <summary>Choose the app for an App Shortcut widget (null: a new one).</summary>
        public static void PickApp(WidgetSpec spec)
        {
            Show("app");
            win.ShowPicker(spec);
        }

        /// <summary>Self-test: the window, to take its picture.</summary>
        public static Window Window { get { return win; } }
    }

    internal class GalleryWindow : GlassPanel
    {
        private const double PreviewScale = 0.74;
        private readonly StackPanel list = new StackPanel();
        private readonly Grid right = new Grid();
        private readonly List<WidgetBody> previews = new List<WidgetBody>();
        private TextBox search;
        private WidgetKind current;

        public GalleryWindow()
        {
            Title = "Edit Widgets";
            var card = GlassCard(GlassStyles.Panel, 26);
            card.Width = 1000;
            card.Height = 560;
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
            g.ColumnDefinitions.Add(new ColumnDefinition());

            var left = new DockPanel { Margin = new Thickness(14, 16, 8, 16) };
            Border field;
            field = W.Field("Search Widgets", t => { }, out search);
            search.TextChanged += (s, e) => Fill();
            field.Margin = new Thickness(0, 0, 0, 12);
            DockPanel.SetDock(field, Dock.Top);
            left.Children.Add(field);
            left.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list });
            g.Children.Add(left);

            var divider = new Border { Width = 1, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 16, 0, 16) };
            divider.SetResourceReference(Border.BackgroundProperty, "TrackBg");
            Grid.SetColumn(divider, 1);
            g.Children.Add(divider);
            Grid.SetColumn(right, 1);
            right.Margin = new Thickness(26, 20, 22, 18);
            g.Children.Add(right);
            card.Child = g;
            var outer = WithShadow(card, 26);
            outer.Margin = new Thickness(30, 20, 30, 40);
            Content = outer;
            Fill();
        }

        protected override void Place()
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Left + (wa.Width - ActualWidth) / 2;
            Top = Math.Max(wa.Top + 40, wa.Bottom - ActualHeight - 70);
        }

        public void Tick() { foreach (var p in previews) if (p.Tick != null) { try { p.Tick(); } catch (Exception ex) { Program.Log(ex); } } }

        private void Fill()
        {
            list.Children.Clear();
            string q = search == null ? "" : search.Text.Trim();
            foreach (var k in Widgets.Kinds)
            {
                if (q.Length > 0 && k.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 && k.Description.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var kind = k;
                var row = new DockPanel { Margin = new Thickness(2) };
                var icon = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 10, 0), Child = W.Glyph(k.Glyph, 14) };
                ((TextBlock)icon.Child).HorizontalAlignment = HorizontalAlignment.Center;
                icon.SetResourceReference(Border.BackgroundProperty, "ModuleBg");
                row.Children.Add(icon);
                var name = W.Text(k.Name, 13, FontWeights.Medium);
                name.VerticalAlignment = VerticalAlignment.Center;
                if (!k.Available) name.Opacity = 0.45;
                row.Children.Add(name);
                var item = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(6, 5, 6, 5), Child = row, Background = Brushes.Transparent, Cursor = Cursors.Hand };
                if (current == k) item.SetResourceReference(Border.BackgroundProperty, "Accent");
                if (current == k) name.Foreground = Brushes.White;
                item.MouseLeftButtonUp += (s, e) => { e.Handled = true; Select(kind.Id); };
                list.Children.Add(item);
            }
        }

        public void Select(string id)
        {
            current = (id == null ? null : Widgets.Kind(id)) ?? current ?? Widgets.Kinds[0];
            Fill();
            ShowKind(current);
        }

        private void ShowKind(WidgetKind k)
        {
            previews.Clear();
            right.Children.Clear();
            var st = new DockPanel();
            var head = new StackPanel();
            DockPanel.SetDock(head, Dock.Top);
            head.Children.Add(W.Text(k.Name, 22, FontWeights.SemiBold));
            var d = W.Text(k.Description, 13, FontWeights.Normal, 0.7);
            d.TextWrapping = TextWrapping.Wrap;
            d.Margin = new Thickness(0, 4, 0, 0);
            head.Children.Add(d);
            if (!k.Available)
            {
                var na = W.Text(k.Id == "ollama" ? "Install Ollama (ollama.com) to use this widget." : "Not available on this PC.", 12, FontWeights.SemiBold, 0.8);
                na.Margin = new Thickness(0, 6, 0, 0);
                head.Children.Add(na);
            }
            st.Children.Add(head);

            var done = W.Button(W.Text("Done", 13, FontWeights.SemiBold), HidePanel, 13, new Thickness(18, 6, 18, 7));
            done.HorizontalAlignment = HorizontalAlignment.Right;
            DockPanel.SetDock(done, Dock.Bottom);
            st.Children.Add(done);

            var row = new WrapPanel { Margin = new Thickness(10, 26, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            foreach (var s in k.Sizes)
            {
                string size = s;
                var spec = new WidgetSpec { Kind = k.Id, Size = s, Data = k.DefaultData };
                if (k.Id == "app") spec.Data = DemoApp();
                var body = k.Build(spec, true);
                previews.Add(body);
                var sz = WidgetSizes.Of(s);
                var cardFace = WidgetWindow.Frame(body, sz);
                if (body.Background == null) cardFace.SetResourceReference(Border.BackgroundProperty, "ModuleBg");
                cardFace.IsHitTestVisible = false;
                var scaled = new Border { Width = sz.Width * PreviewScale, Height = sz.Height * PreviewScale, Child = new Viewbox { Child = cardFace } };
                var plus = new Border
                {
                    Width = 24, Height = 24, CornerRadius = new CornerRadius(12), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(-8, -8, 0, 0), Background = new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59)),
                    Child = new TextBlock { Text = "", FontFamily = new FontFamily(Theme.IconFont), FontSize = 11, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                };
                var cell = new Grid { Margin = new Thickness(0, 0, 26, 10) };
                var stack = new StackPanel();
                var g = new Grid();
                g.Children.Add(scaled);
                if (k.Available) g.Children.Add(plus);
                stack.Children.Add(g);
                var label = W.Text(WidgetSizes.Name(s), 12, FontWeights.Medium, 0.7);
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.Margin = new Thickness(0, 8, 0, 0);
                stack.Children.Add(label);
                cell.Children.Add(stack);
                if (k.Available)
                {
                    cell.Background = Brushes.Transparent;
                    cell.Cursor = Cursors.Hand;
                    cell.ToolTip = "Add to the desktop";
                    W.Press(cell, () =>
                    {
                        if (k.Id == "app") { ShowPicker(null); return; }
                        Widgets.Add(k.Id, size);
                    });
                }
                row.Children.Add(cell);
            }
            st.Children.Add(row);
            right.Children.Add(st);
        }

        /// <summary>An installed app to show in the App Shortcut preview.</summary>
        private static string DemoApp()
        {
            var a = AiApps.ByName("File Explorer", "Calculator") ?? (AppCatalog.Loaded ? AppCatalog.Apps.FirstOrDefault() : null);
            return a == null ? "" : a.Key;
        }

        // ---- choosing an app for App Shortcut ----

        public void ShowPicker(WidgetSpec spec)
        {
            right.Children.Clear();
            previews.Clear();
            var dock = new DockPanel();
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            DockPanel.SetDock(head, Dock.Top);
            var back = W.Button(W.Glyph("", 12), () => ShowKind(Widgets.Kind("app")), 12, new Thickness(9, 6, 9, 6));
            back.Margin = new Thickness(0, 0, 12, 0);
            head.Children.Add(back);
            head.Children.Add(W.Text("Choose an App", 22, FontWeights.SemiBold));
            dock.Children.Add(head);
            TextBox box;
            var field = W.Field("Search Apps", t => { }, out box);
            field.Margin = new Thickness(0, 0, 0, 12);
            DockPanel.SetDock(field, Dock.Top);
            dock.Children.Add(field);
            var grid = new WrapPanel();
            Action fill = () =>
            {
                grid.Children.Clear();
                List<AppEntry> pinned, rest;
                AppCatalog.Arrange(out pinned, out rest);
                string q = box.Text.Trim();
                foreach (var a in pinned.Concat(rest).Where(x => q.Length == 0 || AppCatalog.DisplayName(x).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).Take(60))
                {
                    var app = a;
                    var st = new StackPanel { Width = 92, Margin = new Thickness(0, 0, 8, 12) };
                    var icon = W.Picture(IconStyler.Get(a.Key, 64) ?? IconStyler.Placeholder(AppCatalog.DisplayName(a)), 48);
                    st.Children.Add(icon);
                    var n = W.Text(AppCatalog.DisplayName(a), 11, FontWeights.Normal);
                    n.HorizontalAlignment = HorizontalAlignment.Center;
                    n.Margin = new Thickness(0, 5, 0, 0);
                    st.Children.Add(n);
                    var cell = new Border { Background = Brushes.Transparent, Child = st };
                    W.Press(cell, () =>
                    {
                        if (spec == null) Widgets.Add("app", "s", app.Key);
                        else { spec.Data = app.Key; Widgets.DataChanged(spec, true); }
                        ShowKind(Widgets.Kind("app"));
                    });
                    grid.Children.Add(cell);
                }
            };
            box.TextChanged += (s, e) => fill();
            fill();
            dock.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = grid });
            right.Children.Add(dock);
        }
    }
}
