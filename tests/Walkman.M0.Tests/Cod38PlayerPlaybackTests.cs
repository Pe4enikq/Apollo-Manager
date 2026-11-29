using System.Buffers.Binary;
using System.Text;
using Walkman.Contracts.Devices;
using Walkman.Contracts.Engines;
using Walkman.Contracts.Plugins;
using Walkman.L1.Orchestrator.Messaging;
using Walkman.L1.Orchestrator.Plugins;

namespace Walkman.M0.Tests;

/// <summary>
/// COD-38 regression suite verifying direct audio playback decoding for player-stored
/// 0xFFFE MP3 (with key, with DvID.DAT, and via known-plaintext key recovery),
/// 0x0001 / 0xFFFF ATRAC3 (66k LP4 &amp; 132k LP2), and 0x0001 / 0xFFFF ATRAC3+.
/// </summary>
public sealed class Cod38PlayerPlaybackTests
{
    [Fact]
    public async Task PlayerStored_0xFFFE_Mp3Oma_DecodesToPlayableWav_WithKeyAndWithoutKey()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod38_mp3_{Guid.NewGuid():N}");
        var omgDir = Path.Combine(tempDir, "OMGAUDIO", "10F00");
        Directory.CreateDirectory(omgDir);

        var orch = CreateOrchestrator(codebaseRoot, config);
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod38-mp3");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod38-mp3");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            var decoder = (IAudioStreamDecoder)codec;

            string srcWav = Path.Combine(tempDir, "src.wav");
            WriteSineWav(srcWav, 44100, 440.0, 1.0);

            const uint deviceKey = TestEkbFixtureHelper.SyntheticDeviceKeyA;
            const int trackId = 7;
            string omaPath = Path.Combine(omgDir, $"1{trackId:X7}.OMA");

            var encRes = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: srcWav,
                StagingOutputPath: omaPath,
                TargetCodec: AudioCodecId.Mp3,
                TargetBitrateKbps: 192,
                EncryptionMode: OmaEncryptionMode.HardwareXor_0xFFFE,
                TrackId: trackId,
                HardwareDeviceKey: deviceKey,
                Tags: new Ea3TagMetadata("Player MP3", "Apollo", "COD-38", "Test", 2026, 1, 0),
                Ea3BlockSize: 1024));

            Assert.True(encRes.Success, encRes.ErrorMessage);

            // 1. Direct playback with explicit HardwareDvIdKey
            using (var wavStream = await decoder.DecodeOmaToPlayableWavStreamAsync(omaPath, deviceKey))
            {
                AssertPlayableWavStream(wavStream);
            }

            // 2. Direct playback with null key (auto-recovers key via known-plaintext MPEG/Xing probe)
            using (var wavStreamNoKey = await decoder.DecodeOmaToPlayableWavStreamAsync(omaPath, hardwareDeviceKey: null))
            {
                AssertPlayableWavStream(wavStreamNoKey);
            }

            // 3. Direct playback with DvID.DAT on ancestor OMGAUDIO/ and null key
            byte[] dvid = new byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(dvid.AsSpan(10, 4), deviceKey);
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "OMGAUDIO", "DvID.DAT"), dvid);
            using (var wavStreamDvid = await decoder.DecodeOmaToPlayableWavStreamAsync(omaPath, hardwareDeviceKey: null))
            {
                AssertPlayableWavStream(wavStreamDvid);
            }
        }
        finally
        {
            await orch.UnloadScopeAsync("cod38-mp3");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(66, OmaEncryptionMode.Unprotected_0xFFFF)]
    [InlineData(132, OmaEncryptionMode.Unprotected_0xFFFF)]
    [InlineData(66, OmaEncryptionMode.MagicGateLsi_0x0001)]
    [InlineData(132, OmaEncryptionMode.MagicGateLsi_0x0001)]
    public async Task PlayerStored_Atrac3Oma_DecodesToPlayableWav_For0x0001And0xFFFF(int bitrateKbps, OmaEncryptionMode encMode)
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod38_at3_{bitrateKbps}_{Guid.NewGuid():N}");
        var omgDir = Path.Combine(tempDir, "OMGAUDIO", "10F00");
        Directory.CreateDirectory(omgDir);

        var orch = CreateOrchestrator(codebaseRoot, config);
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod38-at3");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod38-at3");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            var decoder = (IAudioStreamDecoder)codec;

            byte[]? ekb = null;
            if (encMode == OmaEncryptionMode.MagicGateLsi_0x0001)
            {
                ekb = TestEkbFixtureHelper.BuildSyntheticTestEkb00010021();
                await File.WriteAllBytesAsync(Path.Combine(tempDir, "OMGAUDIO", "00010021.DAT"), ekb);
            }

            string srcWav = Path.Combine(tempDir, "src.wav");
            WriteSineWav(srcWav, 44100, 880.0, 1.0);

            string omaPath = Path.Combine(omgDir, "10000003.OMA");
            var encRes = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: srcWav,
                StagingOutputPath: omaPath,
                TargetCodec: AudioCodecId.Atrac3,
                TargetBitrateKbps: bitrateKbps,
                EncryptionMode: encMode,
                TrackId: 3,
                HardwareDeviceKey: null,
                Tags: new Ea3TagMetadata($"Player AT3 {bitrateKbps}k", "Apollo", "COD-38", "Test", 2026, 1, 0),
                Ea3BlockSize: encMode == OmaEncryptionMode.MagicGateLsi_0x0001 ? 2048 : 1024,
                DeviceEkb00010021Bytes: ekb));

            Assert.True(encRes.Success, encRes.ErrorMessage);

            using var wavStream = await decoder.DecodeOmaToPlayableWavStreamAsync(omaPath, hardwareDeviceKey: null);
            AssertPlayableWavStream(wavStream);
        }
        finally
        {
            await orch.UnloadScopeAsync("cod38-at3");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PlayerStored_0x0001_Atrac3PlusOma_ContinuesToDecodeToPlayableWav()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod38_at3p_{Guid.NewGuid():N}");
        var omgDir = Path.Combine(tempDir, "OMGAUDIO", "10F00");
        Directory.CreateDirectory(omgDir);

        var orch = CreateOrchestrator(codebaseRoot, config);
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod38-at3p");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod38-at3p");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            var decoder = (IAudioStreamDecoder)codec;

            byte[] ekb = TestEkbFixtureHelper.BuildSyntheticTestEkb00010021();
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "OMGAUDIO", "00010021.DAT"), ekb);

            string srcWav = Path.Combine(tempDir, "src.wav");
            WriteSineWav(srcWav, 44100, 1000.0, 1.0);

            string omaPath = Path.Combine(omgDir, "10000004.OMA");
            var encRes = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: srcWav,
                StagingOutputPath: omaPath,
                TargetCodec: AudioCodecId.Atrac3Plus,
                TargetBitrateKbps: 256,
                EncryptionMode: OmaEncryptionMode.MagicGateLsi_0x0001,
                TrackId: 4,
                HardwareDeviceKey: null,
                Tags: new Ea3TagMetadata("Player AT3+ 256k", "Apollo", "COD-38", "Test", 2026, 1, 0),
                Ea3BlockSize: 2048,
                DeviceEkb00010021Bytes: ekb));

            Assert.True(encRes.Success, encRes.ErrorMessage);

            using var wavStream = await decoder.DecodeOmaToPlayableWavStreamAsync(omaPath, hardwareDeviceKey: null);
            AssertPlayableWavStream(wavStream);
        }
        finally
        {
            await orch.UnloadScopeAsync("cod38-at3p");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void AssertPlayableWavStream(Stream? stream)
    {
        Assert.NotNull(stream);
        Assert.True(stream!.Length > 4096, $"Expected playable WAV stream > 4096 B, got {stream.Length} B.");
        Span<byte> hdr = stackalloc byte[12];
        int read = stream.Read(hdr);
        Assert.Equal(12, read);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(hdr[..4]));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(hdr[8..12]));
    }

    private static ModuleOrchestrator CreateOrchestrator(string codebaseRoot, string configuration) =>
        new(
            new WalkmanEventBus(),
            new WalkmanMediator(),
            moduleId => Path.Combine(codebaseRoot, "src", "L2.Engines", $"Walkman.{moduleId}", "bin", configuration, "net8.0", $"Walkman.{moduleId}.dll"));

    private static string DetectBuildConfiguration() =>
        AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";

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
            short s = (short)Math.Round(Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate) * 18000.0);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(0, 2), s);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(2, 2), s);
            fs.Write(buf);
        }
    }
}
