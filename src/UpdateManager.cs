using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace YaytsePlayer
{
    public class UpdateSnapshot
    {
        public string state { get; set; }      // idle | check | fresh | found | load | ready | error
        public string ver { get; set; }
        public string currentVer { get; set; }
        public int progress { get; set; }      // -1 indeterminate, 0..100 known
        public string error { get; set; }
        public bool autoReady { get; set; }    // true when silently downloaded & ready to apply immediately
    }

    /// <summary>
    /// Checks GitHub Releases (7owori/yaytseplayer) on startup, every 20 minutes, or on user click,
    /// downloads the update package (prefers fast YaytsePlayer-Update.zip, falls back to YaytsePlayer-Setup.exe),
    /// and applies + relaunches seamlessly just like Yaytsatube.
    /// </summary>
    public sealed class UpdateManager : IDisposable
    {
        public const string AppVersion = "1.7.3";
        public const string Repo = "7owori/yaytseplayer";
        private const string LatestReleaseApi = "https://api.github.com/repos/" + Repo + "/releases/latest";

        private readonly object _lock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
        private readonly string _appDir;
        private readonly string _updDir;

        private string _state = "idle";
        private string _foundVer = "";
        private string _assetUrl = "";
        private string _assetName = "";
        private int _progress = -1;
        private string _error = "";

        private string _stagedZipDir = "";
        private string _stagedSetupExe = "";
        private bool _applyPendingOnExit = false;

        private volatile bool _disposed = false;
        private readonly ManualResetEventSlim _stopEvt = new ManualResetEventSlim(false);
        private Thread _watchThread;

        public event Action<UpdateSnapshot> StateChanged;
        public event Action RequestRestartForUpdate;

        public Func<bool> IsAutoUpdateEnabled;
        public Func<bool> IsPlaybackActive;
        public Func<string> GetCurrentMediaPath;

        public UpdateManager(string appDir)
        {
            _appDir = (appDir ?? AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\');
            _updDir = Path.Combine(SettingsStore.DataDirectory, "update");
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12;
            }
            catch { }
        }

        public UpdateSnapshot GetSnapshot()
        {
            lock (_lock)
            {
                return new UpdateSnapshot
                {
                    state = _state,
                    ver = _foundVer,
                    currentVer = AppVersion,
                    progress = _progress,
                    error = _error,
                    autoReady = !string.IsNullOrEmpty(_stagedZipDir) || !string.IsNullOrEmpty(_stagedSetupExe)
                };
            }
        }

        private void Notify()
        {
            var h = StateChanged;
            if (h != null) h(GetSnapshot());
        }

        public void StartWatcher()
        {
            if (_watchThread != null) return;
            _watchThread = new Thread((ThreadStart)delegate
            {
                // Quietly check 5s after launch, then every 20 minutes while app is open (same cadence as Yaytsatube)
                if (_stopEvt.Wait(5000)) return;
                while (!_disposed)
                {
                    bool idle;
                    lock (_lock)
                    {
                        idle = _state == "idle" || _state == "fresh" || _state == "error";
                    }
                    if (idle)
                    {
                        bool auto = IsAutoUpdateEnabled != null && IsAutoUpdateEnabled();
                        RunCheckAndMaybeInstall(false, auto);
                    }
                    if (_stopEvt.Wait(20 * 60 * 1000)) break;
                }
            })
            { IsBackground = true, Name = "UpdateWatcher" };
            _watchThread.Start();
        }

        public void CheckOrInstallAsync(bool apply)
        {
            lock (_lock)
            {
                if (_state == "check" || _state == "load") return;
                if (apply && (!string.IsNullOrEmpty(_stagedZipDir) || !string.IsNullOrEmpty(_stagedSetupExe)))
                {
                    _state = "load";
                    _progress = 100;
                    _error = "";
                }
                else
                {
                    _state = apply ? "load" : "check";
                    _progress = -1;
                    _error = "";
                }
            }
            Notify();

            var t = new Thread((ThreadStart)delegate
            {
                if (apply && (!string.IsNullOrEmpty(_stagedZipDir) || !string.IsNullOrEmpty(_stagedSetupExe)))
                {
                    LaunchStagedUpdateAndQuit();
                    return;
                }
                RunCheckAndMaybeInstall(apply, false);
            })
            { IsBackground = true, Name = "UpdateWorker" };
            t.Start();
        }

        private void RunCheckAndMaybeInstall(bool manualApply, bool silentAuto)
        {
            try
            {
                string latestVer, assetUrl, assetName;
                if (!FetchLatestRelease(out latestVer, out assetUrl, out assetName))
                {
                    lock (_lock)
                    {
                        if (!silentAuto)
                        {
                            _state = "error";
                            _error = "Не удалось прочитать релиз на GitHub.";
                        }
                    }
                    if (!silentAuto) Notify();
                    return;
                }

                if (CompareVersions(latestVer, AppVersion) <= 0)
                {
                    lock (_lock)
                    {
                        _state = "fresh";
                        _foundVer = "";
                        _assetUrl = "";
                        _assetName = "";
                        _progress = -1;
                        _error = "";
                    }
                    Notify();
                    return;
                }

                lock (_lock)
                {
                    _foundVer = latestVer;
                    _assetUrl = assetUrl;
                    _assetName = assetName;
                    _error = "";
                }

                if (!manualApply && !silentAuto)
                {
                    lock (_lock) { _state = "found"; _progress = -1; }
                    Notify();
                    return;
                }

                if (string.IsNullOrEmpty(assetUrl))
                {
                    lock (_lock)
                    {
                        _state = "found";
                        _error = "";
                    }
                    Notify();
                    return;
                }

                bool playing = silentAuto && IsPlaybackActive != null && IsPlaybackActive();
                if (!playing)
                {
                    lock (_lock) { _state = "load"; _progress = 0; }
                    Notify();
                }
                else
                {
                    // Playing media right now: mark found & pre-download silently in background so playback isn't interrupted
                    lock (_lock) { _state = "found"; _progress = 0; }
                    Notify();
                }

                bool ok = DownloadAndStage(assetUrl, assetName, !playing);
                if (!ok)
                {
                    lock (_lock)
                    {
                        _state = silentAuto ? "found" : "error";
                        if (!silentAuto && string.IsNullOrEmpty(_error))
                            _error = "Не удалось скачать файл обновления.";
                    }
                    Notify();
                    return;
                }

                // Re-check whether user is currently watching media
                bool stillPlaying = silentAuto && IsPlaybackActive != null && IsPlaybackActive();
                if (!stillPlaying)
                {
                    LaunchStagedUpdateAndQuit();
                }
                else
                {
                    // Staged and ready: notify user cleanly and auto-apply when app closes!
                    lock (_lock)
                    {
                        _applyPendingOnExit = true;
                        _state = "found";
                        _progress = 100;
                    }
                    Notify();
                }
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    if (!silentAuto)
                    {
                        _state = "error";
                        _error = ShortErr(ex.Message);
                    }
                }
                if (!silentAuto) Notify();
            }
        }

        private bool FetchLatestRelease(out string ver, out string assetUrl, out string assetName)
        {
            ver = "";
            assetUrl = "";
            assetName = "";
            string body = HttpGetString(LatestReleaseApi);
            if (string.IsNullOrWhiteSpace(body)) return false;

            var root = _json.Deserialize<Dictionary<string, object>>(body);
            if (root == null) return false;

            string tag = root.ContainsKey("tag_name") && root["tag_name"] != null ? Convert.ToString(root["tag_name"]) : "";
            ver = CleanVersion(tag);
            if (string.IsNullOrEmpty(ver)) return false;

            string zipUrl = "", zipName = "";
            string exeUrl = "", exeName = "";

            if (root.ContainsKey("assets") && root["assets"] is System.Collections.ArrayList)
            {
                var assets = (System.Collections.ArrayList)root["assets"];
                foreach (var item in assets)
                {
                    var d = item as Dictionary<string, object>;
                    if (d == null) continue;
                    string name = d.ContainsKey("name") ? Convert.ToString(d["name"]) : "";
                    string url = d.ContainsKey("browser_download_url") ? Convert.ToString(d["browser_download_url"]) : "";
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;

                    if (name.EndsWith("Update.zip", StringComparison.OrdinalIgnoreCase))
                    {
                        zipName = name; zipUrl = url;
                    }
                    else if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(exeUrl))
                    {
                        exeName = name; exeUrl = url;
                    }
                }
            }

            // Prefer fast delta zip (~250 KB) when running from a full install that already has libmpv-2.dll
            bool hasMpv = File.Exists(Path.Combine(_appDir, "libmpv-2.dll"));
            if (hasMpv && !string.IsNullOrEmpty(zipUrl))
            {
                assetName = zipName;
                assetUrl = zipUrl;
            }
            else if (!string.IsNullOrEmpty(exeUrl))
            {
                assetName = exeName;
                assetUrl = exeUrl;
            }
            return true;
        }

        private bool DownloadAndStage(string url, string name, bool pushProgress)
        {
            Directory.CreateDirectory(_updDir);
            string partPath = Path.Combine(_updDir, name + ".part");
            string destPath = Path.Combine(_updDir, name);
            TryDeleteFile(partPath);
            TryDeleteFile(destPath);

            DownloadFileWithProgress(url, partPath, pushProgress);
            if (!File.Exists(partPath) || new FileInfo(partPath).Length < 4096)
            {
                lock (_lock) { _error = "Скачанный файл повреждён или пустой."; }
                return false;
            }
            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(partPath, destPath);

            if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string stageDir = Path.Combine(_updDir, "stage");
                TryDeleteDir(stageDir);
                Directory.CreateDirectory(stageDir);
                ZipFile.ExtractToDirectory(destPath, stageDir);
                TryDeleteFile(destPath);

                // Integrity check: verify YaytsePlayer.exe & ui/ui.html are intact before swapping
                string exe = Path.Combine(stageDir, "YaytsePlayer.exe");
                string ui = Path.Combine(stageDir, "ui", "ui.html");
                if (!File.Exists(exe) || new FileInfo(exe).Length < 20000 || !File.Exists(ui))
                {
                    TryDeleteDir(stageDir);
                    lock (_lock) { _error = "Архив обновления неполный."; }
                    return false;
                }
                string uiTail = File.ReadAllText(ui, Encoding.UTF8);
                if (uiTail.IndexOf("</html>", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    TryDeleteDir(stageDir);
                    lock (_lock) { _error = "Интерфейс в обновлении повреждён."; }
                    return false;
                }

                lock (_lock)
                {
                    _stagedZipDir = stageDir;
                    _stagedSetupExe = "";
                }
                return true;
            }
            else
            {
                // Verify PE header ("MZ")
                byte[] hdr = new byte[2];
                using (var fs = File.OpenRead(destPath))
                    fs.Read(hdr, 0, 2);
                if (hdr[0] != 0x4D || hdr[1] != 0x5A || new FileInfo(destPath).Length < 500000)
                {
                    TryDeleteFile(destPath);
                    lock (_lock) { _error = "Установщик обновления повреждён."; }
                    return false;
                }
                lock (_lock)
                {
                    _stagedSetupExe = destPath;
                    _stagedZipDir = "";
                }
                return true;
            }
        }

        private void LaunchStagedUpdateAndQuit()
        {
            lock (_lock)
            {
                _state = "load";
                _progress = 100;
                _applyPendingOnExit = false;
            }
            Notify();

            // Give the UI ~550ms to display the smooth monochrome update transition screen
            Thread.Sleep(550);
            StartApplyHelper(true);

            var req = RequestRestartForUpdate;
            if (req != null) req();
        }

        public void ApplyPendingOnExitIfNeeded()
        {
            bool shouldApply;
            lock (_lock)
            {
                shouldApply = _applyPendingOnExit && (!string.IsNullOrEmpty(_stagedZipDir) || !string.IsNullOrEmpty(_stagedSetupExe));
                _applyPendingOnExit = false;
            }
            if (shouldApply)
            {
                StartApplyHelper(false);
            }
        }

        private void StartApplyHelper(bool relaunch)
        {
            string stageDir, setupExe, newVer;
            lock (_lock)
            {
                stageDir = _stagedZipDir;
                setupExe = _stagedSetupExe;
                newVer = _foundVer;
            }

            int pid = Process.GetCurrentProcess().Id;
            string reopenFile = "";
            try { if (relaunch && GetCurrentMediaPath != null) reopenFile = GetCurrentMediaPath() ?? ""; } catch { }

            // Gracefully stop QuickLook background agent before replacing YaytsePlayer.exe
            try { QuickLookControl.StopDaemon(); } catch { }

            if (!string.IsNullOrEmpty(setupExe) && File.Exists(setupExe))
            {
                try
                {
                    var args = "/S /DIR=\"" + _appDir + "\"" + (relaunch ? " /RELAUNCH" : "");
                    Process.Start(new ProcessStartInfo(setupExe, args)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                }
                catch { }
                return;
            }

            if (string.IsNullOrEmpty(stageDir) || !Directory.Exists(stageDir)) return;

            try
            {
                string cmdPath = Path.Combine(_updDir, "apply_update.cmd");
                string exeTarget = Path.Combine(_appDir, "YaytsePlayer.exe");
                string relaunchArgs = "--updated" + (!string.IsNullOrEmpty(reopenFile) && File.Exists(reopenFile) ? (" \"" + reopenFile + "\"") : "");

                var sb = new StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("chcp 65001 >nul");
                sb.AppendLine("set /a tries=0");
                sb.AppendLine(":waitloop");
                sb.AppendLine("tasklist /FI \"PID eq " + pid + "\" 2>nul | find \"" + pid + "\" >nul");
                sb.AppendLine("if %errorlevel%==0 (");
                sb.AppendLine("  set /a tries+=1");
                sb.AppendLine("  if %tries% GEQ 5 taskkill /F /PID " + pid + " >nul 2>&1");
                sb.AppendLine("  if %tries% LSS 12 (");
                sb.AppendLine("    ping 127.0.0.1 -n 2 >nul");
                sb.AppendLine("    goto waitloop");
                sb.AppendLine("  )");
                sb.AppendLine(")");
                sb.AppendLine("taskkill /F /IM YaytsePlayer.exe >nul 2>&1");
                sb.AppendLine("ping 127.0.0.1 -n 2 >nul");
                sb.AppendLine("xcopy /E /Y /I /Q \"" + stageDir + "\\*\" \"" + _appDir + "\\\" >nul");
                sb.AppendLine("if errorlevel 1 (ping 127.0.0.1 -n 2 >nul & xcopy /E /Y /I /Q \"" + stageDir + "\\*\" \"" + _appDir + "\\\" >nul)");
                if (!string.IsNullOrEmpty(newVer))
                {
                    sb.AppendLine("reg add \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\YaytsePlayer\" /v DisplayVersion /t REG_SZ /d \"" + newVer + "\" /f >nul 2>&1");
                }
                if (relaunch)
                {
                    sb.AppendLine("start \"\" \"" + exeTarget + "\" " + relaunchArgs);
                }
                sb.AppendLine("rd /s /q \"" + stageDir + "\" >nul 2>&1");
                sb.AppendLine("del /f /q \"%~f0\" >nul 2>&1");

                File.WriteAllText(cmdPath, sb.ToString(), new UTF8Encoding(false));
                Process.Start(new ProcessStartInfo("cmd.exe", "/c \"" + cmdPath + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = _updDir
                });
            }
            catch { }
        }

        private string HttpGetString(string url)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.UserAgent = "YaytsePlayer/" + AppVersion;
                req.Accept = "application/vnd.github+json";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch (Exception firstEx)
            {
                // Fallback to built-in Windows curl.exe (same resilience pattern as Yaytsatube)
                try
                {
                    var psi = new ProcessStartInfo("curl.exe", "-fsSL --connect-timeout 15 -A \"YaytsePlayer/" + AppVersion + "\" \"" + url + "\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8
                    };
                    using (var p = Process.Start(psi))
                    {
                        string output = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(20000);
                        if (p.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
                            return output;
                    }
                }
                catch { }
                throw firstEx;
            }
        }

        private void DownloadFileWithProgress(string url, string destPath, bool pushProgress)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.UserAgent = "YaytsePlayer/" + AppVersion;
                req.AllowAutoRedirect = true;
                req.Timeout = 30000;
                req.ReadWriteTimeout = 30000;

                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var src = resp.GetResponseStream())
                using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    long total = resp.ContentLength;
                    long done = 0;
                    byte[] buf = new byte[65536];
                    int read;
                    int lastPct = -1;
                    while ((read = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        dst.Write(buf, 0, read);
                        done += read;
                        if (total > 0)
                        {
                            int pct = (int)Math.Min(99, (done * 100L) / total);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                lock (_lock) { _progress = pct; }
                                if (pushProgress) Notify();
                            }
                        }
                    }
                }
            }
            catch (Exception firstEx)
            {
                try
                {
                    var psi = new ProcessStartInfo("curl.exe", "-fsSL --retry 2 --connect-timeout 20 -A \"YaytsePlayer/" + AppVersion + "\" -o \"" + destPath + "\" \"" + url + "\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        p.WaitForExit(180000);
                        if (p.ExitCode == 0 && File.Exists(destPath))
                            return;
                    }
                }
                catch { }
                throw firstEx;
            }
        }

        public static string CleanVersion(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var m = Regex.Match(raw, @"(\d+(?:\.\d+){1,2})");
            return m.Success ? m.Groups[1].Value : "";
        }

        public static int CompareVersions(string a, string b)
        {
            var pa = ParseParts(a);
            var pb = ParseParts(b);
            for (int i = 0; i < 3; i++)
            {
                if (pa[i] != pb[i]) return pa[i].CompareTo(pb[i]);
            }
            return 0;
        }

        private static int[] ParseParts(string v)
        {
            var res = new int[3];
            var ms = Regex.Matches(v ?? "", @"\d+");
            for (int i = 0; i < Math.Min(3, ms.Count); i++)
                int.TryParse(ms[i].Value, out res[i]);
            return res;
        }

        private static string ShortErr(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "Ошибка сети";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > 180 ? s.Substring(0, 180) + "…" : s;
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void TryDeleteDir(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
        }

        public void Dispose()
        {
            _disposed = true;
            try { _stopEvt.Set(); } catch { }
        }
    }
}
