using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace YaytsePlayer
{
    internal static class Program
    {
        public const string PipeName = "YaytsePlayer_SingleInstance_Pipe_v1";
        private const string MutexName = "YaytsePlayer_SingleInstance_Mutex_v1";
        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static bool TryForwardToRunningInstance(string[] args, int maxWaitMs)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                    {
                        client.Connect(250);
                        using (var swOut = new StreamWriter(client, Encoding.UTF8))
                        {
                            if (args != null && args.Length > 0)
                            {
                                foreach (var a in args) swOut.WriteLine(a);
                            }
                            else
                            {
                                swOut.WriteLine("__ACTIVATE__");
                            }
                            swOut.Flush();
                        }
                        return true;
                    }
                }
                catch
                {
                    if (sw.ElapsedMilliseconds >= maxWaitMs)
                        return false;
                    Thread.Sleep(35);
                }
            }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            // Resilient WebView2 assembly resolver: allows loading local Microsoft.Web.WebView2.*.dll regardless of minor version mismatch
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
            {
                try
                {
                    var shortName = new AssemblyName(e.Name).Name;
                    if (!string.IsNullOrEmpty(shortName) && shortName.StartsWith("Microsoft.Web.WebView2", StringComparison.OrdinalIgnoreCase))
                    {
                        var candidate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, shortName + ".dll");
                        if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
                    }
                }
                catch { }
                return null;
            };

            try
            {
                if (!SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                    SetProcessDPIAware();
            }
            catch
            {
                try { SetProcessDPIAware(); } catch { }
            }

            // QuickLook background tray agent / instant preview mode (separate lightweight instance)
            if (args != null && args.Length > 0)
            {
                if (string.Equals(args[0], "--quicklook", StringComparison.OrdinalIgnoreCase))
                {
                    QuickLookHost.RunDaemon(args.Length > 1 ? args[1] : null);
                    return;
                }
                if (string.Equals(args[0], "--quicklook-preview", StringComparison.OrdinalIgnoreCase) && args.Length > 1)
                {
                    QuickLookHost.RunOneShotPreview(args[1]);
                    return;
                }
            }

            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    if (TryForwardToRunningInstance(args, 4500))
                        return;

                    // Only launch a fresh window if the previous owner actually exited and released the mutex
                    bool acquired = false;
                    try { acquired = mutex.WaitOne(200); }
                    catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired)
                    {
                        TryForwardToRunningInstance(args, 1500);
                        return;
                    }
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    LogError("UI ThreadException", e.Exception);
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
                {
                    LogError("UnhandledException", e.ExceptionObject as Exception);
                };

                Application.Run(new PlayerForm(args));
            }
        }

        public static void LogError(string context, Exception ex)
        {
            try
            {
                var logPath = Path.Combine(SettingsStore.DataDirectory, "player.log");
                File.AppendAllText(
                    logPath,
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + context + ": " + (ex != null ? ex.ToString() : "null") + Environment.NewLine,
                    Encoding.UTF8
                );
            }
            catch { }
        }
    }
}
