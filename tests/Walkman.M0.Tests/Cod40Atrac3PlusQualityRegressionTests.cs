using System.Buffers.Binary;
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
/// COD-40 / RE-10 regression suite verifying:
/// 1. High-quality 128-tap windowed sinc resampling (48 kHz &amp; 96 kHz/24-bit -&gt; 44.1 kHz) + True Peak headroom.
/// 2. Frame-aligned Tier-2 Gain Control unity impulse preservation (±1.0 dB) at 256 &amp; 352 kbps.
/// 3. High-frequency (14–19 kHz) treble energy preservation (±2.0 dB) at 352 kbps from a 48 kHz source.
/// </summary>
public sealed class Cod40Atrac3PlusQualityRegressionTests
{
    private readonly ITestOutputHelper _output;

    public Cod40Atrac3PlusQualityRegressionTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task Resampler_48kHzAnd96kHz24Bit_Preserves18kHzPassband_AndRejectsUltrasonicAlias()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var configuration = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod40_resamp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var orchestrator = CreateOrchestrator(codebaseRoot, configuration);
        await orchestrator.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod40-resamp");

        try
        {
            var codec = orchestrator.ResolveRequiredEngine<ICodecService>();
            var resamplerType = codec.GetType().Assembly.GetType("Walkman.L2.Codec.Pipeline.AudioResamplerPipeline", throwOnError: true)!;
            var decodeMethod = resamplerType.GetMethod("DecodeTo44100StereoWav", BindingFlags.Public | BindingFlags.Static)!;

            // 1. 48 kHz 16-bit stereo multi-tone: 1 kHz + 15 kHz + 18 kHz
            string wav48 = Path.Combine(tempDir, "tones_48k_16b.wav");
            string out48 = Path.Combine(tempDir, "out_48k_to_44k.wav");
            WriteMultiTonePcm16Wav(wav48, 48000, [1000.0, 15000.0, 18000.0], amplitudePerTone: 0.22, durationSeconds: 1.5);
            decodeMethod.Invoke(null, [wav48, out48, CancellationToken.None]);

            var (l48, _) = ReadStereoPcm16(out48);
            int offset = 16000;
            int n = 16384;
            double p1k = GoertzelPower(l48, offset, n, 44100.0, 1000.0);
            double p15k = GoertzelPower(l48, offset, n, 44100.0, 15000.0);
            double p18k = GoertzelPower(l48, offset, n, 44100.0, 18000.0);

            double droop15kDb = 10.0 * Math.Log10(p15k / p1k);
            double droop18kDb = 10.0 * Math.Log10(p18k / p1k);
            _output.WriteLine($"48k->44.1k passband: 15k={droop15kDb:+0.00;-0.00} dB, 18k={droop18kDb:+0.00;-0.00} dB");

            Assert.InRange(droop15kDb, -0.5, 0.5);
            Assert.InRange(droop18kDb, -0.5, 0.5);

            // 2. 96 kHz 24-bit stereo multi-tone: 1 kHz + 18.5 kHz + 26 kHz ultrasonic (aliases to 44100 - 26000 = 18.1 kHz)
            string wav96 = Path.Combine(tempDir, "tones_96k_24b.wav");
            string out96 = Path.Combine(tempDir, "out_96k_to_44k.wav");
            WriteMultiTonePcm24Wav(wav96, 96000, [1000.0, 18500.0, 26000.0], amplitudePerTone: 0.22, durationSeconds: 1.5);
            decodeMethod.Invoke(null, [wav96, out96, CancellationToken.None]);

            var (l96, _) = ReadStereoPcm16(out96);
            double p96_1k = GoertzelPower(l96, offset, n, 44100.0, 1000.0);
            double p96_18500 = GoertzelPower(l96, offset, n, 44100.0, 18500.0);
            double p96_alias18100 = GoertzelPower(l96, offset, n, 44100.0, 18100.0);

            double droop18500Db = 10.0 * Math.Log10(p96_18500 / p96_1k);
            double aliasDbc = 10.0 * Math.Log10(Math.Max(p96_alias18100, 1e-24) / p96_1k);
            _output.WriteLine($"96k/24b->44.1k: 18.5k={droop18500Db:+0.00;-0.00} dB, 26k->18.1k alias={aliasDbc:+0.00;-0.00} dBc");

            Assert.InRange(droop18500Db, -0.5, 0.5);
            Assert.True(aliasDbc < -45.0, $"Expected 26 kHz alias < -45 dBc, measured {aliasDbc:F2} dBc.");
        }
        finally
        {
            await orchestrator.UnloadScopeAsync("cod40-resamp");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(256)]
    [InlineData(352)]
    public async Task Atrac3Plus_ImpulseTrain_PreservesUnityPeakGain_At256And352Kbps(int bitrateKbps)
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var configuration = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod40_imp_{bitrateKbps}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var orchestrator = CreateOrchestrator(codebaseRoot, configuration);
        await orchestrator.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod40-imp");
        await orchestrator.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod40-imp");

        try
        {
            var codec = orchestrator.ResolveRequiredEngine<ICodecService>();

            const double impulseAmp = 0.80;
            const int sampleRate = 44100;
            int[] impulsePositions = [22050, 66150, 110250, 154350, 198450];
            string srcWav = Path.Combine(tempDir, "impulse_5s.wav");
            WriteImpulseTrainWav(srcWav, sampleRate, durationSeconds: 5.2, impulsePositions, impulseAmp);

            string omaPath = Path.Combine(tempDir, $"impulse_{bitrateKbps}.oma");
            var res = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: srcWav,
                StagingOutputPath: omaPath,
                TargetCodec: AudioCodecId.Atrac3Plus,
                TargetBitrateKbps: bitrateKbps,
                EncryptionMode: OmaEncryptionMode.Unprotected_0xFFFF,
                TrackId: 1,
                HardwareDeviceKey: null,
                Tags: new Ea3TagMetadata($"Impulse {bitrateKbps}k", "Apollo", "COD-40", "Test", 2026, 1, 0),
                Ea3BlockSize: 1024));

            Assert.True(res.Success, $"ATRAC3+ {bitrateKbps}k encode failed: {res.ErrorMessage}");

            string decWav = Path.Combine(tempDir, $"impulse_{bitrateKbps}_dec.wav");
            Assert.True(await codec.ExtractFromOmaAsync(omaPath, decWav, null), "vgmstream decode failed.");

            var (left, right) = ReadStereoPcm16(decWav);

            // Estimate overall encoder+decoder lag from the first impulse window (expected ~2417 samples)
            int searchStart = impulsePositions[0];
            int searchEnd = Math.Min(left.Length, impulsePositions[0] + 6000);
            int firstPeakIdx = searchStart;
            double firstPeakVal = 0.0;
            for (int i = searchStart; i < searchEnd; i++)
            {
                double v = Math.Abs(left[i]);
                if (v > firstPeakVal)
                {
                    firstPeakVal = v;
                    firstPeakIdx = i;
                }
            }

            int lag = firstPeakIdx - impulsePositions[0];
            _output.WriteLine($"{bitrateKbps} kbps detected codec lag = {lag} samples");

            foreach (int pos in impulsePositions)
            {
                int center = pos + lag;
                int wStart = Math.Max(0, center - 128);
                int wEnd = Math.Min(left.Length, center + 128);
                double peakL = 0.0;
                double peakR = 0.0;
                for (int i = wStart; i < wEnd; i++)
                {
                    double al = Math.Abs(left[i]);
                    double ar = Math.Abs(right[i]);
                    if (al > peakL) peakL = al;
                    if (ar > peakR) peakR = ar;
                }

                double gainLDb = 20.0 * Math.Log10(Math.Max(peakL, 1e-12) / impulseAmp);
                double gainRDb = 20.0 * Math.Log10(Math.Max(peakR, 1e-12) / impulseAmp);
                _output.WriteLine($"  impulse @{pos}: L={gainLDb:+0.00;-0.00} dB, R={gainRDb:+0.00;-0.00} dB");

                Assert.InRange(gainLDb, -1.0, 1.0);
                Assert.InRange(gainRDb, -1.0, 1.0);
            }
        }
        finally
        {
            await orchestrator.UnloadScopeAsync("cod40-imp");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Atrac3Plus_352Kbps_From48kHzBroadbandSource_Preserves14To19kHzTrebleEnergy()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var configuration = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod40_hf_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var orchestrator = CreateOrchestrator(codebaseRoot, configuration);
        await orchestrator.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod40-hf");
        await orchestrator.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod40-hf");

        try
        {
            var codec = orchestrator.ResolveRequiredEngine<ICodecService>();
            var resamplerType = codec.GetType().Assembly.GetType("Walkman.L2.Codec.Pipeline.AudioResamplerPipeline", throwOnError: true)!;
            var decodeMethod = resamplerType.GetMethod("DecodeTo44100StereoWav", BindingFlags.Public | BindingFlags.Static)!;

            // 48 kHz broadband program: low/mid body (~-12 dBFS) + -30 dBFS treble tones across 14-19 kHz
            double[] trebleFreqs = [14500.0, 16000.0, 17500.0, 18800.0];
            string src48 = Path.Combine(tempDir, "broadband_48k.wav");
            WriteBroadbandTrebleWav(src48, 48000, durationSeconds: 2.0, trebleFreqs);

            string ref44 = Path.Combine(tempDir, "broadband_ref44.wav");
            decodeMethod.Invoke(null, [src48, ref44, CancellationToken.None]);

            string omaPath = Path.Combine(tempDir, "broadband_352.oma");
            var res = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: src48,
                StagingOutputPath: omaPath,
                TargetCodec: AudioCodecId.Atrac3Plus,
                TargetBitrateKbps: 352,
                EncryptionMode: OmaEncryptionMode.Unprotected_0xFFFF,
                TrackId: 1,
                HardwareDeviceKey: null,
                Tags: new Ea3TagMetadata("HF 352k", "Apollo", "COD-40", "Test", 2026, 1, 0),
                Ea3BlockSize: 1024));

            Assert.True(res.Success, $"352k encode failed: {res.ErrorMessage}");

            string dec44 = Path.Combine(tempDir, "broadband_352_dec.wav");
            Assert.True(await codec.ExtractFromOmaAsync(omaPath, dec44, null), "vgmstream decode failed.");

            var (refL, _) = ReadStereoPcm16(ref44);
            var (decL, _) = ReadStereoPcm16(dec44);

            int offset = 20000;
            int n = 32768;
            double refEnergy = 0.0;
            double decEnergy = 0.0;
            foreach (double f in trebleFreqs)
            {
                double pr = GoertzelPower(refL, offset, n, 44100.0, f);
                double pd = GoertzelPower(decL, offset, n, 44100.0, f);
                refEnergy += pr;
                decEnergy += pd;
                _output.WriteLine($"  {f:F0} Hz delta = {10.0 * Math.Log10(Math.Max(pd, 1e-24) / Math.Max(pr, 1e-24)):+0.00;-0.00} dB");
            }

            double totalDeltaDb = 10.0 * Math.Log10(Math.Max(decEnergy, 1e-24) / Math.Max(refEnergy, 1e-24));
            _output.WriteLine($"14-19 kHz total treble energy delta @ 352 kbps = {totalDeltaDb:+0.00;-0.00} dB");
            Assert.InRange(totalDeltaDb, -2.0, 2.0);
        }
        finally
        {
            await orchestrator.UnloadScopeAsync("cod40-hf");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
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

    private static string ResolvePluginDllPath(string codebaseRoot, string configuration, string moduleId) =>
        Path.Combine(codebaseRoot, "src", "L2.Engines", $"Walkman.{moduleId}", "bin", configuration, "net8.0", $"Walkman.{moduleId}.dll");

    private static void WriteMultiTonePcm16Wav(string path, int sampleRate, double[] freqs, double amplitudePerTone, double durationSeconds)
    {
        int totalFrames = (int)(sampleRate * durationSeconds);
        using var fs = File.Create(path);
        WriteWavHeader(fs, sampleRate, channels: 2, bitsPerSample: 16, dataBytes: totalFrames * 4);
        var buf = new byte[4];
        for (int i = 0; i < totalFrames; i++)
        {
            double t = (double)i / sampleRate;
            double v = 0.0;
            foreach (double f in freqs)
            {
                v += amplitudePerTone * Math.Sin(2.0 * Math.PI * f * t);
            }
            short s = (short)Math.Clamp(Math.Round(v * 32767.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(0, 2), s);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(2, 2), s);
            fs.Write(buf);
        }
    }

    private static void WriteMultiTonePcm24Wav(string path, int sampleRate, double[] freqs, double amplitudePerTone, double durationSeconds)
    {
        int totalFrames = (int)(sampleRate * durationSeconds);
        using var fs = File.Create(path);
        WriteWavHeader(fs, sampleRate, channels: 2, bitsPerSample: 24, dataBytes: totalFrames * 6);
        var buf = new byte[6];
        for (int i = 0; i < totalFrames; i++)
        {
            double t = (double)i / sampleRate;
            double v = 0.0;
            foreach (double f in freqs)
            {
                v += amplitudePerTone * Math.Sin(2.0 * Math.PI * f * t);
            }
            int s = (int)Math.Clamp(Math.Round(v * 8388607.0), -8388608, 8388607);
            buf[0] = (byte)(s & 0xFF);
            buf[1] = (byte)((s >> 8) & 0xFF);
            buf[2] = (byte)((s >> 16) & 0xFF);
            buf[3] = buf[0];
            buf[4] = buf[1];
            buf[5] = buf[2];
            fs.Write(buf);
        }
    }

    private static void WriteImpulseTrainWav(string path, int sampleRate, double durationSeconds, int[] impulsePositions, double amplitude)
    {
        int totalFrames = (int)(sampleRate * durationSeconds);
        var posSet = new HashSet<int>(impulsePositions);
        short impSample = (short)Math.Clamp(Math.Round(amplitude * 32767.0), short.MinValue, short.MaxValue);

        using var fs = File.Create(path);
        WriteWavHeader(fs, sampleRate, channels: 2, bitsPerSample: 16, dataBytes: totalFrames * 4);
        var buf = new byte[4];
        for (int i = 0; i < totalFrames; i++)
        {
            short s = posSet.Contains(i) ? impSample : (short)0;
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(0, 2), s);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(2, 2), s);
            fs.Write(buf);
        }
    }

    private static void WriteBroadbandTrebleWav(string path, int sampleRate, double durationSeconds, double[] trebleFreqs)
    {
        int totalFrames = (int)(sampleRate * durationSeconds);
        double[] bodyFreqs = [220.0, 880.0, 2400.0, 5200.0];
        const double bodyAmp = 0.12;   // ~-18 dBFS per body tone (~-12 dBFS combined)
        const double trebleAmp = 0.0316; // -30 dBFS per treble tone

        using var fs = File.Create(path);
        WriteWavHeader(fs, sampleRate, channels: 2, bitsPerSample: 16, dataBytes: totalFrames * 4);
        var buf = new byte[4];
        for (int i = 0; i < totalFrames; i++)
        {
            double t = (double)i / sampleRate;
            double v = 0.0;
            foreach (double f in bodyFreqs) v += bodyAmp * Math.Sin(2.0 * Math.PI * f * t);
            foreach (double f in trebleFreqs) v += trebleAmp * Math.Sin(2.0 * Math.PI * f * t);
            short s = (short)Math.Clamp(Math.Round(v * 32767.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(0, 2), s);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(2, 2), s);
            fs.Write(buf);
        }
    }

    private static void WriteWavHeader(Stream fs, int sampleRate, short channels, short bitsPerSample, int dataBytes)
    {
        var hdr = new byte[44];
        Encoding.ASCII.GetBytes("RIFF", hdr.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4, 4), 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVE", hdr.AsSpan(8, 4));
        Encoding.ASCII.GetBytes("fmt ", hdr.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(24, 4), sampleRate);
        int blockAlign = channels * (bitsPerSample / 8);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(28, 4), sampleRate * blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(32, 2), (short)blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(34, 2), bitsPerSample);
        Encoding.ASCII.GetBytes("data", hdr.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(40, 4), dataBytes);
        fs.Write(hdr);
    }

    private static (double[] Left, double[] Right) ReadStereoPcm16(string wavPath)
    {
        byte[] bytes = File.ReadAllBytes(wavPath);
        int pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            string id = Encoding.ASCII.GetString(bytes, pos, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
            if (id == "data")
            {
                int dataStart = pos + 8;
                int dataLen = Math.Min(size, bytes.Length - dataStart);
                int frames = dataLen / 4;
                var left = new double[frames];
                var right = new double[frames];
                for (int i = 0; i < frames; i++)
                {
                    left[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(dataStart + i * 4, 2)) / 32768.0;
                    right[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(dataStart + i * 4 + 2, 2)) / 32768.0;
                }
                return (left, right);
            }
            pos += 8 + size + (size & 1);
        }

        throw new InvalidDataException($"WAV '{wavPath}' missing data chunk.");
    }

    private static double GoertzelPower(double[] samples, int offset, int count, double sampleRate, double targetFreqHz)
    {
        double omega = 2.0 * Math.PI * targetFreqHz / sampleRate;
        double cosW = Math.Cos(omega);
        double sinW = Math.Sin(omega);
        double coeff = 2.0 * cosW;
        double s0 = 0.0, s1 = 0.0, s2 = 0.0;
        for (int i = 0; i < count; i++)
        {
            double w = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (count - 1)); // Hann window
            s0 = samples[offset + i] * w + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        double re = s1 - s2 * cosW;
        double im = s2 * sinW;
        return re * re + im * im;
    }
}
