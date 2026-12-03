using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacLook
{
    /// <summary>
    /// Makes every app icon feel premium: places it on a glossy "squircle" plate with a glass rim
    /// (or clips full-bleed icons into the squircle), and supports per-app custom images.
    /// </summary>
    internal static class IconStyler
    {
        private static readonly string MapFile = Path.Combine(Config.Dir, "custom-icons.txt");
        private static readonly string IconDir = Path.Combine(Config.Dir, "icons");
        private static Dictionary<string, string> custom;
        private static readonly Dictionary<string, BitmapSource> cache = new Dictionary<string, BitmapSource>();

        private static Dictionary<string, string> Custom
        {
            get
            {
                if (custom != null) return custom;
                custom = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    if (File.Exists(MapFile))
                        foreach (var line in File.ReadAllLines(MapFile))
                        {
                            int i = line.LastIndexOf('|');
                            if (i <= 0) continue;
                            string key = line.Substring(0, i).Trim(), file = line.Substring(i + 1).Trim();
                            if (key.Length > 0 && file.Length > 0) custom[key] = file;
                        }
                }
                catch (Exception ex) { Program.Log(ex); }
                return custom;
            }
        }

        public static bool HasCustom(string key) { return key != null && Custom.ContainsKey(key); }

        public static void SetCustom(string key, string imagePath)
        {
            Directory.CreateDirectory(IconDir);
            string dest = Path.Combine(IconDir, Guid.NewGuid().ToString("N") + Path.GetExtension(imagePath));
            File.Copy(imagePath, dest, true);
            string old;
            Custom.TryGetValue(key, out old);
            Custom[key] = dest;
            SaveMap();
            cache.Clear();
            DeleteCopy(old);
        }

        public static void ResetCustom(string key)
        {
            string old;
            if (!Custom.TryGetValue(key, out old)) return;
            Custom.Remove(key);
            SaveMap();
            cache.Clear();
            DeleteCopy(old);
        }

        public static void ResetAll()
        {
            var old = Custom.Values.ToList();
            Custom.Clear();
            SaveMap();
            cache.Clear();
            foreach (var f in old) DeleteCopy(f);
        }

        /// <summary>
        /// Deletes our private copy of a replaced icon image (only ever files inside our icons folder, and
        /// only when no other app still uses it). Images are loaded fully into memory, so nothing holds them open.
        /// </summary>
        private static void DeleteCopy(string file)
        {
            if (string.IsNullOrEmpty(file) || Custom.Values.Any(v => string.Equals(v, file, StringComparison.OrdinalIgnoreCase))) return;
            try
            {
                string full = Path.GetFullPath(file), dir = Path.GetFullPath(IconDir).TrimEnd('\\') + "\\";
                if (full.StartsWith(dir, StringComparison.OrdinalIgnoreCase) && File.Exists(full)) File.Delete(full);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static void ClearCache() { cache.Clear(); }

        /// <summary>Let the user pick a PNG/JPG/ICO (e.g. one downloaded from macosicons.com) for an app.</summary>
        public static void PickFor(string key)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Choose an icon image",
                Filter = "Images|*.png;*.jpg;*.jpeg;*.ico;*.bmp;*.webp|All files|*.*",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\Downloads"
            };
            if (dlg.ShowDialog() != true) return;
            try { SetCustom(key, dlg.FileName); Program.IconsChanged(); }
            catch (Exception ex) { Program.Log(ex); MessageBox.Show("Couldn't use that image.\n\n" + ex.Message, "Mac Look"); }
        }

        private static void SaveMap()
        {
            // Callers are menu clicks with no error handling of their own: log rather than throw.
            try
            {
                Directory.CreateDirectory(Config.Dir);
                File.WriteAllLines(MapFile, Custom.Select(kv => kv.Key + "|" + kv.Value).ToArray());
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>The icon to show for a shell target, styled per Settings.</summary>
        public static BitmapSource Get(string key, int rawSize = 256)
        {
            if (string.IsNullOrEmpty(key)) return null;
            string ck = key.ToLowerInvariant() + "|" + Settings.IconStyle + "|" + rawSize;
            BitmapSource result;
            if (cache.TryGetValue(ck, out result)) return result;

            string path;
            if (Custom.TryGetValue(key, out path) && File.Exists(path))
                result = LoadImage(path);
            if (result == null)
            {
                // Mac Look's own built-in icons are already drawn in style: never put them on a plate.
                bool builtin = key.StartsWith("maclook:", StringComparison.OrdinalIgnoreCase);
                var raw = builtin ? BuiltinIcons.Get(key) : IconLoader.Get(key, rawSize);
                // Mac Look's own icons are drawn in the glass style already, but go Clear / Tinted like everything else.
                bool mono = Settings.IconStyle == "clear" || Settings.IconStyle == "tinted";
                result = raw == null ? null : (builtin && !mono ? raw : Styled(raw));
            }
            if (result != null) cache[ck] = result;   // a failure is often temporary (Windows still extracting it): try again next time
            return result;
        }

        /// <summary>A graphite squircle with the app's first letter, for apps Windows has no icon for.</summary>
        public static BitmapSource Placeholder(string name)
        {
            string letter = string.IsNullOrEmpty(name) ? "?" : name.Trim().Substring(0, 1).ToUpperInvariant();
            double plate = S * 0.805, ox = (S - plate) / 2, oy = (S - plate) / 2 - S * 0.012;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var fill = new LinearGradientBrush(Color.FromRgb(0x8E, 0x8E, 0x93), Color.FromRgb(0x48, 0x48, 0x4A), 90);
                dc.DrawGeometry(fill, null, Squircle(ox, oy, plate));
                var text = new FormattedText(letter, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), plate * 0.5, Brushes.White);
                dc.DrawText(text, new Point(S / 2.0 - text.Width / 2, oy + plate / 2 - text.Height / 2));
            }
            var rtb = new RenderTargetBitmap(S, S, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        /// <summary>Why an icon would show up empty (null when it's fine): missing, see-through, or one flat colour.</summary>
        public static string Problem(BitmapSource img)
        {
            if (img == null) return "none";
            var src = img.Format == PixelFormats.Pbgra32 ? img : new FormatConvertedBitmap(img, PixelFormats.Pbgra32, null, 0);
            int w = src.PixelWidth, h = src.PixelHeight;
            if (w < 4 || h < 4) return "tiny";
            var px = new int[w * h];
            src.CopyPixels(px, w * 4, 0);
            int visible = 0, min = 255, max = 0;
            foreach (int c in px)
            {
                if (((c >> 24) & 0xFF) < 24) continue;
                visible++;
                int l = (((c >> 16) & 0xFF) * 3 + ((c >> 8) & 0xFF) * 6 + (c & 0xFF)) / 10;
                if (l < min) min = l;
                if (l > max) max = l;
            }
            if (visible < px.Length / 50) return "see-through";
            if (max - min < 6) return "flat";
            return null;
        }

        private static BitmapSource LoadImage(string path)
        {
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri(path);
                bi.DecodePixelWidth = S;
                bi.CacheOption = BitmapCacheOption.OnLoad;   // read it all now, so the file isn't kept open
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
            catch (Exception ex) { Program.Log(ex); return null; }
        }

        // ------------------------------------------------------------------ plate rendering
        private const int S = 256;

        /// <summary>An app's own icon in the chosen style: original, glass plate, clear or tinted (macOS Tahoe's looks).</summary>
        public static BitmapSource Styled(BitmapSource raw)
        {
            if (raw == null) return null;
            switch (Settings.IconStyle)
            {
                case "glass": return Plate(raw);
                case "clear": return Mono(raw, Theme.Dark ? Color.FromRgb(0xF2, 0xF2, 0xF7) : Colors.White);
                case "tinted": return Mono(raw, (Color)ColorConverter.ConvertFromString(Theme.AccentHex));
                default: return raw;
            }
        }

        /// <summary>
        /// macOS Tahoe's Clear / Tinted icons: the artwork becomes one colour of frosted "ink" with its shading kept,
        /// on a see-through glass plate, so the Dock's glass shows through. Icons that are already a full tile
        /// (a gear on a grey square) keep only what stands out from the tile.
        /// </summary>
        public static BitmapSource Mono(BitmapSource raw, Color ink)
        {
            try
            {
                var src = raw.Format == PixelFormats.Pbgra32 ? raw : new FormatConvertedBitmap(raw, PixelFormats.Pbgra32, null, 0);
                int w = src.PixelWidth, h = src.PixelHeight;
                var px = new int[w * h];
                src.CopyPixels(px, w * 4, 0);

                int minX = w, minY = h, maxX = -1, maxY = -1, opaque = 0;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int a = (px[y * w + x] >> 24) & 0xFF;
                        if (a < 24) continue;
                        if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
                        if (a > 200) opaque++;
                    }
                if (maxX < 0) return raw;
                int bw = maxX - minX + 1, bh = maxY - minY + 1;
                bool fullBleed = bw >= w * 0.86 && bh >= h * 0.86 && opaque / (double)(bw * bh) > 0.82;

                // The tile's own colour, from its edge, so a full-tile icon keeps just its symbol.
                double edgeLum = 0; int en = 0;
                if (fullBleed)
                    for (int i = 0; i < bw; i += 2)
                        foreach (int y in new[] { minY + bh / 16, maxY - bh / 16 })
                        { edgeLum += Lum(px[y * w + minX + i]); en++; }
                if (en > 0) edgeLum /= en;

                var art = new int[bw * bh];
                for (int y = 0; y < bh; y++)
                    for (int x = 0; x < bw; x++)
                    {
                        int c = px[(minY + y) * w + minX + x];
                        int a = (c >> 24) & 0xFF;
                        if (a == 0) continue;
                        double lum = Lum(c);
                        double alpha = a / 255.0;
                        if (fullBleed) alpha *= Math.Min(1, Math.Abs(lum - edgeLum) / 70.0);
                        double shade = 0.62 + 0.38 * Math.Min(1, lum / 200.0);   // keep some of the artwork's depth
                        int A = (int)(alpha * 255);
                        if (A <= 0) continue;
                        int r = (int)(ink.R * shade * alpha), g = (int)(ink.G * shade * alpha), b = (int)(ink.B * shade * alpha);
                        art[y * bw + x] = (A << 24) | (r << 16) | (g << 8) | b;
                    }
                var artBmp = BitmapSource.Create(bw, bh, 96, 96, PixelFormats.Pbgra32, null, art, bw * 4);
                artBmp.Freeze();

                double plate = S * 0.805, ox = (S - plate) / 2, oy = (S - plate) / 2 - S * 0.012;
                var squircle = Squircle(ox, oy, plate);
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                {
                    // See-through glass plate: a faint frosted fill, brighter at the top, with a light rim.
                    var fill = new LinearGradientBrush(Color.FromArgb(Theme.Dark ? (byte)70 : (byte)95, 255, 255, 255), Color.FromArgb(Theme.Dark ? (byte)30 : (byte)45, 255, 255, 255), 90);
                    dc.DrawGeometry(fill, null, squircle);
                    dc.PushClip(squircle);
                    double fit = (fullBleed ? plate * 0.86 : plate * 0.62) / Math.Max(bw, bh);
                    double iw = bw * fit, ih = bh * fit;
                    dc.DrawImage(artBmp, new Rect(S / 2.0 - iw / 2, oy + plate / 2 - ih / 2, iw, ih));
                    dc.Pop();
                    var rim = new LinearGradientBrush { StartPoint = new Point(0.2, 0), EndPoint = new Point(0.8, 1) };
                    rim.GradientStops.Add(new GradientStop(Color.FromArgb(200, 255, 255, 255), 0));
                    rim.GradientStops.Add(new GradientStop(Color.FromArgb(50, 255, 255, 255), 0.5));
                    rim.GradientStops.Add(new GradientStop(Color.FromArgb(120, 255, 255, 255), 1));
                    dc.DrawGeometry(null, new Pen(rim, 2.0), Squircle(ox + 1, oy + 1, plate - 2));
                }
                var rtb = new RenderTargetBitmap(S, S, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dv);
                rtb.Freeze();
                return rtb;
            }
            catch (Exception ex) { Program.Log(ex); return raw; }
        }

        private static double Lum(int c)
        {
            int a = (c >> 24) & 0xFF;
            if (a == 0) return 0;
            double r = ((c >> 16) & 0xFF) * 255.0 / a, g = ((c >> 8) & 0xFF) * 255.0 / a, b = (c & 0xFF) * 255.0 / a;
            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }

        public static BitmapSource Plate(BitmapSource raw)
        {
            try
            {
                var src = raw.Format == PixelFormats.Pbgra32 ? raw : new FormatConvertedBitmap(raw, PixelFormats.Pbgra32, null, 0);
                int w = src.PixelWidth, h = src.PixelHeight;
                var px = new int[w * h];
                src.CopyPixels(px, w * 4, 0);

                // Analyse: bounding box, coverage, dominant colour.
                int minX = w, minY = h, maxX = -1, maxY = -1, opaque = 0;
                double sr = 0, sg = 0, sb = 0, sw = 0;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int c = px[y * w + x];
                        int a = (c >> 24) & 0xFF;
                        if (a < 24) continue;
                        if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
                        if (a > 200) opaque++;
                        double r = ((c >> 16) & 0xFF) * 255.0 / a, g = ((c >> 8) & 0xFF) * 255.0 / a, b = (c & 0xFF) * 255.0 / a;
                        double mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
                        double sat = mx <= 0 ? 0 : (mx - mn) / mx;
                        double wt = 0.05 + sat * sat;
                        sr += r * wt; sg += g * wt; sb += b * wt; sw += wt;
                    }
                if (maxX < 0) return raw;
                double bw = maxX - minX + 1, bh = maxY - minY + 1;
                double coverage = opaque / (bw * bh);
                bool fullBleed = bw >= w * 0.86 && bh >= h * 0.86 && coverage > 0.82;
                var dom = Color.FromRgb((byte)Math.Min(255, sr / sw), (byte)Math.Min(255, sg / sw), (byte)Math.Min(255, sb / sw));

                // Many Store apps ship a plain white logo meant for a coloured tile: on a pale plate it vanishes.
                // Measure how light and how colourful the artwork itself is.
                double lum = 0, chroma = 0, n = 0;
                for (int i = 0; i < px.Length; i++)
                {
                    int c = px[i], a = (c >> 24) & 0xFF;
                    if (a < 120) continue;
                    double r = ((c >> 16) & 0xFF) * 255.0 / a, g = ((c >> 8) & 0xFF) * 255.0 / a, b = (c & 0xFF) * 255.0 / a;
                    lum += 0.3 * r + 0.6 * g + 0.1 * b;
                    chroma += Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                    n++;
                }
                bool lightArt = n > 0 && lum / n > 185 && chroma / n < 40;

                // macOS icon grid: the squircle fills ~80% of the canvas, sitting slightly high.
                double plate = S * 0.805, ox = (S - plate) / 2, oy = (S - plate) / 2 - S * 0.012;
                var squircle = Squircle(ox, oy, plate);

                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                {
                    // Soft drop shadow under the plate.
                    var shadowBrush = new RadialGradientBrush(Color.FromArgb(70, 0, 0, 0), Color.FromArgb(0, 0, 0, 0));
                    dc.DrawEllipse(shadowBrush, null, new Point(S / 2.0, oy + plate * 0.98), plate * 0.48, plate * 0.08);

                    dc.PushClip(squircle);
                    if (fullBleed)
                    {
                        // Icon already is a tile: just clip it into the squircle.
                        var crop = new CroppedBitmap(src, new Int32Rect(minX, minY, (int)bw, (int)bh));
                        dc.DrawImage(crop, new Rect(ox, oy, plate, plate));
                    }
                    else
                    {
                        // Light artwork gets a graphite plate (like macOS's dark icons), everything else a pale tint.
                        Color top, bottom;
                        if (lightArt)
                        {
                            top = Color.FromRgb(0x5A, 0x5A, 0x5E);
                            bottom = Color.FromRgb(0x2C, 0x2C, 0x2E);
                        }
                        else
                        {
                            top = Mix(dom, Colors.White, 0.86);
                            bottom = Mix(dom, Colors.White, 0.66);
                        }
                        dc.DrawRectangle(new LinearGradientBrush(top, bottom, 90), null, new Rect(ox, oy, plate, plate));

                        // Fit the original artwork at ~62% of the plate, with its own soft shadow.
                        double fit = plate * 0.62 / Math.Max(bw, bh);
                        double iw = bw * fit, ih = bh * fit;
                        var crop = new CroppedBitmap(src, new Int32Rect(minX, minY, (int)bw, (int)bh));
                        var rect = new Rect(S / 2.0 - iw / 2, oy + plate / 2 - ih / 2, iw, ih);
                        dc.PushOpacity(0.22);
                        dc.DrawImage(Silhouette(crop), new Rect(rect.X, rect.Y + plate * 0.025, iw, ih));
                        dc.Pop();
                        dc.DrawImage(crop, rect);
                    }

                    // Liquid-glass gloss: bright top sheen and a darker base.
                    var sheen = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
                    sheen.GradientStops.Add(new GradientStop(Color.FromArgb(95, 255, 255, 255), 0));
                    sheen.GradientStops.Add(new GradientStop(Color.FromArgb(18, 255, 255, 255), 0.45));
                    sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.55));
                    sheen.GradientStops.Add(new GradientStop(Color.FromArgb(30, 0, 0, 0), 1));
                    dc.DrawRectangle(sheen, null, new Rect(ox, oy, plate, plate));
                    dc.Pop();

                    // Glass rim: light catching the top-left edge, fading toward the bottom.
                    var rim = new LinearGradientBrush { StartPoint = new Point(0.2, 0), EndPoint = new Point(0.8, 1) };
                    rim.GradientStops.Add(new GradientStop(Color.FromArgb(230, 255, 255, 255), 0));
                    rim.GradientStops.Add(new GradientStop(Color.FromArgb(60, 255, 255, 255), 0.5));
                    rim.GradientStops.Add(new GradientStop(Color.FromArgb(140, 255, 255, 255), 1));
                    dc.DrawGeometry(null, new Pen(rim, 2.2), Squircle(ox + 1.1, oy + 1.1, plate - 2.2));
                    dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)), 1), squircle);
                }
                var rtb = new RenderTargetBitmap(S, S, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dv);
                rtb.Freeze();
                return rtb;
            }
            catch (Exception ex) { Program.Log(ex); return raw; }
        }

        private static BitmapSource Silhouette(BitmapSource src)
        {
            int w = src.PixelWidth, h = src.PixelHeight;
            var px = new int[w * h];
            src.CopyPixels(px, w * 4, 0);
            for (int i = 0; i < px.Length; i++) px[i] = px[i] & unchecked((int)0xFF000000);
            var bs = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, px, w * 4);
            bs.Freeze();
            return bs;
        }

        private static Color Mix(Color a, Color b, double t)
        {
            return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
        }

        /// <summary>Superellipse (n=5) — the continuous-curvature "squircle" shape (same one as Mac Look's own icon).</summary>
        public static Geometry Squircle(double x, double y, double size) { return AppIcon.Squircle(x, y, size); }
    }
}
