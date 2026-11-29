using System.Buffers.Binary;
using System.Text;
using NAudio.Wave;
using Walkman.Contracts.Devices;
using Walkman.Contracts.Engines;
using Walkman.Contracts.Plugins;
using Walkman.L1.FileManager;
using Walkman.L1.Orchestrator.Manifests;
using Walkman.L1.Orchestrator.Messaging;
using Walkman.L1.Orchestrator.Plugins;
using Walkman.L3.AppShell.Core;

namespace Walkman.M0.Tests;

/// <summary>
/// COD-39 regression suite verifying:
/// 1. Per-model codec capability enforcement preventing ATRAC1 'CANT PLAY' on NW-E400/E500.
/// 2. ATRAC3 (66k LP4 / 105k / 132k LP2) end-to-end encode + decode verification.
/// 3. Real synthetic audio fixture decode + transcode verification for COD-28 extended formats
///    (.aiff, .m4a, .wma, .at3, .aea, .aa3, .omg).
/// </summary>
public sealed class Cod39CodecMatrixAndExtendedFormatsTests
{
    [Fact]
    public async Task Atrac1Transfer_ToNwE400OrNwE500_IsBlockedByCapabilityMatrixAndUiFilter()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var registry = DeviceManifestRegistry.LoadFromFile(Path.Combine(codebaseRoot, "manifests", "devices.json"));

        var e403Probe = new DeviceDetectionProbe(
            VendorId: 0x054C,
            ProductId: 0x01FB,
            UsbProductString: "SONY NW-E403",
            VolumeRootPath: null,
            VolumeSerialNumber: TestEkbFixtureHelper.SyntheticVolumeSerialA,
            TotalVolumeBytes: 250_000_000L,
            HardwareDvIdSegment: 0x0128,
            HardwareDvIdKey: TestEkbFixtureHelper.SyntheticDeviceKeyA,
            PresentRootFolders: ["OMGAUDIO"],
            PresentOmgAudioFiles: ["00GTRLST.DAT"]);

        var resolution = registry.ResolveDevice(e403Probe);
        Assert.True(resolution.IsRecognized);
        var identity = resolution.Identity!;
        Assert.DoesNotContain(identity.Profile.Codecs, c => c.Codec == AudioCodecId.Atrac1);

        var summary = new WalkmanDeviceSummary(
            Id: "e403",
            Model: identity.ResolvedModelCode,
            Year: 2005,
            Series: identity.Profile.DisplayName,
            StorageTotalGb: 0.25,
            StorageUsedGb: 0.05,
            BatteryPct: 100,
            SupportedCodecs: identity.Profile.Codecs.Select(c => c.Codec.ToString()).ToArray(),
            ScreenResolution: "120×36 OLED",
            ScreenTint: ScreenTintMode.Cyan,
            Firmware: "2.00",
            IsLiveHardware: true,
            LiveIdentity: identity);

        var filteredSpecs = FileManagerStateLogic.GetSupportedCustomCodecSpecs(summary);
        Assert.DoesNotContain(filteredSpecs, s => s.Codec == AudioCodecId.Atrac1);
        Assert.Contains(filteredSpecs, s => s.Codec == AudioCodecId.Atrac3);
        Assert.Contains(filteredSpecs, s => s.Codec == AudioCodecId.Atrac3Plus);
        Assert.Contains(filteredSpecs, s => s.Codec == AudioCodecId.Mp3);

        // Backend hard-gate check in FileManagerCoordinator
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod39_at1_{Guid.NewGuid():N}");
        var volDir = Path.Combine(tempDir, "vol");
        Directory.CreateDirectory(Path.Combine(volDir, "OMGAUDIO"));

        var bus = new WalkmanEventBus();
        var mediator = new WalkmanMediator();
        var orch = new ModuleOrchestrator(bus, mediator, id => ResolvePluginDllPath(codebaseRoot, config, id));
        await orch.LoadModuleAsync(WellKnownModules.L2TransportMsc, "cod39");
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod39");
        await orch.LoadModuleAsync(WellKnownModules.L2DatabaseOmgV1, "cod39");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod39");

        try
        {
            string wavPath = Path.Combine(tempDir, "sample.wav");
            WriteSineWav(wavPath, 44100, 440.0, 0.5);

            var liveIdentity = identity with { VolumeRootPath = volDir };
            var coordinator = new FileManagerCoordinator(orch, bus);
            var syncRes = await coordinator.SyncTracksToDeviceAsync(
                liveIdentity,
                [new SyncTrackRequest(wavPath, AudioCodecId.Atrac1, 292, "Blocked AT1")],
                allowUnsignedMaclist0ForTesting: true);

            Assert.Equal(0, syncRes.SucceededCount);
            Assert.Equal(1, syncRes.FailedCount);
            Assert.Contains(syncRes.Errors, e => e.Contains("not supported", StringComparison.OrdinalIgnoreCase) && e.Contains("CANT PLAY", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await orch.UnloadScopeAsync("cod39");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(66)]
    [InlineData(105)]
    [InlineData(132)]
    public async Task Atrac3_66k_105k_132k_RoundTripsEndToEndThroughEncodeAndVgmstreamDecode(int bitrateKbps)
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod39_at3_{bitrateKbps}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var orch = new ModuleOrchestrator(
            new WalkmanEventBus(),
            new WalkmanMediator(),
            id => ResolvePluginDllPath(codebaseRoot, config, id));
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod39-at3");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod39-at3");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            var decoder = (IAudioStreamDecoder)codec;

            string srcWav = Path.Combine(tempDir, "tone.wav");
            WriteSineWav(srcWav, 44100, 660.0, 0.8);

            string omaPath = Path.Combine(tempDir, $"at3_{bitrateKbps}.oma");
            var res = await codec.ProcessToOmaAsync(new TranscodeRequest(
                srcWav,
                omaPath,
                AudioCodecId.Atrac3,
                bitrateKbps,
                OmaEncryptionMode.Unprotected_0xFFFF,
                1,
                null,
                new Ea3TagMetadata($"AT3 {bitrateKbps}k", "Apollo", "COD-39", "Test", 2026, 1, 0)));

            Assert.True(res.Success, res.ErrorMessage);
            Assert.True(res.FrameCount > 10);

            using var wavStream = await decoder.DecodeOmaToPlayableWavStreamAsync(omaPath);
            Assert.NotNull(wavStream);
            Assert.True(wavStream!.Length > 4096);
        }
        finally
        {
            await orch.UnloadScopeAsync("cod39-at3");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Cod28_ExtendedFormatFixtures_DecodeAndTranscodeCleanly()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod39_ext_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var orch = new ModuleOrchestrator(
            new WalkmanEventBus(),
            new WalkmanMediator(),
            id => ResolvePluginDllPath(codebaseRoot, config, id));
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod39-ext");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod39-ext");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            var decoder = (IAudioStreamDecoder)codec;
            var crypto = orch.ResolveRequiredEngine<IOpenMgCryptoService>();

            string baseWav = Path.Combine(tempDir, "base.wav");
            WriteSineWav(baseWav, 44100, 523.25, 0.8);

            var fixtures = new List<(string Label, string Path)>();

            // 1. Synthetic AIFF (.aiff)
            string aiffPath = Path.Combine(tempDir, "fixture.aiff");
            WriteSineAiff(aiffPath, 44100, 523.25, 0.8);
            fixtures.Add(("AIFF", aiffPath));

            // 2. Synthetic ATRAC1 (.aea)
            string aeaPath = Path.Combine(tempDir, "fixture.aea");
            var aeaRes = await codec.ProcessToOmaAsync(new TranscodeRequest(
                baseWav, aeaPath, AudioCodecId.Atrac1, 292, OmaEncryptionMode.Unprotected_0xFFFF, 1, null,
                new Ea3TagMetadata("AT1", "Apollo", "COD-39", "Test", 2026, 1, 0)));
            Assert.True(aeaRes.Success, aeaRes.ErrorMessage);
            fixtures.Add(("AEA", aeaPath));

            // 3. Synthetic ATRAC3 (.oma -> .aa3 & .omg & RIFF .at3)
            string omaPath = Path.Combine(tempDir, "fixture.oma");
            var at3Res = await codec.ProcessToOmaAsync(new TranscodeRequest(
                baseWav, omaPath, AudioCodecId.Atrac3, 132, OmaEncryptionMode.Unprotected_0xFFFF, 1, null,
                new Ea3TagMetadata("AT3", "Apollo", "COD-39", "Test", 2026, 1, 0)));
            Assert.True(at3Res.Success, at3Res.ErrorMessage);

            string aa3Path = Path.Combine(tempDir, "fixture.aa3");
            string omgPath = Path.Combine(tempDir, "fixture.omg");
            File.Copy(omaPath, aa3Path, overwrite: true);
            File.Copy(omaPath, omgPath, overwrite: true);
            fixtures.Add(("AA3", aa3Path));
            fixtures.Add(("OMG", omgPath));

            // Wrap raw ATRAC3 frames into a canonical Sony RIFF .at3 (format tag 0x0270, 384 B/frame)
            byte[] omaBytes = await File.ReadAllBytesAsync(omaPath);
            var hdr = crypto.ParseHeader(omaBytes);
            string at3Path = Path.Combine(tempDir, "fixture.at3");
            WriteRiffAtrac3At3(at3Path, omaBytes.AsSpan(hdr.AudioPayloadOffset), blockAlign: 384);
            fixtures.Add(("AT3", at3Path));

            // 4. Native Windows Media Foundation fixtures (.m4a AAC & .wma)
            if (OperatingSystem.IsWindows())
            {
                NAudio.MediaFoundation.MediaFoundationApi.Startup();
                try
                {
                    string m4aPath = Path.Combine(tempDir, "fixture.m4a");
                    using (var r = new WaveFileReader(baseWav))
                    {
                        MediaFoundationEncoder.EncodeToAac(r, m4aPath, 192000);
                    }
                    fixtures.Add(("M4A", m4aPath));

                    string wmaPath = Path.Combine(tempDir, "fixture.wma");
                    using (var r = new WaveFileReader(baseWav))
                    {
                        MediaFoundationEncoder.EncodeToWma(r, wmaPath, 192000);
                    }
                    fixtures.Add(("WMA", wmaPath));
                }
                finally
                {
                    NAudio.MediaFoundation.MediaFoundationApi.Shutdown();
                }
            }

            foreach (var (label, path) in fixtures)
            {
                string outOma = Path.Combine(tempDir, $"transcoded_{label}.oma");
                var transcodeRes = await codec.ProcessToOmaAsync(new TranscodeRequest(
                    path,
                    outOma,
                    AudioCodecId.Atrac3Plus,
                    192,
                    OmaEncryptionMode.Unprotected_0xFFFF,
                    1,
                    null,
                    new Ea3TagMetadata($"From {label}", "Apollo", "COD-39", "Test", 2026, 1, 0)));

                Assert.True(transcodeRes.Success, $"Transcode failed for {label} ({path}): {transcodeRes.ErrorMessage}");
                Assert.True(transcodeRes.FrameCount > 5, $"Expected > 5 ATRAC3+ frames for {label}.");

                // Also verify direct playback WAV stream resolution for external-decoder formats
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is ".aea" or ".at3" or ".aa3" or ".omg")
                {
                    using var wavStream = await decoder.DecodeOmaToPlayableWavStreamAsync(path);
                    Assert.NotNull(wavStream);
                    Assert.True(wavStream!.Length > 4096, $"Expected playable WAV stream for {label}.");
                }
            }
        }
        finally
        {
            await orch.UnloadScopeAsync("cod39-ext");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static string DetectBuildConfiguration() =>
        AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";

    private static string ResolvePluginDllPath(string codebaseRoot, string configuration, string moduleId) =>
        Path.Combine(codebaseRoot, "src", "L2.Engines", $"Walkman.{moduleId}", "bin", configuration, "net8.0", $"Walkman.{moduleId}.dll");

    private static void WriteSineWav(string path, int sampleRate, double freqHz, double durationSeconds)
    {
        int frames = (int)(sampleRate * durationSeconds);
        int dataBytes = frames * 4;
        using var fs = File.Create(path);
        var hdr = new byte[44];
        Encoding.ASCII.GetBytes("RIFF", hdr.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4, 4), 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVEfmt ", hdr.AsSpan(8, 8));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(22, 2), 2);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(28, 4), sampleRate * 4);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(32, 2), 4);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data", hdr.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(40, 4), dataBytes);
        fs.Write(hdr);

        var buf = new byte[4];
        for (int i = 0; i < frames; i++)
        {
            short s = (short)Math.Round(Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate) * 16000.0);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(0, 2), s);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(2, 2), s);
            fs.Write(buf);
        }
    }

    private static void WriteSineAiff(string path, int sampleRate, double freqHz, double durationSeconds)
    {
        int frames = (int)(sampleRate * durationSeconds);
        int soundDataBytes = frames * 4;
        int ssndChunkPayload = 8 + soundDataBytes;
        int formSize = 4 + (8 + 18) + (8 + ssndChunkPayload);

        using var fs = File.Create(path);
        Span<byte> hdr = stackalloc byte[54];
        Encoding.ASCII.GetBytes("FORM", hdr.Slice(0, 4));
        BinaryPrimitives.WriteInt32BigEndian(hdr.Slice(4, 4), formSize);
        Encoding.ASCII.GetBytes("AIFF", hdr.Slice(8, 4));
        Encoding.ASCII.GetBytes("COMM", hdr.Slice(12, 4));
        BinaryPrimitives.WriteInt32BigEndian(hdr.Slice(16, 4), 18);
        BinaryPrimitives.WriteInt16BigEndian(hdr.Slice(20, 2), 2); // channels
        BinaryPrimitives.WriteInt32BigEndian(hdr.Slice(22, 4), frames);
        BinaryPrimitives.WriteInt16BigEndian(hdr.Slice(26, 2), 16); // bits
        // 80-bit IEEE 754 extended for 44100.0 Hz: 0x400E AC44 0000 0000 0000
        hdr[28] = 0x40; hdr[29] = 0x0E; hdr[30] = 0xAC; hdr[31] = 0x44;
        Encoding.ASCII.GetBytes("SSND", hdr.Slice(38, 4));
        BinaryPrimitives.WriteInt32BigEndian(hdr.Slice(42, 4), ssndChunkPayload);
        // offset = 0, blockSize = 0 (bytes 46..53)
        fs.Write(hdr);

        var buf = new byte[4];
        for (int i = 0; i < frames; i++)
        {
            short s = (short)Math.Round(Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate) * 16000.0);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(0, 2), s);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(2, 2), s);
            fs.Write(buf);
        }
    }

    private static void WriteRiffAtrac3At3(string path, ReadOnlySpan<byte> rawFrames, short blockAlign)
    {
        // Standard Sony RIFF ATRAC3 (WAVE_FORMAT_SONY_SCX = 0x0270, 14-byte extradata + 8-byte fact chunk)
        const int fmtSize = 32;
        const int factChunkSize = 16; // "fact" + size(8) + sampleCount(4) + delay(4)
        int dataBytes = rawFrames.Length;
        int sampleCount = (dataBytes / blockAlign) * 1024;
        using var fs = File.Create(path);
        var hdr = new byte[12 + 8 + fmtSize + factChunkSize + 8];
        Encoding.ASCII.GetBytes("RIFF", hdr.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4, 4), hdr.Length - 8 + dataBytes);
        Encoding.ASCII.GetBytes("WAVE", hdr.AsSpan(8, 4));
        Encoding.ASCII.GetBytes("fmt ", hdr.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(16, 4), fmtSize);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(20, 2), 0x0270); // ATRAC3
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(22, 2), 2); // stereo
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(24, 4), 44100);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(28, 4), 44100 * blockAlign / 1024);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(32, 2), blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(34, 2), 0);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(36, 2), 14); // cbSize
        // ATRAC3 extradata (14 B): version=1, 0x00001000, codingMode=0, codingMode2=0, numFrames=1, pad=0
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(38, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(40, 4), 0x00001000u);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(44, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(46, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(48, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(50, 2), 0);
        Encoding.ASCII.GetBytes("fact", hdr.AsSpan(52, 4));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(56, 4), 8);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(60, 4), sampleCount);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(64, 4), 1024);
        Encoding.ASCII.GetBytes("data", hdr.AsSpan(68, 4));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(72, 4), dataBytes);
        fs.Write(hdr);
        fs.Write(rawFrames);
    }
}
