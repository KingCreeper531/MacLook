using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace MacLook
{
    internal class AppEntry
    {
        public string Name, Path;
        public bool Custom;     // added by the user (an .exe / .lnk), not from the shell's Apps folder

        /// <summary>Shell target used to launch it and to look up its icon.</summary>
        public string Key { get { return Custom ? Path : "shell:AppsFolder\\" + Path; } }
        public string Id { get { return Key.ToLowerInvariant(); } }
    }

    /// <summary>Your Launchpad layout: pinned apps, hidden apps, custom order, renames, usage and extra apps.</summary>
    internal static class LaunchpadPrefs
    {
        private static readonly string FilePath = System.IO.Path.Combine(Config.Dir, "launchpad.txt");
        public static readonly HashSet<string> Hidden = new HashSet<string>();
        public static readonly List<string> Pinned = new List<string>();
        public static readonly List<string> Order = new List<string>();
        public static readonly Dictionary<string, string> Names = new Dictionary<string, string>();
        public static readonly Dictionary<string, int> Uses = new Dictionary<string, int>();
        public static readonly List<AppEntry> Customs = new List<AppEntry>();

        public static void Load()
        {
            Hidden.Clear(); Pinned.Clear(); Order.Clear(); Names.Clear(); Uses.Clear(); Customs.Clear();
            string[] lines;
            try
            {
                if (!File.Exists(FilePath)) return;
                lines = File.ReadAllLines(FilePath);
            }
            catch (Exception ex) { Program.Log(ex); return; }   // unreadable: start with defaults rather than fail start-up
            foreach (var line in lines)
            {
                var p = line.Split('\t');
                if (p.Length < 2 || p[1].Length == 0) continue;
                switch (p[0])
                {
                    case "hide": Hidden.Add(p[1]); break;
                    case "pin": if (!Pinned.Contains(p[1])) Pinned.Add(p[1]); break;
                    case "order": Order.Add(p[1]); break;
                    case "name": if (p.Length > 2) Names[p[1]] = p[2]; break;
                    case "uses": int n; if (p.Length > 2 && int.TryParse(p[2], out n)) Uses[p[1]] = n; break;
                    case "custom":
                        if (p.Length > 2 && !Customs.Any(c => string.Equals(c.Path, p[1], StringComparison.OrdinalIgnoreCase)))
                            Customs.Add(new AppEntry { Path = p[1], Name = p[2], Custom = true });
                        break;
                }
            }
        }

        /// <summary>Tabs and line breaks would split a saved line; keep every field on its line.</summary>
        private static string Clean(string s)
        {
            return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Config.Dir);
                var lines = new List<string>();
                lines.AddRange(Hidden.Select(k => "hide\t" + Clean(k)));
                lines.AddRange(Pinned.Select(k => "pin\t" + Clean(k)));
                lines.AddRange(Order.Select(k => "order\t" + Clean(k)));
                lines.AddRange(Names.Select(kv => "name\t" + Clean(kv.Key) + "\t" + Clean(kv.Value)));
                lines.AddRange(Uses.Select(kv => "uses\t" + Clean(kv.Key) + "\t" + kv.Value));
                lines.AddRange(Customs.Select(c => "custom\t" + Clean(c.Path) + "\t" + Clean(c.Name)));
                File.WriteAllLines(FilePath, lines.ToArray());
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static void Reset()
        {
            Hidden.Clear(); Pinned.Clear(); Order.Clear(); Names.Clear();
            Save();
        }
    }

    /// <summary>Every installed app (desktop and Store), read from the shell's Apps folder, plus ones you add.</summary>
    internal static class AppCatalog
    {
        private static readonly object sync = new object();
        private static List<AppEntry> apps = new List<AppEntry>();
        private static volatile bool loaded;
        /// <summary>The background scan of installed apps has finished (it is set from that thread).</summary>
        public static bool Loaded { get { return loaded; } }

        public static List<AppEntry> Apps { get { lock (sync) return apps; } }

        /// <summary>Installed apps plus custom ones, hidden ones included.</summary>
        public static List<AppEntry> All { get { return Apps.Concat(LaunchpadPrefs.Customs).ToList(); } }

        public static string DisplayName(AppEntry a)
        {
            string n;
            return LaunchpadPrefs.Names.TryGetValue(a.Id, out n) ? n : a.Name;
        }

        public static void Load()
        {
            LaunchpadPrefs.Load();
            // Apps your Launchpad layout already refers to (pinned, hidden, renamed, used, own icon).
            var known = new HashSet<string>(LaunchpadPrefs.Pinned.Concat(LaunchpadPrefs.Hidden).Concat(LaunchpadPrefs.Names.Keys).Concat(LaunchpadPrefs.Uses.Keys));
            IconStyler.HasCustom("");   // read the custom-icon list here, not first on the loading thread
            Func<AppEntry, bool> isKnown = a => known.Contains(a.Id) || IconStyler.HasCustom(a.Key);
            var t = new Thread(() =>
            {
                var list = new List<AppEntry>();
                var gone = new List<string>();
                try
                {
                    Type st = Type.GetTypeFromProgID("Shell.Application");
                    dynamic shell = Activator.CreateInstance(st);
                    dynamic folder = shell.NameSpace("shell:AppsFolder");
                    foreach (dynamic item in folder.Items())
                    {
                        string name = item.Name;
                        string path = item.Path;
                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path)) continue;
                        if (name.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                        if (path.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                        if (Leftover(path)) { gone.Add(name); continue; }   // the app it opened has been uninstalled
                        list.Add(new AppEntry { Name = name, Path = path });
                    }
                }
                catch (Exception ex) { Program.Log(ex); }
                if (gone.Count > 0) Program.Log("Launchpad leaves out " + gone.Count + " shortcuts to uninstalled apps: " + string.Join(" | ", gone.ToArray()));
                // One entry per name and per id (two shortcuts can point at the same app; a repeated id
                // would put the same cached tile into Launchpad twice).
                try
                {
                    // Same name twice: keep the one your layout already uses, else the Store copy, the one Windows
                    // keeps up to date. (Claude's old installer leaves a shortcut behind with no icon.)
                    list = list.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                               .Select(g => g.OrderBy(a => isKnown(a) ? 0 : 1).ThenBy(a => a.Path.Contains("!") ? 0 : 1).First())
                               .GroupBy(a => a.Id).Select(g => g.First())
                               .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
                    lock (sync) apps = list;
                }
                catch (Exception ex) { Program.Log(ex); }
                finally { loaded = true; }   // even on failure, so Launchpad stops saying "Loading apps…"
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }

        private static HashSet<string> steamInstalled;

        /// <summary>
        /// A Start menu shortcut whose app is gone: Windows (and Steam, Google Play Games) leave these behind
        /// after an uninstall, and they only show a blank icon and fail to open. Checked where it can be:
        /// a file that no longer exists, a Steam game no library has installed, a Play Games app whose icon
        /// Play Games has removed. Anything else (Ubisoft, Epic, Store apps...) is kept.
        /// </summary>
        private static bool Leftover(string path)
        {
            try
            {
                // A plain file path (D:\Games\x.exe), not an app id or a URL. A drive that isn't there right now
                // (USB, network) may come back, so only a missing file on a present drive counts.
                if (path.Length > 3 && path[1] == ':' && path[2] == '\\')
                    return !File.Exists(path) && !Directory.Exists(path) && Directory.Exists(System.IO.Path.GetPathRoot(path));
                // A launcher link (steam://, uplay://, googleplaygames://...) that nothing on this PC can open any
                // more: the launcher itself was uninstalled.
                int sep = path.IndexOf("://", StringComparison.Ordinal);
                if (sep > 1)
                {
                    using (var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(path.Substring(0, sep)))
                        if (key == null) return true;
                }
                if (path.StartsWith("uplay://launch/", StringComparison.OrdinalIgnoreCase))
                {
                    // Ubisoft Connect lists each installed game under Installs\<id>.
                    string id = path.Substring("uplay://launch/".Length).Split('/')[0];
                    using (var installs = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs"))
                    using (var launcher = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher"))
                    {
                        if (launcher != null && (installs == null || installs.OpenSubKey(id) == null)) return true;
                    }
                }
                if (path.StartsWith("steam://rungameid/", StringComparison.OrdinalIgnoreCase))
                {
                    string id = path.Substring("steam://rungameid/".Length).Split('/', '?')[0];
                    ulong n;
                    // Non-Steam games added to Steam get 64-bit ids with no manifest: keep those.
                    if (!ulong.TryParse(id, out n) || n > uint.MaxValue) return false;
                    var installed = SteamInstalled();
                    return installed != null && !installed.Contains(id);
                }
                if (path.StartsWith("googleplaygames://launch/", StringComparison.OrdinalIgnoreCase))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(path, @"[?&]id=([^&]+)");
                    if (!m.Success) return false;
                    string cache = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Play Games\image_cache");
                    return Directory.Exists(cache) && !File.Exists(System.IO.Path.Combine(cache, m.Groups[1].Value + ".appicon.ico"));
                }
            }
            catch { }
            return false;
        }

        /// <summary>App ids of Steam games installed in any Steam library (null if Steam isn't found).</summary>
        private static HashSet<string> SteamInstalled()
        {
            if (steamInstalled != null) return steamInstalled;
            try
            {
                string steam = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
                if (string.IsNullOrEmpty(steam) || !Directory.Exists(steam)) return null;
                var libs = new List<string> { System.IO.Path.Combine(steam, "steamapps") };
                string vdf = System.IO.Path.Combine(steam, @"steamapps\libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        libs.Add(System.IO.Path.Combine(m.Groups[1].Value.Replace(@"\\", @"\"), "steamapps"));
                var ids = new HashSet<string>();
                foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!Directory.Exists(lib)) continue;
                    foreach (var f in Directory.GetFiles(lib, "appmanifest_*.acf"))
                        ids.Add(System.IO.Path.GetFileNameWithoutExtension(f).Substring("appmanifest_".Length));
                }
                steamInstalled = ids;
            }
            catch (Exception ex) { Program.Log(ex); }
            return steamInstalled;
        }

        private static readonly string[] JunkExtensions = { ".chm", ".txt", ".htm", ".html", ".url", ".pdf", ".rtf", ".md", ".doc", ".docx", ".xml", ".ini", ".log", ".hlp", ".bat", ".cmd", ".ps1", ".vbs", ".ahk", ".py", ".pyw" };
        private static readonly string[] AdminExtensions = { ".msc", ".cpl" };
        private static readonly string[] JunkWords =
        {
            "uninstall", "readme", "read me", "documentation", "website", "web site", "release notes",
            "changelog", "install additional tools", "module docs", "tools for ", "developer command prompt",
            "developer powershell", "debuggable", "app cert kit", "application verifier", "gpuview", "online documentation", "pydoc",
            "native tools command prompt", "cross tools command prompt", "software development kit", "windows performance analyzer",
            "windows performance recorder", "dedicated server", "troubleshooter", "support center", "convert .ahk", "install manager"
        };
        /// <summary>
        /// Programmer helpers that come with Python, Node.js and friends: the bare interpreter consoles (“Python 3.12 (64-bit)”,
        /// “Node.js”), IDLE, and Start-menu leftovers like “New folder”. Nobody opens these from Spotlight.
        /// </summary>
        private static readonly System.Text.RegularExpressions.Regex JunkNames = new System.Text.RegularExpressions.Regex(
            @"^(idle|pydoc|python|pythonw|py) \(python|^python( \d+(\.\d+)*)?( \((32|64)-bit\))?$|^python launcher|^node\.js( command prompt)?$" +
            @"|^new folder( \(\d+\))?$|^support$|^setup$|^.+ setup$" +
            // Whole words only, so "Sampler", "HelpDesk" or "Manual Camera" stay: "7-Zip Help", "Python 3.14 Manuals",
            // "Sample UWP Apps", "License", "Git FAQs" go.
            @"|\bhelp( file)?$|\bmanuals?( \(.*\))?$|\bsamples?\b|\blicen[sc]e\b|\bfaqs?\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>
        /// Never worth showing in Launchpad or Spotlight: help files, manuals, websites, uninstallers, installers, samples,
        /// programmer consoles. (Settings → Launchpad → “Show system tools and documents” brings them back.)
        /// </summary>
        public static bool IsJunk(AppEntry a)
        {
            if (a.Custom) return false;
            string name = a.Name.ToLowerInvariant().Trim();
            string path = a.Path.ToLowerInvariant();
            foreach (var ext in JunkExtensions) if (path.EndsWith(ext)) return true;
            foreach (var w in JunkWords) if (name.Contains(w)) return true;
            if (JunkNames.IsMatch(name)) return true;
            return false;
        }

        /// <summary>Windows' admin consoles (Event Viewer, Registry Editor…): real tools, so Spotlight finds them, but not Launchpad apps.</summary>
        public static bool IsSystemTool(AppEntry a)
        {
            if (a.Custom) return false;
            string name = a.Name.ToLowerInvariant().Trim();
            string path = a.Path.ToLowerInvariant();
            foreach (var ext in AdminExtensions) if (path.EndsWith(ext)) return true;
            foreach (var t in SystemTools) if (name == t) return true;
            return false;
        }
        private static readonly string[] SystemTools =
        {
            "component services", "computer management", "event viewer", "iscsi initiator", "odbc data sources", "performance monitor",
            "print management", "local security policy", "resource monitor", "services", "system configuration", "system information",
            "task scheduler", "registry editor", "recovery drive", "defragment and optimize drives", "disk cleanup", "windows memory diagnostic",
            "steps recorder", "character map", "windows tools", "windows media player legacy", "hyper-v manager", "hyper-v quick create",
            "msix packaging tool", "windows fax and scan", "windows powershell ise", "windows powershell (x86)", "windows powershell ise (x86)",
            "odbc data sources (32-bit)", "odbc data sources (64-bit)", "math input panel", "xps viewer", "quick assist", "run"
        };

        /// <summary>
        /// Launchpad shows real apps only: no help files, manuals, websites, uninstallers or admin consoles.
        /// (Admin consoles are still searchable in Spotlight; junk is not.)
        /// </summary>
        public static bool IsRealApp(AppEntry a)
        {
            return !IsJunk(a) && !IsSystemTool(a);
        }

        /// <summary>What Spotlight searches: everything but junk (or everything, with “Show system tools and documents” on).</summary>
        public static bool InSpotlight(AppEntry a)
        {
            return Settings.LaunchpadShowAll || !IsJunk(a);
        }
        public static int Score(string name, string q)
        {
            if (q.Length == 0) return 1;
            if (name.Equals(q, StringComparison.OrdinalIgnoreCase)) return 100;
            if (name.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 80;
            foreach (var word in name.Split(' ', '-', '.', '(', ')'))
                if (word.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 60;
            string initials = new string(name.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(w => w[0]).ToArray());
            if (q.Length >= 2 && initials.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 50;
            if (name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return 30;
            return 0;
        }

        public static void Launch(AppEntry a)
        {
            int n;
            LaunchpadPrefs.Uses.TryGetValue(a.Id, out n);
            LaunchpadPrefs.Uses[a.Id] = n + 1;
            LaunchpadPrefs.Save();
            // Windows' Settings app: open Mac Look's System Settings instead, like the Dock and the Apple menu do.
            if (Settings.MacSettingsForWindows && a.Key.IndexOf("immersivecontrolpanel", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Program.SettingsWin.Open("General");
                return;
            }
            // Let Launchpad / Spotlight finish fading so they are not in the "before" picture.
            bool overlayUp = (Program.Launchpad != null && Program.Launchpad.IsVisible) || (Program.Spotlight != null && Program.Spotlight.IsVisible);
            Launcher.Later(overlayUp ? 230 : 1, () =>
            {
                var b = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
                WindowAnimator.ExpectLaunch(new Rect(b.Left + b.Width / 2.0 - 60, b.Top + b.Height / 2.0 - 60, 120, 120));
                Launcher.Open(a.Key);
            });
        }

        /// <summary>Visible apps in Launchpad order: pinned first, then by the chosen sort.</summary>
        public static void Arrange(out List<AppEntry> pinned, out List<AppEntry> rest)
        {
            var all = All.Where(a => !LaunchpadPrefs.Hidden.Contains(a.Id) && (Settings.LaunchpadShowAll || IsRealApp(a))).ToList();
            var byId = new Dictionary<string, AppEntry>();
            foreach (var a in all) byId[a.Id] = a;
            pinned = LaunchpadPrefs.Pinned.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
            var pinnedSet = new HashSet<string>(pinned.Select(a => a.Id));
            var others = all.Where(a => !pinnedSet.Contains(a.Id));
            switch (Settings.LaunchpadSort)
            {
                case "used":
                    rest = others.OrderByDescending(a => { int n; LaunchpadPrefs.Uses.TryGetValue(a.Id, out n); return n; })
                                 .ThenBy(a => DisplayName(a), StringComparer.OrdinalIgnoreCase).ToList();
                    break;
                case "custom":
                    var idx = new Dictionary<string, int>();
                    for (int i = 0; i < LaunchpadPrefs.Order.Count; i++) idx[LaunchpadPrefs.Order[i]] = i;
                    rest = others.OrderBy(a => { int i; return idx.TryGetValue(a.Id, out i) ? i : int.MaxValue; })
                                 .ThenBy(a => DisplayName(a), StringComparer.OrdinalIgnoreCase).ToList();
                    break;
                default:
                    rest = others.OrderBy(a => DisplayName(a), StringComparer.OrdinalIgnoreCase).ToList();
                    break;
            }
        }
    }

    /// <summary>
    /// Full-screen app grid over a frosted copy of the desktop (the Mac stand-in for Start).
    /// Like macOS Launchpad it shows pages of a fixed grid (7 × 5 on a typical screen) that slide sideways,
    /// with page dots at the bottom and a search field at the top.
    /// </summary>
    internal class LaunchpadWindow : Window
    {
        private readonly Grid root;
        private readonly Grid content;
        private readonly Border pill;
        private readonly TextBox search;
        private readonly TextBlock placeholder;
        private readonly Grid viewport;     // the page area between the search field and the dots
        private readonly Canvas strip;      // every page side by side; only its transform moves when paging
        private readonly TranslateTransform slide = new TranslateTransform();
        private readonly StackPanel dots;
        private readonly Dictionary<string, FrameworkElement> tiles = new Dictionary<string, FrameworkElement>();
        private List<AppEntry> visible = new List<AppEntry>();
        private int pinnedCount;            // how many of `visible` are pinned (they come first)
        private DateTime lastHidden;
        private bool closing;
        private int openCount;
        private const int LoadPollMs = 400;
        private readonly Image backdrop;

        // Pages. Each page is an empty panel until it comes into view; then its tiles are put in.
        private class Page
        {
            public Grid Panel;
            public UniformGrid Cells;
            public int Start, Count;
            public bool Built;
        }
        private readonly List<Page> pages = new List<Page>();
        private int page;                   // the page shown (or being slid to)
        private int pageBeforeSearch;
        private bool searching, quietSearch, keepPage;

        // Grid geometry, worked out from the screen size and the chosen icon size.
        private int cols = 7, rows = 5;
        private double pageW = 1, pageH = 1, cellW = 1, cellH = 1;
        private const double TopH = 106;    // search field and the space under it
        private const double BottomH = 72;  // the band holding the page dots
        private int PerPage { get { return cols * rows; } }

        // Page slide: a spring stepped on real time, so it can be redirected mid-way (drag, keys, wheel).
        private bool sliding;
        private double springTo, springE0, springV0;
        private readonly System.Diagnostics.Stopwatch springClock = new System.Diagnostics.Stopwatch();
        private const double Zeta = 0.8, Omega = 19;   // settles in about 350 ms with a slight overshoot

        // Wheel: one page per burst of notches (or per trackpad swipe).
        private DateTime lastWheel;
        private bool wheelSpent;
        private int wheelAcc;
        private const int WM_MOUSEHWHEEL = 0x020E;

        // Dragging the empty background sideways.
        private bool bgPress, bgDragging;
        private Point bgStart;
        private double bgBase, bgLastX, bgVel;
        private DateTime bgLastT;

        // While dragging an app: hold it near a screen edge to flip pages.
        private DispatcherTimer edgeTimer;
        private int edgeDir;
        private DateTime edgeSince;
        private const double EdgeZone = 70;

        // drag to rearrange
        private AppEntry pressed;
        private Point pressPoint;
        private bool dragged;

        private double IconSize { get { return Settings.LaunchpadIconSize; } }

        public LaunchpadWindow()
        {
            Title = "Launchpad";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            Background = Brushes.Black;
            FontFamily = new FontFamily(Theme.UiFont);
            Foreground = Brushes.White;

            // The whole window takes drops, so dragging an app anywhere (search band, dots band) tracks the screen edges.
            root = new Grid { Background = Brushes.Transparent, AllowDrop = true };
            backdrop = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
            root.Children.Add(backdrop);
            content = new Grid();
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(TopH) });
            content.RowDefinitions.Add(new RowDefinition());
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(BottomH) });

            // Search field: a frosted pill, centred at the top.
            pill = new Border
            {
                Width = 260, Height = 34, CornerRadius = new CornerRadius(17), Margin = new Thickness(0, 46, 0, 0),
                Background = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top
            };
            var pg = new Grid();
            var glass = new TextBlock
            {
                Text = "", FontFamily = new FontFamily(Theme.IconFont), FontSize = 13, Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0)
            };
            search = new TextBox
            {
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = Brushes.White,
                CaretBrush = Brushes.White, FontSize = 14, VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(32, 0, 12, 0), FocusVisualStyle = null,
                AllowDrop = false   // an app dragged over it must not type its id into the field
            };
            placeholder = new TextBlock { Text = "Search", FontSize = 14, Opacity = 0.6, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(34, 0, 0, 0) };
            search.TextChanged += (s, e) =>
            {
                placeholder.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (!quietSearch) SearchChanged();
            };
            pg.Children.Add(glass);
            pg.Children.Add(search);
            pg.Children.Add(placeholder);
            pill.Child = pg;
            content.Children.Add(pill);

            // Pages sit side by side on a canvas (which never clips them) and slide together.
            viewport = new Grid { Background = Brushes.Transparent, AllowDrop = true };
            strip = new Canvas { RenderTransform = slide };
            viewport.Children.Add(strip);
            Grid.SetRow(viewport, 1);
            content.Children.Add(viewport);

            dots = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(dots, 2);
            content.Children.Add(dots);

            root.Children.Add(content);
            Content = root;

            // Tiles and dots handle their own clicks, so anything that reaches here (outside the search field)
            // is the empty background: click it to close, drag it sideways to change page.
            root.MouseLeftButtonDown += (s, e) =>
            {
                if (Within(e.OriginalSource as DependencyObject, pill)) return;
                bgPress = true;
                bgDragging = false;
                bgStart = e.GetPosition(root);
                bgLastX = bgStart.X;
                bgLastT = DateTime.UtcNow;
                bgVel = 0;
                root.CaptureMouse();
            };
            root.MouseMove += (s, e) => { if (bgPress) BackgroundDrag(e.GetPosition(root).X); };
            root.MouseLeftButtonUp += (s, e) =>
            {
                if (!bgPress) return;
                bgPress = false;
                root.ReleaseMouseCapture();
                // A drag that moved the pages is not a click: never close at the end of one.
                if (bgDragging) { bgDragging = false; EndBackgroundDrag(); e.Handled = true; return; }
                Dismiss();
            };
            root.LostMouseCapture += (s, e) =>
            {
                // Something else took the mouse mid-drag (a menu, another window): settle on the nearest page.
                if (!bgPress) return;
                bgPress = false;
                if (bgDragging) { bgDragging = false; EndBackgroundDrag(); }
            };
            root.MouseRightButtonUp += (s, e) =>
            {
                if (!Within(e.OriginalSource as DependencyObject, pill)) BackgroundMenu();
            };

            PreviewMouseWheel += (s, e) => { e.Handled = true; Wheel(-e.Delta); };   // down (or Shift+down) = next page
            PreviewDragOver += (s, e) => DragEdge(e.GetPosition(root).X);
            PreviewKeyDown += (s, e) =>
            {
                bool typing = search.Text.Length > 0;   // then Left/Right move the caret
                if (e.Key == Key.Escape)
                {
                    if (typing) search.Text = ""; else Dismiss();   // Esc clears the search first, then closes
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter && visible.Count > 0) { var a = visible[0]; Dismiss(); AppCatalog.Launch(a); e.Handled = true; }
                else if (e.Key == Key.PageDown || (e.Key == Key.Right && !typing)) { SlideTo(page + 1, 0); e.Handled = true; }
                else if (e.Key == Key.PageUp || (e.Key == Key.Left && !typing)) { SlideTo(page - 1, 0); e.Handled = true; }
            };
            Deactivated += (s, e) => { if (!busy) Dismiss(); };
        }

        private bool busy;   // true while a dialog of ours is open on top of Launchpad

        /// <summary>Horizontal wheel / trackpad sideways scroll only reaches us as a raw window message.</summary>
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var src = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            if (src != null) src.AddHook(WndProc);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_MOUSEHWHEEL)
            {
                // High word of wParam, signed; ToInt32() would overflow on x64 for a negative delta.
                int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                Wheel(delta);   // right (fingers swiping left) = next page
                handled = true;
            }
            return IntPtr.Zero;
        }

        private static bool Within(DependencyObject d, DependencyObject ancestor)
        {
            while (d != null)
            {
                if (d == ancestor) return true;
                d = (d is Visual || d is System.Windows.Media.Media3D.Visual3D) ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return false;
        }

        public void Toggle()
        {
            if (IsVisible) { Dismiss(); return; }
            if ((DateTime.Now - lastHidden).TotalMilliseconds < 300) return;
            Open();
        }

        /// <summary>Number of pages Launchpad shows (or would show if opened now).</summary>
        public int PageCount
        {
            get
            {
                if (IsVisible) return pages.Count;
                ComputeGrid();
                int pc;
                return PagesFor(Items("", out pc).Count);   // opening clears the search
            }
        }

        /// <summary>Show page `p` (0-based). Slides there if Launchpad is open; otherwise it opens on that page.</summary>
        public void GoToPage(int p)
        {
            if (!IsVisible)
            {
                page = Math.Max(0, Math.Min(p, PageCount - 1));
                keepPage = true;
                return;
            }
            SlideTo(p, 0);
        }

        private void Open()
        {
            // The window starts as an exact copy of the screen, then the frosted version fades in over it:
            // it looks like the desktop blurring away, and a normal (non-transparent) window draws much faster.
            var snap = ScreenCapture.Capture();
            if (snap != null)
            {
                var raw = BitmapSource.Create(snap.W, snap.H, 96, 96, PixelFormats.Bgr32, null, snap.D, snap.W * 4);
                raw.Freeze();
                Background = new ImageBrush(raw) { Stretch = Stretch.Fill };
            }
            else Background = new SolidColorBrush(Color.FromRgb(30, 30, 34));
            // Blur on a background thread so Launchpad appears instantly; the frost fades in as soon as it is ready.
            backdrop.Source = null;
            backdrop.Opacity = 0;
            var pix = snap;
            int gen = ++openCount;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                BitmapSource blurred = null;   // Backdrop() freezes it, so it may cross to the UI thread
                try { blurred = GlassFx.Backdrop(pix, 6, 6, 0.32); } catch (Exception ex) { Program.Log(ex); }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    // A late result from an earlier opening would show an old picture of the screen.
                    if (gen != openCount || !IsVisible || closing || blurred == null) return;
                    backdrop.Source = blurred;
                    backdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
                }));
            });
            Left = 0; Top = 0;
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
            quietSearch = true;
            search.Text = "";
            quietSearch = false;
            searching = false;
            // Opens on the first page (unless GoToPage picked one while it was hidden).
            if (!keepPage) page = 0;
            keepPage = false;
            bgPress = bgDragging = false;
            Filter();
            closing = false;
            Show();
            Activate();
            Native.SetForegroundWindow(new WindowInteropHelper(this).Handle);
            search.Focus();
            Keyboard.Focus(search);

            content.Opacity = 0;
            var st = new ScaleTransform(1.08, 1.08);
            content.RenderTransformOrigin = new Point(0.5, 0.5);
            content.RenderTransform = st;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            content.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
            st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.08, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
            st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.08, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
            if (!AppCatalog.Loaded) RefreshWhenLoaded();
        }

        /// <summary>The app list is still being read: keep checking, and fill the grid as soon as it is ready.</summary>
        private void RefreshWhenLoaded()
        {
            Launcher.Later(LoadPollMs, () =>
            {
                if (!IsVisible || closing) return;
                if (AppCatalog.Loaded) Filter(); else RefreshWhenLoaded();
            });
        }

        public void ResetTiles() { tiles.Clear(); if (IsVisible) Filter(); }

        /// <summary>Fade out while the grid zooms slightly toward you, like closing Launchpad on a Mac.</summary>
        private void Dismiss()
        {
            if (!IsVisible || closing) return;
            lastHidden = DateTime.Now;
            closing = true;
            StopEdge();
            var dur = TimeSpan.FromMilliseconds(160);
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var st = new ScaleTransform(1, 1);
            content.RenderTransformOrigin = new Point(0.5, 0.5);
            content.RenderTransform = st;
            st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 1.06, dur) { EasingFunction = ease });
            st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 1.06, dur) { EasingFunction = ease });
            content.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, dur) { EasingFunction = ease });
            // Fade the frost away to reveal the plain screen copy, which matches what is really underneath.
            var fade = new DoubleAnimation(1, 0, dur) { EasingFunction = ease };
            fade.Completed += (s, e) =>
            {
                if (!closing) return;
                closing = false;
                SnapSlide();   // no page slide left running while hidden
                Hide();
                Background = Brushes.Black;
                backdrop.Source = null;
            };
            backdrop.BeginAnimation(OpacityProperty, fade);
        }

        public void Refresh() { if (IsVisible) Filter(); }

        // ---- grid and pages ----

        /// <summary>
        /// Columns, rows and cell size for this screen. macOS keeps a 7 × 5 grid centred with wide margins
        /// (an ultrawide gets the same 7 columns, not a stretched grid); fewer only when the icons don't fit.
        /// </summary>
        private void ComputeGrid()
        {
            double size = IconSize;
            // Window size isn't laid out yet on the first opening, so use the screen it is about to cover.
            pageW = SystemParameters.PrimaryScreenWidth;
            pageH = Math.Max(100, SystemParameters.PrimaryScreenHeight - TopH - BottomH);
            double minW = size + 70, maxW = size * 1.3 + 100;     // tile is size + 66 wide (label room)
            double minH = size + 58, maxH = size + 104;           // tile is about size + 34 tall
            double availW = pageW * 0.86;
            cols = Math.Max(3, Math.Min(7, (int)Math.Floor(availW / minW)));
            rows = Math.Max(1, Math.Min(5, (int)Math.Floor(pageH / minH)));
            cellW = Math.Max(minW, Math.Min(maxW, availW / cols));
            cellH = Math.Max(minH, Math.Min(maxH, pageH / rows));
            if (rows * cellH > pageH) cellH = pageH / rows;   // tiny screens: never cut the last row off
        }

        private int PagesFor(int count) { return Math.Max(1, (count + PerPage - 1) / PerPage); }

        /// <summary>Apps to show: search results, or pinned apps first and then the rest in the chosen order.</summary>
        private static List<AppEntry> Items(string q, out int pinnedCount)
        {
            if (q.Length > 0)
            {
                pinnedCount = 0;
                var found = AppCatalog.All
                    .Where(a => !LaunchpadPrefs.Hidden.Contains(a.Id) && (Settings.LaunchpadShowAll || AppCatalog.IsRealApp(a)))
                    .Select(a => new { a, s = AppCatalog.Score(AppCatalog.DisplayName(a), q) })
                    .Where(x => x.s > 0)
                    .OrderByDescending(x => x.s).ThenBy(x => AppCatalog.DisplayName(x.a), StringComparer.OrdinalIgnoreCase)
                    .Select(x => x.a).ToList();
                return Unique(found, new HashSet<string>());
            }
            List<AppEntry> pinned, rest;
            AppCatalog.Arrange(out pinned, out rest);
            var seen = new HashSet<string>();
            pinned = Unique(pinned, seen);
            rest = Unique(rest, seen);
            pinnedCount = pinned.Count;
            return pinned.Concat(rest).ToList();
        }

        /// <summary>Typing filters to a results grid on page 1; clearing the field goes back to the page you were on.</summary>
        private void SearchChanged()
        {
            bool has = search.Text.Trim().Length > 0;
            if (has && !searching) pageBeforeSearch = page;
            if (has) page = 0;
            else if (searching) page = pageBeforeSearch;
            searching = has;
            Filter();
        }

        private void Filter()
        {
            ComputeGrid();
            // Tiles are cached and an element can have only one parent: empty the old pages before dropping them.
            foreach (var p in pages) p.Cells.Children.Clear();
            pages.Clear();
            strip.Children.Clear();
            visible = Items(search.Text.Trim(), out pinnedCount);
            int n = PagesFor(visible.Count);
            for (int i = 0; i < n; i++)
            {
                var p = NewPage(i);
                p.Start = i * PerPage;
                p.Count = Math.Max(0, Math.Min(PerPage, visible.Count - p.Start));
                pages.Add(p);
                strip.Children.Add(p.Panel);
            }
            if (!AppCatalog.Loaded && visible.Count == 0)
                pages[0].Panel.Children.Add(new TextBlock
                {
                    Text = "Loading apps…", FontSize = 16, Opacity = 0.7, IsHitTestVisible = false,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                });
            page = Math.Max(0, Math.Min(page, n - 1));
            SnapSlide();
            // Only the page on screen and its neighbours get tiles now; the rest fill in as you reach them.
            Build(page);
            Build(page - 1);
            Build(page + 1);
            UpdateDots(false);
        }

        private Page NewPage(int index)
        {
            var cells = new UniformGrid
            {
                Columns = cols, Rows = rows, Width = cols * cellW, Height = rows * cellH,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent
            };
            var panel = new Grid { Width = pageW, Height = pageH, Background = Brushes.Transparent };
            panel.Children.Add(cells);
            Canvas.SetLeft(panel, index * pageW);
            Canvas.SetTop(panel, 0);
            panel.Drop += (s, e) =>
            {
                if (e.Handled) return;
                e.Handled = true;
                // A tile covers only part of its cell: a drop in the gap around an app counts as a drop on that app.
                var pt = e.GetPosition(cells);
                int c = (int)Math.Floor(pt.X / cellW), r = (int)Math.Floor(pt.Y / cellH);
                int k = index * PerPage + r * cols + c;
                if (c >= 0 && c < cols && r >= 0 && r < rows && k < visible.Count) { DropOn(e, visible[k], k < pinnedCount, index); return; }
                DropOn(e, null, false, index);   // an empty spot: the end of this page
            };
            return new Page { Panel = panel, Cells = cells };
        }

        private void Build(int i)
        {
            if (i < 0 || i >= pages.Count) return;
            var p = pages[i];
            if (p.Built) return;
            p.Built = true;
            for (int k = p.Start; k < p.Start + p.Count; k++)
            {
                var t = Tile(visible[k], k < pinnedCount);
                var parent = VisualTreeHelper.GetParent(t) as Panel;   // belt and braces: never two parents
                if (parent != null) parent.Children.Remove(t);
                p.Cells.Children.Add(t);
            }
        }

        // ---- page dots ----

        private void UpdateDots(bool animate)
        {
            int want = pages.Count > 1 ? pages.Count : 0;   // a single page shows no dots
            if (dots.Children.Count != want)
            {
                dots.Children.Clear();
                for (int i = 0; i < want; i++) dots.Children.Add(Dot(i));
            }
            for (int i = 0; i < dots.Children.Count; i++)
            {
                var d = ((Border)dots.Children[i]).Child;
                double to = i == page ? 1 : 0.35;
                if (animate) d.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(180)));
                else { d.BeginAnimation(OpacityProperty, null); d.Opacity = to; }
            }
        }

        private Border Dot(int i)
        {
            var dot = new Ellipse { Width = 7, Height = 7, Fill = Brushes.White, Opacity = 0.35 };
            // A roomier hit area than the dot itself, as on the Mac.
            var hit = new Border { Width = 18, Height = 24, Background = Brushes.Transparent, Child = dot };
            hit.MouseLeftButtonDown += (s, e) => { e.Handled = true; };
            hit.MouseLeftButtonUp += (s, e) => { e.Handled = true; SlideTo(i, 0); };
            return hit;
        }

        // ---- sliding between pages ----

        private void SlideTo(int target, double velocity)
        {
            if (pages.Count == 0) return;
            target = Math.Max(0, Math.Min(target, pages.Count - 1));
            double to = -target * pageW;
            if (target == page && !sliding && Math.Abs(slide.X - to) < 0.5) return;   // already there (first/last page)
            page = target;
            Build(page);   // a dot click can jump several pages: the destination needs its tiles before it arrives
            UpdateDots(true);
            // Carry on from wherever the pages are now, at the speed they are moving.
            double x = slide.X, v = velocity;
            if (sliding)
            {
                double e;
                Spring(springClock.Elapsed.TotalSeconds, out e, out v);
                x = springTo + e;
            }
            springTo = to;
            springE0 = x - to;
            springV0 = Math.Max(-8000, Math.Min(8000, v));
            springClock.Restart();
            if (!sliding)
            {
                sliding = true;
                Smooth.Begin();
                CompositionTarget.Rendering += SlideFrame;
            }
        }

        /// <summary>Damped spring, solved exactly: offset from the target and speed after t seconds.</summary>
        private void Spring(double t, out double e, out double v)
        {
            double wd = Omega * Math.Sqrt(1 - Zeta * Zeta);
            double a = springE0, b = (springV0 + Zeta * Omega * springE0) / wd;
            double decay = Math.Exp(-Zeta * Omega * t);
            double c = Math.Cos(wd * t), s = Math.Sin(wd * t);
            e = decay * (a * c + b * s);
            v = decay * (-Zeta * Omega * (a * c + b * s) + wd * (b * c - a * s));
        }

        private void SlideFrame(object sender, EventArgs args)
        {
            double t = springClock.Elapsed.TotalSeconds;
            double e, v;
            Spring(t, out e, out v);
            if (t > 1.2 || (Math.Abs(e) < 0.5 && Math.Abs(v) < 30))
            {
                StopSlide();
                slide.X = springTo;
                // Settled: now fill in the new neighbours, so the next page is ready before it is needed.
                Build(page - 1);
                Build(page + 1);
                return;
            }
            slide.X = springTo + e;
            // A jump across several pages passes over ones not built yet: fill whatever is under the screen.
            int left = (int)Math.Floor(-slide.X / pageW);
            Build(left);
            Build(left + 1);
        }

        private void StopSlide()
        {
            if (!sliding) return;
            sliding = false;
            CompositionTarget.Rendering -= SlideFrame;
            Smooth.End();
        }

        /// <summary>Jump straight to the current page (no animation).</summary>
        private void SnapSlide()
        {
            StopSlide();
            slide.X = -page * pageW;
        }

        // ---- wheel ----

        /// <summary>
        /// One page per burst: a flick of the wheel (several notches) or a trackpad swipe turns one page,
        /// and notches that arrive while the pages slide are ignored.
        /// </summary>
        private void Wheel(int forward)
        {
            var now = DateTime.UtcNow;
            bool newBurst = (now - lastWheel).TotalMilliseconds > 200;
            lastWheel = now;
            if (newBurst) { wheelSpent = false; wheelAcc = 0; }
            if (bgPress || closing) return;
            if (sliding) { wheelSpent = true; return; }
            if (wheelSpent) return;
            wheelAcc += forward;
            if (Math.Abs(wheelAcc) < 40) return;   // precise touchpads send many small steps
            wheelSpent = true;
            SlideTo(page + Math.Sign(wheelAcc), 0);
        }

        // ---- dragging the background ----

        private void BackgroundDrag(double x)
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed) return;
            double dx = x - bgStart.X;
            if (!bgDragging)
            {
                if (Math.Abs(dx) < 6) return;
                bgDragging = true;
                StopSlide();   // grab the pages where they are, even mid-slide
                bgBase = slide.X - dx;
            }
            var now = DateTime.UtcNow;
            double dt = (now - bgLastT).TotalSeconds;
            if (dt > 0.001)
            {
                bgVel = bgVel * 0.5 + (x - bgLastX) / dt * 0.5;
                bgLastX = x;
                bgLastT = now;
            }
            // Follow the finger, rubber-banding past the first and last page.
            double pos = bgBase + dx, min = -(pages.Count - 1) * pageW;
            if (pos > 0) pos = Rubber(pos);
            else if (pos < min) pos = min - Rubber(min - pos);
            slide.X = pos;
            int left = (int)Math.Floor(-pos / pageW);
            Build(left);
            Build(left + 1);
        }

        private double Rubber(double over)
        {
            double c = pageW * 0.3;
            return (1 - 1 / (over * 0.55 / c + 1)) * c;
        }

        private void EndBackgroundDrag()
        {
            if ((DateTime.UtcNow - bgLastT).TotalMilliseconds > 80) bgVel = 0;   // held still before letting go
            double moved = slide.X + page * pageW;   // > 0: pulled toward the previous page
            int target = page;
            if (moved < -pageW * 0.12 || bgVel < -600) target = page + 1;
            else if (moved > pageW * 0.12 || bgVel > 600) target = page - 1;
            // The same page springs back (from the rubber band too) without carrying the outward flick.
            SlideTo(target, target == page ? 0 : bgVel);
        }

        // ---- dragging an app near the screen edge ----

        private void DragEdge(double x)
        {
            int dir = x < EdgeZone ? -1 : x > pageW - EdgeZone ? 1 : 0;
            if (dir != edgeDir) { edgeDir = dir; edgeSince = DateTime.UtcNow; }
            if (dir == 0 || edgeTimer != null) return;
            edgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            edgeTimer.Tick += (s, e) =>
            {
                if (edgeDir == 0 || (DateTime.UtcNow - edgeSince).TotalMilliseconds < 600) return;
                edgeSince = DateTime.UtcNow;   // keep holding to keep flipping
                SlideTo(page + edgeDir, 0);
            };
            edgeTimer.Start();
        }

        private void StopEdge()
        {
            edgeDir = 0;
            if (edgeTimer == null) return;
            edgeTimer.Stop();
            edgeTimer = null;
        }

        /// <summary>
        /// Drops apps whose id was already seen. Tiles are cached per id, and one element can't be put
        /// into the grid twice (WPF throws, which would leave Launchpad empty).
        /// </summary>
        private static List<AppEntry> Unique(List<AppEntry> list, HashSet<string> seen)
        {
            return list.Where(a => seen.Add(a.Id)).ToList();
        }

        private FrameworkElement Tile(AppEntry a, bool inPinned)
        {
            string cacheKey = a.Id + "|" + IconSize;
            FrameworkElement existing;
            if (tiles.TryGetValue(cacheKey, out existing))
            {
                ((TextBlock)((StackPanel)existing).Children[1]).Text = AppCatalog.DisplayName(a);
                existing.Tag = inPinned;
                return existing;
            }

            double size = IconSize;
            var img = new Image { Width = size, Height = size };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            // Glare sweep on hover (idea from React Bits' GlareHover).
            var glareBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            glareBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.35));
            glareBrush.GradientStops.Add(new GradientStop(Color.FromArgb(120, 255, 255, 255), 0.5));
            glareBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.65));
            var shift = new TranslateTransform(-size * 1.4, 0);
            var glare = new Rectangle { Width = size, Height = size, Fill = glareBrush, RenderTransform = shift, IsHitTestVisible = false };
            var iconBox = new Grid { Width = size, Height = size, ClipToBounds = true };
            iconBox.Clip = new RectangleGeometry(new Rect(0, 0, size, size), size * 0.24, size * 0.24);
            iconBox.Children.Add(img);
            iconBox.Children.Add(glare);

            // One line under the icon, cut with an ellipsis, as on the Mac.
            var name = new TextBlock
            {
                Text = AppCatalog.DisplayName(a), FontSize = 13, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap, MaxWidth = size + 46, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Center
            };
            // Centred in its grid cell; the space around it is background (click it to close, drag it to page).
            var st = new StackPanel
            {
                Width = size + 66, Background = Brushes.Transparent, AllowDrop = true, Tag = inPinned,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            st.Children.Add(iconBox);
            st.Children.Add(name);
            var scale = new ScaleTransform(1, 1);
            iconBox.RenderTransformOrigin = new Point(0.5, 0.5);
            iconBox.RenderTransform = scale;

            st.MouseEnter += (s, e) =>
            {
                var ease = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.07, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.07, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
                shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-size * 1.4, size * 1.4, TimeSpan.FromMilliseconds(550)));
            };
            st.MouseLeave += (s, e) =>
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
            };
            st.MouseLeftButtonDown += (s, e) => { iconBox.Opacity = 0.7; pressed = a; pressPoint = e.GetPosition(this); dragged = false; e.Handled = true; };
            st.MouseMove += (s, e) =>
            {
                if (pressed != a || e.LeftButton != MouseButtonState.Pressed || dragged || search.Text.Length > 0) return;
                var p = e.GetPosition(this);
                if (Math.Abs(p.X - pressPoint.X) < 8 && Math.Abs(p.Y - pressPoint.Y) < 8) return;
                dragged = true;
                iconBox.Opacity = 0.35;
                // Runs a nested loop until the drop; the grid may be rebuilt (Filter) before it returns.
                try { DragDrop.DoDragDrop(st, a.Id, DragDropEffects.Move); }
                catch (Exception ex) { Program.Log(ex); }
                finally { iconBox.Opacity = 1; pressed = null; StopEdge(); }
            };
            st.MouseLeftButtonUp += (s, e) =>
            {
                iconBox.Opacity = 1;
                e.Handled = true;
                if (dragged || pressed != a) { pressed = null; return; }
                pressed = null;
                Dismiss();
                AppCatalog.Launch(a);
            };
            st.MouseRightButtonUp += (s, e) => { e.Handled = true; TileMenu(a); };
            st.Drop += (s, e) => { e.Handled = true; DropOn(e, a, (bool)st.Tag, -1); };

            // Icons load a few at a time so the grid appears instantly.
            // Windows sometimes isn't ready to hand over an icon yet: try again a little later, and if it
            // never comes, show a lettered tile instead of an empty gap.
            int tries = 0;
            Action load = null;
            load = () =>
            {
                var icon = IconStyler.Get(a.Key, 128);
                if (icon != null) { img.Source = icon; return; }
                if (++tries < 3) { Launcher.Later(tries * 1500, load); return; }
                img.Source = IconStyler.Placeholder(AppCatalog.DisplayName(a));
            };
            Dispatcher.BeginInvoke(new Action(() => { try { load(); } catch (Exception ex) { Program.Log(ex); } }), DispatcherPriority.Background);
            tiles[cacheKey] = st;
            return st;
        }

        /// <summary>
        /// Drop an app onto another app to move it there (onto a pinned app pins it), or onto an empty spot
        /// of a page to move it to the end of that page.
        /// </summary>
        private void DropOn(DragEventArgs e, AppEntry target, bool intoPinned, int dropPage)
        {
            StopEdge();
            // Only our own tiles: text or files dragged in from other apps must not end up in the saved layout.
            string id;
            try { id = e.Data.GetData(typeof(string)) as string; }
            catch (Exception ex) { Program.Log(ex); return; }   // foreign data objects can throw here
            if (id == null || (target != null && target.Id == id)) return;
            if (!AppCatalog.All.Any(a => a.Id == id)) return;
            List<AppEntry> pinned, rest;
            AppCatalog.Arrange(out pinned, out rest);

            LaunchpadPrefs.Pinned.Remove(id);
            if (intoPinned)
            {
                int at = target == null ? LaunchpadPrefs.Pinned.Count : Math.Max(0, LaunchpadPrefs.Pinned.IndexOf(target.Id));
                LaunchpadPrefs.Pinned.Insert(Math.Min(at, LaunchpadPrefs.Pinned.Count), id);
            }
            else
            {
                // Dragging among the unpinned apps switches to your own order.
                var order = rest.Select(a => a.Id).Where(x => x != id).ToList();
                int at;
                if (target != null) at = Math.Max(0, order.IndexOf(target.Id));
                else if (dropPage >= 0)
                {
                    // Count the unpinned apps up to the end of that page: the app goes right after them.
                    var restIds = new HashSet<string>(order);
                    int end = Math.Min(visible.Count, (dropPage + 1) * PerPage);
                    at = visible.Take(end).Count(a => restIds.Contains(a.Id));
                }
                else at = order.Count;
                order.Insert(Math.Max(0, Math.Min(at, order.Count)), id);
                LaunchpadPrefs.Order.Clear();
                LaunchpadPrefs.Order.AddRange(order);
                if (Settings.LaunchpadSort != "custom") { Settings.LaunchpadSort = "custom"; Settings.Save(); }
            }
            LaunchpadPrefs.Save();
            Filter();   // stays on the page you dropped on
        }

        private static MenuItem Item(string header, Action a)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (s, e) => a();
            return mi;
        }

        private void TileMenu(AppEntry a)
        {
            bool isPinned = LaunchpadPrefs.Pinned.Contains(a.Id);
            var m = new ContextMenu();
            m.Items.Add(Item("Open", () => { Dismiss(); AppCatalog.Launch(a); }));
            m.Items.Add(new Separator());
            m.Items.Add(Item(isPinned ? "Unpin from Top" : "Pin to Top", () =>
            {
                if (isPinned) LaunchpadPrefs.Pinned.Remove(a.Id); else LaunchpadPrefs.Pinned.Add(a.Id);
                LaunchpadPrefs.Save();
                Filter();
            }));
            m.Items.Add(Item("Add to Dock", () =>
            {
                Config.Entries.Add(new DockEntry { Name = AppCatalog.DisplayName(a), Target = a.Key });
                try { Config.SaveDock(); } catch (Exception ex) { Program.Log(ex); }
                Program.Dock.Reload();
            }));
            m.Items.Add(new Separator());
            m.Items.Add(Item("Rename…", () =>
            {
                busy = true;
                var n = Prompt.Ask("Rename", "New name for “" + AppCatalog.DisplayName(a) + "” in Launchpad:", AppCatalog.DisplayName(a));
                busy = false;
                if (n == null) return;
                if (n == a.Name) LaunchpadPrefs.Names.Remove(a.Id); else LaunchpadPrefs.Names[a.Id] = n;
                LaunchpadPrefs.Save();
                Filter();
            }));
            m.Items.Add(Item("Change Icon…", () => { busy = true; IconStyler.PickFor(a.Key); busy = false; }));
            if (IconStyler.HasCustom(a.Key)) m.Items.Add(Item("Reset Icon", () => { IconStyler.ResetCustom(a.Key); Program.IconsChanged(); }));
            m.Items.Add(new Separator());
            if (a.Custom)
                m.Items.Add(Item("Remove from Launchpad", () =>
                {
                    LaunchpadPrefs.Customs.RemoveAll(c => c.Id == a.Id);
                    LaunchpadPrefs.Pinned.Remove(a.Id);
                    LaunchpadPrefs.Save();
                    Filter();
                }));
            else
                m.Items.Add(Item("Hide from Launchpad", () =>
                {
                    LaunchpadPrefs.Hidden.Add(a.Id);
                    LaunchpadPrefs.Pinned.Remove(a.Id);
                    LaunchpadPrefs.Save();
                    Filter();
                }));
            m.IsOpen = true;
        }

        private void BackgroundMenu()
        {
            var m = new ContextMenu();
            m.Items.Add(Item("Add an App…", () => { busy = true; AddCustomApp(); busy = false; Filter(); }));
            m.Items.Add(Item("Launchpad Settings…", () => { Dismiss(); Program.SettingsWin.Open("Launchpad"); }));
            m.IsOpen = true;
        }

        /// <summary>Add any .exe / shortcut to Launchpad (for apps Windows doesn't list).</summary>
        public static bool AddCustomApp()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Add to Launchpad",
                Filter = "Apps and shortcuts|*.exe;*.lnk;*.url;*.bat|All files|*.*"
            };
            if (dlg.ShowDialog() != true) return false;
            var a = new AppEntry { Path = dlg.FileName, Name = System.IO.Path.GetFileNameWithoutExtension(dlg.FileName), Custom = true };
            LaunchpadPrefs.Customs.RemoveAll(c => c.Id == a.Id);
            LaunchpadPrefs.Customs.Add(a);
            LaunchpadPrefs.Hidden.Remove(a.Id);
            LaunchpadPrefs.Save();
            return true;
        }
    }
}
