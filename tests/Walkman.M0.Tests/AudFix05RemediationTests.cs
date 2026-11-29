using System.Buffers.Binary;
using System.Reflection;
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
/// AUD-FIX-05 regression suite covering pre-v0.2.0b audit remediations (H01–H05, M01–M07, L01, L07).
/// </summary>
public sealed class AudFix05RemediationTests
{
    [Fact]
    public void Aud05_M04_OmgDatabaseTransaction_DefaultsPreserveExistingMaclist0ToTrue()
    {
        var tx = new OmgDatabaseTransaction(Array.Empty<AudioTrackDto>(), Array.Empty<int>(), Array.Empty<TrackGroupDto>());
        Assert.True(tx.PreserveExistingMaclist0);
    }

    [Fact]
    public async Task Aud05_M01_M02_L01_L07_SourceHygieneAndPolicyChecksPass()
    {
        string codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();

        // M01: archive.org link replaced with Apollo GitHub docs anchor
        string v2Vm = await File.ReadAllTextAsync(Path.Combine(codebaseRoot, "src", "L3.Presentation", "Walkman.L3.AppShell", "ViewModels", "MainWindowViewModel.V2Features.cs"));
        Assert.DoesNotContain("archive.org", v2Vm, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("https://github.com/Pe4enikq/Apollo-Manager#openmg-secure-module-for-atrac3plus-slots", v2Vm, StringComparison.Ordinal);

        // M02: no leaked personal paths/usernames in test files
        string m4Test = await File.ReadAllTextAsync(Path.Combine(codebaseRoot, "tests", "Walkman.M0.Tests", "MilestoneM4NwmAndUiLogicTests.cs"));
        Assert.DoesNotContain("ilyal", m4Test, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("V:\\\\works", m4Test, StringComparison.OrdinalIgnoreCase);
        string m35Test = await File.ReadAllTextAsync(Path.Combine(codebaseRoot, "tests", "Walkman.M0.Tests", "MilestoneM35Atrac3PlusAndMagicGateTests.cs"));
        Assert.DoesNotContain("extra apps", m35Test, StringComparison.OrdinalIgnoreCase);

        // L01: no internal ticket/workspace refs in public UI strings or architecture doc
        string mainVm = await File.ReadAllTextAsync(Path.Combine(codebaseRoot, "src", "L3.Presentation", "Walkman.L3.AppShell", "ViewModels", "MainWindowViewModel.cs"));
        Assert.DoesNotContain("(UI-01)", mainVm, StringComparison.Ordinal);
        string settingsView = await File.ReadAllTextAsync(Path.Combine(codebaseRoot, "src", "L3.Presentation", "Walkman.L3.AppShell", "Views", "SettingsView.axaml"));
        Assert.DoesNotContain("(UI-02)", settingsView, StringComparison.Ordinal);
        string archDoc = await File.ReadAllTextAsync(Path.Combine(codebaseRoot, "docs", "ARCHITECTURE_AND_AUDIT.md"));
        Assert.DoesNotContain("RE_WIP_06", archDoc, StringComparison.Ordinal);

        // L07: misleading "ATRAC3 105k" removed from CustomCodecSpecs
        Assert.DoesNotContain(FileManagerStateLogic.CustomCodecSpecs, c => c.Codec == AudioCodecId.Atrac3 && c.BitrateKbps == 105);

        // H01/H02: WindowsOpenMgIcvBridge uses linked timeout + Task.WhenAll + Kill(entireProcessTree: true)
        string bridgeSrc = await File.ReadAllTextAsync(Path.Combine(codebaseRoot, "src", "L2.Engines", "Walkman.L2.Crypto.OpenMG", "WindowsOpenMgIcvBridge.cs"));
        Assert.Contains("Task.WhenAll", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("Kill(entireProcessTree: true)", bridgeSrc, StringComparison.Ordinal);
        Assert.Contains("CancelAfter", bridgeSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Aud05_H04_HighQualityWdlResamplerProvider_DoesNotTruncateShortBlockSources()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var orch = CreateOrchestrator(codebaseRoot, config);
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "aud05-h04");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            var pipelineType = codec.GetType().Assembly.GetType("Walkman.L2.Codec.Pipeline.AudioResamplerPipeline", throwOnError: true)!;
            var probeMethod = pipelineType.GetMethod("ResampleChunkedSineFramesForTest", BindingFlags.NonPublic | BindingFlags.Static)!;

            // Feed 48,000 stereo frames (1.0 s @ 48 kHz) in tiny 32-frame chunks (< 128-tap sinc window!)
            int totalFramesOut = Assert.IsType<int>(probeMethod.Invoke(null, [48000, 44100, 48000, 32]));
            // Expect ~44,100 frames (must not stop at 0 on first <128-frame chunk!)
            Assert.InRange(totalFramesOut, 43000, 44500);
        }
        finally
        {
            await orch.UnloadScopeAsync("aud05-h04");
        }
    }

    [Fact]
    public async Task Aud05_M06_UnsupportedBitrate_IsRejectedByFileManagerCoordinator()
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

        var identity = registry.ResolveDevice(e403Probe).Identity!;
        string tempDir = Path.Combine(Path.GetTempPath(), $"apollo_aud05_m06_{Guid.NewGuid():N}");
        string volDir = Path.Combine(tempDir, "vol");
        Directory.CreateDirectory(Path.Combine(volDir, "OMGAUDIO"));

        var bus = new WalkmanEventBus();
        var orch = new ModuleOrchestrator(bus, new WalkmanMediator(), id => ResolvePluginDllPath(codebaseRoot, config, id));
        await orch.LoadModuleAsync(WellKnownModules.L2TransportMsc, "aud05-m06");
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "aud05-m06");
        await orch.LoadModuleAsync(WellKnownModules.L2DatabaseOmgV1, "aud05-m06");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "aud05-m06");

        try
        {
            string wavPath = Path.Combine(tempDir, "tone.wav");
            WriteShortWav(wavPath);

            var coordinator = new FileManagerCoordinator(orch, bus);
            // 999 kbps is invalid for ATRAC3+ on NW-E403
            var res = await coordinator.SyncTracksToDeviceAsync(
                identity with { VolumeRootPath = volDir },
                [new SyncTrackRequest(wavPath, AudioCodecId.Atrac3Plus, 999, "Bad Bitrate")],
                allowUnsignedMaclist0ForTesting: true);

            Assert.Equal(0, res.SucceededCount);
            Assert.Equal(1, res.FailedCount);
            Assert.Contains(res.Errors, e => e.Contains("999 kbps", StringComparison.OrdinalIgnoreCase) && e.Contains("not supported", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await orch.UnloadScopeAsync("aud05-m06");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Aud05_M03_CommitTransactionAsync_PreservesUnusedPreMinted0x0001DummyStubsInCntinfAndCidlst()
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

        string tempDir = Path.Combine(Path.GetTempPath(), $"apollo_aud05_m03_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "OMGAUDIO", "10F00"));

        var bus = new WalkmanEventBus();
        var orch = new ModuleOrchestrator(bus, new WalkmanMediator(), id => ResolvePluginDllPath(codebaseRoot, config, id));
        await orch.LoadModuleAsync(WellKnownModules.L2TransportMsc, "aud05-m03");
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "aud05-m03");
        await orch.LoadModuleAsync(WellKnownModules.L2DatabaseOmgV1, "aud05-m03");

        try
        {
            var identity = registry.ResolveDevice(e403Probe).Identity! with { VolumeRootPath = tempDir };
            var db = orch.ResolveRequiredEngine<IDatabaseEngine>();
            var crypto = orch.ResolveRequiredEngine<IOpenMgCryptoService>();

            byte[] ekb = TestEkbFixtureHelper.BuildSyntheticTestEkb00010021();
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "OMGAUDIO", "00010021.DAT"), ekb);

            // Seed Track #1 (active MP3) and Track #2 (pre-minted 2,144 B 0x0001 dummy stub)
            byte[] stubCid = Enumerable.Range(1, 20).Select(i => (byte)i).ToArray();
            var stubTemplate = new SignedMagicGateSlotTemplate(
                TrackId: 2,
                Ulinf240: new byte[240],
                Bklsi428: null,
                Olinf64: null,
                ContentId20: stubCid,
                Iv8: new byte[8],
                MaclistEntry8: new byte[8]);
            byte[] stubOma = crypto.BuildSignedSlotDummyStub(stubTemplate);
            Assert.Equal(2144, stubOma.Length);
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "OMGAUDIO", "10F00", "10000002.OMA"), stubOma);

            byte[] lsi48 = new byte[48];
            stubCid.CopyTo(lsi48, 4);

            var activeMp3 = new AudioTrackDto(
                1, "Track One", "Artist A", "Album A", "Pop", null, 1, 2026, 120_000, 4000,
                AudioCodecId.Mp3, 192, OmaEncryptionMode.HardwareXor_0xFFFE, 0x0380DA10u, null, 200_000, "Album A");
            var dummyStubDto = new AudioTrackDto(
                2, "", "", "", "", null, 0, 0, 0, 0,
                AudioCodecId.Atrac3Plus, 352, OmaEncryptionMode.MagicGateLsi_0x0001, 0x010028FFu, lsi48, 2144, null);

            await db.RebuildFromTracksAsync(identity, [activeMp3, dummyStubDto]);

            // Now perform an unrelated CommitTransactionAsync updating Track #1's title
            var updatedMp3 = activeMp3 with { Title = "Track One Updated" };
            await db.CommitTransactionAsync(
                identity,
                new OmgDatabaseTransaction([updatedMp3], Array.Empty<int>(), Array.Empty<TrackGroupDto>()));

            // Verify 04CNTINF.DAT & 05CIDLST.DAT still preserve slot #2 (dummy stub), while ReadDatabaseAsync still excludes it from active tracks!
            byte[] cntinf = await File.ReadAllBytesAsync(Path.Combine(tempDir, "OMGAUDIO", "04CNTINF.DAT"));
            int cntCount = BinaryPrimitives.ReadUInt16BigEndian(cntinf.AsSpan(0x24, 2));
            Assert.Equal(2, cntCount);
            ushort slot2Enc = BinaryPrimitives.ReadUInt16BigEndian(cntinf.AsSpan(0x30 + 0x0290 + 2, 2));
            Assert.Equal((ushort)OmaEncryptionMode.MagicGateLsi_0x0001, slot2Enc);

            byte[] cidlst = await File.ReadAllBytesAsync(Path.Combine(tempDir, "OMGAUDIO", "05CIDLST.DAT"));
            Assert.Equal(stubCid, cidlst.AsSpan(0x30 + 48 + 4, 20).ToArray());

            var snap = await db.ReadDatabaseAsync(identity);
            Assert.Single(snap.Tracks);
            Assert.Equal("Track One Updated", snap.Tracks[0].Title);
        }
        finally
        {
            await orch.UnloadScopeAsync("aud05-m03");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class ChunkedSineSampleProvider(int sampleRate, int channels, int totalFrames, int maxFramesPerRead) : ISampleProvider
    {
        private int _posFrames;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            int framesWanted = Math.Min(count / channels, maxFramesPerRead);
            int framesLeft = totalFrames - _posFrames;
            int toProduce = Math.Min(framesWanted, framesLeft);
            for (int f = 0; f < toProduce; f++)
            {
                float s = (float)(0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * (_posFrames + f) / sampleRate));
                for (int c = 0; c < channels; c++)
                {
                    buffer[offset + f * channels + c] = s;
                }
            }
            _posFrames += toProduce;
            return toProduce * channels;
        }
    }

    private static ModuleOrchestrator CreateOrchestrator(string codebaseRoot, string configuration) =>
        new(
            new WalkmanEventBus(),
            new WalkmanMediator(),
            id => ResolvePluginDllPath(codebaseRoot, configuration, id));

    private static string DetectBuildConfiguration() =>
        AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";

    private static string ResolvePluginDllPath(string codebaseRoot, string configuration, string moduleId) =>
        Path.Combine(codebaseRoot, "src", "L2.Engines", $"Walkman.{moduleId}", "bin", configuration, "net8.0", $"Walkman.{moduleId}.dll");

    private static void WriteShortWav(string path)
    {
        const int frames = 4410;
        const int dataBytes = frames * 4;
        using var fs = File.Create(path);
        var hdr = new byte[44];
        Encoding.ASCII.GetBytes("RIFF", hdr.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4, 4), 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVEfmt ", hdr.AsSpan(8, 8));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(22, 2), 2);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(24, 4), 44100);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(28, 4), 44100 * 4);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(32, 2), 4);
        BinaryPrimitives.WriteInt16LittleEndian(hdr.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data", hdr.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(40, 4), dataBytes);
        fs.Write(hdr);
        fs.Write(new byte[dataBytes]);
    }
}
