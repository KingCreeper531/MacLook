using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MacLook
{
    /// <summary>
    /// Quick Look, like a Mac: select a file in File Explorer and press Space to see it without opening it: photos,
    /// text and code, videos and music, folders, and a big preview with details for everything else.
    /// Space or Esc closes it; while it's open the arrow keys still move through the files and the preview follows.
    /// Only Space pressed in Explorer's file list is taken (never while renaming or typing in the address or search box).
    /// The keys come from Mac Look's one keyboard hook (WinKey), which runs on its own thread.
    /// </summary>
    internal static class QuickLook
    {
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint tid, ref GUITHREADINFO info);
        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint SendInput(uint n, INPUT[] inputs, int size);

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)]
        private struct GUITHREADINFO { public int cbSize, flags; public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret; public RECT rcCaret; }
        [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Explicit, Size = 40)] private struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public KEYBDINPUT ki; }

        private const int VK_SPACE = 0x20, VK_ESCAPE = 0x1B, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;

        private static QuickLookWindow window;
        private static volatile bool open;              // set on the UI thread, read by the keyboard hook's thread
        private static IntPtr shownFor, shownTab;       // the Explorer window (and tab) it's showing a file from
        private static bool spaceTaken, spaceHeld;      // hook thread only: Space is down, and that press was Quick Look's
        private static uint spaceTime;

        public static bool IsOpen { get { return open; } }
        internal static QuickLookWindow Window { get { return window; } }

        private static bool Down(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

        /// <summary>
        /// Called from the keyboard hook's own thread (WinKey) for every real key press; true swallows it.
        /// Never touches WPF here: anything visible is queued to the UI thread.
        /// </summary>
        internal static bool Key(uint vk, bool down, bool up, uint time, Dispatcher ui)
        {
            if (vk == VK_SPACE && up) { spaceHeld = false; return false; }
            if (!down || !Settings.QuickLook) return false;
            if (vk == VK_SPACE)
            {
                // Held down: Windows repeats the press every few dozen ms; it stays one press. (A swallowed press never
                // reaches the key state, so this is tracked here; a lost release only counts for a second.)
                bool repeat = spaceHeld && unchecked(time - spaceTime) < 1000;
                spaceHeld = true; spaceTime = time;
                if (repeat) return spaceTaken;
                spaceTaken = false;
            }
            bool ours = open && shownFor != IntPtr.Zero && GetForegroundWindow() == shownFor;
            if (open && !ours)
            {
                // You've moved on to something else: it just goes away, and the key does what it normally does.
                if (vk == VK_SPACE || vk == VK_ESCAPE) ui.BeginInvoke((Action)Close);
                return false;
            }
            bool mods = Down(VK_CONTROL) || Down(VK_MENU) || Down(VK_LWIN) || Down(VK_RWIN) || Down(VK_SHIFT);
            if (vk == VK_SPACE || vk == VK_ESCAPE)
            {
                if (mods && vk == VK_SPACE) return false;
                IntPtr fg, tab;
                bool list = ExplorerListFocused(out fg, out tab);
                if (ours)
                {
                    ui.BeginInvoke((Action)Close);
                    // Renaming, or typing in the search or address box: it closes, and the key still types.
                    return spaceTaken = list;
                }
                if (vk == VK_ESCAPE || !list) return false;
                ui.BeginInvoke((Action)(() => Toggle(fg, tab)));
                return spaceTaken = true;
            }
            if (!ours) return false;
            if (vk >= 0x21 && vk <= 0x28)   // PgUp/PgDn/End/Home/arrows move Explorer's selection: the preview follows
            {
                IntPtr fg = shownFor, tab = shownTab;
                ui.BeginInvoke((Action)(() =>
                {
                    var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
                    t.Tick += (s, e) => { t.Stop(); Follow(fg, tab); };
                    t.Start();
                }));
            }
            return false;
        }

        public static void Stop() { Close(); }

        private static string ClassOf(IntPtr h)
        {
            var sb = new StringBuilder(64);
            GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        /// <summary>File Explorer is in front and its file list (not rename, address or search) has the keyboard.</summary>
        private static bool ExplorerListFocused(out IntPtr fg, out IntPtr tab)
        {
            tab = IntPtr.Zero;
            fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || ClassOf(fg) != "CabinetWClass") return false;
            uint pid;
            uint tid = GetWindowThreadProcessId(fg, out pid);
            var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf(typeof(GUITHREADINFO)) };
            if (!GetGUIThreadInfo(tid, ref gti) || gti.hwndFocus == IntPtr.Zero) return false;
            if (ClassOf(gti.hwndFocus) != "DirectUIHWND") return false;
            bool inList = false;
            for (IntPtr h = GetParent(gti.hwndFocus); h != IntPtr.Zero; h = GetParent(h))
            {
                string c = ClassOf(h);
                if (c == "SHELLDLL_DefView") inList = true;
                else if (c == "ShellTabWindowClass") { tab = h; break; }
            }
            return inList;
        }

        private static void Toggle(IntPtr fg, IntPtr tab)
        {
            if (IsOpen) { Close(); return; }
            var sel = Selection(fg, tab);
            if (sel.Count == 0) { ResendSpace(); return; }   // nothing selected: Space does what it normally does
            Show(sel[0], sel.Count);
            shownFor = fg; shownTab = tab;
        }

        private static void Follow(IntPtr fg, IntPtr tab)
        {
            if (!IsOpen) return;
            var sel = Selection(fg, tab);
            if (sel.Count > 0 && !string.Equals(sel[0], window.Path, StringComparison.OrdinalIgnoreCase)) window.Load(sel[0], sel.Count);
        }

        private static void ResendSpace()
        {
            // Sent keys are marked injected, which the keyboard hook leaves alone.
            var down = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = VK_SPACE } };
            var up = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = VK_SPACE, dwFlags = 2 } };
            SendInput(2, new[] { down, up }, Marshal.SizeOf(typeof(INPUT)));
        }

        [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IServiceProvider { [PreserveSig] int QueryService(ref Guid sid, ref Guid iid, out IntPtr obj); }
        [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellBrowser { [PreserveSig] int GetWindow(out IntPtr hwnd); }

        /// <summary>The selected items' paths in that Explorer window (in the tab you're looking at, with tabs).</summary>
        internal static List<string> Selection(IntPtr fg, IntPtr tab)
        {
            var result = new List<string>();
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                foreach (dynamic w in shell.Windows())
                {
                    try
                    {
                        if (new IntPtr((long)w.HWND) != fg) continue;
                        if (tab != IntPtr.Zero && TabOf((object)w) != tab) continue;
                        foreach (dynamic it in w.Document.SelectedItems())
                        {
                            string p = it.Path;
                            if (!string.IsNullOrEmpty(p) && (File.Exists(p) || Directory.Exists(p))) result.Add(p);
                        }
                        break;
                    }
                    catch { }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            return result;
        }

        private static IntPtr TabOf(object browser)
        {
            var sp = browser as IServiceProvider;
            if (sp == null) return IntPtr.Zero;
            Guid sid = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"), iid = typeof(IShellBrowser).GUID;
            IntPtr p;
            if (sp.QueryService(ref sid, ref iid, out p) != 0 || p == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                var sb = (IShellBrowser)Marshal.GetObjectForIUnknown(p);
                IntPtr h;
                return sb.GetWindow(out h) == 0 ? h : IntPtr.Zero;
            }
            finally { Marshal.Release(p); }
        }

        /// <summary>Show a file (also used by the self-test, which has no Explorer).</summary>
        public static void Show(string path, int count = 1)
        {
            shownFor = IntPtr.Zero; shownTab = IntPtr.Zero;
            if (window == null) window = new QuickLookWindow();
            window.Load(path, count);
            window.Present();
            open = true;
        }

        public static void Close()
        {
            open = false;
            if (window != null) window.Dismiss();
        }
    }

    /// <summary>The Quick Look panel: a dark glass window with the file's name, "Open with …", and its preview.</summary>
    internal sealed class QuickLookWindow : Window
    {
        private static readonly string[] Pictures = { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".webp", ".heic", ".jfif" };
        private static readonly string[] Media = { ".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mkv", ".mp3", ".m4a", ".wav", ".wma", ".aac", ".flac" };
        private static readonly string[] Sounds = { ".mp3", ".m4a", ".wav", ".wma", ".aac", ".flac" };
        private static readonly string[] Texts =
        {
            ".txt", ".md", ".log", ".ini", ".cfg", ".conf", ".json", ".xml", ".yml", ".yaml", ".csv", ".tsv", ".cs", ".js", ".ts", ".tsx", ".jsx",
            ".py", ".java", ".c", ".h", ".cpp", ".hpp", ".go", ".rs", ".rb", ".php", ".lua", ".sh", ".ps1", ".bat", ".cmd", ".css", ".scss",
            ".html", ".htm", ".sql", ".toml", ".gitignore", ".editorconfig", ".reg", ".srt", ".vbs", ".kt", ".swift", ".gd", ".luau"
        };

        private readonly Border frame;
        private readonly TextBlock title, openWith;
        private readonly Grid body = new Grid();
        private readonly ScaleTransform zoom = new ScaleTransform(1, 1);
        private MediaElement media;
        private bool closing;

        public string Path { get; private set; }

        public QuickLookWindow()
        {
            Title = "Quick Look";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = false;   // Explorer keeps the keyboard, so arrows keep moving through files
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            FontFamily = new FontFamily(Theme.UiFont);
            Foreground = Brushes.White;

            var bar = new DockPanel { Height = 40, Background = Brushes.Transparent, LastChildFill = true };
            var close = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Margin = new Thickness(12, 0, 8, 0), Cursor = Cursors.Hand,
                Background = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)),
                Child = new TextBlock { Text = "✕", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            close.MouseLeftButtonUp += (s, e) => { e.Handled = true; QuickLook.Close(); };
            DockPanel.SetDock(close, Dock.Left);
            bar.Children.Add(close);
            var open = new Border
            {
                CornerRadius = new CornerRadius(7), Padding = new Thickness(11, 4, 11, 5), Margin = new Thickness(8, 0, 12, 0), Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255))
            };
            openWith = new TextBlock { FontSize = 12 };
            open.Child = openWith;
            open.MouseLeftButtonUp += (s, e) => { e.Handled = true; string p = Path; QuickLook.Close(); if (p != null) Launcher.Open(p); };
            DockPanel.SetDock(open, Dock.Right);
            bar.Children.Add(open);
            title = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            bar.Children.Add(title);
            bar.MouseLeftButtonDown += (s, e) => { try { DragMove(); } catch { } };

            var stack = new DockPanel();
            DockPanel.SetDock(bar, Dock.Top);
            stack.Children.Add(bar);
            stack.Children.Add(body);
            frame = new Border
            {
                CornerRadius = new CornerRadius(14), ClipToBounds = true, Child = stack, Margin = new Thickness(30),
                Background = new SolidColorBrush(Color.FromArgb(236, 30, 30, 32)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), BorderThickness = new Thickness(0.8),
                Effect = new DropShadowEffect { BlurRadius = 40, ShadowDepth = 10, Direction = 270, Opacity = 0.45 },
                RenderTransform = zoom, RenderTransformOrigin = new Point(0.5, 0.5)
            };
            Content = frame;
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape || e.Key == Key.Space) { e.Handled = true; QuickLook.Close(); } };
        }

        private static Rect Work { get { return SystemParameters.WorkArea; } }

        public void Load(string path, int count)
        {
            StopMedia();
            Path = path;
            body.Children.Clear();
            string name = System.IO.Path.GetFileName(path.TrimEnd('\\'));
            if (string.IsNullOrEmpty(name)) name = path;
            title.Text = count > 1 ? name + "  (1 of " + count + ")" : name;
            bool dir = Directory.Exists(path);
            string ext = dir ? "" : System.IO.Path.GetExtension(path).ToLowerInvariant();
            string app = dir ? null : Associated(path);
            openWith.Text = dir ? "Open in File Explorer" : app != null ? "Open with " + app : "Open";
            title.MaxWidth = 520;
            UIElement view = null;
            try
            {
                if (dir) view = Details(path, true);
                else if (Pictures.Contains(ext)) view = Picture(path);
                else if (Media.Contains(ext)) view = Player(path, Sounds.Contains(ext));
                else if (Texts.Contains(ext) || LooksLikeText(path)) view = TextView(path);
            }
            catch (Exception ex) { Program.Log(ex); view = null; }
            body.Children.Add(view ?? Details(path, false));
            if (IsVisible) { UpdateLayout(); Center(); }
        }

        private UIElement Picture(string path)
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.UriSource = new Uri(path);
            bi.DecodePixelWidth = (int)Math.Min(2400, Work.Width);
            bi.EndInit();
            bi.Freeze();
            double maxW = Work.Width * 0.72, maxH = Work.Height * 0.78 - 40;
            double k = Math.Min(1, Math.Min(maxW / bi.Width, maxH / bi.Height));
            double w = Math.Max(320, bi.Width * k), h = Math.Max(200, bi.Height * k);
            var img = new Image { Source = bi, Stretch = Stretch.Uniform, Width = w, Height = h };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }

        private UIElement Player(string path, bool sound)
        {
            media = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close, Source = new Uri(path), Stretch = Stretch.Uniform };
            var host = new Grid { Width = sound ? 420 : Work.Width * 0.6, Height = sound ? 300 : Work.Width * 0.6 * 9 / 16, Background = Brushes.Black };
            if (sound)
            {
                host.Background = Brushes.Transparent;
                var art = new Image { Width = 180, Height = 180, Source = IconLoader.Thumb(path, 256), Margin = new Thickness(0, 0, 0, 30) };
                host.Children.Add(art);
                host.Children.Add(new TextBlock { Text = "Playing…", Opacity = 0.6, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 18) });
            }
            host.Children.Add(media);
            bool playing = true;
            host.MouseLeftButtonUp += (s, e) => { if (media == null) return; if (playing) media.Pause(); else media.Play(); playing = !playing; };
            if (!Program.Headless) media.Play();
            return host;
        }

        private UIElement TextView(string path)
        {
            string text;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs, Encoding.UTF8, true))
            {
                var buf = new char[200000];
                int n = r.ReadBlock(buf, 0, buf.Length);
                text = new string(buf, 0, n);
                if (!r.EndOfStream) text += "\n…";
            }
            var tb = new TextBox
            {
                Text = text, IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 13,
                Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E)), Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xEA)),
                BorderThickness = new Thickness(0), Padding = new Thickness(16, 12, 16, 12), Focusable = false,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Width = Math.Min(860, Work.Width * 0.6), Height = Math.Min(640, Work.Height * 0.7)
            };
            return tb;
        }

        /// <summary>Everything else (and folders): a big preview, the kind, size and dates, like the Mac's.</summary>
        private UIElement Details(string path, bool dir)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(36, 22, 44, 40) };
            var img = new Image { Width = 160, Height = 160, Stretch = Stretch.Uniform, Source = IconLoader.Thumb(path, 256), Margin = new Thickness(0, 0, 28, 0) };
            img.Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Direction = 270, Opacity = 0.35 };
            row.Children.Add(img);
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 380 };
            string name = System.IO.Path.GetFileName(path.TrimEnd('\\'));
            info.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(name) ? path : name, FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
            info.Children.Add(Faint(Kind(path, dir)));
            try
            {
                if (dir)
                {
                    int n = 0;
                    try { n = new DirectoryInfo(path).EnumerateFileSystemInfos().Count(f => (f.Attributes & FileAttributes.Hidden) == 0); } catch { }
                    info.Children.Add(Faint(n == 1 ? "1 item" : n.ToString("N0") + " items"));
                    info.Children.Add(Faint("Modified " + When(Directory.GetLastWriteTime(path))));
                }
                else
                {
                    var fi = new FileInfo(path);
                    info.Children.Add(Faint(Size(fi.Length)));
                    info.Children.Add(Faint("Modified " + When(fi.LastWriteTime)));
                }
            }
            catch { }
            row.Children.Add(info);
            return row;
        }

        private static TextBlock Faint(string s) { return new TextBlock { Text = s, FontSize = 13, Opacity = 0.62, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap }; }

        internal static string Size(long b)
        {
            var ci = System.Globalization.CultureInfo.CurrentCulture;
            if (b < 1000) return b + " bytes";
            if (b < 1000 * 1000) return (b / 1000.0).ToString("0", ci) + " KB";
            if (b < 1000L * 1000 * 1000) return (b / 1e6).ToString("0.#", ci) + " MB";
            return (b / 1e9).ToString("0.##", ci) + " GB";
        }

        private static string When(DateTime t)
        {
            string time = Region.Time(t);
            if (t.Date == DateTime.Today) return "Today at " + time;
            if (t.Date == DateTime.Today.AddDays(-1)) return "Yesterday at " + time;
            return Region.MonthDay(t, false, System.Globalization.CultureInfo.InvariantCulture) + (t.Year != DateTime.Now.Year ? ", " + t.Year : "") + " at " + time;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string path, uint attrs, ref SHFILEINFO info, uint size, uint flags);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO { public IntPtr hIcon; public int iIcon; public uint attrs; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string name; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string type; }

        /// <summary>Windows' own name for the kind of file ("PDF Document", "ZIP archive").</summary>
        private static string Kind(string path, bool dir)
        {
            if (dir) return "Folder";
            var info = new SHFILEINFO();
            const uint SHGFI_TYPENAME = 0x400, SHGFI_USEFILEATTRIBUTES = 0x10;
            if (SHGetFileInfo(path, 0x80, ref info, (uint)Marshal.SizeOf(typeof(SHFILEINFO)), SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES) != IntPtr.Zero && !string.IsNullOrEmpty(info.type))
                return Readable(info.type);
            string ext = System.IO.Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
            return ext.Length > 0 ? ext + " File" : "Document";
        }

        /// <summary>Some PCs hand back a type's internal name ("CompressedFolder"): space it out like a real one.</summary>
        internal static string Readable(string type)
        {
            if (type.IndexOf(' ') >= 0 || !System.Text.RegularExpressions.Regex.IsMatch(type, "^[A-Za-z]+$")) return type;
            return System.Text.RegularExpressions.Regex.Replace(type, "(?<=[a-z])(?=[A-Z])", " ");
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int AssocQueryString(int flags, int str, string assoc, string extra, StringBuilder outStr, ref uint len);

        /// <summary>The app that opens this file ("Photos", "Notepad"), for the "Open with" button; null when none is set up.</summary>
        private static string Associated(string path)
        {
            try
            {
                string ext = System.IO.Path.GetExtension(path);
                if (string.IsNullOrEmpty(ext)) return null;
                var sb = new StringBuilder(260);
                uint len = (uint)sb.Capacity;
                // IGNOREUNKNOWN: a type nothing is set up for fails, instead of naming Windows' "pick an app" dialog.
                if (AssocQueryString(0x400 /* ASSOCF_INIT_IGNOREUNKNOWN */, 4 /* ASSOCSTR_FRIENDLYAPPNAME */, ext, null, sb, ref len) == 0 && sb.Length > 0) return sb.ToString();
            }
            catch { }
            return null;
        }

        /// <summary>Small files with no zero bytes in their first 4 KB read as text (configs, notes, scripts without a known ending).</summary>
        private static bool LooksLikeText(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (fi.Length == 0 || fi.Length > 4 * 1024 * 1024) return false;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var buf = new byte[4096];
                    int n = fs.Read(buf, 0, buf.Length);
                    for (int i = 0; i < n; i++) if (buf[i] == 0) return false;
                    return n > 0;
                }
            }
            catch { return false; }
        }

        private void Center()
        {
            var w = Work;
            Left = w.Left + (w.Width - ActualWidth) / 2;
            Top = w.Top + (w.Height - ActualHeight) / 2;
        }

        /// <summary>Zooms up out of the middle of the screen, like the Mac's.</summary>
        public void Present()
        {
            closing = false;
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            if (!IsVisible) Show();
            UpdateLayout();
            Center();
            var ease = new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut };
            zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
        }

        public void Dismiss()
        {
            if (!IsVisible || closing) return;
            closing = true;
            StopMedia();
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.9, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.9, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140));
            fade.Completed += (s, e) => { if (closing) { Hide(); body.Children.Clear(); Path = null; } };
            BeginAnimation(OpacityProperty, fade);
        }

        private void StopMedia()
        {
            if (media == null) return;
            try { media.Stop(); media.Close(); } catch { }
            media = null;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            // Never takes the keyboard from Explorer (clicks on its buttons still work).
            var h = new WindowInteropHelper(this).Handle;
            long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));
        }
    }
}
