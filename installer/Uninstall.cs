using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace YaytsePlayerUninstaller
{
    internal static class Program
    {
        private static readonly string[] Extensions = new[]
        {
            ".mp4", ".mkv", ".avi", ".mov", ".webm", ".flv", ".wmv", ".mpg", ".mpeg", ".m4v",
            ".ts", ".m2ts", ".mts", ".vob", ".3gp", ".3g2", ".ogv", ".rm", ".rmvb", ".asf",
            ".divx", ".f4v", ".mxf",
            ".mp3", ".flac", ".wav", ".ogg", ".oga", ".opus", ".aac", ".m4a", ".wma", ".alac",
            ".ape", ".ac3", ".eac3", ".dts", ".aiff", ".aif", ".mka", ".wv", ".mpc", ".amr",
            ".caf", ".spx", ".mp2", ".tta", ".tak",
            ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".ico",
            ".jfif", ".jpe", ".avif", ".heic", ".heif", ".svg", ".arw", ".psd"
        };

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool silent = args != null && Array.Exists(args, a => string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase));
            if (!silent)
            {
                var res = MessageBox.Show(
                    "Удалить ЯйцеПлеер, ярлыки и ассоциации файлов с этого компьютера?",
                    "Удаление ЯйцеПлеера",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question
                );
                if (res != DialogResult.Yes) return;
            }

            try
            {
                foreach (var p in Process.GetProcessesByName("YaytsePlayer"))
                {
                    try { p.CloseMainWindow(); if (!p.WaitForExit(1500)) p.Kill(); } catch { }
                }
                Thread.Sleep(300);

                // Remove shortcuts
                TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ЯйцеПлеер.lnk"));
                TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ЯйцеПлеер.lnk"));

                // Remove registry registrations
                TryDeleteTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\YaytsePlayer");
                TryDeleteTree(@"Software\Microsoft\Windows\CurrentVersion\App Paths\YaytsePlayer.exe");
                TryDeleteTree(@"Software\Classes\Applications\YaytsePlayer.exe");
                TryDeleteTree(@"Software\Classes\YaytsePlayer.Media");
                TryDeleteTree(@"Software\Classes\YaytsePlayer.Video");
                TryDeleteTree(@"Software\Classes\YaytsePlayer.Audio");
                TryDeleteTree(@"Software\Classes\YaytsePlayer.Image");
                TryDeleteTree(@"Software\YaytsePlayer");

                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", true))
                    {
                        if (k != null) k.DeleteValue("YaytsePlayer", false);
                    }
                }
                catch { }

                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    {
                        if (k != null) k.DeleteValue("YaytsePlayerQuickLook", false);
                    }
                }
                catch { }

                foreach (var ext in Extensions)
                {
                    try
                    {
                        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + ext + @"\OpenWithProgids", true))
                        {
                            if (k != null)
                            {
                                k.DeleteValue("YaytsePlayer.Media", false);
                                k.DeleteValue("YaytsePlayer.Video", false);
                                k.DeleteValue("YaytsePlayer.Audio", false);
                                k.DeleteValue("YaytsePlayer.Image", false);
                            }
                        }
                    }
                    catch { }
                }

                SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);

                // Schedule cleanup of installation directory
                var dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                if (Directory.Exists(dir) && dir.IndexOf("YaytsePlayer", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var psi = new ProcessStartInfo("cmd.exe", "/c timeout /t 2 /nobreak >nul & rd /s /q \"" + dir + "\"")
                    {
                        WindowStyle = ProcessWindowStyle.Hidden,
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    Process.Start(psi);
                }

                if (!silent)
                {
                    MessageBox.Show(
                        "ЯйцеПлеер полностью удалён.",
                        "Удаление ЯйцеПлеера",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information
                    );
                }
            }
            catch (Exception ex)
            {
                if (!silent)
                    MessageBox.Show("Ошибка при удалении:\n" + ex.Message, "ЯйцеПлеер", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void TryDeleteTree(string subkey)
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(subkey, false); } catch { }
        }
    }
}
