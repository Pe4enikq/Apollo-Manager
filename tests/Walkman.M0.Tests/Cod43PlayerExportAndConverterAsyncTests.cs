using System.Diagnostics;
using System.Text;
using Walkman.Contracts.Devices;
using Walkman.Contracts.Engines;
using Walkman.Contracts.Plugins;
using Walkman.L1.Orchestrator.Messaging;
using Walkman.L1.Orchestrator.Plugins;
using Walkman.L3.AppShell.Core;
using Walkman.L3.AppShell.Services;
using Walkman.L3.AppShell.ViewModels;

namespace Walkman.M0.Tests;

/// <summary>
/// COD-43 regression suite verifying:
/// 1. Player-to-PC destination selection, endpoint swapping, and same-location transfer guards.
/// 2. Real Walkman 0xFFFE MP3 &amp; ATRAC3+ .OMA export to PC folders with DRM ProtectedLock safety.
/// 3. Codec Converter offline transcoding executes off the calling/UI thread without blocking
///    and honors mid-batch CancellationToken cancellation.
/// </summary>
public sealed class Cod43PlayerExportAndConverterAsyncTests
{
    [Fact]
    public async Task FileManager_PlayerToPcSelection_SupportsSwap_AndEnforcesSameLocationGuard()
    {
        await using var backend = new WalkmanBackendService();
        using var player = new AudioPlaybackService();
        using var vm = new MainWindowViewModel(backend, player, autostart: true, suppressSettingsSave: true);
        vm.IsDemoModeEnabled = true;

        var deviceLoc = vm.AllLocations.First(l => l.Kind == "device");
        var pcDestLoc = vm.DestLocations.First(l => l.Id == "pc-converted");

        vm.SelectedSourceLocation = deviceLoc;
        vm.SelectedDestLocation = pcDestLoc;

        Assert.True(vm.IsPlayerToPcExport);
        Assert.Equal(deviceLoc.Id, vm.SelectedSourceLocation!.Id);
        Assert.Equal(pcDestLoc.Id, vm.SelectedDestLocation!.Id);

        // Select a track on the Walkman source -> CanStartTransfer becomes true
        Assert.NotEmpty(vm.FileManagerSourceTracks);
        vm.FileManagerSourceTracks[0].IsSelected = true;
        vm.NotifySelectionChanged();
        Assert.True(vm.CanStartTransfer);

        // Same-location guard: source == dest MUST block transfer
        var sameDest = vm.DestLocations.First(l => l.Id == deviceLoc.Id);
        vm.SelectedDestLocation = sameDest;
        Assert.False(vm.CanStartTransfer);

        // Restore distinct dest and swap endpoints -> PC becomes Source, Walkman becomes Dest
        vm.SelectedDestLocation = pcDestLoc;
        vm.SwapTransferEndpointsCommand.Execute(null);
        Assert.Equal(pcDestLoc.Id, vm.SelectedSourceLocation!.Id);
        Assert.Equal(deviceLoc.Id, vm.SelectedDestLocation!.Id);
        Assert.False(vm.IsPlayerToPcExport);
    }

    [Fact]
    public async Task ExportTrackToPcFolderAsync_UnwrapsPlayerOmaTracks_AndBlocksDrmProtectedLock()
    {
        string codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        string config = DetectBuildConfiguration();
        string tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod43_exp_{Guid.NewGuid():N}");
        string playerDir = Path.Combine(tempDir, "OMGAUDIO", "10F00");
        string pcDestDir = Path.Combine(tempDir, "pc_export");
        Directory.CreateDirectory(playerDir);
        Directory.CreateDirectory(pcDestDir);

        var orch = new ModuleOrchestrator(
            new WalkmanEventBus(),
            new WalkmanMediator(),
            id => ResolvePluginDllPath(codebaseRoot, config, id));
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod43-exp");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod43-exp");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            string srcWav = Path.Combine(tempDir, "source.wav");
            WriteStereoSineWav(srcWav, 44100, durationSeconds: 1.0, freqHz: 880.0);

            // 1. Build a real 0xFFFE hardware-XOR encrypted MP3 .OMA on simulated player storage
            string mp3OmaPath = Path.Combine(playerDir, "10000001.OMA");
            var mp3Wrap = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: srcWav,
                StagingOutputPath: mp3OmaPath,
                TargetCodec: AudioCodecId.Mp3,
                TargetBitrateKbps: 192,
                EncryptionMode: OmaEncryptionMode.HardwareXor_0xFFFE,
                TrackId: 1,
                HardwareDeviceKey: TestEkbFixtureHelper.SyntheticDeviceKeyA,
                Tags: new Ea3TagMetadata("Walkman MP3 Export", "Apollo", "COD-43", "Synth", 2026, 1, 1000)));
            Assert.True(mp3Wrap.Success, mp3Wrap.ErrorMessage);

            // 2. Build a real 0xFFFF ATRAC3+ .OMA on simulated player storage
            string atpOmaPath = Path.Combine(playerDir, "10000002.OMA");
            var atpWrap = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: srcWav,
                StagingOutputPath: atpOmaPath,
                TargetCodec: AudioCodecId.Atrac3Plus,
                TargetBitrateKbps: 256,
                EncryptionMode: OmaEncryptionMode.Unprotected_0xFFFF,
                TrackId: 2,
                HardwareDeviceKey: null,
                Tags: new Ea3TagMetadata("Walkman AT3P Export", "Apollo", "COD-43", "Synth", 2026, 2, 1000)));
            Assert.True(atpWrap.Success, atpWrap.ErrorMessage);

            await using var backend = new WalkmanBackendService();

            // Export 0xFFFE MP3 track back to PC -> clean .mp3 file
            var mp3Item = new AudioTrackItem
            {
                Id = "live-1",
                Title = "Walkman MP3 Export",
                Artist = "Apollo",
                Album = "COD-43",
                Format = "MP3",
                Bitrate = "192 kbps",
                DurationSec = 1,
                SizeMb = 0.1,
                Year = 2026,
                Folder = "COD-43",
                Locations = ["live:test"],
                SourceFilePath = mp3OmaPath,
                DeviceTrackId = 1
            };

            var mp3Export = await backend.ExportTrackToPcFolderAsync(
                mp3Item,
                pcDestDir,
                sourceHardwareDeviceKey: TestEkbFixtureHelper.SyntheticDeviceKeyA);
            Assert.True(mp3Export.Success, mp3Export.ErrorMessage);
            Assert.EndsWith(".mp3", mp3Export.OutputPath, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(mp3Export.OutputPath));
            Assert.True(new FileInfo(mp3Export.OutputPath).Length > 1000);

            // Re-exporting same title must create unique deduplicated filename (" (2).mp3")
            var mp3Export2 = await backend.ExportTrackToPcFolderAsync(
                mp3Item,
                pcDestDir,
                sourceHardwareDeviceKey: TestEkbFixtureHelper.SyntheticDeviceKeyA);
            Assert.True(mp3Export2.Success, mp3Export2.ErrorMessage);
            Assert.NotEqual(mp3Export.OutputPath, mp3Export2.OutputPath);
            Assert.Contains("(2)", Path.GetFileName(mp3Export2.OutputPath), StringComparison.Ordinal);

            // Export ATRAC3+ track back to PC -> clean RIFF/WAVE .wav file
            var atpItem = new AudioTrackItem
            {
                Id = "live-2",
                Title = "Walkman AT3P Export",
                Artist = "Apollo",
                Album = "COD-43",
                Format = "ATRAC3+",
                Bitrate = "256 kbps",
                DurationSec = 1,
                SizeMb = 0.1,
                Year = 2026,
                Folder = "COD-43",
                Locations = ["live:test"],
                SourceFilePath = atpOmaPath,
                DeviceTrackId = 2
            };

            var atpExport = await backend.ExportTrackToPcFolderAsync(atpItem, pcDestDir);
            Assert.True(atpExport.Success, atpExport.ErrorMessage);
            Assert.EndsWith(".wav", atpExport.OutputPath, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(atpExport.OutputPath));
            byte[] wavHdr = await File.ReadAllBytesAsync(atpExport.OutputPath);
            Assert.True(wavHdr.Length > 44);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(wavHdr, 0, 4));

            // DRM ProtectedLock safety guard: MUST refuse export and write zero files
            var drmItem = new AudioTrackItem
            {
                Id = "live-drm",
                Title = "DRM Locked Track",
                Artist = "Apollo",
                Album = "COD-43",
                Format = "MP3",
                Bitrate = "192 kbps",
                DurationSec = 1,
                SizeMb = 0.1,
                Year = 2026,
                Folder = "COD-43",
                Locations = ["live:test"],
                SourceFilePath = mp3OmaPath,
                DeviceTrackId = 1,
                ProtectedLock = true
            };
            var drmExport = await backend.ExportTrackToPcFolderAsync(
                drmItem,
                pcDestDir,
                sourceHardwareDeviceKey: TestEkbFixtureHelper.SyntheticDeviceKeyA);
            Assert.False(drmExport.Success);
            Assert.Contains("DRM", drmExport.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(pcDestDir, "DRM Locked Track.mp3")));
        }
        finally
        {
            await orch.UnloadScopeAsync("cod43-exp");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CodecConverter_TranscodeOfflineAudioAsync_DoesNotBlockCallingThread_AndHonorsCancellation()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod43_conv_{Guid.NewGuid():N}");
        string outDir = Path.Combine(tempDir, "out");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(outDir);

        try
        {
            string srcWav = Path.Combine(tempDir, "long_tone.wav");
            WriteStereoSineWav(srcWav, 44100, durationSeconds: 4.0, freqHz: 440.0);

            var track = new AudioTrackItem
            {
                Id = "conv-1",
                Title = "NonBlocking Tone",
                Artist = "Apollo",
                Album = "COD-43",
                Format = "WAV",
                Bitrate = "1411 kbps",
                DurationSec = 4,
                SizeMb = 0.7,
                Year = 2026,
                Folder = "COD-43",
                Locations = ["pc-library"],
                SourceFilePath = srcWav
            };

            await using var backend = new WalkmanBackendService();

            // 1. Verify calling TranscodeOfflineAudioAsync returns immediately to the caller
            //    without blocking the invoking thread during CPU-bound ATRAC3+ encoding.
            var swCall = Stopwatch.StartNew();
            Task<TranscodeResult> encodeTask = backend.TranscodeOfflineAudioAsync(
                track,
                outDir,
                TargetCodec.Atrac3Plus,
                256);
            swCall.Stop();

            Assert.True(
                swCall.ElapsedMilliseconds < 250,
                $"TranscodeOfflineAudioAsync blocked the calling thread for {swCall.ElapsedMilliseconds} ms instead of returning immediately via Task.Run.");

            var result = await encodeTask;
            Assert.True(result.Success, result.ErrorMessage);
            Assert.True(File.Exists(result.OutputOmaPath));

            // 2. Verify mid-flight cancellation aborts cleanly via OperationCanceledException.
            var cancelTrack = new AudioTrackItem
            {
                Id = "conv-2",
                Title = "Cancelled Tone",
                Artist = "Apollo",
                Album = "COD-43",
                Format = "WAV",
                Bitrate = "1411 kbps",
                DurationSec = 4,
                SizeMb = 0.7,
                Year = 2026,
                Folder = "COD-43",
                Locations = ["pc-library"],
                SourceFilePath = srcWav
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await backend.TranscodeOfflineAudioAsync(
                    cancelTrack,
                    outDir,
                    TargetCodec.Atrac3Plus,
                    352,
                    cts.Token);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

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

    private static void WriteStereoSineWav(string path, int sampleRate, double durationSeconds, double freqHz)
    {
        int totalFrames = (int)Math.Round(sampleRate * durationSeconds);
        int dataBytes = totalFrames * 4;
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
        for (int i = 0; i < totalFrames; i++)
        {
            double s = 0.5 * Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate);
            short sample = (short)Math.Clamp((int)Math.Round(s * 32767.0), short.MinValue, short.MaxValue);
            bw.Write(sample);
            bw.Write(sample);
        }
    }
}
