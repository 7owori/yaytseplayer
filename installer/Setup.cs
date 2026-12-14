using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace YaytsePlayerSetup
{
    internal static class GfxUtil
    {
        public static GraphicsPath RoundedRect(RectangleF r, float radius)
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
    }

    internal sealed class RoundedButton : Control
    {
        public Color FillColor { get; set; }
        public Color HoverColor { get; set; }
        public Color PressColor { get; set; }
        public Color BorderColor { get; set; }
        public bool DrawBorder { get; set; }
        public int CornerRadius { get; set; }

        private bool _hover = false;
        private bool _down = false;

        public RoundedButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Cursor = Cursors.Hand;
            CornerRadius = 12;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) OnClick(EventArgs.Empty);
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            Color fill = !Enabled ? Color.FromArgb(0x32, 0x32, 0x32) : (_down ? PressColor : (_hover ? HoverColor : FillColor));
            Color fg = !Enabled ? Color.FromArgb(0x78, 0x78, 0x78) : ForeColor;

            using (var path = GfxUtil.RoundedRect(rect, CornerRadius))
            using (var br = new SolidBrush(fill))
            {
                g.FillPath(br, path);
                if (DrawBorder)
                {
                    using (var pen = new Pen(BorderColor, 1f))
                        g.DrawPath(pen, path);
                }
            }

            TextRenderer.DrawText(
                g, Text, Font, new Rectangle(0, 0, Width, Height), fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis
            );
        }
    }

    internal sealed class RoundedPanel : Panel
    {
        public Color FillColor { get; set; }
        public Color BorderColor { get; set; }
        public int CornerRadius { get; set; }

        public RoundedPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            CornerRadius = 12;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var path = GfxUtil.RoundedRect(rect, CornerRadius))
            using (var br = new SolidBrush(FillColor))
            using (var pen = new Pen(BorderColor, 1f))
            {
                g.FillPath(br, path);
                g.DrawPath(pen, path);
            }
        }
    }

    internal sealed class RoundedProgressBar : Control
    {
        private int _value = 0;
        public int Value
        {
            get { return _value; }
            set { _value = Math.Max(0, Math.Min(100, value)); Invalidate(); }
        }
        public Color TrackColor { get; set; }
        public Color FillColor { get; set; }

        public RoundedProgressBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            TrackColor = Color.FromArgb(0x28, 0x28, 0x28);
            FillColor = Color.FromArgb(0xDC, 0xDC, 0xDC);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float r = Height / 2f;
            using (var bgPath = GfxUtil.RoundedRect(new RectangleF(0, 0, Width - 0.5f, Height - 0.5f), r))
            using (var bgBr = new SolidBrush(TrackColor))
                g.FillPath(bgBr, bgPath);

            if (_value > 0)
            {
                float w = Math.Max(Height, (float)(Width * (_value / 100.0)));
                using (var fgPath = GfxUtil.RoundedRect(new RectangleF(0, 0, Math.Min(Width - 0.5f, w), Height - 0.5f), r))
                using (var fgBr = new SolidBrush(FillColor))
                    g.FillPath(fgBr, fgPath);
            }
        }
    }

    internal sealed class EggCheckBox : Control
    {
        private bool _checked = true;
        private bool _hover = false;

        public bool Checked
        {
            get { return _checked; }
            set { _checked = value; Invalidate(); }
        }
        public Color AccentColor { get; set; }
        public Color MutedBorder { get; set; }

        public EggCheckBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            AccentColor = Color.FromArgb(0xE6, 0xE6, 0xE6);
            MutedBorder = Color.FromArgb(0x76, 0x76, 0x76);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnClick(EventArgs e)
        {
            if (Enabled) Checked = !Checked;
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Draw iconic egg-shaped toggle (like Yaytsatube .sq!)
            float cy = Height / 2f;
            float ew = 14f, eh = 17f;
            float ex = 2f, ey = cy - eh / 2f;
            using (var egg = new GraphicsPath())
            {
                egg.AddBezier(
                    ex + ew * 0.5f, ey,
                    ex + ew * 0.96f, ey,
                    ex + ew, ey + eh * 0.44f,
                    ex + ew, ey + eh * 0.62f);
                egg.AddBezier(
                    ex + ew, ey + eh * 0.62f,
                    ex + ew, ey + eh * 0.88f,
                    ex + ew * 0.78f, ey + eh,
                    ex + ew * 0.5f, ey + eh);
                egg.AddBezier(
                    ex + ew * 0.5f, ey + eh,
                    ex + ew * 0.22f, ey + eh,
                    ex, ey + eh * 0.88f,
                    ex, ey + eh * 0.62f);
                egg.AddBezier(
                    ex, ey + eh * 0.62f,
                    ex, ey + eh * 0.44f,
                    ex + ew * 0.04f, ey,
                    ex + ew * 0.5f, ey);
                egg.CloseFigure();

                if (_checked)
                {
                    using (var br = new SolidBrush(Enabled ? AccentColor : Color.FromArgb(0x66, 0x66, 0x66)))
                        g.FillPath(br, egg);
                }
                else
                {
                    using (var pen = new Pen(_hover ? Color.FromArgb(0xC0, 0xC0, 0xC0) : MutedBorder, 1.6f))
                        g.DrawPath(pen, egg);
                }
            }

            Color fg = !Enabled ? Color.FromArgb(0x70, 0x70, 0x70) : (_hover ? Color.FromArgb(0xEE, 0xEE, 0xEE) : ForeColor);
            TextRenderer.DrawText(
                g, Text, Font, new Rectangle(24, 0, Width - 24, Height), fg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis
            );
        }
    }

    internal static class InstallerCore
    {
        public const string AppVersion = "1.8.0";
        public const string VideoProgId = "YaytsePlayer.Video";
        public const string AudioProgId = "YaytsePlayer.Audio";
        public const string ImageProgId = "YaytsePlayer.Image";
        public const string LegacyProgId = "YaytsePlayer.Media";

        public static readonly string[] VideoExtensions = new[]
        {
            ".mp4", ".mkv", ".avi", ".mov", ".webm", ".flv", ".wmv", ".mpg", ".mpeg", ".m4v",
            ".ts", ".m2ts", ".mts", ".vob", ".3gp", ".3g2", ".ogv", ".rm", ".rmvb", ".asf",
            ".divx", ".f4v", ".mxf"
        };

        public static readonly string[] AudioExtensions = new[]
        {
            ".mp3", ".flac", ".wav", ".ogg", ".oga", ".opus", ".aac", ".m4a", ".wma", ".alac",
            ".ape", ".ac3", ".eac3", ".dts", ".aiff", ".aif", ".mka", ".wv", ".mpc", ".amr",
            ".caf", ".spx", ".mp2", ".tta", ".tak"
        };

        public static readonly string[] ImageExtensions = new[]
        {
            ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".ico",
            ".jfif", ".jpe", ".avif", ".heic", ".heif", ".svg", ".arw", ".psd"
        };

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        public static string DefaultInstallDir()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs",
                "YaytsePlayer"
            );
        }

        public static void Install(
            string targetDir,
            bool desktopShortcut,
            bool startMenuShortcut,
            bool registerAssociations,
            bool enableQuickLook,
            Action<int, string> onProgress)
        {
            onProgress(5, "Закрываю запущенные копии ЯйцеПлеера…");
            foreach (var p in Process.GetProcessesByName("YaytsePlayer"))
            {
                try { p.CloseMainWindow(); if (!p.WaitForExit(1500)) p.Kill(); } catch { }
            }
            Thread.Sleep(250);

            Directory.CreateDirectory(targetDir);

            onProgress(12, "Распаковываю файлы и движок libmpv…");
            var asm = Assembly.GetExecutingAssembly();
            using (var resStream = asm.GetManifestResourceStream("payload.zip"))
            {
                if (resStream == null)
                    throw new InvalidOperationException("В установщике не найден архив payload.zip.");

                using (var zip = new ZipArchive(resStream, ZipArchiveMode.Read))
                {
                    int total = Math.Max(1, zip.Entries.Count);
                    int done = 0;
                    foreach (var entry in zip.Entries)
                    {
                        var destPath = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
                        if (!destPath.StartsWith(Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            Directory.CreateDirectory(destPath);
                        }
                        else
                        {
                            var parent = Path.GetDirectoryName(destPath);
                            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                            using (var src = entry.Open())
                            using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                src.CopyTo(dst);
                            }
                        }

                        done++;
                        int pct = 12 + (int)(done * 68.0 / total);
                        onProgress(pct, "Копирую: " + (string.IsNullOrEmpty(entry.Name) ? entry.FullName : entry.Name));
                    }
                }
            }

            var exePath = Path.Combine(targetDir, "YaytsePlayer.exe");
            var uninstPath = Path.Combine(targetDir, "Uninstall.exe");

            if (desktopShortcut)
            {
                onProgress(84, "Создаю ярлык на рабочем столе…");
                var lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ЯйцеПлеер.lnk");
                CreateShortcut(lnk, exePath, targetDir, "ЯйцеПлеер — плеер для всех аудио и видео форматов");
            }

            if (startMenuShortcut)
            {
                onProgress(88, "Добавляю ярлык в меню «Пуск»…");
                var lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ЯйцеПлеер.lnk");
                CreateShortcut(lnk, exePath, targetDir, "ЯйцеПлеер — плеер для всех аудио и видео форматов");
            }

            if (registerAssociations)
            {
                onProgress(92, "Регистрирую ЯйцеПлеер и форматы файлов в Windows…");
                RegisterWindowsApp(targetDir, exePath, uninstPath);
            }

            try
            {
                using (var runKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (runKey != null)
                    {
                        if (enableQuickLook)
                            runKey.SetValue("YaytsePlayerQuickLook", "\"" + exePath + "\" --quicklook");
                        else
                            runKey.DeleteValue("YaytsePlayerQuickLook", false);
                    }
                }
            }
            catch { }

            if (enableQuickLook && File.Exists(exePath))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(exePath, "--quicklook")
                    {
                        WorkingDirectory = targetDir,
                        UseShellExecute = false
                    });
                }
                catch { }
            }

            onProgress(100, "Установка завершена!");
        }

        private static void RegisterWindowsApp(string installDir, string exePath, string uninstPath)
        {
            string iconVal = "\"" + exePath + "\",0";
            string videoIconPath = Path.Combine(installDir, "assets", "icon.ico");
            string audioIconPath = Path.Combine(installDir, "assets", "icon_audio.ico");
            string videoIconVal = File.Exists(videoIconPath) ? ("\"" + videoIconPath + "\"") : iconVal;
            string audioIconVal = File.Exists(audioIconPath) ? ("\"" + audioIconPath + "\"") : iconVal;
            string openCmd = "\"" + exePath + "\" \"%1\"";

            long totalBytes = 0;
            try
            {
                foreach (var f in Directory.GetFiles(installDir, "*", SearchOption.AllDirectories))
                    totalBytes += new FileInfo(f).Length;
            }
            catch { }

            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\YaytsePlayer"))
            {
                k.SetValue("DisplayName", "ЯйцеПлеер");
                k.SetValue("DisplayIcon", iconVal);
                k.SetValue("DisplayVersion", AppVersion);
                k.SetValue("Publisher", "owori");
                k.SetValue("InstallLocation", installDir);
                k.SetValue("UninstallString", "\"" + uninstPath + "\"");
                k.SetValue("QuietUninstallString", "\"" + uninstPath + "\" /S");
                k.SetValue("EstimatedSize", (int)(totalBytes / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }

            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\YaytsePlayer.exe"))
            {
                k.SetValue("", exePath);
                k.SetValue("Path", installDir);
            }

            // Video ProgID (глазунья с треугольником Play)
            RegisterProgId(VideoProgId, "Видеофайл ЯйцеПлеера", videoIconVal, openCmd);
            // Audio ProgID (глазунья со знаком ноты!)
            RegisterProgId(AudioProgId, "Аудиофайл ЯйцеПлеера", audioIconVal, openCmd);
            // Image ProgID (изображения и фото)
            RegisterProgId(ImageProgId, "Изображение ЯйцеПлеера", videoIconVal, openCmd);
            // Keep legacy ProgID pointing cleanly to video icon for backwards compatibility
            RegisterProgId(LegacyProgId, "Медиафайл ЯйцеПлеера", videoIconVal, openCmd);

            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\YaytsePlayer.exe"))
                k.SetValue("FriendlyAppName", "ЯйцеПлеер");
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\YaytsePlayer.exe\DefaultIcon"))
                k.SetValue("", iconVal);
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\YaytsePlayer.exe\shell\open"))
                k.SetValue("FriendlyAppName", "ЯйцеПлеер");
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\YaytsePlayer.exe\shell\open\command"))
                k.SetValue("", openCmd);
            using (var sup = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\YaytsePlayer.exe\SupportedTypes"))
            {
                foreach (var ext in VideoExtensions) sup.SetValue(ext, "");
                foreach (var ext in AudioExtensions) sup.SetValue(ext, "");
                foreach (var ext in ImageExtensions) sup.SetValue(ext, "");
            }

            using (var cap = Registry.CurrentUser.CreateSubKey(@"Software\YaytsePlayer\Capabilities"))
            {
                cap.SetValue("ApplicationName", "ЯйцеПлеер");
                cap.SetValue("ApplicationDescription", "Плеер и просмотрщик для всех видео, аудио и фото форматов");
                cap.SetValue("ApplicationIcon", iconVal);
            }
            using (var assoc = Registry.CurrentUser.CreateSubKey(@"Software\YaytsePlayer\Capabilities\FileAssociations"))
            {
                foreach (var ext in VideoExtensions)
                {
                    assoc.SetValue(ext, VideoProgId);
                    using (var ow = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ext + @"\OpenWithProgids"))
                    {
                        ow.SetValue(VideoProgId, "");
                        try { ow.DeleteValue(LegacyProgId, false); } catch { }
                    }
                }
                foreach (var ext in AudioExtensions)
                {
                    assoc.SetValue(ext, AudioProgId);
                    using (var ow = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ext + @"\OpenWithProgids"))
                    {
                        ow.SetValue(AudioProgId, "");
                        try { ow.DeleteValue(LegacyProgId, false); } catch { }
                    }
                }
                foreach (var ext in ImageExtensions)
                {
                    assoc.SetValue(ext, ImageProgId);
                    using (var ow = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ext + @"\OpenWithProgids"))
                    {
                        ow.SetValue(ImageProgId, "");
                    }
                }
            }

            using (var regApps = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
                regApps.SetValue("YaytsePlayer", @"Software\YaytsePlayer\Capabilities");

            SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
        }

        private static void RegisterProgId(string progId, string friendlyName, string iconVal, string openCmd)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + progId))
            {
                k.SetValue("", friendlyName);
                k.SetValue("FriendlyTypeName", friendlyName);
            }
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + progId + @"\DefaultIcon"))
                k.SetValue("", iconVal);
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + progId + @"\shell\open"))
                k.SetValue("FriendlyAppName", "ЯйцеПлеер");
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + progId + @"\shell\open\command"))
                k.SetValue("", openCmd);
        }

        private static void CreateShortcut(string lnkPath, string targetExe, string workDir, string desc)
        {
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                object shell = Activator.CreateInstance(shellType);
                object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                var scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workDir });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe + ",0" });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { desc });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                Marshal.FinalReleaseComObject(shortcut);
                Marshal.FinalReleaseComObject(shell);
            }
            catch { }
        }
    }

    internal sealed class SetupForm : Form
    {
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private readonly Color Bg = Color.FromArgb(0x19, 0x19, 0x19);
        private readonly Color Card = Color.FromArgb(0x25, 0x25, 0x25);
        private readonly Color BorderCol = Color.FromArgb(0x36, 0x36, 0x36);
        private readonly Color TitleCol = Color.FromArgb(0xEA, 0xEA, 0xEA);
        private readonly Color TextCol = Color.FromArgb(0xCC, 0xCC, 0xCC);
        private readonly Color MutedCol = Color.FromArgb(0x8E, 0x8E, 0x8E);
        private readonly Color Accent = Color.FromArgb(0xE6, 0xE6, 0xE6);
        private readonly Color AccentHi = Color.FromArgb(0xF5, 0xF5, 0xF5);

        private TextBox _dirBox;
        private RoundedButton _browseBtn;
        private EggCheckBox _cbDesktop;
        private EggCheckBox _cbStartMenu;
        private EggCheckBox _cbAssoc;
        private EggCheckBox _cbQuickLook;
        private EggCheckBox _cbLaunch;
        private Label _statusLbl;
        private RoundedProgressBar _progress;
        private RoundedButton _installBtn;
        private RoundedButton _defaultAppsBtn;
        private bool _installing = false;
        private bool _finished = false;

        public SetupForm()
        {
            Text = "Установка — ЯйцеПлеер";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(524, 480);
            BackColor = Bg;
            ForeColor = TextCol;
            Font = new Font("Segoe UI", 9.5f);

            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.ico"))
                    if (s != null) Icon = new Icon(s);
            }
            catch { }

            BuildUi();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = 1;
            int round = DWMWCP_ROUND;
            try
            {
                if (DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
                    DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref dark, sizeof(int));
                DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            }
            catch { }
        }

        private void BuildUi()
        {
            var logoBox = new PictureBox
            {
                Location = new Point(28, 22),
                Size = new Size(64, 64),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.Transparent
            };
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png"))
                    if (s != null) logoBox.Image = Image.FromStream(s);
            }
            catch { }
            Controls.Add(logoBox);

            Controls.Add(new Label
            {
                Text = "ЯйцеПлеер",
                Location = new Point(106, 24),
                AutoSize = true,
                Font = new Font("Segoe UI Semibold", 19f),
                ForeColor = TitleCol
            });

            Controls.Add(new Label
            {
                Text = "Плеер для всех видео и аудио форматов · v" + InstallerCore.AppVersion,
                Location = new Point(108, 61),
                AutoSize = true,
                Font = new Font("Segoe UI", 9.5f),
                ForeColor = MutedCol
            });

            Controls.Add(new Label
            {
                Text = "Папка установки",
                Location = new Point(28, 108),
                AutoSize = true,
                ForeColor = MutedCol,
                Font = new Font("Segoe UI", 9f)
            });

            var dirCard = new RoundedPanel
            {
                Location = new Point(28, 130),
                Size = new Size(376, 38),
                FillColor = Card,
                BorderColor = BorderCol,
                CornerRadius = 12,
                Padding = new Padding(12, 9, 12, 7)
            };
            _dirBox = new TextBox
            {
                Text = InstallerCore.DefaultInstallDir(),
                BorderStyle = BorderStyle.None,
                BackColor = Card,
                ForeColor = TitleCol,
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 9.5f)
            };
            dirCard.Controls.Add(_dirBox);
            Controls.Add(dirCard);

            _browseBtn = MakeRoundedBtn("Обзор…", new Point(412, 130), new Size(84, 38), false, 12);
            _browseBtn.Click += delegate
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.SelectedPath = _dirBox.Text;
                    dlg.Description = "Выбери папку для установки ЯйцеПлеера";
                    if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                    {
                        var sel = dlg.SelectedPath;
                        if (!sel.EndsWith("YaytsePlayer", StringComparison.OrdinalIgnoreCase))
                            sel = Path.Combine(sel, "YaytsePlayer");
                        _dirBox.Text = sel;
                    }
                }
            };
            Controls.Add(_browseBtn);

            _cbAssoc = MakeEggCheck("Добавить в «Открыть с помощью» и «Приложения по умолчанию»", new Point(28, 184), true);
            _cbQuickLook = MakeEggCheck("Быстрый просмотр файлов по Пробелу в Проводнике (QuickLook)", new Point(28, 214), true);
            _cbDesktop = MakeEggCheck("Создать ярлык на рабочем столе", new Point(28, 244), true);
            _cbStartMenu = MakeEggCheck("Добавить ярлык в меню «Пуск»", new Point(28, 274), true);
            _cbLaunch = MakeEggCheck("Запустить ЯйцеПлеер сразу после установки", new Point(28, 304), true);
            Controls.AddRange(new Control[] { _cbAssoc, _cbQuickLook, _cbDesktop, _cbStartMenu, _cbLaunch });

            _statusLbl = new Label
            {
                Text = "Готово к установке (~125 МБ вместе со всеми кодеками libmpv)",
                Location = new Point(28, 346),
                Size = new Size(468, 22),
                ForeColor = MutedCol,
                Font = new Font("Segoe UI", 9f)
            };
            Controls.Add(_statusLbl);

            _progress = new RoundedProgressBar
            {
                Location = new Point(28, 374),
                Size = new Size(468, 10),
                TrackColor = Card,
                FillColor = Accent
            };
            Controls.Add(_progress);

            _defaultAppsBtn = MakeRoundedBtn("Сделать по умолчанию в Windows", new Point(28, 410), new Size(256, 42), false, 21);
            _defaultAppsBtn.Visible = false;
            _defaultAppsBtn.Click += delegate
            {
                try { Process.Start("ms-settings:defaultapps?registeredAppUser=YaytsePlayer"); }
                catch
                {
                    try { Process.Start("ms-settings:defaultapps"); } catch { }
                }
            };
            Controls.Add(_defaultAppsBtn);

            _installBtn = MakeRoundedBtn("Установить", new Point(342, 410), new Size(154, 42), true, 21);
            _installBtn.Click += OnPrimaryButtonClick;
            Controls.Add(_installBtn);
            Shown += delegate { _installBtn.Focus(); };
        }

        private EggCheckBox MakeEggCheck(string text, Point loc, bool isChecked)
        {
            return new EggCheckBox
            {
                Text = text,
                Location = loc,
                Size = new Size(468, 26),
                Checked = isChecked,
                ForeColor = TextCol,
                BackColor = Bg,
                Font = new Font("Segoe UI", 9.5f)
            };
        }

        private RoundedButton MakeRoundedBtn(string text, Point loc, Size size, bool primary, int radius)
        {
            return new RoundedButton
            {
                Text = text,
                Location = loc,
                Size = size,
                CornerRadius = radius,
                FillColor = primary ? Accent : Card,
                HoverColor = primary ? AccentHi : Color.FromArgb(0x31, 0x31, 0x31),
                PressColor = primary ? Accent : Color.FromArgb(0x3A, 0x3A, 0x3A),
                BorderColor = BorderCol,
                DrawBorder = !primary,
                ForeColor = primary ? Color.FromArgb(0x19, 0x19, 0x19) : TitleCol,
                Font = primary ? new Font("Segoe UI Semibold", 10f) : new Font("Segoe UI", 9.5f)
            };
        }

        private void SetProgress(int pct, string text)
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)delegate { SetProgress(pct, text); });
                return;
            }
            _progress.Value = pct;
            _statusLbl.Text = text;
        }

        private void OnPrimaryButtonClick(object sender, EventArgs e)
        {
            if (_finished)
            {
                if (_cbLaunch.Checked)
                {
                    var exe = Path.Combine(_dirBox.Text.Trim(), "YaytsePlayer.exe");
                    if (File.Exists(exe))
                    {
                        try { Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe) }); }
                        catch { }
                    }
                }
                Close();
                return;
            }

            if (_installing) return;
            var targetDir = _dirBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                MessageBox.Show("Укажи папку для установки.", "ЯйцеПлеер", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _installing = true;
            _installBtn.Enabled = false;
            _browseBtn.Enabled = false;
            _dirBox.Enabled = false;
            _cbAssoc.Enabled = false;
            _cbQuickLook.Enabled = false;
            _cbDesktop.Enabled = false;
            _cbStartMenu.Enabled = false;

            bool desktop = _cbDesktop.Checked;
            bool startMenu = _cbStartMenu.Checked;
            bool assoc = _cbAssoc.Checked;
            bool quickLook = _cbQuickLook.Checked;

            var worker = new Thread((ThreadStart)delegate
            {
                try
                {
                    InstallerCore.Install(targetDir, desktop, startMenu, assoc, quickLook, SetProgress);
                    BeginInvoke((Action)delegate
                    {
                        _installing = false;
                        _finished = true;
                        _installBtn.Text = "Готово";
                        _installBtn.Enabled = true;
                        _defaultAppsBtn.Visible = assoc;
                        _statusLbl.ForeColor = Accent;
                        _statusLbl.Text = "ЯйцеПлеер установлен! Можно выбрать его в «Открыть с помощью».";
                    });
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)delegate
                    {
                        _installing = false;
                        _installBtn.Enabled = true;
                        _browseBtn.Enabled = true;
                        _dirBox.Enabled = true;
                        _cbAssoc.Enabled = true;
                        _cbQuickLook.Enabled = true;
                        _cbDesktop.Enabled = true;
                        _cbStartMenu.Enabled = true;
                        _statusLbl.ForeColor = Color.FromArgb(0xF0, 0x6A, 0x63);
                        _statusLbl.Text = "Ошибка установки: " + ex.Message;
                        MessageBox.Show("Не удалось установить ЯйцеПлеер:\n" + ex.Message, "Ошибка установки", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    });
                }
            });
            worker.IsBackground = true;
            worker.Start();
        }
    }

    internal static class Program
    {
        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                if (!SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                    SetProcessDPIAware();
            }
            catch
            {
                try { SetProcessDPIAware(); } catch { }
            }

            if (args != null && args.Length > 0)
            {
                bool silent = false;
                bool relaunch = false;
                string customDir = null;
                foreach (var a in args)
                {
                    if (a.StartsWith("/TESTDIR=", StringComparison.OrdinalIgnoreCase))
                    {
                        var dir = a.Substring("/TESTDIR=".Length).Trim('"');
                        InstallerCore.Install(dir, false, false, false, false, delegate { });
                        return 0;
                    }
                    if (string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase))
                        silent = true;
                    else if (string.Equals(a, "/RELAUNCH", StringComparison.OrdinalIgnoreCase))
                        relaunch = true;
                    else if (a.StartsWith("/DIR=", StringComparison.OrdinalIgnoreCase))
                        customDir = a.Substring("/DIR=".Length).Trim('"');
                }
                if (silent)
                {
                    var dir = string.IsNullOrWhiteSpace(customDir) ? InstallerCore.DefaultInstallDir() : customDir;
                    InstallerCore.Install(dir, false, true, true, true, delegate { });
                    if (relaunch)
                    {
                        var exe = Path.Combine(dir, "YaytsePlayer.exe");
                        if (File.Exists(exe))
                        {
                            try { Process.Start(exe, "--updated"); } catch { }
                        }
                    }
                    return 0;
                }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm());
            return 0;
        }
    }
}
