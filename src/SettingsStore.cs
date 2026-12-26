using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace YaytsePlayer
{
    public class RecentItem
    {
        public string path { get; set; }
        public string name { get; set; }
        public double duration { get; set; }
        public double position { get; set; }
        public bool isAudio { get; set; }
        public long lastPlayed { get; set; }
    }

    public class PlayerSettings
    {
        public string theme { get; set; }
        public string lang { get; set; }
        public double volume { get; set; }
        public bool pitchCorrection { get; set; }
        public bool hwdec { get; set; }
        public double speedStep { get; set; }
        public bool rememberPosition { get; set; }
        public bool alwaysOnTop { get; set; }
        public bool autoUpdate { get; set; }
        public bool quickLook { get; set; }
        public int quickLookW { get; set; }
        public int quickLookH { get; set; }
        public double quickLookZoom { get; set; }
        public bool filmstripOpen { get; set; }
        public string lastSeenVersion { get; set; }
        public bool autoHideControls { get; set; }
        public bool hideVolumeSlider { get; set; }
        public bool repeatVideo { get; set; }
        public string loopMode { get; set; }
        public string screenshotDir { get; set; }
        public string screenshotFormat { get; set; }
        public int screenshotPngCompression { get; set; }
        public int screenshotJpegQuality { get; set; }
        public Dictionary<string, int> hotkeys { get; set; }
        public List<RecentItem> recent { get; set; }
        public Dictionary<string, double> positions { get; set; }

        public PlayerSettings()
        {
            theme = "dark";
            lang = "ru";
            volume = 100.0;
            pitchCorrection = true;
            hwdec = true;
            speedStep = 0.1;
            rememberPosition = true;
            alwaysOnTop = false;
            autoUpdate = true;
            quickLook = true;
            quickLookW = 0;
            quickLookH = 0;
            quickLookZoom = 0.0;
            filmstripOpen = false;
            lastSeenVersion = "";
            autoHideControls = true;
            repeatVideo = true;
            loopMode = "off";
            screenshotDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "YaytsePlayer");
            screenshotFormat = "png";
            screenshotPngCompression = 7;
            screenshotJpegQuality = 90;
            hotkeys = new Dictionary<string, int>();
            recent = new List<RecentItem>();
            positions = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static class SettingsStore
    {
        private static readonly string AppDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "YaytsePlayer"
        );
        private static readonly string FilePath = Path.Combine(AppDataDir, "settings.json");
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };

        public static string DataDirectory
        {
            get
            {
                Directory.CreateDirectory(AppDataDir);
                return AppDataDir;
            }
        }

        public static PlayerSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var text = File.ReadAllText(FilePath, System.Text.Encoding.UTF8);
                    var s = Json.Deserialize<PlayerSettings>(text);
                    if (s != null)
                    {
                        // Preserve default true for autoUpdate & quickLook when migrating older settings.json
                        if (text.IndexOf("\"autoUpdate\"", StringComparison.OrdinalIgnoreCase) < 0)
                            s.autoUpdate = true;
                        if (text.IndexOf("\"quickLook\"", StringComparison.OrdinalIgnoreCase) < 0)
                            s.quickLook = true;
                        s.filmstripOpen = false;
                        if (s.quickLookZoom < -2.0 || s.quickLookZoom > 4.0) s.quickLookZoom = 0.0;
                        if (s.lastSeenVersion == null) s.lastSeenVersion = "";
                        if (s.recent == null) s.recent = new List<RecentItem>();
                        if (s.positions == null) s.positions = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        if (s.theme != "light" && s.theme != "dark") s.theme = "dark";
                        s.lang = NormalizeLang(s.lang);
                        if (s.speedStep <= 0.01 || s.speedStep > 1.0) s.speedStep = 0.1;
                        if (s.hotkeys == null) s.hotkeys = new Dictionary<string, int>();
                        if (s.screenshotFormat != "jpg") s.screenshotFormat = "png";
                        s.screenshotPngCompression = Math.Max(0, Math.Min(9, s.screenshotPngCompression));
                        s.screenshotJpegQuality = Math.Max(1, Math.Min(100, s.screenshotJpegQuality));
                        if (s.volume < 0 || s.volume > 150) s.volume = 100;
                        if (s.loopMode != "off" && s.loopMode != "one" && s.loopMode != "all") s.loopMode = "off";
                        if (string.IsNullOrWhiteSpace(s.screenshotDir))
                            s.screenshotDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "YaytsePlayer");
                        return s;
                    }
                }
            }
            catch { }
            return new PlayerSettings();
        }

        public static string NormalizeLang(string lang)
        {
            if (string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase)) return "en";
            if (string.Equals(lang, "uk", StringComparison.OrdinalIgnoreCase) || string.Equals(lang, "ua", StringComparison.OrdinalIgnoreCase)) return "uk";
            return "ru";
        }

        public static string Tr(string lang, string ru, string uk, string en)
        {
            if (lang == "en") return en;
            if (lang == "uk") return uk;
            return ru;
        }

        public static void Save(PlayerSettings settings)
        {
            try
            {
                Directory.CreateDirectory(AppDataDir);
                var text = Json.Serialize(settings);
                File.WriteAllText(FilePath, text, System.Text.Encoding.UTF8);
            }
            catch { }
        }

        public static void TouchRecent(PlayerSettings settings, string filePath, double duration, double position, bool isAudio)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;
            var name = Path.GetFileName(filePath);
            settings.recent.RemoveAll(r => string.Equals(r.path, filePath, StringComparison.OrdinalIgnoreCase));
            settings.recent.Insert(0, new RecentItem
            {
                path = filePath,
                name = name,
                duration = duration,
                position = position,
                isAudio = isAudio,
                lastPlayed = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds
            });
            if (settings.recent.Count > 30)
                settings.recent = settings.recent.Take(30).ToList();

            if (duration > 15 && position > 3 && position < duration - 5)
                settings.positions[filePath] = position;
            else if (duration > 0 && position >= duration - 5)
                settings.positions.Remove(filePath);

            Save(settings);
        }
    }
}
