using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MC = Windows.Media.Control;
using WF = Windows.Foundation;
using WS = Windows.Storage.Streams;

namespace MacLook
{
    /// <summary>
    /// What is playing right now, from Windows' System Media Transport Controls (the same source as the
    /// volume flyout): Spotify, browsers, Apple Music, Media Player... All state lives on the UI thread;
    /// WinRT calls run on pool threads and post their results back. If SMTC is missing (Windows 10 before
    /// 1809) Available stays false and nothing else happens.
    /// </summary>
    internal static class NowPlaying
    {
        /// <summary>Raised on the UI thread whenever anything below changes.</summary>
        public static event Action Changed;

        public static bool Available { get; private set; }
        public static bool HasSession { get; private set; }
        public static bool IsPlaying { get; private set; }
        public static string Title = "", Artist = "", Album = "", AppName = "";
        public static int TrackNumber, TrackCount;
        public static double DurationSec;
        public static bool? Shuffle;                 // null: the app doesn't say
        public static int Repeat = -1;               // -1 unknown, 0 off, 1 one, 2 all
        public static bool CanPlayPause, CanNext, CanPrevious, CanSeek, CanShuffle, CanRepeat;

        /// <summary>Album art (frozen), a soft blurred copy for backdrops, and its most vivid colour.</summary>
        public static BitmapSource Art, Ambient;
        public static Color Tint = Color.FromRgb(0xFA, 0x2D, 0x48);
        public static bool HasTint;

        /// <summary>Goes up by one each time the track changes (for "new track" animations).</summary>
        public static int TrackVersion { get; private set; }

        private static Dispatcher ui;
        private static MC.GlobalSystemMediaTransportControlsSessionManager manager;
        private static MC.GlobalSystemMediaTransportControlsSession session;
        private static readonly object gate = new object();
        private static Timer poll;
        private static double posSec, startSec;
        private static DateTime posStamp = DateTime.UtcNow, seekAt = DateTime.MinValue;
        private static string trackKey = "", artKey = "";
        private static long artHash;                 // content hash of the bytes behind Art (0: none)
        private static object lastThumb;             // the thumbnail Art was last loaded from
        private static int artSeq, mediaSeq, pollCount;
        private static int mediaApplied;             // UI thread: seq of the newest media read applied so far
        private static int gen;                      // bumped by Start and Stop, so a late reply from an older Start is ignored
        private static volatile bool stopped;
        private static bool started;

        private const int PollMs = 2000;                 // safety net for apps that forget to raise events
        private const int MediaPollEvery = 15;           // re-read title/art every 15th poll (30 s) in case an event was missed
        private const uint MaxArtBytes = 8 * 1024 * 1024;
        private const double SeekTrustSec = 6;           // how long our own seek beats older timeline reports

        /// <summary>Playback position in seconds, moving on by itself while playing.</summary>
        public static double PositionSec
        {
            get
            {
                double p = posSec;
                if (IsPlaying) p += (DateTime.UtcNow - posStamp).TotalSeconds;
                if (DurationSec > 0 && p > DurationSec) p = DurationSec;
                return Math.Max(0, p);
            }
        }

        /// <summary>Starts listening (on the UI thread; later calls do nothing). Never throws.</summary>
        public static void Start()
        {
            if (started) return;
            started = true;
            ui = Dispatcher.CurrentDispatcher;
            stopped = false;
            int g;
            lock (gate) g = ++gen;
            try { StartCore(g); }
            catch (Exception ex) { Available = false; Program.Log("Now Playing unavailable: " + ex.Message); }
        }

        // Separate and not inlined: on a Windows without SMTC the type load fails when this method is
        // compiled, which Start can then catch.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StartCore(int g)
        {
            var op = MC.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            op.Completed = (o, status) =>
            {
                try
                {
                    if (status != WF.AsyncStatus.Completed) return;
                    var m = o.GetResults();
                    if (m == null) return;
                    lock (gate)
                    {
                        if (stopped || g != gen) return;   // Stop (or a newer Start) came first
                        manager = m;
                    }
                    m.CurrentSessionChanged += OnCurrentSessionChanged;
                    m.SessionsChanged += OnSessionsChanged;
                    bool stale;
                    lock (gate)
                    {
                        // Stop may have run while we subscribed; then it couldn't see these handlers.
                        stale = stopped || g != gen;
                        if (!stale) poll = new Timer(s => SafePoll(), null, PollMs, PollMs);
                    }
                    if (stale) { Unsubscribe(m); return; }
                    Post(() => { Available = true; Raise(); });
                    PickSession();
                }
                catch (Exception ex) { Program.Log(ex); }
            };
        }

        public static void Stop()
        {
            stopped = true;
            started = false;
            Timer t;
            MC.GlobalSystemMediaTransportControlsSession s;
            MC.GlobalSystemMediaTransportControlsSessionManager m;
            lock (gate)
            {
                gen++;
                t = poll; poll = null;
                s = session; session = null;
                m = manager; manager = null;
            }
            try { if (t != null) t.Dispose(); } catch (Exception ex) { Program.Log(ex); }
            try
            {
                if (s != null) Detach(s);
                if (m != null) Unsubscribe(m);
            }
            catch (Exception ex) { Program.Log(ex); }

            // Forget the old state so nothing keeps showing a "playing" track. Post() drops work once
            // stopped, so this goes to the UI thread directly.
            var d = ui;
            if (d == null) return;
            Action clear = () =>
            {
                try { ResetState(true); HasSession = false; AppName = ""; Raise(); }
                catch (Exception ex) { Program.Log(ex); }
            };
            if (d.CheckAccess()) clear();
            else d.BeginInvoke(clear);
        }

        private static void Unsubscribe(MC.GlobalSystemMediaTransportControlsSessionManager m)
        {
            try
            {
                m.CurrentSessionChanged -= OnCurrentSessionChanged;
                m.SessionsChanged -= OnSessionsChanged;
            }
            catch { }
        }

        // ------------------------------------------------------------------ controls (fire and forget)
        public static void PlayPause()
        {
            var s = Current();
            if (s == null) return;
            Rebase(IsPlaying);
            IsPlaying = !IsPlaying;   // answer the click at once; the app's own event confirms it
            Raise();
            Fire(() => s.TryTogglePlayPauseAsync());
        }

        public static void Next() { var s = Current(); if (s != null) Fire(() => s.TrySkipNextAsync()); }
        public static void Previous() { var s = Current(); if (s != null) Fire(() => s.TrySkipPreviousAsync()); }

        public static void Seek(double seconds)
        {
            var s = Current();
            if (s == null) return;
            seconds = Math.Max(0, DurationSec > 0 ? Math.Min(DurationSec, seconds) : seconds);
            posSec = seconds;
            posStamp = DateTime.UtcNow;
            seekAt = posStamp;
            Raise();
            long ticks = TimeSpan.FromSeconds(seconds + startSec).Ticks;
            Fire(() => s.TryChangePlaybackPositionAsync(ticks));
        }

        public static void ToggleShuffle()
        {
            var s = Current();
            if (s == null) return;
            bool on = !(Shuffle ?? false);
            Shuffle = on;
            Raise();
            Fire(() => s.TryChangeShuffleActiveAsync(on));
        }

        /// <summary>Off, then all, then one (the order Music uses).</summary>
        public static void CycleRepeat()
        {
            var s = Current();
            if (s == null) return;
            int next = Repeat == 2 ? 1 : Repeat == 1 ? 0 : 2;
            Repeat = next;
            Raise();
            var mode = next == 2 ? global::Windows.Media.MediaPlaybackAutoRepeatMode.List
                     : next == 1 ? global::Windows.Media.MediaPlaybackAutoRepeatMode.Track
                     : global::Windows.Media.MediaPlaybackAutoRepeatMode.None;
            Fire(() => s.TryChangeAutoRepeatModeAsync(mode));
        }

        private static MC.GlobalSystemMediaTransportControlsSession Current()
        {
            lock (gate) return session;
        }

        /// <summary>Starts a WinRT call and swallows whatever it reports: the app's events tell us the outcome.</summary>
        private static void Fire(Func<WF.IAsyncOperation<bool>> start)
        {
            ThreadPool.QueueUserWorkItem(x =>
            {
                try
                {
                    var op = start();
                    op.Completed = (o, st) => { try { if (st == WF.AsyncStatus.Completed) o.GetResults(); } catch { } };
                }
                catch (Exception ex) { Program.Log(ex); }
            });
        }

        // ------------------------------------------------------------------ session tracking
        private static void OnCurrentSessionChanged(MC.GlobalSystemMediaTransportControlsSessionManager m, MC.CurrentSessionChangedEventArgs a) { PickSession(); }
        private static void OnSessionsChanged(MC.GlobalSystemMediaTransportControlsSessionManager m, MC.SessionsChangedEventArgs a) { PickSession(); }
        private static void OnMedia(MC.GlobalSystemMediaTransportControlsSession s, MC.MediaPropertiesChangedEventArgs a) { ReadMedia(s); }
        private static void OnPlayback(MC.GlobalSystemMediaTransportControlsSession s, MC.PlaybackInfoChangedEventArgs a) { ReadPlayback(s); }
        private static void OnTimeline(MC.GlobalSystemMediaTransportControlsSession s, MC.TimelinePropertiesChangedEventArgs a) { ReadTimeline(s); }

        private static void SafePoll()
        {
            try
            {
                if (stopped) return;
                PickSession();
                var s = Current();
                if (s == null) return;
                ReadPlayback(s);
                ReadTimeline(s);
                // No title yet (the last read failed or was dropped), or now and then in case an app forgot its event.
                if (trackKey.Length == 0 || Interlocked.Increment(ref pollCount) % MediaPollEvery == 0) ReadMedia(s);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>Windows' "current" session, unless another one is the one actually playing.</summary>
        private static void PickSession()
        {
            try
            {
                if (stopped) return;
                MC.GlobalSystemMediaTransportControlsSessionManager m;
                lock (gate) m = manager;
                if (m == null) return;
                var all = new List<MC.GlobalSystemMediaTransportControlsSession>();
                foreach (var x in m.GetSessions()) if (x != null) all.Add(x);
                var winCurrent = m.GetCurrentSession();
                var pick = winCurrent;
                if (pick == null || !Playing(pick))
                {
                    foreach (var x in all)
                        if (Playing(x)) { pick = x; break; }
                    if (pick == null && all.Count > 0) pick = all[0];
                }

                // Sessions are compared as objects, so two windows of one browser are told apart. Only move off
                // the held session when it has gone, or when the pick is playing and the held one isn't.
                var cur = Current();
                bool change, quiet = false;
                if (ReferenceEquals(pick, cur)) change = false;
                else if (pick == null || cur == null) change = true;
                else
                {
                    bool takeOver = Playing(pick) && !Playing(cur);
                    change = takeOver || !Present(cur, all, winCurrent);
                    // Windows hands out a separate object for the "current" session than for the same one in the
                    // list; a same-app swap that isn't a takeover is probably that, so keep what we show.
                    quiet = change && !takeOver && SameApp(pick, cur);
                }
                if (!change) return;
                lock (gate)
                {
                    if (stopped || !ReferenceEquals(session, cur)) return;   // stopped, or another pick won the race
                    if (session != null) Detach(session);
                    session = pick;
                    if (pick != null) Attach(pick);
                }

                var p = pick;
                string app = p != null ? Friendly(AppId(p)) : "";
                Post(() =>
                {
                    if (!IsCurrent(p)) return;   // switched again meanwhile
                    if (!quiet) ResetState(p == null);
                    HasSession = p != null;
                    AppName = app;
                    Raise();
                });
                if (p == null) return;
                ReadPlayback(p);
                ReadTimeline(p);
                ReadMedia(p);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        private static bool Present(MC.GlobalSystemMediaTransportControlsSession s, List<MC.GlobalSystemMediaTransportControlsSession> all, MC.GlobalSystemMediaTransportControlsSession winCurrent)
        {
            if (ReferenceEquals(s, winCurrent)) return true;
            foreach (var x in all) if (ReferenceEquals(x, s)) return true;
            return false;
        }

        private static bool SameApp(MC.GlobalSystemMediaTransportControlsSession a, MC.GlobalSystemMediaTransportControlsSession b)
        {
            string x = AppId(a), y = AppId(b);
            return x != null && x == y;
        }

        private static string AppId(MC.GlobalSystemMediaTransportControlsSession s)
        {
            try { return s.SourceAppUserModelId; } catch { return null; }   // the app may already be gone
        }

        private static bool Playing(MC.GlobalSystemMediaTransportControlsSession s)
        {
            try
            {
                var pi = s.GetPlaybackInfo();
                return pi != null && pi.PlaybackStatus == MC.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            }
            catch { return false; }
        }

        private static void Attach(MC.GlobalSystemMediaTransportControlsSession s)
        {
            try
            {
                s.MediaPropertiesChanged += OnMedia;
                s.PlaybackInfoChanged += OnPlayback;
                s.TimelinePropertiesChanged += OnTimeline;
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        private static void Detach(MC.GlobalSystemMediaTransportControlsSession s)
        {
            try
            {
                s.MediaPropertiesChanged -= OnMedia;
                s.PlaybackInfoChanged -= OnPlayback;
                s.TimelinePropertiesChanged -= OnTimeline;
            }
            catch { }   // the app may already be gone
        }

        private static bool IsCurrent(MC.GlobalSystemMediaTransportControlsSession s)
        {
            lock (gate) return ReferenceEquals(s, session);
        }

        /// <summary>UI thread: forgets the old session's track, art and timeline (and cancels its pending art).</summary>
        private static void ResetState(bool stopPlaying)
        {
            Title = Artist = Album = "";
            TrackNumber = TrackCount = 0;
            Art = Ambient = null; HasTint = false;
            trackKey = artKey = ""; artHash = 0; lastThumb = null;
            artSeq++;
            DurationSec = 0; posSec = 0; startSec = 0;
            posStamp = DateTime.UtcNow; seekAt = DateTime.MinValue;
            Shuffle = null; Repeat = -1;
            CanPlayPause = CanNext = CanPrevious = CanSeek = CanShuffle = CanRepeat = false;
            // Between two sessions the new one's playback read follows at once; dropping IsPlaying here
            // would look like a pause to the menu bar pill.
            if (stopPlaying) IsPlaying = false;
        }

        // ------------------------------------------------------------------ reading
        private static void ReadPlayback(MC.GlobalSystemMediaTransportControlsSession s)
        {
            try
            {
                if (!IsCurrent(s)) return;
                var pi = s.GetPlaybackInfo();
                if (pi == null) return;
                bool playing = pi.PlaybackStatus == MC.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                bool? shuffle = pi.IsShuffleActive;
                var rm = pi.AutoRepeatMode;
                int repeat = rm == null ? -1 : rm.Value == global::Windows.Media.MediaPlaybackAutoRepeatMode.Track ? 1
                           : rm.Value == global::Windows.Media.MediaPlaybackAutoRepeatMode.List ? 2 : 0;
                var c = pi.Controls;
                bool cpp = c.IsPlayPauseToggleEnabled || c.IsPlayEnabled || c.IsPauseEnabled;
                bool cn = c.IsNextEnabled, cp = c.IsPreviousEnabled, cs = c.IsPlaybackPositionEnabled;
                bool csh = c.IsShuffleEnabled, cr = c.IsRepeatEnabled;
                Post(() =>
                {
                    if (!IsCurrent(s)) return;   // the session changed while this was on its way
                    bool diff = playing != IsPlaying || shuffle != Shuffle || repeat != Repeat || cpp != CanPlayPause || cn != CanNext
                             || cp != CanPrevious || cs != CanSeek || csh != CanShuffle || cr != CanRepeat;
                    if (playing != IsPlaying) Rebase(IsPlaying);
                    IsPlaying = playing; Shuffle = shuffle; Repeat = repeat;
                    CanPlayPause = cpp; CanNext = cn; CanPrevious = cp; CanSeek = cs; CanShuffle = csh; CanRepeat = cr;
                    if (diff) Raise();
                });
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        private static void ReadTimeline(MC.GlobalSystemMediaTransportControlsSession s)
        {
            try
            {
                if (!IsCurrent(s)) return;
                var t = s.GetTimelineProperties();
                if (t == null) return;
                double start = t.StartTime.TotalSeconds;
                double dur = Math.Max(0, (t.EndTime - t.StartTime).TotalSeconds);
                double pos = (t.Position - t.StartTime).TotalSeconds;
                DateTime stamp = t.LastUpdatedTime.UtcDateTime;
                DateTime now = DateTime.UtcNow;
                bool stale = stamp < seekAt;
                // Many apps only update this time on play, pause and seek, so an old one is normal on a long video.
                // Only distrust a time that can't be right: in the future, unset, or one that runs past the end.
                if (stamp > now || stamp.Year < 2000 || (dur > 0 && pos + (now - stamp).TotalSeconds > dur)) stamp = now;
                Post(() =>
                {
                    if (!IsCurrent(s)) return;
                    // Many apps only refresh their timeline lazily: don't let an old report undo our own seek.
                    bool keepOurs = stale && (DateTime.UtcNow - seekAt).TotalSeconds < SeekTrustSec;
                    double before = PositionSec;
                    bool durChanged = Math.Abs(dur - DurationSec) > 0.5;
                    startSec = start;
                    DurationSec = dur;
                    if (!keepOurs) { posSec = pos; posStamp = stamp; }
                    if (durChanged || Math.Abs(PositionSec - before) > 1.5) Raise();
                    // A new length usually means a new track: make sure the title isn't left behind.
                    if (durChanged && dur > 0) ThreadPool.QueueUserWorkItem(x => ReadMedia(s));
                });
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        private static void ReadMedia(MC.GlobalSystemMediaTransportControlsSession s)
        {
            try
            {
                if (!IsCurrent(s)) return;
                // Reads can finish out of order: an older one must never overwrite a newer one.
                int seq = Interlocked.Increment(ref mediaSeq);
                var op = s.TryGetMediaPropertiesAsync();
                op.Completed = (o, st) =>
                {
                    try
                    {
                        if (st != WF.AsyncStatus.Completed || !IsCurrent(s)) return;
                        var p = o.GetResults();
                        if (p == null) return;
                        string title = p.Title ?? "", artist = p.Artist ?? "", album = p.AlbumTitle ?? "";
                        if (artist.Length == 0) artist = p.AlbumArtist ?? "";
                        int num = p.TrackNumber, count = p.AlbumTrackCount;
                        string key = title + "\n" + artist + "\n" + album;
                        var thumb = p.Thumbnail;
                        Post(() =>
                        {
                            // Older than what's already shown: drop it. (A newer read that failed doesn't block it.)
                            if (seq < mediaApplied || !IsCurrent(s)) return;
                            mediaApplied = seq;
                            bool newTrack = key != trackKey;
                            bool diff = newTrack || num != TrackNumber || count != TrackCount;
                            Title = title; Artist = artist; Album = album; TrackNumber = num; TrackCount = count;
                            if (newTrack)
                            {
                                trackKey = key;
                                TrackVersion++;
                                // Keep the old art until the new picture is decoded (no grey flash between songs),
                                // unless the new track has none at all.
                                if (thumb == null) { Art = Ambient = null; HasTint = false; artKey = ""; artHash = 0; lastThumb = null; artSeq++; }
                            }
                            if (diff) Raise();
                            // A new thumbnail object may hold a new picture for the same track; LoadArt skips
                            // the decode if the bytes turn out the same.
                            if (thumb != null && (newTrack || artKey != key || Art == null || !ReferenceEquals(thumb, lastThumb)))
                            {
                                lastThumb = thumb;
                                LoadArt(thumb, key);
                            }
                        });
                    }
                    catch (Exception ex) { Program.Log(ex); }
                };
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>UI thread: reads the thumbnail's bytes, then decodes them, both off the UI thread.</summary>
        private static void LoadArt(WS.IRandomAccessStreamReference thumb, string key)
        {
            int seq = ++artSeq;
            long shown = Art != null ? artHash : 0;
            ThreadPool.QueueUserWorkItem(x =>
            {
                try
                {
                    var open = thumb.OpenReadAsync();
                    open.Completed = (o, st) =>
                    {
                        WS.IRandomAccessStreamWithContentType stream = null;
                        WS.DataReader reader = null;
                        bool handedOn = false;   // the load callback below owns (and disposes) stream and reader
                        try
                        {
                            if (st != WF.AsyncStatus.Completed) return;
                            stream = o.GetResults();
                            if (stream == null) return;
                            ulong size = stream.Size;
                            if (size == 0 || size > MaxArtBytes) return;
                            reader = new WS.DataReader(stream.GetInputStreamAt(0));
                            var load = reader.LoadAsync((uint)size);
                            var r = reader;
                            var sm = stream;
                            handedOn = true;
                            load.Completed = (lo, lst) =>
                            {
                                byte[] bytes = null;
                                try
                                {
                                    if (lst == WF.AsyncStatus.Completed)
                                    {
                                        uint got = lo.GetResults();
                                        bytes = new byte[got];
                                        r.ReadBytes(bytes);
                                    }
                                }
                                catch (Exception ex) { Program.Log(ex); bytes = null; }
                                finally { Dispose(r); Dispose(sm); }
                                if (bytes != null && bytes.Length > 0) ThreadPool.QueueUserWorkItem(y => DecodeArt(bytes, key, seq, shown));
                                else ArtFailed(key, seq);
                            };
                        }
                        catch (Exception ex) { Program.Log(ex); handedOn = false; }
                        finally
                        {
                            if (!handedOn) { Dispose(reader); Dispose(stream); ArtFailed(key, seq); }
                        }
                    };
                }
                catch (Exception ex) { Program.Log(ex); ArtFailed(key, seq); }
            });
        }

        /// <summary>Pool thread: decodes the art and its backdrop, then hands the finished, frozen pictures over.</summary>
        private static void DecodeArt(byte[] bytes, string key, int seq, long shown)
        {
            try
            {
                if (seq != Thread.VolatileRead(ref artSeq)) return;   // a newer picture is already on its way
                long hash = Hash(bytes);
                if (hash == shown)
                {
                    // Same picture as the one showing (say, the next song of the album): nothing to decode.
                    Post(() => { if (seq == artSeq && key == trackKey && Art != null && artHash == hash) artKey = key; });
                    return;
                }
                BitmapSource art, amb;
                Color tint;
                Decode(bytes, out art, out amb, out tint);
                Post(() =>
                {
                    if (seq != artSeq || key != trackKey) return;
                    Art = art; Ambient = amb; Tint = tint; HasTint = true;
                    artKey = key; artHash = hash;
                    Raise();
                });
            }
            catch (Exception ex) { Program.Log(ex); ArtFailed(key, seq); }
        }

        /// <summary>The newest art load failed: don't leave the previous song's picture and colour up.</summary>
        private static void ArtFailed(string key, int seq)
        {
            Post(() =>
            {
                // Art that already belongs to this track (from an earlier load) is still right, so it stays.
                if (seq != artSeq || key != trackKey || artKey == key) return;
                if (Art == null && Ambient == null && !HasTint) return;
                Art = Ambient = null; HasTint = false; artKey = ""; artHash = 0;
                Raise();
            });
        }

        private static void Dispose(IDisposable d)
        {
            if (d == null) return;
            try { d.Dispose(); } catch { }
        }

        /// <summary>64-bit FNV-1a of the bytes: enough to tell whether a picture really changed.</summary>
        private static long Hash(byte[] b)
        {
            unchecked
            {
                ulong h = 14695981039346656037UL;
                for (int i = 0; i < b.Length; i++) { h ^= b[i]; h *= 1099511628211UL; }
                h ^= (ulong)b.Length;
                return h == 0 ? 1 : (long)h;
            }
        }

        /// <summary>Self-test only (--selftest): pretend a track is playing, with the given art (PNG/JPEG bytes).</summary>
        internal static void FakeForTest(string title, string artist, string album, string app, byte[] art)
        {
            Available = true; HasSession = true; IsPlaying = true;
            Title = title; Artist = artist; Album = album; AppName = app;
            DurationSec = 214; posSec = 63; posStamp = DateTime.UtcNow;
            CanPlayPause = CanNext = CanPrevious = CanSeek = CanShuffle = CanRepeat = true;
            Shuffle = false; Repeat = 0;
            trackKey = "selftest"; TrackVersion++;
            if (art != null)
            {
                // Decoded right here so the art is up before the test takes its pictures.
                try
                {
                    BitmapSource a, amb;
                    Color tint;
                    Decode(art, out a, out amb, out tint);
                    Art = a; Ambient = amb; Tint = tint; HasTint = true;
                    artKey = "selftest"; artHash = Hash(art); artSeq++;
                }
                catch (Exception ex) { Program.Log(ex); }
            }
            Raise();
        }

        /// <summary>Any thread: the art at up to 400 px, its soft backdrop and its colour, all frozen.</summary>
        private static void Decode(byte[] bytes, out BitmapSource art, out BitmapSource ambient, out Color tint)
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = 400;
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();
            art = bmp;
            ambient = MakeAmbient(bytes, out tint);
        }

        /// <summary>
        /// Shrinks the art to 8x8 (the decoder's high-quality downscale does the averaging), finds its most
        /// vivid colour, and smoothly re-enlarges it to 48x48: a cheap, very soft "blurred art" backdrop.
        /// </summary>
        private static BitmapSource MakeAmbient(byte[] bytes, out Color tint)
        {
            const int S = 8, Big = 48;
            var small = new BitmapImage();
            small.BeginInit();
            small.CacheOption = BitmapCacheOption.OnLoad;
            small.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            small.DecodePixelWidth = S;
            small.DecodePixelHeight = S;
            small.StreamSource = new MemoryStream(bytes);
            small.EndInit();
            var conv = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            var px = new int[w * h];
            conv.CopyPixels(px, w * 4, 0);

            // Most vivid colour: average weighted by saturation, ignoring near-black and near-white.
            double tr = 0, tg = 0, tb = 0, tw = 0;
            foreach (int c in px)
            {
                double r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                double mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
                double sat = mx <= 0 ? 0 : (mx - mn) / mx, lum = mx / 255.0;
                double wgt = 0.02 + sat * sat * (lum > 0.15 && lum < 0.97 ? 1 : 0.1);
                tr += r * wgt; tg += g * wgt; tb += b * wgt; tw += wgt;
            }
            tint = Vivid(tr / tw, tg / tw, tb / tw);

            // Bilinear re-enlarge, slightly darkened and saturated so white text stays readable.
            var outPx = new int[Big * Big];
            for (int j = 0; j < Big; j++)
            {
                double fy = (j + 0.5) * h / Big - 0.5;
                int y0 = Clamp((int)Math.Floor(fy), 0, h - 1), y1 = Clamp(y0 + 1, 0, h - 1);
                double vy = Math.Max(0, Math.Min(1, fy - Math.Floor(fy)));
                for (int i = 0; i < Big; i++)
                {
                    double fx = (i + 0.5) * w / Big - 0.5;
                    int x0 = Clamp((int)Math.Floor(fx), 0, w - 1), x1 = Clamp(x0 + 1, 0, w - 1);
                    double vx = Math.Max(0, Math.Min(1, fx - Math.Floor(fx)));
                    double r = 0, g = 0, b = 0;
                    Mix(px[y0 * w + x0], (1 - vx) * (1 - vy), ref r, ref g, ref b);
                    Mix(px[y0 * w + x1], vx * (1 - vy), ref r, ref g, ref b);
                    Mix(px[y1 * w + x0], (1 - vx) * vy, ref r, ref g, ref b);
                    Mix(px[y1 * w + x1], vx * vy, ref r, ref g, ref b);
                    double l = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                    r = (l + (r - l) * 1.3) * 0.62; g = (l + (g - l) * 1.3) * 0.62; b = (l + (b - l) * 1.3) * 0.62;
                    outPx[j * Big + i] = unchecked((int)0xFF000000) | (C8(r) << 16) | (C8(g) << 8) | C8(b);
                }
            }
            // Two light box-blur passes take the bilinear "diamond" pattern out of the enlarged 8x8.
            var tmp = new int[outPx.Length];
            for (int pass = 0; pass < 2; pass++) { Box(outPx, tmp, Big, 1, 0); Box(tmp, outPx, Big, 0, 1); }
            var amb = BitmapSource.Create(Big, Big, 96, 96, PixelFormats.Bgra32, null, outPx, Big * 4);
            amb.Freeze();
            return amb;
        }

        /// <summary>Pushes a colour to a lively, readable brightness for buttons and waveforms.</summary>
        private static Color Vivid(double r, double g, double b)
        {
            double mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
            if (mx < 1) return Color.FromRgb(0xE8, 0xE8, 0xED);
            if ((mx - mn) / mx < 0.12) return Color.FromRgb(0xE8, 0xE8, 0xED);   // greyscale art: plain light grey
            double k = 235 / mx;
            r *= k; g *= k; b *= k;
            double l = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            if (l < 120) { double lift = (120 - l) * 0.8; r += lift; g += lift; b += lift; }
            return Color.FromRgb((byte)C8(r), (byte)C8(g), (byte)C8(b));
        }

        /// <summary>Radius-3 box blur along one axis of a square, opaque image.</summary>
        private static void Box(int[] src, int[] dst, int n, int dx, int dy)
        {
            const int R = 3;
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    int r = 0, g = 0, b = 0;
                    for (int k = -R; k <= R; k++)
                    {
                        int x = Clamp(i + k * dx, 0, n - 1), y = Clamp(j + k * dy, 0, n - 1);
                        int c = src[y * n + x];
                        r += (c >> 16) & 0xFF; g += (c >> 8) & 0xFF; b += c & 0xFF;
                    }
                    const int d = 2 * R + 1;
                    dst[j * n + i] = unchecked((int)0xFF000000) | (r / d << 16) | (g / d << 8) | (b / d);
                }
        }

        private static void Mix(int c, double wgt, ref double r, ref double g, ref double b)
        {
            r += ((c >> 16) & 0xFF) * wgt; g += ((c >> 8) & 0xFF) * wgt; b += (c & 0xFF) * wgt;
        }

        private static int Clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }
        private static int C8(double v) { return v <= 0 ? 0 : v >= 255 ? 255 : (int)v; }

        // ------------------------------------------------------------------ helpers
        /// <summary>Freezes the extrapolated position, e.g. when play/pause flips.</summary>
        private static void Rebase(bool wasPlaying)
        {
            double p = posSec;
            if (wasPlaying) p += (DateTime.UtcNow - posStamp).TotalSeconds;
            if (DurationSec > 0) p = Math.Min(p, DurationSec);
            posSec = Math.Max(0, p);
            posStamp = DateTime.UtcNow;
        }

        private static void Post(Action a)
        {
            var d = ui;
            if (d == null || stopped) return;
            // Checked again on arrival: work queued just before Stop() must not bring old state back.
            d.BeginInvoke(new Action(() => { if (stopped) return; try { a(); } catch (Exception ex) { Program.Log(ex); } }));
        }

        private static void Raise()
        {
            var h = Changed;
            if (h == null) return;
            try { h(); } catch (Exception ex) { Program.Log(ex); }
        }

        private static readonly Dictionary<string, string> knownApps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "spotify", "Spotify" }, { "zunemusic", "Media Player" }, { "zunevideo", "Movies & TV" },
            { "applemusic", "Apple Music" }, { "appleinc.itunes", "iTunes" }, { "msedge", "Microsoft Edge" },
            { "chrome", "Google Chrome" }, { "308046b0af4a39cb", "Firefox" }, { "firefox", "Firefox" },
            { "brave", "Brave" }, { "opera", "Opera" }, { "vivaldi", "Vivaldi" }, { "vlc", "VLC" },
            { "foobar2000", "foobar2000" }, { "musicbee", "MusicBee" }, { "tidal", "TIDAL" }, { "deezer", "Deezer" },
            { "amazonmusic", "Amazon Music" }, { "youtube", "YouTube Music" }, { "discord", "Discord" },
        };

        /// <summary>"SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify" -> "Spotify".</summary>
        private static string Friendly(string id)
        {
            if (string.IsNullOrEmpty(id)) return "an app";
            string low = id.ToLowerInvariant();
            foreach (var kv in knownApps) if (low.Contains(kv.Key)) return kv.Value;
            string s = id;
            int bang = s.LastIndexOf('!');
            if (bang >= 0 && bang < s.Length - 1) s = s.Substring(bang + 1);
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4);
            int dot = s.LastIndexOf('.');
            if (dot >= 0 && dot < s.Length - 1) s = s.Substring(dot + 1);
            return s.Length == 0 ? "an app" : char.ToUpperInvariant(s[0]) + s.Substring(1);
        }
    }

    /// <summary>Live output level of the default speakers (Core Audio IAudioMeterInformation).</summary>
    internal static class AudioMeter
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class MMDeviceEnumeratorCom { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int mask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioMeterInformation
        {
            [PreserveSig] int GetPeakValue(out float peak);
        }

        private const int eRender = 0, eMultimedia = 1, CLSCTX_ALL = 23;
        private const int RefreshEveryMs = 8000;   // re-open now and then so a new default output is followed

        private static IAudioMeterInformation meter;
        private static DateTime opened, nextTry;
        private static bool broken;

        /// <summary>0..1 peak of what the speakers are playing right now (0 if unknown).</summary>
        public static float Peak()
        {
            if (broken) return 0;
            try
            {
                if (meter != null && (DateTime.UtcNow - opened).TotalMilliseconds > RefreshEveryMs) Close();
                if (meter == null && DateTime.UtcNow >= nextTry)
                {
                    Open();
                    // No speakers right now: wait a little before asking again (only after a failed try,
                    // so the wait can't keep sliding forward and stop retries for good).
                    if (meter == null) nextTry = DateTime.UtcNow.AddSeconds(5);
                }
                if (meter == null) return 0;
                float p;
                if (meter.GetPeakValue(out p) != 0) { Close(); return 0; }
                return p < 0 ? 0 : p > 1 ? 1 : p;
            }
            catch (Exception ex) { Program.Log(ex); broken = true; Close(); return 0; }
        }

        public static void Close()
        {
            if (meter != null && Marshal.IsComObject(meter)) Marshal.ReleaseComObject(meter);
            meter = null;
        }

        private static void Open()
        {
            object en = null;
            IMMDevice dev = null;
            try
            {
                en = new MMDeviceEnumeratorCom();
                if (((IMMDeviceEnumerator)en).GetDefaultAudioEndpoint(eRender, eMultimedia, out dev) != 0 || dev == null) return;
                Guid iid = typeof(IAudioMeterInformation).GUID;
                object o;
                if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o) != 0) return;
                meter = o as IAudioMeterInformation;
                if (meter == null && o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
                opened = DateTime.UtcNow;
            }
            finally
            {
                if (dev != null && Marshal.IsComObject(dev)) Marshal.ReleaseComObject(dev);
                if (en != null && Marshal.IsComObject(en)) Marshal.ReleaseComObject(en);
            }
        }
    }
}
