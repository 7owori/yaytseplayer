using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace YaytsePlayer
{
    public static class QuickLookControl
    {
        public const string MutexName = "YaytsePlayer_QuickLook_Mutex_v1";
        public const string PipeName = "YaytsePlayer_QuickLook_Pipe_v1";
        public const string RunValueName = "YaytsePlayerQuickLook";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static readonly HashSet<string> VideoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".mkv", ".avi", ".mov", ".webm", ".flv", ".wmv", ".mpg", ".mpeg", ".m4v",
            ".ts", ".m2ts", ".mts", ".vob", ".3gp", ".3g2", ".ogv", ".rm", ".rmvb", ".asf",
            ".divx", ".f4v", ".mxf"
        };

        public static readonly HashSet<string> AudioExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".flac", ".wav", ".ogg", ".oga", ".opus", ".aac", ".m4a", ".wma", ".alac",
            ".ape", ".ac3", ".eac3", ".dts", ".aiff", ".aif", ".mka", ".wv", ".mpc", ".amr",
            ".caf", ".spx", ".mid", ".midi", ".mp2", ".ra", ".tta", ".tak"
        };

        public static readonly HashSet<string> ImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".ico",
            ".jfif", ".jpe", ".avif", ".heic", ".heif", ".svg", ".arw", ".psd"
        };

        public static bool IsAudioOnlyExt(string path)
        {
            return AudioExts.Contains(Path.GetExtension(path) ?? "");
        }

        public static bool IsImageExt(string path)
        {
            return ImageExts.Contains(Path.GetExtension(path) ?? "");
        }

        public static bool IsSupportedMedia(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var ext = Path.GetExtension(path) ?? "";
            return VideoExts.Contains(ext) || AudioExts.Contains(ext) || ImageExts.Contains(ext);
        }

        public static void SyncAutoStart(bool enabled, string exePath)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (k == null) return;
                    if (enabled && !string.IsNullOrWhiteSpace(exePath))
                    {
                        k.SetValue(RunValueName, "\"" + exePath + "\" --quicklook");
                    }
                    else
                    {
                        k.DeleteValue(RunValueName, false);
                    }
                }
            }
            catch { }
        }

        public static bool IsDaemonRunning()
        {
            try
            {
                Mutex existing;
                if (Mutex.TryOpenExisting(MutexName, out existing))
                {
                    existing.Dispose();
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static void EnsureDaemonRunning(string exePath)
        {
            if (IsDaemonRunning()) return;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
            try
            {
                Process.Start(new ProcessStartInfo(exePath, "--quicklook")
                {
                    WorkingDirectory = Path.GetDirectoryName(exePath),
                    UseShellExecute = false
                });
            }
            catch { }
        }

        public static bool SendCommand(string command, int timeoutMs = 300)
        {
            try
            {
                using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    client.Connect(timeoutMs);
                    using (var sw = new StreamWriter(client, Encoding.UTF8))
                    {
                        sw.WriteLine(command);
                        sw.Flush();
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public static void StopDaemon()
        {
            SendCommand("__QUIT__", 250);
        }

        public static void NotifySettingsChanged()
        {
            SendCommand("__RELOAD_SETTINGS__", 200);
        }
    }

    /// <summary>
    /// Fast Win32 guard + COM IShellWindows resolver supporting Windows 10, Windows 11 Tabbed Explorer, and Desktop.
    /// Zero clipboard pollution and zero blocking inside WH_KEYBOARD_LL.
    /// </summary>
    internal static class ExplorerSelection
    {
        private const int SWC_DESKTOP = 0x08;
        private const int SWFO_NEEDDISPATCH = 0x01;
        private static readonly Guid CLSID_ShellWindows = new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
        private static readonly Guid SID_STopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
        private static readonly Guid IID_IShellBrowser = new Guid("000214E2-0000-0000-C000-000000000046");

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct GUITHREADINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public RECT rcCaret;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("user32.dll")]
        private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface IShellWindows
        {
            [DispId(1610743808)] int Count { get; }
            [DispId(0)] [return: MarshalAs(UnmanagedType.IDispatch)] object Item([In, Optional] object index);
            [DispId(-4)] [return: MarshalAs(UnmanagedType.IUnknown)] object _NewEnum();
            void Register([In, MarshalAs(UnmanagedType.IDispatch)] object pid, [In] int hwnd, [In] int swClass, out int plCookie);
            void RegisterPending([In] int lThreadId, [In] ref object pvarloc, [In] ref object pvarlocRoot, [In] int swClass, out int plCookie);
            void Revoke([In] int lCookie);
            void OnNavigate([In] int lCookie, [In] ref object pvarloc);
            void OnActivated([In] int lCookie, [In, MarshalAs(UnmanagedType.VariantBool)] bool fActive);
            [return: MarshalAs(UnmanagedType.IDispatch)]
            object FindWindowSW([In] ref object pvarloc, [In] ref object pvarlocRoot, [In] int swClass, out int pHWND, [In] int swfwOptions);
            void OnCreated([In] int lCookie, [In, MarshalAs(UnmanagedType.IUnknown)] object punk);
            void ProcessAttachDetach([In, MarshalAs(UnmanagedType.VariantBool)] bool fAttach);
        }

        [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IServiceProviderCom
        {
            [PreserveSig]
            int QueryService(ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppvObject);
        }

        [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellBrowser
        {
            [PreserveSig]
            int GetWindow(out IntPtr phwnd);
            [PreserveSig]
            int ContextSensitiveHelp(bool fEnterMode);
        }

        private static string GetWndClass(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            var sb = new StringBuilder(128);
            GetClassName(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        /// <summary>
        /// Ultra-fast (<0.1ms) check safe to call directly from WH_KEYBOARD_LL!
        /// Returns true ONLY when Explorer or Desktop file list is focused (never when renaming/searching/typing).
        /// </summary>
        public static bool IsFileListFocused(out IntPtr fgHwnd, out IntPtr focusHwnd, out bool isDesktop)
        {
            fgHwnd = GetForegroundWindow();
            focusHwnd = IntPtr.Zero;
            isDesktop = false;
            if (fgHwnd == IntPtr.Zero) return false;

            string fgClass = GetWndClass(fgHwnd);
            bool isExplorer = fgClass == "CabinetWClass" || fgClass == "ExploreWClass";
            isDesktop = fgClass == "Progman" || fgClass == "WorkerW";
            if (!isExplorer && !isDesktop) return false;

            if (isDesktop)
            {
                // Make sure this WorkerW actually hosts the Desktop SHELLDLL_DefView
                if (fgClass == "WorkerW" && FindWindowEx(fgHwnd, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero)
                    return false;
            }

            uint pid;
            uint tid = GetWindowThreadProcessId(fgHwnd, out pid);
            var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf(typeof(GUITHREADINFO)) };
            if (!GetGUIThreadInfo(tid, ref gti)) return false;

            focusHwnd = gti.hwndFocus;
            if (focusHwnd == IntPtr.Zero)
                return isDesktop;

            string focusClass = GetWndClass(focusHwnd);
            // Explicitly allow ONLY the Explorer/Desktop file list controls (blocks Edit, Search, Address bar, TreeView, etc.)
            return focusClass == "DirectUIHWND"
                || focusClass == "SysListView32"
                || focusClass == "SHELLDLL_DefView"
                || focusClass == "ShellTabWindowClass";
        }

        public static bool IsExplorerOrDesktopWindow(IntPtr hwnd, out bool isDesktop)
        {
            isDesktop = false;
            if (hwnd == IntPtr.Zero) return false;
            string cls = GetWndClass(hwnd);
            if (cls == "CabinetWClass" || cls == "ExploreWClass") return true;
            if (cls == "Progman" || cls == "WorkerW")
            {
                if (cls == "WorkerW" && FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero)
                    return false;
                isDesktop = true;
                return true;
            }
            return false;
        }

        private static IntPtr FindActiveExplorerTab(IntPtr explorerHwnd, IntPtr focusHwnd)
        {
            IntPtr tab = IntPtr.Zero;
            IntPtr firstVisible = IntPtr.Zero;
            while (true)
            {
                tab = FindWindowEx(explorerHwnd, tab, "ShellTabWindowClass", null);
                if (tab == IntPtr.Zero) break;
                if (focusHwnd != IntPtr.Zero && (tab == focusHwnd || IsChild(tab, focusHwnd)))
                    return tab;
                if (firstVisible == IntPtr.Zero && IsWindowVisible(tab))
                    firstVisible = tab;
            }
            return firstVisible;
        }

        private static IntPtr TryGetShellBrowserHwnd(object shellWin)
        {
            try
            {
                var sp = shellWin as IServiceProviderCom;
                if (sp == null) return IntPtr.Zero;
                Guid sid = SID_STopLevelBrowser;
                Guid iid = IID_IShellBrowser;
                object browserObj;
                if (sp.QueryService(ref sid, ref iid, out browserObj) == 0 && browserObj != null)
                {
                    try
                    {
                        var sb = browserObj as IShellBrowser;
                        IntPtr hwnd;
                        if (sb != null && sb.GetWindow(out hwnd) == 0)
                            return hwnd;
                    }
                    finally
                    {
                        try { Marshal.ReleaseComObject(browserObj); } catch { }
                    }
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        private static string ExtractSelectedPathFromDispatch(object webBrowser)
        {
            if (webBrowser == null) return null;
            object doc = null;
            object selItems = null;
            try
            {
                doc = webBrowser.GetType().InvokeMember("Document", BindingFlags.GetProperty, null, webBrowser, null);
                if (doc == null) return null;

                selItems = doc.GetType().InvokeMember("SelectedItems", BindingFlags.InvokeMethod, null, doc, null);
                if (selItems == null) return null;

                int count = Convert.ToInt32(selItems.GetType().InvokeMember("Count", BindingFlags.GetProperty, null, selItems, null));
                if (count <= 0) return null;

                // Prefer FocusedItem if present and selected, else Item(0)
                if (count > 1)
                {
                    object focused = null;
                    try
                    {
                        focused = doc.GetType().InvokeMember("FocusedItem", BindingFlags.GetProperty, null, doc, null);
                        if (focused != null)
                        {
                            var fp = Convert.ToString(focused.GetType().InvokeMember("Path", BindingFlags.GetProperty, null, focused, null));
                            if (!string.IsNullOrWhiteSpace(fp) && File.Exists(fp))
                                return fp;
                        }
                    }
                    catch { }
                    finally
                    {
                        if (focused != null) try { Marshal.ReleaseComObject(focused); } catch { }
                    }
                }

                object first = null;
                try
                {
                    first = selItems.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, selItems, new object[] { 0 });
                    if (first != null)
                    {
                        var path = Convert.ToString(first.GetType().InvokeMember("Path", BindingFlags.GetProperty, null, first, null));
                        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                            return path;
                    }
                }
                finally
                {
                    if (first != null) try { Marshal.ReleaseComObject(first); } catch { }
                }
            }
            catch { }
            finally
            {
                if (selItems != null) try { Marshal.ReleaseComObject(selItems); } catch { }
                if (doc != null) try { Marshal.ReleaseComObject(doc); } catch { }
            }
            return null;
        }

        /// <summary>
        /// Must be called on an STA thread (UI thread). Resolves selected file in Windows 10/11 Explorer (active tab) or Desktop.
        /// </summary>
        public static string TryGetSelectedFile(IntPtr fgHwnd, IntPtr focusHwnd, bool isDesktop)
        {
            object shellWindowsObj = null;
            try
            {
                var t = Type.GetTypeFromCLSID(CLSID_ShellWindows);
                if (t == null) return null;
                shellWindowsObj = Activator.CreateInstance(t);
                var shellWindows = shellWindowsObj as IShellWindows;
                if (shellWindows == null) return null;

                if (isDesktop)
                {
                    object empty1 = null;
                    object empty2 = null;
                    int deskHwnd;
                    object deskDisp = shellWindows.FindWindowSW(ref empty1, ref empty2, SWC_DESKTOP, out deskHwnd, SWFO_NEEDDISPATCH);
                    if (deskDisp != null)
                    {
                        try { return ExtractSelectedPathFromDispatch(deskDisp); }
                        finally { try { Marshal.ReleaseComObject(deskDisp); } catch { } }
                    }
                    return null;
                }

                IntPtr activeTab = FindActiveExplorerTab(fgHwnd, focusHwnd);
                int total = shellWindows.Count;
                string fallbackPath = null;

                for (int i = 0; i < total; i++)
                {
                    object win = null;
                    try
                    {
                        win = shellWindows.Item(i);
                        if (win == null) continue;
                        long hwndVal = Convert.ToInt64(win.GetType().InvokeMember("HWND", BindingFlags.GetProperty, null, win, null));
                        if (new IntPtr(hwndVal) != fgHwnd) continue;

                        if (activeTab != IntPtr.Zero)
                        {
                            IntPtr tabHwnd = TryGetShellBrowserHwnd(win);
                            if (tabHwnd != IntPtr.Zero && tabHwnd != activeTab)
                                continue;
                            if (tabHwnd == activeTab)
                                return ExtractSelectedPathFromDispatch(win);
                        }

                        if (fallbackPath == null)
                            fallbackPath = ExtractSelectedPathFromDispatch(win);
                    }
                    catch { }
                    finally
                    {
                        if (win != null) try { Marshal.ReleaseComObject(win); } catch { }
                    }
                }
                return fallbackPath;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (shellWindowsObj != null) try { Marshal.ReleaseComObject(shellWindowsObj); } catch { }
            }
        }
    }

    /// <summary>
    /// Per-pixel alpha layered HUD window drawn with GDI+ directly over libmpv's full-bleed video surface.
    /// Zero flicker, zero WebView2 overhead, native rounded monochrome controls & real-time audio FFT visualizer.
    /// </summary>
    internal sealed class QuickLookHudForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int ULW_ALPHA = 0x02;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTCLIENT = 1;
        private const int HTLEFT = 10;
        private const int HTRIGHT = 11;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOM = 15;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int cx, cy; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(
            IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

        // Persistent zero-allocation DIBSection surface (eliminates 4MB Bitmap/GetHbitmap allocs every 16ms frame!)
        private IntPtr _memDc = IntPtr.Zero;
        private IntPtr _hDib = IntPtr.Zero;
        private IntPtr _oldBmp = IntPtr.Zero;
        private IntPtr _dibBits = IntPtr.Zero;
        private Bitmap _surfaceBmp = null;
        private int _surfW = 0, _surfH = 0;

        public QuickLookHudForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = false;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        private void ReleaseSurface()
        {
            if (_surfaceBmp != null) { try { _surfaceBmp.Dispose(); } catch { } _surfaceBmp = null; }
            if (_memDc != IntPtr.Zero && _oldBmp != IntPtr.Zero) { SelectObject(_memDc, _oldBmp); _oldBmp = IntPtr.Zero; }
            if (_hDib != IntPtr.Zero) { DeleteObject(_hDib); _hDib = IntPtr.Zero; }
            if (_memDc != IntPtr.Zero) { DeleteDC(_memDc); _memDc = IntPtr.Zero; }
            _dibBits = IntPtr.Zero;
            _surfW = 0; _surfH = 0;
        }

        private bool EnsureSurface(IntPtr screenDc, int w, int h)
        {
            if (w <= _surfW && h <= _surfH && _surfaceBmp != null && _memDc != IntPtr.Zero && _hDib != IntPtr.Zero)
                return true;
            // The compositor takes the active rectangle only. Reuse spare DIB capacity.
            if (w > 32768 || h > 32768 || (long)w * h > 50000000) return false;
            int capacityW = Math.Max(_surfW, (w + 255) & ~255);
            int capacityH = Math.Max(_surfH, (h + 127) & ~127);
            if ((long)capacityW * capacityH <= 50000000) { w = capacityW; h = capacityH; }
            ReleaseSurface();
            _memDc = CreateCompatibleDC(screenDc);
            if (_memDc == IntPtr.Zero) return false;

            var bih = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = w,
                biHeight = -h, // top-down 32bpp PBGRA matching Bitmap stride directly!
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            _hDib = CreateDIBSection(screenDc, ref bih, 0, out _dibBits, IntPtr.Zero, 0);
            if (_hDib == IntPtr.Zero || _dibBits == IntPtr.Zero)
            {
                ReleaseSurface();
                return false;
            }
            _oldBmp = SelectObject(_memDc, _hDib);
            _surfaceBmp = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, _dibBits);
            _surfaceBmp.SetResolution(96, 96);
            _surfW = w; _surfH = h;
            return true;
        }

        public void TrimSurface()
        {
            if ((long)_surfW * _surfH > 2048 * 1080) ReleaseSurface();
        }

        public void RenderAndPresent(int w, int h, int screenX, int screenY, Action<Graphics> paint)
        {
            if (IsDisposed || !IsHandleCreated || w < 1 || h < 1 || paint == null) return;
            IntPtr screenDc = GetDC(IntPtr.Zero);
            try
            {
                if (!EnsureSurface(screenDc, w, h)) return;
                using (var g = Graphics.FromImage(_surfaceBmp))
                {
                    g.SetClip(new Rectangle(0, 0, w, h));
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    paint(g);
                }
                var sz = new SIZE { cx = w, cy = h };
                var src = new POINT { X = 0, Y = 0 };
                var dst = new POINT { X = screenX, Y = screenY };
                var blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = AC_SRC_ALPHA
                };
                UpdateLayeredWindow(Handle, screenDc, ref dst, ref sz, _memDc, ref src, 0, ref blend, ULW_ALPHA);
            }
            catch { }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        protected override void Dispose(bool disposing)
        {
            ReleaseSurface();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Instant QuickLook floating preview window: pure WinForms + libmpv + per-pixel alpha monochrome HUD.
    /// Zero WebView2 overhead, auto-fits video aspect ratio, compact FFT card for audio, instant dismiss on Space/Esc.
    /// </summary>
    internal sealed class QuickLookPreviewForm : Form, IMessageFilter
    {
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWCP_ROUND = 2;
        private const int WM_ERASEBKGND = 0x0014;
        private const int WM_WINDOWPOSCHANGED = 0x0047;
        private const int WM_ENTERSIZEMOVE = 0x0231;
        private const int WM_EXITSIZEMOVE = 0x0232;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int HTCAPTION = 2;
        private const int HTCLIENT = 1;
        private const int HTLEFT = 10;
        private const int HTRIGHT = 11;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOM = 15;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;
        private const int SW_SHOW = 5;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref Point lpPoint);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        public int LastDismissTick { get; private set; }

        private static void ForceForeground(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                IntPtr fg = GetForegroundWindow();
                uint pid;
                uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out pid) : 0;
                uint curTid = GetCurrentThreadId();
                bool attached = false;
                if (fgTid != 0 && fgTid != curTid)
                    attached = AttachThreadInput(curTid, fgTid, true);
                try
                {
                    BringWindowToTop(hwnd);
                    SetForegroundWindow(hwnd);
                }
                finally
                {
                    if (attached) AttachThreadInput(curTid, fgTid, false);
                }
            }
            catch
            {
                try { SetForegroundWindow(hwnd); } catch { }
            }
        }

        private sealed class NoFlickerPanel : Panel
        {
            public NoFlickerPanel()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
                BackColor = Color.FromArgb(0x14, 0x14, 0x14);
            }
            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.Style |= 0x02000000;
                    return cp;
                }
            }
            protected override void OnPaint(PaintEventArgs e) { }
        }

        private readonly string _appDir;
        private readonly string _exePath;
        private PlayerSettings _settings;
        private readonly MpvEngine _mpv = new MpvEngine();
        private readonly AudioSpectrumEngine _spectrum = new AudioSpectrumEngine();
        private bool _mpvReady = false;
        private bool _spectrumActive = false;
        private volatile bool _closing = false;

        private readonly NoFlickerPanel _videoPanel;
        private QuickLookHudForm _hud;

        private IntPtr _sourceExplorerHwnd = IntPtr.Zero;
        private bool _sourceIsDesktop = false;
        private string _currentPath = "";
        private readonly List<string> _folderMedia = new List<string>();
        private int _folderIndex = -1;
        private bool _isAudioMode = false;
        private bool _isPhotoMode = false;
        private Bitmap _photoBmp = null;
        private Bitmap _photoFastBmp = null; // Pre-downscaled <=1600px mipmap for locked 60 FPS zoom on 25MP+ photos!
        private string _photoBmpPath = "";
        private bool _photoAnimating = false;
        private readonly Stopwatch _animSw = Stopwatch.StartNew();
        private long _lastAnimTicks = 0;
        private bool _settingsSaveDirty = false;
        private int _settingsSaveAtTick = 0;
        private Bitmap _videoHoldBmp = null;
        private bool _waitingVideoFirstFrame = false;
        private int _videoRevealAtTick = 0;
        private int _videoHoldDeadlineTick = 0;
        private int _loadGen = 0;
        private int _prefetchGen = 0;
        private readonly object _photoCacheLock = new object();
        private readonly Dictionary<string, Bitmap> _photoCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _photoCacheOrder = new LinkedList<string>();
        private const int MaxPhotoCache = 4;
        private int _photoRotate = 0;
        private bool _photoFlipH = false, _photoFlipV = false;
        private double _photoZoom = 1.0; // relative to fit-to-window (1.0 = fit)
        private double _tgtPhotoZoom = 1.0;
        private bool _photoActualSize = false;
        private float _photoPanX = 0f, _photoPanY = 0f;
        private float _tgtPhotoPanX = 0f, _tgtPhotoPanY = 0f;
        private bool _sizedForCurrent = false;
        private int _lastVideoW = 0, _lastVideoH = 0;
        private bool _userResizedFlag = false;
        private bool _resizeActive;
        private Size _presentedSize;
        private long _lastFrameTicks;
        private Bitmap _stillFrame;
        private string _photoStatus = "";
        private bool _previewPending;
        private bool _manualFrameDuringLoad;
        private static readonly MpvStateSnapshot PhotoSnapshot = new MpvStateSnapshot();

        // HUD animation & interaction state
        private float _hudAlpha = 1.0f;
        private int _lastActivityTick = 0;
        private Point _hoverPt = new Point(-100, -100);
        private string _hoverBtn = "";
        private bool _draggingSeek = false;
        private bool _draggingVol = false;
        private bool _panningVideo = false;
        private bool _movingWindow = false;
        private Point _dragStartScreen = Point.Empty;
        private Point _winStartPos = Point.Empty;
        private Point _lastPanPt = Point.Empty;
        private bool _didDrag = false;
        private double _hoverSeekSec = -1;
        private int _hoverSeekX = 0;
        private string _osdText = "";
        private int _osdUntilTick = 0;

        // Real-time audio FFT state (28 bands)
        private readonly float[] _tgtBands = new float[32];
        private readonly float[] _dispBands = new float[32];
        private float _tgtRms = 0f, _dispRms = 0f;
        private int _lastSpecTick = 0;

        // Interactive HUD hit rects (recomputed on paint)
        private Rectangle _rcTopBar, _rcBottomBar, _rcSeekTrack, _rcSeekHit, _rcVolTrack, _rcVolHit;
        private Rectangle _rcBtnClose, _rcBtnOpen, _rcBtnPlay, _rcBtnPrev, _rcBtnNext, _rcBtnMute, _rcBtnSpeed, _rcBtnRot, _rcBtnZoom, _rcBtnActual, _rcBtnDel;

        private readonly Timer _renderTimer = new Timer { Interval = 33 };
        private readonly Timer _explorerPollTimer = new Timer { Interval = 260 };
        private int _lastRenderHash = 0;
        private bool _forceRepaint = true;

        private readonly Font _fontTitle = new Font("Segoe UI Semibold", 9.5f);
        private readonly Font _fontAudioTitle = new Font("Segoe UI Semibold", 11.5f);
        private readonly Font _fontSub = new Font("Segoe UI", 8.5f);
        private readonly Font _fontMono = new Font("Consolas", 8.5f);
        private readonly Font _fontMonoBold = new Font("Consolas", 8.5f, FontStyle.Bold);
        private readonly Font _fontOsd = new Font("Segoe UI Semibold", 10f);

        public bool IsPreviewVisible { get { return !IsDisposed && Visible; } }

        public QuickLookPreviewForm(string appDir)
        {
            _appDir = appDir;
            _exePath = Path.Combine(appDir, "YaytsePlayer.exe");
            _settings = SettingsStore.Load();

            Text = "ЯйцеПлеер — Быстрый просмотр";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(0x14, 0x14, 0x14);
            Size = new Size(760, 440);
            MinimumSize = new Size(380, 200);
            KeyPreview = true;

            var icoPath = Path.Combine(_appDir, "assets", "icon.ico");
            if (File.Exists(icoPath)) { try { Icon = new Icon(icoPath); } catch { } }

            _videoPanel = new NoFlickerPanel { Dock = DockStyle.Fill };
            Controls.Add(_videoPanel);

            _spectrum.SpectrumReady += OnSpectrumReady;
            _renderTimer.Tick += delegate { RenderTick(); };
            _explorerPollTimer.Tick += delegate { PollExplorerSelection(); };

            Application.AddMessageFilter(this);
        }

        public void ReloadSettings()
        {
            _settings = SettingsStore.Load();
            if (_mpvReady)
            {
                _mpv.SetPitchCorrection(_settings.pitchCorrection);
                _mpv.SetHwDec(_settings.hwdec);
            }
            _forceRepaint = true;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= 0x02000000; // WS_CLIPCHILDREN
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW (clean QuickLook popup, not cluttering Alt-Tab/Taskbar)
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyDwmWindowStyle();
        }

        private void ApplyDwmWindowStyle()
        {
            try
            {
                int round = DWMWCP_ROUND;
                DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
                int borderColor = 0x002E2E2E; // COLORREF BGR #2E2E2E subtle crisp dark border on Win11
                DwmSetWindowAttribute(Handle, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            }
            catch { }
        }

        private void EnsurePlaybackEngine()
        {
            if (!_mpvReady)
            {
                _mpv.StateChanged += delegate { _forceRepaint = true; };
                _mpv.FileLoaded += OnMpvFileLoaded;
                _mpv.VideoReconfig += OnMpvVideoReconfig;
                _mpv.PlaybackRestart += OnMpvPlaybackRestart;
                _mpv.EndFile += OnMpvEndFile;
                _mpv.Initialize(_videoPanel.Handle, _settings);
                _mpv.SetProperty("background-color", "#141414");
                _mpv.SetProperty("osd-level", "0"); // We draw our own crisp monochrome HUD/OSD!
                _mpvReady = true;
            }
        }

        private void EnsureInitialized()
        {
            if (!IsHandleCreated) CreateHandle();
            if (_hud == null || _hud.IsDisposed)
            {
                _hud = new QuickLookHudForm { Owner = this, TopMost = true };
                var forceHudHandle = _hud.Handle;
                _hud.MouseMove += Hud_MouseMove;
                _hud.MouseDown += Hud_MouseDown;
                _hud.MouseUp += Hud_MouseUp;
                _hud.MouseDoubleClick += Hud_MouseDoubleClick;
                _hud.MouseLeave += Hud_MouseLeave;
                _hud.MouseWheel += Hud_MouseWheel;
                _hud.FormClosing += delegate(object s, FormClosingEventArgs ev)
                {
                    if (!_closing && ev.CloseReason == CloseReason.UserClosing)
                    {
                        ev.Cancel = true;
                        DismissPreview(true);
                    }
                };
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_closing && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                DismissPreview(true);
                return;
            }
            base.OnFormClosing(e);
        }

        private int CalcResizeHitTest(int x, int y)
        {
            if (_isAudioMode) return HTCLIENT;
            const int g = 7;
            bool left = x < g, right = x >= ClientSize.Width - g;
            bool top = y < g, bottom = y >= ClientSize.Height - g;
            if (top && left) return HTTOPLEFT;
            if (top && right) return HTTOPRIGHT;
            if (bottom && left) return HTBOTTOMLEFT;
            if (bottom && right) return HTBOTTOMRIGHT;
            if (left) return HTLEFT;
            if (right) return HTRIGHT;
            if (top) return HTTOP;
            if (bottom) return HTBOTTOM;
            return HTCLIENT;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_ERASEBKGND)
            {
                m.Result = (IntPtr)1;
                return;
            }
            if (m.Msg == WM_ENTERSIZEMOVE && _userResizedFlag && !_isAudioMode)
            {
                _resizeActive = true;
                if (_previewPending) _manualFrameDuringLoad = true;
                _renderTimer.Interval = 10;
            }
            base.WndProc(ref m);
            if (_closing || !Visible) return;
            if (m.Msg == WM_EXITSIZEMOVE && (_resizeActive || _userResizedFlag))
            {
                _resizeActive = _userResizedFlag = false;
                if (!_isAudioMode && Width >= 380 && Height >= 220)
                {
                    _settings.quickLookW = Width;
                    _settings.quickLookH = Height;
                    ScheduleSettingsSave();
                }
                // Restore the final high quality frame even if the last WM_SIZE was coalesced.
                _forceRepaint = true;
                RenderTick();
                return;
            }
            if (m.Msg == WM_WINDOWPOSCHANGED && _hud != null && !_hud.IsDisposed)
            {
                if (ClientSize == _presentedSize)
                {
                    // Moving a layered window doesn't require resampling its contents.
                    if (_hud.Location != Location) _hud.Location = Location;
                    return;
                }
                _forceRepaint = true;
                if (_userResizedFlag) _resizeActive = true;
                if (_resizeActive && (_animSw.ElapsedTicks - _lastFrameTicks) * 1000 >= Stopwatch.Frequency * 12)
                    RenderTick();
            }
        }

        public void ShowPreview(string filePath, IntPtr sourceExplorerHwnd, bool sourceIsDesktop)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
            EnsureInitialized();

            _sourceExplorerHwnd = sourceExplorerHwnd;
            _sourceIsDesktop = sourceIsDesktop;
            _settings = SettingsStore.Load();

            BuildFolderSiblingList(filePath);
            _hudAlpha = 1.0f;
            _lastActivityTick = Environment.TickCount;
            LoadPreviewFile(filePath, true);
            if (_previewPending) SyncHudGeometry(true);

            if (!Visible)
            {
                Show();
                ShowWindow(Handle, SW_SHOW);
            }
            if (_hud != null && !_hud.IsDisposed && !_hud.Visible)
            {
                _hud.Show(this);
            }

            TopMost = true;
            if (_hud != null && !_hud.IsDisposed) _hud.TopMost = true;
            ForceForeground(_hud != null && _hud.IsHandleCreated ? _hud.Handle : Handle);

            _forceRepaint = true;
            _renderTimer.Start();
            if (_sourceExplorerHwnd != IntPtr.Zero) _explorerPollTimer.Start();
            else _explorerPollTimer.Stop();
        }

        private void BuildFolderSiblingList(string filePath)
        {
            _folderMedia.Clear();
            _folderIndex = -1;
            try
            {
                string dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    var items = Directory.GetFiles(dir)
                        .Where(QuickLookControl.IsSupportedMedia)
                        .OrderBy(f => f, NaturalStringComparer.Instance)
                        .ToList();
                    _folderMedia.AddRange(items);
                    _folderIndex = _folderMedia.FindIndex(f => string.Equals(f, filePath, StringComparison.OrdinalIgnoreCase));
                }
            }
            catch { }
            if (_folderIndex < 0)
            {
                _folderMedia.Clear();
                _folderMedia.Add(filePath);
                _folderIndex = 0;
            }
        }

        private void DiscardStillFrame()
        {
            if (_stillFrame == null) return;
            _stillFrame.Dispose();
            _stillFrame = null;
        }

        private void DisposeFastPhotoBitmap()
        {
            DiscardStillFrame();
            if (_photoFastBmp != null)
            {
                try { _photoFastBmp.Dispose(); } catch { }
                _photoFastBmp = null;
            }
        }

        private static Bitmap MakeFastPhoto(Bitmap src)
        {
            const int MaxMip = 1600;
            if (src == null || (src.Width <= MaxMip && src.Height <= MaxMip)) return null;
            Bitmap mip = null;
            try
            {
                double scale = (double)MaxMip / Math.Max(src.Width, src.Height);
                int mw = Math.Max(1, (int)Math.Round(src.Width * scale));
                int mh = Math.Max(1, (int)Math.Round(src.Height * scale));
                mip = new Bitmap(mw, mh, PixelFormat.Format32bppPArgb);
                mip.SetResolution(96, 96);
                using (var g = Graphics.FromImage(mip))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                    g.DrawImage(src, 0, 0, mw, mh);
                }
                return mip;
            }
            catch { if (mip != null) mip.Dispose(); return null; }
        }

        private void ScheduleSettingsSave()
        {
            _settingsSaveDirty = true;
            _settingsSaveAtTick = Environment.TickCount + 450;
        }

        private void FlushSettingsSave(bool asyncWrite)
        {
            if (!_settingsSaveDirty) return;
            _settingsSaveDirty = false;
            var snapshot = _settings;
            Action save = delegate
            {
                // A long-lived preview must not overwrite newer player settings and key bindings.
                var latest = SettingsStore.Load();
                latest.quickLookW = snapshot.quickLookW;
                latest.quickLookH = snapshot.quickLookH;
                latest.quickLookZoom = snapshot.quickLookZoom;
                latest.volume = snapshot.volume;
                SettingsStore.Save(latest);
            };
            if (asyncWrite) ThreadPool.QueueUserWorkItem(delegate { save(); });
            else save();
        }

        private void DisposePhotoBitmap()
        {
            DisposeFastPhotoBitmap();
            if (_photoBmp != null)
            {
                try { _photoBmp.Dispose(); } catch { }
                _photoBmp = null;
            }
            _photoBmpPath = "";
        }

        private void DisposeHoldBitmap()
        {
            if (_videoHoldBmp != null)
            {
                try { _videoHoldBmp.Dispose(); } catch { }
                _videoHoldBmp = null;
            }
        }

        private void StorePhotoInCache(string path, Bitmap bmp)
        {
            if (string.IsNullOrEmpty(path) || bmp == null || DocumentPreview.Handles(path))
            {
                if (bmp != null) try { bmp.Dispose(); } catch { }
                return;
            }
            lock (_photoCacheLock)
            {
                Bitmap existing;
                if (_photoCache.TryGetValue(path, out existing))
                {
                    if (!ReferenceEquals(existing, bmp))
                        try { bmp.Dispose(); } catch { }
                    return;
                }
                _photoCache[path] = bmp;
                _photoCacheOrder.AddLast(path);
                while (_photoCacheOrder.Count > MaxPhotoCache ||
                       _photoCache.Values.Sum(b => (long)b.Width * b.Height * 4) > 160L * 1024 * 1024)
                {
                    var oldest = _photoCacheOrder.First.Value;
                    _photoCacheOrder.RemoveFirst();
                    Bitmap evict;
                    if (_photoCache.TryGetValue(oldest, out evict))
                    {
                        _photoCache.Remove(oldest);
                        try { evict.Dispose(); } catch { }
                    }
                }
            }
        }

        private Bitmap TryTakePhotoFromCache(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            lock (_photoCacheLock)
            {
                Bitmap bmp;
                if (_photoCache.TryGetValue(path, out bmp))
                {
                    _photoCache.Remove(path);
                    var node = _photoCacheOrder.Find(path);
                    if (node != null) _photoCacheOrder.Remove(node);
                    return bmp;
                }
                return null;
            }
        }

        private bool HasPhotoInCache(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            lock (_photoCacheLock) return _photoCache.ContainsKey(path);
        }

        private void RemovePhotoFromCache(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            lock (_photoCacheLock)
            {
                Bitmap bmp;
                if (_photoCache.TryGetValue(path, out bmp))
                {
                    _photoCache.Remove(path);
                    var node = _photoCacheOrder.Find(path);
                    if (node != null) _photoCacheOrder.Remove(node);
                    try { bmp.Dispose(); } catch { }
                }
            }
        }

        private void ClearPhotoCache()
        {
            lock (_photoCacheLock)
            {
                foreach (var kv in _photoCache)
                    try { kv.Value.Dispose(); } catch { }
                _photoCache.Clear();
                _photoCacheOrder.Clear();
            }
        }

        private void PrefetchNeighborPhotos()
        {
            if (_folderMedia.Count <= 1 || _folderIndex < 0) return;
            var targets = new List<string>();
            int[] offsets = { 1, -1, 2 };
            foreach (int off in offsets)
            {
                int idx = (_folderIndex + off + _folderMedia.Count) % _folderMedia.Count;
                if (idx == _folderIndex) continue;
                string p = _folderMedia[idx];
                if (string.IsNullOrEmpty(p) || string.Equals(p, _photoBmpPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!QuickLookControl.IsImageExt(p) || !PhotoTools.IsNativePhotoDecodable(p)) continue;
                // Don't decode large layered documents or RAW files just because they are nearby.
                if (DocumentPreview.Handles(p) || HasPhotoInCache(p)) continue;
                if (!targets.Contains(p)) targets.Add(p);
            }
            if (targets.Count == 0) return;

            int pGen = Interlocked.Increment(ref _prefetchGen);
            ThreadPool.QueueUserWorkItem(delegate
            {
                foreach (var p in targets)
                {
                    if (pGen != _prefetchGen || _closing) return;
                    if (HasPhotoInCache(p)) continue;
                    try
                    {
                        var fi = new FileInfo(p);
                        if (!fi.Exists || fi.Length > 36L * 1024 * 1024) continue;
                        bool isAnim;
                        var bmp = PhotoTools.LoadBitmapUnlocked(p, out isAnim);
                        if (bmp != null)
                        {
                            if (isAnim || pGen != _prefetchGen || _closing)
                                bmp.Dispose();
                            else
                                StorePhotoInCache(p, bmp);
                        }
                    }
                    catch { }
                }
            });
        }

        private void ShowPhotoBitmapAtomic(string filePath, Bitmap bmp, bool repositionOnActiveScreen, Bitmap mip = null)
        {
            _currentPath = filePath;
            _sizedForCurrent = false;
            _lastVideoW = 0;
            _lastVideoH = 0;
            _photoRotate = 0;
            _photoFlipH = false;
            _photoFlipV = false;
            _photoPanX = _tgtPhotoPanX = 0f;
            _photoPanY = _tgtPhotoPanY = 0f;
            _photoActualSize = false;
            _photoZoom = Math.Pow(2.0, _settings.quickLookZoom);
            if (_photoZoom < 0.25 || _photoZoom > 16.0) _photoZoom = 1.0;
            _tgtPhotoZoom = _photoZoom;

            // Keep previous photo in fast cache so pressing Back is 0.5ms instant!
            var prevBmp = _photoBmp;
            var prevPath = _photoBmpPath;
            _photoBmp = bmp;
            _photoBmpPath = filePath;
            DisposeFastPhotoBitmap();
            _photoFastBmp = mip ?? MakeFastPhoto(bmp);
            _photoStatus = "";
            _previewPending = false;
            _photoAnimating = false;
            _lastAnimTicks = 0;
            _isPhotoMode = true;
            _isAudioMode = false;
            _waitingVideoFirstFrame = false;
            _videoRevealAtTick = 0;
            DisposeHoldBitmap();
            StopSpectrum();

            if (!_resizeActive && !_manualFrameDuringLoad)
            {
                FitWindowToVideo(bmp.Width, bmp.Height);
                if (repositionOnActiveScreen) SizeAndCenter(Width, Height, true);
            }
            _hudAlpha = 1.0f;
            _lastActivityTick = Environment.TickCount;
            _forceRepaint = true;
            SyncHudGeometry(true);

            _videoPanel.Visible = false;
            if (_mpvReady && !_mpv.IsIdle) { try { _mpv.Stop(); } catch { } }

            if (prevBmp != null && !ReferenceEquals(prevBmp, bmp))
            {
                if (!string.IsNullOrEmpty(prevPath) && !string.Equals(prevPath, filePath, StringComparison.OrdinalIgnoreCase))
                    StorePhotoInCache(prevPath, prevBmp);
                else
                    try { prevBmp.Dispose(); } catch { }
            }
            PrefetchNeighborPhotos();
        }

        private void StartMpvPreview(string filePath, bool repositionOnActiveScreen, bool isAudio)
        {
            // Still images need only the native HUD. Start libmpv when a video, animation or audio file is chosen.
            EnsurePlaybackEngine();
            _currentPath = filePath;
            _sizedForCurrent = false;
            _lastVideoW = 0;
            _lastVideoH = 0;

            if (isAudio)
            {
                _isAudioMode = true;
                _isPhotoMode = false;
                _waitingVideoFirstFrame = false;
                _videoRevealAtTick = 0;
                DisposeHoldBitmap();
                if (_photoBmp != null)
                {
                    DisposeFastPhotoBitmap();
                    StorePhotoInCache(_photoBmpPath, _photoBmp);
                    _photoBmp = null;
                    _photoBmpPath = "";
                }
                SizeAndCenter(464, 224, repositionOnActiveScreen);
                _hudAlpha = 1.0f;
                _lastActivityTick = Environment.TickCount;
                _forceRepaint = true;
                SyncHudGeometry(true);

                _videoPanel.Visible = false;
                _mpv.SetVolume(_settings.volume, false);
                _mpv.SetSpeed(1.0, false);
                _mpv.ResetTransform(false);
                _mpv.LoadFile(filePath, 0);
                StartSpectrum();
                return;
            }

            // Capture opaque hold-frame BEFORE revealing _videoPanel / calling LoadFile -> ZERO black flash!
            if (_videoHoldBmp == null)
            {
                if (_isPhotoMode && _photoBmp != null)
                {
                    DisposeFastPhotoBitmap();
                    _videoHoldBmp = _photoBmp;
                    _photoBmp = null;
                    _photoBmpPath = "";
                }
                else if (!_isAudioMode && Visible && _mpvReady && _mpv.CachedHasVideo)
                {
                    _videoHoldBmp = _mpv.CaptureCurrentFrameBitmap();
                }
                else if (!Visible)
                {
                    _videoHoldBmp = PhotoTools.TryGetShellBitmap(filePath, 640);
                }
            }
            else if (_photoBmp != null)
            {
                StorePhotoInCache(_photoBmpPath, _photoBmp);
                _photoBmp = null;
                _photoBmpPath = "";
            }

            _isAudioMode = false;
            _isPhotoMode = false;
            _waitingVideoFirstFrame = (_videoHoldBmp != null);
            _videoRevealAtTick = 0;
            _videoHoldDeadlineTick = Environment.TickCount + 1200;
            if (_waitingVideoFirstFrame && _renderTimer.Interval != 16)
                _renderTimer.Interval = 16;

            StopSpectrum();
            int initW = _settings.quickLookW >= 380 ? _settings.quickLookW : 780;
            int initH = _settings.quickLookH >= 220 ? _settings.quickLookH : 460;
            if (!Visible || Size.Height < 260)
                SizeAndCenter(initW, initH, repositionOnActiveScreen);

            // Paint _hud opaquely with _videoHoldBmp FIRST so _videoPanel is hidden underneath until frame 1!
            _hudAlpha = 1.0f;
            _lastActivityTick = Environment.TickCount;
            _forceRepaint = true;
            SyncHudGeometry(true);

            _videoPanel.Visible = true;
            _mpv.SetVolume(_settings.volume, false);
            _mpv.SetSpeed(1.0, false);
            _mpv.LoadFile(filePath, 0);
            if (Math.Abs(_settings.quickLookZoom) > 0.01)
                _mpv.SetZoom(_settings.quickLookZoom, false);
            PrefetchNeighborPhotos();
        }

        private void LoadPreviewFile(string filePath, bool repositionOnActiveScreen)
        {
            int gen = Interlocked.Increment(ref _loadGen);
            Interlocked.Increment(ref _prefetchGen);
            _previewPending = false;
            _manualFrameDuringLoad = false;
            _photoStatus = "";
            if (!QuickLookControl.IsImageExt(filePath) || !PhotoTools.IsNativePhotoDecodable(filePath))
            {
                StartMpvPreview(filePath, repositionOnActiveScreen, QuickLookControl.IsAudioOnlyExt(filePath));
                return;
            }

            var cached = TryTakePhotoFromCache(filePath);
            if (cached != null)
            {
                ShowPhotoBitmapAtomic(filePath, cached, repositionOnActiveScreen);
                return;
            }

            bool document = DocumentPreview.Handles(filePath);
            _currentPath = filePath;
            _previewPending = true;
            if (!_isPhotoMode || !Visible)
            {
                _isPhotoMode = true;
                _isAudioMode = false;
                _waitingVideoFirstFrame = false;
                StopSpectrum();
                DisposeHoldBitmap();
                if (_mpvReady && !_mpv.IsIdle) _mpv.Stop();
                _videoPanel.Visible = false;
                if (!Visible || Height < 260)
                    SizeAndCenter(_settings.quickLookW >= 380 ? _settings.quickLookW : 780,
                                  _settings.quickLookH >= 220 ? _settings.quickLookH : 460, repositionOnActiveScreen);
            }
            _photoStatus = SettingsStore.Tr(_settings.lang, "Загрузка…", "Завантаження…", "Loading…");
            _forceRepaint = true;
            // Decode, including cold opens, outside the UI thread. The newest selection wins.
            Func<bool> stale = delegate { return gen != Volatile.Read(ref _loadGen) || _closing; };
            ThreadPool.QueueUserWorkItem(delegate
            {
                if (stale()) return;
                bool animated;
                var bitmap = PhotoTools.LoadBitmapUnlocked(filePath, out animated, stale);
                if (stale()) { if (bitmap != null) bitmap.Dispose(); return; }
                Bitmap mip = bitmap != null && !animated ? MakeFastPhoto(bitmap) : null;
                Action disposeResult = delegate
                {
                    if (bitmap != null) bitmap.Dispose();
                    if (mip != null) mip.Dispose();
                };
                if (stale()) { disposeResult(); return; }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (stale() || IsDisposed || !Visible) { disposeResult(); return; }
                        _previewPending = false;
                        _photoStatus = "";
                        if (bitmap != null && !animated)
                        {
                            ShowPhotoBitmapAtomic(filePath, bitmap, repositionOnActiveScreen, mip);
                            return;
                        }
                        disposeResult();
                        if (!document) { StartMpvPreview(filePath, repositionOnActiveScreen, false); return; }
                        DisposePhotoBitmap();
                        _photoStatus = SettingsStore.Tr(_settings.lang, "Предпросмотр недоступен", "Попередній перегляд недоступний", "Preview unavailable");
                        _forceRepaint = true;
                        RenderTick();
                    });
                }
                catch { disposeResult(); }
            });
        }

        private void SizeAndCenter(int w, int h, bool recenter)
        {
            var screen = Screen.FromPoint(Cursor.Position);
            if (_sourceExplorerHwnd != IntPtr.Zero && IsWindow(_sourceExplorerHwnd))
            {
                try { screen = Screen.FromHandle(_sourceExplorerHwnd); } catch { }
            }
            var wa = screen.WorkingArea;
            int maxW = (int)(wa.Width * 0.92);
            int maxH = (int)(wa.Height * 0.92);
            w = Math.Max(MinimumSize.Width, Math.Min(maxW, w));
            h = Math.Max(MinimumSize.Height, Math.Min(maxH, h));

            int x, y;
            if (recenter || !Visible)
            {
                x = wa.Left + (wa.Width - w) / 2;
                y = wa.Top + (wa.Height - h) / 2;
            }
            else
            {
                int cx = Left + Width / 2;
                int cy = Top + Height / 2;
                x = Math.Max(wa.Left + 12, Math.Min(wa.Right - w - 12, cx - w / 2));
                y = Math.Max(wa.Top + 12, Math.Min(wa.Bottom - h - 12, cy - h / 2));
            }
            Bounds = new Rectangle(x, y, w, h);
        }

        private void FitWindowToVideo(int vw, int vh)
        {
            if (vw <= 0 || vh <= 0 || _isAudioMode) return;
            if (_sizedForCurrent && vw == _lastVideoW && vh == _lastVideoH) return;
            _sizedForCurrent = true;
            _lastVideoW = vw;
            _lastVideoH = vh;

            var screen = Screen.FromControl(this);
            var wa = screen.WorkingArea;
            double aspect = (double)vw / vh;
            double tw, th;

            if (_settings.quickLookW >= 380 && _settings.quickLookH >= 220)
            {
                // Keep the user's preferred QuickLook window scale across files while matching the new aspect ratio!
                double maxW = wa.Width * 0.90;
                double maxH = wa.Height * 0.90;
                double targetArea = (double)_settings.quickLookW * _settings.quickLookH;
                tw = Math.Sqrt(targetArea * aspect);
                th = tw / aspect;
                if (tw > maxW) { tw = maxW; th = tw / aspect; }
                if (th > maxH) { th = maxH; tw = th * aspect; }
                if (tw < 380) { tw = 380; th = Math.Min(maxH, tw / aspect); }
                if (th < 220) { th = 220; tw = Math.Min(maxW, th * aspect); }
            }
            else
            {
                double maxW = wa.Width * 0.72;
                double maxH = wa.Height * 0.78;
                tw = Math.Min(Math.Max(vw, 560), maxW);
                th = tw / aspect;
                if (th > maxH) { th = maxH; tw = th * aspect; }
                if (tw < 420) { tw = 420; th = Math.Min(maxH, tw / aspect); }
                if (th < 260) { th = 260; tw = Math.Min(maxW, th * aspect); }
            }
            SizeAndCenter((int)Math.Round(tw), (int)Math.Round(th), false);
        }

        public void DismissPreview(bool restoreExplorerFocus)
        {
            if (!Visible) return;
            Interlocked.Increment(ref _loadGen);
            Interlocked.Increment(ref _prefetchGen);
            _renderTimer.Stop();
            _explorerPollTimer.Stop();
            StopSpectrum();
            _draggingSeek = false;
            _draggingVol = false;
            _panningVideo = false;
            _movingWindow = false;
            _waitingVideoFirstFrame = false;
            _videoRevealAtTick = 0;

            // Immediately release the file handle in libmpv so user can rename/move/delete file in Explorer!
            if (_mpvReady)
            {
                try { _mpv.Stop(); } catch { }
            }
            DisposeHoldBitmap();
            DisposePhotoBitmap();
            ClearPhotoCache();
            FlushSettingsSave(false);
            _isPhotoMode = false;

            if (_hud != null && !_hud.IsDisposed)
            {
                _hud.Hide();
                _hud.TrimSurface();
            }
            _resizeActive = _userResizedFlag = _previewPending = false;
            _photoStatus = "";
            Hide();

            if (restoreExplorerFocus && _sourceExplorerHwnd != IntPtr.Zero && IsWindow(_sourceExplorerHwnd))
            {
                try { ForceForeground(_sourceExplorerHwnd); } catch { }
            }
            LastDismissTick = Environment.TickCount;
            _currentPath = "";
        }

        public void OpenInFullPlayer()
        {
            if (string.IsNullOrEmpty(_currentPath) || !File.Exists(_currentPath)) return;
            string file = _currentPath;
            double pos = (!_isPhotoMode && _mpvReady && !_mpv.IsIdle) ? _mpv.TimePos : 0;
            DismissPreview(false);

            try
            {
                var argList = new List<string>();
                if (pos > 1.5)
                    argList.Add("--seek=" + pos.ToString("0.##", CultureInfo.InvariantCulture));
                argList.Add("\"" + file + "\"");

                Process.Start(new ProcessStartInfo(_exePath, string.Join(" ", argList))
                {
                    WorkingDirectory = _appDir,
                    UseShellExecute = false
                });
            }
            catch { }
        }

        private void DeleteCurrentPreviewFile()
        {
            if (string.IsNullOrEmpty(_currentPath) || !File.Exists(_currentPath)) return;
            if (_previewPending || DocumentPreview.Handles(_currentPath)) return;
            string victim = _currentPath;
            int oldIdx = _folderIndex;
            RemovePhotoFromCache(victim);
            DisposePhotoBitmap();
            DisposeHoldBitmap();
            if (_mpvReady && !_mpv.IsIdle) { try { _mpv.Stop(); } catch { } }
            if (PhotoTools.MoveToRecycleBin(victim))
            {
                if (oldIdx >= 0 && oldIdx < _folderMedia.Count) _folderMedia.RemoveAt(oldIdx);
                if (_folderMedia.Count == 0)
                {
                    DismissPreview(true);
                    return;
                }
                _folderIndex = Math.Min(oldIdx, _folderMedia.Count - 1);
                LoadPreviewFile(_folderMedia[_folderIndex], false);
                ShowOsd(SettingsStore.Tr(_settings.lang, "Удалено в корзину", "Видалено до кошика", "Moved to Recycle Bin"));
            }
        }

        private void ResetQuickLookZoom(bool showOsd)
        {
            _settings.quickLookZoom = 0.0;
            ScheduleSettingsSave();
            if (_isPhotoMode)
            {
                _photoActualSize = false;
                _tgtPhotoZoom = 1.0;
                _tgtPhotoPanX = 0f;
                _tgtPhotoPanY = 0f;
                _lastAnimTicks = _animSw.ElapsedTicks;
                if (_renderTimer.Interval != 10) _renderTimer.Interval = 10;
                if (showOsd) ShowOsd(SettingsStore.Tr(_settings.lang, "По размеру окна", "За розміром вікна", "Fit to window"));
            }
            else if (_mpvReady)
            {
                _mpv.ResetZoom(false);
                if (showOsd) ShowOsd("Зум: 100%");
            }
            _forceRepaint = true;
        }

        private void TogglePhotoActualSize()
        {
            if (!_isPhotoMode || _photoBmp == null) return;
            _photoActualSize = !_photoActualSize;
            _photoPanX = _tgtPhotoPanX = 0f;
            _photoPanY = _tgtPhotoPanY = 0f;
            if (!_photoActualSize)
            {
                _photoZoom = _tgtPhotoZoom = 1.0;
                ShowOsd(SettingsStore.Tr(_settings.lang, "По размеру окна", "За розміром вікна", "Fit to window"));
            }
            else
            {
                ShowOsd(SettingsStore.Tr(_settings.lang, "Фактический размер (1:1)", "Фактичний розмір (1:1)", "Actual size (1:1)"));
            }
            _forceRepaint = true;
        }

        private double GetEffectivePhotoScale()
        {
            if (_photoBmp == null || ClientSize.Width < 2 || ClientSize.Height < 2) return 1.0;
            bool swapped = (_photoRotate % 180) != 0;
            double iw = swapped ? _photoBmp.Height : _photoBmp.Width;
            double ih = swapped ? _photoBmp.Width : _photoBmp.Height;
            double fit = Math.Min(ClientSize.Width / iw, ClientSize.Height / ih);
            return _photoActualSize ? 1.0 : fit * _photoZoom;
        }

        private void StepFolderFile(int delta)
        {
            if (_folderMedia.Count <= 1) return;
            int next = (_folderIndex + delta + _folderMedia.Count) % _folderMedia.Count;
            if (next == _folderIndex) return;
            _folderIndex = next;
            if (File.Exists(_folderMedia[_folderIndex]))
                LoadPreviewFile(_folderMedia[_folderIndex], false);
        }

        private void PollExplorerSelection()
        {
            if (!Visible || _closing || _sourceExplorerHwnd == IntPtr.Zero) return;
            try
            {
                IntPtr fg = GetForegroundWindow();
                // Only auto-switch when user actively interacts with Explorer/Desktop while preview is open
                if (fg != _sourceExplorerHwnd) return;
                bool isDesk;
                if (!ExplorerSelection.IsExplorerOrDesktopWindow(fg, out isDesk)) return;

                var path = ExplorerSelection.TryGetSelectedFile(fg, IntPtr.Zero, isDesk);
                if (!string.IsNullOrEmpty(path)
                    && !string.Equals(path, _currentPath, StringComparison.OrdinalIgnoreCase)
                    && QuickLookControl.IsSupportedMedia(path))
                {
                    BuildFolderSiblingList(path);
                    LoadPreviewFile(path, false);
                }
            }
            catch { }
        }

        private void StartSpectrum()
        {
            if (_spectrumActive) return;
            _spectrumActive = true;
            try { _spectrum.Start(); } catch { }
        }

        private void StopSpectrum()
        {
            if (!_spectrumActive) return;
            _spectrumActive = false;
            try { _spectrum.Stop(); } catch { }
        }

        private void OnSpectrumReady(int[] bands, int rms)
        {
            if (!_spectrumActive || IsDisposed) return;
            try
            {
                int n = Math.Min(32, bands.Length);
                for (int i = 0; i < n; i++) _tgtBands[i] = Math.Max(0f, Math.Min(1f, bands[i] / 100f));
                _tgtRms = Math.Max(0f, Math.Min(1f, rms / 100f));
                _lastSpecTick = Environment.TickCount;
            }
            catch { }
        }

        private void OnMpvFileLoaded()
        {
            if (IsDisposed || !Visible) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (IsDisposed || !Visible || _isPhotoMode) return;
                    var snap = _mpv.GetSnapshot();
                    if (!snap.hasVideo && snap.hasAudio && !_isAudioMode)
                    {
                        _isAudioMode = true;
                        _waitingVideoFirstFrame = false;
                        _videoRevealAtTick = 0;
                        DisposeHoldBitmap();
                        SizeAndCenter(464, 224, false);
                        SyncHudGeometry(true);
                        _videoPanel.Visible = false;
                        StartSpectrum();
                    }
                    else if (snap.hasVideo)
                    {
                        if (_isAudioMode)
                        {
                            _isAudioMode = false;
                            StopSpectrum();
                            _videoPanel.Visible = true;
                        }
                        if (snap.videoWidth > 0 && snap.videoHeight > 0)
                            FitWindowToVideo(snap.videoWidth, snap.videoHeight);
                    }
                    _forceRepaint = true;
                });
            }
            catch { }
        }

        private void OnMpvVideoReconfig()
        {
            if (IsDisposed || !Visible) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (IsDisposed || !Visible || _isPhotoMode) return;
                    var snap = _mpv.GetSnapshot();
                    if (snap.hasVideo && snap.videoWidth > 0 && snap.videoHeight > 0)
                    {
                        FitWindowToVideo(snap.videoWidth, snap.videoHeight);
                        if (_waitingVideoFirstFrame && _videoRevealAtTick != 0)
                            _videoRevealAtTick = Environment.TickCount + 40;
                    }
                    _forceRepaint = true;
                });
            }
            catch { }
        }

        private void OnMpvPlaybackRestart()
        {
            if (IsDisposed || !Visible) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (IsDisposed || !Visible || _isPhotoMode) return;
                    if (_waitingVideoFirstFrame)
                    {
                        // Give D3D11 1-2 present intervals (~40ms) to finish swapping frame 1 at target window size
                        _videoRevealAtTick = Environment.TickCount + 40;
                        if (_renderTimer.Interval != 16) _renderTimer.Interval = 16;
                    }
                });
            }
            catch { }
        }

        private void OnMpvEndFile(int reason)
        {
            // Loop cleanly in QuickLook so short clips/GIFs keep looping smoothly!
            if (IsDisposed || !Visible || reason != 0) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (IsDisposed || !Visible || _isPhotoMode || !_mpvReady) return;
                    if (!_isAudioMode && !_settings.repeatVideo) return;
                    _mpv.SeekAbsolute(0);
                    _mpv.SetPaused(false);
                });
            }
            catch { }
        }

        private void ShowOsd(string text)
        {
            _osdText = text;
            _osdUntilTick = Environment.TickCount + 1300;
            _forceRepaint = true;
        }

        private void WakeHud()
        {
            _lastActivityTick = Environment.TickCount;
            if (_hudAlpha < 0.99f)
            {
                _hudAlpha = 1.0f;
                _forceRepaint = true;
            }
        }

        // ============== Keyboard Handling inside QuickLook ==============

        public bool PreFilterMessage(ref Message m)
        {
            if (!Visible || _closing) return false;
            if (m.Msg != WM_KEYDOWN && m.Msg != WM_SYSKEYDOWN) return false;

            bool isOurs = m.HWnd == Handle || IsChild(Handle, m.HWnd);
            if (!isOurs && _hud != null && _hud.IsHandleCreated)
                isOurs = m.HWnd == _hud.Handle || IsChild(_hud.Handle, m.HWnd);
            if (!isOurs) return false;

            Keys key = (Keys)(int)m.WParam & Keys.KeyCode;
            Keys mods = ModifierKeys;
            bool shift = (mods & Keys.Shift) != 0;

            switch (key)
            {
                case Keys.Space:
                case Keys.Escape:
                    DismissPreview(true);
                    return true;
                case Keys.Enter:
                    OpenInFullPlayer();
                    return true;
                case Keys.K:
                case Keys.P:
                    if (_mpvReady && !_mpv.IsIdle) { _mpv.TogglePause(); WakeHud(); _forceRepaint = true; }
                    return true;
                case Keys.Left:
                    if (_isPhotoMode) { StepFolderFile(-1); return true; }
                    if (_mpvReady && !_mpv.IsIdle)
                    {
                        if (shift) { _mpv.FrameStep(false); ShowOsd("−1 кадр"); }
                        else { _mpv.SeekRelative(-5); WakeHud(); }
                        _forceRepaint = true;
                    }
                    return true;
                case Keys.Right:
                    if (_isPhotoMode) { StepFolderFile(1); return true; }
                    if (_mpvReady && !_mpv.IsIdle)
                    {
                        if (shift) { _mpv.FrameStep(true); ShowOsd("+1 кадр"); }
                        else { _mpv.SeekRelative(5); WakeHud(); }
                        _forceRepaint = true;
                    }
                    return true;
                case Keys.Up:
                    if (_mpvReady)
                    {
                        _mpv.SetVolume(_mpv.CurrentVolume + 5, false);
                        _settings.volume = _mpv.CurrentVolume;
                        ShowOsd("Громкость: " + Math.Round(_mpv.CurrentVolume) + "%");
                        WakeHud();
                    }
                    return true;
                case Keys.Down:
                    if (_mpvReady)
                    {
                        _mpv.SetVolume(_mpv.CurrentVolume - 5, false);
                        _settings.volume = _mpv.CurrentVolume;
                        ShowOsd("Громкость: " + Math.Round(_mpv.CurrentVolume) + "%");
                        WakeHud();
                    }
                    return true;
                case Keys.M:
                    if (_mpvReady)
                    {
                        _mpv.ToggleMute();
                        ShowOsd(_mpv.IsMuted ? "Звук выкл." : "Звук вкл.");
                        WakeHud();
                    }
                    return true;
                case Keys.Z:
                    if (_mpvReady)
                    {
                        var sp = _mpv.AdjustSpeed(-_settings.speedStep);
                        ShowOsd("Скорость: " + FormatSpeed(sp));
                        WakeHud();
                    }
                    return true;
                case Keys.C:
                    if (_mpvReady)
                    {
                        var sp = _mpv.AdjustSpeed(_settings.speedStep);
                        ShowOsd("Скорость: " + FormatSpeed(sp));
                        WakeHud();
                    }
                    return true;
                case Keys.X:
                    if (_mpvReady)
                    {
                        _mpv.SetSpeed(1.0, false);
                        ShowOsd("Скорость: 1,0×");
                        WakeHud();
                    }
                    return true;
                case Keys.R:
                    if (_isPhotoMode)
                    {
                        _photoRotate = ((_photoRotate + (shift ? -90 : 90)) % 360 + 360) % 360;
                        ShowOsd("Поворот: " + _photoRotate + "°");
                        WakeHud();
                    }
                    else if (_mpvReady && !_isAudioMode)
                    {
                        _mpv.RotateBy(shift ? -90 : 90);
                        ShowOsd("Поворот: " + _mpv.Rotation + "°");
                        WakeHud();
                    }
                    return true;
                case Keys.H:
                    if (_isPhotoMode)
                    {
                        _photoFlipH = !_photoFlipH;
                        ShowOsd(_photoFlipH ? "Отражено по гориз." : "Отражение сброшено");
                        WakeHud();
                    }
                    else if (_mpvReady && !_isAudioMode)
                    {
                        _mpv.ToggleFlipH();
                        ShowOsd(_mpv.FlipH ? "Отражено по гориз." : "Отражение сброшено");
                        WakeHud();
                    }
                    return true;
                case Keys.V:
                    if (_isPhotoMode)
                    {
                        _photoFlipV = !_photoFlipV;
                        ShowOsd(_photoFlipV ? "Отражено по верт." : "Отражение сброшено");
                        WakeHud();
                    }
                    else if (_mpvReady && !_isAudioMode)
                    {
                        _mpv.ToggleFlipV();
                        ShowOsd(_mpv.FlipV ? "Отражено по верт." : "Отражение сброшено");
                        WakeHud();
                    }
                    return true;
                case Keys.D1:
                    if (_isPhotoMode) { TogglePhotoActualSize(); WakeHud(); return true; }
                    return false;
                case Keys.D0:
                    if (!_isAudioMode) { ResetQuickLookZoom(true); WakeHud(); return true; }
                    return true;
                case Keys.Delete:
                    if (_isPhotoMode) { DeleteCurrentPreviewFile(); return true; }
                    return false;
                case Keys.PageUp:
                    StepFolderFile(-1);
                    return true;
                case Keys.PageDown:
                    StepFolderFile(1);
                    return true;
            }
            return false;
        }

        // ============== Mouse Interaction on HUD ==============

        private string HitButton(Point pt)
        {
            if (_rcBtnClose.Contains(pt)) return "close";
            if (_rcBtnOpen.Contains(pt)) return "open";
            if (!_rcBtnPlay.IsEmpty && _rcBtnPlay.Contains(pt)) return "play";
            if (!_rcBtnPrev.IsEmpty && _rcBtnPrev.Contains(pt)) return "prev";
            if (!_rcBtnNext.IsEmpty && _rcBtnNext.Contains(pt)) return "next";
            if (!_rcBtnMute.IsEmpty && _rcBtnMute.Contains(pt)) return "mute";
            if (!_rcBtnSpeed.IsEmpty && _rcBtnSpeed.Contains(pt)) return "speed";
            if (!_rcBtnRot.IsEmpty && _rcBtnRot.Contains(pt)) return "rot";
            if (!_rcBtnZoom.IsEmpty && _rcBtnZoom.Contains(pt)) return "zoomReset";
            if (!_rcBtnActual.IsEmpty && _rcBtnActual.Contains(pt)) return "actual";
            if (!_rcBtnDel.IsEmpty && _rcBtnDel.Contains(pt)) return "del";
            return "";
        }

        private void Hud_MouseMove(object sender, MouseEventArgs e)
        {
            WakeHud();
            _hoverPt = e.Location;

            if (_movingWindow)
            {
                if (_previewPending) _manualFrameDuringLoad = true;
                var cur = Cursor.Position;
                if (Math.Abs(cur.X - _dragStartScreen.X) > 3 || Math.Abs(cur.Y - _dragStartScreen.Y) > 3)
                    _didDrag = true;
                Location = new Point(_winStartPos.X + (cur.X - _dragStartScreen.X), _winStartPos.Y + (cur.Y - _dragStartScreen.Y));
                return;
            }
            if (_panningVideo)
            {
                int dx = e.X - _lastPanPt.X;
                int dy = e.Y - _lastPanPt.Y;
                if (Math.Abs(dx) > 2 || Math.Abs(dy) > 2) _didDrag = true;
                _lastPanPt = e.Location;
                if (_isPhotoMode)
                {
                    _photoPanX += dx;
                    _photoPanY += dy;
                    _tgtPhotoPanX = _photoPanX;
                    _tgtPhotoPanY = _photoPanY;
                    if (_renderTimer.Interval != 10) _renderTimer.Interval = 10;
                    _forceRepaint = true;
                }
                else if (_mpvReady)
                {
                    double scale = Math.Pow(2.0, _mpv.CurrentZoom);
                    double normX = dx / Math.Max(1.0, ClientSize.Width * scale);
                    double normY = dy / Math.Max(1.0, ClientSize.Height * scale);
                    _mpv.AdjustPan(normX, normY);
                }
                return;
            }
            if (_draggingSeek && _mpvReady && _rcSeekTrack.Width > 4)
            {
                SeekFromX(e.X);
                return;
            }
            if (_draggingVol && _mpvReady && _rcVolTrack.Width > 4)
            {
                VolumeFromX(e.X);
                return;
            }

            string hb = HitButton(e.Location);
            bool onSeek = _rcSeekHit.Contains(e.Location);
            bool onVol = _rcVolHit.Contains(e.Location);
            if (onSeek && _mpvReady && _mpv.Duration > 0 && _rcSeekTrack.Width > 4)
            {
                double frac = Math.Max(0, Math.Min(1, (double)(e.X - _rcSeekTrack.X) / _rcSeekTrack.Width));
                _hoverSeekSec = frac * _mpv.Duration;
                _hoverSeekX = Math.Max(_rcSeekTrack.X, Math.Min(_rcSeekTrack.Right, e.X));
                _forceRepaint = true;
            }
            else if (_hoverSeekSec >= 0)
            {
                _hoverSeekSec = -1;
                _forceRepaint = true;
            }

            if (hb != _hoverBtn)
            {
                _hoverBtn = hb;
                _forceRepaint = true;
            }

            if (_hud != null && !_hud.IsDisposed)
            {
                int ht = CalcResizeHitTest(e.X, e.Y);
                if (ht == HTLEFT || ht == HTRIGHT) _hud.Cursor = Cursors.SizeWE;
                else if (ht == HTTOP || ht == HTBOTTOM) _hud.Cursor = Cursors.SizeNS;
                else if (ht == HTTOPLEFT || ht == HTBOTTOMRIGHT) _hud.Cursor = Cursors.SizeNWSE;
                else if (ht == HTTOPRIGHT || ht == HTBOTTOMLEFT) _hud.Cursor = Cursors.SizeNESW;
                else _hud.Cursor = (!string.IsNullOrEmpty(hb) || onSeek || onVol) ? Cursors.Hand : Cursors.Default;
            }
        }

        private void Hud_MouseDown(object sender, MouseEventArgs e)
        {
            WakeHud();
            if (e.Button == MouseButtons.Middle && !_isAudioMode)
            {
                ResetQuickLookZoom(true);
                return;
            }
            if (e.Button != MouseButtons.Left) return;

            int ht = CalcResizeHitTest(e.X, e.Y);
            if (ht != HTCLIENT)
            {
                _userResizedFlag = true;
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)ht, IntPtr.Zero);
                return;
            }

            _didDrag = false;

            if (!_isPhotoMode && _rcSeekHit.Contains(e.Location) && _mpvReady && _mpv.Duration > 0)
            {
                _draggingSeek = true;
                SeekFromX(e.Location.X);
                return;
            }
            if (!_isPhotoMode && _rcVolHit.Contains(e.Location) && _mpvReady)
            {
                _draggingVol = true;
                VolumeFromX(e.Location.X);
                return;
            }

            string hb = HitButton(e.Location);
            if (!string.IsNullOrEmpty(hb))
            {
                ExecuteHudButton(hb);
                return;
            }

            bool zoomed = _isPhotoMode ? (_photoActualSize || Math.Abs(_photoZoom - 1.0) > 0.02) : (_mpvReady && Math.Abs(_mpv.CurrentZoom) > 0.01);
            if (!_isAudioMode && zoomed && !_rcTopBar.Contains(e.Location) && !_rcBottomBar.Contains(e.Location))
            {
                _panningVideo = true;
                _lastPanPt = e.Location;
            }
            else if (!_rcBottomBar.Contains(e.Location))
            {
                _movingWindow = true;
                _dragStartScreen = Cursor.Position;
                _winStartPos = Location;
            }
        }

        private void Hud_MouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            bool wasDrag = _didDrag;
            bool wasMove = _movingWindow;
            bool wasPan = _panningVideo;
            _draggingSeek = false;
            _draggingVol = false;
            _movingWindow = false;
            _panningVideo = false;
            _didDrag = false;
            if (wasPan && _isPhotoMode) _forceRepaint = true; // Render crisp final HighQualityBicubic frame after pan!

            // Simple click on video or audio disc toggles play/pause!
            if (!_isPhotoMode && !wasDrag && (wasMove || wasPan) && !_rcTopBar.Contains(e.Location) && !_rcBottomBar.Contains(e.Location))
            {
                if (_mpvReady && !_mpv.IsIdle)
                {
                    _mpv.TogglePause();
                    _forceRepaint = true;
                }
            }
        }

        private void Hud_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (!_rcTopBar.Contains(e.Location) && !_rcBottomBar.Contains(e.Location))
            {
                OpenInFullPlayer();
            }
        }

        private void Hud_MouseLeave(object sender, EventArgs e)
        {
            _hoverBtn = "";
            _hoverPt = new Point(-100, -100);
            if (!_draggingSeek && !_draggingVol && !_isPhotoMode)
                _lastActivityTick = unchecked(Environment.TickCount - 3000);
            _hoverSeekSec = -1;
            _forceRepaint = true;
        }

        private void Hud_MouseWheel(object sender, MouseEventArgs e)
        {
            WakeHud();
            if (_isPhotoMode)
            {
                if (_photoActualSize)
                {
                    double curEff = GetEffectivePhotoScale();
                    bool swapped = (_photoRotate % 180) != 0;
                    double fit = _photoBmp != null ? Math.Min((double)ClientSize.Width / (swapped ? _photoBmp.Height : _photoBmp.Width), (double)ClientSize.Height / (swapped ? _photoBmp.Width : _photoBmp.Height)) : 1.0;
                    _photoZoom = _tgtPhotoZoom = fit > 0 ? curEff / fit : 1.0;
                    _photoActualSize = false;
                }
                double oldZ = Math.Max(1e-5, _tgtPhotoZoom);
                double factor = Math.Pow(1.0018, Math.Max(-240, Math.Min(240, e.Delta)));
                double nextZ = Math.Max(0.25, Math.Min(16.0, oldZ * factor));
                if (Math.Abs(nextZ - 1.0) < 0.045)
                {
                    nextZ = 1.0;
                    _tgtPhotoPanX = 0f;
                    _tgtPhotoPanY = 0f;
                }
                else
                {
                    // Anchor zoom smoothly around cursor position with zero drift!
                    float cx = e.X - ClientSize.Width * 0.5f;
                    float cy = e.Y - ClientSize.Height * 0.5f;
                    float ratio = (float)(nextZ / oldZ);
                    _tgtPhotoPanX = cx - (cx - _tgtPhotoPanX) * ratio;
                    _tgtPhotoPanY = cy - (cy - _tgtPhotoPanY) * ratio;
                }
                _tgtPhotoZoom = nextZ;
                if (!_photoAnimating) _lastAnimTicks = _animSw.ElapsedTicks;
                _photoAnimating = true;
                if (_renderTimer.Interval != 10) _renderTimer.Interval = 10;

                _settings.quickLookZoom = Math.Round(Math.Log(_tgtPhotoZoom, 2.0), 3);
                ScheduleSettingsSave();
                bool swp = (_photoRotate % 180) != 0;
                double fitS = _photoBmp != null ? Math.Min((double)ClientSize.Width / (swp ? _photoBmp.Height : _photoBmp.Width), (double)ClientSize.Height / (swp ? _photoBmp.Width : _photoBmp.Height)) : 1.0;
                ShowOsd("Зум: " + Math.Round(fitS * _tgtPhotoZoom * 100) + "%");
                _forceRepaint = true;
                return;
            }
            if (!_mpvReady) return;
            if (_isAudioMode || _rcBottomBar.Contains(e.Location))
            {
                _mpv.SetVolume(_mpv.CurrentVolume + (e.Delta > 0 ? 5 : -5), false);
                _settings.volume = _mpv.CurrentVolume;
                ScheduleSettingsSave();
                ShowOsd("Громкость: " + Math.Round(_mpv.CurrentVolume) + "%");
            }
            else
            {
                double delta = (Math.Max(-240, Math.Min(240, e.Delta)) / 120.0) * 0.16;
                double nz = _mpv.AdjustZoom(delta);
                _settings.quickLookZoom = Math.Round(nz, 3);
                ScheduleSettingsSave();
                int pct = (int)Math.Round(Math.Pow(2.0, nz) * 100);
                ShowOsd("Зум: " + pct + "%");
            }
        }

        private void SeekFromX(int x)
        {
            if (!_mpvReady || _mpv.Duration <= 0 || _rcSeekTrack.Width <= 4) return;
            double frac = Math.Max(0, Math.Min(1, (double)(x - _rcSeekTrack.X) / _rcSeekTrack.Width));
            double sec = frac * _mpv.Duration;
            _hoverSeekSec = sec;
            _hoverSeekX = Math.Max(_rcSeekTrack.X, Math.Min(_rcSeekTrack.Right, x));
            _mpv.SeekAbsolute(sec);
            _forceRepaint = true;
        }

        private void VolumeFromX(int x)
        {
            if (!_mpvReady || _rcVolTrack.Width <= 4) return;
            double frac = Math.Max(0, Math.Min(1, (double)(x - _rcVolTrack.X) / _rcVolTrack.Width));
            double vol = Math.Round(frac * 150.0);
            if (Math.Abs(vol - 100) <= 4) vol = 100;
            _mpv.SetVolume(vol, false);
            _settings.volume = vol;
            ScheduleSettingsSave();
            _forceRepaint = true;
        }

        private void ExecuteHudButton(string id)
        {
            switch (id)
            {
                case "close":
                    DismissPreview(true);
                    break;
                case "open":
                    OpenInFullPlayer();
                    break;
                case "play":
                    if (_mpvReady && !_mpv.IsIdle) _mpv.TogglePause();
                    break;
                case "prev":
                    StepFolderFile(-1);
                    break;
                case "next":
                    StepFolderFile(1);
                    break;
                case "mute":
                    if (_mpvReady) _mpv.ToggleMute();
                    break;
                case "speed":
                    if (_mpvReady)
                    {
                        double[] presets = { 1.0, 1.5, 2.0, 0.5 };
                        double cur = _mpv.CurrentSpeed;
                        int idx = 0;
                        for (int i = 0; i < presets.Length; i++)
                            if (Math.Abs(cur - presets[i]) < 0.05) { idx = (i + 1) % presets.Length; break; }
                        _mpv.SetSpeed(presets[idx], false);
                        ShowOsd("Скорость: " + FormatSpeed(presets[idx]));
                    }
                    break;
                case "rot":
                    if (_isPhotoMode)
                    {
                        _photoRotate = (_photoRotate + 90) % 360;
                        ShowOsd("Поворот: " + _photoRotate + "°");
                    }
                    else if (_mpvReady && !_isAudioMode)
                    {
                        _mpv.RotateBy(90);
                        ShowOsd("Поворот: " + _mpv.Rotation + "°");
                    }
                    break;
                case "zoomReset":
                    ResetQuickLookZoom(true);
                    break;
                case "actual":
                    TogglePhotoActualSize();
                    break;
                case "del":
                    DeleteCurrentPreviewFile();
                    break;
            }
            _forceRepaint = true;
        }

        // ============== HUD Painting (GDI+ Monochrome Rounded Glass) ==============

        private void RenderTick()
        {
            if (!Visible || _closing || _hud == null || _hud.IsDisposed) return;

            if (_resizeActive && (_animSw.ElapsedTicks - _lastFrameTicks) * 1000 < Stopwatch.Frequency * 10) return;
            int now = Environment.TickCount;
            bool keepHudVisible = _isAudioMode || _draggingSeek || _draggingVol || (!_isPhotoMode && !_settings.autoHideControls)
                || _rcTopBar.Contains(_hoverPt) || (_isPhotoMode && _rcBottomBar.Contains(_hoverPt));

            float targetAlpha = (keepHudVisible || unchecked(now - _lastActivityTick) < 2500) ? 1.0f : 0.0f;
            if (Math.Abs(_hudAlpha - targetAlpha) > 0.01f)
            {
                _hudAlpha += (targetAlpha - _hudAlpha) * 0.28f;
                if (Math.Abs(_hudAlpha - targetAlpha) < 0.02f) _hudAlpha = targetAlpha;
                _forceRepaint = true;
            }

            if (_waitingVideoFirstFrame)
            {
                bool revealNow = (_videoRevealAtTick != 0 && unchecked(now - _videoRevealAtTick) >= 0)
                    || unchecked(now - _videoHoldDeadlineTick) >= 0;
                if (revealNow)
                {
                    _waitingVideoFirstFrame = false;
                    _videoRevealAtTick = 0;
                    DisposeHoldBitmap();
                    _forceRepaint = true;
                }
                else if (_renderTimer.Interval != 16)
                {
                    _renderTimer.Interval = 16;
                }
            }

            if (_settingsSaveDirty && unchecked(now - _settingsSaveAtTick) >= 0)
                FlushSettingsSave(true);

            if (_isPhotoMode)
            {
                bool wasAnimating = _photoAnimating;
                double dz = _tgtPhotoZoom - _photoZoom;
                float dpx = _tgtPhotoPanX - _photoPanX;
                float dpy = _tgtPhotoPanY - _photoPanY;
                bool zMoving = Math.Abs(dz) / Math.Max(1e-4, _tgtPhotoZoom) > 0.0012;
                bool pMoving = Math.Abs(dpx) > 0.25f || Math.Abs(dpy) > 0.25f;

                if (zMoving || pMoving)
                {
                    long nowTicks = _animSw.ElapsedTicks;
                    double dt = _lastAnimTicks > 0 ? Math.Max(0.004, Math.Min(0.05, (nowTicks - _lastAnimTicks) / (double)Stopwatch.Frequency)) : 0.016;
                    _lastAnimTicks = nowTicks;
                    double k = 1.0 - Math.Exp(-20.0 * dt);
                    _photoZoom += dz * k;
                    _photoPanX += (float)(dpx * k);
                    _photoPanY += (float)(dpy * k);
                    _photoAnimating = true;
                    _forceRepaint = true;
                }
                else if (wasAnimating)
                {
                    _photoZoom = _tgtPhotoZoom;
                    _photoPanX = _tgtPhotoPanX;
                    _photoPanY = _tgtPhotoPanY;
                    _photoAnimating = false;
                    _lastAnimTicks = 0;
                    _forceRepaint = true; // Crisp final HighQualityBicubic frame!
                }

                int targetInt = (_resizeActive || _photoAnimating || _panningVideo || _waitingVideoFirstFrame) ? 10 : 33;
                if (_renderTimer.Interval != targetInt) _renderTimer.Interval = targetInt;
            }
            else
            {
                _photoAnimating = false;
                int interval = _resizeActive ? 10 : 33;
                if (!_waitingVideoFirstFrame && _renderTimer.Interval != interval)
                    _renderTimer.Interval = interval;
            }

            if (_isAudioMode)
            {
                bool stale = unchecked(now - _lastSpecTick) > 260 || (_mpvReady && _mpv.IsPaused);
                for (int i = 0; i < 32; i++)
                {
                    float tgt = stale ? 0f : _tgtBands[i];
                    _dispBands[i] += (tgt - _dispBands[i]) * (tgt > _dispBands[i] ? 0.44f : 0.22f);
                }
                float rmsTgt = stale ? 0f : _tgtRms;
                _dispRms += (rmsTgt - _dispRms) * 0.3f;
                _forceRepaint = true;
            }

            bool osdActive = !string.IsNullOrEmpty(_osdText) && unchecked(now - _osdUntilTick) < 0;
            if (!osdActive && !string.IsNullOrEmpty(_osdText))
            {
                _osdText = "";
                _forceRepaint = true;
            }

            if (_isPhotoMode && !_forceRepaint && ClientSize == _presentedSize) return;
            var snap = _isPhotoMode ? PhotoSnapshot : (_mpvReady ? _mpv.GetSnapshot() : new MpvStateSnapshot());
            int hash = ComputeRenderHash(snap, osdActive);
            if (_forceRepaint || hash != _lastRenderHash)
            {
                _lastRenderHash = hash;
                _forceRepaint = false;
                SyncHudGeometry(false, snap, osdActive);
            }
        }

        private int ComputeRenderHash(MpvStateSnapshot s, bool osdActive)
        {
            unchecked
            {
                int h = 17;
                h = h * 31 + ClientSize.Width;
                h = h * 31 + ClientSize.Height;
                h = h * 31 + (int)Math.Round(_hudAlpha * 50);
                h = h * 31 + (s.paused ? 1 : 0);
                h = h * 31 + (int)(s.timePos * 4);
                h = h * 31 + (int)(s.duration * 2);
                h = h * 31 + (int)Math.Round(s.volume);
                h = h * 31 + (s.muted ? 1 : 0);
                h = h * 31 + (int)Math.Round(s.speed * 100);
                h = h * 31 + s.rotate;
                h = h * 31 + (_hoverBtn != null ? _hoverBtn.GetHashCode() : 0);
                h = h * 31 + (_hoverSeekSec >= 0 ? _hoverSeekX : -1);
                h = h * 31 + (osdActive ? _osdText.GetHashCode() : 0);
                h = h * 31 + (_videoHoldBmp != null ? 1 : 0);
                h = h * 31 + (_currentPath != null ? _currentPath.GetHashCode() : 0);
                return h;
            }
        }

        private void SyncHudGeometry(bool forceRepaint, MpvStateSnapshot snap = null, bool osdActive = false)
        {
            if (_hud == null || _hud.IsDisposed || !IsHandleCreated) return;
            int w = Math.Max(1, ClientSize.Width);
            int h = Math.Max(1, ClientSize.Height);
            var pt = Point.Empty;
            ClientToScreen(Handle, ref pt);

            if (snap == null) snap = _isPhotoMode ? PhotoSnapshot : (_mpvReady ? _mpv.GetSnapshot() : new MpvStateSnapshot());
            if (!osdActive && !string.IsNullOrEmpty(_osdText))
                osdActive = unchecked(Environment.TickCount - _osdUntilTick) < 0;

            _presentedSize = new Size(w, h);
            _lastFrameTicks = _animSw.ElapsedTicks;
            _hud.RenderAndPresent(w, h, pt.X, pt.Y, delegate(Graphics g)
            {
                if (_isAudioMode)
                    DrawAudioCard(g, w, h, snap, osdActive);
                else if (_isPhotoMode)
                    DrawPhotoView(g, w, h, osdActive);
                else
                    DrawVideoHud(g, w, h, snap, osdActive);
            });
        }

        private int _stillRotation;
        private bool _stillFlipH, _stillFlipV;
        private double _stillScale;
        private PointF _stillPan;

        private void DrawPhotoPlane(Graphics g, int w, int h, bool interactive)
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            using (var bgBr = new SolidBrush(Color.FromArgb(255, 20, 20, 20)))
                g.FillRectangle(bgBr, 0, 0, w, h);
            g.CompositingMode = CompositingMode.SourceOver;

            if (_photoBmp != null)
            {
                double eff = GetEffectivePhotoScale();
                double mipRatio = _photoFastBmp != null ? ((double)_photoFastBmp.Width / _photoBmp.Width) : 0.0;
                bool useMip = _photoFastBmp != null && eff <= mipRatio * (interactive ? 1.65 : 1.0);
                Bitmap srcBmp = useMip ? _photoFastBmp : _photoBmp;
                double s = useMip ? (eff / mipRatio) : eff;

                var st = g.Save();
                g.InterpolationMode = interactive || eff >= 4.0
                    ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                g.CompositingQuality = interactive ? CompositingQuality.HighSpeed : CompositingQuality.HighQuality;
                g.PixelOffsetMode = interactive ? PixelOffsetMode.HighSpeed : PixelOffsetMode.HighQuality;

                if (_photoRotate == 0 && !_photoFlipH && !_photoFlipV)
                {
                    // Viewport-clipped draw: ONLY resamples visible pixels (up to 400x faster when zoomed into 25MP photos!)
                    double imgL = (w * 0.5 + _photoPanX) - (srcBmp.Width * s * 0.5);
                    double imgT = (h * 0.5 + _photoPanY) - (srcBmp.Height * s * 0.5);
                    double dstL = Math.Max(0.0, imgL);
                    double dstT = Math.Max(0.0, imgT);
                    double dstR = Math.Min((double)w, imgL + srcBmp.Width * s);
                    double dstB = Math.Min((double)h, imgT + srcBmp.Height * s);
                    if (dstR > dstL + 0.5 && dstB > dstT + 0.5)
                    {
                        float srcL = (float)Math.Max(0.0, (dstL - imgL) / s);
                        float srcT = (float)Math.Max(0.0, (dstT - imgT) / s);
                        float srcW = (float)Math.Min(srcBmp.Width - srcL, (dstR - dstL) / s);
                        float srcH = (float)Math.Min(srcBmp.Height - srcT, (dstB - dstT) / s);
                        g.DrawImage(
                            srcBmp,
                            new RectangleF((float)dstL, (float)dstT, (float)(dstR - dstL), (float)(dstB - dstT)),
                            new RectangleF(srcL, srcT, Math.Max(0.5f, srcW), Math.Max(0.5f, srcH)),
                            GraphicsUnit.Pixel);
                    }
                }
                else
                {
                    g.TranslateTransform(w / 2f + _photoPanX, h / 2f + _photoPanY);
                    if (_photoFlipH || _photoFlipV) g.ScaleTransform(_photoFlipH ? -1f : 1f, _photoFlipV ? -1f : 1f);
                    if (_photoRotate != 0) g.RotateTransform(_photoRotate);
                    float dw = (float)(srcBmp.Width * s);
                    float dh = (float)(srcBmp.Height * s);
                    g.DrawImage(srcBmp, -dw / 2f, -dh / 2f, dw, dh);
                }
                g.Restore(st);
            }

        }

        private void DrawPhotoView(Graphics g, int w, int h, bool osdActive)
        {
            bool interactive = _resizeActive || _photoAnimating || _panningVideo;
            double scale = GetEffectivePhotoScale();
            var pan = new PointF(_photoPanX, _photoPanY);
            if (_stillFrame != null && (interactive || _stillFrame.Width != w || _stillFrame.Height != h ||
                _stillRotation != _photoRotate || _stillFlipH != _photoFlipH || _stillFlipV != _photoFlipV ||
                _stillScale != scale || pan != _stillPan)) DiscardStillFrame();

            // Cache just the settled photo without controls. Hovering and fading the HUD
            // should not run a large bicubic downsample for every frame.
            if (!interactive && _photoBmp != null && _stillFrame == null && (long)w * h <= 12000000)
            {
                _stillFrame = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                _stillRotation = _photoRotate;
                _stillFlipH = _photoFlipH;
                _stillFlipV = _photoFlipV;
                _stillScale = scale;
                _stillPan = pan;
                using (var plane = Graphics.FromImage(_stillFrame)) DrawPhotoPlane(plane, w, h, false);
            }
            if (_stillFrame != null)
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImageUnscaled(_stillFrame, 0, 0);
                g.CompositingMode = CompositingMode.SourceOver;
            }
            else DrawPhotoPlane(g, w, h, interactive);
            if (!string.IsNullOrEmpty(_photoStatus))
                DrawOsdPill(g, w, Math.Max(45, h / 2 - 18), _photoStatus);
            _rcSeekTrack = _rcSeekHit = _rcVolTrack = _rcVolHit = Rectangle.Empty;
            _rcBtnPlay = _rcBtnMute = _rcBtnSpeed = Rectangle.Empty;

            int a = (int)Math.Round(_hudAlpha * 255);
            if (a > 4)
            {
                var fakeSnap = new MpvStateSnapshot
                {
                    videoWidth = _photoBmp != null ? _photoBmp.Width : 0,
                    videoHeight = _photoBmp != null ? _photoBmp.Height : 0
                };
                _rcTopBar = new Rectangle(10, 10, w - 20, 34);
                DrawGlassPill(g, _rcTopBar, 12, a);
                DrawTopBarContents(g, _rcTopBar, fakeSnap, a, false);

                int dockH = 42;
                int dockW = Math.Min(w - 20, 370);
                _rcBottomBar = new Rectangle((w - dockW) / 2, h - dockH - 12, dockW, dockH);
                DrawGlassPill(g, _rcBottomBar, 15, a);
                DrawPhotoBottomBar(g, _rcBottomBar, a);
            }
            else
            {
                _rcTopBar = _rcBottomBar = Rectangle.Empty;
                _rcBtnClose = _rcBtnOpen = _rcBtnPrev = _rcBtnNext = _rcBtnRot = _rcBtnZoom = _rcBtnActual = _rcBtnDel = Rectangle.Empty;
            }

            if (osdActive && !string.IsNullOrEmpty(_osdText))
                DrawOsdPill(g, w, 54, _osdText);
        }

        private void DrawPhotoBottomBar(Graphics g, Rectangle bar, int alpha)
        {
            float af = alpha / 255f;
            int btnSz = 26;
            int y = bar.Y + (bar.Height - btnSz) / 2;

            // Left: 1:1 actual size pill + zoom pill
            int lx = bar.X + 10;
            _rcBtnActual = new Rectangle(lx, y + 2, 34, btnSz - 4);
            using (var gp = RoundedRect(_rcBtnActual, 11))
            using (var br = new SolidBrush(_photoActualSize
                ? Color.FromArgb((int)(238 * af), 238, 238, 238)
                : Color.FromArgb((int)((_hoverBtn == "actual" ? 56 : 26) * af), 255, 255, 255)))
                g.FillPath(br, gp);
            using (var tb = new SolidBrush(_photoActualSize ? Color.FromArgb(alpha, 20, 20, 20) : Color.FromArgb((int)(225 * af), 235, 235, 235)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("1:1", _fontMonoBold, tb, _rcBtnActual, sf);

            int zPct = (int)Math.Round(GetEffectivePhotoScale() * 100);
            _rcBtnZoom = new Rectangle(_rcBtnActual.Right + 5, y + 2, 46, btnSz - 4);
            bool zHi = Math.Abs(_photoZoom - 1.0) > 0.03 || _photoActualSize;
            using (var gp = RoundedRect(_rcBtnZoom, 11))
            using (var br = new SolidBrush(Color.FromArgb((int)((_hoverBtn == "zoomReset" ? 56 : (zHi ? 34 : 18)) * af), 255, 255, 255)))
                g.FillPath(br, gp);
            using (var tb = new SolidBrush(Color.FromArgb((int)(220 * af), 230, 230, 230)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(zPct + "%", _fontMono, tb, _rcBtnZoom, sf);

            // Center: Prev / Next
            int midX = bar.X + bar.Width / 2;
            if (_folderMedia.Count > 1)
            {
                _rcBtnPrev = new Rectangle(midX - btnSz - 3, y, btnSz, btnSz);
                _rcBtnNext = new Rectangle(midX + 3, y, btnSz, btnSz);
                DrawIconButton(g, _rcBtnPrev, _hoverBtn == "prev", alpha, delegate(Graphics gg, Rectangle rc, Color fg)
                {
                    using (var p = new Pen(fg, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        int cx = rc.X + rc.Width / 2, cy = rc.Y + rc.Height / 2;
                        gg.DrawLines(p, new[] { new Point(cx + 2, cy - 5), new Point(cx - 3, cy), new Point(cx + 2, cy + 5) });
                    }
                });
                DrawIconButton(g, _rcBtnNext, _hoverBtn == "next", alpha, delegate(Graphics gg, Rectangle rc, Color fg)
                {
                    using (var p = new Pen(fg, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        int cx = rc.X + rc.Width / 2, cy = rc.Y + rc.Height / 2;
                        gg.DrawLines(p, new[] { new Point(cx - 2, cy - 5), new Point(cx + 3, cy), new Point(cx - 2, cy + 5) });
                    }
                });
            }
            else
            {
                _rcBtnPrev = _rcBtnNext = Rectangle.Empty;
            }

            // Right: Rotate + Trash
            bool readOnly = _previewPending || DocumentPreview.Handles(_currentPath);
            _rcBtnDel = readOnly ? Rectangle.Empty : new Rectangle(bar.Right - btnSz - 10, y, btnSz, btnSz);
            _rcBtnRot = new Rectangle(readOnly ? bar.Right - btnSz - 10 : _rcBtnDel.Left - btnSz - 4, y, btnSz, btnSz);
            DrawIconButton(g, _rcBtnRot, _hoverBtn == "rot" || _photoRotate != 0, alpha, delegate(Graphics gg, Rectangle rc, Color fg)
            {
                int cx = rc.X + rc.Width / 2, cy = rc.Y + rc.Height / 2;
                using (var p = new Pen(fg, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    gg.DrawArc(p, cx - 5, cy - 5, 10, 10, -45, 275);
                    gg.DrawLines(p, new[] { new Point(cx + 5, cy - 5), new Point(cx + 5, cy - 1), new Point(cx + 1, cy - 1) });
                }
            });
            if (readOnly) return;
            DrawIconButton(g, _rcBtnDel, _hoverBtn == "del", alpha, delegate(Graphics gg, Rectangle rc, Color fg)
            {
                int cx = rc.X + rc.Width / 2, cy = rc.Y + rc.Height / 2;
                using (var p = new Pen(fg, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    gg.DrawLine(p, cx - 5, cy - 4, cx + 5, cy - 4);
                    gg.DrawLine(p, cx - 2, cy - 6, cx + 2, cy - 6);
                    gg.DrawRectangle(p, cx - 4, cy - 4, 8, 9);
                    gg.DrawLine(p, cx - 1.5f, cy - 1.5f, cx - 1.5f, cy + 2.5f);
                    gg.DrawLine(p, cx + 1.5f, cy - 1.5f, cx + 1.5f, cy + 2.5f);
                }
            });
        }

        private void DrawVideoHud(Graphics g, int w, int h, MpvStateSnapshot s, bool osdActive)
        {
            if (_videoHoldBmp != null)
            {
                // Opaque hold-frame completely covers the black _videoPanel while libmpv decodes frame 1!
                using (var bgBr = new SolidBrush(Color.FromArgb(255, 20, 20, 20)))
                    g.FillRectangle(bgBr, 0, 0, w, h);
                double sc = Math.Min((double)w / Math.Max(1, _videoHoldBmp.Width), (double)h / Math.Max(1, _videoHoldBmp.Height));
                float dw = (float)(_videoHoldBmp.Width * sc);
                float dh = (float)(_videoHoldBmp.Height * sc);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(_videoHoldBmp, (w - dw) / 2f, (h - dh) / 2f, dw, dh);
            }
            else
            {
                // Invisible alpha=1 hit-catcher over video so clicks, drag, wheel zoom & resize edges work seamlessly!
                g.CompositingMode = CompositingMode.SourceCopy;
                using (var hitBr = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
                    g.FillRectangle(hitBr, 0, 0, w, h);
                g.CompositingMode = CompositingMode.SourceOver;
            }

            _rcBtnActual = _rcBtnDel = Rectangle.Empty;
            int a = (int)Math.Round(_hudAlpha * 255);
            if (a > 4)
            {
                // Top floating rounded monochrome header bar
                _rcTopBar = new Rectangle(10, 10, w - 20, 34);
                DrawGlassPill(g, _rcTopBar, 12, a);
                DrawTopBarContents(g, _rcTopBar, s, a, false);

                // Bottom floating rounded monochrome dock bar
                int dockH = 58;
                _rcBottomBar = new Rectangle(10, h - dockH - 10, w - 20, dockH);
                DrawGlassPill(g, _rcBottomBar, 16, a);
                DrawBottomControls(g, _rcBottomBar, s, a, true);
            }
            else
            {
                _rcTopBar = Rectangle.Empty;
                _rcBottomBar = Rectangle.Empty;
                _rcSeekHit = Rectangle.Empty;
                _rcVolHit = Rectangle.Empty;
                _rcBtnClose = _rcBtnOpen = _rcBtnPlay = _rcBtnPrev = _rcBtnNext = _rcBtnMute = _rcBtnSpeed = _rcBtnRot = _rcBtnZoom = Rectangle.Empty;
            }

            if (osdActive && !string.IsNullOrEmpty(_osdText))
                DrawOsdPill(g, w, 54, _osdText);
        }

        private void DrawAudioCard(Graphics g, int w, int h, MpvStateSnapshot s, bool osdActive)
        {
            // Full opaque sleek rounded dark monochrome audio stage
            using (var bgBr = new SolidBrush(Color.FromArgb(255, 20, 20, 20)))
                g.FillRectangle(bgBr, 0, 0, w, h);

            _rcTopBar = new Rectangle(8, 6, w - 16, 30);
            DrawTopBarContents(g, _rcTopBar, s, 255, true);

            // Centered Fried-Egg-with-Note Disc + Track Info + Live 28-Band FFT Bars
            int discSz = 60;
            int discX = 24;
            int discY = 46;
            float ringScale = 1.0f + _dispRms * 0.16f;
            int ringSz = (int)Math.Round(discSz * ringScale);
            int ringX = discX + (discSz - ringSz) / 2;
            int ringY = discY + (discSz - ringSz) / 2;
            int ringAlpha = Math.Min(180, 28 + (int)(_dispRms * 150));
            using (var rp = new Pen(Color.FromArgb(ringAlpha, 235, 235, 235), 1.4f))
                g.DrawEllipse(rp, ringX, ringY, ringSz, ringSz);

            using (var dBr = new SolidBrush(Color.FromArgb(255, 34, 34, 34)))
            using (var dPen = new Pen(Color.FromArgb(40, 255, 255, 255), 1f))
            {
                g.FillEllipse(dBr, discX, discY, discSz, discSz);
                g.DrawEllipse(dPen, discX, discY, discSz, discSz);
            }
            DrawFriedEggLogo(g, new RectangleF(discX + 11, discY + 11, 38, 38), true, 255);

            // Track title & audio meta
            string trackName = !string.IsNullOrEmpty(s.title) ? s.title : Path.GetFileName(_currentPath);
            var infoParts = new List<string>();
            if (!string.IsNullOrEmpty(s.audioCodec)) infoParts.Add(s.audioCodec.ToUpperInvariant());
            else if (!string.IsNullOrEmpty(s.fileFormat)) infoParts.Add(s.fileFormat.ToUpperInvariant());
            if (s.sampleRate > 0) infoParts.Add((s.sampleRate / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " kHz");
            if (s.channels > 0) infoParts.Add(s.channels == 1 ? "Mono" : (s.channels == 2 ? "Stereo" : s.channels + " ch"));
            string subLine = infoParts.Count > 0 ? string.Join(" · ", infoParts) : "Аудио";

            int tx = discX + discSz + 16;
            int tw = Math.Max(80, w - tx - 20);
            using (var titleBr = new SolidBrush(Color.FromArgb(245, 242, 242, 242)))
            using (var subBr = new SolidBrush(Color.FromArgb(180, 175, 175, 175)))
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(trackName, _fontAudioTitle, titleBr, new RectangleF(tx, discY + 3, tw, 22), sf);
                g.DrawString(subLine, _fontSub, subBr, new RectangleF(tx, discY + 25, tw, 18), sf);
            }

            // 28-band real-time FFT spectrum right beneath track meta
            int vizX = tx;
            int vizY = discY + 46;
            int vizW = tw;
            int vizH = 34;
            int barCount = 28;
            float bw = Math.Max(3f, Math.Min(5f, (vizW / (float)barCount) * 0.48f));
            float gap = (vizW - barCount * bw) / (barCount - 1);
            for (int i = 0; i < barCount; i++)
            {
                float v = Math.Max(0f, Math.Min(1f, _dispBands[i]));
                float bh = Math.Max(3.5f, v * (vizH - 2));
                float bx = vizX + i * (bw + gap);
                float by = vizY + (vizH - bh) * 0.5f;
                int ba = (int)Math.Round((0.24f + v * 0.74f) * 255);
                using (var br = new SolidBrush(Color.FromArgb(ba, 225, 225, 225)))
                using (var gp = RoundedRect(new RectangleF(bx, by, bw, bh), bw * 0.5f))
                    g.FillPath(br, gp);
            }

            // Bottom dock bar
            int dockH = 58;
            _rcBottomBar = new Rectangle(10, h - dockH - 10, w - 20, dockH);
            DrawGlassPill(g, _rcBottomBar, 14, 255);
            DrawBottomControls(g, _rcBottomBar, s, 255, false);

            if (osdActive && !string.IsNullOrEmpty(_osdText))
                DrawOsdPill(g, w, 40, _osdText);
        }

        private void DrawTopBarContents(Graphics g, Rectangle bar, MpvStateSnapshot s, int alpha, bool isAudioCard)
        {
            float af = alpha / 255f;
            int btnSz = 26;
            int by = bar.Y + (bar.Height - btnSz) / 2;

            _rcBtnClose = new Rectangle(bar.Right - btnSz - 4, by, btnSz, btnSz);
            _rcBtnOpen = new Rectangle(_rcBtnClose.Left - btnSz - 4, by, btnSz, btnSz);

            DrawIconButton(g, _rcBtnClose, _hoverBtn == "close", alpha, delegate(Graphics gg, Rectangle rc, Color fg)
            {
                using (var p = new Pen(fg, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    int m = 8;
                    gg.DrawLine(p, rc.Left + m, rc.Top + m, rc.Right - m, rc.Bottom - m);
                    gg.DrawLine(p, rc.Right - m, rc.Top + m, rc.Left + m, rc.Bottom - m);
                }
            });

            DrawIconButton(g, _rcBtnOpen, _hoverBtn == "open", alpha, delegate(Graphics gg, Rectangle rc, Color fg)
            {
                // Open in full ЯйцеПлеер icon (↗ out of rounded box)
                using (var p = new Pen(fg, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    int cx = rc.X + rc.Width / 2, cy = rc.Y + rc.Height / 2;
                    gg.DrawLines(p, new[] { new Point(cx - 1, cy - 5), new Point(cx - 5, cy - 5), new Point(cx - 5, cy + 5), new Point(cx + 5, cy + 5), new Point(cx + 5, cy + 1) });
                    gg.DrawLine(p, cx - 1, cy + 1, cx + 5, cy - 5);
                    gg.DrawLines(p, new[] { new Point(cx + 1, cy - 5), new Point(cx + 5, cy - 5), new Point(cx + 5, cy - 1) });
                }
            });

            int leftX = bar.X + 8;
            if (!isAudioCard)
            {
                DrawFriedEggLogo(g, new RectangleF(leftX, bar.Y + (bar.Height - 16) / 2f, 16, 16), false, alpha);
                leftX += 22;
            }
            else
            {
                DrawFriedEggLogo(g, new RectangleF(leftX, bar.Y + (bar.Height - 15) / 2f, 15, 15), true, alpha);
                leftX += 20;
            }

            // Optional metadata pill badge (resolution / format / folder index)
            var metaParts = new List<string>();
            if (_isPhotoMode && _photoBmp != null && object.Equals(_photoBmp.Tag, "thumbnail"))
                metaParts.Add(SettingsStore.Tr(_settings.lang, "Миниатюра", "Мініатюра", "Thumbnail"));
            if (!isAudioCard && s.videoWidth > 0 && s.videoHeight > 0)
                metaParts.Add(s.videoWidth + "×" + s.videoHeight);
            if (_folderMedia.Count > 1 && _folderIndex >= 0)
                metaParts.Add((_folderIndex + 1) + "/" + _folderMedia.Count);
            string badge = string.Join(" · ", metaParts);

            int rightLimit = _rcBtnOpen.Left - 8;
            if (!string.IsNullOrEmpty(badge) && bar.Width > 360)
            {
                var bsz = g.MeasureString(badge, _fontMono);
                int bw = (int)Math.Ceiling(bsz.Width) + 12;
                int bx = rightLimit - bw;
                if (bx > leftX + 90)
                {
                    var brc = new Rectangle(bx, bar.Y + (bar.Height - 20) / 2, bw, 20);
                    using (var gp = RoundedRect(brc, 10))
                    using (var br = new SolidBrush(Color.FromArgb((int)(34 * af), 255, 255, 255)))
                        g.FillPath(br, gp);
                    using (var tb = new SolidBrush(Color.FromArgb((int)(195 * af), 210, 210, 210)))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString(badge, _fontMono, tb, brc, sf);
                    rightLimit = bx - 8;
                }
            }

            string titleText = isAudioCard
                ? SettingsStore.Tr(_settings.lang, "Быстрый просмотр · Enter — открыть в ЯйцеПлеере", "Швидкий перегляд · Enter — відкрити в ЯйцеПлеєрі", "Quick Preview · Enter — open in YaytsePlayer")
                : Path.GetFileName(_currentPath);
            using (var tb = new SolidBrush(Color.FromArgb((int)((isAudioCard ? 165 : 235) * af), 235, 235, 235)))
            using (var sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(titleText, isAudioCard ? _fontSub : _fontTitle, tb, new RectangleF(leftX, bar.Y, Math.Max(40, rightLimit - leftX), bar.Height), sf);
            }
        }

        private void DrawBottomControls(Graphics g, Rectangle bar, MpvStateSnapshot s, int alpha, bool showRotate)
        {
            float af = alpha / 255f;

            // Row 1: Monochrome Thin Seekbar
            int timeW = 46;
            int seekY = bar.Y + 12;
            int trackX = bar.X + 12 + timeW + 6;
            int trackW = Math.Max(40, bar.Width - 24 - (timeW + 6) * 2);
            bool seekHot = _draggingSeek || _hoverSeekSec >= 0;
            int trackH = seekHot ? 5 : 3;

            _rcSeekTrack = new Rectangle(trackX, seekY - trackH / 2, trackW, trackH);
            _rcSeekHit = new Rectangle(trackX - 4, bar.Y - 8, trackW + 8, 32);

            using (var tb = new SolidBrush(Color.FromArgb((int)(185 * af), 195, 195, 195)))
            using (var sfL = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center })
            using (var sfR = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
            {
                g.DrawString(FormatTime(s.timePos), _fontMono, tb, new RectangleF(bar.X + 12, bar.Y + 3, timeW, 18), sfL);
                g.DrawString(FormatTime(s.duration), _fontMono, tb, new RectangleF(bar.Right - 12 - timeW, bar.Y + 3, timeW, 18), sfR);
            }

            using (var gp = RoundedRect(_rcSeekTrack, trackH / 2f))
            using (var br = new SolidBrush(Color.FromArgb((int)(56 * af), 255, 255, 255)))
                g.FillPath(br, gp);

            double pct = s.duration > 0 ? Math.Max(0, Math.Min(1, s.timePos / s.duration)) : 0;
            int fillW = (int)Math.Round(trackW * pct);
            if (fillW > 0)
            {
                var frc = new Rectangle(trackX, seekY - trackH / 2, Math.Max(trackH, fillW), trackH);
                using (var gp = RoundedRect(frc, trackH / 2f))
                using (var br = new SolidBrush(Color.FromArgb((int)((seekHot ? 245 : 210) * af), 232, 232, 232)))
                    g.FillPath(br, gp);
            }
            if (seekHot)
            {
                int thumbR = 5;
                int tx = trackX + fillW;
                using (var br = new SolidBrush(Color.FromArgb(alpha, 245, 245, 245)))
                    g.FillEllipse(br, tx - thumbR, seekY - thumbR, thumbR * 2, thumbR * 2);

                // Floating hover time tooltip above seekbar!
                if (_hoverSeekSec >= 0)
                {
                    string tip = FormatTime(_hoverSeekSec);
                    var tsz = g.MeasureString(tip, _fontMonoBold);
                    int tw = (int)Math.Ceiling(tsz.Width) + 12;
                    int th = 20;
                    int tipX = Math.Max(bar.X + 4, Math.Min(bar.Right - tw - 4, _hoverSeekX - tw / 2));
                    int tipY = bar.Y - th - 6;
                    var tipRc = new Rectangle(tipX, tipY, tw, th);
                    using (var gp = RoundedRect(tipRc, 7))
                    using (var bg = new SolidBrush(Color.FromArgb((int)(235 * af), 22, 22, 22)))
                    using (var pen = new Pen(Color.FromArgb((int)(46 * af), 255, 255, 255), 1f))
                    {
                        g.FillPath(bg, gp);
                        g.DrawPath(pen, gp);
                    }
                    using (var tb = new SolidBrush(Color.FromArgb(alpha, 244, 244, 244)))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString(tip, _fontMonoBold, tb, tipRc, sf);
                }
            }

            // Row 2: Transport (center), Volume (left), Speed + Rotate (right)
            int rowY = bar.Y + 25;
            int btnSz = 26;
            int midX = bar.X + bar.Width / 2;

            // Center: Prev | Play/Pause | Next
            _rcBtnPlay = new Rectangle(midX - btnSz / 2, rowY, btnSz, btnSz);
            if (_folderMedia.Count > 1)
            {
                _rcBtnPrev = new Rectangle(_rcBtnPlay.Left - btnSz - 4, rowY, btnSz, btnSz);
                _rcBtnNext = new Rectangle(_rcBtnPlay.Right + 4, rowY, btnSz, btnSz);
            }
            else
            {
                _rcBtnPrev = Rectangle.Empty;
                _rcBtnNext = Rectangle.Empty;
            }

            DrawIconButton(g, _rcBtnPlay, _hoverBtn == "play", alpha, delegate(Graphics gg, Rectangle rc, Color fg)
            {
                using (var br = new SolidBrush(fg))
                {
                    int cx = rc.X + rc.Width / 2, cy = rc.Y + rc.Height / 2;
                    if (s.paused)
                    {
                        gg.FillPolygon(br, new[] { new PointF(cx - 4, cy - 6.5f), new PointF(cx + 6.5f, cy), new PointF(cx - 4, cy + 6.5f) });
                    }
                    else
                    {
                        gg.FillRectangle(br, cx - 5, cy - 6, 3.2f, 12);
                        gg.FillRectangle(br, cx + 1.8f, cy - 6, 3.2f, 12);
                    }
                }
            });

            if (!_rcBtnPrev.IsEmpty)
            {
                DrawIconButton(g, _rcBtnPrev, _hoverBtn == "prev", alpha, delegate(Graphics gg, Rectangle rc, Color fg)
                {
                    using (var br = new SolidBrush(fg))
                    {
                        int cx = rc.X + rc.Width / 2, cy = rc.Y + rc.Height / 2;
                        gg.FillRectangle(br, cx - 5.5f, cy - 4.5f, 1.8f, 9);
                        gg.FillPolygon(br, new[] { new PointF(cx + 5, cy - 4.5f), new PointF(cx - 2.5f, cy), new PointF(cx + 5, cy + 4.5f) });
                    }
                });
                DrawIconButton(g, _rcBtnNext, _hoverBtn == "next", alpha, delegate(Graphics gg, Rectangle rc, Color fg)
                {
                    using (var br = new SolidBrush(fg))
                    {
                        int cx = rc.X + rc.Width / 2, cy = rc.Y + rc.Height / 2;
                        gg.FillRectangle(br, cx + 3.7f, cy - 4.5f, 1.8f, 9);
                        gg.FillPolygon(br, new[] { new PointF(cx - 5, cy - 4.5f), new PointF(cx + 2.5f, cy), new PointF(cx - 5, cy + 4.5f) });
                    }
                });
            }

            // Left: Mute + slim volume bar
            _rcBtnMute = new Rectangle(bar.X + 10, rowY, btnSz, btnSz);
            DrawIconButton(g, _rcBtnMute, _hoverBtn == "mute", alpha, delegate(Graphics gg, Rectangle rc, Color fg)
            {
                int cx = rc.X + rc.Width / 2, cy = rc.Y + rc.Height / 2;
                using (var br = new SolidBrush(fg))
                {
                    gg.FillPolygon(br, new[]
                    {
                        new PointF(cx - 6, cy - 2.2f), new PointF(cx - 3, cy - 2.2f),
                        new PointF(cx + 1, cy - 5.5f), new PointF(cx + 1, cy + 5.5f),
                        new PointF(cx - 3, cy + 2.2f), new PointF(cx - 6, cy + 2.2f)
                    });
                }
                using (var p = new Pen(fg, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    if (s.muted || s.volume <= 0.5)
                    {
                        gg.DrawLine(p, cx + 3, cy - 2.5f, cx + 7, cy + 2.5f);
                        gg.DrawLine(p, cx + 7, cy - 2.5f, cx + 3, cy + 2.5f);
                    }
                    else
                    {
                        gg.DrawArc(p, cx + 1.5f, cy - 3.5f, 4.5f, 7f, -55, 110);
                        if (s.volume > 45)
                            gg.DrawArc(p, cx + 3f, cy - 5.5f, 6.5f, 11f, -55, 110);
                    }
                }
            });

            int volW = Math.Min(104, Math.Max(34, (midX - btnSz * 2) - (_rcBtnMute.Right + 16)));
            if (volW >= 34)
            {
                int vx = _rcBtnMute.Right + 4;
                int vy = rowY + btnSz / 2;
                _rcVolTrack = new Rectangle(vx, vy - 2, volW, 4);
                _rcVolHit = new Rectangle(vx - 3, rowY + 3, volW + 6, btnSz - 6);
                using (var gp = RoundedRect(_rcVolTrack, 2))
                using (var br = new SolidBrush(Color.FromArgb((int)(54 * af), 255, 255, 255)))
                    g.FillPath(br, gp);

                double vfrac = s.muted ? 0 : Math.Max(0, Math.Min(1, s.volume / 150.0));
                int vfw = (int)Math.Round(volW * vfrac);
                if (vfw > 0)
                {
                    using (var gp = RoundedRect(new Rectangle(vx, vy - 2, Math.Max(4, vfw), 4), 2))
                    using (var br = new SolidBrush(Color.FromArgb((int)(215 * af), 232, 232, 232)))
                        g.FillPath(br, gp);
                }
                int unityX = vx + (int)Math.Round(volW * 2.0 / 3);
                using (var mark = new Pen(Color.FromArgb((int)(135 * af), 255, 255, 255)))
                    g.DrawLine(mark, unityX, vy - 5, unityX, vy + 5);
                using (var br = new SolidBrush(Color.FromArgb(alpha, 240, 240, 240)))
                    g.FillEllipse(br, vx + vfw - 4, vy - 4, 8, 8);
            }
            else
            {
                _rcVolTrack = _rcVolHit = Rectangle.Empty;
            }

            // Right: Rotate + Speed pill
            int rx = bar.Right - 10;
            if (showRotate)
            {
                _rcBtnRot = new Rectangle(rx - btnSz, rowY, btnSz, btnSz);
                rx = _rcBtnRot.Left - 5;
                DrawIconButton(g, _rcBtnRot, _hoverBtn == "rot" || s.rotate != 0, alpha, delegate(Graphics gg, Rectangle rc, Color fg)
                {
                    int cx = rc.X + rc.Width / 2, cy = rc.Y + rc.Height / 2;
                    using (var p = new Pen(fg, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        gg.DrawArc(p, cx - 5, cy - 5, 10, 10, -45, 275);
                        gg.DrawLines(p, new[] { new Point(cx + 5, cy - 5), new Point(cx + 5, cy - 1), new Point(cx + 1, cy - 1) });
                    }
                });
            }
            else
            {
                _rcBtnRot = Rectangle.Empty;
            }

            string spText = FormatSpeed(s.speed);
            int spW = 42;
            _rcBtnSpeed = new Rectangle(rx - spW, rowY + 2, spW, btnSz - 4);
            bool spActive = Math.Abs(s.speed - 1.0) > 0.02;
            using (var gp = RoundedRect(_rcBtnSpeed, 11))
            using (var br = new SolidBrush(spActive
                ? Color.FromArgb((int)(235 * af), 236, 236, 236)
                : Color.FromArgb((int)((_hoverBtn == "speed" ? 54 : 26) * af), 255, 255, 255)))
            {
                g.FillPath(br, gp);
            }
            using (var tb = new SolidBrush(spActive ? Color.FromArgb(alpha, 22, 22, 22) : Color.FromArgb((int)(225 * af), 232, 232, 232)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(spText, _fontMonoBold, tb, _rcBtnSpeed, sf);

            // Show clickable zoom reset pill when video zoom != 100% (persisted across files!)
            if (showRotate && Math.Abs(s.zoom) > 0.015)
            {
                int zW = 46;
                _rcBtnZoom = new Rectangle(_rcBtnSpeed.Left - zW - 5, rowY + 2, zW, btnSz - 4);
                using (var gp = RoundedRect(_rcBtnZoom, 11))
                using (var br = new SolidBrush(Color.FromArgb((int)((_hoverBtn == "zoomReset" ? 245 : 225) * af), 236, 236, 236)))
                    g.FillPath(br, gp);
                using (var tb = new SolidBrush(Color.FromArgb(alpha, 22, 22, 22)))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(s.zoomPct + "%", _fontMonoBold, tb, _rcBtnZoom, sf);
            }
            else
            {
                _rcBtnZoom = Rectangle.Empty;
            }
        }

        private void DrawGlassPill(Graphics g, Rectangle rc, int radius, int alpha)
        {
            float af = alpha / 255f;
            using (var gp = RoundedRect(rc, radius))
            using (var bg = new SolidBrush(Color.FromArgb((int)(222 * af), 20, 20, 20)))
            using (var pen = new Pen(Color.FromArgb((int)(34 * af), 255, 255, 255), 1f))
            {
                g.FillPath(bg, gp);
                g.DrawPath(pen, gp);
            }
        }

        private void DrawIconButton(Graphics g, Rectangle rc, bool active, int alpha, Action<Graphics, Rectangle, Color> drawIcon)
        {
            float af = alpha / 255f;
            if (active)
            {
                using (var br = new SolidBrush(Color.FromArgb((int)(46 * af), 255, 255, 255)))
                    g.FillEllipse(br, rc);
            }
            var fg = Color.FromArgb((int)((active ? 255 : 215) * af), 240, 240, 240);
            drawIcon(g, rc, fg);
        }

        private void DrawOsdPill(Graphics g, int w, int y, string text)
        {
            var sz = g.MeasureString(text, _fontOsd);
            int pw = (int)Math.Ceiling(sz.Width) + 24;
            int ph = 28;
            var rc = new Rectangle((w - pw) / 2, y, pw, ph);
            using (var gp = RoundedRect(rc, 10))
            using (var bg = new SolidBrush(Color.FromArgb(228, 20, 20, 20)))
            using (var pen = new Pen(Color.FromArgb(44, 255, 255, 255), 1f))
            {
                g.FillPath(bg, gp);
                g.DrawPath(pen, gp);
            }
            using (var tb = new SolidBrush(Color.FromArgb(245, 242, 242, 242)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(text, _fontOsd, tb, rc, sf);
        }

        private static void DrawFriedEggLogo(Graphics g, RectangleF r, bool audioNote, int alpha)
        {
            var st = g.Save();
            g.TranslateTransform(r.X, r.Y);
            g.ScaleTransform(r.Width / 128f, r.Height / 128f);

            using (var egg = new GraphicsPath())
            {
                egg.AddBezier(55.5f, 12f, 77.5f, 9f, 96.5f, 21f, 106.5f, 37f);
                egg.AddBezier(106.5f, 37f, 116.5f, 52f, 121.5f, 70f, 113.5f, 87f);
                egg.AddBezier(113.5f, 87f, 105.5f, 103f, 86.5f, 110f, 69.5f, 115f);
                egg.AddBezier(69.5f, 115f, 51.5f, 120f, 31.5f, 116f, 19.5f, 101f);
                egg.AddBezier(19.5f, 101f, 8.5f, 87f, 9.5f, 64f, 17.5f, 46f);
                egg.AddBezier(17.5f, 46f, 25.5f, 28f, 36.5f, 15f, 55.5f, 12f);
                egg.CloseFigure();
                using (var br = new SolidBrush(Color.FromArgb(alpha, 242, 242, 240)))
                    g.FillPath(br, egg);
            }

            using (var darkBr = new SolidBrush(Color.FromArgb(alpha, 24, 24, 24)))
            {
                if (audioNote)
                {
                    using (var stem = new GraphicsPath())
                    {
                        stem.AddPolygon(new[]
                        {
                            new PointF(50.2f, 80.2f), new PointF(50.2f, 47.5f),
                            new PointF(83.8f, 41.8f), new PointF(83.8f, 75.2f),
                            new PointF(77.2f, 75.2f), new PointF(77.2f, 50.8f),
                            new PointF(56.8f, 54.2f), new PointF(56.8f, 80.2f)
                        });
                        g.FillPath(darkBr, stem);
                    }
                    var s1 = g.Save();
                    g.TranslateTransform(47.6f, 81.7f); g.RotateTransform(-16f);
                    g.FillEllipse(darkBr, -9.4f, -7.3f, 18.8f, 14.6f);
                    g.Restore(s1);
                    var s2 = g.Save();
                    g.TranslateTransform(74.6f, 76.5f); g.RotateTransform(-16f);
                    g.FillEllipse(darkBr, -9.4f, -7.3f, 18.8f, 14.6f);
                    g.Restore(s2);
                }
                else
                {
                    using (var pen = new Pen(Color.FromArgb(alpha, 24, 24, 24), 10f) { LineJoin = LineJoin.Round })
                    {
                        var pts = new[] { new PointF(53f, 46f), new PointF(82f, 64f), new PointF(53f, 82f) };
                        g.FillPolygon(darkBr, pts);
                        g.DrawPolygon(pen, pts);
                    }
                }
            }
            g.Restore(st);
        }

        private static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
            if (d <= 0.5f) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static string FormatTime(double sec)
        {
            if (double.IsNaN(sec) || double.IsInfinity(sec) || sec < 0) sec = 0;
            int total = (int)Math.Floor(sec);
            int h = total / 3600;
            int m = (total % 3600) / 60;
            int s = total % 60;
            return h > 0 ? string.Format("{0}:{1:D2}:{2:D2}", h, m, s) : string.Format("{0:D2}:{1:D2}", m, s);
        }

        private static string FormatSpeed(double sp)
        {
            return sp.ToString("0.0#", CultureInfo.InvariantCulture).Replace('.', ',') + "×";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _closing = true;
                try { Application.RemoveMessageFilter(this); } catch { }
                try { _renderTimer.Stop(); _renderTimer.Dispose(); } catch { }
                try { _explorerPollTimer.Stop(); _explorerPollTimer.Dispose(); } catch { }
                try { _spectrum.Dispose(); } catch { }
                DisposeHoldBitmap();
                DisposePhotoBitmap();
                ClearPhotoCache();
                try { if (_mpvReady) _mpv.Dispose(); } catch { }
                try { if (_hud != null && !_hud.IsDisposed) _hud.Close(); } catch { }
                try { _fontTitle.Dispose(); _fontAudioTitle.Dispose(); _fontSub.Dispose(); _fontMono.Dispose(); _fontMonoBold.Dispose(); _fontOsd.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Lightweight background tray daemon listening for Spacebar in Windows Explorer / Desktop.
    /// Consumes ~14 MB RAM when idle, 0% CPU, zero WebView2 overhead.
    /// </summary>
    internal sealed class QuickLookDaemonContext : ApplicationContext
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYUP = 0x0105;
        private const int VK_SPACE = 0x20;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;
        private const int VK_SHIFT = 0x10;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        private readonly string _appDir;
        private readonly string _exePath;
        private readonly QuickLookPreviewForm _preview;
        private readonly NotifyIcon _tray;
        private readonly ToolStripMenuItem _miEnabled;
        private readonly LowLevelKeyboardProc _hookProc;
        private IntPtr _hookId = IntPtr.Zero;
        private bool _enabled = true;
        private bool _spaceHeld = false;
        private int _lastTriggerTick = 0;
        private volatile bool _pipeRunning = true;
        private readonly bool _oneShot;

        public QuickLookDaemonContext(string appDir, string initialPreviewFile, bool oneShot)
        {
            _appDir = appDir;
            _exePath = Path.Combine(appDir, "YaytsePlayer.exe");
            _oneShot = oneShot;

            _preview = new QuickLookPreviewForm(appDir);
            // Force HWND creation on the STA UI thread immediately so BeginInvoke from pipe & hook ALWAYS succeeds!
            var ensureHandle = _preview.Handle;
            if (ensureHandle == IntPtr.Zero) throw new InvalidOperationException("Failed to create QuickLook window handle.");
            if (_oneShot)
            {
                _preview.VisibleChanged += delegate
                {
                    if (!_preview.Visible) ExitDaemon();
                };
            }

            if (!_oneShot)
            {
                var menu = new ContextMenuStrip();
                var hdr = new ToolStripMenuItem("ЯйцеПлеер · Пробел в Проводнике") { Enabled = false };
                _miEnabled = new ToolStripMenuItem("Быстрый просмотр включён") { Checked = true, CheckOnClick = true };
                _miEnabled.CheckedChanged += delegate { _enabled = _miEnabled.Checked; };

                var miOpen = new ToolStripMenuItem("Открыть ЯйцеПлеер");
                miOpen.Click += delegate
                {
                    try { Process.Start(new ProcessStartInfo(_exePath) { WorkingDirectory = _appDir, UseShellExecute = false }); } catch { }
                };

                var miExit = new ToolStripMenuItem("Выход");
                miExit.Click += delegate { ExitDaemon(); };

                menu.Items.Add(hdr);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(_miEnabled);
                menu.Items.Add(miOpen);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(miExit);

                Icon trayIco = SystemIcons.Application;
                var icoPath = Path.Combine(_appDir, "assets", "icon.ico");
                if (File.Exists(icoPath)) { try { trayIco = new Icon(icoPath); } catch { } }

                _tray = new NotifyIcon
                {
                    Icon = trayIco,
                    Text = "ЯйцеПлеер — Быстрый просмотр (Пробел)",
                    ContextMenuStrip = menu,
                    Visible = true
                };
                _tray.DoubleClick += delegate
                {
                    try { Process.Start(new ProcessStartInfo(_exePath) { WorkingDirectory = _appDir, UseShellExecute = false }); } catch { }
                };

                _hookProc = HookCallback;
                using (var curProc = Process.GetCurrentProcess())
                using (var curMod = curProc.MainModule)
                {
                    _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(curMod != null ? curMod.ModuleName : null), 0);
                }

                StartPipeServer();
            }

            if (!string.IsNullOrWhiteSpace(initialPreviewFile) && File.Exists(initialPreviewFile))
            {
                _preview.BeginInvoke((Action)delegate
                {
                    _preview.ShowPreview(initialPreviewFile, IntPtr.Zero, false);
                });
            }
        }

        private static bool AnyModifierPressed()
        {
            return (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
                || (GetAsyncKeyState(VK_MENU) & 0x8000) != 0
                || (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0
                || (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0
                || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _enabled)
            {
                int msg = wParam.ToInt32();
                var kb = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                if (kb.vkCode == VK_SPACE)
                {
                    if (msg == WM_KEYUP || msg == WM_SYSKEYUP)
                    {
                        _spaceHeld = false;
                    }
                    else if (msg == WM_KEYDOWN && !_spaceHeld && !AnyModifierPressed())
                    {
                        _spaceHeld = true;
                        int now = Environment.TickCount;
                        if (unchecked(now - _lastTriggerTick) > 160 && unchecked(now - _preview.LastDismissTick) > 220)
                        {
                            if (_preview.IsPreviewVisible)
                            {
                                // Preview is already open: if Explorer itself is focused and user hits Space -> close preview!
                                IntPtr fg; IntPtr foc; bool desk;
                                if (ExplorerSelection.IsFileListFocused(out fg, out foc, out desk))
                                {
                                    _lastTriggerTick = now;
                                    try { _preview.BeginInvoke((Action)delegate { _preview.DismissPreview(true); }); } catch { }
                                    return (IntPtr)1;
                                }
                            }
                            else
                            {
                                IntPtr fg; IntPtr foc; bool desk;
                                if (ExplorerSelection.IsFileListFocused(out fg, out foc, out desk))
                                {
                                    _lastTriggerTick = now;
                                    IntPtr capFg = fg, capFoc = foc;
                                    bool capDesk = desk;
                                    // Async STA dispatch: NEVER block WH_KEYBOARD_LL with COM calls!
                                    try
                                    {
                                        _preview.BeginInvoke((Action)delegate
                                        {
                                            OnSpaceInExplorer(capFg, capFoc, capDesk);
                                        });
                                    }
                                    catch { }
                                }
                            }
                        }
                    }
                }
            }
            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private void OnSpaceInExplorer(IntPtr fgHwnd, IntPtr focusHwnd, bool isDesktop)
        {
            if (_preview.IsDisposed) return;
            if (_preview.IsPreviewVisible)
            {
                _preview.DismissPreview(true);
                return;
            }
            string path = ExplorerSelection.TryGetSelectedFile(fgHwnd, focusHwnd, isDesktop);
            if (!string.IsNullOrEmpty(path) && QuickLookControl.IsSupportedMedia(path))
            {
                _preview.ShowPreview(path, fgHwnd, isDesktop);
            }
        }

        private void StartPipeServer()
        {
            var t = new Thread((ThreadStart)delegate
            {
                while (_pipeRunning)
                {
                    try
                    {
                        using (var server = new NamedPipeServerStream(QuickLookControl.PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.None))
                        {
                            server.WaitForConnection();
                            if (!_pipeRunning) break;
                            string cmd = "";
                            using (var sr = new StreamReader(server, Encoding.UTF8))
                                cmd = (sr.ReadLine() ?? "").Trim();

                            if (cmd == "__QUIT__")
                            {
                                try { _preview.BeginInvoke((Action)delegate { ExitDaemon(); }); } catch (Exception ex) { Program.LogError("QL.PipeQuit", ex); }
                                break;
                            }
                            else if (cmd == "__RELOAD_SETTINGS__")
                            {
                                try { _preview.BeginInvoke((Action)delegate { _preview.ReloadSettings(); }); } catch (Exception ex) { Program.LogError("QL.PipeReload", ex); }
                            }
                            else if (cmd.StartsWith("PREVIEW|", StringComparison.Ordinal))
                            {
                                var p = cmd.Substring("PREVIEW|".Length).Trim();
                                if (!string.IsNullOrEmpty(p) && File.Exists(p))
                                {
                                    try { _preview.BeginInvoke((Action)delegate { _preview.ShowPreview(p, IntPtr.Zero, false); }); } catch (Exception ex) { Program.LogError("QL.PipePreview", ex); }
                                }
                            }
                        }
                    }
                    catch
                    {
                        if (!_pipeRunning) break;
                        Thread.Sleep(250);
                    }
                }
            })
            { IsBackground = true, Name = "QuickLookPipe" };
            t.Start();
        }

        private void ExitDaemon()
        {
            _pipeRunning = false;
            try
            {
                using (var wake = new NamedPipeClientStream(".", QuickLookControl.PipeName, PipeDirection.Out))
                    wake.Connect(40);
            }
            catch { }
            if (_hookId != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(_hookId); } catch { }
                _hookId = IntPtr.Zero;
            }
            if (_tray != null)
            {
                try { _tray.Visible = false; _tray.Dispose(); } catch { }
            }
            try { if (!_preview.IsDisposed) _preview.Dispose(); } catch { }
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_hookId != IntPtr.Zero)
                {
                    try { UnhookWindowsHookEx(_hookId); } catch { }
                    _hookId = IntPtr.Zero;
                }
                if (_tray != null)
                {
                    try { _tray.Visible = false; _tray.Dispose(); } catch { }
                }
            }
            base.Dispose(disposing);
        }
    }

    internal static class QuickLookHost
    {
        public static void RunDaemon(string initialPreviewFile)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, QuickLookControl.MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    if (!string.IsNullOrWhiteSpace(initialPreviewFile) && File.Exists(initialPreviewFile))
                        QuickLookControl.SendCommand("PREVIEW|" + initialPreviewFile, 600);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new QuickLookDaemonContext(AppDomain.CurrentDomain.BaseDirectory, initialPreviewFile, false));
            }
        }

        public static void RunOneShotPreview(string filePath)
        {
            if (QuickLookControl.IsDaemonRunning() && File.Exists(filePath))
            {
                if (QuickLookControl.SendCommand("PREVIEW|" + filePath, 500))
                    return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new QuickLookDaemonContext(AppDomain.CurrentDomain.BaseDirectory, filePath, true));
        }
    }
}
