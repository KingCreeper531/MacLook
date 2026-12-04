using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace MacLook
{
    internal static class AiApps
    {
        /// <summary>Self-test: apps to treat as not installed ("claude", "ollama", "stormcentral").</summary>
        internal static readonly HashSet<string> PretendMissing = new HashSet<string>();

        /// <summary>An installed app by its name in the Start menu (first match), or null.</summary>
        public static AppEntry ByName(params string[] names)
        {
            if (!AppCatalog.Loaded) return null;
            var all = AppCatalog.Apps;
            foreach (var n in names)
            {
                // Prefer the Store (packaged) copy when both are installed: it's the one that stays updated.
                var hit = all.Where(a => string.Equals(a.Name, n, StringComparison.OrdinalIgnoreCase))
                             .OrderBy(a => a.Path.Contains("!") ? 0 : 1).FirstOrDefault();
                if (hit != null) return hit;
            }
            return null;
        }

        public static bool HasProtocol(string scheme)
        {
            try { using (var k = Registry.ClassesRoot.OpenSubKey(scheme + @"\shell\open\command")) return k != null; }
            catch { return false; }
        }

        /// <summary>The app's own icon when it's installed, else a plain lettered badge (no borrowed logos).</summary>
        public static FrameworkElement Icon(string appName, string letter, Brush badge, double size)
        {
            var app = ByName(appName);
            var img = app == null ? null : IconFor(app, size > 48 ? 128 : 64);
            if (img != null) return W.Picture(img, size);
            return W.Badge(letter, badge, size);
        }

        private static readonly Dictionary<string, System.Windows.Media.Imaging.BitmapSource> logos = new Dictionary<string, System.Windows.Media.Imaging.BitmapSource>();

        /// <summary>
        /// An app's icon. For Store apps, the logo straight from the app's own package: Windows sometimes hands
        /// out a generic icon for them (Claude's, for one), while the package has the real one in several sizes.
        /// </summary>
        public static ImageSource IconFor(AppEntry a, int size)
        {
            if (a.Path.Contains("!") && !a.Custom && !IconStyler.HasCustom(a.Key))   // an icon you chose still wins
            {
                System.Windows.Media.Imaging.BitmapSource logo;
                if (!logos.TryGetValue(a.Path, out logo)) { logo = PackageLogo(a.Path); logos[a.Path] = logo; }
                if (logo != null) return IconStyler.Styled(logo);
            }
            return IconStyler.Get(a.Key, size);
        }

        public static System.Windows.Media.Imaging.BitmapSource PackageLogo(string aumid)
        {
            try
            {
                int bang = aumid.IndexOf('!');
                string family = aumid.Substring(0, bang), appId = aumid.Substring(bang + 1);
                int us = family.LastIndexOf('_');
                if (us <= 0) return null;
                string name = family.Substring(0, us), publisher = family.Substring(us + 1);
                string root = null;
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"))
                {
                    if (k == null) return null;
                    foreach (var sub in k.GetSubKeyNames().Where(n => n.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase) && n.EndsWith("_" + publisher, StringComparison.OrdinalIgnoreCase)).OrderBy(n => n))
                        using (var pk = k.OpenSubKey(sub))
                        {
                            string r = pk == null ? null : pk.GetValue("PackageRootFolder") as string;
                            if (r != null && Directory.Exists(r) && !sub.Contains("_neutral_")) root = r;
                        }
                }
                if (root == null) return null;
                var doc = new System.Xml.XmlDocument();
                doc.Load(System.IO.Path.Combine(root, "AppxManifest.xml"));
                string logo = null;
                foreach (System.Xml.XmlNode app in doc.GetElementsByTagName("Application"))
                {
                    if (app.Attributes == null || app.Attributes["Id"] == null || app.Attributes["Id"].Value != appId) continue;
                    foreach (System.Xml.XmlNode ch in app.ChildNodes)
                        if (ch.LocalName == "VisualElements" && ch.Attributes != null)
                        {
                            var a150 = ch.Attributes["Square150x150Logo"];
                            var a44 = ch.Attributes["Square44x44Logo"];
                            logo = a44 != null ? a44.Value : a150 != null ? a150.Value : null;
                        }
                }
                if (logo == null) return null;
                string dir = System.IO.Path.Combine(root, System.IO.Path.GetDirectoryName(logo));
                string stem = System.IO.Path.GetFileNameWithoutExtension(logo);
                // The biggest plain variant: unplated (no tile colour behind it) first, never the high-contrast ones.
                var files = Directory.GetFiles(dir, stem + "*.png")
                    .Where(f => f.IndexOf("contrast", StringComparison.OrdinalIgnoreCase) < 0 && f.IndexOf("lightunplated", StringComparison.OrdinalIgnoreCase) < 0)
                    .OrderByDescending(f => f.IndexOf("altform-unplated", StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0)
                    .ThenByDescending(f => new FileInfo(f).Length).ToList();
                if (files.Count == 0) return null;
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(files[0]);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch (Exception ex) { Program.Log("package logo: " + ex.Message); return null; }
        }
    }

    /// <summary>Claude: ask a question (it opens a new chat with your text, ready to send), or jump to Claude Code / Cowork.</summary>
    internal class ClaudeWidget : WidgetKind
    {
        public override string Id { get { return "claude"; } }
        public override string Name { get { return "Claude"; } }
        public override string Description { get { return "Ask Claude, or start a chat, Claude Code or Cowork."; } }
        public override string Glyph { get { return ""; } }
        public static readonly Brush Clay = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x57));

        /// <summary>The Claude desktop app is installed (it handles claude:// links).</summary>
        public static bool Installed { get { return !AiApps.PretendMissing.Contains("claude") && AiApps.HasProtocol("claude"); } }

        // Links documented in Claude's help center ("Open Claude Desktop with a link"); the web app as a fallback.
        public static void NewChat(string prompt)
        {
            string q = string.IsNullOrEmpty(prompt) ? "" : "?q=" + Uri.EscapeDataString(prompt);
            W.Open(Installed ? "claude://claude.ai/new" + q : "https://claude.ai/new" + q);
        }

        private static void Code() { W.Open(Installed ? "claude://code/new" : "https://claude.ai/code"); }
        private static void Cowork() { W.Open(Installed ? "claude://cowork/new" : "https://claude.ai/new"); }

        public override WidgetBody Build(WidgetSpec spec, bool preview)
        {
            var host = new Border();
            bool iconPending = !AppCatalog.Loaded;
            Action draw = () => host.Child = spec.Size == "m" ? Medium(preview) : Small(preview);
            draw();
            return new WidgetBody { Root = host, Tick = () => { if (iconPending && AppCatalog.Loaded) { iconPending = false; draw(); } } };
        }

        private static UIElement Small(bool preview)
        {
            var g = new Grid { Margin = new Thickness(16), Background = Brushes.Transparent };
            var icon = AiApps.Icon("Claude", "C", Clay, 46);
            icon.HorizontalAlignment = HorizontalAlignment.Left;
            icon.VerticalAlignment = VerticalAlignment.Top;
            g.Children.Add(icon);
            var foot = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
            foot.Children.Add(W.Text("Claude", 17, FontWeights.SemiBold));
            foot.Children.Add(W.Text("New chat", 12, FontWeights.Normal, 0.6));
            g.Children.Add(foot);
            var code = W.Button(W.Glyph("", 13), preview ? (Action)(() => { }) : Code, 13, new Thickness(8, 6, 8, 6));
            code.ToolTip = "Claude Code";
            code.HorizontalAlignment = HorizontalAlignment.Right;
            code.VerticalAlignment = VerticalAlignment.Bottom;
            g.Children.Add(code);
            if (!preview) W.Press(g, () => NewChat(null));
            return g;
        }

        private static UIElement Medium(bool preview)
        {
            var st = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
            var head = new DockPanel();
            var icon = AiApps.Icon("Claude", "C", Clay, 28);
            icon.Margin = new Thickness(0, 0, 10, 0);
            head.Children.Add(icon);
            head.Children.Add(W.Text("Claude", 16, FontWeights.SemiBold));
            st.Children.Add(head);

            TextBox box;
            var field = W.Field("Ask Claude…", t => { if (!preview) NewChat(t); }, out box);
            var send = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = Clay, Child = new TextBlock { Text = "", FontFamily = new FontFamily(Theme.IconFont), FontSize = 12, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            var tb = box;
            W.Press(send, () => { if (!preview && tb.Text.Trim().Length > 0) { NewChat(tb.Text.Trim()); tb.Text = ""; } });
            var row = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            send.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(send, Dock.Right);
            row.Children.Add(send);
            row.Children.Add(field);
            st.Children.Add(row);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            buttons.Children.Add(Chip("", "New chat", preview ? null : (Action)(() => NewChat(null))));
            buttons.Children.Add(Chip("", "Claude Code", preview ? null : (Action)Code));
            buttons.Children.Add(Chip("", "Cowork", preview ? null : (Action)Cowork));
            st.Children.Add(buttons);
            return st;
        }

        public static Border Chip(string glyph, string text, Action a)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(W.Glyph(glyph, 11, 0.8));
            var t = W.Text(text, 12, FontWeights.Medium);
            t.Margin = new Thickness(6, 0, 0, 0);
            sp.Children.Add(t);
            var b = W.Button(sp, a ?? (() => { }), 11, new Thickness(10, 5, 11, 6));
            b.Margin = new Thickness(0, 0, 6, 0);
            return b;
        }

        public override void AddMenuItems(ContextMenu menu, WidgetSpec spec)
        {
            menu.Items.Add(WidgetWindow.Item("New Chat", () => NewChat(null)));
            menu.Items.Add(WidgetWindow.Item("Claude Code", Code));
        }
    }

    /// <summary>One box for every assistant: type, then pick Claude, ChatGPT, Gemini, Copilot, Perplexity or Ollama.</summary>
    internal class AiWidget : WidgetKind
    {
        public override string Id { get { return "ai"; } }
        public override string Name { get { return "AI Assistants"; } }
        public override string Description { get { return "Ask Claude, ChatGPT, Gemini, Copilot, Perplexity, or AI running on your own PC, from one box."; } }
        public override string Glyph { get { return ""; } }
        public override string[] Sizes { get { return new[] { "m" }; } }
        public override string DefaultData { get { return "claude"; } }

        private class Assistant
        {
            public string Id, Name, Letter, AppName;
            public Brush Badge;
            public Func<string, string> Link;      // prompt → link that opens it with the prompt filled in (null: no such link)
            public string Home;
            public bool Local;                     // runs on this PC
        }

        private static List<Assistant> List()
        {
            var list = new List<Assistant>
            {
                new Assistant { Id = "claude", Name = "Claude", Letter = "C", AppName = "Claude", Badge = ClaudeWidget.Clay },
                new Assistant { Id = "chatgpt", Name = "ChatGPT", Letter = "G", AppName = "ChatGPT", Badge = W.Gradient("#1A1A1A", "#3A3A3A"),
                                Link = p => "https://chatgpt.com/?q=" + Uri.EscapeDataString(p), Home = "https://chatgpt.com/" },
                new Assistant { Id = "gemini", Name = "Gemini", Letter = "G", AppName = "Gemini", Badge = W.Gradient("#4285F4", "#A142F4", 45), Home = "https://gemini.google.com/app" },
                new Assistant { Id = "copilot", Name = "Copilot", Letter = "C", AppName = "Copilot", Badge = W.Gradient("#2F6BFF", "#C239B3", 45), Home = "https://copilot.microsoft.com/" },
                new Assistant { Id = "perplexity", Name = "Perplexity", Letter = "P", AppName = "Perplexity", Badge = new SolidColorBrush(Color.FromRgb(0x1F, 0x8A, 0x8C)),
                                Link = p => "https://www.perplexity.ai/search?q=" + Uri.EscapeDataString(p), Home = "https://www.perplexity.ai/" }
            };
            // Always there: on a PC without Ollama it opens the Local AI widget, which helps set it up.
            list.Add(new Assistant { Id = "ollama", Name = "Local AI", Letter = "AI", AppName = "Ollama", Badge = W.Gradient("#2B2B2B", "#555555"), Local = true });
            return list;
        }

        private static void Ask(Assistant a, string prompt, Action<string> say)
        {
            bool has = !string.IsNullOrEmpty(prompt);
            if (a.Id == "claude") { ClaudeWidget.NewChat(has ? prompt : null); return; }
            if (a.Local)
            {
                // Local AI answers right on the desktop: hand the question to a Local AI widget (adding one if
                // needed). If Ollama isn't set up yet, that widget walks through it and asks once it's ready.
                var w = Widgets.Placed.FirstOrDefault(x => x.Kind == "ollama") ?? Widgets.Add("ollama", "l");
                if (w != null && has) OllamaWidget.AskIn(w, prompt);
                if (w != null && !OllamaWidget.Installed) say("Set up Local AI in its widget");
                return;
            }
            if (has && a.Link != null) { W.Open(a.Link(prompt)); return; }
            if (has)
            {
                // No documented way to pass a question in: copy it, open the site, and say how to paste it.
                W.Copy(prompt);
                say("Copied — paste it into " + a.Name + " with Ctrl+V");
            }
            var app = AiApps.ByName(a.AppName);
            if (app != null && !Program.Headless) AppCatalog.Launch(app);
            else W.Open(a.Home);
        }

        public override WidgetBody Build(WidgetSpec spec, bool preview)
        {
            var host = new Border();
            bool iconPending = !AppCatalog.Loaded;
            // A note under the title ("Copied — paste it into Gemini…") outlives a redraw, then goes after a while.
            string note = "";
            DateTime noteAt = DateTime.MinValue;
            TextBlock status = null;
            Action draw = null;
            draw = () =>
            {
                var st = new StackPanel { Margin = new Thickness(16, 14, 16, 12) };
                var head = new DockPanel();
                var spark = W.Glyph("", 15, 0.9);
                spark.Margin = new Thickness(0, 0, 8, 0);
                head.Children.Add(spark);
                status = W.Text(note, 11, FontWeights.Normal, 0.6);
                DockPanel.SetDock(status, Dock.Right);
                status.VerticalAlignment = VerticalAlignment.Center;
                head.Children.Add(status);
                head.Children.Add(W.Text("Ask AI", 15, FontWeights.SemiBold));
                st.Children.Add(head);

                var all = List();
                var current = all.FirstOrDefault(x => x.Id == spec.Data) ?? all[0];
                TextBox box = null;
                var chips = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
                Action<string> say = s => { note = s; noteAt = DateTime.Now; status.Text = s; };
                var field = W.Field("Ask " + current.Name + "…", t =>
                {
                    if (preview) return;
                    var a = all.FirstOrDefault(x => x.Id == spec.Data) ?? all[0];
                    Ask(a, t, say);
                    box.Text = "";
                }, out box);
                field.Margin = new Thickness(0, 10, 0, 0);
                st.Children.Add(field);
                foreach (var a in all)
                {
                    var ai = a;
                    var sp = new StackPanel { Orientation = Orientation.Horizontal };
                    var icon = AiApps.Icon(ai.AppName, ai.Letter, ai.Badge, 18);
                    sp.Children.Add(icon);
                    var name = W.Text(ai.Name, 12, FontWeights.Medium);
                    name.Margin = new Thickness(6, 0, 0, 0);
                    sp.Children.Add(name);
                    var tbox = box;
                    var chip = W.Button(sp, () =>
                    {
                        if (preview) return;
                        string text = tbox.Text.Trim();
                        spec.Data = ai.Id;
                        Widgets.DataChanged(spec, false);
                        Ask(ai, text, say);
                        tbox.Text = "";
                        draw();
                    }, 12, new Thickness(6, 4, 10, 5));
                    chip.Margin = new Thickness(0, 0, 6, 6);
                    if (ai == current) { chip.BorderThickness = new Thickness(1.2); chip.SetResourceReference(Border.BorderBrushProperty, "Accent"); }
                    chips.Children.Add(chip);
                }
                st.Children.Add(chips);
                host.Child = st;
            };
            draw();
            return new WidgetBody
            {
                Root = host,
                Tick = () =>
                {
                    if (iconPending && AppCatalog.Loaded) { iconPending = false; draw(); }
                    if (note.Length > 0 && (DateTime.Now - noteAt).TotalSeconds > 8) { note = ""; if (status != null) status.Text = ""; }
                }
            };
        }
    }

    /// <summary>
    /// Local AI: models running on your own PC through Ollama, answering right on the desktop (nothing leaves the
    /// PC). Until it's ready, the widget walks you through it: get Ollama, start it, and download the model that
    /// suits this PC's graphics card and memory.
    /// </summary>
    internal class OllamaWidget : WidgetKind
    {
        public override string Id { get { return "ollama"; } }
        public override string Name { get { return "Local AI"; } }
        public override string Description { get { return Installed ? "Chat with AI that runs on your own PC, with Ollama. Nothing you ask leaves the PC."
                                                                  : "AI that runs on your own PC. It helps you set up Ollama (free) and picks the model that suits your hardware."; } }
        public override string Glyph { get { return ""; } }
        public override string[] Sizes { get { return new[] { "m", "l" }; } }

        private const string Api = OllamaSetup.Api;
        public static bool Installed { get { return !AiApps.PretendMissing.Contains("ollama") && (AiApps.HasProtocol("ollama") || File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Ollama\ollama app.exe"))); } }

        /// <summary>Self-test: the state to show ("missing", "stopped", "nomodels", "ready") and the models Ollama has.</summary>
        internal static string TestState;
        internal static List<string> TestModels;

        private class Chat
        {
            public TextBlock Answer;
            public ScrollViewer Scroll;
            public TextBlock Model;
            public Border Stop;
            public volatile bool Cancel;
            public bool Busy, Pulling, ShowAdvice;
            public string Pending;          // a question that came in before it was set up
            public string State;
            public Action Recheck;
        }

        private static readonly Dictionary<WidgetSpec, Chat> chats = new Dictionary<WidgetSpec, Chat>();

        /// <summary>Where things stand, worked out in the background: then(state, models).</summary>
        private static void Check(Action<string, List<string>> then)
        {
            if (Program.Headless)
            {
                then(TestState ?? (Installed ? "ready" : "missing"), TestModels ?? new List<string> { "qwen3:8b" });
                return;
            }
            if (!Installed) { then("missing", null); return; }
            var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            ThreadPool.QueueUserWorkItem(x =>
            {
                var models = OllamaSetup.ModelsOrNull();
                string st = models == null ? "stopped" : models.Count == 0 ? "nomodels" : "ready";
                ui.BeginInvoke(new Action(() => then(st, models)));
            });
        }

        public override WidgetBody Build(WidgetSpec spec, bool preview)
        {
            var host = new Border();
            var c = new Chat();
            if (preview)
            {
                host.Child = Installed ? ChatView(spec, c, true) : SetupView(spec, c, "missing", true);
                return new WidgetBody { Root = host };
            }
            DateTime checkedAt = DateTime.MinValue;
            bool checking = false;
            Action<string, List<string>> show = (st, models) =>
            {
                checking = false;
                checkedAt = DateTime.Now;
                if (c.Pulling) return;
                if (st == "ready" && models != null && models.Count > 0 && (string.IsNullOrEmpty(spec.Data) || !models.Contains(spec.Data)))
                {
                    spec.Data = models[0];
                    Widgets.DataChanged(spec, false);
                }
                if (st == "ready" && !c.ShowAdvice)
                {
                    if (c.State != "ready" || host.Child == null)
                    {
                        host.Child = ChatView(spec, c, false);
                        if (c.Pending != null) { string q = c.Pending; c.Pending = null; Ask(spec, c, q); }
                    }
                }
                else if (st != c.State || host.Child == null) host.Child = SetupView(spec, c, st, false, models);
                c.State = st;
            };
            c.Recheck = () => { if (checking) return; checking = true; Check(show); };
            chats[spec] = c;
            c.Recheck();
            return new WidgetBody
            {
                Root = host,
                // While setting up, look again every few seconds, so installing or starting Ollama moves it on.
                Tick = () => { if (c.State != "ready" && !c.Pulling && !c.ShowAdvice && (DateTime.Now - checkedAt).TotalSeconds > 4) c.Recheck(); },
                Closed = () => { c.Cancel = true; chats.Remove(spec); }
            };
        }

        private static DockPanel Head(string right)
        {
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            DockPanel.SetDock(head, Dock.Top);
            var icon = AiApps.Icon("Ollama", "AI", W.Gradient("#2B2B2B", "#555555"), 24);
            icon.Margin = new Thickness(0, 0, 9, 0);
            head.Children.Add(icon);
            var r = W.Text(right ?? "", 11, FontWeights.Normal, 0.6);
            r.VerticalAlignment = VerticalAlignment.Center;
            r.MaxWidth = 170;
            r.TextTrimming = TextTrimming.CharacterEllipsis;
            r.Tag = "head-right";
            DockPanel.SetDock(r, Dock.Right);
            head.Children.Add(r);
            head.Children.Add(W.Text("Local AI", 15, FontWeights.SemiBold));
            return head;
        }

        // ---- setting up ----

        /// <summary>The steps: get Ollama, start it, download the model picked for this PC.</summary>
        private static UIElement SetupView(WidgetSpec spec, Chat c, string state, bool preview, List<string> models = null)
        {
            var pc = Hardware.Current;
            var pick = ModelAdvice.For(pc);
            bool large = spec.Size == "l";
            bool have = models != null && models.Any(m => m == pick.Tag || m.StartsWith(pick.Tag + "-", StringComparison.OrdinalIgnoreCase));
            int stepNo = state == "missing" ? 1 : state == "stopped" ? 2 : 3;
            var root = new DockPanel { Margin = new Thickness(16, 14, 16, 14) };
            root.Children.Add(Head(c.ShowAdvice && state == "ready" ? "For this PC" : "Step " + stepNo + " of 3"));

            // Bottom: what to do now.
            var bottom = new StackPanel();
            DockPanel.SetDock(bottom, Dock.Bottom);
            var note = W.Text("", 11, FontWeights.Normal, 0.65);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 0, 0, 7);
            var track = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
            var fill = new Border { CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            fill.SetResourceReference(Border.BackgroundProperty, "Accent");
            track.Child = fill;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            Action<string, string, Action> button = (glyph, text, act) => buttons.Children.Add(ClaudeWidget.Chip(glyph, text, preview ? null : act));

            switch (state)
            {
                case "missing":
                    note.Text = "Ollama is free and runs AI models on your PC. Install it, then this moves on by itself.";
                    button("", "Get Ollama", () => W.Open(OllamaSetup.DownloadPage));
                    break;
                case "stopped":
                    note.Text = "Ollama is installed but not running.";
                    button("", "Start Ollama", () => { OllamaSetup.Start(); note.Text = "Starting… this takes a few seconds."; });
                    break;
                default:
                    if (have)
                    {
                        note.Text = "You already have " + pick.Name + ".";
                        button("", "Use " + pick.Name, () => { spec.Data = models.First(m => m == pick.Tag || m.StartsWith(pick.Tag + "-", StringComparison.OrdinalIgnoreCase)); c.ShowAdvice = false; c.State = null; Widgets.DataChanged(spec, false); c.Recheck(); });
                    }
                    else
                    {
                        note.Text = pick.Warning ?? "Ollama downloads it from its own library (" + ModelAdvice.Gb(pick.Gb) + ").";
                        Action<ModelPick> download = null;
                        download = m =>
                        {
                            if (c.Pulling) return;
                            c.Pulling = true;
                            c.Cancel = false;
                            buttons.Visibility = Visibility.Collapsed;
                            track.Visibility = Visibility.Visible;
                            note.Text = "Starting…";
                            OllamaSetup.Pull(m.Tag, (f, text) =>
                            {
                                note.Text = text;
                                double w = track.ActualWidth > 0 ? track.ActualWidth : 300;
                                fill.Width = Math.Max(6, w * Math.Min(1, f));
                            }, error =>
                            {
                                c.Pulling = false;
                                if (error != null)
                                {
                                    note.Text = "Couldn't download it: " + error;
                                    track.Visibility = Visibility.Collapsed;
                                    buttons.Visibility = Visibility.Visible;
                                    return;
                                }
                                spec.Data = m.Tag;
                                Widgets.DataChanged(spec, false);
                                c.ShowAdvice = false;
                                c.State = null;
                                c.Recheck();
                            }, () => c.Cancel);
                        };
                        button("", "Download " + pick.Name, () => download(pick));
                        if (large && pick.Lighter != null) button("", "Lighter: " + pick.Lighter.Name, () => download(pick.Lighter));
                    }
                    if (c.ShowAdvice) button("", "Back", () => { c.ShowAdvice = false; c.State = null; c.Recheck(); });
                    break;
            }
            bottom.Children.Add(note);
            bottom.Children.Add(track);
            bottom.Children.Add(buttons);
            root.Children.Add(bottom);

            // Middle: the pick and why.
            var mid = new StackPanel();
            var title = W.Text("Best for this PC: " + pick.Name, 13.5, FontWeights.SemiBold);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            mid.Children.Add(title);
            var sub = W.Text(pick.Tag + " · " + ModelAdvice.Gb(pick.Gb) + " · " + (pick.OnGpu ? "runs on your graphics card" : "runs on your processor"), 11.5, FontWeights.Normal, 0.65);
            sub.Margin = new Thickness(0, 2, 0, 0);
            sub.TextTrimming = TextTrimming.CharacterEllipsis;
            mid.Children.Add(sub);
            if (large)
            {
                var why = W.Text(pick.Why, 12, FontWeights.Normal, 0.85);
                why.TextWrapping = TextWrapping.Wrap;
                why.Margin = new Thickness(0, 10, 0, 10);
                mid.Children.Add(why);
                var main = pc.Main;
                mid.Children.Add(Spec("", "Graphics", main == null ? "none found" : ModelAdvice.Short(main.Name) + (main.Gb > 0 ? " · " + ModelAdvice.Gb(main.Gb) : "")));
                mid.Children.Add(Spec("", "Memory", pc.RamGb > 0 ? ModelAdvice.Gb(Math.Round(pc.RamGb)) : "unknown"));
                mid.Children.Add(Spec("", "Free space", pc.FreeGb >= 0 ? ModelAdvice.Gb(pc.FreeGb) + " on " + pc.Drive : "unknown"));
                var steps = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
                steps.Children.Add(StepLine(1, "Get Ollama", stepNo));
                steps.Children.Add(StepLine(2, "Start it", stepNo));
                steps.Children.Add(StepLine(3, "Download the model", stepNo));
                if (!c.ShowAdvice || state != "ready") mid.Children.Add(steps);
            }
            root.Children.Add(mid);
            return root;
        }

        private static FrameworkElement Spec(string glyph, string label, string value)
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var g = W.Glyph(glyph, 11, 0.6);
            g.Width = 18;
            row.Children.Add(g);
            var l = W.Text(label, 11.5, FontWeights.Normal, 0.6);
            l.Width = 72;
            row.Children.Add(l);
            var v = W.Text(value, 11.5, FontWeights.Medium, 0.9);
            v.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Children.Add(v);
            return row;
        }

        private static FrameworkElement StepLine(int n, string text, int current)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            bool done = n < current, now = n == current;
            var dot = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 8, 0) };
            var t = new TextBlock { FontSize = 9, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White };
            if (done) { dot.Background = new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59)); t.Text = ""; t.FontFamily = new FontFamily(Theme.IconFont); }
            else if (now) { dot.SetResourceReference(Border.BackgroundProperty, "Accent"); t.Text = n.ToString(); t.FontWeight = FontWeights.SemiBold; }
            else { dot.Background = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)); t.Text = n.ToString(); }
            dot.Child = t;
            row.Children.Add(dot);
            row.Children.Add(W.Text(text, 12, now ? FontWeights.SemiBold : FontWeights.Normal, done ? 0.55 : 0.9));
            return row;
        }

        // ---- chatting ----

        private static UIElement ChatView(WidgetSpec spec, Chat c, bool preview)
        {
            var root = new DockPanel { Margin = new Thickness(16, 14, 16, 14) };
            var head = Head(string.IsNullOrEmpty(spec.Data) ? "" : Short(spec.Data));
            c.Model = head.Children.OfType<TextBlock>().First(x => x.Tag as string == "head-right");
            root.Children.Add(head);

            TextBox box;
            var field = W.Field("Ask your local AI…", t => { if (!preview) Ask(spec, c, t); }, out box);
            c.Stop = W.Button(W.Glyph("", 11), () => c.Cancel = true, 12, new Thickness(9, 7, 9, 7));
            c.Stop.Margin = new Thickness(8, 0, 0, 0);
            c.Stop.Visibility = Visibility.Collapsed;
            c.Stop.ToolTip = "Stop";
            var row = new DockPanel();
            DockPanel.SetDock(row, Dock.Bottom);
            DockPanel.SetDock(c.Stop, Dock.Right);
            row.Children.Add(c.Stop);
            row.Children.Add(field);
            root.Children.Add(row);

            c.Answer = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 18 };
            c.Answer.Text = preview ? "Answers appear here, written by a model running on your PC." : "Ask anything. It runs on your PC, so nothing is sent anywhere.";
            c.Answer.Opacity = 0.65;
            c.Scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = c.Answer, Margin = new Thickness(0, 0, 0, 10), Tag = "widget-button" };
            root.Children.Add(c.Scroll);
            return root;
        }

        /// <summary>From the AI Assistants widget: ask in this widget (kept until it's set up, if it isn't yet).</summary>
        public static void AskIn(WidgetSpec spec, string prompt)
        {
            Chat c;
            if (string.IsNullOrEmpty(prompt) || !chats.TryGetValue(spec, out c)) return;
            if (c.State == "ready" && c.Answer != null && !c.ShowAdvice) Ask(spec, c, prompt);
            else c.Pending = prompt;
        }

        /// <summary>The installed models, from Ollama itself (empty if it isn't running).</summary>
        public static List<string> Models() { return OllamaSetup.ModelsOrNull() ?? new List<string>(); }

        private static string Short(string model)
        {
            int slash = model.LastIndexOf('/');
            return slash >= 0 ? model.Substring(slash + 1) : model;
        }

        private static void Ask(WidgetSpec spec, Chat c, string prompt)
        {
            if (c.Busy || c.Answer == null) return;
            c.Answer.Opacity = 1;
            if (Program.Headless)
            {
                // The self-test never loads a model (gigabytes, the GPU): show a made-up answer instead.
                c.Answer.Text = "You asked: " + prompt + "\n\nThis is a test answer. A real one streams in here, word by word, from the model on your PC.";
                return;
            }
            string model = spec.Data;
            if (string.IsNullOrEmpty(model)) { c.Pending = prompt; c.State = null; c.Recheck(); return; }
            c.Busy = true;
            c.Cancel = false;
            c.Answer.Text = "…";
            c.Stop.Visibility = Visibility.Visible;
            var ui = c.Answer.Dispatcher;
            var sb = new StringBuilder();
            ThreadPool.QueueUserWorkItem(x =>
            {
                string error = null;
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(Api + "/api/generate");
                    req.Method = "POST";
                    req.ContentType = "application/json";
                    req.Proxy = null;
                    req.Timeout = 120000;
                    req.ReadWriteTimeout = 300000;
                    var body = new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "model", model }, { "prompt", prompt }, { "stream", true }, { "think", false } });
                    var bytes = Encoding.UTF8.GetBytes(body);
                    using (var rs = req.GetRequestStream()) rs.Write(bytes, 0, bytes.Length);
                    using (var resp = req.GetResponse())
                    using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        var js = new JavaScriptSerializer();
                        string line;
                        DateTime lastPaint = DateTime.MinValue;
                        while (!c.Cancel && (line = reader.ReadLine()) != null)
                        {
                            if (line.Length == 0) continue;
                            var d = js.Deserialize<Dictionary<string, object>>(line);
                            object r;
                            if (d.TryGetValue("response", out r) && r is string) sb.Append((string)r);
                            object done;
                            bool finished = d.TryGetValue("done", out done) && done is bool && (bool)done;
                            if (finished || (DateTime.Now - lastPaint).TotalMilliseconds > 60)
                            {
                                lastPaint = DateTime.Now;
                                string text = Clean(sb.ToString());
                                ui.BeginInvoke(new Action(() => { c.Answer.Text = text; c.Scroll.ScrollToEnd(); }));
                            }
                            if (finished) break;
                        }
                    }
                }
                catch (WebException ex)
                {
                    error = ex.Response == null ? "not running" : ReadError(ex);
                }
                catch (Exception ex) { error = ex.Message; Program.Log(ex); }
                ui.BeginInvoke(new Action(() =>
                {
                    c.Busy = false;
                    c.Stop.Visibility = Visibility.Collapsed;
                    if (error == "not running") { c.Pending = prompt; c.State = null; c.Recheck(); }   // back to "Start Ollama"
                    else if (error != null) c.Answer.Text = "Ollama said: " + error;
                    else c.Answer.Text = Clean(sb.ToString());
                }));
            });
        }

        private static string ReadError(WebException ex)
        {
            try
            {
                using (var r = new StreamReader(ex.Response.GetResponseStream()))
                {
                    var m = Regex.Match(r.ReadToEnd(), "\"error\"\\s*:\\s*\"([^\"]+)\"");
                    return m.Success ? m.Groups[1].Value : ex.Message;
                }
            }
            catch { return ex.Message; }
        }

        /// <summary>Drop a model's hidden reasoning (&lt;think&gt;…&lt;/think&gt;) if it sends any.</summary>
        private static string Clean(string s)
        {
            s = Regex.Replace(s, "<think>.*?</think>", "", RegexOptions.Singleline);
            int open = s.IndexOf("<think>", StringComparison.Ordinal);
            if (open >= 0) s = s.Substring(0, open) + "Thinking…";
            return s.TrimStart();
        }

        /// <summary>Show the model advice for this PC again (from the right-click menu or the test).</summary>
        internal static void ShowAdvice(WidgetSpec spec)
        {
            Chat c;
            if (!chats.TryGetValue(spec, out c) || c.Pulling) return;
            c.ShowAdvice = true;
            c.State = null;
            c.Recheck();
        }

        public override void AddMenuItems(ContextMenu menu, WidgetSpec spec)
        {
            var models = Program.Headless ? (TestModels ?? new List<string>()) : Models();
            var parent = new MenuItem { Header = "Model" };
            if (models.Count == 0) parent.Items.Add(WidgetWindow.Item(Installed ? "Ollama isn't running" : "Ollama isn't installed", null));
            foreach (var m in models)
            {
                string model = m;
                var mi = WidgetWindow.Item(m, () => { spec.Data = model; Widgets.DataChanged(spec, true); });
                mi.IsChecked = m == spec.Data;
                parent.Items.Add(mi);
            }
            menu.Items.Add(parent);
            menu.Items.Add(WidgetWindow.Item("Best Model for This PC…", () => ShowAdvice(spec)));
            menu.Items.Add(WidgetWindow.Item("Clear", () => { Chat c; if (chats.TryGetValue(spec, out c) && !c.Busy && c.Answer != null) c.Answer.Text = ""; }));
        }
    }
}
