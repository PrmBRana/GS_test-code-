using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace OpenBirdsOperation
{
    /// <summary>
    /// Live audio signal listener and multi-mode decoder (48 kHz 16-bit mono PCM).
    /// Simultaneously decodes:
    ///   - CW Morse (500-1000 Hz tone bank -> 5 ms/sample dBFS -> CwMorseDecoder)
    ///   - 1200 bd AFSK (Bell 202: 1200 Hz Mark / 2200 Hz Space, NRZ-I, HDLC/AX.25 CRC-16)
    ///   - 4800 bd & 9600 bd G3RUH baseband (flat discriminator audio -> G3ruhAx25Decoder)
    /// Supports Linux (parec / pw-record / arecord), Windows (winmm waveIn), and WAV files.
    /// </summary>
    public class AudioSignalDecoder : IDisposable
    {
        public const string DisplayPortName = "Audio Listener (1200/4800 GMSK + AFSK + CW)";
        public const int SampleRate = 48000;
        private const int CwBlockSamples = 240; // 5 ms @ 48 kHz = 200 Hz envelope rate

        public enum ListenMode
        {
            AutoAll = 0,
            Afsk1200 = 1,
            Gmsk1200 = 2,
            Gmsk4800 = 3,
            G3ruh9600 = 4,
            CwMorse = 5
        }

        public event Action<string> OnTextReceived;
        public event Action<RawAx25FrameRecord> OnAx25FrameDecoded;
        public event Action<int, string> OnSignalLevel;

        public volatile ListenMode Mode = ListenMode.AutoAll;
        public bool IsListening => running;
        public string ActiveBackend { get; private set; } = "None";
        public int LastAudioRssiDb { get; private set; } = -95;

        private volatile bool running = false;
        private Thread captureThread = null;
        private Process captureProcess = null;
        private readonly object lockObj = new object();

        // Decoders
        private readonly CwAudioDemod cwDemod;
        private readonly Afsk1200Decoder afsk1200;
        private readonly GmskBasebandDecoder gmsk1200;
        private readonly GmskBasebandDecoder gmsk4800;
        private readonly GmskBasebandDecoder gmsk9600;

        private long lastLevelEmitMs = 0;
        private long totalSamplesProcessed = 0;

        public AudioSignalDecoder()
        {
            cwDemod = new CwAudioDemod(EmitText);
            afsk1200 = new Afsk1200Decoder(df => HandleDecodedFrame(df, "AFSK-1200"));
            gmsk1200 = new GmskBasebandDecoder(40.0, df => HandleDecodedFrame(df, "GMSK-1200"));
            gmsk4800 = new GmskBasebandDecoder(10.0, df => HandleDecodedFrame(df, "GMSK-4800"));
            gmsk9600 = new GmskBasebandDecoder(5.0, df => HandleDecodedFrame(df, "GMSK-9600"));
        }

        public void Start(string deviceName = null)
        {
            Stop();
            running = true;
            captureThread = new Thread(() => CaptureLoop(deviceName))
            {
                IsBackground = true,
                Name = "AudioSignalListener"
            };
            captureThread.Start();
        }

        public void Stop()
        {
            running = false;
            lock (lockObj)
            {
                if (captureProcess != null)
                {
                    try
                    {
                        if (!captureProcess.HasExited) captureProcess.Kill();
                    }
                    catch { }
                    try { captureProcess.Dispose(); } catch { }
                    captureProcess = null;
                }
            }
            if (captureThread != null && captureThread.IsAlive)
            {
                try { captureThread.Join(500); } catch { }
            }
            captureThread = null;
            ActiveBackend = "Stopped";
        }

        public void Dispose()
        {
            Stop();
        }

        private void EmitText(string text)
        {
            var h = OnTextReceived;
            if (h != null && !string.IsNullOrEmpty(text))
            {
                h(text);
            }
        }

        private void HandleDecodedFrame(PlutoSdrLink.DecodedAx25Frame df, string sourceTag)
        {
            if (df == null) return;
            var rec = PlutoSdrLink.BuildRawAx25Record(df, LastAudioRssiDb, sourceTag);
            var fh = OnAx25FrameDecoded;
            if (fh != null && rec != null)
            {
                try { fh(rec); } catch { }
            }

            if (!df.CrcOk) return;
            string body = PlutoSdrLink.FormatRxFrame(df.BodyWithoutFcs, LastAudioRssiDb);
            if (!string.IsNullOrEmpty(body))
            {
                EmitText($"[{sourceTag}] " + body);
            }
        }

        /// <summary>
        /// Feed raw 48 kHz mono 16-bit PCM samples into the active decoders.
        /// </summary>
        public void FeedPcmSamples(short[] samples, int count)
        {
            if (samples == null || count <= 0) return;

            ListenMode mode = Mode;
            bool runCw = mode == ListenMode.AutoAll || mode == ListenMode.CwMorse;
            bool runAfsk1200 = mode == ListenMode.AutoAll || mode == ListenMode.Afsk1200;
            bool runGmsk1200 = mode == ListenMode.AutoAll || mode == ListenMode.Gmsk1200;
            bool runGmsk4800 = mode == ListenMode.AutoAll || mode == ListenMode.Gmsk4800;
            bool runGmsk9600 = mode == ListenMode.AutoAll || mode == ListenMode.G3ruh9600;

            double sumSq = 0.0;
            for (int i = 0; i < count; i++)
            {
                short s = samples[i];
                double norm = s / 32768.0;
                sumSq += norm * norm;

                if (runCw) cwDemod.FeedSample(norm);
                if (runAfsk1200) afsk1200.FeedSample(norm);
                if (runGmsk1200) gmsk1200.FeedSample(norm);
                if (runGmsk4800) gmsk4800.FeedSample(norm);
                if (runGmsk9600) gmsk9600.FeedSample(norm);
            }

            double rms = Math.Sqrt(sumSq / count);
            int rssiDb = (int)Math.Round(20.0 * Math.Log10(Math.Max(rms, 1e-6)));
            if (rssiDb < -110) rssiDb = -110;
            if (rssiDb > 0) rssiDb = 0;
            LastAudioRssiDb = rssiDb;

            totalSamplesProcessed += count;
            long nowMs = (totalSamplesProcessed * 1000L) / SampleRate;
            if (nowMs - lastLevelEmitMs >= 250)
            {
                lastLevelEmitMs = nowMs;
                OnSignalLevel?.Invoke(rssiDb, mode.ToString());
            }
        }

        /// <summary>
        /// Decode a 16-bit PCM WAV file (auto-resamples common sample rates to 48 kHz and mixes stereo to mono).
        /// </summary>
        public void DecodeWavFile(string wavPath)
        {
            if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
                throw new FileNotFoundException("WAV file not found.", wavPath);

            using (var fs = File.OpenRead(wavPath))
            using (var br = new BinaryReader(fs))
            {
                string riff = Encoding.ASCII.GetString(br.ReadBytes(4));
                if (riff != "RIFF") throw new InvalidDataException("Not a valid RIFF WAV file.");
                br.ReadInt32(); // file size
                string wave = Encoding.ASCII.GetString(br.ReadBytes(4));
                if (wave != "WAVE") throw new InvalidDataException("Not a valid WAVE file.");

                int channels = 1;
                int srcRate = SampleRate;
                int bitsPerSample = 16;
                byte[] pcmBytes = null;

                while (fs.Position + 8 <= fs.Length)
                {
                    string chunkId = Encoding.ASCII.GetString(br.ReadBytes(4));
                    int chunkSize = br.ReadInt32();
                    if (chunkSize < 0 || fs.Position + chunkSize > fs.Length) break;

                    if (chunkId == "fmt ")
                    {
                        ushort audioFmt = br.ReadUInt16();
                        channels = br.ReadUInt16();
                        srcRate = br.ReadInt32();
                        br.ReadInt32(); // byteRate
                        br.ReadUInt16(); // blockAlign
                        bitsPerSample = br.ReadUInt16();
                        int remaining = chunkSize - 16;
                        if (remaining > 0) br.ReadBytes(remaining);
                        if (audioFmt != 1 || bitsPerSample != 16)
                            throw new NotSupportedException($"Only 16-bit PCM WAV is supported (got fmt={audioFmt}, bits={bitsPerSample}).");
                    }
                    else if (chunkId == "data")
                    {
                        pcmBytes = br.ReadBytes(chunkSize);
                        break;
                    }
                    else
                    {
                        fs.Seek(chunkSize, SeekOrigin.Current);
                    }
                    if ((chunkSize & 1) != 0 && fs.Position < fs.Length) fs.Seek(1, SeekOrigin.Current);
                }

                if (pcmBytes == null || pcmBytes.Length < 2)
                    throw new InvalidDataException("WAV file has no audio data chunk.");

                int frameBytes = 2 * Math.Max(1, channels);
                int srcSamples = pcmBytes.Length / frameBytes;
                short[] mono = new short[srcSamples];
                for (int i = 0; i < srcSamples; i++)
                {
                    int off = i * frameBytes;
                    if (channels == 1)
                    {
                        mono[i] = BitConverter.ToInt16(pcmBytes, off);
                    }
                    else
                    {
                        int sum = 0;
                        for (int c = 0; c < channels; c++)
                            sum += BitConverter.ToInt16(pcmBytes, off + c * 2);
                        mono[i] = (short)(sum / channels);
                    }
                }

                EmitText($"[AUDIO WAV] Decoding {Path.GetFileName(wavPath)} ({srcRate} Hz, {channels}ch, {srcSamples / (double)srcRate:F2}s)...\r\n");

                if (srcRate != SampleRate && srcRate > 0)
                {
                    int dstLen = (int)((long)srcSamples * SampleRate / srcRate);
                    short[] resampled = new short[dstLen];
                    for (int i = 0; i < dstLen; i++)
                    {
                        double srcPos = (double)i * srcRate / SampleRate;
                        int idx = (int)srcPos;
                        double frac = srcPos - idx;
                        short s0 = mono[Math.Min(idx, srcSamples - 1)];
                        short s1 = mono[Math.Min(idx + 1, srcSamples - 1)];
                        resampled[i] = (short)(s0 + (s1 - s0) * frac);
                    }
                    mono = resampled;
                }

                const int chunk = 2400;
                short[] buf = new short[chunk];
                for (int off = 0; off < mono.Length; off += chunk)
                {
                    int n = Math.Min(chunk, mono.Length - off);
                    Array.Copy(mono, off, buf, 0, n);
                    FeedPcmSamples(buf, n);
                }

                // Pad 4.6s of silence so CW line idle flushes any trailing text
                short[] silence = new short[CwBlockSamples];
                for (int i = 0; i < 940; i++)
                {
                    cwDemod.FeedZeroBlock();
                }

                EmitText($"[AUDIO WAV] Finished decoding {Path.GetFileName(wavPath)}.\r\n");
            }
        }

        private void CaptureLoop(string deviceName)
        {
            bool isWindows = Environment.OSVersion.Platform == PlatformID.Win32NT;
            if (isWindows)
            {
                CaptureWindowsWaveIn();
                return;
            }

            // Linux: try parec (PulseAudio/PipeWire), pw-record, then arecord (ALSA)
            var candidates = new List<Tuple<string, string, string>>();
            string devArgParec = string.IsNullOrWhiteSpace(deviceName) ? "" : $"--device=\"{deviceName}\" ";
            candidates.Add(Tuple.Create("parec", $"{devArgParec}--format=s16le --rate={SampleRate} --channels=1 --raw --latency-msec=20", "PulseAudio/PipeWire (parec)"));
            candidates.Add(Tuple.Create("pw-record", $"--format=s16 --rate={SampleRate} --channels=1 -", "PipeWire (pw-record)"));
            string devArgAlsa = string.IsNullOrWhiteSpace(deviceName) ? "" : $"-D \"{deviceName}\" ";
            candidates.Add(Tuple.Create("arecord", $"{devArgAlsa}-f S16_LE -r {SampleRate} -c 1 -t raw -q -", "ALSA (arecord)"));

            foreach (var cand in candidates)
            {
                if (!running) break;
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = cand.Item1,
                        Arguments = cand.Item2,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    var proc = Process.Start(psi);
                    if (proc == null) continue;

                    lock (lockObj) { captureProcess = proc; }
                    ActiveBackend = cand.Item3;
                    EmitText($"[AUDIO LISTEN] Started via {ActiveBackend} @ {SampleRate} Hz (1200bd AFSK + CW Morse + 4800/9600bd G3RUH)\r\n");

                    Stream stdout = proc.StandardOutput.BaseStream;
                    byte[] rawBuf = new byte[CwBlockSamples * 2 * 4]; // 20 ms chunks (960 samples)
                    short[] samples = new short[rawBuf.Length / 2];
                    int carry = 0;

                    while (running && !proc.HasExited)
                    {
                        int n = stdout.Read(rawBuf, carry, rawBuf.Length - carry);
                        if (n <= 0) break;
                        int totalBytes = carry + n;
                        int sampleCount = totalBytes / 2;
                        for (int i = 0; i < sampleCount; i++)
                        {
                            samples[i] = (short)(rawBuf[i * 2] | (rawBuf[i * 2 + 1] << 8));
                        }
                        carry = totalBytes & 1;
                        if (carry == 1) rawBuf[0] = rawBuf[totalBytes - 1];

                        if (sampleCount > 0)
                        {
                            FeedPcmSamples(samples, sampleCount);
                        }
                    }

                    if (running)
                    {
                        string err = "";
                        try { err = proc.StandardError.ReadToEnd().Trim(); } catch { }
                        if (!string.IsNullOrEmpty(err))
                            EmitText($"[AUDIO LISTEN] {cand.Item1} exited: {err}\r\n");
                    }
                    return;
                }
                catch
                {
                    // Try next audio capture tool
                }
            }

            if (running)
            {
                ActiveBackend = "Unavailable";
                EmitText("[AUDIO LISTEN] Could not start Linux audio capture (install pulseaudio-utils 'parec' or alsa-utils 'arecord').\r\n");
                running = false;
            }
        }

        private void CaptureWindowsWaveIn()
        {
            const int numBufs = 4;
            const int bufSamples = CwBlockSamples * 4; // 20 ms
            const int bufBytes = bufSamples * 2;
            IntPtr hWaveIn = IntPtr.Zero;

            try
            {
                var fmt = new WaveFormatEx
                {
                    wFormatTag = 1,
                    nChannels = 1,
                    nSamplesPerSec = SampleRate,
                    nAvgBytesPerSec = SampleRate * 2,
                    nBlockAlign = 2,
                    wBitsPerSample = 16,
                    cbSize = 0
                };

                int res = WinMm.waveInOpen(out hWaveIn, -1, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
                if (res != 0 || hWaveIn == IntPtr.Zero)
                {
                    EmitText($"[AUDIO LISTEN] Windows waveInOpen failed (code {res}).\r\n");
                    running = false;
                    return;
                }

                ActiveBackend = "Windows WaveIn";
                EmitText($"[AUDIO LISTEN] Started via Windows WaveIn @ {SampleRate} Hz (1200bd AFSK + CW Morse + 4800/9600bd G3RUH)\r\n");

                IntPtr[] hdrPtrs = new IntPtr[numBufs];
                IntPtr[] dataPtrs = new IntPtr[numBufs];
                short[] samples = new short[bufSamples];

                for (int i = 0; i < numBufs; i++)
                {
                    dataPtrs[i] = Marshal.AllocHGlobal(bufBytes);
                    var hdr = new WaveHdr { lpData = dataPtrs[i], dwBufferLength = bufBytes };
                    hdrPtrs[i] = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WaveHdr)));
                    Marshal.StructureToPtr(hdr, hdrPtrs[i], false);
                    WinMm.waveInPrepareHeader(hWaveIn, hdrPtrs[i], Marshal.SizeOf(typeof(WaveHdr)));
                    WinMm.waveInAddBuffer(hWaveIn, hdrPtrs[i], Marshal.SizeOf(typeof(WaveHdr)));
                }

                WinMm.waveInStart(hWaveIn);

                int idx = 0;
                while (running)
                {
                    var hdr = (WaveHdr)Marshal.PtrToStructure(hdrPtrs[idx], typeof(WaveHdr));
                    if ((hdr.dwFlags & 1) != 0) // WHDR_DONE
                    {
                        int bytesRecorded = hdr.dwBytesRecorded;
                        if (bytesRecorded >= 2)
                        {
                            int cnt = bytesRecorded / 2;
                            Marshal.Copy(hdr.lpData, samples, 0, cnt);
                            FeedPcmSamples(samples, cnt);
                        }
                        hdr.dwFlags &= ~1;
                        Marshal.StructureToPtr(hdr, hdrPtrs[idx], false);
                        WinMm.waveInAddBuffer(hWaveIn, hdrPtrs[idx], Marshal.SizeOf(typeof(WaveHdr)));
                        idx = (idx + 1) % numBufs;
                    }
                    else
                    {
                        Thread.Sleep(5);
                    }
                }

                WinMm.waveInStop(hWaveIn);
                for (int i = 0; i < numBufs; i++)
                {
                    try { WinMm.waveInUnprepareHeader(hWaveIn, hdrPtrs[i], Marshal.SizeOf(typeof(WaveHdr))); } catch { }
                    try { Marshal.FreeHGlobal(hdrPtrs[i]); } catch { }
                    try { Marshal.FreeHGlobal(dataPtrs[i]); } catch { }
                }
            }
            catch (Exception ex)
            {
                EmitText($"[AUDIO LISTEN] Windows WaveIn error: {ex.Message}\r\n");
            }
            finally
            {
                if (hWaveIn != IntPtr.Zero)
                {
                    try { WinMm.waveInClose(hWaveIn); } catch { }
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveFormatEx
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHdr
        {
            public IntPtr lpData;
            public int dwBufferLength;
            public int dwBytesRecorded;
            public IntPtr dwUser;
            public int dwFlags;
            public int dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        private static class WinMm
        {
            [DllImport("winmm.dll")]
            public static extern int waveInOpen(out IntPtr phwi, int uDeviceID, ref WaveFormatEx lpFormat, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);
            [DllImport("winmm.dll")]
            public static extern int waveInPrepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);
            [DllImport("winmm.dll")]
            public static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, int cbwh);
            [DllImport("winmm.dll")]
            public static extern int waveInAddBuffer(IntPtr hwi, IntPtr pwh, int cbwh);
            [DllImport("winmm.dll")]
            public static extern int waveInStart(IntPtr hwi);
            [DllImport("winmm.dll")]
            public static extern int waveInStop(IntPtr hwi);
            [DllImport("winmm.dll")]
            public static extern int waveInClose(IntPtr hwi);
        }

        // ---- 1. CW Audio Tone Detector (500-1000 Hz Goertzel bank @ 5 ms / 200 Hz) ----

        private sealed class CwAudioDemod
        {
            private static readonly double[] FreqsHz = { 500, 600, 700, 800, 900, 1000 };
            private readonly double[] coeffs;
            private readonly double[] s1;
            private readonly double[] s2;
            private readonly PlutoSdrLink.CwMorseDecoder cwDecoder;
            private int blockIdx = 0;
            private long sampleMs = 0;

            public CwAudioDemod(Action<string> emit)
            {
                cwDecoder = new PlutoSdrLink.CwMorseDecoder(emit);
                coeffs = new double[FreqsHz.Length];
                s1 = new double[FreqsHz.Length];
                s2 = new double[FreqsHz.Length];
                for (int i = 0; i < FreqsHz.Length; i++)
                {
                    double w = 2.0 * Math.PI * FreqsHz[i] / SampleRate;
                    coeffs[i] = 2.0 * Math.Cos(w);
                }
            }

            public void FeedSample(double x)
            {
                for (int b = 0; b < coeffs.Length; b++)
                {
                    double s0 = x + coeffs[b] * s1[b] - s2[b];
                    s2[b] = s1[b];
                    s1[b] = s0;
                }

                blockIdx++;
                if (blockIdx >= CwBlockSamples)
                {
                    double maxMag = 0.0;
                    for (int b = 0; b < coeffs.Length; b++)
                    {
                        double p = s1[b] * s1[b] + s2[b] * s2[b] - coeffs[b] * s1[b] * s2[b];
                        if (p > 0.0)
                        {
                            double mag = (2.0 * Math.Sqrt(p)) / CwBlockSamples;
                            if (mag > maxMag) maxMag = mag;
                        }
                        s1[b] = 0.0;
                        s2[b] = 0.0;
                    }
                    blockIdx = 0;
                    sampleMs += 5;
                    int rssiDb = (int)Math.Round(20.0 * Math.Log10(Math.Max(maxMag, 1e-6)));
                    if (rssiDb < -110) rssiDb = -110;
                    if (rssiDb > 0) rssiDb = 0;
                    cwDecoder.Feed(rssiDb, sampleMs);
                }
            }

            public void FeedZeroBlock()
            {
                sampleMs += 5;
                cwDecoder.Feed(-105, sampleMs);
            }
        }

        // ---- 2. 1200 bd AFSK (Bell 202: 1200 Hz Mark / 2200 Hz Space) AX.25 Decoder ----

        public sealed class Afsk1200Decoder
        {
            private const int WindowLen = 40; // 48000 / 1200 = 40 samples/bit
            private const double StepMark = 2.0 * Math.PI * 1200.0 / SampleRate;
            private const double StepSpace = 2.0 * Math.PI * 2200.0 / SampleRate;

            private readonly double[] bufIm = new double[WindowLen];
            private readonly double[] bufQm = new double[WindowLen];
            private readonly double[] bufIs = new double[WindowLen];
            private readonly double[] bufQs = new double[WindowLen];
            private int bufIdx = 0;
            private double sumIm = 0, sumQm = 0, sumIs = 0, sumQs = 0;
            private double phiM = 0, phiS = 0;

            private double pllPhase = 0.0;
            private bool prevToneBit = false;
            private readonly HdlcAx25BitDecoder hdlc;

            public Afsk1200Decoder(Action<PlutoSdrLink.DecodedAx25Frame> onFrame)
            {
                hdlc = new HdlcAx25BitDecoder(onFrame);
            }

            public void FeedSample(double x)
            {
                double im = x * Math.Cos(phiM);
                double qm = x * Math.Sin(phiM);
                double @is = x * Math.Cos(phiS);
                double qs = x * Math.Sin(phiS);

                phiM += StepMark;
                if (phiM >= 2.0 * Math.PI) phiM -= 2.0 * Math.PI;
                phiS += StepSpace;
                if (phiS >= 2.0 * Math.PI) phiS -= 2.0 * Math.PI;

                sumIm += im - bufIm[bufIdx];
                sumQm += qm - bufQm[bufIdx];
                sumIs += @is - bufIs[bufIdx];
                sumQs += qs - bufQs[bufIdx];

                bufIm[bufIdx] = im;
                bufQm[bufIdx] = qm;
                bufIs[bufIdx] = @is;
                bufQs[bufIdx] = qs;
                bufIdx = (bufIdx + 1) % WindowLen;

                double markEnergy = sumIm * sumIm + sumQm * sumQm;
                double spaceEnergy = sumIs * sumIs + sumQs * sumQs;
                bool toneBit = markEnergy >= spaceEnergy;

                if (toneBit != prevToneBit)
                {
                    prevToneBit = toneBit;
                    pllPhase += (0.5 - pllPhase) * 0.25;
                }

                pllPhase += 1.0 / WindowLen;
                if (pllPhase >= 1.0)
                {
                    pllPhase -= 1.0;
                    hdlc.FeedRawBit(toneBit ? (byte)1 : (byte)0);
                }
            }
        }

        // ---- 3. 1200 / 4800 / 9600 bd GMSK Baseband Audio Decoder (G3RUH + raw NRZ-I HDLC) ----

        private sealed class GmskBasebandDecoder
        {
            private readonly double samplesPerBit;
            private readonly PlutoSdrLink.G3ruhAx25Decoder g3ruh;
            private readonly HdlcAx25BitDecoder rawHdlc;
            private readonly Action<PlutoSdrLink.DecodedAx25Frame> onFrame;
            private double dcOffset = 0.0;
            private double pllPhase = 0.0;
            private bool prevBit = false;
            private int packBuf = 0;
            private int packCnt = 0;
            private readonly byte[] singleByte = new byte[1];

            public GmskBasebandDecoder(double samplesPerBit, Action<PlutoSdrLink.DecodedAx25Frame> onFrame)
            {
                this.samplesPerBit = samplesPerBit;
                this.onFrame = onFrame;
                this.g3ruh = new PlutoSdrLink.G3ruhAx25Decoder(false, null);
                this.rawHdlc = new HdlcAx25BitDecoder(onFrame);
            }

            public void FeedSample(double x)
            {
                dcOffset += (x - dcOffset) * 0.002;
                double y = x - dcOffset;
                bool bit = y >= 0.0;

                if (bit != prevBit)
                {
                    prevBit = bit;
                    pllPhase += (0.5 - pllPhase) * 0.25;
                }

                pllPhase += 1.0 / samplesPerBit;
                if (pllPhase >= 1.0)
                {
                    pllPhase -= 1.0;
                    byte rxBit = bit ? (byte)1 : (byte)0;
                    rawHdlc.FeedRawBit(rxBit);

                    packBuf = (packBuf << 1) | rxBit;
                    packCnt++;
                    if (packCnt == 8)
                    {
                        singleByte[0] = (byte)packBuf;
                        packBuf = 0;
                        packCnt = 0;
                        var frames = g3ruh.FeedBytesDetailed(singleByte, 1);
                        for (int i = 0; i < frames.Count; i++)
                        {
                            onFrame?.Invoke(frames[i]);
                        }
                    }
                }
            }
        }

        // ---- Shared HDLC / NRZ-I / AX.25 Bit-Level Frame Extractor ----

        private sealed class HdlcAx25BitDecoder
        {
            private readonly Action<PlutoSdrLink.DecodedAx25Frame> onFrame;
            private byte prevNrzi = 0;
            private bool inFrame = false;
            private int ones = 0;
            private int bitBuf = 0;
            private int bitCnt = 0;
            private readonly List<byte> frameBytes = new List<byte>(256);

            public HdlcAx25BitDecoder(Action<PlutoSdrLink.DecodedAx25Frame> onFrame)
            {
                this.onFrame = onFrame;
            }

            public void FeedRawBit(byte rxBit)
            {
                byte hdlcBit = (byte)(rxBit == prevNrzi ? 1 : 0);
                prevNrzi = rxBit;

                if (hdlcBit == 0)
                {
                    if (ones == 6)
                    {
                        if (inFrame && bitCnt == 7 && frameBytes.Count >= 18)
                        {
                            byte[] candidate = frameBytes.ToArray();
                            ushort calc = PlutoSdrLink.Crc16X25(candidate, 0, candidate.Length - 2);
                            ushort rxFcsLe = (ushort)(candidate[candidate.Length - 2] | (candidate[candidate.Length - 1] << 8));
                            ushort rxFcsBe = (ushort)((candidate[candidate.Length - 2] << 8) | candidate[candidate.Length - 1]);
                            if (calc == rxFcsLe || calc == rxFcsBe)
                            {
                                byte[] body = new byte[candidate.Length - 2];
                                Buffer.BlockCopy(candidate, 0, body, 0, body.Length);
                                onFrame?.Invoke(new PlutoSdrLink.DecodedAx25Frame
                                {
                                    RawOnAirBytes = candidate,
                                    RawBodyWithFcs = candidate,
                                    BodyWithoutFcs = body,
                                    RxFcs = calc == rxFcsLe ? rxFcsLe : rxFcsBe,
                                    CalcFcs = calc,
                                    CrcOk = true
                                });
                            }
                        }
                        inFrame = true;
                        ones = 0;
                        bitBuf = 0;
                        bitCnt = 0;
                        frameBytes.Clear();
                        return;
                    }
                    else if (ones == 5)
                    {
                        ones = 0;
                        return;
                    }
                    ones = 0;
                }
                else
                {
                    ones++;
                    if (ones >= 7)
                    {
                        inFrame = false;
                        frameBytes.Clear();
                        bitBuf = 0;
                        bitCnt = 0;
                        return;
                    }
                }

                if (!inFrame) return;

                bitBuf |= (hdlcBit << bitCnt);
                bitCnt++;
                if (bitCnt == 8)
                {
                    frameBytes.Add((byte)bitBuf);
                    bitBuf = 0;
                    bitCnt = 0;
                    if (frameBytes.Count > 330)
                    {
                        inFrame = false;
                        frameBytes.Clear();
                    }
                }
            }
        }
    }
}
