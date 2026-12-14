using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;

namespace YaytsePlayer
{
    // Preview only. Never hand a layered document or a camera negative to an image writer.
    internal static class DocumentPreview
    {
        private static readonly SemaphoreSlim DecodeSlots = new SemaphoreSlim(2);
        private const int MaxJpegBytes = 48 * 1024 * 1024;

        public static bool Handles(string path)
        {
            string ext = Path.GetExtension(path);
            return string.Equals(ext, ".arw", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".psd", StringComparison.OrdinalIgnoreCase);
        }

        private static FileStream Open(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 32768, FileOptions.None);
        }

        public static Bitmap Load(string path, bool thumbnail, Func<bool> cancelled = null)
        {
            while (!DecodeSlots.Wait(50))
                if (cancelled != null && cancelled()) return null;
            try
            {
                if (cancelled != null && cancelled()) return null;
                using (var file = Open(path))
                {
                    if (string.Equals(Path.GetExtension(path), ".arw", StringComparison.OrdinalIgnoreCase))
                    {
                        var raw = new SonyRaw(file);
                        return raw.Preview(thumbnail);
                    }
                    var psd = new Photoshop(file);
                    return psd.Preview(thumbnail, cancelled);
                }
            }
            catch (Exception) { return null; }
            finally { DecodeSlots.Release(); }
        }

        public static byte[] BrowserJpeg(string path)
        {
            if (!string.Equals(Path.GetExtension(path), ".arw", StringComparison.OrdinalIgnoreCase)) return null;
            try { using (var file = Open(path)) return new SonyRaw(file).OriginalJpeg(); }
            catch (Exception) { return null; }
        }

        public static void ReadInfo(string path, ImageMetaInfo meta)
        {
            using (var file = Open(path))
            {
                if (string.Equals(Path.GetExtension(path), ".arw", StringComparison.OrdinalIgnoreCase))
                {
                    var raw = new SonyRaw(file);
                    raw.SetInfo(meta);
                }
                else
                {
                    var psd = new Photoshop(file);
                    psd.SetInfo(meta);
                }
            }
        }

        private static void ReadAll(Stream s, byte[] buf, int count)
        {
            int pos = 0;
            while (pos < count)
            {
                int n = s.Read(buf, pos, count - pos);
                if (n <= 0) throw new EndOfStreamException();
                pos += n;
            }
        }

        private static int ByteFrom(Stream s)
        {
            int n = s.ReadByte();
            if (n < 0) throw new EndOfStreamException();
            return n;
        }

        private static int Big16(Stream s) { return (ByteFrom(s) << 8) | ByteFrom(s); }
        private static long Big32(Stream s) { return ((long)Big16(s) << 16) | (uint)Big16(s); }

        private static long EndOfBlock(Stream s, long size)
        {
            if (size < 0 || size > s.Length - s.Position) throw new InvalidDataException();
            return s.Position + size;
        }

        private static Bitmap ReadJpeg(Stream file, long start, long size, int orientation, bool thumb)
        {
            if (start < 0 || size < 4 || size > MaxJpegBytes || start > file.Length - size) return null;
            file.Position = start;
            if (Big16(file) != 0xffd8) return null;
            file.Position = start;
            var bytes = new byte[(int)size];
            ReadAll(file, bytes, bytes.Length);
            using (var buffer = new MemoryStream(bytes, false))
            using (var src = Image.FromStream(buffer, false, false))
            {
                if (src.Width < 1 || src.Height < 1 || (long)src.Width * src.Height > 100000000) return null;
                double scale = Math.Min(1, (thumb ? 200.0 : 8000.0) / Math.Max(src.Width, src.Height));
                var bmp = new Bitmap(Math.Max(1, (int)Math.Round(src.Width * scale)),
                                     Math.Max(1, (int)Math.Round(src.Height * scale)), PixelFormat.Format32bppPArgb);
                try
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.InterpolationMode = InterpolationMode.Bilinear;
                        g.DrawImage(src, new Rectangle(0, 0, bmp.Width, bmp.Height), 0, 0,
                                    src.Width, src.Height, GraphicsUnit.Pixel);
                    }
                    PhotoTools.ApplyExifOrientationValue(bmp, orientation);
                    return bmp;
                }
                catch { bmp.Dispose(); throw; }
            }
        }

        // Standard TIFF IFD chains, including SubIFDs. Sony puts orientation in IFD0.
        private sealed class SonyRaw
        {
            private readonly Stream file;
            private readonly bool little;
            private int orientation = 1;
            private readonly List<Jpeg> images = new List<Jpeg>();
            private readonly Queue<long> directories = new Queue<long>();
            private readonly HashSet<long> visited = new HashSet<long>();

            private sealed class Jpeg
            {
                public long Start, Length;
                public int Width, Height;
                public long Pixels { get { return (long)Width * Height; } }
            }

            private int Word()
            {
                int a = ByteFrom(file), b = ByteFrom(file);
                return little ? a | (b << 8) : (a << 8) | b;
            }

            private long DWord()
            {
                long a = Word(), b = Word();
                return little ? a | (b << 16) : (a << 16) | b;
            }

            public SonyRaw(Stream stream)
            {
                file = stream;
                int magic = Big16(file);
                little = magic == 0x4949;
                if ((!little && magic != 0x4d4d) || Word() != 42) throw new InvalidDataException();
                directories.Enqueue(DWord());
                while (directories.Count > 0 && visited.Count < 32)
                {
                    long pos = directories.Dequeue();
                    if (pos < 8 || pos > file.Length - 6 || !visited.Add(pos)) continue;
                    file.Position = pos;
                    int count = Word();
                    if (count > 2048 || file.Position + count * 12L + 4 > file.Length) continue;
                    long jpeg = 0, length = 0, strip = 0, stripLength = 0, compression = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int tag = Word(), kind = Word();
                        long n = DWord();
                        long end = file.Position + 4;
                        long val = kind == 3 && n == 1 ? Word() : DWord();
                        if (tag == 0x014a && (kind == 4 || kind == 13) && n > 1 && n <= 32 &&
                            val >= 8 && val <= file.Length - 4 * n)
                        {
                            file.Position = val;
                            for (int j = 0; j < n && directories.Count < 64; j++) directories.Enqueue(DWord());
                        }
                        file.Position = end;
                        if (n != 1 || (kind != 3 && kind != 4 && kind != 13)) continue;
                        switch (tag)
                        {
                            case 0x0112: if (visited.Count == 1 && val >= 1 && val <= 8) orientation = (int)val; break;
                            case 0x014a: if (directories.Count < 64) directories.Enqueue(val); break;
                            case 0x0201: jpeg = val; break;
                            case 0x0202: length = val; break;
                            case 0x0111: strip = val; break;
                            case 0x0117: stripLength = val; break;
                            case 0x0103: compression = val; break;
                        }
                    }
                    directories.Enqueue(DWord());
                    AddJpeg(jpeg, length);
                    if (compression == 6 || compression == 7) AddJpeg(strip, stripLength);
                }
                images.Sort(delegate(Jpeg a, Jpeg b) { return b.Pixels.CompareTo(a.Pixels); });
            }

            private void AddJpeg(long start, long length)
            {
                if (start < 8 || length < 10 || length > MaxJpegBytes || start > file.Length - length) return;
                file.Position = start;
                if (Big16(file) != 0xffd8) return;
                long end = start + length;
                for (int i = 0; i < 128 && file.Position + 4 <= end; i++)
                {
                    if (ByteFrom(file) != 0xff) break;
                    int marker = ByteFrom(file);
                    while (marker == 0xff && file.Position < end) marker = ByteFrom(file);
                    if (marker == 0xda || marker == 0xd9 || file.Position + 2 > end) break;
                    int len = Big16(file);
                    if (len < 2 || file.Position + len - 2 > end) break;
                    if (marker >= 0xc0 && marker <= 0xc3 && len >= 8)
                    {
                        ByteFrom(file);
                        int h = Big16(file), w = Big16(file);
                        if (w > 0 && h > 0 && (long)w * h <= 100000000)
                            images.Add(new Jpeg { Start = start, Length = length, Width = w, Height = h });
                        return;
                    }
                    file.Position += len - 2;
                }
            }

            public void SetInfo(ImageMetaInfo meta)
            {
                meta.pixelFormat = "Sony RAW · JPEG";
                if (images.Count == 0) return;
                meta.width = orientation >= 5 ? images[0].Height : images[0].Width;
                meta.height = orientation >= 5 ? images[0].Width : images[0].Height;
            }

            public byte[] OriginalJpeg()
            {
                if (images.Count == 0 || orientation != 1) return null;
                var jpg = images[0];
                file.Position = jpg.Start;
                var jpeg = new byte[(int)jpg.Length];
                ReadAll(file, jpeg, jpeg.Length);
                return jpeg;
            }

            public Bitmap Preview(bool thumb)
            {
                for (int i = 0; i < images.Count; i++)
                {
                    var jpg = images[thumb ? images.Count - i - 1 : i];
                    if (thumb && Math.Max(jpg.Width, jpg.Height) < 120 && i < images.Count - 1) continue;
                    try
                    {
                        var result = ReadJpeg(file, jpg.Start, jpg.Length, orientation, thumb);
                        if (result != null) return result;
                    }
                    catch (Exception) { }
                }
                return null;
            }
        }

        // Read only the composite and the image resource directory. Layers may be gigabytes.
        private sealed class Photoshop
        {
            private readonly Stream file;
            private readonly int width, height, depth, mode, channels;
            private long thumbStart, thumbSize, dataStart;
            private bool merged = true, alpha, reverseThumb;
            private byte[] palette;

            public Photoshop(Stream stream)
            {
                file = stream;
                if (Big32(file) != 0x38425053 || Big16(file) != 1) throw new InvalidDataException();
                file.Position = 12;
                channels = Big16(file);
                height = checked((int)Big32(file));
                width = checked((int)Big32(file));
                depth = Big16(file);
                mode = Big16(file);
                if (width < 1 || height < 1 || width > 30000 || height > 30000 ||
                    channels < 1 || channels > 56) throw new InvalidDataException();
            }

            public void SetInfo(ImageMetaInfo meta)
            {
                meta.width = width;
                meta.height = height;
                string model = mode == 3 ? "RGB" : mode == 4 ? "CMYK" : mode == 1 ? "Gray" :
                    mode == 2 ? "Indexed" : mode == 9 ? "Lab" : "PSD";
                meta.pixelFormat = model + " · " + depth + "-bit";
            }

            private void LocateImage()
            {
                long colourEnd = EndOfBlock(file, Big32(file));
                if (mode == 2 && colourEnd - file.Position >= 768)
                {
                    palette = new byte[768];
                    ReadAll(file, palette, 768);
                }
                file.Position = colourEnd;
                long end = EndOfBlock(file, Big32(file));
                for (int i = 0; i < 8192 && file.Position + 12 <= end; i++)
                {
                    if (Big32(file) != 0x3842494d) break; // 8BIM
                    int id = Big16(file);
                    int nameSize = ByteFrom(file);
                    file.Position += nameSize | 1;
                    if (file.Position + 4 > end) break;
                    long size = Big32(file), next = file.Position + size + (size & 1);
                    if (next > end) break;
                    if ((id == 1036 || id == 1033) && size > 28 && Big32(file) == 1)
                    {
                        thumbStart = file.Position + 24;
                        thumbSize = size - 28;
                        reverseThumb = id == 1033;
                    }
                    else if (id == 1057 && size >= 5)
                    {
                        Big32(file);
                        merged = ByteFrom(file) != 0;
                    }
                    file.Position = next;
                }
                file.Position = end;
                dataStart = EndOfBlock(file, Big32(file));
                if (file.Position + 6 <= dataStart)
                {
                    long layerSize = Big32(file);
                    if (layerSize >= 2 && layerSize <= dataStart - file.Position)
                        alpha = Big16(file) >= 0x8000;
                }
            }

            private Bitmap Thumbnail(bool small)
            {
                if (thumbSize == 0) return null;
                try
                {
                    var bmp = ReadJpeg(file, thumbStart, thumbSize, 1, small);
                    if (bmp == null) return null;
                    if (reverseThumb && (long)bmp.Width * bmp.Height < 1000000)
                    {
                        for (int y = 0; y < bmp.Height; y++)
                            for (int x = 0; x < bmp.Width; x++)
                            {
                                Color c = bmp.GetPixel(x, y);
                                bmp.SetPixel(x, y, Color.FromArgb(c.B, c.G, c.R));
                            }
                    }
                    bmp.Tag = "thumbnail";
                    return bmp;
                }
                catch (Exception) { return null; }
            }

            public Bitmap Preview(bool small, Func<bool> cancelled)
            {
                try { LocateImage(); }
                catch (Exception) { return Thumbnail(small); }
                if (!merged) return Thumbnail(small);
                if (small)
                {
                    var thumb = Thumbnail(true);
                    if (thumb != null) return thumb;
                }
                try { return Composite(small, cancelled); }
                catch (OperationCanceledException) { return null; }
                catch (Exception) { return Thumbnail(small); }
            }

            // Composite channels are planar. Sample only the rows and columns needed for a
            // bounded preview, so a huge canvas cannot force a full-size RGBA allocation.
            private Bitmap Composite(bool small, Func<bool> cancelled)
            {
                int colourCount = mode == 3 ? 3 : mode == 4 ? 4 : mode == 1 || mode == 2 || mode == 0 ? 1 : 0;
                if (colourCount == 0 || channels < colourCount || (mode == 2 && palette == null) ||
                    (depth != 8 && depth != 16 && depth != 32 && !(depth == 1 && mode == 0)))
                    throw new InvalidDataException();
                bool useAlpha = alpha && channels > colourCount;
                int planes = colourCount + (useAlpha ? 1 : 0);
                double scale = Math.Min(1, (small ? 180.0 : 8192.0) / Math.Max(width, height));
                scale = Math.Min(scale, Math.Sqrt(24000000.0 / ((long)width * height)));
                int w = Math.Max(1, (int)Math.Round(width * scale));
                int h = Math.Max(1, (int)Math.Round(height * scale));
                int stride = (width * depth + 7) / 8;
                file.Position = dataStart;
                int compression = Big16(file);
                if (compression > 3 || (compression == 3 && depth == 1)) throw new InvalidDataException();
                int[] lengths = null;
                if (compression == 1)
                {
                    lengths = new int[channels * height];
                    long required = 0;
                    for (int i = 0; i < lengths.Length; i++)
                    {
                        lengths[i] = Big16(file);
                        required += lengths[i];
                    }
                    EndOfBlock(file, required);
                }
                else if (compression == 0)
                    EndOfBlock(file, (long)channels * height * stride);
                else
                {
                    // .NET Framework DeflateStream expects a raw DEFLATE payload.
                    int header = Big16(file);
                    if ((header & 0x0f00) != 0x0800 || (header & 0x20) != 0 || header % 31 != 0 ||
                        (long)planes * height * stride > 768L * 1024 * 1024)
                        throw new InvalidDataException();
                }

                var scan = new byte[stride];
                var packed = compression == 1 ? new byte[65535] : null;
                var pixels = new byte[w * h * 4];
                var xMap = new int[w];
                for (int x = 0; x < w; x++) xMap[x] = (2 * x + 1) * width / (2 * w);
                using (var inflate = compression >= 2 ? new DeflateStream(file, CompressionMode.Decompress, true) : null)
                {
                    for (int c = 0; c < planes; c++)
                    {
                        int dy = 0;
                        bool isAlpha = c == colourCount;
                        for (int y = 0; y < height; y++)
                        {
                            if ((y & 31) == 0 && cancelled != null && cancelled()) throw new OperationCanceledException();
                            bool needed = dy < h && (2 * dy + 1) * height / (2 * h) == y;
                            int len = lengths == null ? stride : lengths[c * height + y];
                            if (!needed && inflate == null) { file.Position += len; continue; }
                            if (compression == 1)
                            {
                                ReadAll(file, packed, len);
                                Unpack(packed, len, scan);
                            }
                            else ReadAll((Stream)inflate ?? file, scan, stride);
                            if (!needed) continue;
                            if (compression == 3) UndoPrediction(scan, depth);
                            int dest = dy++ * w * 4;
                            for (int x = 0; x < w; x++, dest += 4)
                            {
                                int ix = xMap[x];
                                int v = depth == 8 ? scan[ix] : depth == 16 ? scan[2 * ix] :
                                        depth == 1 ? ((scan[ix >> 3] & (128 >> (ix & 7))) == 0 ? 255 : 0) :
                                        FloatPixel(scan, ix, width, compression == 3, isAlpha);
                                if (isAlpha)
                                {
                                    // Photoshop stores the RGB composite matted against white.
                                    pixels[dest + 3] = (byte)v;
                                    for (int k = 0; k < 3; k++)
                                        pixels[dest + k] = (byte)Math.Max(0, pixels[dest + k] - (255 - v));
                                    continue;
                                }
                                if (c == 0) pixels[dest + 3] = 255;
                                if (mode == 0 || mode == 1)
                                    pixels[dest] = pixels[dest + 1] = pixels[dest + 2] = (byte)v;
                                else if (mode == 2)
                                {
                                    pixels[dest] = palette[512 + v];
                                    pixels[dest + 1] = palette[256 + v];
                                    pixels[dest + 2] = palette[v];
                                }
                                else if (c == 3) // Inverted CMYK channels in Photoshop documents.
                                {
                                    for (int k = 0; k < 3; k++)
                                        pixels[dest + k] = (byte)((pixels[dest + k] * v + 127) / 255);
                                }
                                else pixels[dest + 2 - c] = (byte)v;
                            }
                        }
                    }
                }
                var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                try
                {
                    var bits = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                    try { Marshal.Copy(pixels, 0, bits.Scan0, pixels.Length); }
                    finally { bmp.UnlockBits(bits); }
                    if (!useAlpha) bmp.Tag = "opaque";
                    return bmp;
                }
                catch { bmp.Dispose(); throw; }
            }

            [StructLayout(LayoutKind.Explicit)]
            private struct FloatBits
            {
                [FieldOffset(0)] public int Bits;
                [FieldOffset(0)] public float Value;
            }

            private static int FloatPixel(byte[] row, int x, int w, bool planar, bool alpha)
            {
                int i = planar ? x : x * 4, step = planar ? w : 1;
                var val = new FloatBits { Bits = (row[i] << 24) | (row[i + step] << 16)
                                                  | (row[i + 2 * step] << 8) | row[i + 3 * step] };
                double f = val.Value;
                if (f >= 1) return 255;
                if (!(f > 0)) return 0;
                if (!alpha) f = f <= 0.0031308 ? 12.92 * f : 1.055 * Math.Pow(f, 1.0 / 2.4) - 0.055;
                return (int)(f * 255 + 0.5);
            }

            private static void UndoPrediction(byte[] row, int depth)
            {
                if (depth == 16)
                {
                    int value = 0;
                    for (int i = 0; i < row.Length; i += 2)
                    {
                        value = (value + (row[i] << 8) + row[i + 1]) & 65535;
                        row[i] = (byte)(value >> 8);
                        row[i + 1] = (byte)value;
                    }
                }
                else
                {
                    for (int i = 1; i < row.Length; i++) row[i] = (byte)(row[i] + row[i - 1]);
                }
            }

            private static void Unpack(byte[] packed, int length, byte[] output)
            {
                int i = 0, j = 0;
                while (j < output.Length && i < length)
                {
                    int code = packed[i++];
                    if (code == 128) continue;
                    if (code < 128)
                    {
                        int count = code + 1;
                        if (i + count > length || j + count > output.Length) throw new InvalidDataException();
                        Buffer.BlockCopy(packed, i, output, j, count);
                        i += count;
                        j += count;
                    }
                    else
                    {
                        int count = 257 - code;
                        if (i >= length || j + count > output.Length) throw new InvalidDataException();
                        byte b = packed[i++];
                        for (int n = 0; n < count; n++) output[j++] = b;
                    }
                }
                if (j != output.Length) throw new InvalidDataException();
            }
        }
    }
}
