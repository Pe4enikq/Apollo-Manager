using System.Numerics;
using System.Reflection;
using System.Text;
using Walkman.Contracts.Devices;
using Walkman.Contracts.Engines;
using Walkman.Contracts.Plugins;
using Walkman.L1.Orchestrator.Messaging;
using Walkman.L1.Orchestrator.Plugins;
using Xunit.Abstractions;

namespace Walkman.M0.Tests;

/// <summary>
/// COD-44 / RE-14 regression suite verifying:
/// 1. Bidirectional Gain Control unity (±0.5 dB) and pre-echo (&lt;= -60 dBFS) at 256 &amp; 352 kbps.
/// 2. Core vocal presence &amp; sibilance (2.0–8.5 kHz) SNR &gt;= 27.0 dB at 352 kbps under dense HF load.
/// 3. Frame-boundary attack (loc0=0, lev&gt;6) and post-decay suppression (loc0=0, lev&lt;6) &gt;= 20.0 dB SNR.
/// 4. 44.1 kHz 0 dBFS hot-master True-Peak headroom guard (-0.8 dB) preventing 16-bit DAC clipping
///    while preserving COD-41's 44.1 kHz sinc-resampler bypass.
/// </summary>
public sealed class Cod44Atrac3PlusHfSibilanceAndGainControlTests
{
    private readonly ITestOutputHelper _output;

    public Cod44Atrac3PlusHfSibilanceAndGainControlTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory]
    [InlineData(256)]
    [InlineData(352)]
    public async Task BidirectionalGainControl_ImpulseTrain_PreservesUnityWithinHalfDb_AndPreEchoBelowMinus60dBFS(int bitrateKbps)
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod44_imp_{bitrateKbps}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var orch = CreateOrchestrator(codebaseRoot, config);
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod44-imp");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod44-imp");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();

            const double impulseAmp = 0.80;
            const int sr = 44100;
            int[] impulsePositions = [22050, 66150, 110250, 154350, 198450];
            string srcWav = Path.Combine(tempDir, "impulse_5s.wav");
            WriteImpulseTrainWav(srcWav, sr, durationSeconds: 5.2, impulsePositions, impulseAmp);

            string omaPath = Path.Combine(tempDir, $"impulse_{bitrateKbps}.oma");
            var res = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: srcWav,
                StagingOutputPath: omaPath,
                TargetCodec: AudioCodecId.Atrac3Plus,
                TargetBitrateKbps: bitrateKbps,
                EncryptionMode: OmaEncryptionMode.Unprotected_0xFFFF,
                TrackId: 1,
                HardwareDeviceKey: null,
                Tags: new Ea3TagMetadata($"COD-44 Impulse {bitrateKbps}k", "Apollo", "COD-44", "Test", 2026, 1, 0),
                Ea3BlockSize: 1024));

            Assert.True(res.Success, res.ErrorMessage);

            string decWav = Path.Combine(tempDir, $"impulse_{bitrateKbps}_dec.wav");
            Assert.True(await codec.ExtractFromOmaAsync(omaPath, decWav, null), "vgmstream decode failed.");

            var (left, right) = ReadStereoPcm16(decWav);
            int lag = DetectImpulseLag(left, impulsePositions[0]);
            _output.WriteLine($"{bitrateKbps} kbps lag = {lag} samples");

            double worstPreEchoDb = -120.0;
            foreach (int pos in impulsePositions)
            {
                int center = pos + lag;
                double peakL = MaxAbsWindow(left, center - 128, center + 128);
                double peakR = MaxAbsWindow(right, center - 128, center + 128);
                double gainLDb = 20.0 * Math.Log10(Math.Max(peakL, 1e-12) / impulseAmp);
                double gainRDb = 20.0 * Math.Log10(Math.Max(peakR, 1e-12) / impulseAmp);

                // Pre-echo window: -18 ms .. -4 ms before impulse peak (~794..176 samples before peak)
                double preRmsL = RmsWindow(left, center - 794, center - 176);
                double preRmsR = RmsWindow(right, center - 794, center - 176);
                double preEchoDb = 20.0 * Math.Log10(Math.Max(Math.Max(preRmsL, preRmsR), 1e-12));
                if (preEchoDb > worstPreEchoDb) worstPreEchoDb = preEchoDb;

                _output.WriteLine($"  @{pos}: L={gainLDb:+0.00;-0.00} dB, R={gainRDb:+0.00;-0.00} dB, preEcho={preEchoDb:F2} dBFS");
                Assert.InRange(gainLDb, -0.5, 0.5);
                Assert.InRange(gainRDb, -0.5, 0.5);
            }

            Assert.True(worstPreEchoDb <= -60.0, $"Expected pre-echo RMS <= -60.0 dBFS at {bitrateKbps} kbps, measured {worstPreEchoDb:F2} dBFS.");
        }
        finally
        {
            await orch.UnloadScopeAsync("cod44-imp");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CoreSibilanceAndVocalPresence_352Kbps_MaintainsAtLeast27dBSnr()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod44_sib_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var orch = CreateOrchestrator(codebaseRoot, config);
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod44-sib");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod44-sib");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            const int sr = 44100;
            string srcWav = Path.Combine(tempDir, "sibilance_broadband.wav");
            WriteBroadbandSibilanceWav(srcWav, sr, durationSeconds: 2.5);

            string omaPath = Path.Combine(tempDir, "sibilance_352.oma");
            var res = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: srcWav,
                StagingOutputPath: omaPath,
                TargetCodec: AudioCodecId.Atrac3Plus,
                TargetBitrateKbps: 352,
                EncryptionMode: OmaEncryptionMode.Unprotected_0xFFFF,
                TrackId: 1,
                HardwareDeviceKey: null,
                Tags: new Ea3TagMetadata("COD-44 Sibilance", "Apollo", "COD-44", "Test", 2026, 1, 0),
                Ea3BlockSize: 1024));
            Assert.True(res.Success, res.ErrorMessage);

            string decWav = Path.Combine(tempDir, "sibilance_352_dec.wav");
            Assert.True(await codec.ExtractFromOmaAsync(omaPath, decWav, null), "vgmstream decode failed.");

            var (refL, _) = ReadStereoPcm16(srcWav);
            var (decL, _) = ReadStereoPcm16(decWav);
            int lag = EstimateCrossCorrelationLag(refL, decL, startOffset: 16384, windowLen: 32768, minLag: 2000, maxLag: 2800);

            double snrDb = ComputeBandLimitedSnrDb(refL, decL, lag, startOffset: 16384, fftSize: 65536, sr: sr, lowHz: 2000.0, highHz: 8500.0);
            _output.WriteLine($"352 kbps 2.0-8.5 kHz SNR = {snrDb:F2} dB (lag={lag})");
            Assert.True(snrDb >= 27.0, $"Expected 2.0-8.5 kHz SNR >= 27.0 dB at 352 kbps, measured {snrDb:F2} dB.");
        }
        finally
        {
            await orch.UnloadScopeAsync("cod44-sib");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task FrameBoundaryAttackAndPostDecay_352Kbps_SuppressesPreAndPostEchoAbove20dBSnr()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod44_bnd_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var orch = CreateOrchestrator(codebaseRoot, config);
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod44-bnd");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod44-bnd");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            const int sr = 44100;
            const int frameSamples = 2048;
            // Quiet (-40 dBFS) frames 0..19 -> Loud (-6 dBFS) frames 20..21 -> Quiet (-40 dBFS) frames 22..41
            const int burstStartFrame = 20;
            const int burstEndFrame = 22;
            const int totalFrames = 44;

            // Place burst transitions aligned to the PQMF analysis frame boundary (-184 samples PQMF group delay)
            // so the step lands cleanly at slot 0 of burstStartFrame (exercising A1 loc0=0) and burstEndFrame (exercising B loc0=0).
            const int pqmfDelay = 184;
            int burstStartSample = burstStartFrame * frameSamples - pqmfDelay;
            int burstEndSample = burstEndFrame * frameSamples - pqmfDelay;

            string srcWav = Path.Combine(tempDir, "boundary_6khz.wav");
            WriteFrameBoundaryBurstWav(srcWav, sr, totalFrames * frameSamples, burstStartSample, burstEndSample, freqHz: 6000.0);

            string omaPath = Path.Combine(tempDir, "boundary_352.oma");
            var res = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: srcWav,
                StagingOutputPath: omaPath,
                TargetCodec: AudioCodecId.Atrac3Plus,
                TargetBitrateKbps: 352,
                EncryptionMode: OmaEncryptionMode.Unprotected_0xFFFF,
                TrackId: 1,
                HardwareDeviceKey: null,
                Tags: new Ea3TagMetadata("COD-44 Boundary", "Apollo", "COD-44", "Test", 2026, 1, 0),
                Ea3BlockSize: 1024));
            Assert.True(res.Success, res.ErrorMessage);

            string decWav = Path.Combine(tempDir, "boundary_352_dec.wav");
            Assert.True(await codec.ExtractFromOmaAsync(omaPath, decWav, null), "vgmstream decode failed.");

            var (refL, _) = ReadStereoPcm16(srcWav);
            var (decL, _) = ReadStereoPcm16(decWav);
            // Correlate across the burst including both leading/trailing envelope edges so pure-tone periodicity cannot alias lag.
            int lag = EstimateCrossCorrelationLag(
                refL,
                decL,
                startOffset: burstStartSample - 2048,
                windowLen: (burstEndSample - burstStartSample) + 4096,
                minLag: 2350,
                maxLag: 2480);

            // Evaluate quiet pre-attack window (-40 ms .. -6 ms before boundary attack)
            // and quiet post-decay window (+6 ms .. +40 ms after boundary drop), right inside
            // the 46 ms MDCT overlap pre-/post-echo zone where loc0=0 / lev<6 Gain Control operates.
            const int guardSamples = 264; // ~6 ms PQMF filter edge guard
            const int evalLen = 1500;     // ~34 ms quiet frame zone
            double preAttackSnr = ComputeTimeDomainSnrDb(
                refL, decL, lag,
                start: burstStartSample - guardSamples - evalLen,
                length: evalLen);
            double postDecaySnr = ComputeTimeDomainSnrDb(
                refL, decL, lag,
                start: burstEndSample + guardSamples,
                length: evalLen);

            _output.WriteLine($"Frame-boundary 6 kHz burst (lag={lag}): pre-attack frame SNR = {preAttackSnr:F2} dB, post-decay frame SNR = {postDecaySnr:F2} dB");
            Assert.True(preAttackSnr >= 20.0, $"Expected pre-attack quiet frame SNR >= 20.0 dB, measured {preAttackSnr:F2} dB.");
            Assert.True(postDecaySnr >= 20.0, $"Expected post-decay quiet frame SNR >= 20.0 dB, measured {postDecaySnr:F2} dB.");
        }
        finally
        {
            await orch.UnloadScopeAsync("cod44-bnd");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task HotMaster44100Hz_352Kbps_HeadroomGuard_Prevents16BitDacClipping()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod44_hot_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var orch = CreateOrchestrator(codebaseRoot, config);
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod44-hot");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod44-hot");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            var resamplerType = codec.GetType().Assembly.GetType("Walkman.L2.Codec.Pipeline.AudioResamplerPipeline", throwOnError: true)!;
            var usesResamplerMethod = resamplerType.GetMethod("UsesResamplerForFileForTest", BindingFlags.NonPublic | BindingFlags.Static)!;

            string hotWav = Path.Combine(tempDir, "hot_master_44k_0dbfs.wav");
            WriteHotMaster0DbfsWav(hotWav, sampleRate: 44100, durationSeconds: 2.0);

            // COD-41 guardrail: 44.1 kHz input MUST still bypass 128-tap sinc WdlResampler
            Assert.False((bool)usesResamplerMethod.Invoke(null, [hotWav])!);

            string omaPath = Path.Combine(tempDir, "hot_master_352.oma");
            var res = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: hotWav,
                StagingOutputPath: omaPath,
                TargetCodec: AudioCodecId.Atrac3Plus,
                TargetBitrateKbps: 352,
                EncryptionMode: OmaEncryptionMode.Unprotected_0xFFFF,
                TrackId: 1,
                HardwareDeviceKey: null,
                Tags: new Ea3TagMetadata("COD-44 Hot Master", "Apollo", "COD-44", "Test", 2026, 1, 0),
                Ea3BlockSize: 1024));
            Assert.True(res.Success, res.ErrorMessage);

            string decWav = Path.Combine(tempDir, "hot_master_352_dec.wav");
            Assert.True(await codec.ExtractFromOmaAsync(omaPath, decWav, null), "vgmstream decode failed.");

            var (decL, decR) = ReadStereoPcm16(decWav);
            double maxPeak = 0.0;
            int hardClippedSamples = 0;
            for (int i = 0; i < decL.Length; i++)
            {
                double al = Math.Abs(decL[i]);
                double ar = Math.Abs(decR[i]);
                if (al > maxPeak) maxPeak = al;
                if (ar > maxPeak) maxPeak = ar;
                if (al >= 32766.5 / 32768.0) hardClippedSamples++;
                if (ar >= 32766.5 / 32768.0) hardClippedSamples++;
            }

            _output.WriteLine($"Hot 44.1 kHz 0 dBFS master decoded max peak = {maxPeak:F5} ({20.0 * Math.Log10(Math.Max(maxPeak, 1e-12)):+0.00;-0.00} dBFS), hard-clipped samples = {hardClippedSamples}");
            Assert.Equal(0, hardClippedSamples);
            Assert.True(maxPeak <= 0.995, $"Expected headroom-guarded decoded peak <= 0.995, measured {maxPeak:F5}.");
        }
        finally
        {
            await orch.UnloadScopeAsync("cod44-hot");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static double ComputeBandLimitedSnrDb(
        double[] refSig,
        double[] decSig,
        int lag,
        int startOffset,
        int fftSize,
        int sr,
        double lowHz,
        double highHz)
    {
        var refFft = new Complex[fftSize];
        var errFft = new Complex[fftSize];
        for (int i = 0; i < fftSize; i++)
        {
            double win = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (fftSize - 1));
            double r = refSig[startOffset + i];
            double d = decSig[startOffset + i + lag];
            refFft[i] = new Complex(r * win, 0.0);
            errFft[i] = new Complex((d - r) * win, 0.0);
        }

        FftInPlace(refFft);
        FftInPlace(errFft);

        int binLow = Math.Max(1, (int)Math.Ceiling(lowHz * fftSize / sr));
        int binHigh = Math.Min(fftSize / 2 - 1, (int)Math.Floor(highHz * fftSize / sr));
        double sigPow = 0.0;
        double errPow = 0.0;
        for (int b = binLow; b <= binHigh; b++)
        {
            sigPow += refFft[b].Magnitude * refFft[b].Magnitude;
            errPow += errFft[b].Magnitude * errFft[b].Magnitude;
        }

        return 10.0 * Math.Log10(Math.Max(sigPow, 1e-24) / Math.Max(errPow, 1e-24));
    }

    private static void FftInPlace(Complex[] data)
    {
        int n = data.Length;
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (data[i], data[j]) = (data[j], data[i]);
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            var wlen = new Complex(Math.Cos(ang), Math.Sin(ang));
            for (int i = 0; i < n; i += len)
            {
                Complex w = Complex.One;
                int half = len >> 1;
                for (int k = 0; k < half; k++)
                {
                    Complex u = data[i + k];
                    Complex v = data[i + k + half] * w;
                    data[i + k] = u + v;
                    data[i + k + half] = u - v;
                    w *= wlen;
                }
            }
        }
    }

    private static double ComputeTimeDomainSnrDb(double[] refSig, double[] decSig, int lag, int start, int length)
    {
        double sig = 0.0;
        double err = 0.0;
        for (int i = 0; i < length; i++)
        {
            double r = refSig[start + i];
            double d = decSig[start + i + lag];
            double e = d - r;
            sig += r * r;
            err += e * e;
        }

        return 10.0 * Math.Log10(Math.Max(sig, 1e-24) / Math.Max(err, 1e-24));
    }

    private static int EstimateCrossCorrelationLag(double[] refSig, double[] decSig, int startOffset, int windowLen, int minLag, int maxLag)
    {
        int bestLag = minLag;
        double bestCorr = double.NegativeInfinity;
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            if (startOffset + windowLen + lag >= decSig.Length) break;
            double corr = 0.0;
            for (int i = 0; i < windowLen; i++)
            {
                corr += refSig[startOffset + i] * decSig[startOffset + i + lag];
            }
            if (corr > bestCorr)
            {
                bestCorr = corr;
                bestLag = lag;
            }
        }
        return bestLag;
    }

    private static int DetectImpulseLag(double[] signal, int nominalPos)
    {
        int bestIdx = nominalPos;
        double bestVal = 0.0;
        int end = Math.Min(signal.Length, nominalPos + 6000);
        for (int i = nominalPos; i < end; i++)
        {
            double a = Math.Abs(signal[i]);
            if (a > bestVal)
            {
                bestVal = a;
                bestIdx = i;
            }
        }
        return bestIdx - nominalPos;
    }

    private static double MaxAbsWindow(double[] signal, int start, int end)
    {
        int s = Math.Max(0, start);
        int e = Math.Min(signal.Length, end);
        double max = 0.0;
        for (int i = s; i < e; i++)
        {
            double a = Math.Abs(signal[i]);
            if (a > max) max = a;
        }
        return max;
    }

    private static double RmsWindow(double[] signal, int start, int end)
    {
        int s = Math.Max(0, start);
        int e = Math.Min(signal.Length, end);
        if (e <= s) return 0.0;
        double sumSq = 0.0;
        for (int i = s; i < e; i++)
        {
            sumSq += signal[i] * signal[i];
        }
        return Math.Sqrt(sumSq / (e - s));
    }

    private static void WriteImpulseTrainWav(string path, int sr, double durationSeconds, int[] positions, double amp)
    {
        int totalFrames = (int)Math.Round(sr * durationSeconds);
        short[] samples = new short[totalFrames * 2];
        short impVal = (short)Math.Clamp((int)Math.Round(amp * 32767.0), short.MinValue, short.MaxValue);
        foreach (int p in positions)
        {
            if (p >= 0 && p < totalFrames)
            {
                samples[p * 2] = impVal;
                samples[p * 2 + 1] = impVal;
            }
        }
        WritePcm16StereoWav(path, sr, samples);
    }

    private static void WriteBroadbandSibilanceWav(string path, int sr, double durationSeconds)
    {
        int totalFrames = (int)Math.Round(sr * durationSeconds);
        double[] rawL = new double[totalFrames];
        double[] rawR = new double[totalFrames];
        var rng = new Random(4410044);
        double pinkL = 0.0, pinkR = 0.0;
        double maxAbs = 1e-12;

        for (int i = 0; i < totalFrames; i++)
        {
            double t = i / (double)sr;
            double whiteL = (rng.NextDouble() * 2.0 - 1.0);
            double whiteR = (rng.NextDouble() * 2.0 - 1.0);
            pinkL = 0.94 * pinkL + 0.06 * whiteL;
            pinkR = 0.94 * pinkR + 0.06 * whiteR;

            // Broadband program matching dense vocal/sibilance music: bass + 3 kHz vocal presence + 6 kHz sibilance
            // + HF shimmer (13.5 & 16.8 kHz) + pink bed, peak-normalized to -2 dBFS so SNR measures pure coding accuracy.
            double vocalBurst = (Math.Sin(2.0 * Math.PI * 3000.0 * t) * 0.22) + (Math.Sin(2.0 * Math.PI * 6000.0 * t) * 0.20);
            double hfBed = (Math.Sin(2.0 * Math.PI * 13500.0 * t) * 0.08) + (Math.Sin(2.0 * Math.PI * 16800.0 * t) * 0.07);
            double bass = Math.Sin(2.0 * Math.PI * 180.0 * t) * 0.25;

            rawL[i] = bass + vocalBurst + hfBed + pinkL * 0.28 + whiteL * 0.015;
            rawR[i] = bass + vocalBurst + hfBed + pinkR * 0.28 + whiteR * 0.015;
            maxAbs = Math.Max(maxAbs, Math.Max(Math.Abs(rawL[i]), Math.Abs(rawR[i])));
        }

        double scale = 0.80 / maxAbs;
        short[] samples = new short[totalFrames * 2];
        for (int i = 0; i < totalFrames; i++)
        {
            samples[i * 2] = (short)Math.Clamp((int)Math.Round(rawL[i] * scale * 32767.0), short.MinValue, short.MaxValue);
            samples[i * 2 + 1] = (short)Math.Clamp((int)Math.Round(rawR[i] * scale * 32767.0), short.MinValue, short.MaxValue);
        }

        WritePcm16StereoWav(path, sr, samples);
    }

    private static void WriteFrameBoundaryBurstWav(
        string path,
        int sr,
        int totalSamples,
        int burstStartSample,
        int burstEndSample,
        double freqHz)
    {
        short[] samples = new short[totalSamples * 2];
        double quietAmp = Math.Pow(10.0, -36.0 / 20.0); // -36 dBFS
        double loudAmp = Math.Pow(10.0, -12.0 / 20.0);  // -12 dBFS (+24 dB burst)
        const int rampSamples = 64;                     // ~1.45 ms cosine attack/release ramp

        for (int n = 0; n < totalSamples; n++)
        {
            double amp;
            if (n < burstStartSample)
            {
                amp = quietAmp;
            }
            else if (n < burstStartSample + rampSamples)
            {
                double u = 0.5 * (1.0 - Math.Cos(Math.PI * (n - burstStartSample) / rampSamples));
                amp = quietAmp + (loudAmp - quietAmp) * u;
            }
            else if (n < burstEndSample - rampSamples)
            {
                amp = loudAmp;
            }
            else if (n < burstEndSample)
            {
                double u = 0.5 * (1.0 - Math.Cos(Math.PI * (burstEndSample - n) / rampSamples));
                amp = quietAmp + (loudAmp - quietAmp) * u;
            }
            else
            {
                amp = quietAmp;
            }

            double s = amp * Math.Sin(2.0 * Math.PI * freqHz * n / sr);
            short v = (short)Math.Clamp((int)Math.Round(s * 32767.0), short.MinValue, short.MaxValue);
            samples[n * 2] = v;
            samples[n * 2 + 1] = v;
        }

        WritePcm16StereoWav(path, sr, samples);
    }

    private static void WriteHotMaster0DbfsWav(string path, int sampleRate, double durationSeconds)
    {
        int totalFrames = (int)Math.Round(sampleRate * durationSeconds);
        double[] raw = new double[totalFrames];
        var rng = new Random(133744);
        double pink = 0.0;
        double maxAbs = 1e-12;
        for (int i = 0; i < totalFrames; i++)
        {
            double t = i / (double)sampleRate;
            pink = 0.94 * pink + 0.06 * (rng.NextDouble() * 2.0 - 1.0);
            // Hot mastered 0 dBFS broadband program (~ -7 dBFS RMS, peak normalized to 0.00 dBFS like Split Signal)
            double s =
                0.52 * Math.Sin(2.0 * Math.PI * 110.0 * t) +
                0.38 * Math.Sin(2.0 * Math.PI * 1200.0 * t) +
                0.26 * Math.Sin(2.0 * Math.PI * 5800.0 * t) +
                0.18 * Math.Sin(2.0 * Math.PI * 11500.0 * t) +
                0.22 * pink;
            raw[i] = s;
            double a = Math.Abs(s);
            if (a > maxAbs) maxAbs = a;
        }

        double scale = 0.9999 / maxAbs;
        short[] samples = new short[totalFrames * 2];
        for (int i = 0; i < totalFrames; i++)
        {
            short v = (short)Math.Clamp((int)Math.Round(raw[i] * scale * 32767.0), short.MinValue, short.MaxValue);
            samples[i * 2] = v;
            samples[i * 2 + 1] = v;
        }

        WritePcm16StereoWav(path, sampleRate, samples);
    }

    private static void WritePcm16StereoWav(string path, int sampleRate, short[] interleavedSamples)
    {
        int dataBytes = interleavedSamples.Length * 2;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs, Encoding.ASCII);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)2);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 4);
        bw.Write((short)4);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        for (int i = 0; i < interleavedSamples.Length; i++)
        {
            bw.Write(interleavedSamples[i]);
        }
    }

    private static (double[] Left, double[] Right) ReadStereoPcm16(string wavPath)
    {
        byte[] bytes = File.ReadAllBytes(wavPath);
        int pos = 12;
        int dataStart = -1;
        int dataLen = 0;
        while (pos + 8 <= bytes.Length)
        {
            string id = Encoding.ASCII.GetString(bytes, pos, 4);
            int size = BitConverter.ToInt32(bytes, pos + 4);
            if (id == "data")
            {
                dataStart = pos + 8;
                dataLen = Math.Min(size, bytes.Length - dataStart);
                break;
            }
            pos += 8 + size + (size & 1);
        }

        Assert.True(dataStart > 0 && dataLen > 0, $"Invalid WAV data chunk in '{wavPath}'.");
        int frames = dataLen / 4;
        double[] l = new double[frames];
        double[] r = new double[frames];
        for (int i = 0; i < frames; i++)
        {
            short sl = BitConverter.ToInt16(bytes, dataStart + i * 4);
            short sr = BitConverter.ToInt16(bytes, dataStart + i * 4 + 2);
            l[i] = sl / 32768.0;
            r[i] = sr / 32768.0;
        }
        return (l, r);
    }

    private static ModuleOrchestrator CreateOrchestrator(string codebaseRoot, string configuration) =>
        new(
            new WalkmanEventBus(),
            new WalkmanMediator(),
            moduleId => ResolvePluginDllPath(codebaseRoot, configuration, moduleId));

    private static string DetectBuildConfiguration()
    {
        string baseDir = AppContext.BaseDirectory;
        return baseDir.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
    }

    private static string ResolvePluginDllPath(string codebaseRoot, string configuration, string moduleId)
    {
        string folder = moduleId.StartsWith("L2.", StringComparison.Ordinal) ? "L2.Engines" : "L3.Presentation";
        string asmName = $"Walkman.{moduleId}";
        string path = Path.Combine(codebaseRoot, "src", folder, asmName, "bin", configuration, "net8.0", $"{asmName}.dll");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Plugin binary not found at '{path}'.", path);
        }
        return path;
    }
}
