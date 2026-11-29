using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Walkman.Contracts.Devices;
using Walkman.Contracts.Engines;
using Walkman.Contracts.Messaging;
using Walkman.Contracts.Plugins;
using Walkman.L1.FileManager;
using Walkman.L1.Orchestrator.Manifests;
using Walkman.L1.Orchestrator.Messaging;
using Walkman.L1.Orchestrator.Plugins;

namespace Walkman.M0.Tests;

/// <summary>
/// COD-41 regression suite verifying:
/// 1. 44.1 kHz stereo bypasses 128-tap sinc WdlResampler while 48 kHz engages it.
/// 2. In-memory streaming ATRAC3+ encoding + in-memory .OMA assembly produces byte-identical output
///    to disk-staged .OMA without touching disk, and piped vgmstream stdout decode works cleanly.
/// 3. FileManagerCoordinator parallel Channel&lt;T&gt; producer-consumer overlaps CPU transcoding with
///    strictly serialized Concurrency=1 USB writes and deterministic OMGAUDIO commit ordering.
/// </summary>
public sealed class Cod41ParallelPipelineTests
{
    [Fact]
    public async Task Atrac3Plus_InMemoryStreamingAnd44100Bypass_MatchesDiskOutputBitForBit()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var configuration = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod41_mem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var orchestrator = CreateOrchestrator(codebaseRoot, configuration);
        await orchestrator.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod41-mem");
        await orchestrator.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod41-mem");

        try
        {
            var codec = orchestrator.ResolveRequiredEngine<ICodecService>();
            var resamplerType = codec.GetType().Assembly.GetType("Walkman.L2.Codec.Pipeline.AudioResamplerPipeline", throwOnError: true)!;
            var usesResamplerMethod = resamplerType.GetMethod("UsesResamplerForFileForTest", BindingFlags.NonPublic | BindingFlags.Static)!;

            string wav44 = Path.Combine(tempDir, "tone_44k.wav");
            string wav48 = Path.Combine(tempDir, "tone_48k.wav");
            WriteStereoSineWav(wav44, 44100, durationSeconds: 1.0, freqHz: 1000.0);
            WriteStereoSineWav(wav48, 48000, durationSeconds: 1.0, freqHz: 1000.0);

            Assert.False((bool)usesResamplerMethod.Invoke(null, [wav44])!);
            Assert.True((bool)usesResamplerMethod.Invoke(null, [wav48])!);

            string diskOmaPath = Path.Combine(tempDir, "disk.oma");
            string memOmaPath = Path.Combine(tempDir, "never_created.oma");
            var tags = new Ea3TagMetadata("Parity Track", "Apollo", "COD-41", "Test", 2026, 1, 0);

            var diskRes = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: wav44,
                StagingOutputPath: diskOmaPath,
                TargetCodec: AudioCodecId.Atrac3Plus,
                TargetBitrateKbps: 256,
                EncryptionMode: OmaEncryptionMode.Unprotected_0xFFFF,
                TrackId: 1,
                HardwareDeviceKey: null,
                Tags: tags,
                Ea3BlockSize: 1024,
                OutputInMemoryOnly: false));

            var memRes = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: wav44,
                StagingOutputPath: memOmaPath,
                TargetCodec: AudioCodecId.Atrac3Plus,
                TargetBitrateKbps: 256,
                EncryptionMode: OmaEncryptionMode.Unprotected_0xFFFF,
                TrackId: 1,
                HardwareDeviceKey: null,
                Tags: tags,
                Ea3BlockSize: 1024,
                OutputInMemoryOnly: true));

            Assert.True(diskRes.Success, diskRes.ErrorMessage);
            Assert.True(memRes.Success, memRes.ErrorMessage);
            Assert.True(File.Exists(diskOmaPath));
            Assert.False(File.Exists(memOmaPath));
            Assert.NotNull(memRes.InMemoryOmaBytes);
            Assert.Null(diskRes.InMemoryOmaBytes);

            byte[] diskBytes = await File.ReadAllBytesAsync(diskOmaPath);
            byte[] memBytes = memRes.InMemoryOmaBytes!;
            Assert.Equal(diskBytes.Length, memBytes.Length);
            // ea3 tag block (bytes 0..1023) and entire encoded ATRAC3+ audio bitstream (offset 1120..end)
            // must be bit-for-bit identical (only the per-wrap random 20-byte CID inside EA3+12..31 differs).
            Assert.Equal(diskBytes[..1024], memBytes[..1024]);
            Assert.Equal(diskBytes[(1024 + 96)..], memBytes[(1024 + 96)..]);
            Assert.Equal(diskRes.FrameCount, memRes.FrameCount);
            Assert.Equal(diskRes.DurationMs, memRes.DurationMs);
            Assert.Equal(diskRes.CodecParams24, memRes.CodecParams24);

            // Verify piped vgmstream-cli -P stdout PCM decode by re-encoding the 256k .oma into 128k ATRAC3+ in memory.
            var reencodeRes = await codec.ProcessToOmaAsync(new TranscodeRequest(
                SourceFilePath: diskOmaPath,
                StagingOutputPath: Path.Combine(tempDir, "never_created_128.oma"),
                TargetCodec: AudioCodecId.Atrac3Plus,
                TargetBitrateKbps: 128,
                EncryptionMode: OmaEncryptionMode.Unprotected_0xFFFF,
                TrackId: 2,
                HardwareDeviceKey: null,
                Tags: tags,
                Ea3BlockSize: 1024,
                OutputInMemoryOnly: true));

            Assert.True(reencodeRes.Success, reencodeRes.ErrorMessage);
            Assert.NotNull(reencodeRes.InMemoryOmaBytes);
            Assert.True(reencodeRes.InMemoryOmaBytes!.Length > 2048);
        }
        finally
        {
            await orchestrator.UnloadScopeAsync("cod41-mem");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task FileManagerCoordinator_ParallelChannelPipeline_SerializesUsbWrites_AndPreservesDeterministicOrder()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod41_pipe_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            const int trackCount = 10;
            var requests = new List<SyncTrackRequest>(trackCount);
            for (int i = 0; i < trackCount; i++)
            {
                string src = Path.Combine(tempDir, $"track_{i:D2}.wav");
                await File.WriteAllBytesAsync(src, new byte[64]);
                requests.Add(new SyncTrackRequest(
                    SourceFilePath: src,
                    TargetCodec: AudioCodecId.Mp3,
                    TargetBitrateKbps: 192,
                    GroupName: "COD-41"));
            }

            var spyCodec = new StaggeredInMemoryCodecService();
            var spyTransport = new SerializedUsbSpyTransportDriver(spyCodec);
            var spyDb = new CapturingDatabaseEngine();
            var stubOrch = new StubOrchestrator(spyCodec, spyTransport, spyDb);
            var eventBus = new WalkmanEventBus();
            var progressPct = new ConcurrentQueue<double>();
            using var sub = eventBus.Subscribe<TransferProgressEvent>(e => progressPct.Enqueue(e.PercentComplete));

            var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
            var registry = DeviceManifestRegistry.LoadFromFile(Path.Combine(codebaseRoot, "manifests", "devices.json"));
            var probe = new DeviceDetectionProbe(
                VendorId: 0x054C,
                ProductId: 0x01FB,
                UsbProductString: "SONY NW-E403",
                VolumeRootPath: tempDir,
                VolumeSerialNumber: TestEkbFixtureHelper.SyntheticVolumeSerialA,
                TotalVolumeBytes: 250_000_000L,
                HardwareDvIdSegment: 0x0128,
                HardwareDvIdKey: TestEkbFixtureHelper.SyntheticDeviceKeyA,
                PresentRootFolders: ["OMGAUDIO"],
                PresentOmgAudioFiles: ["00GTRLST.DAT"]);
            var device = registry.ResolveDevice(probe).Identity! with { VolumeRootPath = tempDir };

            var coordinator = new FileManagerCoordinator(stubOrch, eventBus, Path.Combine(tempDir, "slots"));
            var batchResult = await coordinator.SyncTracksToDeviceAsync(device, requests);

            Assert.Equal(trackCount, batchResult.SucceededCount);
            Assert.Equal(0, batchResult.FailedCount);
            Assert.Empty(batchResult.Errors);

            // Guardrail 1: USB writes MUST be strictly serialized (Concurrency = 1).
            Assert.Equal(1, spyTransport.MaxConcurrentWrites);
            Assert.Equal(trackCount, spyTransport.WrittenPaths.Count);

            // Guardrail 2: On multi-core CPUs, producer workers ran in parallel AND overlapped with USB writes.
            if (Environment.ProcessorCount >= 3)
            {
                Assert.True(spyCodec.MaxConcurrentEncodes >= 2, $"Expected >=2 concurrent encoders, got {spyCodec.MaxConcurrentEncodes}.");
                Assert.True(spyTransport.WriteOccurredWhileEncodersActive, "Expected USB consumer to start writing before all CPU encoders finished.");
            }

            // Guardrail 3: In-memory flag was requested so zero staged .OMA files were written to temp disk.
            Assert.True(spyCodec.AllRequestsWereInMemoryOnly);

            // Guardrail 4: OMGAUDIO commit received tracks in exact deterministic original request order 0..N-1.
            Assert.NotNull(spyDb.LastTransaction);
            var committedTitles = spyDb.LastTransaction!.UpsertedTracks.Select(t => t.Title).ToArray();
            var expectedTitles = Enumerable.Range(0, trackCount).Select(i => $"track_{i:D2}").ToArray();
            Assert.Equal(expectedTitles, committedTitles);
            Assert.Contains(100.0, progressPct);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class StaggeredInMemoryCodecService : ICodecService
    {
        private int _activeEncodes;
        private int _maxConcurrentEncodes;
        public int MaxConcurrentEncodes => Volatile.Read(ref _maxConcurrentEncodes);
        public int ActiveEncodes => Volatile.Read(ref _activeEncodes);
        public bool AllRequestsWereInMemoryOnly { get; private set; } = true;

        public Ea3TagMetadata ExtractMetadata(string sourceFilePath) =>
            new(Path.GetFileNameWithoutExtension(sourceFilePath), "Apollo", "COD-41", "Test", 2026, 1, 1000);

        public async Task<TranscodeResult> ProcessToOmaAsync(TranscodeRequest request, CancellationToken ct = default)
        {
            if (!request.OutputInMemoryOnly)
            {
                AllRequestsWereInMemoryOnly = false;
            }

            int current = Interlocked.Increment(ref _activeEncodes);
            UpdateMax(ref _maxConcurrentEncodes, current);
            try
            {
                // Reverse staggered delay: later tracks finish faster to stress deterministic commit ordering.
                int delayMs = Math.Max(15, (12 - request.TrackId) * 20);
                await Task.Delay(delayMs, ct);

                byte[] fakeOma = new byte[1024];
                BinaryPrimitives.WriteInt32BigEndian(fakeOma, request.TrackId);
                return new TranscodeResult(
                    Success: true,
                    OutputOmaPath: request.StagingOutputPath,
                    DurationMs: 1000,
                    FrameCount: 40,
                    CodecParams24: 0x002010u,
                    ErrorMessage: null,
                    InMemoryOmaBytes: fakeOma);
            }
            finally
            {
                Interlocked.Decrement(ref _activeEncodes);
            }
        }

        public Task<bool> ExtractFromOmaAsync(string sourceOmaPath, string destinationAudioPath, uint? hardwareDeviceKey, CancellationToken ct = default) =>
            Task.FromResult(false);

        public Task<TranscodeResult> RekeyOmaAsync(string sourceOmaPath, string stagingOutputPath, int targetTrackId, uint? sourceDeviceKey, uint? targetDeviceKey, OmaEncryptionMode targetEncryptionMode, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class SerializedUsbSpyTransportDriver(StaggeredInMemoryCodecService codecSpy) : ITransportDriver
    {
        private int _activeWrites;
        private int _maxConcurrentWrites;
        public int MaxConcurrentWrites => Volatile.Read(ref _maxConcurrentWrites);
        public bool WriteOccurredWhileEncodersActive { get; private set; }
        public ConcurrentQueue<string> WrittenPaths { get; } = new();

        public TransportProtocol Protocol => TransportProtocol.MassStorage;

        public Task<VolumeSpaceInfo> GetSpaceInfoAsync(ConnectedDeviceIdentity device, CancellationToken ct = default) =>
            Task.FromResult(new VolumeSpaceInfo(1_000_000_000, 900_000_000, 0x12345678u));

        public Task<bool> ExistsAsync(ConnectedDeviceIdentity device, string relativePath, CancellationToken ct = default) =>
            Task.FromResult(false);

        public Task<IReadOnlyList<string>> ListFilesAsync(ConnectedDeviceIdentity device, string relativeDirectory, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        public Task<byte[]> ReadFileAsync(ConnectedDeviceIdentity device, string relativePath, CancellationToken ct = default) =>
            throw new FileNotFoundException(relativePath);

        public Task<byte[]> ReadFilePrefixAsync(ConnectedDeviceIdentity device, string relativePath, int maxBytes, CancellationToken ct = default) =>
            throw new FileNotFoundException(relativePath);

        public Task<long> GetFileLengthAsync(ConnectedDeviceIdentity device, string relativePath, CancellationToken ct = default) =>
            Task.FromResult(0L);

        public async Task WriteFileAtomicAsync(ConnectedDeviceIdentity device, string relativePath, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
        {
            int current = Interlocked.Increment(ref _activeWrites);
            UpdateMax(ref _maxConcurrentWrites, current);
            try
            {
                if (codecSpy.ActiveEncodes > 0)
                {
                    WriteOccurredWhileEncodersActive = true;
                }

                await Task.Delay(25, ct);
                WrittenPaths.Enqueue(relativePath);
            }
            finally
            {
                Interlocked.Decrement(ref _activeWrites);
            }
        }

        public Task DeleteFileAsync(ConnectedDeviceIdentity device, string relativePath, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class CapturingDatabaseEngine : IDatabaseEngine
    {
        public DatabaseFormat Format => DatabaseFormat.OmgV1;
        public OmgDatabaseTransaction? LastTransaction { get; private set; }

        public Task<OmgDatabaseSnapshot> ReadDatabaseAsync(ConnectedDeviceIdentity device, CancellationToken ct = default) =>
            Task.FromResult(new OmgDatabaseSnapshot(Array.Empty<AudioTrackDto>(), Array.Empty<TrackGroupDto>(), 0));

        public Task CommitTransactionAsync(ConnectedDeviceIdentity device, OmgDatabaseTransaction transaction, CancellationToken ct = default)
        {
            LastTransaction = transaction;
            return Task.CompletedTask;
        }

        public Task RebuildFromTracksAsync(ConnectedDeviceIdentity device, IReadOnlyList<AudioTrackDto> tracks, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class StubOrchestrator(ICodecService codec, ITransportDriver transport, IDatabaseEngine db) : IModuleOrchestrator
    {
        public IReadOnlyCollection<string> LoadedModuleIds => Array.Empty<string>();
        public Task<IReadOnlyList<string>> HydrateForDeviceAsync(ConnectedDeviceIdentity device, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public Task<IReadOnlyList<string>> HydrateForUnrecognizedDeviceAsync(DeviceDetectionProbe probe, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public Task LoadModuleAsync(string moduleId, string scopeId, CancellationToken ct = default) => Task.CompletedTask;
        public Task UnloadScopeAsync(string scopeId, CancellationToken ct = default) => Task.CompletedTask;

        public TService? TryResolveEngine<TService>() where TService : class
        {
            if (typeof(TService) == typeof(ICodecService)) return (TService)codec;
            if (typeof(TService) == typeof(ITransportDriver)) return (TService)transport;
            if (typeof(TService) == typeof(IDatabaseEngine)) return (TService)db;
            return null;
        }

        public TService ResolveRequiredEngine<TService>() where TService : class =>
            TryResolveEngine<TService>() ?? throw new InvalidOperationException($"Missing {typeof(TService).Name}");
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < candidate)
        {
            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
            {
                break;
            }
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
