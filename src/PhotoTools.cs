using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace YaytsePlayer
{
    public class ImageMetaInfo
    {
        public string path { get; set; }
        public string name { get; set; }
        public string format { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public long fileSize { get; set; }
        public string pixelFormat { get; set; }
    }

    internal sealed class NaturalStringComparer : IComparer<string>
    {
        public static readonly NaturalStringComparer Instance = new NaturalStringComparer();

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string psz1, string psz2);

        public int Compare(string x, string y)
        {
            return StrCmpLogicalW(x ?? "", y ?? "");
        }
    }

    internal static class PhotoTools
    {
        private const int FO_DELETE = 3;
        private const ushort FOF_SILENT = 0x0004;
        private const ushort FOF_NOCONFIRMATION = 0x0010;
        private const ushort FOF_ALLOWUNDO = 0x0040;
        private const ushort FOF_NOERRORUI = 0x0400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

        [StructLayout(LayoutKind.Sequential)]
        private struct WinSize { public int cx, cy; }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage(WinSize size, int flags, out IntPtr phbm);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        private static readonly Guid IID_IShellItemImageFactory = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
        private static readonly System.Threading.SemaphoreSlim ThumbSemaphore = new System.Threading.SemaphoreSlim(4, 4);

        private static readonly object ThumbLock = new object();
        private static readonly Dictionary<string, byte[]> ThumbCache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        private static readonly LinkedList<string> ThumbLru = new LinkedList<string>();
        private const int MaxThumbCache = 320;

        public static string GetMimeType(string path)
        {
            var ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            switch (ext)
            {
                case ".jpg":
                case ".jpeg":
                case ".jfif":
                case ".jpe": return "image/jpeg";
                case ".png": return "image/png";
                case ".webp": return "image/webp";
                case ".gif": return "image/gif";
                case ".bmp": return "image/bmp";
                case ".ico": return "image/x-icon";
                case ".svg": return "image/svg+xml";
                case ".avif": return "image/avif";
                default: return "image/png";
            }
        }

        public static bool IsBrowserNativeImage(string path)
        {
            var ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            return ext == ".jpg" || ext == ".jpeg" || ext == ".jfif" || ext == ".jpe"
                || ext == ".png" || ext == ".webp" || ext == ".gif" || ext == ".bmp"
                || ext == ".ico" || ext == ".svg" || ext == ".avif";
        }

        public static bool IsGdiStaticDecodable(string path)
        {
            var ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            return ext == ".jpg" || ext == ".jpeg" || ext == ".jfif" || ext == ".jpe"
                || ext == ".png" || ext == ".bmp" || ext == ".tif" || ext == ".tiff"
                || ext == ".ico" || ext == ".gif";
        }

        public static bool IsWicImageExt(string path)
        {
            var ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            return ext == ".webp" || ext == ".avif" || ext == ".heic" || ext == ".heif"
                || ext == ".jxl" || ext == ".wdp" || ext == ".hdp";
        }

        public static bool IsNativePhotoDecodable(string path)
        {
            return DocumentPreview.Handles(path) || IsGdiStaticDecodable(path) || IsWicImageExt(path);
        }

        public static void ApplyExifOrientation(Image img)
        {
            if (img == null) return;
            try
            {
                const int propId = 0x0112;
                if (!img.PropertyIdList.Contains(propId)) return;
                var prop = img.GetPropertyItem(propId);
                if (prop == null || prop.Value == null || prop.Value.Length < 2) return;
                int orient = BitConverter.ToUInt16(prop.Value, 0);
                RotateFlipType rf = RotateFlipType.RotateNoneFlipNone;
                switch (orient)
                {
                    case 2: rf = RotateFlipType.RotateNoneFlipX; break;
                    case 3: rf = RotateFlipType.Rotate180FlipNone; break;
                    case 4: rf = RotateFlipType.Rotate180FlipX; break;
                    case 5: rf = RotateFlipType.Rotate90FlipX; break;
                    case 6: rf = RotateFlipType.Rotate90FlipNone; break;
                    case 7: rf = RotateFlipType.Rotate270FlipX; break;
                    case 8: rf = RotateFlipType.Rotate270FlipNone; break;
                }
                if (rf != RotateFlipType.RotateNoneFlipNone)
                {
                    img.RotateFlip(rf);
                    try { img.RemovePropertyItem(propId); } catch { }
                }
            }
            catch { }
        }

        public static byte[] ReadFileUnlocked(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var buf = new byte[fs.Length];
                int off = 0, r;
                while (off < buf.Length && (r = fs.Read(buf, off, buf.Length - off)) > 0)
                    off += r;
                if (off == buf.Length) return buf;
                var trimmed = new byte[off];
                Buffer.BlockCopy(buf, 0, trimmed, 0, off);
                return trimmed;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static Bitmap TryLoadBitmapViaWic(byte[] bytes, out bool isAnimated)
        {
            isAnimated = false;
            try
            {
                using (var ms = new MemoryStream(bytes, false))
                {
                    var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                        ms,
                        System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                        System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                    if (decoder == null || decoder.Frames == null || decoder.Frames.Count == 0)
                        return null;
                    if (decoder.Frames.Count > 1)
                    {
                        isAnimated = true;
                        return null;
                    }

                    var frame = decoder.Frames[0];
                    int orient = 1;
                    try
                    {
                        var md = frame.Metadata as System.Windows.Media.Imaging.BitmapMetadata;
                        if (md != null)
                        {
                            object val = null;
                            if (md.ContainsQuery("/app1/ifd/{ushort=274}")) val = md.GetQuery("/app1/ifd/{ushort=274}");
                            else if (md.ContainsQuery("/ifd/{ushort=274}")) val = md.GetQuery("/ifd/{ushort=274}");
                            else if (md.ContainsQuery("System.Photo.Orientation")) val = md.GetQuery("System.Photo.Orientation");
                            if (val != null) orient = Convert.ToInt32(val);
                        }
                    }
                    catch { }

                    System.Windows.Media.Imaging.BitmapSource src = frame;
                    if (src.Format != System.Windows.Media.PixelFormats.Pbgra32)
                    {
                        var conv = new System.Windows.Media.Imaging.FormatConvertedBitmap();
                        conv.BeginInit();
                        conv.Source = src;
                        conv.DestinationFormat = System.Windows.Media.PixelFormats.Pbgra32;
                        conv.EndInit();
                        src = conv;
                    }

                    int w = src.PixelWidth;
                    int h = src.PixelHeight;
                    if (w <= 0 || h <= 0) return null;

                    var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                    bmp.SetResolution(96, 96);
                    var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                    try
                    {
                        src.CopyPixels(System.Windows.Int32Rect.Empty, bd.Scan0, bd.Stride * h, bd.Stride);
                    }
                    finally
                    {
                        bmp.UnlockBits(bd);
                    }
                    if (orient != 1) ApplyExifOrientationValue(bmp, orient);
                    return bmp;
                }
            }
            catch
            {
                return null;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static bool TryReadWicMeta(byte[] bytes, ImageMetaInfo meta)
        {
            try
            {
                using (var ms = new MemoryStream(bytes, false))
                {
                    var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                        ms,
                        System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,
                        System.Windows.Media.Imaging.BitmapCacheOption.None);
                    if (decoder == null || decoder.Frames == null || decoder.Frames.Count == 0) return false;
                    var f = decoder.Frames[0];
                    int w = f.PixelWidth, h = f.PixelHeight;
                    try
                    {
                        var md = f.Metadata as System.Windows.Media.Imaging.BitmapMetadata;
                        if (md != null)
                        {
                            object val = null;
                            if (md.ContainsQuery("/app1/ifd/{ushort=274}")) val = md.GetQuery("/app1/ifd/{ushort=274}");
                            else if (md.ContainsQuery("/ifd/{ushort=274}")) val = md.GetQuery("/ifd/{ushort=274}");
                            if (val != null)
                            {
                                int o = Convert.ToInt32(val);
                                if (o >= 5 && o <= 8) { int tmp = w; w = h; h = tmp; }
                            }
                        }
                    }
                    catch { }
                    meta.width = w;
                    meta.height = h;
                    int bpp = f.Format.BitsPerPixel;
                    meta.pixelFormat = bpp >= 32 ? ("RGBA · " + bpp + "-bit") : (bpp >= 24 ? ("RGB · " + bpp + "-bit") : (bpp + "-bit"));
                    return w > 0 && h > 0;
                }
            }
            catch
            {
                return false;
            }
        }

        public static Bitmap TryGetShellBitmap(string path, int maxSide)
        {
            IShellItemImageFactory factory = null;
            IntPtr hbm = IntPtr.Zero;
            try
            {
                Guid iid = IID_IShellItemImageFactory;
                int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
                if (hr != 0 || factory == null) return null;

                var sz = new WinSize { cx = maxSide, cy = maxSide };
                hr = factory.GetImage(sz, 0x09, out hbm);
                if (hr != 0 || hbm == IntPtr.Zero) hr = factory.GetImage(sz, 0x08, out hbm);
                if (hr != 0 || hbm == IntPtr.Zero) return null;

                using (var raw = Image.FromHbitmap(hbm))
                {
                    var bmp = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppPArgb);
                    bmp.SetResolution(96, 96);
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.DrawImage(raw, 0, 0, raw.Width, raw.Height);
                    }
                    return bmp;
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hbm != IntPtr.Zero) try { DeleteObject(hbm); } catch { }
                if (factory != null) try { Marshal.ReleaseComObject(factory); } catch { }
            }
        }

        public static Bitmap LoadBitmapUnlocked(string path, out bool isAnimated, Func<bool> cancelled = null)
        {
            isAnimated = false;
            if (DocumentPreview.Handles(path))
            {
                var preview = DocumentPreview.Load(path, false, cancelled);
                if (preview != null || (cancelled != null && cancelled())) return preview;
                var fallback = TryGetShellBitmap(path, 2048);
                if (fallback != null) fallback.Tag = "thumbnail";
                return fallback;
            }
            byte[] bytes = null;
            try
            {
                bytes = ReadFileUnlocked(path);
                if (bytes == null || bytes.Length == 0) return null;
                var ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();

                // Native Windows Imaging Component path for WebP, AVIF, HEIC, HEIF, JXL (zero black libmpv fallback!)
                if (IsWicImageExt(path))
                {
                    return TryLoadBitmapViaWic(bytes, out isAnimated);
                }

                if (ext == ".ico")
                {
                    using (var ms = new MemoryStream(bytes))
                    using (var ico = new Icon(ms))
                        return ico.ToBitmap();
                }

                using (var ms = new MemoryStream(bytes))
                using (var img = Image.FromStream(ms, false, false))
                {
                    try
                    {
                        if (img.FrameDimensionsList != null && img.FrameDimensionsList.Length > 0)
                        {
                            var dim = new FrameDimension(img.FrameDimensionsList[0]);
                            if (img.GetFrameCount(dim) > 1) isAnimated = true;
                        }
                    }
                    catch { }

                    ApplyExifOrientation(img);
                    var bmp = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppPArgb);
                    bmp.SetResolution(96, 96);
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.DrawImage(img, 0, 0, img.Width, img.Height);
                    }
                    return bmp;
                }
            }
            catch
            {
                // Fallback to WIC if a file has mismatched extension (e.g., WebP bytes saved with .jpg extension!)
                if (bytes != null && bytes.Length > 0)
                    return TryLoadBitmapViaWic(bytes, out isAnimated);
                return null;
            }
        }

        public static byte[] GetImageResponseBytes(string path, out string mime, out bool thumbnail, Func<bool> cancelled)
        {
            thumbnail = false;
            mime = GetMimeType(path);
            if (!File.Exists(path)) return null;
            if (IsBrowserNativeImage(path))
            {
                return ReadFileUnlocked(path);
            }
            var jpeg = DocumentPreview.BrowserJpeg(path);
            if (jpeg != null) { mime = "image/jpeg"; return jpeg; }
            // Fallback for TIFF etc.: decode and serve as lossless PNG.
            bool anim;
            using (var bmp = LoadBitmapUnlocked(path, out anim, cancelled))
            {
                if (bmp == null || (cancelled != null && cancelled())) return null;
                thumbnail = object.Equals(bmp.Tag, "thumbnail");
                if (object.Equals(bmp.Tag, "opaque") && (long)bmp.Width * bmp.Height >= 1000000)
                {
                    mime = "image/bmp";
                    return BrowserBitmap(bmp);
                }
                if (string.Equals(Path.GetExtension(path), ".arw", StringComparison.OrdinalIgnoreCase))
                {
                    mime = "image/jpeg";
                    return EncodeJpeg(bmp, 96);
                }
                mime = "image/png";
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
        }

        // Local WebView2 can consume an uncompressed top-down BMP without re-encoding
        // a large opaque composite as PNG. Transparent images retain their alpha via PNG.
        private static byte[] BrowserBitmap(Bitmap bmp)
        {
            int length = checked(bmp.Width * bmp.Height * 4);
            var result = new byte[54 + length];
            using (var writer = new BinaryWriter(new MemoryStream(result)))
            {
                writer.Write((ushort)0x4d42);
                writer.Write(result.Length);
                writer.Write(0);
                writer.Write(54);
                writer.Write(40);
                writer.Write(bmp.Width);
                writer.Write(-bmp.Height);
                writer.Write((ushort)1);
                writer.Write((ushort)32);
                writer.Write(0);
                writer.Write(length);
            }
            var bits = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly,
                                    PixelFormat.Format32bppPArgb);
            try { Marshal.Copy(bits.Scan0, result, 54, length); }
            finally { bmp.UnlockBits(bits); }
            return result;
        }

        private static byte[] TryShellThumbnailJpeg(string path, int maxW, int maxH)
        {
            IShellItemImageFactory factory = null;
            IntPtr hbm = IntPtr.Zero;
            try
            {
                Guid iid = IID_IShellItemImageFactory;
                int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
                if (hr != 0 || factory == null) return null;

                var sz = new WinSize { cx = maxW, cy = maxH };
                // SIIGBF_BIGGERSIZEOK (0x01) | SIIGBF_THUMBNAILONLY (0x08) -> hits instant Windows Shell thumbnail cache!
                hr = factory.GetImage(sz, 0x09, out hbm);
                if (hr != 0 || hbm == IntPtr.Zero)
                {
                    // Fallback: SIIGBF_RESIZETOFIT (0x00) | SIIGBF_THUMBNAILONLY (0x08)
                    hr = factory.GetImage(sz, 0x08, out hbm);
                }
                if (hr != 0 || hbm == IntPtr.Zero) return null;

                using (var bmp = Image.FromHbitmap(hbm))
                    return EncodeJpeg(bmp, 80);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hbm != IntPtr.Zero) try { DeleteObject(hbm); } catch { }
                if (factory != null) try { Marshal.ReleaseComObject(factory); } catch { }
            }
        }

        private static byte[] TryExifThumbnailJpeg(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var img = Image.FromStream(fs, false, false))
                {
                    // 0x501B = PropertyTagThumbnailData (instant embedded JPEG preview inside DSLR/phone JPGs!)
                    if (!img.PropertyIdList.Contains(0x501B)) return null;
                    var prop = img.GetPropertyItem(0x501B);
                    if (prop == null || prop.Value == null || prop.Value.Length < 256) return null;
                    int orient = 1;
                    try
                    {
                        if (img.PropertyIdList.Contains(0x0112))
                        {
                            var op = img.GetPropertyItem(0x0112);
                            if (op != null && op.Value != null && op.Value.Length >= 2)
                                orient = BitConverter.ToUInt16(op.Value, 0);
                        }
                    }
                    catch { }
                    if (orient == 1) return prop.Value;
                    using (var ms = new MemoryStream(prop.Value))
                    using (var tb = Image.FromStream(ms, false, false))
                    {
                        ApplyExifOrientationValue(tb, orient);
                        return EncodeJpeg(tb, 80);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        internal static void ApplyExifOrientationValue(Image img, int orient)
        {
            RotateFlipType rf = RotateFlipType.RotateNoneFlipNone;
            switch (orient)
            {
                case 2: rf = RotateFlipType.RotateNoneFlipX; break;
                case 3: rf = RotateFlipType.Rotate180FlipNone; break;
                case 4: rf = RotateFlipType.Rotate180FlipX; break;
                case 5: rf = RotateFlipType.Rotate90FlipX; break;
                case 6: rf = RotateFlipType.Rotate90FlipNone; break;
                case 7: rf = RotateFlipType.Rotate270FlipX; break;
                case 8: rf = RotateFlipType.Rotate270FlipNone; break;
            }
            if (rf != RotateFlipType.RotateNoneFlipNone) img.RotateFlip(rf);
        }

        public static byte[] GetThumbnailBytes(string path, out string mime)
        {
            mime = "image/jpeg";
            if (!File.Exists(path)) return null;

            long ticks = 0;
            try { ticks = File.GetLastWriteTimeUtc(path).Ticks; } catch { }
            string key = path + "|" + ticks;

            lock (ThumbLock)
            {
                byte[] cached;
                if (ThumbCache.TryGetValue(key, out cached))
                    return cached;
            }

            byte[] result = null;
            ThumbSemaphore.Wait();
            try
            {
                // Double-check cache after acquiring semaphore
                lock (ThumbLock)
                {
                    byte[] cached;
                    if (ThumbCache.TryGetValue(key, out cached))
                        return cached;
                }

                // 1. Lightning-fast Windows Shell thumbnail cache (handles 25MP+ DSLR JPG, PNG, WebP, HEIC, AVIF in ~1ms!)
                if (DocumentPreview.Handles(path))
                {
                    using (var doc = DocumentPreview.Load(path, true))
                        if (doc != null) result = EncodeJpeg(doc, 84);
                }
                if (result == null) result = TryShellThumbnailJpeg(path, 160, 120);

                // 2. Embedded EXIF thumbnail inside camera JPEGs (~2ms, zero full-res decode!)
                if (result == null && IsGdiStaticDecodable(path))
                    result = TryExifThumbnailJpeg(path);

                // 3. Full GDI+ fallback only if both Shell cache & EXIF missed
                if (result == null && IsGdiStaticDecodable(path))
                {
                    try
                    {
                        bool anim;
                        using (var src = LoadBitmapUnlocked(path, out anim))
                        {
                            if (src != null)
                            {
                                int maxW = 148, maxH = 104;
                                double sc = Math.Min(1.0, Math.Min((double)maxW / src.Width, (double)maxH / src.Height));
                                int tw = Math.Max(1, (int)Math.Round(src.Width * sc));
                                int th = Math.Max(1, (int)Math.Round(src.Height * sc));
                                using (var dst = new Bitmap(tw, th, PixelFormat.Format24bppRgb))
                                {
                                    using (var g = Graphics.FromImage(dst))
                                    {
                                        g.Clear(Color.FromArgb(24, 24, 24));
                                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                        g.SmoothingMode = SmoothingMode.HighQuality;
                                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                                        g.DrawImage(src, 0, 0, tw, th);
                                    }
                                    result = EncodeJpeg(dst, 80);
                                }
                            }
                        }
                    }
                    catch { }
                }

                if (result == null && IsBrowserNativeImage(path))
                {
                    try
                    {
                        var fi = new FileInfo(path);
                        if (fi.Length < 8 * 1024 * 1024)
                        {
                            mime = GetMimeType(path);
                            return ReadFileUnlocked(path);
                        }
                    }
                    catch { }
                }
            }
            finally
            {
                ThumbSemaphore.Release();
            }

            if (result != null)
            {
                lock (ThumbLock)
                {
                    if (!ThumbCache.ContainsKey(key))
                    {
                        ThumbCache[key] = result;
                        ThumbLru.AddLast(key);
                        while (ThumbLru.Count > MaxThumbCache)
                        {
                            var oldest = ThumbLru.First.Value;
                            ThumbLru.RemoveFirst();
                            ThumbCache.Remove(oldest);
                        }
                    }
                }
            }
            return result;
        }

        public static void InvalidateThumbCache(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            lock (ThumbLock)
            {
                var toRemove = ThumbCache.Keys.Where(k => k.StartsWith(path + "|", StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var k in toRemove)
                {
                    ThumbCache.Remove(k);
                    ThumbLru.Remove(k);
                }
            }
        }

        public static ImageMetaInfo GetImageMeta(string path)
        {
            var meta = new ImageMetaInfo
            {
                path = path ?? "",
                name = string.IsNullOrEmpty(path) ? "" : Path.GetFileName(path),
                format = string.IsNullOrEmpty(path) ? "" : (Path.GetExtension(path) ?? "").TrimStart('.').ToUpperInvariant()
            };
            try
            {
                if (File.Exists(path))
                {
                    meta.fileSize = new FileInfo(path).Length;
                    if (DocumentPreview.Handles(path))
                        DocumentPreview.ReadInfo(path, meta);
                    else if (IsWicImageExt(path))
                    {
                        var bytes = ReadFileUnlocked(path);
                        TryReadWicMeta(bytes, meta);
                    }
                    else if (IsGdiStaticDecodable(path))
                    {
                        var bytes = ReadFileUnlocked(path);
                        try
                        {
                            using (var ms = new MemoryStream(bytes))
                            using (var img = Image.FromStream(ms, false, false))
                            {
                                int w = img.Width, h = img.Height;
                                try
                                {
                                    if (img.PropertyIdList.Contains(0x0112))
                                    {
                                        var prop = img.GetPropertyItem(0x0112);
                                        if (prop != null && prop.Value != null && prop.Value.Length >= 2)
                                        {
                                            int o = BitConverter.ToUInt16(prop.Value, 0);
                                            if (o >= 5 && o <= 8) { int tmp = w; w = h; h = tmp; }
                                        }
                                    }
                                }
                                catch { }
                                meta.width = w;
                                meta.height = h;
                                meta.pixelFormat = FormatPixelDepth(img.PixelFormat);
                            }
                        }
                        catch
                        {
                            TryReadWicMeta(bytes, meta);
                        }
                    }
                }
            }
            catch { }
            return meta;
        }

        private static string FormatPixelDepth(PixelFormat pf)
        {
            switch (pf)
            {
                case PixelFormat.Format32bppArgb:
                case PixelFormat.Format32bppPArgb: return "RGBA · 32-bit";
                case PixelFormat.Format24bppRgb: return "RGB · 24-bit";
                case PixelFormat.Format8bppIndexed: return "8-bit";
                case PixelFormat.Format48bppRgb: return "RGB · 48-bit";
                case PixelFormat.Format64bppArgb: return "RGBA · 64-bit";
                default: return Image.GetPixelFormatSize(pf) + "-bit";
            }
        }

        public static bool MoveToRecycleBin(string path)
        {
            if (DocumentPreview.Handles(path)) return false;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
            try
            {
                InvalidateThumbCache(path);
                var op = new SHFILEOPSTRUCT
                {
                    wFunc = FO_DELETE,
                    pFrom = path + "\0\0",
                    fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI)
                };
                int res = SHFileOperation(ref op);
                return res == 0 && !op.fAnyOperationsAborted && !File.Exists(path);
            }
            catch
            {
                return false;
            }
        }

        public static bool PrintImage(IWin32Window owner, string path, byte[] fallbackPngBytes)
        {
            Bitmap printBmp = null;
            try
            {
                if (fallbackPngBytes != null && fallbackPngBytes.Length > 0)
                {
                    using (var ms = new MemoryStream(fallbackPngBytes))
                    using (var tmp = Image.FromStream(ms))
                        printBmp = new Bitmap(tmp);
                }
                else if (File.Exists(path) && IsGdiStaticDecodable(path))
                {
                    bool anim;
                    printBmp = LoadBitmapUnlocked(path, out anim);
                }
                if (printBmp == null) return false;

                using (var doc = new PrintDocument())
                {
                    doc.DocumentName = Path.GetFileName(path);
                    doc.DefaultPageSettings.Landscape = printBmp.Width > printBmp.Height;
                    doc.PrintPage += delegate(object s, PrintPageEventArgs ev)
                    {
                        var area = ev.MarginBounds;
                        if (area.Width <= 0 || area.Height <= 0) area = ev.PageBounds;
                        double scale = Math.Min((double)area.Width / printBmp.Width, (double)area.Height / printBmp.Height);
                        int dw = (int)Math.Round(printBmp.Width * scale);
                        int dh = (int)Math.Round(printBmp.Height * scale);
                        int dx = area.X + (area.Width - dw) / 2;
                        int dy = area.Y + (area.Height - dh) / 2;
                        ev.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        ev.Graphics.DrawImage(printBmp, dx, dy, dw, dh);
                        ev.HasMorePages = false;
                    };

                    using (var dlg = new PrintDialog())
                    {
                        dlg.Document = doc;
                        dlg.UseEXDialog = true;
                        if (dlg.ShowDialog(owner) == DialogResult.OK)
                        {
                            doc.Print();
                            return true;
                        }
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                Program.LogError("PhotoTools.PrintImage", ex);
                MessageBox.Show(owner, "Не удалось распечатать изображение:\n" + ex.Message, "ЯйцеПлеер", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            finally
            {
                if (printBmp != null) printBmp.Dispose();
            }
        }

        public static bool ResizeAndSave(string srcPath, string dstPath, int targetW, int targetH, string format, int quality, byte[] fallbackSourceBytes)
        {
            if (DocumentPreview.Handles(srcPath) || DocumentPreview.Handles(dstPath)) return false;
            if (targetW < 1 || targetH < 1 || targetW > 16384 || targetH > 16384) return false;
            Bitmap src = null;
            try
            {
                if (fallbackSourceBytes != null && fallbackSourceBytes.Length > 0)
                {
                    using (var ms = new MemoryStream(fallbackSourceBytes))
                    using (var tmp = Image.FromStream(ms))
                        src = new Bitmap(tmp);
                }
                else
                {
                    bool anim;
                    src = LoadBitmapUnlocked(srcPath, out anim);
                }
                if (src == null) return false;

                string fmt = (format ?? "").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(fmt)) fmt = (Path.GetExtension(dstPath) ?? ".png").TrimStart('.').ToLowerInvariant();
                bool opaque = fmt == "jpg" || fmt == "jpeg" || fmt == "bmp";

                using (var dst = new Bitmap(targetW, targetH, opaque ? PixelFormat.Format24bppRgb : PixelFormat.Format32bppArgb))
                {
                    dst.SetResolution(96, 96);
                    using (var g = Graphics.FromImage(dst))
                    {
                        if (opaque) g.Clear(Color.White);
                        g.CompositingQuality = CompositingQuality.HighQuality;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        using (var ia = new ImageAttributes())
                        {
                            ia.SetWrapMode(WrapMode.TileFlipXY);
                            g.DrawImage(src, new Rectangle(0, 0, targetW, targetH), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
                        }
                    }
                    SaveBitmapAtomic(dst, dstPath, fmt, quality);
                }
                InvalidateThumbCache(dstPath);
                return true;
            }
            catch (Exception ex)
            {
                Program.LogError("PhotoTools.ResizeAndSave", ex);
                return false;
            }
            finally
            {
                if (src != null) src.Dispose();
            }
        }

        public static bool SaveDataUrlOrBytesAtomic(byte[] rawBytes, string dstPath, string format, int quality)
        {
            if (rawBytes == null || rawBytes.Length == 0 || string.IsNullOrWhiteSpace(dstPath) || DocumentPreview.Handles(dstPath)) return false;
            try
            {
                string fmt = (format ?? (Path.GetExtension(dstPath) ?? ".png").TrimStart('.')).ToLowerInvariant();
                if (fmt == "webp")
                {
                    // WebView2 canvas natively encodes high-quality WebP — write atomically as-is!
                    WriteBytesAtomic(rawBytes, dstPath);
                    InvalidateThumbCache(dstPath);
                    return true;
                }
                using (var ms = new MemoryStream(rawBytes))
                using (var img = Image.FromStream(ms))
                {
                    SaveBitmapAtomic(img, dstPath, fmt, quality);
                }
                InvalidateThumbCache(dstPath);
                return true;
            }
            catch (Exception ex)
            {
                Program.LogError("PhotoTools.SaveDataUrlOrBytesAtomic", ex);
                return false;
            }
        }

        private static void SaveBitmapAtomic(Image img, string dstPath, string fmt, int quality)
        {
            byte[] outBytes;
            if (fmt == "jpg" || fmt == "jpeg" || fmt == "jfif")
            {
                outBytes = EncodeJpeg(img, Math.Max(10, Math.Min(100, quality)));
            }
            else if (fmt == "bmp")
            {
                using (var ms = new MemoryStream()) { img.Save(ms, ImageFormat.Bmp); outBytes = ms.ToArray(); }
            }
            else if (fmt == "tif" || fmt == "tiff")
            {
                using (var ms = new MemoryStream()) { img.Save(ms, ImageFormat.Tiff); outBytes = ms.ToArray(); }
            }
            else
            {
                using (var ms = new MemoryStream()) { img.Save(ms, ImageFormat.Png); outBytes = ms.ToArray(); }
            }
            WriteBytesAtomic(outBytes, dstPath);
        }

        private static void WriteBytesAtomic(byte[] bytes, string dstPath)
        {
            string dir = Path.GetDirectoryName(dstPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = dstPath + ".yaytse_tmp";
            File.WriteAllBytes(tmp, bytes);
            if (File.Exists(dstPath))
            {
                try { File.Replace(tmp, dstPath, null); return; }
                catch
                {
                    File.Delete(dstPath);
                }
            }
            File.Move(tmp, dstPath);
        }

        private static byte[] EncodeJpeg(Image img, int quality)
        {
            var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using (var ms = new MemoryStream())
            {
                if (codec != null)
                {
                    using (var ep = new EncoderParameters(1))
                    {
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                        img.Save(ms, codec, ep);
                    }
                }
                else
                {
                    img.Save(ms, ImageFormat.Jpeg);
                }
                return ms.ToArray();
            }
        }

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        /// <summary>
        /// Ensures image file associations (Open With / Default Apps) are registered for users upgrading via auto-update.
        /// Only writes if YaytsePlayer was previously installed with file associations.
        /// </summary>
        public static void EnsureImageAssociationsIfInstalled(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
            try
            {
                using (var cap = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\YaytsePlayer\Capabilities\FileAssociations", true))
                {
                    if (cap == null) return;
                    if (cap.GetValue(".png") != null && cap.GetValue(".arw") != null && cap.GetValue(".psd") != null) return;

                    string installDir = Path.GetDirectoryName(exePath) ?? "";
                    string icoFile = Path.Combine(installDir, "assets", "icon.ico");
                    string iconVal = File.Exists(icoFile) ? ("\"" + icoFile + "\"") : ("\"" + exePath + "\",0");
                    string openCmd = "\"" + exePath + "\" \"%1\"";

                    using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\YaytsePlayer.Image"))
                    {
                        k.SetValue("", "Изображение ЯйцеПлеера");
                        k.SetValue("FriendlyTypeName", "Изображение ЯйцеПлеера");
                    }
                    using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\YaytsePlayer.Image\DefaultIcon"))
                        k.SetValue("", iconVal);
                    using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\YaytsePlayer.Image\shell\open"))
                        k.SetValue("FriendlyAppName", "ЯйцеПлеер");
                    using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\YaytsePlayer.Image\shell\open\command"))
                        k.SetValue("", openCmd);

                    using (var sup = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\YaytsePlayer.exe\SupportedTypes"))
                    {
                        foreach (var ext in QuickLookControl.ImageExts)
                        {
                            sup.SetValue(ext, "");
                            cap.SetValue(ext, "YaytsePlayer.Image");
                            using (var ow = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ext + @"\OpenWithProgids"))
                                ow.SetValue("YaytsePlayer.Image", "");
                        }
                    }
                    SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch { }
        }
    }
}
