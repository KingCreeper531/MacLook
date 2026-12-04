using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MacLook
{
    /// <summary>A graphics card, and whether Ollama can run models on it.</summary>
    internal class GpuInfo
    {
        public string Name;
        public double Gb;          // video memory
        public bool Usable;        // Ollama can run models on it (on Windows)
        public string Note;        // why not, when it can't
    }

    /// <summary>What this PC has for running AI models.</summary>
    internal class PcInfo
    {
        public double RamGb;
        public List<GpuInfo> Gpus = new List<GpuInfo>();
        public double FreeGb = -1;            // free space where Ollama keeps models (-1: unknown)
        public string Drive = "";

        /// <summary>The card models would run on (the one with the most memory that Ollama can use), or null.</summary>
        public GpuInfo Gpu { get { return Gpus.Where(g => g.Usable).OrderByDescending(g => g.Gb).FirstOrDefault(); } }
        /// <summary>The card to mention: the usable one, else the biggest.</summary>
        public GpuInfo Main { get { return Gpu ?? Gpus.Where(g => g.Name.IndexOf("Basic Display", StringComparison.OrdinalIgnoreCase) < 0).OrderByDescending(g => g.Gb).FirstOrDefault(); } }
    }

    /// <summary>Reads the PC's graphics cards, memory and free disk space. Nothing leaves the PC.</summary>
    internal static class Hardware
    {
        private static PcInfo current;
        public static PcInfo Current { get { return current ?? (current = Read()); } }

        [StructLayout(LayoutKind.Sequential)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            public uint dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX m);

        public static PcInfo Read()
        {
            var pc = new PcInfo();
            try { var m = new MEMORYSTATUSEX(); if (GlobalMemoryStatusEx(m)) pc.RamGb = m.ullTotalPhys / 1073741824.0; }
            catch (Exception ex) { Program.Log("hardware: " + ex.Message); }
            try
            {
                // Display adapters. The 64-bit memory size is the true one; the 32-bit one stops at 4 GB.
                using (var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                    if (cls != null)
                        foreach (var sub in cls.GetSubKeyNames())
                        {
                            if (!Regex.IsMatch(sub, @"^\d{4}$")) continue;
                            try
                            {
                                using (var k = cls.OpenSubKey(sub))
                                {
                                    string name = k == null ? null : k.GetValue("DriverDesc") as string;
                                    if (string.IsNullOrWhiteSpace(name)) continue;
                                    double bytes = Bytes(k.GetValue("HardwareInformation.qwMemorySize"));
                                    if (bytes <= 0) bytes = Bytes(k.GetValue("HardwareInformation.MemorySize"));
                                    var g = Classify(name.Trim(), bytes / 1073741824.0);
                                    var same = pc.Gpus.FirstOrDefault(x => x.Name == g.Name);
                                    if (same == null) pc.Gpus.Add(g); else if (g.Gb > same.Gb) { pc.Gpus.Remove(same); pc.Gpus.Add(g); }
                                }
                            }
                            catch { }   // some keys aren't readable without admin rights
                        }
            }
            catch (Exception ex) { Program.Log("hardware: " + ex.Message); }
            try
            {
                string folder = ModelsFolder();
                string root = Path.GetPathRoot(folder);
                var d = new DriveInfo(root);
                pc.Drive = root.TrimEnd('\\');
                pc.FreeGb = d.AvailableFreeSpace / 1073741824.0;
            }
            catch { }
            return pc;
        }

        /// <summary>Where Ollama keeps models: OLLAMA_MODELS if set, else .ollama\models in the user's folder.</summary>
        public static string ModelsFolder()
        {
            string env = Environment.GetEnvironmentVariable("OLLAMA_MODELS", EnvironmentVariableTarget.User) ?? Environment.GetEnvironmentVariable("OLLAMA_MODELS");
            if (!string.IsNullOrWhiteSpace(env)) return env;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollama", "models");
        }

        private static double Bytes(object v)
        {
            if (v is long) return (long)v;
            if (v is int) return (uint)(int)v;
            var b = v as byte[];
            if (b != null && b.Length >= 8) return BitConverter.ToUInt64(b, 0);
            if (b != null && b.Length >= 4) return BitConverter.ToUInt32(b, 0);
            return 0;
        }

        /// <summary>
        /// Whether Ollama on Windows can run models on this card: NVIDIA cards with enough memory, and AMD Radeon
        /// RX 6800 and newer. Built-in graphics (Intel, AMD) and older Radeons leave the work to the processor.
        /// </summary>
        public static GpuInfo Classify(string name, double gb)
        {
            var g = new GpuInfo { Name = name, Gb = Math.Round(gb * 2) / 2 };
            string n = name.ToLowerInvariant();
            if (n.Contains("nvidia") || n.Contains("geforce") || n.Contains("quadro") || n.Contains("rtx"))
            {
                g.Usable = g.Gb >= 3;
                if (!g.Usable) g.Note = "it has too little video memory for AI models";
            }
            else if (n.Contains("radeon") || n.Contains("amd"))
            {
                g.Usable = Regex.IsMatch(n, @"\brx\s*(6[89]\d\d|7\d\d\d|9\d\d\d)") || Regex.IsMatch(n, @"radeon pro w(6800|7\d\d\d)");
                if (!g.Usable) g.Note = g.Gb < 2.5 ? "built-in graphics share the PC's memory" : "Ollama can't use this Radeon on Windows";
            }
            else if (n.Contains("intel")) g.Note = "Ollama doesn't run models on Intel graphics";
            else g.Note = "Ollama can't run models on it";
            return g;
        }
    }

    /// <summary>A model to suggest, and why.</summary>
    internal class ModelPick
    {
        public string Tag, Name, Maker;
        public double Gb;           // download size
        public bool OnGpu;
        public string Why;
        public string Warning;      // not enough disk space, very little memory...
        public ModelPick Lighter;   // a smaller, faster choice
    }

    /// <summary>
    /// Which model suits a PC. One table, biggest first: the first model that fits is the pick. On a graphics card
    /// the model has to fit in its memory with room to spare; on the processor alone, small models keep it usable.
    /// </summary>
    internal static class ModelAdvice
    {
        private class Model
        {
            public string Tag, Name, Maker; public double Gb, MinVram, MinRamCpu;
            public Model(string tag, string name, string maker, double gb, double minVram, double minRamCpu) { Tag = tag; Name = name; Maker = maker; Gb = gb; MinVram = minVram; MinRamCpu = minRamCpu; }
        }

        // Tag, name, maker, download GB, video memory needed, PC memory needed to run it on the processor (0: never).
        private static readonly Model[] Table =
        {
            new Model("gemma3:27b", "Gemma 3 27B", "Google",  17.0, 20,  0),
            new Model("qwen3:14b",  "Qwen 3 14B",  "Alibaba",  9.3, 12,  0),
            new Model("qwen3:8b",   "Qwen 3 8B",   "Alibaba",  5.2, 7.5, 32),
            new Model("gemma3:4b",  "Gemma 3 4B",  "Google",   3.3, 4,   12),
            new Model("gemma3:1b",  "Gemma 3 1B",  "Google",   0.8, 0,   0.01),
        };

        public static ModelPick For(PcInfo pc)
        {
            var gpu = pc.Gpu;
            int i = gpu != null
                ? Array.FindIndex(Table, m => gpu.Gb >= m.MinVram && pc.RamGb + gpu.Gb >= m.Gb + 2)
                : Array.FindIndex(Table, m => m.MinRamCpu > 0 && pc.RamGb >= m.MinRamCpu);
            if (i < 0) i = Table.Length - 1;
            var pick = Make(Table[i], gpu != null);
            if (i + 1 < Table.Length) pick.Lighter = Make(Table[i + 1], gpu != null);

            string ram = Gb(pc.RamGb);
            if (gpu != null)
                pick.Why = "Fits in the " + Gb(gpu.Gb) + " of video memory on your " + Short(gpu.Name) + ", so answers come quickly.";
            else
            {
                var main = pc.Main;
                string reason = main == null ? "No graphics card Ollama can use was found" : "Your " + Short(main.Name) + " won't help here (" + main.Note + ")";
                pick.Why = reason + ", so it runs on the processor with your " + ram + " of memory. That's slower than a graphics card, so this pick keeps answers coming at a good pace.";
            }
            if (pc.FreeGb >= 0 && pc.FreeGb < pick.Gb + 1)
                pick.Warning = "Needs about " + Gb(pick.Gb + 1) + " free on " + pc.Drive + " — there's " + Gb(pc.FreeGb) + ".";
            else if (pc.RamGb > 0 && pc.RamGb < 6)
                pick.Warning = "This PC has little memory for local AI, so expect it to be slow.";
            return pick;
        }

        private static ModelPick Make(Model m, bool gpu) { return new ModelPick { Tag = m.Tag, Name = m.Name, Maker = m.Maker, Gb = m.Gb, OnGpu = gpu }; }

        public static string Gb(double gb)
        {
            if (gb < 1) return Math.Max(0.1, Math.Round(gb, 1)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB";
            return (gb < 10 ? Math.Round(gb, 1) : Math.Round(gb)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB";
        }

        /// <summary>"NVIDIA GeForce RTX 3060 Ti" → "GeForce RTX 3060 Ti"; "AMD Radeon RX 7800 XT" → "Radeon RX 7800 XT".</summary>
        public static string Short(string gpu)
        {
            string s = Regex.Replace(gpu, @"^(NVIDIA|AMD|Intel\(R\)|Intel)\s+", "", RegexOptions.IgnoreCase);
            return s.Replace("(TM)", "").Replace("(R)", "").Trim();
        }
    }

    /// <summary>Getting Ollama going: is it running, start it, download a model (with progress).</summary>
    internal static class OllamaSetup
    {
        public const string Api = "http://127.0.0.1:11434";
        public const string DownloadPage = "https://ollama.com/download/windows";

        /// <summary>The installed chat models, or null when Ollama isn't answering.</summary>
        public static List<string> ModelsOrNull()
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(Api + "/api/tags");
                req.Timeout = 2000;
                req.Proxy = null;
                using (var resp = req.GetResponse())
                using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var json = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(r.ReadToEnd());
                    var list = new List<string>();
                    object models;
                    if (json.TryGetValue("models", out models))
                        foreach (var m in (System.Collections.ArrayList)models)
                        {
                            string name = ((Dictionary<string, object>)m)["name"] as string;
                            if (name != null && name.IndexOf("embed", StringComparison.OrdinalIgnoreCase) < 0) list.Add(name);   // embedding models can't chat
                        }
                    return list;
                }
            }
            catch { return null; }
        }

        public static void Start()
        {
            if (Program.Headless) { Program.Log("widget would start Ollama"); return; }
            var app = AiApps.ByName("Ollama");
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Ollama\ollama app.exe");
            if (app != null) AppCatalog.Launch(app);
            else if (File.Exists(exe)) W.Open(exe);
            else W.Open("ollama://");
        }

        /// <summary>
        /// Download a model through Ollama itself (it fetches from its own library). progress gets 0..1 and a line
        /// to show; done gets null on success or what went wrong. Runs in the background; callbacks on the UI thread.
        /// </summary>
        public static void Pull(string tag, Action<double, string> progress, Action<string> done, Func<bool> cancelled)
        {
            var ui = Dispatcher.CurrentDispatcher;
            if (Program.Headless)
            {
                // The self-test never downloads gigabytes: walk the bar to the end instead.
                Program.Log("widget would download model " + tag);
                int step = 0;
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
                t.Tick += (s, e) =>
                {
                    step++;
                    if (step <= 10) progress(step / 10.0, "Downloading " + step * 10 + "%");
                    else { t.Stop(); done(null); }
                };
                t.Start();
                return;
            }
            ThreadPool.QueueUserWorkItem(x =>
            {
                string error = null;
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(Api + "/api/pull");
                    req.Method = "POST";
                    req.ContentType = "application/json";
                    req.Proxy = null;
                    req.Timeout = 30000;
                    req.ReadWriteTimeout = 600000;
                    var bytes = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "model", tag }, { "stream", true } }));
                    using (var rs = req.GetRequestStream()) rs.Write(bytes, 0, bytes.Length);
                    var totals = new Dictionary<string, double>();
                    var got = new Dictionary<string, double>();
                    using (var resp = req.GetResponse())
                    using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        var js = new JavaScriptSerializer();
                        string line;
                        DateTime lastPaint = DateTime.MinValue;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (cancelled()) { error = "Stopped."; break; }
                            if (line.Length == 0) continue;
                            var d = js.Deserialize<Dictionary<string, object>>(line);
                            object o;
                            if (d.TryGetValue("error", out o)) { error = Convert.ToString(o); break; }
                            string status = d.TryGetValue("status", out o) ? Convert.ToString(o) : "";
                            string digest = d.TryGetValue("digest", out o) ? Convert.ToString(o) : null;
                            if (digest != null)
                            {
                                if (d.TryGetValue("total", out o)) totals[digest] = Convert.ToDouble(o);
                                if (d.TryGetValue("completed", out o)) got[digest] = Convert.ToDouble(o);
                            }
                            if (status == "success") break;
                            if ((DateTime.Now - lastPaint).TotalMilliseconds < 150) continue;
                            lastPaint = DateTime.Now;
                            double all = totals.Values.Sum(), have = got.Values.Sum();
                            double f = all > 0 ? have / all : 0;
                            string text = all > 0
                                ? "Downloading " + Math.Floor(f * 100) + "% · " + ModelAdvice.Gb(have / 1073741824.0) + " of " + ModelAdvice.Gb(all / 1073741824.0)
                                : (status.StartsWith("pulling") ? "Starting…" : Cap(status) + "…");
                            ui.BeginInvoke(new Action(() => progress(f, text)));
                        }
                    }
                }
                catch (WebException ex) { error = ex.Response == null ? "Ollama isn't running." : ex.Message; }
                catch (Exception ex) { error = ex.Message; Program.Log(ex); }
                ui.BeginInvoke(new Action(() => done(error)));
            });
        }

        private static string Cap(string s) { return s.Length == 0 ? "Working" : char.ToUpperInvariant(s[0]) + s.Substring(1); }
    }
}
