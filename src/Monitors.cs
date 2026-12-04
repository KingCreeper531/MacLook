using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace MacLook
{
    /// <summary>
    /// The real names of the connected monitors ("LG ULTRAWIDE", "DELL U2723QE") and their refresh rates,
    /// from Windows' display configuration, so Displays settings reads like a Mac's instead of "\\.\DISPLAY1".
    /// Works for any monitor setup; anything Windows can't name simply comes back without a name.
    /// </summary>
    internal static class Monitors
    {
        internal sealed class Info { public string Name; public double Hz; }

        /// <summary>Tests swap in their own answers (keyed by GDI device name, e.g. "\\.\DISPLAY1").</summary>
        internal static Dictionary<string, Info> Fake;

        [StructLayout(LayoutKind.Sequential)] private struct LUID { public uint Low; public int High; }
        [StructLayout(LayoutKind.Sequential)] private struct Rational { public uint Num, Den; }

        [StructLayout(LayoutKind.Sequential)]
        private struct PathInfo
        {
            public LUID SourceAdapter; public uint SourceId, SourceMode, SourceFlags;
            public LUID TargetAdapter; public uint TargetId, TargetMode;
            public int Tech, Rotation, Scaling; public Rational Refresh; public int ScanLines, Available; public uint TargetFlags;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential, Size = 64)] private struct ModeInfo { public uint Type; }

        [StructLayout(LayoutKind.Sequential)] private struct Header { public int Type; public int Size; public LUID Adapter; public uint Id; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SourceName { public Header H; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Gdi; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct TargetName
        {
            public Header H; public uint Flags; public int Tech; public ushort Maker, Product; public uint Connector;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Friendly;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Path;
        }

        [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PathInfo[] paths, ref uint numModes, [Out] ModeInfo[] modes, IntPtr topology);
        [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref SourceName info);
        [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref TargetName info);

        private const uint QDC_ONLY_ACTIVE_PATHS = 2;

        /// <summary>Name and refresh rate for each active display, keyed by its GDI device name (Screen.DeviceName).</summary>
        internal static Dictionary<string, Info> Read()
        {
            if (Fake != null) return Fake;
            var result = new Dictionary<string, Info>(StringComparer.OrdinalIgnoreCase);
            try
            {
                uint np, nm;
                if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out np, out nm) != 0) return result;
                var paths = new PathInfo[np]; var modes = new ModeInfo[nm];
                if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return result;
                for (int i = 0; i < np; i++)
                {
                    var p = paths[i];
                    var src = new SourceName { H = new Header { Type = 1, Size = Marshal.SizeOf(typeof(SourceName)), Adapter = p.SourceAdapter, Id = p.SourceId } };
                    if (DisplayConfigGetDeviceInfo(ref src) != 0 || string.IsNullOrEmpty(src.Gdi)) continue;
                    var tgt = new TargetName { H = new Header { Type = 2, Size = Marshal.SizeOf(typeof(TargetName)), Adapter = p.TargetAdapter, Id = p.TargetId } };
                    string name = DisplayConfigGetDeviceInfo(ref tgt) == 0 ? Tidy(tgt.Friendly, tgt.Tech) : null;
                    double hz = p.Refresh.Den == 0 ? 0 : (double)p.Refresh.Num / p.Refresh.Den;
                    if (!result.ContainsKey(src.Gdi)) result[src.Gdi] = new Info { Name = name, Hz = hz };
                }
            }
            catch { }
            return result;
        }

        /// <summary>Built-in laptop panels have no useful name, so call them what a Mac does.</summary>
        internal static string Tidy(string friendly, int tech)
        {
            // Output technologies 0x80000000 (internal), 11 (embedded DisplayPort), 6 (LVDS) are a laptop's own screen.
            bool builtIn = tech == unchecked((int)0x80000000) || tech == 11 || tech == 6 || tech == 13;
            if (builtIn) return "Built-in Display";
            if (string.IsNullOrWhiteSpace(friendly)) return null;
            friendly = friendly.Trim();
            if (friendly.Equals("Generic PnP Monitor", StringComparison.OrdinalIgnoreCase)) return null;
            return friendly;
        }

        /// <summary>"144 Hz" (whole numbers; 59.94 shows as 60 Hz, like macOS does in its list).</summary>
        internal static string HzText(double hz)
        {
            if (hz < 1) return null;
            return Math.Round(hz, MidpointRounding.AwayFromZero).ToString("0", System.Globalization.CultureInfo.CurrentCulture) + " Hz";
        }
    }
}
