using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace YaytsePlayer
{
    public class PlaylistEntry
    {
        public string path { get; set; }
        public string name { get; set; }
        public bool isAudio { get; set; }
    }

    internal sealed class OverlayForm : Form
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS { public int Left, Right, Top, Bottom; }

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS pMarInset);

        private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        internal static void SetTransitionsDisabled(IntPtr handle, bool disabled)
        {
            int value = disabled ? 1 : 0;
            DwmSetWindowAttribute(handle, DWMWA_TRANSITIONS_FORCEDISABLED, ref value, sizeof(int));
        }

        public OverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.Black;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // WS_EX_NOREDIRECTIONBITMAP: pure DirectComposition per-pixel alpha transparency over video!
                cp.ExStyle |= 0x00200000;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                var m = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                DwmExtendFrameIntoClientArea(Handle, ref m);
                SetTransitionsDisabled(Handle, true);
            }
            catch { }
        }
    }

    public sealed class PlayerForm : Form, IMessageFilter
    {
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SIZE = 0x0005, WM_SHOWWINDOW = 0x0018;
        private const int WM_SYSCOMMAND = 0x0112, SC_MINIMIZE = 0xF020;
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);
        private bool _changingFullscreen;
        private const int WM_WINDOWPOSCHANGED = 0x0047;
        private const int WM_ERASEBKGND = 0x0014;
        private const int WM_ENTERSIZEMOVE = 0x0231;
        private const int WM_EXITSIZEMOVE = 0x0232;
        private const int WM_NCACTIVATE = 0x0086;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOCOPYBITS = 0x0100;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref Point lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

        private static readonly HashSet<string> VideoExts = QuickLookControl.VideoExts;
        private static readonly HashSet<string> AudioExts = QuickLookControl.AudioExts;
        private static readonly HashSet<string> ImageExts = QuickLookControl.ImageExts;

        private static readonly HashSet<string> SubExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".lrc"
        };

        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        private readonly string _appDir;
        private readonly string[] _startupArgs;
        private readonly PlayerSettings _settings;
        private readonly MpvEngine _mpv = new MpvEngine();
        private readonly AudioSpectrumEngine _spectrum = new AudioSpectrumEngine();
        private readonly UpdateManager _updater;
        private readonly CancellationTokenSource _tubeStop = new CancellationTokenSource();
        private bool _tubeDownloading;
        private string _tubeFile;
        private readonly bool _justUpdated;

        private Icon _videoIcon;
        private Icon _audioIcon;
        private Size _savedVideoSize = new Size(1140, 680);
        private bool _isCompactAudio = false;
        private bool _wasAudioOnly = false;
        private bool _audioSpectrumActive = false;
        private volatile bool _histogramOpen = false;
        private readonly ManualResetEventSlim _histWake = new ManualResetEventSlim(false);
        private Thread _histThread;
        private long _lastResizeOverlayTick;
        private readonly Timer _resizeOverlayTimer = new Timer { Interval = 15 };

        private Panel _videoPanel;
        private OverlayForm _overlay;
        private WebView2 _webView;

        private readonly List<PlaylistEntry> _playlist = new List<PlaylistEntry>();
        private int _playlistIndex = -1;
        private double _pendingStartSeek = 0;

        // Photo viewer state (Filmstrip, Edit, Resize, Print, Recycle Bin)
        private bool _isPhotoMode = false;
        private volatile string _photoPath = "";
        private readonly List<string> _photoList = new List<string>();
        private int _photoIndex = -1;
        private long _photoVersion = 1;
        private bool _photoListDirty = true;

        private bool _webReady = false;
        private bool _mpvReady = false;
        private bool _inputFocused = false;
        private bool _isFullscreen = false;
        private volatile bool _closing = false;
        private bool _inSizeMove = false;
        private bool _overlayHiddenForResize = false;
        private Rectangle _lastOverlayRect = Rectangle.Empty;
        private Size _sizeBeforeMove = Size.Empty;
        private volatile bool _pipeRunning = false;
        private readonly object _pipeQueueLock = new object();
        private readonly Queue<List<string>> _pendingPipeBatches = new Queue<List<string>>();

        private FormBorderStyle _prevBorder;
        private FormWindowState _prevWindowState;
        private Rectangle _prevBounds;

        private readonly Timer _posSaveTimer = new Timer { Interval = 5000 };
        private bool _uiUpdateQueued = false;
        private bool _pendingStopMpvOnPhotoReady = false;
        private bool _pendingExitPhotoOnPlayback = false;
        private Keys _lastKeyChord = Keys.None;
        private int _lastKeyTick = 0;

        public PlayerForm(string[] args)
        {
            var rawArgs = args ?? new string[0];
            bool updatedFlag = false;
            var fileArgs = new List<string>();
            foreach (var a in rawArgs)
            {
                if (string.Equals(a, "--updated", StringComparison.OrdinalIgnoreCase)) updatedFlag = true;
                else if (a != null && a.StartsWith("--seek=", StringComparison.OrdinalIgnoreCase))
                {
                    double sec;
                    if (double.TryParse(a.Substring("--seek=".Length), NumberStyles.Float, CultureInfo.InvariantCulture, out sec) && sec > 0)
                        _pendingStartSeek = sec;
                }
                else if (!string.IsNullOrWhiteSpace(a)) fileArgs.Add(a);
            }
            _startupArgs = fileArgs.ToArray();
            _appDir = AppDomain.CurrentDomain.BaseDirectory;
            _settings = SettingsStore.Load();

            _justUpdated = updatedFlag || (!string.IsNullOrEmpty(_settings.lastSeenVersion) && _settings.lastSeenVersion != UpdateManager.AppVersion);
            if (_settings.lastSeenVersion != UpdateManager.AppVersion)
            {
                _settings.lastSeenVersion = UpdateManager.AppVersion;
                SettingsStore.Save(_settings);
            }

            _updater = new UpdateManager(_appDir);
            _updater.IsAutoUpdateEnabled = delegate { return _settings.autoUpdate; };
            _updater.IsPlaybackActive = delegate { return _mpvReady && !_mpv.IsIdle && !_mpv.IsPaused; };
            _updater.GetCurrentMediaPath = delegate { return _mpvReady && !_mpv.IsIdle ? _mpv.CurrentPath : ""; };
            _updater.StateChanged += OnUpdateStateChanged;
            _updater.RequestRestartForUpdate += delegate
            {
                try
                {
                    if (!IsDisposed && IsHandleCreated)
                        BeginInvoke((Action)delegate { Close(); });
                }
                catch { }
            };

            Text = "ЯйцеПлеер";
            Width = 1140;
            Height = 680;
            MinimumSize = new Size(460, 320);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.Black;
            KeyPreview = true;
            AllowDrop = true;
            TopMost = _settings.alwaysOnTop;

            var icoPath = Path.Combine(_appDir, "assets", "icon.ico");
            var audioIcoPath = Path.Combine(_appDir, "assets", "icon_audio.ico");
            if (File.Exists(icoPath)) { try { _videoIcon = new Icon(icoPath); Icon = _videoIcon; } catch { } }
            if (File.Exists(audioIcoPath)) { try { _audioIcon = new Icon(audioIcoPath); } catch { } }

            // If launched directly with an audio file, start compact immediately with Note icon!
            if (_startupArgs.Length > 0 && File.Exists(_startupArgs[0]) && IsAudioOnlyExt(_startupArgs[0]))
            {
                Width = 560;
                Height = 410;
                _isCompactAudio = true;
                _wasAudioOnly = true;
                if (_audioIcon != null) Icon = _audioIcon;
            }

            // Full-window edge-to-edge video surface (100% of client area — zero black bars from UI!)
            _videoPanel = new NoFlickerPanel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.Black,
                AllowDrop = true
            };
            _videoPanel.DragEnter += Any_DragEnter;
            _videoPanel.DragDrop += Any_DragDrop;
            Controls.Add(_videoPanel);

            DragEnter += Any_DragEnter;
            DragDrop += Any_DragDrop;

            _posSaveTimer.Tick += delegate { SaveCurrentPosition(false); };
            _posSaveTimer.Start();
            _resizeOverlayTimer.Tick += delegate
            {
                _resizeOverlayTimer.Stop();
                if (!_closing && _inSizeMove) SyncOverlayBounds(false);
            };

            Application.AddMessageFilter(this);

            // Start single-instance pipe server immediately so rapid consecutive file opens never spawn a second window
            StartSingleInstancePipeServer();

            Load += PlayerForm_Load;
            FormClosing += PlayerForm_FormClosing;
        }

        private sealed class NoFlickerPanel : Panel
        {
            public NoFlickerPanel()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
                BackColor = Color.Black;
            }
            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.Style |= 0x02000000; // WS_CLIPCHILDREN — prevents flicker over mpv's child HWND while filling exposed borders black
                    return cp;
                }
            }
            protected override void OnPaint(PaintEventArgs e) { }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= 0x02000000; // WS_CLIPCHILDREN
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyNativeTitlebarTheme(_settings.theme);
            try
            {
                int round = DWMWCP_ROUND;
                DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            }
            catch { }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_ERASEBKGND)
            {
                m.Result = (IntPtr)1;
                return;
            }
            // Keep titlebar visually active while user interacts with the owned WebView2 overlay
            if (m.Msg == WM_NCACTIVATE && m.WParam == IntPtr.Zero && _overlay != null && !_overlay.IsDisposed && m.LParam == _overlay.Handle)
            {
                m.WParam = (IntPtr)1;
            }
            if (m.Msg == WM_ENTERSIZEMOVE)
            {
                _inSizeMove = true;
                _sizeBeforeMove = ClientSize;
                _overlayHiddenForResize = false;
            }
            else if (m.Msg == WM_EXITSIZEMOVE)
            {
                _inSizeMove = false;
                _resizeOverlayTimer.Stop();
                base.WndProc(ref m);
                if (_overlayHiddenForResize && _overlay != null && !_overlay.IsDisposed)
                {
                    _overlayHiddenForResize = false;
                    SyncOverlayBounds(true);
                    _overlay.Visible = true;
                }
                else
                {
                    SyncOverlayBounds(true);
                }
                QueueUiPush();
                return;
            }

            bool minimizing = m.Msg == WM_SYSCOMMAND && ((int)m.WParam & 0xFFF0) == SC_MINIMIZE;
            if ((minimizing || (m.Msg == WM_SIZE && m.WParam == (IntPtr)1)) && _overlay != null && !_overlay.IsDisposed)
                _overlay.Hide();

            base.WndProc(ref m);

            if (m.Msg == WM_WINDOWPOSCHANGED || m.Msg == WM_SIZE || m.Msg == WM_SHOWWINDOW || minimizing)
            {
                SyncOverlayBounds(false);
            }
        }

        private void SyncOverlayBounds()
        {
            SyncOverlayBounds(true);
        }

        private void SyncOverlayBounds(bool forceSize)
        {
            if (_closing || _changingFullscreen || _overlay == null || _overlay.IsDisposed || !IsHandleCreated) return;
            if (IsIconic(Handle) || WindowState == FormWindowState.Minimized || !Visible)
            {
                if (_overlay.Visible) _overlay.Visible = false;
                return;
            }
            var pt = Point.Empty;
            ClientToScreen(Handle, ref pt);
            int w = Math.Max(1, ClientSize.Width);
            int h = Math.Max(1, ClientSize.Height);
            var target = new Rectangle(pt.X, pt.Y, w, h);

            // During active drag-resizing over playing video, avoid stalling GPU with 120Hz WebView2 ResizeBuffers!
            if (_inSizeMove && !forceSize && (w != _sizeBeforeMove.Width || h != _sizeBeforeMove.Height))
            {
                if (!_isPhotoMode && _mpvReady && _mpv.CachedHasVideo)
                {
                    if (_overlay.Visible)
                    {
                        _overlay.Visible = false;
                        _overlayHiddenForResize = true;
                    }
                    return;
                }
                // Coalesce repeated native messages, including the last size if the pointer pauses.
                if (target.Size != _lastOverlayRect.Size)
                {
                    long now = Stopwatch.GetTimestamp();
                    if ((now - _lastResizeOverlayTick) * 1000 < Stopwatch.Frequency * 14)
                    {
                        if (!_resizeOverlayTimer.Enabled) _resizeOverlayTimer.Start();
                        return;
                    }
                    _resizeOverlayTimer.Stop();
                    _lastResizeOverlayTick = now;
                }
            }
            if (!_inSizeMove && !_isFullscreen && WindowState == FormWindowState.Normal && !_isCompactAudio && Width >= 640 && Height >= 380)
            {
                _savedVideoSize = Size;
            }

            if (_overlayHiddenForResize && !_inSizeMove)
                _overlayHiddenForResize = false;

            if (!_overlay.Visible && !_overlayHiddenForResize)
            {
                _overlay.Bounds = target;
                _overlay.Show(this);
                forceSize = true;
            }

            if (target == _lastOverlayRect && !forceSize) return;
            bool sameSize = target.Width == _lastOverlayRect.Width && target.Height == _lastOverlayRect.Height;
            _lastOverlayRect = target;

            if (_overlay.IsHandleCreated)
            {
                uint flags = SWP_NOZORDER | SWP_NOACTIVATE | (sameSize ? SWP_NOSIZE : SWP_NOCOPYBITS);
                // Resize the child surface first so moving to the monitor origin cannot
                // present the old window-sized WebView in the top left corner.
                if (!sameSize && forceSize && _webView != null && !_webView.IsDisposed)
                {
                    _overlay.SuspendLayout();
                    try
                    {
                        _webView.Size = target.Size;
                        SetWindowPos(_overlay.Handle, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, flags);
                    }
                    finally { _overlay.ResumeLayout(true); }
                }
                else SetWindowPos(_overlay.Handle, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, flags);
            }
            else
            {
                _overlay.Bounds = target;
            }
        }

        private void ApplyNativeTitlebarTheme(string theme)
        {
            int dark = theme == "light" ? 0 : 1;
            try
            {
                if (DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
                    DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref dark, sizeof(int));
            }
            catch { }
        }

        private async void PlayerForm_Load(object sender, EventArgs e)
        {
            var wid = _videoPanel.Handle;
            try
            {
                _mpv.StateChanged += QueueUiPush;
                _mpv.FileLoaded += OnMpvFileLoaded;
                _mpv.EndFile += OnMpvEndFile;
                _mpv.VideoReconfig += OnMpvVideoReconfig;
                _mpv.PlaybackRestart += OnMpvPlaybackRestart;
                _mpv.Initialize(wid, _settings);
                _mpv.SetProperty("background-color", "#000000");
                _mpvReady = true;
                _spectrum.SpectrumReady += OnSpectrumReady;
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Не удалось запустить движок libmpv-2.dll:\n" + ex.Message,
                    "ЯйцеПлеер",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
            }

            // Create owned transparent WebView2 overlay right on top of the full-window video
            _overlay = new OverlayForm { Owner = this };
            _overlay.FormClosing += delegate(object s, FormClosingEventArgs ev)
            {
                if (!_closing && ev.CloseReason == CloseReason.UserClosing)
                {
                    ev.Cancel = true;
                    Close();
                }
            };
            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.Transparent
            };
            _overlay.Controls.Add(_webView);
            SyncOverlayBounds();

            if (_mpvReady && _startupArgs.Length > 0)
            {
                var valid = _startupArgs.Where(p => File.Exists(p) || Directory.Exists(p)).ToArray();
                if (valid.Length > 0) OpenPaths(valid, true);
            }
            DrainPendingPipeBatches();

            await InitWebViewAsync();
            StartHistogramThread();
            _updater.StartWatcher();

            if (_settings.quickLook)
            {
                QuickLookControl.SyncAutoStart(true, Application.ExecutablePath);
                QuickLookControl.EnsureDaemonRunning(Application.ExecutablePath);
            }
            ThreadPool.QueueUserWorkItem(delegate { PhotoTools.EnsureImageAssociationsIfInstalled(Application.ExecutablePath); });
        }

        private void StartHistogramThread()
        {
            _histThread = new Thread((ThreadStart)delegate
            {
                double lastPausedPos = -999;
                int lastRot = -1;
                bool lastFH = false, lastFV = false;
                string lastPath = "";
                while (!_closing)
                {
                    if (!_histogramOpen || !_mpvReady || !_mpv.CachedHasVideo)
                    {
                        lastPausedPos = -999;
                        _histWake.Wait(250);
                        _histWake.Reset();
                        continue;
                    }

                    bool paused = _mpv.IsPaused;
                    double curPos = _mpv.TimePos;
                    string curPath = _mpv.CurrentPath ?? "";
                    bool changed = !paused
                        || Math.Abs(curPos - lastPausedPos) > 0.005
                        || curPath != lastPath
                        || _mpv.Rotation != lastRot
                        || _mpv.FlipH != lastFH
                        || _mpv.FlipV != lastFV;

                    if (changed && !_inSizeMove)
                    {
                        int[] r, g, b, l;
                        if (_mpv.CaptureHistogram(out r, out g, out b, out l))
                        {
                            lastPausedPos = curPos;
                            lastPath = curPath;
                            lastRot = _mpv.Rotation;
                            lastFH = _mpv.FlipH;
                            lastFV = _mpv.FlipV;
                            if (_webReady && !IsDisposed && _histogramOpen)
                            {
                                try
                                {
                                    BeginInvoke((Action)delegate
                                    {
                                        if (_webReady && !IsDisposed && _histogramOpen)
                                            PostJson(new { type = "histogram", r = r, g = g, b = b, l = l });
                                    });
                                }
                                catch { }
                            }
                        }
                    }

                    _histWake.Wait(paused ? 220 : 125);
                    _histWake.Reset();
                }
            })
            { IsBackground = true, Name = "VideoHistogram" };
            _histThread.Start();
        }

        private void StartSingleInstancePipeServer()
        {
            if (_pipeRunning) return;
            _pipeRunning = true;
            // Two concurrent listener threads with MaxAllowedServerInstances guarantee zero pipe-busy gap
            // even when Windows launches multiple processes simultaneously for consecutive/multi-selected files.
            for (int w = 0; w < 2; w++)
            {
                var t = new Thread((ThreadStart)delegate
                {
                    while (_pipeRunning)
                    {
                        NamedPipeServerStream server = null;
                        try
                        {
                            server = new NamedPipeServerStream(
                                Program.PipeName,
                                PipeDirection.In,
                                NamedPipeServerStream.MaxAllowedServerInstances,
                                PipeTransmissionMode.Byte,
                                PipeOptions.None);
                            server.WaitForConnection();
                            if (!_pipeRunning)
                            {
                                try { server.Dispose(); } catch { }
                                break;
                            }
                            var accepted = server;
                            server = null;
                            ThreadPool.QueueUserWorkItem(delegate
                            {
                                try
                                {
                                    var lines = new List<string>();
                                    using (accepted)
                                    using (var sr = new StreamReader(accepted, Encoding.UTF8))
                                    {
                                        string line;
                                        while ((line = sr.ReadLine()) != null)
                                            if (!string.IsNullOrWhiteSpace(line)) lines.Add(line);
                                    }
                                    EnqueueOrHandlePipeLines(lines);
                                }
                                catch { }
                            });
                        }
                        catch
                        {
                            try { if (server != null) server.Dispose(); } catch { }
                            if (!_pipeRunning) break;
                            Thread.Sleep(50);
                        }
                    }
                });
                t.IsBackground = true;
                t.Name = "SingleInstancePipe-" + w;
                t.Start();
            }
        }

        private void EnqueueOrHandlePipeLines(List<string> lines)
        {
            if (_closing || IsDisposed) return;
            if (!IsHandleCreated || !_mpvReady)
            {
                lock (_pipeQueueLock) _pendingPipeBatches.Enqueue(lines);
                return;
            }
            try
            {
                BeginInvoke((Action)delegate { HandleIncomingPipeLines(lines); });
            }
            catch { }
        }

        private void DrainPendingPipeBatches()
        {
            if (_closing || IsDisposed || !_mpvReady) return;
            List<List<string>> batches = null;
            lock (_pipeQueueLock)
            {
                if (_pendingPipeBatches.Count > 0)
                {
                    batches = new List<List<string>>(_pendingPipeBatches);
                    _pendingPipeBatches.Clear();
                }
            }
            if (batches != null)
            {
                foreach (var b in batches) HandleIncomingPipeLines(b);
            }
        }

        private void HandleIncomingPipeLines(List<string> lines)
        {
            if (_closing || IsDisposed) return;
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            bool alreadyForeground = Form.ActiveForm == this || (_overlay != null && Form.ActiveForm == _overlay);
            if (!alreadyForeground)
            {
                Activate();
                TopMost = true;
                TopMost = _settings.alwaysOnTop;
            }
            SyncOverlayBounds();
            double pipeSeek = 0;
            var pipePaths = new List<string>();
            foreach (var l in lines)
            {
                if (l == "__ACTIVATE__") continue;
                if (l.StartsWith("--seek=", StringComparison.OrdinalIgnoreCase))
                {
                    double sec;
                    if (double.TryParse(l.Substring("--seek=".Length), NumberStyles.Float, CultureInfo.InvariantCulture, out sec) && sec > 0)
                        pipeSeek = sec;
                    continue;
                }
                if (File.Exists(l) || Directory.Exists(l)) pipePaths.Add(l);
            }
            if (pipeSeek > 0) _pendingStartSeek = pipeSeek;
            if (pipePaths.Count > 0) OpenPaths(pipePaths, true);
        }

        private async Task InitWebViewAsync()
        {
            var userDataFolder = Path.Combine(SettingsStore.DataDirectory, "WebView2");
            Exception lastEx = null;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                bool failed = false;
                try
                {
                    var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                    await _webView.EnsureCoreWebView2Async(env);
                    lastEx = null;
                    break;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    failed = true;
                }
                if (failed) await Task.Delay(350);
            }
            if (lastEx != null)
            {
                Program.LogError("InitWebViewAsync", lastEx);
                MessageBox.Show(
                    "Не удалось инициализировать WebView2 Runtime:\n" + lastEx.Message,
                    "ЯйцеПлеер",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
                return;
            }
            try
            {
                _webView.DefaultBackgroundColor = Color.Transparent;
                var core = _webView.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;

                var uiDir = Path.Combine(_appDir, "ui");
                core.SetVirtualHostNameToFolderMapping(
                    "app.yaytseplayer",
                    uiDir,
                    CoreWebView2HostResourceAccessKind.Allow
                );

                // Zero-lock local photo & thumbnail provider for WebView2 Photo Mode & Filmstrip
                core.AddWebResourceRequestedFilter("https://media.yaytseplayer/*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += WebView_WebResourceRequested;

                core.WebMessageReceived += WebView_WebMessageReceived;
                core.NavigationCompleted += delegate
                {
                    _webReady = true;
                    PushInitPayload();
                    if (_mpvReady) QueueUiPush();
                };

                string navUrl = "https://app.yaytseplayer/ui.html";
                if (_isPhotoMode) navUrl += "?photo=1";
                else if (_playlist.Count > 0 || (_mpvReady && !_mpv.IsIdle)) navUrl += "?file=1";
                core.Navigate(navUrl);
            }
            catch (Exception ex)
            {
                Program.LogError("InitWebViewAsync.Config", ex);
            }
        }

        private void PlayerForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            _closing = true;
            _tubeStop.Cancel();
            _resizeOverlayTimer.Dispose();
            _pipeRunning = false;
            try { _histWake.Set(); } catch { }
            try
            {
                using (var wake = new NamedPipeClientStream(".", Program.PipeName, PipeDirection.Out))
                    wake.Connect(50);
            }
            catch { }
            try { Application.RemoveMessageFilter(this); } catch { }
            try { SaveCurrentPosition(true); } catch { }
            try { _settings.volume = _mpv.CurrentVolume; SettingsStore.Save(_settings); } catch { }
            try { _mpv.Dispose(); } catch { }
            try { _spectrum.Dispose(); } catch { }
            try { _updater.ApplyPendingOnExitIfNeeded(); _updater.Dispose(); } catch { }
            DisposeWebViewSafe();
            try { if (_overlay != null && !_overlay.IsDisposed) _overlay.Close(); } catch { }
        }

        private async void WebView_WebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            try
            {
                var uri = new Uri(e.Request.Uri);
                var query = uri.Query ?? "";
                string encodedPath = "";
                foreach (var part in query.TrimStart('?').Split('&'))
                {
                    if (part.StartsWith("p=", StringComparison.OrdinalIgnoreCase))
                    {
                        encodedPath = part.Substring(2);
                        break;
                    }
                }
                string filePath = Uri.UnescapeDataString(encodedPath ?? "");
                bool isThumb = uri.AbsolutePath.Equals("/thumb", StringComparison.OrdinalIgnoreCase);

                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                {
                    e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(null, 404, "Not Found", "Access-Control-Allow-Origin: *");
                    return;
                }

                // Return to the WebView message pump before decoding or encoding a large image.
                var deferral = e.GetDeferral();
                try
                {
                    string mime = "image/jpeg";
                    bool thumbnail = false;
                    bool doc = DocumentPreview.Handles(filePath);
                    Func<bool> stale = delegate
                    {
                        return _closing || (doc && !isThumb &&
                            !string.Equals(filePath, _photoPath, StringComparison.OrdinalIgnoreCase));
                    };
                    byte[] data = await Task.Run(delegate
                    {
                        if (stale()) return null;
                        return isThumb ? PhotoTools.GetThumbnailBytes(filePath, out mime) :
                            PhotoTools.GetImageResponseBytes(filePath, out mime, out thumbnail, stale);
                    });
                    if (_closing || IsDisposed || _webView == null || _webView.CoreWebView2 == null) return;
                    var env = _webView.CoreWebView2.Environment;
                    if (data == null || data.Length == 0 || stale())
                    {
                        e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "Access-Control-Allow-Origin: *");
                        return;
                    }
                    if (!isThumb && thumbnail)
                        PostJson(new { type = "previewThumbnail", path = filePath });
                    e.Response = env.CreateWebResourceResponse(new MemoryStream(data, false), 200, "OK",
                        "Content-Type: " + mime + "\r\nCache-Control: " + (isThumb ? "max-age=60" : "no-store") +
                        "\r\nAccess-Control-Allow-Origin: *");
                }
                catch (Exception)
                {
                    if (!_closing && _webView != null && _webView.CoreWebView2 != null)
                        e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(null, 500, "Error", "Access-Control-Allow-Origin: *");
                }
                finally { try { deferral.Complete(); } catch { } }
            }
            catch
            {
                try
                {
                    if (_webView != null && _webView.CoreWebView2 != null)
                        e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(null, 500, "Error", "Access-Control-Allow-Origin: *");
                }
                catch { }
            }
        }

        private void DisposeWebViewSafe()
        {
            try { if (_webView != null) _webView.Dispose(); } catch { }
        }

        // ============== Global Keyboard Shortcuts (EN + RU layouts via VK codes) ==============

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != WM_KEYDOWN && m.Msg != WM_SYSKEYDOWN) return false;
            if (!IsHandleCreated || !Visible) return false;
            bool isOurs = m.HWnd == Handle || IsChild(Handle, m.HWnd);
            if (!isOurs && _overlay != null && _overlay.IsHandleCreated)
                isOurs = m.HWnd == _overlay.Handle || IsChild(_overlay.Handle, m.HWnd);
            if (!isOurs) return false;
            if (_inputFocused) return false;

            return HandlePlayerKey(((Keys)(int)m.WParam & Keys.KeyCode) | ModifierKeys);
        }

        // Both WinForms and the focused WebView use the same physical key bindings.
        private bool HandlePlayerKey(Keys chord)
        {
            if (_inputFocused || _closing || !_mpvReady) return false;
            int nowTick = Environment.TickCount;
            // Deduplicate identical chord firing from both WinForms PreFilterMessage and WebView2 keydown!
            if (chord == _lastKeyChord && unchecked(nowTick - _lastKeyTick) < 55)
                return true;
            _lastKeyChord = chord;
            _lastKeyTick = nowTick;
            string mode = _isPhotoMode ? "photo_" : "video_";
            bool replaced = _settings.hotkeys.ContainsKey(mode + (int)chord);
            foreach (var binding in _settings.hotkeys)
            {
                int original;
                if (binding.Value == (int)chord && binding.Key.StartsWith(mode, StringComparison.Ordinal)
                    && int.TryParse(binding.Key.Substring(mode.Length), out original))
                {
                    chord = (Keys)original;
                    replaced = false;
                    break;
                }
            }
            if (replaced) return true;
            Keys key = chord & Keys.KeyCode;
            bool ctrl = (chord & Keys.Control) != 0;
            bool shift = (chord & Keys.Shift) != 0;
            bool alt = (chord & Keys.Alt) != 0;

            if (alt && key == Keys.Enter)
            {
                ToggleFullscreen();
                return true;
            }
            if (alt) return false;

            if (ctrl)
            {
                if (key == Keys.O) { ShowOpenFileDialog(false); return true; }
                if (_isPhotoMode)
                {
                    if (key == Keys.P) { PostJson(new { type = "photoAction", action = "print" }); return true; }
                    if (key == Keys.S) { PostJson(new { type = "photoAction", action = "saveEdit" }); return true; }
                    if (key == Keys.D0 || key == Keys.NumPad0) { PostJson(new { type = "photoAction", action = "fit" }); return true; }
                    return false;
                }
                if (key == Keys.D0 || key == Keys.NumPad0) { _mpv.ResetTransform(true); return true; }
                return false;
            }

            if (_isPhotoMode)
            {
                switch (key)
                {
                    case Keys.Left: StepPhoto(-1); return true;
                    case Keys.Right: StepPhoto(1); return true;
                    case Keys.Delete: DeleteCurrentPhoto(); return true;
                    case Keys.D1:
                    case Keys.NumPad1: PostJson(new { type = "photoAction", action = "actual" }); return true;
                    case Keys.E: PostJson(new { type = "photoAction", action = "toggleEdit" }); return true;
                    case Keys.L: PostJson(new { type = "photoAction", action = "toggleFilmstrip" }); return true;
                    case Keys.R: PostJson(new { type = "photoAction", action = "rotate", deg = shift ? -90 : 90 }); return true;
                    case Keys.H: PostJson(new { type = "photoAction", action = "flipH" }); return true;
                    case Keys.V: PostJson(new { type = "photoAction", action = "flipV" }); return true;
                    case Keys.D0:
                    case Keys.NumPad0: PostJson(new { type = "photoAction", action = "fit" }); return true;
                    case Keys.Oemplus:
                    case Keys.Add: PostJson(new { type = "photoAction", action = "zoom", factor = 1.25 }); return true;
                    case Keys.OemMinus:
                    case Keys.Subtract: PostJson(new { type = "photoAction", action = "zoom", factor = 0.8 }); return true;
                    case Keys.I: PostJson(new { type = "toggleInfo" }); return true;
                    case Keys.F:
                    case Keys.F11: ToggleFullscreen(); return true;
                    case Keys.T: ToggleAlwaysOnTop(); return true;
                    case Keys.Escape:
                        if (_isFullscreen) { ToggleFullscreen(); return true; }
                        PostJson(new { type = "escape" });
                        return true;
                }
                return false;
            }

            switch (key)
            {
                case Keys.L: PostJson(new { type = "toggleMediaStrip" }); return true;
                case Keys.Z: AdjustSpeed(-_settings.speedStep); return true;
                case Keys.C: AdjustSpeed(_settings.speedStep); return true;
                case Keys.X: ApplySpeed(1.0); return true;
                case Keys.R: _mpv.RotateBy(shift ? -90 : 90); return true;
                case Keys.H: _mpv.ToggleFlipH(); return true;
                case Keys.V: _mpv.ToggleFlipV(); return true;
                case Keys.Space:
                case Keys.K:
                    if (!_mpv.IsIdle) _mpv.TogglePause();
                    return true;
                case Keys.Left:
                    if (!_mpv.IsIdle)
                    {
                        if (shift) _mpv.FrameStep(false);
                        else _mpv.SeekRelative(-15);
                    }
                    return true;
                case Keys.Right:
                    if (!_mpv.IsIdle)
                    {
                        if (shift) _mpv.FrameStep(true);
                        else _mpv.SeekRelative(15);
                    }
                    return true;
                case Keys.Up: AdjustVolumeDelta(5); return true;
                case Keys.Down: AdjustVolumeDelta(-5); return true;
                case Keys.M: _mpv.ToggleMute(); return true;
                case Keys.F:
                case Keys.F11: ToggleFullscreen(); return true;
                case Keys.Escape:
                    if (_isFullscreen) { ToggleFullscreen(); return true; }
                    PostJson(new { type = "escape" });
                    return true;
                case Keys.OemPeriod: if (!_mpv.IsIdle) _mpv.FrameStep(true); return true;
                case Keys.Oemcomma: if (!_mpv.IsIdle) _mpv.FrameStep(false); return true;
                case Keys.S: if (!_mpv.IsIdle) TakeScreenshotAndNotify(); return true;
                case Keys.I: PostJson(new { type = "toggleInfo" }); return true;
                case Keys.T: ToggleAlwaysOnTop(); return true;
                case Keys.PageUp: PlayRelative(-1); return true;
                case Keys.PageDown: PlayRelative(1); return true;
                case Keys.D1:
                    if (shift) { ApplySpeed(0.5); return true; }
                    SeekPercent(0.1);
                    return !_mpv.IsIdle;
                case Keys.D2:
                    if (shift) { ApplySpeed(1.0); return true; }
                    SeekPercent(0.2);
                    return !_mpv.IsIdle;
                case Keys.D3:
                    if (shift) { ApplySpeed(1.5); return true; }
                    SeekPercent(0.3);
                    return !_mpv.IsIdle;
                case Keys.D4:
                    if (shift) { ApplySpeed(2.0); return true; }
                    SeekPercent(0.4);
                    return !_mpv.IsIdle;
                case Keys.D5: case Keys.D6: case Keys.D7: case Keys.D8: case Keys.D9:
                    if (!_mpv.IsIdle) SeekPercent(((int)key - (int)Keys.D0) / 10.0);
                    return true;
                case Keys.D0:
                    if (Math.Abs(_mpv.CurrentZoom) > 0.01) { _mpv.ResetZoom(true); return true; }
                    if (!_mpv.IsIdle) { _mpv.SeekAbsolute(0); return true; }
                    return false;
            }
            return false;
        }

        private void AdjustVolumeDelta(double delta)
        {
            double curV = _mpv.CurrentVolume;
            double nextV = curV + delta;
            if ((curV < 100 && nextV > 100) || (curV > 100 && nextV < 100))
                nextV = 100;
            _mpv.SetVolume(nextV, true);
            _settings.volume = _mpv.CurrentVolume;
        }

        private void SeekPercent(double pct)
        {
            if (_mpv.IsIdle || _mpv.Duration <= 0) return;
            _mpv.SeekAbsolute(_mpv.Duration * pct);
        }

        private void ApplySpeed(double speed)
        {
            var sp = _mpv.SetSpeed(speed, true);
            PostJson(new { type = "speedHud", speed = sp });
        }

        private void AdjustSpeed(double delta)
        {
            var sp = _mpv.AdjustSpeed(delta);
            PostJson(new { type = "speedHud", speed = sp });
        }

        // ============== Drag & Drop + File Opening ==============

        private void Any_DragEnter(object sender, DragEventArgs e)
        {
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effect = DragDropEffects.Copy;
        }

        private void Any_DragDrop(object sender, DragEventArgs e)
        {
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths != null && paths.Length > 0)
                OpenPaths(paths, true);
        }

        private static bool IsSubtitleFile(string path) { return SubExts.Contains(Path.GetExtension(path) ?? ""); }
        private static bool IsAudioOnlyExt(string path) { return AudioExts.Contains(Path.GetExtension(path) ?? ""); }
        private static bool IsImageExt(string path) { return ImageExts.Contains(Path.GetExtension(path) ?? ""); }
        private static bool IsKnownMedia(string path)
        {
            var ext = Path.GetExtension(path) ?? "";
            return VideoExts.Contains(ext) || AudioExts.Contains(ext) || ImageExts.Contains(ext);
        }

        private void OpenPhotoFiles(string firstPath, List<string> explicitList)
        {
            if (string.IsNullOrEmpty(firstPath) || !File.Exists(firstPath)) return;

            // Pause video/audio behind incoming photo; stop mpv once WebView2 paints the decoded photo -> ZERO black flash!
            _pendingExitPhotoOnPlayback = false;
            if (_mpvReady && !_mpv.IsIdle)
            {
                SaveCurrentPosition(false);
                if (_webReady)
                {
                    _mpv.SetPaused(true);
                    _pendingStopMpvOnPhotoReady = true;
                    var fallbackTimer = new Timer { Interval = 450 };
                    fallbackTimer.Tick += delegate
                    {
                        fallbackTimer.Stop();
                        fallbackTimer.Dispose();
                        CompletePendingMpvStopForPhoto();
                    };
                    fallbackTimer.Start();
                }
                else
                {
                    _mpv.Stop();
                }
            }
            if (_audioSpectrumActive)
            {
                _audioSpectrumActive = false;
                _spectrum.Stop();
            }
            if (_videoIcon != null && Icon != _videoIcon) Icon = _videoIcon;

            // Restore normal window size if we came from compact audio mode
            if (_isCompactAudio && !_isFullscreen)
            {
                _isCompactAudio = false;
                _wasAudioOnly = false;
                Size = _savedVideoSize;
                SyncOverlayBounds(true);
            }

            _photoList.Clear();
            if (explicitList != null && explicitList.Count > 1)
            {
                foreach (var f in explicitList)
                    if (File.Exists(f) && IsImageExt(f)) _photoList.Add(f);
            }
            else
            {
                try
                {
                    var dir = Path.GetDirectoryName(firstPath);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        var siblings = Directory.GetFiles(dir)
                            .Where(IsImageExt)
                            .OrderBy(f => f, NaturalStringComparer.Instance);
                        _photoList.AddRange(siblings);
                    }
                }
                catch { }
            }

            _photoIndex = _photoList.FindIndex(f => string.Equals(f, firstPath, StringComparison.OrdinalIgnoreCase));
            if (_photoIndex < 0)
            {
                _photoList.Insert(0, firstPath);
                _photoIndex = 0;
            }

            _isPhotoMode = true;
            _photoListDirty = true;
            SelectPhotoIndex(_photoIndex);
        }

        private void CompletePendingMpvStopForPhoto()
        {
            if (!_pendingStopMpvOnPhotoReady) return;
            _pendingStopMpvOnPhotoReady = false;
            if (_isPhotoMode && _mpvReady && !_mpv.IsIdle)
            {
                try { _mpv.Stop(); } catch { }
            }
        }

        private void OnMpvPlaybackRestart()
        {
            if (!_pendingExitPhotoOnPlayback || IsDisposed) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (!_pendingExitPhotoOnPlayback || IsDisposed) return;
                    _pendingExitPhotoOnPlayback = false;
                    ExitPhotoMode(true);
                    QueueUiPush();
                });
            }
            catch { }
        }

        private void ExitPhotoMode(bool notifyUi)
        {
            if (!_isPhotoMode) return;
            _isPhotoMode = false;
            _photoPath = "";
            _photoList.Clear();
            _photoIndex = -1;
            if (notifyUi) PushPhotoState();
        }

        private void SelectPhotoIndex(int idx)
        {
            if (!_isPhotoMode || _photoList.Count == 0) return;
            if (idx < 0) idx = _photoList.Count - 1;
            if (idx >= _photoList.Count) idx = 0;
            _photoIndex = idx;
            _photoPath = _photoList[idx];
            if (!File.Exists(_photoPath))
            {
                _photoList.RemoveAt(idx);
                if (_photoList.Count == 0)
                {
                    ExitPhotoMode(true);
                    Text = "ЯйцеПлеер";
                    QueueUiPush();
                    return;
                }
                SelectPhotoIndex(Math.Min(idx, _photoList.Count - 1));
                return;
            }
            Text = Path.GetFileName(_photoPath) + " — ЯйцеПлеер";
            PushPhotoState();
        }

        private void StepPhoto(int delta)
        {
            if (!_isPhotoMode || _photoList.Count <= 1) return;
            SelectPhotoIndex(_photoIndex + delta);
        }

        private void DeleteCurrentPhoto()
        {
            if (!_isPhotoMode || string.IsNullOrEmpty(_photoPath) || !File.Exists(_photoPath)) return;
            if (DocumentPreview.Handles(_photoPath)) return;
            string victim = _photoPath;
            int idx = _photoIndex;
            if (PhotoTools.MoveToRecycleBin(victim))
            {
                if (idx >= 0 && idx < _photoList.Count) _photoList.RemoveAt(idx);
                _photoListDirty = true;
                SendToast(SettingsStore.Tr(_settings.lang, "Перемещено в корзину", "Переміщено до кошика", "Moved to Recycle Bin"));
                if (_photoList.Count == 0)
                {
                    ExitPhotoMode(true);
                    Text = "ЯйцеПлеер";
                    QueueUiPush();
                }
                else
                {
                    SelectPhotoIndex(Math.Min(idx, _photoList.Count - 1));
                }
            }
            else
            {
                SendToast(SettingsStore.Tr(_settings.lang, "Не удалось удалить файл", "Не вдалося видалити файл", "Failed to delete file"));
            }
        }

        private static byte[] DecodeDataUrl(string dataUrl)
        {
            if (string.IsNullOrWhiteSpace(dataUrl)) return null;
            int comma = dataUrl.IndexOf(',');
            string b64 = comma >= 0 ? dataUrl.Substring(comma + 1) : dataUrl;
            try { return Convert.FromBase64String(b64); } catch { return null; }
        }

        private void HandlePhotoPrint(string fallbackDataUrl)
        {
            if (!_isPhotoMode || string.IsNullOrEmpty(_photoPath)) return;
            var fallback = DecodeDataUrl(fallbackDataUrl);
            PhotoTools.PrintImage(DialogOwner(), _photoPath, fallback);
        }

        private void HandlePhotoResize(int w, int h, string format, int quality, bool overwrite, string fallbackDataUrl)
        {
            if (!_isPhotoMode || string.IsNullOrEmpty(_photoPath) || !File.Exists(_photoPath)) return;
            if (DocumentPreview.Handles(_photoPath)) return;
            string dst = _photoPath;
            string fmt = string.IsNullOrWhiteSpace(format) ? (Path.GetExtension(_photoPath) ?? ".png").TrimStart('.').ToLowerInvariant() : format.ToLowerInvariant();
            if (fmt == "jpeg") fmt = "jpg";

            if (!overwrite)
            {
                using (var dlg = new SaveFileDialog())
                {
                    dlg.Title = SettingsStore.Tr(_settings.lang, "Сохранить изменённое изображение", "Зберегти змінене зображення", "Save resized image");
                    dlg.InitialDirectory = Path.GetDirectoryName(_photoPath);
                    string stem = Path.GetFileNameWithoutExtension(_photoPath);
                    dlg.FileName = stem + "_" + w + "x" + h + "." + fmt;
                    dlg.Filter = "JPEG|*.jpg;*.jpeg|PNG|*.png|BMP|*.bmp|Все файлы (*.*)|*.*";
                    dlg.FilterIndex = fmt == "png" ? 2 : (fmt == "bmp" ? 3 : 1);
                    if (dlg.ShowDialog(DialogOwner()) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.FileName))
                        return;
                    dst = dlg.FileName;
                    fmt = (Path.GetExtension(dst) ?? ("." + fmt)).TrimStart('.').ToLowerInvariant();
                }
            }

            var fallback = DecodeDataUrl(fallbackDataUrl);
            bool ok = PhotoTools.ResizeAndSave(_photoPath, dst, w, h, fmt, quality, fallback);
            if (!ok)
            {
                SendToast(SettingsStore.Tr(_settings.lang, "Не удалось изменить размер", "Не вдалося змінити розмір", "Failed to resize image"));
                return;
            }

            _photoVersion++;
            _photoListDirty = true;
            if (overwrite)
            {
                PushPhotoState();
                SendToast(SettingsStore.Tr(_settings.lang, "Размер изменён: ", "Розмір змінено: ", "Resized: ") + w + "×" + h);
            }
            else
            {
                if (string.Equals(Path.GetDirectoryName(dst), Path.GetDirectoryName(_photoPath), StringComparison.OrdinalIgnoreCase)
                    && IsImageExt(dst)
                    && !_photoList.Any(x => string.Equals(x, dst, StringComparison.OrdinalIgnoreCase)))
                {
                    _photoList.Insert(Math.Min(_photoList.Count, _photoIndex + 1), dst);
                    PushPhotoState();
                }
                SendToast(SettingsStore.Tr(_settings.lang, "Сохранено: ", "Збережено: ", "Saved: ") + Path.GetFileName(dst));
            }
        }

        private void HandlePhotoSaveEdit(string dataUrl, string format, int quality, bool overwrite)
        {
            if (!_isPhotoMode || string.IsNullOrEmpty(_photoPath)) return;
            var rawBytes = DecodeDataUrl(dataUrl);
            if (rawBytes == null || rawBytes.Length == 0)
            {
                SendToast(SettingsStore.Tr(_settings.lang, "Не удалось сохранить изображение", "Не вдалося зберегти зображення", "Failed to export image"));
                return;
            }

            string fmt = string.IsNullOrWhiteSpace(format) ? (Path.GetExtension(_photoPath) ?? ".png").TrimStart('.').ToLowerInvariant() : format.ToLowerInvariant();
            if (fmt == "jpeg" || fmt == "jfif" || fmt == "jpe") fmt = "jpg";
            if (fmt != "jpg" && fmt != "png" && fmt != "webp" && fmt != "bmp") fmt = "png";

            if (DocumentPreview.Handles(_photoPath)) return;
            string dst = _photoPath;
            if (!overwrite)
            {
                using (var dlg = new SaveFileDialog())
                {
                    dlg.Title = SettingsStore.Tr(_settings.lang, "Сохранить копию изображения", "Зберегти копію зображення", "Save edited copy");
                    dlg.InitialDirectory = Path.GetDirectoryName(_photoPath);
                    string stem = Path.GetFileNameWithoutExtension(_photoPath);
                    dlg.FileName = stem + "_edited." + fmt;
                    dlg.Filter = "PNG|*.png|JPEG|*.jpg;*.jpeg|WebP|*.webp|BMP|*.bmp";
                    dlg.FilterIndex = fmt == "jpg" ? 2 : (fmt == "webp" ? 3 : (fmt == "bmp" ? 4 : 1));
                    if (dlg.ShowDialog(DialogOwner()) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.FileName))
                        return;
                    dst = dlg.FileName;
                    fmt = (Path.GetExtension(dst) ?? ("." + fmt)).TrimStart('.').ToLowerInvariant();
                }
            }

            bool ok = PhotoTools.SaveDataUrlOrBytesAtomic(rawBytes, dst, fmt, quality > 0 ? quality : 92);
            if (!ok)
            {
                SendToast(SettingsStore.Tr(_settings.lang, "Не удалось сохранить файл", "Не вдалося зберегти файл", "Failed to save image"));
                return;
            }

            _photoVersion++;
            _photoListDirty = true;
            if (overwrite)
            {
                PushPhotoState();
                PostJson(new { type = "photoAction", action = "editSaved" });
                SendToast(SettingsStore.Tr(_settings.lang, "Изменения сохранены", "Зміни збережено", "Changes saved"));
            }
            else
            {
                if (string.Equals(Path.GetDirectoryName(dst), Path.GetDirectoryName(_photoPath), StringComparison.OrdinalIgnoreCase)
                    && IsImageExt(dst)
                    && !_photoList.Any(x => string.Equals(x, dst, StringComparison.OrdinalIgnoreCase)))
                {
                    _photoList.Insert(Math.Min(_photoList.Count, _photoIndex + 1), dst);
                }
                PushPhotoState();
                PostJson(new { type = "photoAction", action = "editSaved" });
                SendToast(SettingsStore.Tr(_settings.lang, "Копия сохранена: ", "Копію збережено: ", "Saved copy: ") + Path.GetFileName(dst));
            }
        }

        private void PushPhotoState(bool includeList = false)
        {
            if (!_webReady || IsDisposed) return;
            if (!_isPhotoMode || string.IsNullOrEmpty(_photoPath))
            {
                PostJson(new { type = "photo", active = false });
                return;
            }

            var meta = PhotoTools.GetImageMeta(_photoPath);
            string verStr = _photoVersion.ToString(CultureInfo.InvariantCulture);
            bool sendList = includeList || _photoListDirty;
            _photoListDirty = false;

            object[] listPayload = null;
            if (sendList)
            {
                listPayload = _photoList.Select(p => (object)new
                {
                    path = p,
                    name = Path.GetFileName(p),
                    previewOnly = DocumentPreview.Handles(p),
                    thumbUrl = "https://media.yaytseplayer/thumb?p=" + Uri.EscapeDataString(p) + "&v=" + verStr
                }).ToArray();
            }

            PostJson(new
            {
                type = "photo",
                active = true,
                index = _photoIndex,
                total = _photoList.Count,
                list = listPayload,
                current = new
                {
                    path = meta.path,
                    name = meta.name,
                    format = meta.format,
                    previewOnly = DocumentPreview.Handles(meta.path),
                    width = meta.width,
                    height = meta.height,
                    fileSize = meta.fileSize,
                    pixelFormat = meta.pixelFormat,
                    imgUrl = "https://media.yaytseplayer/img?p=" + Uri.EscapeDataString(_photoPath) + "&v=" + verStr
                }
            });
        }

        private void OpenPaths(IEnumerable<string> rawPaths, bool replacePlaylist)
        {
            var files = new List<string>();
            var subs = new List<string>();

            foreach (var p in rawPaths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                if (Directory.Exists(p))
                {
                    try
                    {
                        var dirFiles = Directory.GetFiles(p)
                            .Where(IsKnownMedia)
                            .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase);
                        files.AddRange(dirFiles);
                    }
                    catch { }
                }
                else if (File.Exists(p))
                {
                    if (IsSubtitleFile(p)) subs.Add(p);
                    else files.Add(p);
                }
            }

            if (subs.Count > 0 && files.Count == 0 && !_mpv.IsIdle)
            {
                foreach (var s in subs) _mpv.AddSubtitleFile(s);
                SendToast(SettingsStore.Tr(_settings.lang, "Субтитры подключены", "Субтитри підключено", "Subtitles loaded"));
                return;
            }

            if (files.Count == 0) return;

            // If user opened image(s), enter full Photo Mode (with Filmstrip, 1:1 Actual Size, Edit, Resize, Print, Recycle Bin!)
            if (replacePlaylist && IsImageExt(files[0]))
            {
                OpenPhotoFiles(files[0], files);
                return;
            }
            if (_isPhotoMode && replacePlaylist)
            {
                if (IsAudioOnlyExt(files[0]) || !_webReady)
                {
                    _pendingExitPhotoOnPlayback = false;
                    ExitPhotoMode(true);
                }
                else
                {
                    // Keep photo displayed until libmpv renders frame 1 of the incoming video -> ZERO black flash!
                    _pendingExitPhotoOnPlayback = true;
                    var t = new Timer { Interval = 1200 };
                    t.Tick += delegate
                    {
                        t.Stop();
                        t.Dispose();
                        if (_pendingExitPhotoOnPlayback && !IsDisposed)
                        {
                            _pendingExitPhotoOnPlayback = false;
                            ExitPhotoMode(true);
                            QueueUiPush();
                        }
                    };
                    t.Start();
                }
            }

            if (replacePlaylist)
            {
                _playlist.Clear();
                foreach (var f in files)
                {
                    _playlist.Add(new PlaylistEntry
                    {
                        path = f,
                        name = Path.GetFileName(f),
                        isAudio = IsAudioOnlyExt(f)
                    });
                }
                PlayPlaylistIndex(0);
            }
            else
            {
                int firstAdded = _playlist.Count;
                foreach (var f in files)
                {
                    if (!_playlist.Any(x => string.Equals(x.path, f, StringComparison.OrdinalIgnoreCase)))
                    {
                        _playlist.Add(new PlaylistEntry
                        {
                            path = f,
                            name = Path.GetFileName(f),
                            isAudio = IsAudioOnlyExt(f)
                        });
                    }
                }
                if (_mpv.IsIdle && _playlist.Count > 0) PlayPlaylistIndex(firstAdded < _playlist.Count ? firstAdded : 0);
                else PushPlaylist();
            }

            foreach (var s in subs) _mpv.AddSubtitleFile(s);
        }

        private void PlayPlaylistIndex(int index)
        {
            if (index < 0 || index >= _playlist.Count) return;
            SaveCurrentPosition(false);

            var entry = _playlist[index];
            if (!File.Exists(entry.path))
            {
                SendToast(SettingsStore.Tr(_settings.lang, "Файл не найден", "Файл не знайдено", "File not found"));
                return;
            }

            _playlistIndex = index;
            double resumeAt = 0;
            if (_pendingStartSeek > 0)
            {
                resumeAt = _pendingStartSeek;
                _pendingStartSeek = 0;
            }
            else
            {
                double savedPos;
                if (_settings.rememberPosition && _settings.positions.TryGetValue(entry.path, out savedPos))
                    resumeAt = savedPos;
            }

            _mpv.LoadFile(entry.path, resumeAt);
            Text = entry.name + " — ЯйцеПлеер";
            if (entry.isAudio && _audioIcon != null && Icon != _audioIcon)
                Icon = _audioIcon;
            else if (!entry.isAudio && _videoIcon != null && Icon != _videoIcon)
                Icon = _videoIcon;
            PushPlaylist();
            QueueUiPush();
        }

        private static bool SameMediaType(string path, bool audio)
        {
            return audio ? IsAudioOnlyExt(path) : VideoExts.Contains(Path.GetExtension(path));
        }

        private static List<string> MediaSiblings(string path, bool audio)
        {
            return Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(path)))
                .Where(p => SameMediaType(p, audio))
                .OrderBy(p => p, NaturalStringComparer.Instance).ToList();
        }

        private async void SendMediaStrip(int request)
        {
            if (_playlistIndex < 0 || _playlistIndex >= _playlist.Count || _isPhotoMode) return;
            var current = _playlist[_playlistIndex];
            bool audio = current.isAudio;
            var items = _playlist.Select((entry, index) => new { entry.path, index })
                .Where(item => SameMediaType(item.path, audio)).ToList();
            int active = items.FindIndex(item => item.index == _playlistIndex);
            if (_playlist.Count == 1 && active >= 0)
            {
                try
                {
                    var path = Path.GetFullPath(current.path);
                    var files = await Task.Run(() => MediaSiblings(path, audio));
                    if (_closing || IsDisposed || _isPhotoMode || _playlist.Count != 1 || _playlist[0] != current) return;
                    int position = files.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                    if (position >= 0)
                    {
                        items = files.Select(p => new { path = p, index = -1 }).ToList();
                        active = position;
                    }
                }
                catch (Exception ex) { Program.LogError("MediaStrip", ex); }
            }
            PostJson(new { type = "mediaStrip", request, items, active, audio });
        }

        private void PlayRelative(int delta)
        {
            if (_playlist.Count == 0) return;
            if (_playlist.Count == 1)
            {
                // A manual step should not turn a single opened file into an autoplay queue.
                try
                {
                    var current = _playlist[0];
                    var path = Path.GetFullPath(current.path);
                    var siblings = MediaSiblings(path, current.isAudio);
                    int index = siblings.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                    if (index >= 0 && siblings.Count > 1)
                    {
                        OpenPaths(new[] { siblings[(index + delta + siblings.Count) % siblings.Count] }, true);
                        return;
                    }
                    SendToast(SettingsStore.Tr(_settings.lang, "В папке нет других файлов этого типа", "У теці немає інших файлів цього типу", "No other files in this folder"));
                }
                catch (Exception ex)
                {
                    Program.LogError("PlayRelative", ex);
                    SendToast(SettingsStore.Tr(_settings.lang, "Не удалось прочитать папку", "Не вдалося прочитати теку", "Cannot read folder"));
                }
                return;
            }
            PlayPlaylistIndex((_playlistIndex + delta + _playlist.Count) % _playlist.Count);
        }

        private IWin32Window DialogOwner()
        {
            return (_overlay != null && !_overlay.IsDisposed && _overlay.Visible) ? (IWin32Window)_overlay : this;
        }

        private void ShowOpenFileDialog(bool append)
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = SettingsStore.Tr(_settings.lang, "Открыть видео, аудио или фото", "Відкрити відео, аудіо або фото", "Open media files");
                dlg.Multiselect = true;
                dlg.Filter =
                    "Все медиафайлы|*.mp4;*.mkv;*.avi;*.mov;*.webm;*.flv;*.wmv;*.mpg;*.mpeg;*.m4v;*.ts;*.m2ts;*.vob;*.3gp;*.ogv;*.mp3;*.flac;*.wav;*.ogg;*.opus;*.aac;*.m4a;*.wma;*.alac;*.ape;*.ac3;*.dts;*.aiff;*.mka;*.jpg;*.jpeg;*.png;*.webp;*.gif;*.bmp;*.tif;*.tiff;*.ico;*.avif;*.heic;*.heif;*.svg;*.arw;*.psd|" +
                    "Видео|*.mp4;*.mkv;*.avi;*.mov;*.webm;*.flv;*.wmv;*.mpg;*.mpeg;*.m4v;*.ts;*.m2ts;*.vob;*.3gp;*.ogv;*.rmvb;*.asf;*.mxf|" +
                    "Изображения|*.jpg;*.jpeg;*.png;*.webp;*.gif;*.bmp;*.tif;*.tiff;*.ico;*.jfif;*.avif;*.heic;*.heif;*.svg;*.arw;*.psd|" +
                    "Аудио|*.mp3;*.flac;*.wav;*.ogg;*.opus;*.aac;*.m4a;*.wma;*.alac;*.ape;*.ac3;*.dts;*.aiff;*.mka;*.wv;*.mpc|" +
                    "Все файлы (*.*)|*.*";
                if (dlg.ShowDialog(DialogOwner()) == DialogResult.OK && dlg.FileNames.Length > 0)
                    OpenPaths(dlg.FileNames, !append);
            }
        }

        private void ShowOpenFolderDialog()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = SettingsStore.Tr(_settings.lang, "Выбери папку с видео или музыкой", "Обери теку з відео або музикою", "Choose a folder with media files");
                if (dlg.ShowDialog(DialogOwner()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                    OpenPaths(new[] { dlg.SelectedPath }, true);
            }
        }

        private void ShowOpenSubtitleDialog()
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = SettingsStore.Tr(_settings.lang, "Выбрать файл субтитров", "Обрати файл субтитрів", "Load subtitle file");
                dlg.Filter = "Субтитры|*.srt;*.ass;*.ssa;*.vtt;*.sub;*.idx;*.lrc|Все файлы (*.*)|*.*";
                if (dlg.ShowDialog(DialogOwner()) == DialogResult.OK && File.Exists(dlg.FileName))
                {
                    _mpv.AddSubtitleFile(dlg.FileName);
                    SendToast(SettingsStore.Tr(_settings.lang, "Субтитры подключены", "Субтитри підключено", "Subtitles loaded"));
                }
            }
        }

        private void PickScreenshotDir()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.SelectedPath = _settings.screenshotDir;
                dlg.Description = SettingsStore.Tr(_settings.lang, "Выбери папку для снимков экрана", "Обери теку для знімків екрана", "Choose folder for screenshots");
                if (dlg.ShowDialog(DialogOwner()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                {
                    _settings.screenshotDir = dlg.SelectedPath;
                    _mpv.SetScreenshotDir(_settings.screenshotDir);
                    SettingsStore.Save(_settings);
                    PushSettings();
                }
            }
        }

        private void OpenScreenshotDir()
        {
            try
            {
                Directory.CreateDirectory(_settings.screenshotDir);
                Process.Start("explorer.exe", "\"" + _settings.screenshotDir + "\"");
            }
            catch { }
        }

        // ============== Fullscreen ==============

        private void ToggleFullscreen()
        {
            if (_changingFullscreen || WindowState == FormWindowState.Minimized) return;
            var screen = Screen.FromControl(this).Bounds;
            _changingFullscreen = true;
            _resizeOverlayTimer.Stop();
            // The owned DirectComposition window draws the entire photo. Do not animate
            // the old client area independently while switching to the new frame.
            OverlayForm.SetTransitionsDisabled(Handle, true);
            SuspendLayout();
            try
            {
                if (!_isFullscreen)
                {
                    _prevBorder = FormBorderStyle;
                    _prevWindowState = WindowState;
                    _prevBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                    _isFullscreen = true;
                    WindowState = FormWindowState.Normal;
                    FormBorderStyle = FormBorderStyle.None;
                    Bounds = screen;
                }
                else
                {
                    _isFullscreen = false;
                    FormBorderStyle = _prevBorder;
                    Bounds = _prevBounds;
                    WindowState = _prevWindowState;
                }
            }
            finally
            {
                ResumeLayout(true);
                _changingFullscreen = false;
                SyncOverlayBounds(true);
                OverlayForm.SetTransitionsDisabled(Handle, false);
            }
            PostJson(new { type = "fullscreen", fullscreen = _isFullscreen });
        }

        private void ToggleAlwaysOnTop()
        {
            _settings.alwaysOnTop = !_settings.alwaysOnTop;
            TopMost = _settings.alwaysOnTop;
            if (_overlay != null && !_overlay.IsDisposed) _overlay.TopMost = _settings.alwaysOnTop;
            SettingsStore.Save(_settings);
            _mpv.ShowOsd(_settings.alwaysOnTop
                ? SettingsStore.Tr(_settings.lang, "Поверх всех окон: вкл.", "Поверх усіх вікон: увімк.", "Always on top: on")
                : SettingsStore.Tr(_settings.lang, "Поверх всех окон: выкл.", "Поверх усіх вікон: вимк.", "Always on top: off"), 1200);
            PushSettings();
        }

        private void TakeScreenshotAndNotify()
        {
            var file = _mpv.TakeScreenshot(_settings);
            if (file == null)
            {
                SendToast(SettingsStore.Tr(_settings.lang, "Не удалось сохранить снимок", "Не вдалося зберегти знімок", "Could not save screenshot"));
                return;
            }
            PostJson(new
            {
                type = "toast",
                text = SettingsStore.Tr(_settings.lang, "Снимок: ", "Знімок: ", "Saved: ") + Path.GetFileName(file),
                action = "openScreenshotDir",
                actionLabel = SettingsStore.Tr(_settings.lang, "Открыть папку", "Відкрити теку", "Open folder")
            });
        }

        // ============== MPV Callbacks ==============

        private void OnMpvFileLoaded()
        {
            if (IsDisposed) return;
            BeginInvoke((Action)delegate
            {
                SaveCurrentPosition(false);
                QueueUiPush();
            });
        }

        private void OnMpvVideoReconfig()
        {
            if (IsDisposed || _inSizeMove) return;
            BeginInvoke((Action)delegate { QueueUiPush(); });
        }

        private void OnMpvEndFile(int reason)
        {
            if (IsDisposed || reason != 0) return;
            BeginInvoke((Action)delegate
            {
                bool singleVideo = _playlist.Count == 1 && !_playlist[0].isAudio;
                if (singleVideo ? _settings.repeatVideo : _settings.loopMode == "one")
                {
                    _mpv.SeekAbsolute(0);
                    _mpv.SetPaused(false);
                    return;
                }
                if (_playlistIndex >= 0 && _playlistIndex + 1 < _playlist.Count)
                    PlayPlaylistIndex(_playlistIndex + 1);
                else if (!singleVideo && _settings.loopMode == "all" && _playlist.Count > 0)
                    PlayPlaylistIndex(0);
            });
        }

        private void SaveCurrentPosition(bool force)
        {
            if (!_mpvReady || _mpv.IsIdle || string.IsNullOrEmpty(_mpv.CurrentPath)) return;
            var snap = _mpv.GetSnapshot();
            if (!force && snap.duration <= 0) return;
            SettingsStore.TouchRecent(_settings, snap.path, snap.duration, snap.timePos, !snap.hasVideo);
        }

        // ============== WebView2 Bridge ==============

        private const string TubeInstaller = "Yaytsatube-Setup.exe";
        private const string TubeUrl = "https://github.com/7owori/yaytsatube/releases/latest/download/" + TubeInstaller;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WritePrivateProfileString(string section, string key, string value, string path);

        // Keep incomplete downloads out of the way and never overwrite a previous installer.
        internal static string SaveTubeInstaller(Stream input, long length, string folder,
            IProgress<int> progress, CancellationToken stop)
        {
            const long limit = 512L * 1024 * 1024;
            if (length > limit) throw new InvalidDataException();
            Directory.CreateDirectory(folder);
            string partial = Path.Combine(folder, TubeInstaller + "." + Guid.NewGuid().ToString("N") + ".part");
            try
            {
                using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    var buffer = new byte[81920];
                    int count, last = -1;
                    while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        stop.ThrowIfCancellationRequested();
                        if (file.Length + count > limit) throw new InvalidDataException();
                        file.Write(buffer, 0, count);
                        int pct = length > 0 ? (int)Math.Min(99, file.Length * 100 / length) : -1;
                        if (pct != last) { last = pct; progress.Report(pct); }
                    }
                    if ((length >= 0 && file.Length != length) || file.Length < 64) throw new InvalidDataException();
                    file.Position = 0;
                    using (var header = new BinaryReader(file, Encoding.UTF8, true))
                    {
                        if (header.ReadUInt16() != 0x5a4d) throw new InvalidDataException();
                        file.Position = 0x3c;
                        file.Position = header.ReadUInt32();
                        if (header.ReadUInt32() != 0x4550) throw new InvalidDataException();
                    }
                }
                // Preserve Windows' Internet zone for the downloaded executable.
                if (!WritePrivateProfileString("ZoneTransfer", "ZoneId", "3", partial + ":Zone.Identifier"))
                    throw new IOException("Unable to mark the installer as downloaded.");
                for (int i = 0; i < 1000; i++)
                {
                    stop.ThrowIfCancellationRequested();
                    string name = i == 0 ? TubeInstaller : "Yaytsatube-Setup (" + i + ").exe";
                    string target = Path.Combine(folder, name);
                    try { File.Move(partial, target); return target; }
                    catch (IOException) { if (!File.Exists(target)) throw; }
                }
                throw new IOException("No available installer name.");
            }
            finally { try { File.Delete(partial); } catch { } }
        }

        private static string FindTube()
        {
            var roots = new[] {
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetEnvironmentVariable("LOCALAPPDATA"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local")
            };
            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root) || !Path.IsPathRooted(root)) continue;
                string exe = Path.Combine(root, "Programs", "Yaytsatube", "Yaytsatube.exe");
                if (File.Exists(exe)) return exe;
            }
            return null;
        }

        private void PushTubeStatus()
        {
            if (!_tubeDownloading)
                PostJson(new { type = "tubeDownload", state = FindTube() != null ? "installed" :
                    File.Exists(_tubeFile) ? "done" : "idle" });
        }

        private void OpenTube()
        {
            var exe = FindTube();
            if (exe == null) { PushTubeStatus(); return; }
            try
            {
                Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Program.LogError("OpenTube", ex);
                SendToast(SettingsStore.Tr(_settings.lang, "Не удалось открыть Яйцатюб", "Не вдалося відкрити Яйцатюб", "Could not open Yaytsatube"));
                PushTubeStatus();
            }
        }

        private async void DownloadTube()
        {
            if (_tubeDownloading || _closing) return;
            if (FindTube() != null) { PushTubeStatus(); return; }
            _tubeDownloading = true;
            _tubeFile = null;
            try
            {
                string folder = _webView.CoreWebView2.Profile.DefaultDownloadFolderPath;
                var stop = _tubeStop.Token;
                var progress = new Progress<int>(p => {
                    if (!_closing && _tubeDownloading) PostJson(new { type = "tubeDownload", state = "loading", progress = p });
                });
                _tubeFile = await Task.Run(delegate
                {
                    var request = WebRequest.CreateHttp(TubeUrl);
                    request.UserAgent = "YaytsePlayer/" + UpdateManager.AppVersion;
                    request.Timeout = request.ReadWriteTimeout = 30000;
                    using (stop.Register(request.Abort))
                    using (var response = (HttpWebResponse)request.GetResponse())
                    {
                        if (response.StatusCode != HttpStatusCode.OK || response.ResponseUri.Scheme != Uri.UriSchemeHttps)
                            throw new InvalidDataException();
                        using (Stream input = response.GetResponseStream())
                            return SaveTubeInstaller(input, response.ContentLength, folder, progress, stop);
                    }
                }, stop);
            }
            catch (Exception ex) { if (!_closing) Program.LogError("DownloadTube", ex); }
            finally
            {
                _tubeDownloading = false;
                if (!_closing) PostJson(new { type = "tubeDownload", state = _tubeFile == null ? "error" : "done" });
            }
        }

        private void WebView_WebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                if (e.AdditionalObjects != null && e.AdditionalObjects.Count > 0)
                {
                    var dropped = new List<string>();
                    foreach (var obj in e.AdditionalObjects)
                    {
                        var f = obj as CoreWebView2File;
                        if (f != null && !string.IsNullOrEmpty(f.Path))
                            dropped.Add(f.Path);
                    }
                    if (dropped.Count > 0)
                    {
                        OpenPaths(dropped, true);
                        return;
                    }
                }

                var raw = e.TryGetWebMessageAsString();
                if (string.IsNullOrWhiteSpace(raw)) return;
                var msg = _json.Deserialize<Dictionary<string, object>>(raw);
                if (msg == null || !msg.ContainsKey("cmd")) return;
                var cmd = Convert.ToString(msg["cmd"]);

                switch (cmd)
                {
                    case "ready":
                        PushInitPayload();
                        break;
                    case "tubeStatus":
                        PushTubeStatus();
                        break;
                    case "openTube":
                        OpenTube();
                        break;
                    case "playerKey":
                        var chord = (Keys)ToInt(msg, "chord");
                        BeginInvoke((Action)delegate { HandlePlayerKey(chord); });
                        break;
                    case "inputFocus":
                        _inputFocused = ToBool(msg, "focused");
                        break;
                    case "openFile":
                        bool appendFile = ToBool(msg, "append");
                        BeginInvoke((Action)delegate { ShowOpenFileDialog(appendFile); });
                        break;
                    case "openFolder":
                        BeginInvoke((Action)delegate { ShowOpenFolderDialog(); });
                        break;
                    case "openSubtitle":
                        BeginInvoke((Action)delegate { ShowOpenSubtitleDialog(); });
                        break;
                    case "openScreenshotDir":
                        BeginInvoke((Action)delegate { OpenScreenshotDir(); });
                        break;
                    case "pickScreenshotDir":
                        BeginInvoke((Action)delegate { PickScreenshotDir(); });
                        break;
                    case "openDefaultApps":
                        BeginInvoke((Action)delegate
                        {
                            try { Process.Start("ms-settings:defaultapps?registeredAppUser=YaytsePlayer"); }
                            catch
                            {
                                try { Process.Start("ms-settings:defaultapps"); } catch { }
                            }
                        });
                        break;
                    case "openPath":
                        var p = ToStr(msg, "path");
                        if (!string.IsNullOrEmpty(p)) OpenPaths(new[] { p }, true);
                        break;
                    case "togglePause":
                        _mpv.TogglePause();
                        break;
                    case "setPaused":
                        _mpv.SetPaused(ToBool(msg, "paused"));
                        break;
                    case "stop":
                        SaveCurrentPosition(true);
                        _mpv.Stop();
                        Text = "ЯйцеПлеер";
                        QueueUiPush();
                        break;
                    case "seek":
                        _mpv.SeekAbsolute(ToDouble(msg, "seconds"));
                        if (_histogramOpen) _histWake.Set();
                        break;
                    case "seekRel":
                        _mpv.SeekRelative(ToDouble(msg, "delta"));
                        if (_histogramOpen) _histWake.Set();
                        break;
                    case "seekPercent":
                        SeekPercent(ToDouble(msg, "pct"));
                        break;
                    case "setSpeed":
                        ApplySpeed(ToDouble(msg, "speed"));
                        break;
                    case "adjustSpeed":
                        AdjustSpeed(ToDouble(msg, "delta"));
                        break;
                    case "setVolume":
                        _mpv.SetVolume(ToDouble(msg, "volume"), false);
                        _settings.volume = _mpv.CurrentVolume;
                        break;
                    case "volDelta":
                        {
                            double curV = _mpv.CurrentVolume;
                            double d = ToDouble(msg, "delta");
                            double nextV = curV + d;
                            // Magnetic snap to 100% when crossing or approaching 100% with wheel/keys
                            if ((curV < 100 && nextV > 100) || (curV > 100 && nextV < 100))
                                nextV = 100;
                            _mpv.SetVolume(nextV, true);
                            _settings.volume = _mpv.CurrentVolume;
                        }
                        break;
                    case "toggleMute":
                        _mpv.ToggleMute();
                        break;
                    case "rotateBy":
                        _mpv.RotateBy(ToInt(msg, "deg"));
                        break;
                    case "setRotation":
                        _mpv.SetRotation(ToInt(msg, "deg"));
                        break;
                    case "flipH":
                        _mpv.ToggleFlipH();
                        break;
                    case "flipV":
                        _mpv.ToggleFlipV();
                        break;
                    case "adjustZoom":
                        _mpv.AdjustZoom(ToDouble(msg, "delta"));
                        break;
                    case "setPan":
                        _mpv.SetPan(ToDouble(msg, "x"), ToDouble(msg, "y"));
                        break;
                    case "adjustPan":
                        _mpv.AdjustPan(ToDouble(msg, "dx"), ToDouble(msg, "dy"));
                        break;
                    case "resetZoom":
                        _mpv.ResetZoom(true);
                        break;
                    case "resetTransform":
                        _mpv.ResetTransform(true);
                        break;
                    case "setAudioTrack":
                        _mpv.SetAudioTrack(ToStr(msg, "id"));
                        break;
                    case "setSubTrack":
                        _mpv.SetSubTrack(ToStr(msg, "id"));
                        break;
                    case "frameStep":
                        _mpv.FrameStep(ToBool(msg, "forward"));
                        if (_histogramOpen) _histWake.Set();
                        break;
                    case "screenshot":
                        TakeScreenshotAndNotify();
                        break;
                    case "toggleFullscreen":
                        ToggleFullscreen();
                        break;
                    case "toggleAlwaysOnTop":
                        ToggleAlwaysOnTop();
                        break;
                    case "mediaStrip":
                        SendMediaStrip(ToInt(msg, "request"));
                        break;
                    case "playIndex":
                        PlayPlaylistIndex(ToInt(msg, "index"));
                        break;
                    case "playPrev":
                        PlayRelative(-1);
                        break;
                    case "playNext":
                        PlayRelative(1);
                        break;
                    case "removePlaylistIndex":
                        int ri = ToInt(msg, "index");
                        if (ri >= 0 && ri < _playlist.Count)
                        {
                            _playlist.RemoveAt(ri);
                            if (ri < _playlistIndex) _playlistIndex--;
                            else if (ri == _playlistIndex) _playlistIndex = Math.Min(_playlistIndex, _playlist.Count - 1);
                            PushPlaylist();
                        }
                        break;
                    case "clearPlaylist":
                        _playlist.Clear();
                        _playlistIndex = -1;
                        PushPlaylist();
                        break;
                    case "clearRecent":
                        _settings.recent.Clear();
                        _settings.positions.Clear();
                        SettingsStore.Save(_settings);
                        PushSettings();
                        break;
                    case "setSetting":
                        ApplySetting(ToStr(msg, "key"), msg.ContainsKey("value") ? msg["value"] : null);
                        break;
                    case "downloadTube":
                        DownloadTube();
                        break;
                    case "showTubeFile":
                        if (File.Exists(_tubeFile))
                            Process.Start("explorer.exe", "/select,\"" + _tubeFile + "\"");
                        else PostJson(new { type = "tubeDownload", state = "idle" });
                        break;
                    case "checkUpdate":
                        _updater.CheckOrInstallAsync(ToBool(msg, "apply"));
                        break;
                    case "setInfoOpen":
                        _histogramOpen = ToBool(msg, "open");
                        if (_histogramOpen) _histWake.Set();
                        break;
                    case "photoReady":
                        CompletePendingMpvStopForPhoto();
                        break;
                    case "photoSelect":
                        SelectPhotoIndex(ToInt(msg, "index"));
                        break;
                    case "photoStep":
                        StepPhoto(ToInt(msg, "delta"));
                        break;
                    case "photoDelete":
                        BeginInvoke((Action)delegate { DeleteCurrentPhoto(); });
                        break;
                    case "photoPrint":
                        var printUrl = ToStr(msg, "dataUrl");
                        BeginInvoke((Action)delegate { HandlePhotoPrint(printUrl); });
                        break;
                    case "photoResize":
                        int rw = ToInt(msg, "width");
                        int rh = ToInt(msg, "height");
                        string rfmt = ToStr(msg, "format");
                        int rqual = ToInt(msg, "quality");
                        bool rov = ToBool(msg, "overwrite");
                        string rsrc = ToStr(msg, "sourceDataUrl");
                        BeginInvoke((Action)delegate { HandlePhotoResize(rw, rh, rfmt, rqual, rov, rsrc); });
                        break;
                    case "photoSaveEdit":
                        string edUrl = ToStr(msg, "dataUrl");
                        string edFmt = ToStr(msg, "format");
                        int edQual = ToInt(msg, "quality");
                        bool edOv = ToBool(msg, "overwrite");
                        BeginInvoke((Action)delegate { HandlePhotoSaveEdit(edUrl, edFmt, edQual, edOv); });
                        break;
                    case "openReleases":
                        BeginInvoke((Action)delegate
                        {
                            try { Process.Start("https://github.com/" + UpdateManager.Repo + "/releases/latest"); } catch { }
                        });
                        break;
                }
            }
            catch { }
        }

        private void ApplySetting(string key, object val)
        {
            switch (key)
            {
                case "autoHideControls":
                    _settings.autoHideControls = Convert.ToBoolean(val);
                    break;
                case "hideVolumeSlider":
                    _settings.hideVolumeSlider = Convert.ToBoolean(val);
                    break;
                case "repeatVideo":
                    _settings.repeatVideo = Convert.ToBoolean(val);
                    break;
                case "hotkeys":
                    var bindings = _json.ConvertToType<Dictionary<string, int>>(val);
                    if (bindings != null) _settings.hotkeys = bindings;
                    break;
                case "screenshotFormat":
                    _settings.screenshotFormat = Convert.ToString(val) == "jpg" ? "jpg" : "png";
                    break;
                case "screenshotPngCompression":
                    _settings.screenshotPngCompression = Math.Max(0, Math.Min(9, Convert.ToInt32(val)));
                    break;
                case "screenshotJpegQuality":
                    _settings.screenshotJpegQuality = Math.Max(1, Math.Min(100, Convert.ToInt32(val)));
                    break;
                case "theme":
                    var t = Convert.ToString(val) == "light" ? "light" : "dark";
                    _settings.theme = t;
                    ApplyNativeTitlebarTheme(t);
                    break;
                case "lang":
                    _settings.lang = SettingsStore.NormalizeLang(Convert.ToString(val));
                    break;
                case "pitchCorrection":
                    _settings.pitchCorrection = Convert.ToBoolean(val);
                    _mpv.SetPitchCorrection(_settings.pitchCorrection);
                    break;
                case "hwdec":
                    _settings.hwdec = Convert.ToBoolean(val);
                    _mpv.SetHwDec(_settings.hwdec);
                    break;
                case "rememberPosition":
                    _settings.rememberPosition = Convert.ToBoolean(val);
                    break;
                case "alwaysOnTop":
                    _settings.alwaysOnTop = Convert.ToBoolean(val);
                    TopMost = _settings.alwaysOnTop;
                    if (_overlay != null && !_overlay.IsDisposed) _overlay.TopMost = _settings.alwaysOnTop;
                    break;
                case "autoUpdate":
                    _settings.autoUpdate = Convert.ToBoolean(val);
                    break;
                case "quickLook":
                    _settings.quickLook = Convert.ToBoolean(val);
                    QuickLookControl.SyncAutoStart(_settings.quickLook, Application.ExecutablePath);
                    if (_settings.quickLook) QuickLookControl.EnsureDaemonRunning(Application.ExecutablePath);
                    else QuickLookControl.StopDaemon();
                    break;
                case "filmstripOpen":
                    _settings.filmstripOpen = Convert.ToBoolean(val);
                    break;
                case "loopMode":
                    var lm = Convert.ToString(val);
                    if (lm == "off" || lm == "one" || lm == "all") _settings.loopMode = lm;
                    break;
                case "speedStep":
                    double step = Convert.ToDouble(val, CultureInfo.InvariantCulture);
                    if (step >= 0.05 && step <= 0.5) _settings.speedStep = Math.Round(step, 2);
                    break;
            }
            SettingsStore.Save(_settings);
            if (key == "theme" || key == "lang" || key == "pitchCorrection" || key == "hwdec"
                || key == "autoHideControls" || key == "repeatVideo")
                QuickLookControl.NotifySettingsChanged();
            PushSettings();
        }

        private void OnUpdateStateChanged(UpdateSnapshot snap)
        {
            if (!_webReady || IsDisposed) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (!_webReady || IsDisposed) return;
                    PostJson(new { type = "update", update = snap });
                });
            }
            catch { }
        }

        private void OnSpectrumReady(int[] bands, int rms)
        {
            if (!_webReady || IsDisposed || !_audioSpectrumActive) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (!_webReady || IsDisposed || !_audioSpectrumActive) return;
                    PostJson(new { type = "spectrum", bands = bands, rms = rms });
                });
            }
            catch { }
        }

        private void ResizeWindowCleanly(Size newSize, bool recenter)
        {
            OverlayForm.SetTransitionsDisabled(Handle, true);
            try
            {
                if (recenter)
                {
                    var cx = Left + Width / 2;
                    var cy = Top + Height / 2;
                    Size = newSize;
                    var wa = Screen.FromControl(this).WorkingArea;
                    Location = new Point(
                        Math.Max(wa.Left, Math.Min(wa.Right - Width, cx - Width / 2)),
                        Math.Max(wa.Top, Math.Min(wa.Bottom - Height, cy - Height / 2))
                    );
                }
                else
                {
                    Size = newSize;
                }
                SyncOverlayBounds(true);
            }
            finally
            {
                OverlayForm.SetTransitionsDisabled(Handle, false);
            }
        }

        private void UpdateAudioMode(MpvStateSnapshot snap)
        {
            string ext = Path.GetExtension(snap.path ?? "") ?? "";
            bool hasActivePath = !string.IsNullOrEmpty(snap.path);
            bool trulyIdle = snap.idle && !hasActivePath;
            bool knownVideoFile = VideoExts.Contains(ext);
            bool knownAudioFile = AudioExts.Contains(ext);

            // Never drop compact audio mode during transient idle between consecutive audio files,
            // and never enter compact audio mode transiently while switching between video files!
            bool isAudio = !trulyIdle && !snap.hasVideo && !snap.hasVideoTrack && !knownVideoFile
                && (knownAudioFile || (!snap.idle && snap.fileLoaded && snap.hasAudio));
            bool isVideo = !trulyIdle && (snap.hasVideo || snap.hasVideoTrack || knownVideoFile);

            // Dynamic window/taskbar icon (Fried Egg + Note for Audio, Fried Egg + Play for Video/Home!)
            if (isAudio && _audioIcon != null && Icon != _audioIcon)
                Icon = _audioIcon;
            else if (!isAudio && _videoIcon != null && Icon != _videoIcon)
                Icon = _videoIcon;

            // Real WASAPI Process Loopback FFT runs ONLY in audio mode
            if (isAudio && !_audioSpectrumActive)
            {
                _audioSpectrumActive = true;
                _spectrum.Start();
            }
            else if (!isAudio && _audioSpectrumActive)
            {
                _audioSpectrumActive = false;
                _spectrum.Stop();
            }

            // Compact window sizing for audio files vs full size for video files
            if (isAudio && !_wasAudioOnly)
            {
                _wasAudioOnly = true;
                if (!_isFullscreen && !_isCompactAudio)
                {
                    if (WindowState == FormWindowState.Normal && Width >= 640) _savedVideoSize = Size;
                    if (WindowState == FormWindowState.Maximized) WindowState = FormWindowState.Normal;
                    _isCompactAudio = true;
                    ResizeWindowCleanly(new Size(560, 410), true);
                }
            }
            else if (isVideo)
            {
                _wasAudioOnly = false;
                if (_isCompactAudio && !_isFullscreen)
                {
                    _isCompactAudio = false;
                    ResizeWindowCleanly(_savedVideoSize, true);
                }
            }
            else if (trulyIdle && _wasAudioOnly)
            {
                _wasAudioOnly = false;
                if (_isCompactAudio && !_isFullscreen)
                {
                    _isCompactAudio = false;
                    ResizeWindowCleanly(_savedVideoSize, false);
                }
            }
        }

        private void QueueUiPush()
        {
            if (!_webReady || IsDisposed) return;
            if (_uiUpdateQueued) return;
            _uiUpdateQueued = true;
            try
            {
                BeginInvoke((Action)delegate
                {
                    _uiUpdateQueued = false;
                    if (IsDisposed || !_webReady) return;
                    var snap = _mpv.GetSnapshot();
                    UpdateAudioMode(snap);
                    PostJson(new { type = "state", state = snap });
                });
            }
            catch { _uiUpdateQueued = false; }
        }

        private void PushInitPayload()
        {
            if (!_webReady) return;
            PostJson(new
            {
                type = "init",
                version = UpdateManager.AppVersion,
                updated = _justUpdated,
                update = _updater.GetSnapshot(),
                settings = _settings,
                playlist = _playlist,
                playlistIndex = _playlistIndex,
                state = _mpvReady ? _mpv.GetSnapshot() : new MpvStateSnapshot(),
                fullscreen = _isFullscreen,
                openingPhoto = _isPhotoMode,
                openingMedia = !_isPhotoMode && (_playlist.Count > 0 || (_mpvReady && !_mpv.IsIdle))
            });
            PushTubeStatus();
            if (_isPhotoMode) PushPhotoState(true);
        }

        private void PushSettings()
        {
            PostJson(new { type = "settings", settings = _settings });
        }

        private void PushPlaylist()
        {
            PostJson(new { type = "playlist", playlist = _playlist, playlistIndex = _playlistIndex });
        }

        private void SendToast(string text)
        {
            PostJson(new { type = "toast", text = text });
        }

        private void PostJson(object payload)
        {
            if (!_webReady || _webView == null || _webView.CoreWebView2 == null || IsDisposed) return;
            try
            {
                var json = _json.Serialize(payload);
                _webView.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch { }
        }

        private static int ToInt(Dictionary<string, object> d, string k)
        {
            return d.ContainsKey(k) && d[k] != null ? Convert.ToInt32(d[k], CultureInfo.InvariantCulture) : 0;
        }

        private static double ToDouble(Dictionary<string, object> d, string k)
        {
            return d.ContainsKey(k) && d[k] != null ? Convert.ToDouble(d[k], CultureInfo.InvariantCulture) : 0;
        }

        private static bool ToBool(Dictionary<string, object> d, string k)
        {
            return d.ContainsKey(k) && d[k] != null && Convert.ToBoolean(d[k], CultureInfo.InvariantCulture);
        }

        private static string ToStr(Dictionary<string, object> d, string k)
        {
            return d.ContainsKey(k) && d[k] != null ? Convert.ToString(d[k], CultureInfo.InvariantCulture) : "";
        }
    }
}
