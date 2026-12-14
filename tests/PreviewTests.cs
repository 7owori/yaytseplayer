using System;
using System.IO;
using System.IO.Compression;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;

namespace YaytsePlayer
{
    // Tests use disposable file fixtures only. No shell integration or installation is required.
    internal static class PreviewTests
    {
        private static void Check(bool ok, string description)
        {
            if (!ok) throw new Exception(description);
            Console.WriteLine("OK  " + description);
        }

        private static void U16(BinaryWriter w, int val) { w.Write((byte)(val >> 8)); w.Write((byte)val); }
        private static void U32(BinaryWriter w, int val) { U16(w, val >> 16); U16(w, val); }

        private static byte[] Jpeg(int width, int height)
        {
            using (var buffer = new MemoryStream())
            using (var img = new Bitmap(width, height))
            {
                using (var g = Graphics.FromImage(img)) g.Clear(Color.OrangeRed);
                img.Save(buffer, ImageFormat.Jpeg);
                return buffer.ToArray();
            }
        }

        private static void IFD(BinaryWriter w, int pos, int count, int next, int orient)
        {
            w.Write((ushort)3);
            w.Write((ushort)274); w.Write((ushort)3); w.Write(1); w.Write(orient);
            w.Write((ushort)513); w.Write((ushort)4); w.Write(1); w.Write(pos);
            w.Write((ushort)514); w.Write((ushort)4); w.Write(1); w.Write(count);
            w.Write(next);
        }

        private static void Camera(string name)
        {
            var a = Jpeg(40,20);
            var b = Jpeg(320,180);
            using (var w = new BinaryWriter(File.Create(name)))
            {
                w.Write((ushort)0x4949); w.Write((ushort)42); w.Write(8);
                IFD(w, 92, a.Length, 50, 6);
                IFD(w, 92+a.Length, b.Length, 8, 1); // cyclic next pointer must terminate
                w.Write(a); w.Write(b);
            }
            using (var img = DocumentPreview.Load(name,false))
                Check(img != null && img.Width == 180 && img.Height == 320,"ARW selects largest JPEG and applies portrait orientation");
            Check(DocumentPreview.BrowserJpeg(name) == null, "rotated JPEG is not served uncorrected");
            Check(PhotoTools.GetImageMeta(name).height == 320, "ARW header metadata");
        }

        private static void Header(BinaryWriter w, int depth, int channels)
        {
            U32(w,0x38425053); U16(w,1); w.Write(new byte[6]);
            U16(w,channels); U32(w,1); U32(w,2); U16(w,depth); U16(w,3); U32(w,0);
        }

        private static void Photoshop(string name, int scheme, int depth)
        {
            using (var w = new BinaryWriter(File.Create(name)))
            {
                Header(w,depth,3);
                U32(w,0); U32(w,0); U16(w,scheme);
                var pixels = new byte[] { 200, 35, 40, 120, 110, 75 };
                if (scheme == 3)
                    for (int i=1;i<6;i+=2) pixels[i] = unchecked((byte)(pixels[i]-pixels[i-1]));
                var data = depth==16 ? pixels.SelectMany(v=>new byte[]{v,0}).ToArray() : pixels;
                if (scheme == 0) w.Write(data);
                if (scheme == 1)
                {
                    int n=data.Length/3;
                    for(int i=0;i<3;i++) U16(w,n+1);
                    for(int i=0;i<3;i++) {w.Write((byte)(n-1));w.Write(data,i*n,n);}
                }
                if (scheme >= 2)
                {
                    U16(w,0x789c);
                    using(var z=new DeflateStream(w.BaseStream, CompressionMode.Compress,true))
                        z.Write(data,0,data.Length);
                    int a=1,b=0;
                    foreach(byte v in data){a=(a+v)%65521;b=(b+a)%65521;}
                    U16(w,b); U16(w,a);
                }
            }
            using (var img = DocumentPreview.Load(name,false))
                Check(img != null && img.GetPixel(0,0).ToArgb() == Color.FromArgb(200,40,110).ToArgb()
                    && img.GetPixel(1,0).ToArgb() == Color.FromArgb(35,120,75).ToArgb(),
                    "PSD compression " + scheme + " at " + depth + " bits");
        }

        private static void Thumbnail(string name)
        {
            byte[] jpg = Jpeg(160,90);
            using (var w = new BinaryWriter(File.Create(name)))
            {
                Header(w,8,3);
                U32(w,18+40+jpg.Length+(jpg.Length & 1));
                U32(w,0x3842494d); U16(w,1057); U16(w,0); U32(w,5);
                U32(w,1); U16(w,0); // hasRealMergedData = false
                U32(w,0x3842494d); U16(w,1036); U16(w,0); U32(w,28+jpg.Length);
                U32(w,1); U32(w,160); U32(w,90); U32(w,480); U32(w,43200);
                U32(w,jpg.Length); U16(w,24); U16(w,1); w.Write(jpg);
                if ((jpg.Length&1)!=0) w.Write((byte)0);
                U32(w,0);
            }
            using (var img = DocumentPreview.Load(name,false))
                Check(img != null && img.Width == 160 && object.Equals(img.Tag,"thumbnail"),"PSD without composite uses tagged resource thumbnail");
        }

        private static void Alpha(string name)
        {
            using (var w = new BinaryWriter(File.Create(name)))
            {
                Header(w,8,4);
                U32(w,0); U32(w,6); U32(w,2); U16(w,65535);
                U16(w,1);
                for(int c=0;c<4;c++)U16(w,3);
                w.Write(new byte[]{1,255,255,1,127,255,1,127,255,1,128,0});
            }
            using (var img = DocumentPreview.Load(name,false))
                Check(img != null && img.GetPixel(0,0).A == 128 && img.GetPixel(0,0).R >= 254
                    && img.GetPixel(0,0).G == 0 && img.GetPixel(1,0).A == 0, "PSD merged transparency and white matte");
        }

        [STAThread]
        public static void Main()
        {
            string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
            string arw=root+".ARW", psd=root+".PsD";
            try
            {
                Check(QuickLookControl.IsSupportedMedia(arw) && QuickLookControl.IsImageExt(psd),"case-independent discovery");
                Camera(arw);
                for(int i=0;i<4;i++){ Photoshop(psd,i,8); Photoshop(psd,i,16); }
                Alpha(psd);
                Thumbnail(psd);
                var original = File.ReadAllBytes(psd);
                Check(!PhotoTools.SaveDataUrlOrBytesAtomic(new byte[]{1,2,3},psd,"webp",90)
                    && !PhotoTools.ResizeAndSave(arw,psd,10,10,"png",90,null)
                    && File.ReadAllBytes(psd).SequenceEqual(original),"no writes to document files");
                File.WriteAllBytes(arw,new byte[]{73,73,42,0,255,255,255,255});
                File.WriteAllBytes(psd,original.Take(35).ToArray());
                Check(DocumentPreview.Load(psd,false)==null && DocumentPreview.Load(arw,false)==null, "truncated documents rejected");
                Check(DocumentPreview.Load(psd,false,delegate{return true;})==null, "cancelled selection ignored");
            }
            finally { File.Delete(arw); File.Delete(psd); }
        }
    }
}
