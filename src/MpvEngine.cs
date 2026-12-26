using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace YaytsePlayer
{
    public class MpvStateSnapshot
    {
        public bool paused { get; set; }
        public bool idle { get; set; }
        public double timePos { get; set; }
        public double duration { get; set; }
        public double speed { get; set; }
        public double volume { get; set; }
        public bool muted { get; set; }
        public int rotate { get; set; }
        public bool flipH { get; set; }
        public bool flipV { get; set; }
        public double zoom { get; set; }
        public int zoomPct { get; set; }
        public double panX { get; set; }
        public double panY { get; set; }
        public bool hasVideo { get; set; }
        public bool hasVideoTrack { get; set; }
        public bool hasAudio { get; set; }
        public bool fileLoaded { get; set; }
        public bool subVisible { get; set; }
        public string path { get; set; }
        public string title { get; set; }
        public string fileFormat { get; set; }
        public string videoCodec { get; set; }
        public string audioCodec { get; set; }
        public int videoWidth { get; set; }
        public int videoHeight { get; set; }
        public double fps { get; set; }
        public int sampleRate { get; set; }
        public int channels { get; set; }
        public long fileSize { get; set; }
        public string pixelFormat { get; set; }
        public double bitrate { get; set; }
        public string trackListJson { get; set; }
        public string chapterListJson { get; set; }

        public MpvStateSnapshot()
        {
            paused = true;
            idle = true;
            speed = 1.0;
            volume = 100.0;
            zoom = 0.0;
            zoomPct = 100;
            subVisible = true;
            path = "";
            title = "";
            fileFormat = "";
            videoCodec = "";
            audioCodec = "";
            pixelFormat = "";
            trackListJson = "[]";
            chapterListJson = "[]";
        }
    }

    public sealed class MpvEngine : IDisposable
    {
        private const string DllName = "libmpv-2.dll";

        private const int MPV_FORMAT_NONE = 0;
        private const int MPV_FORMAT_FLAG = 3;
        private const int MPV_FORMAT_INT64 = 4;
        private const int MPV_FORMAT_DOUBLE = 5;
        private const int MPV_FORMAT_NODE_MAP = 8;
        private const int MPV_FORMAT_BYTE_ARRAY = 9;

        private const int MPV_EVENT_NONE = 0;
        private const int MPV_EVENT_SHUTDOWN = 1;
        private const int MPV_EVENT_START_FILE = 6;
        private const int MPV_EVENT_END_FILE = 7;
        private const int MPV_EVENT_FILE_LOADED = 8;
        private const int MPV_EVENT_CLIENT_MESSAGE = 16;
        private const int MPV_EVENT_VIDEO_RECONFIG = 17;
        private const int MPV_EVENT_AUDIO_RECONFIG = 18;
        private const int MPV_EVENT_PLAYBACK_RESTART = 21;
        private const int MPV_EVENT_PROPERTY_CHANGE = 22;

        [StructLayout(LayoutKind.Sequential)]
        private struct MpvEvent
        {
            public int event_id;
            public int error;
            public ulong reply_userdata;
            public IntPtr data;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MpvEventProperty
        {
            public IntPtr name;
            public int format;
            public IntPtr data;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MpvEventClientMessage
        {
            public int num_args;
            public IntPtr args;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MpvEventEndFile
        {
            public int reason;
            public int error;
        }

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct MpvNode
        {
            [FieldOffset(0)] public long int64;
            [FieldOffset(0)] public IntPtr ptr;
            [FieldOffset(8)] public int format;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MpvNodeList
        {
            public int num;
            public IntPtr values;
            public IntPtr keys;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MpvByteArray
        {
            public IntPtr data;
            public UIntPtr size;
        }

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr mpv_create();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int mpv_initialize(IntPtr ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void mpv_terminate_destroy(IntPtr ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void mpv_wakeup(IntPtr ctx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int mpv_set_option_string(IntPtr ctx, byte[] name, byte[] data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int mpv_set_property_string(IntPtr ctx, byte[] name, byte[] data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr mpv_get_property_string(IntPtr ctx, byte[] name);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void mpv_free(IntPtr data);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int mpv_command(IntPtr ctx, IntPtr[] args);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int mpv_command_ret(IntPtr ctx, IntPtr[] args, out MpvNode result);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void mpv_free_node_contents(ref MpvNode node);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int mpv_observe_property(IntPtr ctx, ulong reply_userdata, byte[] name, int format);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

        private IntPtr _ctx = IntPtr.Zero;
        private Thread _eventThread;
        private Thread _zoomThread;
        private readonly ManualResetEventSlim _zoomWake = new ManualResetEventSlim(false);
        private double _animZoom = 0.0;
        private double _animPanX = 0.0;
        private double _animPanY = 0.0;
        private volatile bool _running;
        private readonly object _lock = new object();
        private double _pendingStartSeconds = 0;
        private bool _eofFiredForCurrent = false;
        private int _speedGuardUntil = 0;
        private int _volGuardUntil = 0;
        private int _rotGuardUntil = 0;
        private string _hflipShaderPath = "";
        private string _vflipShaderPath = "";
        private string _screenshotDir = "";

        // Cached metadata so GetSnapshot() never stalls libmpv's render thread during resize or playback!
        private volatile bool _metaDirty = true;
        private string _cTitle = "";
        private string _cFileFormat = "";
        private string _cVideoCodec = "";
        private string _cAudioCodec = "";
        private int _cVideoW = 0;
        private int _cVideoH = 0;
        private double _cFps = 0;
        private int _cSampleRate = 0;
        private int _cChannels = 0;
        private long _cFileSize = 0;
        private string _cPixelFormat = "";
        private bool _cHasVideo = false;
        private bool _cHasVideoTrack = false;
        private bool _cHasAudio = false;
        private volatile bool _fileLoadedForCurrent = false;
        private volatile bool _loadingNewFile = false;
        private int _loadingNewFileUntilTick = 0;
        private bool _cSubVisible = true;
        private string _cTrackListJson = "[]";
        private string _cChapterListJson = "[]";

        public bool CachedHasVideo { get { return _cHasVideo && !IsIdle; } }

        public int Rotation { get; private set; }
        public bool FlipH { get; private set; }
        public bool FlipV { get; private set; }
        public double CurrentZoom { get; private set; }
        public double CurrentPanX { get; private set; }
        public double CurrentPanY { get; private set; }
        public double CurrentSpeed { get; private set; }
        public double CurrentVolume { get; private set; }
        public bool IsMuted { get; private set; }
        public bool IsPaused { get; private set; }
        public bool IsIdle { get; private set; }
        public double TimePos { get; private set; }
        public double Duration { get; private set; }
        public string CurrentPath { get; private set; }

        public event Action StateChanged;
        public event Action FileLoaded;
        public event Action<int> EndFile;
        public event Action VideoReconfig;
        public event Action PlaybackRestart;
        public event Action<string> ClientMessage;

        public MpvEngine()
        {
            CurrentSpeed = 1.0;
            CurrentVolume = 100.0;
            CurrentZoom = 0.0;
            IsPaused = true;
            IsIdle = true;
            CurrentPath = "";
        }

        private void RaiseStateChanged() { var h = StateChanged; if (h != null) h(); }
        private void RaiseFileLoaded() { var h = FileLoaded; if (h != null) h(); }
        private void RaiseEndFile(int reason) { var h = EndFile; if (h != null) h(reason); }
        private void RaiseVideoReconfig() { var h = VideoReconfig; if (h != null) h(); }
        private void RaisePlaybackRestart() { var h = PlaybackRestart; if (h != null) h(); }
        private void RaiseClientMessage(string msg) { var h = ClientMessage; if (h != null) h(msg); }

        private static byte[] ToUtf8Z(string s)
        {
            if (s == null) s = "";
            var bytes = Encoding.UTF8.GetBytes(s);
            var res = new byte[bytes.Length + 1];
            Buffer.BlockCopy(bytes, 0, res, 0, bytes.Length);
            return res;
        }

        private static string FromUtf8Ptr(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return null;
            int len = 0;
            while (Marshal.ReadByte(ptr, len) != 0) len++;
            if (len == 0) return "";
            var buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        private void EnsureFlipShaders()
        {
            try
            {
                var shaderDir = Path.Combine(SettingsStore.DataDirectory, "shaders");
                Directory.CreateDirectory(shaderDir);
                _hflipShaderPath = Path.Combine(shaderDir, "hflip.glsl");
                _vflipShaderPath = Path.Combine(shaderDir, "vflip.glsl");

                // MAIN hook runs on GPU after YUV->RGB conversion (works 100% with hwdec=auto-safe / D3D11VA!)
                // and before subtitles/OSD, so OSD text & subtitles remain readable and unmirrored.
                var hGlsl =
                    "//!HOOK MAIN\n" +
                    "//!BIND HOOKED\n" +
                    "vec4 hook() {\n" +
                    "    return HOOKED_tex(vec2(1.0 - HOOKED_pos.x, HOOKED_pos.y));\n" +
                    "}\n";
                var vGlsl =
                    "//!HOOK MAIN\n" +
                    "//!BIND HOOKED\n" +
                    "vec4 hook() {\n" +
                    "    return HOOKED_tex(vec2(HOOKED_pos.x, 1.0 - HOOKED_pos.y));\n" +
                    "}\n";
                File.WriteAllText(_hflipShaderPath, hGlsl, Encoding.ASCII);
                File.WriteAllText(_vflipShaderPath, vGlsl, Encoding.ASCII);
            }
            catch { }
        }

        public void Initialize(IntPtr widHandle, PlayerSettings settings)
        {
            EnsureFlipShaders();

            _ctx = mpv_create();
            if (_ctx == IntPtr.Zero)
                throw new InvalidOperationException("Не удалось создать экземпляр libmpv.");

            if (widHandle != IntPtr.Zero)
            {
                SetOption("wid", widHandle.ToInt64().ToString(CultureInfo.InvariantCulture));
                // vo=gpu-next (libplacebo) uses DXGI_SCALING_NONE so video never stretches like rubber on window resize!
                SetOption("vo", "gpu-next");
                SetOption("gpu-api", "d3d11");
                SetOption("d3d11-flip", "yes");
                SetOption("d3d11-sync-interval", "0");
                SetOption("swapchain-depth", "3");
                SetOption("keepaspect", "yes");
                SetOption("keepaspect-window", "no");
                SetOption("window-dragging", "no");
                SetOption("force-window", "no");
            }
            else
            {
                SetOption("vo", "null");
                SetOption("ao", "null");
            }

            SetOption("hwdec", settings.hwdec ? "auto-safe" : "no");
            SetOption("keep-open", "yes");
            SetOption("prefetch-playlist", "yes");
            SetOption("idle", "yes");
            SetOption("osc", "no");
            SetOption("osd-bar", "no");
            SetOption("osd-level", "1");
            SetOption("osd-font", "Segoe UI");
            SetOption("osd-font-size", "26");
            SetOption("osd-bold", "yes");
            SetOption("osd-color", "#F2F2F2");
            SetOption("osd-border-size", "0");
            SetOption("osd-back-color", "#D4191919");
            SetOption("osd-margin-x", "24");
            SetOption("osd-margin-y", "22");
            SetOption("osd-align-x", "center");
            SetOption("osd-align-y", "top");
            SetOption("osd-duration", "1300");
            SetOption("input-default-bindings", "no");
            SetOption("input-vo-keyboard", "no");
            SetOption("input-cursor", "yes");
            SetOption("cursor-autohide", "no");
            SetOption("audio-pitch-correction", settings.pitchCorrection ? "yes" : "no");
            SetOption("volume-max", "150");
            SetOption("volume", Math.Round(settings.volume).ToString(CultureInfo.InvariantCulture));
            SetOption("sub-auto", "fuzzy");
            SetOption("sub-font", "Segoe UI");
            SetOption("sub-font-size", "44");
            SetOption("audio-display", "no");
            SetOption("background-color", settings.theme == "light" ? "#F7F6F3" : "#191919");

            _screenshotDir = string.IsNullOrWhiteSpace(settings.screenshotDir)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "YaytsePlayer")
                : settings.screenshotDir;
            try { Directory.CreateDirectory(_screenshotDir); } catch { }
            SetOption("screenshot-format", "png");
            SetOption("screenshot-directory", _screenshotDir);

            int err = mpv_initialize(_ctx);
            if (err < 0)
                throw new InvalidOperationException("Ошибка инициализации libmpv: код " + err);

            CurrentVolume = settings.volume;

            // Mouse & fallback key bindings in case mpv's child window receives input
            Command("keybind", "MBTN_LEFT", "script-message ui-click");
            Command("keybind", "MBTN_LEFT_DBL", "script-message ui-dblclick");
            Command("keybind", "MBTN_MID", "script-message ui-mclick");
            Command("keybind", "MBTN_RIGHT", "script-message ui-rclick");
            Command("keybind", "WHEEL_UP", "script-message ui-wheel-up");
            Command("keybind", "WHEEL_DOWN", "script-message ui-wheel-down");
            Command("keybind", "z", "script-message key-z");
            Command("keybind", "c", "script-message key-c");
            Command("keybind", "x", "script-message key-x");
            Command("keybind", "r", "script-message key-r");
            Command("keybind", "R", "script-message key-sr");
            Command("keybind", "h", "script-message key-h");
            Command("keybind", "v", "script-message key-v");
            Command("keybind", "LEFT", "script-message key-left");
            Command("keybind", "RIGHT", "script-message key-right");
            Command("keybind", "Shift+LEFT", "script-message key-sleft");
            Command("keybind", "Shift+RIGHT", "script-message key-sright");
            Command("keybind", "UP", "script-message key-up");
            Command("keybind", "DOWN", "script-message key-down");
            Command("keybind", "SPACE", "script-message key-space");
            Command("keybind", "f", "script-message key-f");
            Command("keybind", "m", "script-message key-m");
            Command("keybind", "s", "script-message key-s");

            Observe("pause", MPV_FORMAT_FLAG, 1);
            Observe("time-pos", MPV_FORMAT_DOUBLE, 2);
            Observe("duration", MPV_FORMAT_DOUBLE, 3);
            Observe("speed", MPV_FORMAT_DOUBLE, 4);
            Observe("volume", MPV_FORMAT_DOUBLE, 5);
            Observe("mute", MPV_FORMAT_FLAG, 6);
            Observe("video-rotate", MPV_FORMAT_INT64, 7);
            Observe("idle-active", MPV_FORMAT_FLAG, 8);
            Observe("eof-reached", MPV_FORMAT_FLAG, 9);
            Observe("track-list/count", MPV_FORMAT_INT64, 10);
            Observe("sub-visibility", MPV_FORMAT_FLAG, 11);
            Observe("video-params/w", MPV_FORMAT_NONE, 12);
            Observe("media-title", MPV_FORMAT_NONE, 13);

            _running = true;
            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "MpvEventLoop" };
            _eventThread.Start();
            _zoomThread = new Thread(ZoomAnimLoop) { IsBackground = true, Name = "MpvSmoothZoom" };
            _zoomThread.Start();
        }

        private void ZoomAnimLoop()
        {
            var sw = Stopwatch.StartNew();
            while (_running)
            {
                _zoomWake.Wait(200);
                _zoomWake.Reset();
                long prevTicks = sw.ElapsedTicks;
                while (_running)
                {
                    long nowTicks = sw.ElapsedTicks;
                    double dt = Math.Max(0.004, Math.Min(0.05, (nowTicks - prevTicks) / (double)Stopwatch.Frequency));
                    prevTicks = nowTicks;
                    double k = 1.0 - Math.Exp(-19.0 * dt);

                    bool active = false;
                    lock (_lock)
                    {
                        if (_ctx == IntPtr.Zero) break;
                        double dz = CurrentZoom - _animZoom;
                        double dx = CurrentPanX - _animPanX;
                        double dy = CurrentPanY - _animPanY;
                        bool zMove = Math.Abs(dz) > 0.001;
                        bool pMove = Math.Abs(dx) > 0.0005 || Math.Abs(dy) > 0.0005;
                        if (zMove || pMove)
                        {
                            active = true;
                            try
                            {
                                if (zMove)
                                {
                                    _animZoom = Math.Abs(dz) < 0.0025 ? CurrentZoom : (_animZoom + dz * k);
                                    mpv_set_property_string(_ctx, ToUtf8Z("video-zoom"), ToUtf8Z(_animZoom.ToString("0.####", CultureInfo.InvariantCulture)));
                                }
                                if (pMove)
                                {
                                    _animPanX = Math.Abs(dx) < 0.0012 ? CurrentPanX : (_animPanX + dx * k);
                                    _animPanY = Math.Abs(dy) < 0.0012 ? CurrentPanY : (_animPanY + dy * k);
                                    mpv_set_property_string(_ctx, ToUtf8Z("video-pan-x"), ToUtf8Z(_animPanX.ToString("0.#####", CultureInfo.InvariantCulture)));
                                    mpv_set_property_string(_ctx, ToUtf8Z("video-pan-y"), ToUtf8Z(_animPanY.ToString("0.#####", CultureInfo.InvariantCulture)));
                                }
                            }
                            catch { }
                        }
                    }
                    if (!active) break;
                    Thread.Sleep(8);
                }
            }
        }

        private void SetOption(string name, string value)
        {
            if (_ctx == IntPtr.Zero) return;
            mpv_set_option_string(_ctx, ToUtf8Z(name), ToUtf8Z(value));
        }

        private void Observe(string name, int format, ulong id)
        {
            if (_ctx == IntPtr.Zero) return;
            mpv_observe_property(_ctx, id, ToUtf8Z(name), format);
        }

        public void SetProperty(string name, string value)
        {
            lock (_lock)
            {
                if (_ctx == IntPtr.Zero) return;
                mpv_set_property_string(_ctx, ToUtf8Z(name), ToUtf8Z(value));
            }
        }

        public string GetProperty(string name)
        {
            lock (_lock)
            {
                if (_ctx == IntPtr.Zero) return null;
                var ptr = mpv_get_property_string(_ctx, ToUtf8Z(name));
                if (ptr == IntPtr.Zero) return null;
                try { return FromUtf8Ptr(ptr); }
                finally { mpv_free(ptr); }
            }
        }

        public int Command(params string[] args)
        {
            lock (_lock)
            {
                if (_ctx == IntPtr.Zero) return -1;
                var ptrs = new IntPtr[args.Length + 1];
                try
                {
                    for (int i = 0; i < args.Length; i++)
                    {
                        var bytes = ToUtf8Z(args[i]);
                        ptrs[i] = Marshal.AllocHGlobal(bytes.Length);
                        Marshal.Copy(bytes, 0, ptrs[i], bytes.Length);
                    }
                    ptrs[args.Length] = IntPtr.Zero;
                    return mpv_command(_ctx, ptrs);
                }
                finally
                {
                    for (int i = 0; i < args.Length; i++)
                        if (ptrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(ptrs[i]);
                }
            }
        }

        public void LoadFile(string filePath, double startSeconds)
        {
            CurrentPath = filePath ?? "";
            _loadingNewFile = !string.IsNullOrEmpty(CurrentPath);
            _loadingNewFileUntilTick = unchecked(Environment.TickCount + 2500);
            IsIdle = false;
            // Stop marks the cache paused even when mpv's pause property stays false.
            IsPaused = false;
            _fileLoadedForCurrent = false;
            _pendingStartSeconds = startSeconds > 3 ? startSeconds : 0;
            _eofFiredForCurrent = false;
            _metaDirty = true;
            ResetTransform(false);
            Command("loadfile", filePath, "replace");
            SetProperty("pause", "no");
        }

        public void Stop()
        {
            Command("stop");
            _loadingNewFile = false;
            CurrentPath = "";
            TimePos = 0;
            Duration = 0;
            IsIdle = true;
            IsPaused = true;
            _fileLoadedForCurrent = false;
            _cHasVideo = false;
            _cHasVideoTrack = false;
            _cHasAudio = false;
            _metaDirty = true;
            ResetTransform(false);
        }

        public void TogglePause()
        {
            if (IsIdle && string.IsNullOrEmpty(CurrentPath)) return;
            var eof = GetProperty("eof-reached");
            if (eof == "yes")
            {
                _eofFiredForCurrent = false;
                SeekAbsolute(0);
                SetPaused(false);
                return;
            }
            bool currentlyPaused = GetProperty("pause") == "yes";
            SetPaused(!currentlyPaused);
        }

        public void SetPaused(bool paused)
        {
            IsPaused = paused;
            SetProperty("pause", paused ? "yes" : "no");
            RaiseStateChanged();
        }

        public void SeekAbsolute(double seconds)
        {
            if (seconds < 0) seconds = 0;
            Command("seek", seconds.ToString("0.###", CultureInfo.InvariantCulture), "absolute", "exact");
        }

        public void SeekRelative(double deltaSeconds)
        {
            Command("seek", deltaSeconds.ToString("0.###", CultureInfo.InvariantCulture), "relative");
            var sign = deltaSeconds >= 0 ? "+" : "";
            ShowOsd(sign + Math.Round(deltaSeconds) + " с", 1100);
        }

        public void FrameStep(bool forward)
        {
            // Explicitly pause and step 1 frame backward or forward
            SetProperty("pause", "yes");
            Command(forward ? "frame-step" : "frame-back-step");
            ShowOsd(forward ? "Кадр +1" : "Кадр −1", 900);
            RaiseStateChanged();
        }

        public double SetSpeed(double speed, bool showOsd)
        {
            double clamped;
            lock (_lock)
            {
                clamped = Math.Round(Math.Max(0.1, Math.Min(8.0, speed)), 2);
                CurrentSpeed = clamped;
                _speedGuardUntil = Environment.TickCount + 350;
                if (_ctx != IntPtr.Zero)
                    mpv_set_property_string(_ctx, ToUtf8Z("speed"), ToUtf8Z(clamped.ToString("0.##", CultureInfo.InvariantCulture)));
            }
            if (showOsd)
            {
                string fmt = Math.Abs(clamped * 10 - Math.Round(clamped * 10)) < 0.001
                    ? clamped.ToString("0.0", CultureInfo.InvariantCulture)
                    : clamped.ToString("0.00", CultureInfo.InvariantCulture);
                ShowOsd("Скорость: " + fmt.Replace('.', ',') + "×", 1300);
            }
            RaiseStateChanged();
            return clamped;
        }

        public double AdjustSpeed(double delta)
        {
            double target;
            lock (_lock)
            {
                target = CurrentSpeed + delta;
            }
            return SetSpeed(target, true);
        }

        public double SetVolume(double vol, bool showOsd)
        {
            double clamped;
            lock (_lock)
            {
                clamped = Math.Round(Math.Max(0, Math.Min(150, vol)));
                CurrentVolume = clamped;
                _volGuardUntil = Environment.TickCount + 300;
                if (_ctx != IntPtr.Zero)
                {
                    mpv_set_property_string(_ctx, ToUtf8Z("volume"), ToUtf8Z(clamped.ToString(CultureInfo.InvariantCulture)));
                    if (clamped > 0 && IsMuted)
                        mpv_set_property_string(_ctx, ToUtf8Z("mute"), ToUtf8Z("no"));
                }
            }
            if (showOsd) ShowOsd("Громкость: " + ((int)clamped) + "%", 1100);
            RaiseStateChanged();
            return clamped;
        }

        public void ToggleMute()
        {
            Command("cycle", "mute");
        }

        public int RotateBy(int deltaDeg)
        {
            int next;
            lock (_lock)
            {
                next = ((Rotation + deltaDeg) % 360 + 360) % 360;
                Rotation = next;
                _rotGuardUntil = Environment.TickCount + 350;
                if (_ctx != IntPtr.Zero)
                    mpv_set_property_string(_ctx, ToUtf8Z("video-rotate"), ToUtf8Z(next.ToString(CultureInfo.InvariantCulture)));
            }
            ShowOsd("Поворот: " + next + "°", 1300);
            RaiseStateChanged();
            return next;
        }

        public int SetRotation(int deg)
        {
            int next;
            lock (_lock)
            {
                next = ((deg % 360) + 360) % 360;
                Rotation = next;
                _rotGuardUntil = Environment.TickCount + 350;
                if (_ctx != IntPtr.Zero)
                    mpv_set_property_string(_ctx, ToUtf8Z("video-rotate"), ToUtf8Z(next.ToString(CultureInfo.InvariantCulture)));
            }
            ShowOsd("Поворот: " + next + "°", 1300);
            RaiseStateChanged();
            return next;
        }

        public void ToggleFlipH()
        {
            FlipH = !FlipH;
            ApplyFlipShaders();
            ShowOsd(FlipH ? "Отражено по горизонтали" : "Горизонталь: обычно", 1300);
            RaiseStateChanged();
        }

        public void ToggleFlipV()
        {
            FlipV = !FlipV;
            ApplyFlipShaders();
            ShowOsd(FlipV ? "Отражено по вертикали" : "Вертикаль: обычно", 1300);
            RaiseStateChanged();
        }

        public double AdjustZoom(double delta)
        {
            double next;
            lock (_lock)
            {
                next = Math.Round(Math.Max(-0.6, Math.Min(3.0, CurrentZoom + delta)), 3);
                if (Math.Abs(next) < 0.045) next = 0.0;
                CurrentZoom = next;
                if (next <= 0.0)
                {
                    CurrentPanX = 0.0;
                    CurrentPanY = 0.0;
                }
            }
            _zoomWake.Set();
            int pct = (int)Math.Round(Math.Pow(2.0, next) * 100.0);
            ShowOsd("Зум: " + pct + "%", 1100);
            RaiseStateChanged();
            return next;
        }

        public void SetPan(double panX, double panY)
        {
            lock (_lock)
            {
                double scale = Math.Pow(2.0, CurrentZoom);
                double limit = Math.Max(0.0, (scale - 1.0) / (2.0 * scale) + 0.12);
                if (CurrentZoom <= 0.0) limit = 0.0;
                CurrentPanX = Math.Max(-limit, Math.Min(limit, panX));
                CurrentPanY = Math.Max(-limit, Math.Min(limit, panY));
                _animPanX = CurrentPanX;
                _animPanY = CurrentPanY;
                if (_ctx != IntPtr.Zero)
                {
                    mpv_set_property_string(_ctx, ToUtf8Z("video-pan-x"), ToUtf8Z(CurrentPanX.ToString("0.#####", CultureInfo.InvariantCulture)));
                    mpv_set_property_string(_ctx, ToUtf8Z("video-pan-y"), ToUtf8Z(CurrentPanY.ToString("0.#####", CultureInfo.InvariantCulture)));
                }
            }
        }

        public void AdjustPan(double dx, double dy)
        {
            double nx, ny;
            lock (_lock)
            {
                nx = CurrentPanX + dx;
                ny = CurrentPanY + dy;
            }
            SetPan(nx, ny);
        }

        public double SetZoom(double z, bool showOsd)
        {
            double clamped;
            lock (_lock)
            {
                clamped = Math.Round(Math.Max(-1.0, Math.Min(3.0, z)), 3);
                CurrentZoom = clamped;
                _animZoom = clamped;
                if (clamped <= 0.001)
                {
                    CurrentPanX = 0.0;
                    CurrentPanY = 0.0;
                    _animPanX = 0.0;
                    _animPanY = 0.0;
                }
                if (_ctx != IntPtr.Zero)
                {
                    mpv_set_property_string(_ctx, ToUtf8Z("video-zoom"), ToUtf8Z(clamped.ToString("0.###", CultureInfo.InvariantCulture)));
                    if (clamped <= 0.001)
                    {
                        mpv_set_property_string(_ctx, ToUtf8Z("video-pan-x"), ToUtf8Z("0"));
                        mpv_set_property_string(_ctx, ToUtf8Z("video-pan-y"), ToUtf8Z("0"));
                    }
                }
            }
            if (showOsd)
            {
                int pct = (int)Math.Round(Math.Pow(2.0, clamped) * 100.0);
                ShowOsd("Зум: " + pct + "%", 1100);
            }
            RaiseStateChanged();
            return clamped;
        }

        public void ResetZoom(bool showOsd)
        {
            lock (_lock)
            {
                CurrentZoom = 0.0;
                CurrentPanX = 0.0;
                CurrentPanY = 0.0;
            }
            _zoomWake.Set();
            if (showOsd) ShowOsd("Зум: 100%", 1100);
            RaiseStateChanged();
        }

        public void ResetTransform(bool showOsd)
        {
            lock (_lock)
            {
                Rotation = 0;
                FlipH = false;
                FlipV = false;
                CurrentZoom = 0.0;
                CurrentPanX = 0.0;
                CurrentPanY = 0.0;
                _animZoom = 0.0;
                _animPanX = 0.0;
                _animPanY = 0.0;
                _rotGuardUntil = Environment.TickCount + 350;
            }
            SetProperty("video-rotate", "0");
            SetProperty("video-zoom", "0");
            SetProperty("video-pan-x", "0");
            SetProperty("video-pan-y", "0");
            ApplyFlipShaders();
            if (showOsd) ShowOsd("Ориентация и зум сброшены", 1200);
            RaiseStateChanged();
        }

        private void ApplyFlipShaders()
        {
            // GPU shaders work on BOTH hwdec=auto-safe (D3D11VA) and software decode with 0% CPU cost!
            EnsureFlipShaders();
            var list = new List<string>();
            if (FlipH && !string.IsNullOrEmpty(_hflipShaderPath)) list.Add(_hflipShaderPath);
            if (FlipV && !string.IsNullOrEmpty(_vflipShaderPath)) list.Add(_vflipShaderPath);
            if (list.Count == 0)
            {
                Command("change-list", "glsl-shaders", "clr", "");
            }
            else
            {
                // On Windows mpv separates glsl-shaders paths with ';'
                Command("change-list", "glsl-shaders", "set", string.Join(";", list));
            }
        }

        public void SetAudioTrack(string id)
        {
            SetProperty("aid", string.IsNullOrEmpty(id) ? "no" : id);
            _metaDirty = true;
            RaiseStateChanged();
        }

        public void SetSubTrack(string id)
        {
            if (string.IsNullOrEmpty(id) || id == "no")
            {
                SetProperty("sid", "no");
                ShowOsd("Субтитры выкл.", 1200);
            }
            else
            {
                SetProperty("sid", id);
                SetProperty("sub-visibility", "yes");
                ShowOsd("Субтитры #" + id, 1200);
            }
            _metaDirty = true;
            RaiseStateChanged();
        }

        public void AddSubtitleFile(string subPath)
        {
            Command("sub-add", subPath, "select");
            ShowOsd("Субтитры подключены", 1300);
            _metaDirty = true;
            RaiseStateChanged();
        }

        public void SetThemeBackground(string theme)
        {
            SetProperty("background-color", theme == "light" ? "#F7F6F3" : "#191919");
        }

        public void SetPitchCorrection(bool enabled)
        {
            SetProperty("audio-pitch-correction", enabled ? "yes" : "no");
        }

        public void SetHwDec(bool enabled)
        {
            SetProperty("hwdec", enabled ? "auto-safe" : "no");
        }

        public void SetScreenshotDir(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            _screenshotDir = dir;
            try { Directory.CreateDirectory(_screenshotDir); } catch { }
            SetProperty("screenshot-directory", _screenshotDir);
        }

        public string TakeScreenshot(PlayerSettings settings)
        {
            if (string.IsNullOrWhiteSpace(_screenshotDir))
                _screenshotDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "YaytsePlayer");
            try { Directory.CreateDirectory(_screenshotDir); } catch { }
            bool jpeg = settings.screenshotFormat == "jpg";
            SetProperty("screenshot-format", jpeg ? "jpg" : "png");
            SetProperty("screenshot-png-compression", settings.screenshotPngCompression.ToString(CultureInfo.InvariantCulture));
            SetProperty("screenshot-jpeg-quality", settings.screenshotJpegQuality.ToString(CultureInfo.InvariantCulture));
            string stem = "YaytsePlayer_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            string ext = jpeg ? ".jpg" : ".png";
            string full = Path.Combine(_screenshotDir, stem + ext);
            for (int i = 1; File.Exists(full); i++)
                full = Path.Combine(_screenshotDir, stem + "_" + i + ext);
            if (Command("screenshot-to-file", full, "subtitles") < 0 || !File.Exists(full)) return null;
            ShowOsd(SettingsStore.Tr(settings.lang, "Снимок: ", "Знімок: ", "Saved: ") + Path.GetFileName(full), 1600);
            return full;
        }

        public void ShowOsd(string text, int durationMs)
        {
            if (string.IsNullOrEmpty(text)) return;
            Command("show-text", text, durationMs.ToString(CultureInfo.InvariantCulture));
        }

        public void RefreshMetadataCache()
        {
            if (_ctx == IntPtr.Zero || IsIdle)
            {
                _cHasVideo = false;
                _cHasVideoTrack = false;
                _cHasAudio = false;
                _cVideoW = 0;
                _cVideoH = 0;
                _cTitle = "";
                _cFileFormat = "";
                _cVideoCodec = "";
                _cAudioCodec = "";
                _cFileSize = 0;
                _cPixelFormat = "";
                _cTrackListJson = "[]";
                _cChapterListJson = "[]";
                _metaDirty = false;
                return;
            }

            string extFmt = "";
            long fSize = 0;
            if (!string.IsNullOrEmpty(CurrentPath))
            {
                var ext = Path.GetExtension(CurrentPath);
                if (!string.IsNullOrEmpty(ext)) extFmt = ext.TrimStart('.').ToUpperInvariant();
                try { if (File.Exists(CurrentPath)) fSize = new FileInfo(CurrentPath).Length; } catch { }
            }
            var rawFmt = GetProperty("file-format") ?? "";

            int vw = 0, vh = 0, sr = 0, ch = 0;
            double fps = 0;
            int.TryParse(GetProperty("video-params/w"), out vw);
            int.TryParse(GetProperty("video-params/h"), out vh);
            double.TryParse(GetProperty("container-fps"), NumberStyles.Any, CultureInfo.InvariantCulture, out fps);
            int.TryParse(GetProperty("audio-params/samplerate"), out sr);
            int.TryParse(GetProperty("audio-params/channel-count"), out ch);

            var vid = GetProperty("vid");
            var aid = GetProperty("aid");

            _cTitle = GetProperty("media-title") ?? Path.GetFileName(CurrentPath ?? "") ?? "";
            _cFileFormat = !string.IsNullOrEmpty(extFmt) ? extFmt : rawFmt.Split(',')[0].ToUpperInvariant();
            _cVideoCodec = GetProperty("video-codec") ?? "";
            _cAudioCodec = GetProperty("audio-codec-name") ?? "";
            _cPixelFormat = GetProperty("video-params/pixelformat") ?? "";
            _cFileSize = fSize;
            _cSubVisible = GetProperty("sub-visibility") != "no";
            _cTrackListJson = GetProperty("track-list") ?? "[]";
            _cChapterListJson = GetProperty("chapter-list") ?? "[]";
            _cVideoW = vw;
            _cVideoH = vh;
            _cFps = fps;
            _cSampleRate = sr;
            _cChannels = ch;
            _cHasVideoTrack = !IsIdle && vid != "no" && !string.IsNullOrEmpty(vid);
            _cHasVideo = _cHasVideoTrack && vw > 0 && vh > 0;
            _cHasAudio = !IsIdle && aid != "no" && !string.IsNullOrEmpty(aid);
            _metaDirty = false;
        }

        public Bitmap CaptureCurrentFrameBitmap()
        {
            if (IsIdle || !_cHasVideo) return null;

            MpvNode res = new MpvNode();
            int err = -1;
            lock (_lock)
            {
                if (_ctx == IntPtr.Zero || IsIdle || !_cHasVideo) return null;
                var args = new[] { "screenshot-raw", "video" };
                var ptrs = new IntPtr[3];
                try
                {
                    for (int i = 0; i < 2; i++)
                    {
                        var bytes = ToUtf8Z(args[i]);
                        ptrs[i] = Marshal.AllocHGlobal(bytes.Length);
                        Marshal.Copy(bytes, 0, ptrs[i], bytes.Length);
                    }
                    ptrs[2] = IntPtr.Zero;
                    err = mpv_command_ret(_ctx, ptrs, out res);
                }
                finally
                {
                    for (int i = 0; i < 2; i++)
                        if (ptrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(ptrs[i]);
                }
            }

            if (err != 0 || res.format != MPV_FORMAT_NODE_MAP || res.ptr == IntPtr.Zero)
            {
                try { mpv_free_node_contents(ref res); } catch { }
                return null;
            }

            try
            {
                var map = (MpvNodeList)Marshal.PtrToStructure(res.ptr, typeof(MpvNodeList));
                long w = 0, h = 0, stride = 0;
                string pfmt = "";
                IntPtr dataPtr = IntPtr.Zero;
                long dataSize = 0;
                int nodeSize = Marshal.SizeOf(typeof(MpvNode));

                for (int i = 0; i < map.num; i++)
                {
                    string key = FromUtf8Ptr(Marshal.ReadIntPtr(map.keys, i * IntPtr.Size));
                    var val = (MpvNode)Marshal.PtrToStructure(IntPtr.Add(map.values, i * nodeSize), typeof(MpvNode));
                    if (key == "w") w = val.int64;
                    else if (key == "h") h = val.int64;
                    else if (key == "stride") stride = val.int64;
                    else if (key == "format") pfmt = FromUtf8Ptr(val.ptr) ?? "";
                    else if (key == "data" && val.format == MPV_FORMAT_BYTE_ARRAY && val.ptr != IntPtr.Zero)
                    {
                        var ba = (MpvByteArray)Marshal.PtrToStructure(val.ptr, typeof(MpvByteArray));
                        dataPtr = ba.data;
                        dataSize = (long)ba.size;
                    }
                }

                if (w <= 0 || h <= 0 || stride <= 0 || dataPtr == IntPtr.Zero || dataSize < stride)
                    return null;

                int bpp = pfmt.StartsWith("bgr0", StringComparison.OrdinalIgnoreCase) || pfmt.StartsWith("rgb0", StringComparison.OrdinalIgnoreCase)
                    || pfmt.StartsWith("bgra", StringComparison.OrdinalIgnoreCase) || pfmt.StartsWith("rgba", StringComparison.OrdinalIgnoreCase) ? 4 : 3;
                bool isRgb = pfmt.StartsWith("rgb", StringComparison.OrdinalIgnoreCase);

                int step = 1;
                if (w > 1280 || h > 1280) step = (int)Math.Max(1, Math.Ceiling(Math.Max(w, h) / 1280.0));
                int dstW = Math.Max(1, (int)((w + step - 1) / step));
                int dstH = Math.Max(1, (int)((h + step - 1) / step));

                var bmp = new Bitmap(dstW, dstH, PixelFormat.Format32bppPArgb);
                bmp.SetResolution(96, 96);
                var bd = bmp.LockBits(new Rectangle(0, 0, dstW, dstH), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    int srcRowBytes = (int)Math.Min(stride, w * bpp);
                    var srcRow = new byte[srcRowBytes];
                    var dstRow = new byte[dstW * 4];
                    for (int dy = 0; dy < dstH; dy++)
                    {
                        long sy = (long)dy * step;
                        long rowOff = sy * stride;
                        if (rowOff + srcRowBytes > dataSize) break;
                        Marshal.Copy(IntPtr.Add(dataPtr, (int)rowOff), srcRow, 0, srcRowBytes);
                        int oDst = 0;
                        for (int dx = 0; dx < dstW; dx++)
                        {
                            int oSrc = (dx * step) * bpp;
                            if (oSrc + 2 >= srcRowBytes) break;
                            if (isRgb)
                            {
                                dstRow[oDst] = srcRow[oSrc + 2];
                                dstRow[oDst + 1] = srcRow[oSrc + 1];
                                dstRow[oDst + 2] = srcRow[oSrc];
                            }
                            else
                            {
                                dstRow[oDst] = srcRow[oSrc];
                                dstRow[oDst + 1] = srcRow[oSrc + 1];
                                dstRow[oDst + 2] = srcRow[oSrc + 2];
                            }
                            dstRow[oDst + 3] = 255;
                            oDst += 4;
                        }
                        Marshal.Copy(dstRow, 0, IntPtr.Add(bd.Scan0, dy * bd.Stride), dstRow.Length);
                    }
                }
                finally
                {
                    bmp.UnlockBits(bd);
                }
                return bmp;
            }
            catch
            {
                return null;
            }
            finally
            {
                try { mpv_free_node_contents(ref res); } catch { }
            }
        }

        public bool CaptureHistogram(out int[] rOut, out int[] gOut, out int[] bOut, out int[] lOut)
        {
            rOut = null; gOut = null; bOut = null; lOut = null;
            if (IsIdle || !_cHasVideo) return false;

            MpvNode res = new MpvNode();
            int err = -1;
            lock (_lock)
            {
                if (_ctx == IntPtr.Zero || IsIdle || !_cHasVideo) return false;
                var args = new[] { "screenshot-raw", "video" };
                var ptrs = new IntPtr[3];
                try
                {
                    for (int i = 0; i < 2; i++)
                    {
                        var bytes = ToUtf8Z(args[i]);
                        ptrs[i] = Marshal.AllocHGlobal(bytes.Length);
                        Marshal.Copy(bytes, 0, ptrs[i], bytes.Length);
                    }
                    ptrs[2] = IntPtr.Zero;
                    err = mpv_command_ret(_ctx, ptrs, out res);
                }
                finally
                {
                    for (int i = 0; i < 2; i++)
                        if (ptrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(ptrs[i]);
                }
            }

            if (err != 0 || res.format != MPV_FORMAT_NODE_MAP || res.ptr == IntPtr.Zero)
            {
                try { mpv_free_node_contents(ref res); } catch { }
                return false;
            }

            try
            {
                var map = (MpvNodeList)Marshal.PtrToStructure(res.ptr, typeof(MpvNodeList));
                long w = 0, h = 0, stride = 0;
                string pfmt = "";
                IntPtr dataPtr = IntPtr.Zero;
                long dataSize = 0;
                int nodeSize = Marshal.SizeOf(typeof(MpvNode));

                for (int i = 0; i < map.num; i++)
                {
                    string key = FromUtf8Ptr(Marshal.ReadIntPtr(map.keys, i * IntPtr.Size));
                    var val = (MpvNode)Marshal.PtrToStructure(IntPtr.Add(map.values, i * nodeSize), typeof(MpvNode));
                    if (key == "w") w = val.int64;
                    else if (key == "h") h = val.int64;
                    else if (key == "stride") stride = val.int64;
                    else if (key == "format") pfmt = FromUtf8Ptr(val.ptr) ?? "";
                    else if (key == "data" && val.format == MPV_FORMAT_BYTE_ARRAY && val.ptr != IntPtr.Zero)
                    {
                        var ba = (MpvByteArray)Marshal.PtrToStructure(val.ptr, typeof(MpvByteArray));
                        dataPtr = ba.data;
                        dataSize = (long)ba.size;
                    }
                }

                if (w <= 0 || h <= 0 || stride <= 0 || dataPtr == IntPtr.Zero || dataSize < stride)
                    return false;

                const int Bins = 128;
                var cr = new int[Bins];
                var cg = new int[Bins];
                var cb = new int[Bins];
                var cl = new int[Bins];

                int bpp = pfmt.StartsWith("bgr0", StringComparison.OrdinalIgnoreCase) || pfmt.StartsWith("rgb0", StringComparison.OrdinalIgnoreCase) || pfmt.StartsWith("bgra", StringComparison.OrdinalIgnoreCase) || pfmt.StartsWith("rgba", StringComparison.OrdinalIgnoreCase) ? 4 : 3;
                bool isRgb = pfmt.StartsWith("rgb", StringComparison.OrdinalIgnoreCase);

                int stepY = Math.Max(1, (int)(h / 120));
                int stepX = Math.Max(1, (int)(w / 200));
                int rowBytes = (int)Math.Min(stride, w * bpp);
                var rowBuf = new byte[rowBytes];

                for (long y = 0; y < h; y += stepY)
                {
                    long rowOff = y * stride;
                    if (rowOff + rowBytes > dataSize) break;
                    Marshal.Copy(IntPtr.Add(dataPtr, (int)rowOff), rowBuf, 0, rowBytes);
                    for (int x = 0; x < (int)w; x += stepX)
                    {
                        int o = x * bpp;
                        if (o + 2 >= rowBytes) break;
                        int r, g, b;
                        if (isRgb) { r = rowBuf[o]; g = rowBuf[o + 1]; b = rowBuf[o + 2]; }
                        else { b = rowBuf[o]; g = rowBuf[o + 1]; r = rowBuf[o + 2]; }
                        int l = (77 * r + 150 * g + 29 * b) >> 8;
                        cr[r >> 1]++;
                        cg[g >> 1]++;
                        cb[b >> 1]++;
                        cl[l >> 1]++;
                    }
                }

                // Use interior peak (bins 2..125) so pure black/white borders don't crush midtone detail
                int peak = 0;
                for (int i = 2; i < Bins - 2; i++)
                {
                    if (cr[i] > peak) peak = cr[i];
                    if (cg[i] > peak) peak = cg[i];
                    if (cb[i] > peak) peak = cb[i];
                    if (cl[i] > peak) peak = cl[i];
                }
                if (peak < 8)
                {
                    for (int i = 0; i < Bins; i++)
                    {
                        if (cr[i] > peak) peak = cr[i];
                        if (cg[i] > peak) peak = cg[i];
                        if (cb[i] > peak) peak = cb[i];
                        if (cl[i] > peak) peak = cl[i];
                    }
                }
                if (peak <= 0) peak = 1;

                rOut = new int[Bins];
                gOut = new int[Bins];
                bOut = new int[Bins];
                lOut = new int[Bins];
                double inv = 1.0 / peak;
                for (int i = 0; i < Bins; i++)
                {
                    rOut[i] = ScaleBin(cr[i] * inv);
                    gOut[i] = ScaleBin(cg[i] * inv);
                    bOut[i] = ScaleBin(cb[i] * inv);
                    lOut[i] = ScaleBin(cl[i] * inv);
                }
                return true;
            }
            finally
            {
                try { mpv_free_node_contents(ref res); } catch { }
            }
        }

        private static int ScaleBin(double norm)
        {
            if (norm <= 0.0) return 0;
            if (norm >= 1.0) return 100;
            return (int)Math.Round(Math.Pow(norm, 0.78) * 100.0);
        }

        public MpvStateSnapshot GetSnapshot()
        {
            if (_metaDirty) RefreshMetadataCache();

            double bps = (_cFileSize > 0 && Duration > 0.5) ? (_cFileSize * 8.0 / Duration) : 0.0;

            return new MpvStateSnapshot
            {
                paused = IsPaused,
                idle = IsIdle,
                timePos = TimePos,
                duration = Duration,
                speed = CurrentSpeed,
                volume = CurrentVolume,
                muted = IsMuted,
                rotate = Rotation,
                flipH = FlipH,
                flipV = FlipV,
                zoom = CurrentZoom,
                zoomPct = (int)Math.Round(Math.Pow(2.0, CurrentZoom) * 100.0),
                panX = CurrentPanX,
                panY = CurrentPanY,
                path = CurrentPath ?? "",
                title = _cTitle,
                fileFormat = _cFileFormat,
                videoCodec = _cVideoCodec,
                audioCodec = _cAudioCodec,
                pixelFormat = _cPixelFormat,
                fileSize = _cFileSize,
                bitrate = bps,
                subVisible = _cSubVisible,
                trackListJson = _cTrackListJson,
                chapterListJson = _cChapterListJson,
                videoWidth = _cVideoW,
                videoHeight = _cVideoH,
                fps = _cFps,
                sampleRate = _cSampleRate,
                channels = _cChannels,
                hasVideo = _cHasVideo && !IsIdle,
                hasVideoTrack = _cHasVideoTrack && !IsIdle,
                hasAudio = _cHasAudio && !IsIdle,
                fileLoaded = _fileLoadedForCurrent && !IsIdle
            };
        }

        private void EventLoop()
        {
            long lastTimeNotify = 0;
            while (_running && _ctx != IntPtr.Zero)
            {
                var evPtr = mpv_wait_event(_ctx, 0.25);
                if (evPtr == IntPtr.Zero) continue;
                var ev = (MpvEvent)Marshal.PtrToStructure(evPtr, typeof(MpvEvent));

                switch (ev.event_id)
                {
                    case MPV_EVENT_NONE:
                        break;
                    case MPV_EVENT_SHUTDOWN:
                        _running = false;
                        break;
                    case MPV_EVENT_START_FILE:
                        _loadingNewFile = false;
                        IsIdle = false;
                        RaiseStateChanged();
                        break;
                    case MPV_EVENT_FILE_LOADED:
                        _loadingNewFile = false;
                        IsIdle = false;
                        IsPaused = GetProperty("pause") == "yes";
                        _eofFiredForCurrent = false;
                        _metaDirty = true;
                        double d = 0;
                        double.TryParse(GetProperty("duration"), NumberStyles.Any, CultureInfo.InvariantCulture, out d);
                        Duration = d;
                        if (_pendingStartSeconds > 3 && (d <= 0 || _pendingStartSeconds < d - 5))
                        {
                            var seekTo = _pendingStartSeconds;
                            _pendingStartSeconds = 0;
                            SeekAbsolute(seekTo);
                        }
                        else
                        {
                            _pendingStartSeconds = 0;
                        }
                        RefreshMetadataCache();
                        _fileLoadedForCurrent = true;
                        RaiseFileLoaded();
                        RaiseStateChanged();
                        break;
                    case MPV_EVENT_VIDEO_RECONFIG:
                        if (!_cHasVideo) _metaDirty = true;
                        RaiseVideoReconfig();
                        break;
                    case MPV_EVENT_AUDIO_RECONFIG:
                        _metaDirty = true;
                        RaiseStateChanged();
                        break;
                    case MPV_EVENT_PLAYBACK_RESTART:
                        bool paused = GetProperty("pause") == "yes";
                        if (paused != IsPaused)
                        {
                            IsPaused = paused;
                            RaiseStateChanged();
                        }
                        RaisePlaybackRestart();
                        break;
                    case MPV_EVENT_END_FILE:
                        int reason = 0;
                        if (ev.data != IntPtr.Zero)
                        {
                            var ef = (MpvEventEndFile)Marshal.PtrToStructure(ev.data, typeof(MpvEventEndFile));
                            reason = ef.reason;
                        }
                        if (reason == 4)
                            _loadingNewFile = false;
                        if (reason == 0 && !_eofFiredForCurrent)
                        {
                            _eofFiredForCurrent = true;
                            RaiseEndFile(reason);
                        }
                        RaiseStateChanged();
                        break;
                    case MPV_EVENT_CLIENT_MESSAGE:
                        if (ev.data != IntPtr.Zero)
                        {
                            var cm = (MpvEventClientMessage)Marshal.PtrToStructure(ev.data, typeof(MpvEventClientMessage));
                            if (cm.num_args > 0 && cm.args != IntPtr.Zero)
                            {
                                var firstPtr = Marshal.ReadIntPtr(cm.args, 0);
                                var msg = FromUtf8Ptr(firstPtr);
                                if (!string.IsNullOrEmpty(msg))
                                    RaiseClientMessage(msg);
                            }
                        }
                        break;
                    case MPV_EVENT_PROPERTY_CHANGE:
                        if (ev.data != IntPtr.Zero)
                        {
                            var prop = (MpvEventProperty)Marshal.PtrToStructure(ev.data, typeof(MpvEventProperty));
                            HandlePropertyChange(ev.reply_userdata, prop, ref lastTimeNotify);
                        }
                        break;
                }
            }
        }

        private void HandlePropertyChange(ulong id, MpvEventProperty prop, ref long lastTimeNotify)
        {
            if (id == 12 || id == 13)
            {
                _metaDirty = true;
                RaiseStateChanged();
                return;
            }
            if (prop.data == IntPtr.Zero) return;
            switch (id)
            {
                case 1:
                    IsPaused = Marshal.ReadInt32(prop.data) != 0;
                    RaiseStateChanged();
                    break;
                case 2:
                    TimePos = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(prop.data));
                    long now = Environment.TickCount;
                    if (Math.Abs(now - lastTimeNotify) >= 80)
                    {
                        lastTimeNotify = now;
                        RaiseStateChanged();
                    }
                    break;
                case 3:
                    Duration = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(prop.data));
                    RaiseStateChanged();
                    break;
                case 4:
                    lock (_lock)
                    {
                        if (unchecked(Environment.TickCount - _speedGuardUntil) >= 0)
                            CurrentSpeed = Math.Round(BitConverter.Int64BitsToDouble(Marshal.ReadInt64(prop.data)), 2);
                    }
                    RaiseStateChanged();
                    break;
                case 5:
                    lock (_lock)
                    {
                        if (unchecked(Environment.TickCount - _volGuardUntil) >= 0)
                            CurrentVolume = Math.Round(BitConverter.Int64BitsToDouble(Marshal.ReadInt64(prop.data)));
                    }
                    RaiseStateChanged();
                    break;
                case 6:
                    IsMuted = Marshal.ReadInt32(prop.data) != 0;
                    RaiseStateChanged();
                    break;
                case 7:
                    lock (_lock)
                    {
                        if (unchecked(Environment.TickCount - _rotGuardUntil) >= 0)
                            Rotation = (int)Marshal.ReadInt64(prop.data);
                    }
                    RaiseStateChanged();
                    break;
                case 8:
                    bool mpvIdle = Marshal.ReadInt32(prop.data) != 0;
                    // Ignore transient idle-active=true fired by libmpv while replacing an active file
                    if (mpvIdle && _loadingNewFile && unchecked(_loadingNewFileUntilTick - Environment.TickCount) > 0)
                        break;
                    if (!mpvIdle) _loadingNewFile = false;
                    IsIdle = mpvIdle;
                    RaiseStateChanged();
                    break;
                case 9:
                    bool eof = Marshal.ReadInt32(prop.data) != 0;
                    if (eof && !_eofFiredForCurrent)
                    {
                        _eofFiredForCurrent = true;
                        RaiseEndFile(0);
                    }
                    else if (!eof)
                    {
                        _eofFiredForCurrent = false;
                    }
                    RaiseStateChanged();
                    break;
                case 10:
                case 11:
                    _metaDirty = true;
                    RaiseStateChanged();
                    break;
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _zoomWake.Set(); } catch { }
            lock (_lock)
            {
                if (_ctx != IntPtr.Zero)
                {
                    try { mpv_wakeup(_ctx); } catch { }
                    var c = _ctx;
                    _ctx = IntPtr.Zero;
                    try { mpv_terminate_destroy(c); } catch { }
                }
            }
        }
    }
}
