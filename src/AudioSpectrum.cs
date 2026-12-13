using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace YaytsePlayer
{
    /// <summary>
    /// Captures ONLY this process's own audio output via Windows 10/11 WASAPI Process Loopback
    /// and computes a real 32-band logarithmic FFT spectrum + RMS loudness at ~35 fps.
    /// </summary>
    public sealed class AudioSpectrumEngine : IDisposable
    {
        private const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = "VAD\\Process_Loopback";
        private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
        private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
        private const int FftSize = 2048;
        private const int BandCount = 32;
        private const int SampleRate = 48000;

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
        {
            public uint TargetProcessId;
            public uint ProcessLoopbackMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIOCLIENT_ACTIVATION_PARAMS
        {
            public uint ActivationType;
            public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BLOB { public uint cbSize; public IntPtr pBlobData; }

        [StructLayout(LayoutKind.Explicit)]
        private struct PROPVARIANT
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public BLOB blob;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAgileObject { }

        [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceCompletionHandler
        {
            void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
        }

        [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceAsyncOperation
        {
            void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);
            int GetBufferSize(out uint pNumBufferFrames);
            int GetStreamLatency(out long phnsLatency);
            int GetCurrentPadding(out uint pNumPaddingFrames);
            int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
            int GetMixFormat(out IntPtr ppDeviceFormat);
            int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            int Start();
            int Stop();
            int Reset();
            int SetEventHandle(IntPtr eventHandle);
            int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClient
        {
            int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            int ReleaseBuffer(uint NumFramesRead);
            int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        [DllImport("mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
        private static extern void ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            [In] ref Guid riid,
            IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);

        private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public int Hr;
            public object Result;
            public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
            {
                try { op.GetActivateResult(out Hr, out Result); }
                catch (Exception ex) { Hr = Marshal.GetHRForException(ex); }
                Done.Set();
            }
        }

        private readonly float[] _ring = new float[FftSize];
        private int _ringPos = 0;
        private readonly double[] _hann = new double[FftSize];
        private readonly double[] _re = new double[FftSize];
        private readonly double[] _im = new double[FftSize];
        private readonly double[] _smooth = new double[BandCount];
        private readonly double[] _bandBinPos = new double[BandCount + 1];

        private Thread _thread;
        private volatile bool _running = false;
        private readonly object _ctrlLock = new object();

        public event Action<int[], int> SpectrumReady;

        public AudioSpectrumEngine()
        {
            for (int i = 0; i < FftSize; i++)
                _hann[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1)));

            // Logarithmic frequency bands from ~48 Hz to ~15,000 Hz (23.4 Hz/bin at 2048 FFT)
            double minFreq = 48.0;
            double maxFreq = 15000.0;
            double maxBin = FftSize / 2 - 2;
            for (int b = 0; b <= BandCount; b++)
            {
                double f = minFreq * Math.Pow(maxFreq / minFreq, (double)b / BandCount);
                double bin = f * FftSize / SampleRate;
                _bandBinPos[b] = Math.Max(1.0, Math.Min(maxBin, bin));
            }
        }

        public void Start()
        {
            lock (_ctrlLock)
            {
                if (_running) return;
                _running = true;
                _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "AudioSpectrumFFT" };
                _thread.SetApartmentState(ApartmentState.MTA);
                _thread.Start();
            }
        }

        public void Stop()
        {
            lock (_ctrlLock)
            {
                _running = false;
            }
        }

        private void CaptureLoop()
        {
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IntPtr pBlob = IntPtr.Zero, pPv = IntPtr.Zero, pWfx = IntPtr.Zero;

            try
            {
                var actParams = new AUDIOCLIENT_ACTIVATION_PARAMS
                {
                    ActivationType = 1,
                    ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
                    {
                        TargetProcessId = (uint)Process.GetCurrentProcess().Id,
                        ProcessLoopbackMode = 0
                    }
                };
                int pSize = Marshal.SizeOf(actParams);
                pBlob = Marshal.AllocCoTaskMem(pSize);
                Marshal.StructureToPtr(actParams, pBlob, false);

                var pv = new PROPVARIANT { vt = 65, blob = new BLOB { cbSize = (uint)pSize, pBlobData = pBlob } };
                pPv = Marshal.AllocCoTaskMem(Marshal.SizeOf(pv));
                Marshal.StructureToPtr(pv, pPv, false);

                var iidClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
                var handler = new CompletionHandler();
                IActivateAudioInterfaceAsyncOperation op;
                ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, ref iidClient, pPv, handler, out op);
                if (!handler.Done.Wait(2500) || handler.Hr != 0 || handler.Result == null)
                    return;

                client = (IAudioClient)handler.Result;
                var wfx = new WAVEFORMATEX
                {
                    wFormatTag = 3, // IEEE_FLOAT
                    nChannels = 2,
                    nSamplesPerSec = SampleRate,
                    wBitsPerSample = 32,
                    nBlockAlign = 8,
                    nAvgBytesPerSec = SampleRate * 8,
                    cbSize = 0
                };
                pWfx = Marshal.AllocCoTaskMem(Marshal.SizeOf(wfx));
                Marshal.StructureToPtr(wfx, pWfx, false);

                int hr = client.Initialize(
                    0,
                    AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                    300000,
                    0,
                    pWfx,
                    IntPtr.Zero
                );
                if (hr != 0) return;

                var iidCap = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
                object capObj;
                if (client.GetService(ref iidCap, out capObj) != 0 || capObj == null) return;
                capture = (IAudioCaptureClient)capObj;
                if (client.Start() != 0) return;

                float[] tmp = new float[8192];
                int lastEmit = Environment.TickCount;
                int lastAudioTick = unchecked(Environment.TickCount - 1000);
                double smoothRms = 0;
                bool sentIdleZero = false;

                while (_running)
                {
                    uint pktFrames;
                    while (_running && capture.GetNextPacketSize(out pktFrames) == 0 && pktFrames > 0)
                    {
                        IntPtr dataPtr;
                        uint numFrames, flags;
                        ulong devPos, qpcPos;
                        if (capture.GetBuffer(out dataPtr, out numFrames, out flags, out devPos, out qpcPos) != 0)
                            break;

                        try
                        {
                            bool silent = (flags & 0x2) != 0;
                            if (silent || dataPtr == IntPtr.Zero)
                            {
                                int count = (int)Math.Min(numFrames, FftSize);
                                for (int i = 0; i < count; i++)
                                {
                                    _ring[_ringPos] = 0f;
                                    _ringPos = (_ringPos + 1) & (FftSize - 1);
                                }
                            }
                            else
                            {
                                int floats = (int)(numFrames * 2);
                                if (floats > tmp.Length) tmp = new float[floats];
                                Marshal.Copy(dataPtr, tmp, 0, floats);
                                float pktPeak = 0f;
                                for (int i = 0; i < numFrames; i++)
                                {
                                    float mono = 0.5f * (tmp[i * 2] + tmp[i * 2 + 1]);
                                    float a = mono < 0f ? -mono : mono;
                                    if (a > pktPeak) pktPeak = a;
                                    _ring[_ringPos] = mono;
                                    _ringPos = (_ringPos + 1) & (FftSize - 1);
                                }
                                if (pktPeak > 1e-5f)
                                {
                                    lastAudioTick = Environment.TickCount;
                                    sentIdleZero = false;
                                }
                            }
                        }
                        finally
                        {
                            capture.ReleaseBuffer(numFrames);
                        }
                    }

                    int now = Environment.TickCount;
                    if (unchecked(now - lastEmit) >= 26)
                    {
                        lastEmit = now;
                        bool fresh = unchecked(now - lastAudioTick) <= 95;
                        if (!fresh)
                        {
                            Array.Clear(_ring, 0, _ring.Length);
                        }
                        double rms;
                        bool anyNonZero;
                        var outBands = ComputeBands(fresh, out rms, out anyNonZero);
                        smoothRms = rms > smoothRms ? (smoothRms * 0.40 + rms * 0.60) : (smoothRms * 0.74 + rms * 0.26);
                        if (smoothRms < 0.005) smoothRms = 0.0;
                        int rmsInt = (int)Math.Round(Math.Min(100.0, smoothRms * 100.0));

                        if (anyNonZero || rmsInt > 0 || !sentIdleZero)
                        {
                            if (!anyNonZero && rmsInt == 0) sentIdleZero = true;
                            var ev = SpectrumReady;
                            if (ev != null) ev(outBands, rmsInt);
                        }
                    }

                    Thread.Sleep(10);
                }
            }
            catch { }
            finally
            {
                try { if (client != null) client.Stop(); } catch { }
                try { if (capture != null) Marshal.ReleaseComObject(capture); } catch { }
                try { if (client != null) Marshal.ReleaseComObject(client); } catch { }
                if (pWfx != IntPtr.Zero) Marshal.FreeCoTaskMem(pWfx);
                if (pPv != IntPtr.Zero) Marshal.FreeCoTaskMem(pPv);
                if (pBlob != IntPtr.Zero) Marshal.FreeCoTaskMem(pBlob);
            }
        }

        private int[] ComputeBands(bool hasFreshAudio, out double rmsNorm, out bool anyNonZero)
        {
            anyNonZero = false;
            if (!hasFreshAudio)
            {
                rmsNorm = 0.0;
                var dec = new int[BandCount];
                for (int b = 0; b < BandCount; b++)
                {
                    _smooth[b] *= 0.72;
                    if (_smooth[b] < 0.008) _smooth[b] = 0.0;
                    dec[b] = (int)Math.Round(_smooth[b] * 100.0);
                    if (dec[b] > 0) anyNonZero = true;
                }
                return dec;
            }

            double sumSq = 0.0;
            for (int i = 0; i < FftSize; i++)
            {
                float s = _ring[(_ringPos + i) & (FftSize - 1)];
                sumSq += s * s;
                _re[i] = s * _hann[i];
                _im[i] = 0.0;
            }

            double rms = Math.Sqrt(sumSq / FftSize);
            rmsNorm = Math.Max(0.0, Math.Min(1.0, rms * 5.0));

            if (rms < 1e-5)
            {
                var dec = new int[BandCount];
                for (int b = 0; b < BandCount; b++)
                {
                    _smooth[b] *= 0.74;
                    if (_smooth[b] < 0.008) _smooth[b] = 0.0;
                    dec[b] = (int)Math.Round(_smooth[b] * 100.0);
                    if (dec[b] > 0) anyNonZero = true;
                }
                return dec;
            }

            FftInPlace(_re, _im);

            var result = new int[BandCount];
            double normScale = 2.0 / FftSize;
            int maxBin = FftSize / 2 - 1;
            for (int b = 0; b < BandCount; b++)
            {
                double loF = _bandBinPos[b];
                double hiF = _bandBinPos[b + 1];
                int lo = (int)Math.Floor(loF);
                int hi = (int)Math.Ceiling(hiF);
                if (lo < 1) lo = 1;
                if (hi > maxBin) hi = maxBin;

                double energy = 0.0;
                if (hi - lo <= 1)
                {
                    // Linear interpolation between adjacent FFT bins for razor-sharp low-end resolution
                    double midF = 0.5 * (loF + hiF);
                    int k0 = Math.Max(1, Math.Min(maxBin - 1, (int)Math.Floor(midF)));
                    double frac = midF - k0;
                    double m0 = Math.Sqrt(_re[k0] * _re[k0] + _im[k0] * _im[k0]) * normScale;
                    double m1 = Math.Sqrt(_re[k0 + 1] * _re[k0 + 1] + _im[k0 + 1] * _im[k0 + 1]) * normScale;
                    energy = m0 * (1.0 - frac) + m1 * frac;
                }
                else
                {
                    double peak = 0.0, sum = 0.0;
                    int cnt = 0;
                    for (int k = lo; k <= hi; k++)
                    {
                        double mag = Math.Sqrt(_re[k] * _re[k] + _im[k] * _im[k]) * normScale;
                        if (mag > peak) peak = mag;
                        sum += mag;
                        cnt++;
                    }
                    double avg = cnt > 0 ? sum / cnt : 0.0;
                    energy = 0.65 * peak + 0.35 * avg;
                }

                // Gentle perceptual treble tilt (+6 dB towards highs so vocals & cymbals stay balanced with bass)
                double tilt = 1.0 + (b / (double)BandCount) * 2.1;
                double db = 20.0 * Math.Log10(energy * tilt + 1e-6);
                double val = (db + 64.0) / 52.0;
                if (val < 0.0) val = 0.0;
                if (val > 1.0) val = 1.0;
                val = Math.Pow(val, 1.12);

                _smooth[b] = val > _smooth[b]
                    ? (_smooth[b] * 0.28 + val * 0.72)
                    : (_smooth[b] * 0.72 + val * 0.28);

                result[b] = (int)Math.Round(_smooth[b] * 100.0);
                if (result[b] > 0) anyNonZero = true;
            }

            return result;
        }

        private static void FftInPlace(double[] re, double[] im)
        {
            int n = re.Length;
            int j = 0;
            for (int i = 1; i < n; i++)
            {
                int bit = n >> 1;
                while ((j & bit) != 0) { j ^= bit; bit >>= 1; }
                j ^= bit;
                if (i < j)
                {
                    double tr = re[i]; re[i] = re[j]; re[j] = tr;
                    double ti = im[i]; im[i] = im[j]; im[j] = ti;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2.0 * Math.PI / len;
                double wlenRe = Math.Cos(ang);
                double wlenIm = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double wRe = 1.0, wIm = 0.0;
                    int half = len >> 1;
                    for (int k = 0; k < half; k++)
                    {
                        int u = i + k;
                        int v = u + half;
                        double vRe = re[v] * wRe - im[v] * wIm;
                        double vIm = re[v] * wIm + im[v] * wRe;
                        re[v] = re[u] - vRe;
                        im[v] = im[u] - vIm;
                        re[u] += vRe;
                        im[u] += vIm;
                        double nextRe = wRe * wlenRe - wIm * wlenIm;
                        wIm = wRe * wlenIm + wIm * wlenRe;
                        wRe = nextRe;
                    }
                }
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
