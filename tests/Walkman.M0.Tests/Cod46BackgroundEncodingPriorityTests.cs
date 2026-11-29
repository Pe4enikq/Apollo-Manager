using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Walkman.Contracts.Devices;
using Walkman.Contracts.Engines;
using Walkman.Contracts.Plugins;
using Walkman.L1.FileManager;
using Walkman.L1.Orchestrator.Manifests;
using Walkman.L1.Orchestrator.Messaging;
using Walkman.L1.Orchestrator.Plugins;

namespace Walkman.M0.Tests;

/// <summary>
/// COD-46 regression suite verifying that background encoding work lowers CPU priority to BelowNormal
/// without altering Apollo's main process priority (Normal), throttling USB/OMGAUDIO commits (Normal),
/// reducing Environment.ProcessorCount - 1 concurrency, or leaking BelowNormal onto .NET ThreadPool threads.
/// </summary>
public sealed class Cod46BackgroundEncodingPriorityTests
{
    [Fact]
    public async Task FileManagerCoordinator_EncoderWorkers_RunOnDedicatedBelowNormalThreads_WithNormalUsbAndThreadPool()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod46_prio_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            Assert.Equal(ProcessPriorityClass.Normal, Process.GetCurrentProcess().PriorityClass);

            const int trackCount = 6;
            var requests = new List<SyncTrackRequest>(trackCount);
            for (int i = 0; i < trackCount; i++)
            {
                string src = Path.Combine(tempDir, $"track_{i:D2}.wav");
                await File.WriteAllBytesAsync(src, new byte[64]);
                requests.Add(new SyncTrackRequest(src, AudioCodecId.Mp3, 192, "COD-46"));
            }

            var spyCodec = new PriorityInspectingCodecService();
            var spyTransport = new PriorityInspectingTransportDriver();
            var spyDb = new PriorityInspectingDatabaseEngine();
            var stubOrch = new StubOrchestrator(spyCodec, spyTransport, spyDb);
            var eventBus = new WalkmanEventBus();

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
            var result = await coordinator.SyncTracksToDeviceAsync(device, requests);

            Assert.Equal(trackCount, result.SucceededCount);
            Assert.Equal(0, result.FailedCount);
            Assert.Equal(ProcessPriorityClass.Normal, Process.GetCurrentProcess().PriorityClass);

            // Requirement 4: All managed encoder workers run on dedicated background non-ThreadPool BelowNormal threads.
            Assert.Equal(trackCount, spyCodec.ObservedPriorities.Count);
            Assert.All(spyCodec.ObservedPriorities, obs =>
            {
                Assert.False(obs.IsThreadPoolThread);
                Assert.True(obs.IsBackground);
                if (OperatingSystem.IsWindows())
                {
                    Assert.Equal(ThreadPriority.BelowNormal, obs.Priority);
                }
            });

            // USB writes and OMGAUDIO table commits must NOT run on lowered BelowNormal threads.
            Assert.Equal(trackCount, spyTransport.ObservedWritePriorities.Count);
            Assert.All(spyTransport.ObservedWritePriorities, p => Assert.Equal(ThreadPriority.Normal, p));
            Assert.Equal(ThreadPriority.Normal, spyDb.ObservedCommitPriority);

            // Verify ThreadPool worker threads remain strictly at Normal priority after batch completion.
            for (int i = 0; i < 8; i++)
            {
                ThreadPriority tpPrio = await Task.Run(() => Thread.CurrentThread.Priority);
                Assert.Equal(ThreadPriority.Normal, tpPrio);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExternalCodecToolRunner_LaunchesExternalProcessAtBelowNormal_AndHandlesFastExit()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var orch = new ModuleOrchestrator(
            new WalkmanEventBus(),
            new WalkmanMediator(),
            moduleId => ResolvePluginDllPath(codebaseRoot, config, moduleId));
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod46-ext");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod46-ext");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            var runnerType = codec.GetType().Assembly.GetType("Walkman.L2.Codec.Pipeline.ExternalCodecToolRunner", throwOnError: true)!;
            var runStdoutMethod = runnerType.GetMethod("RunProcessStdoutBytesAsync", BindingFlags.Public | BindingFlags.Static)!;

            string psExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(psExe)) psExe = "powershell.exe";

            // Confirm child process observes BelowNormal OS PriorityClass immediately after Process.Start().
            var stdoutTask = (Task<byte[]>)runStdoutMethod.Invoke(
                null,
                [
                    psExe,
                    new[] { "-NoProfile", "-NonInteractive", "-Command", "[System.Diagnostics.Process]::GetCurrentProcess().PriorityClass" },
                    CancellationToken.None
                ])!;
            byte[] stdoutBytes = await stdoutTask;
            string childPrio = Encoding.UTF8.GetString(stdoutBytes).Trim();
            Assert.Equal("BelowNormal", childPrio);
            Assert.Equal(ProcessPriorityClass.Normal, Process.GetCurrentProcess().PriorityClass);

            // Confirm instant-exit process never throws on PriorityClass assignment race.
            string cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            var runAsyncMethod = runnerType.GetMethod("RunProcessAsync", BindingFlags.Public | BindingFlags.Static)!;
            await (Task)runAsyncMethod.Invoke(null, [cmdExe, new[] { "/c", "exit 0" }, CancellationToken.None])!;
        }
        finally
        {
            await orch.UnloadScopeAsync("cod46-ext");
        }
    }

    [Fact]
    public async Task ThreadPoolOfflineEncode_RestoresThreadPriorityToNormal_OnSuccessAndCancellation()
    {
        var codebaseRoot = ArchitectureDependencyTests.FindCodebaseRoot();
        var config = DetectBuildConfiguration();
        var tempDir = Path.Combine(Path.GetTempPath(), $"apollo_cod46_tp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var orch = new ModuleOrchestrator(
            new WalkmanEventBus(),
            new WalkmanMediator(),
            moduleId => ResolvePluginDllPath(codebaseRoot, config, moduleId));
        await orch.LoadModuleAsync(WellKnownModules.L2CryptoOpenMg, "cod46-tp");
        await orch.LoadModuleAsync(WellKnownModules.L2CodecPipeline, "cod46-tp");

        try
        {
            var codec = orch.ResolveRequiredEngine<ICodecService>();
            var encoderType = codec.GetType().Assembly.GetType("Walkman.L2.Codec.Pipeline.Atrac3Plus.Atrac3PlusEncoder", throwOnError: true)!;
            var encodeWavMethod = encoderType.GetMethod("EncodeWavFile", BindingFlags.Public | BindingFlags.Static)!;

            string wavPath = Path.Combine(tempDir, "short.wav");
            WriteStereoSineWav(wavPath, 44100, durationSeconds: 0.25, freqHz: 1000.0);

            // Run directly inside Task.Run on a ThreadPool worker; ThreadPriority must be Normal before AND after,
            // both on successful encode and on OperationCanceledException.
            await Task.Run(() =>
            {
                Assert.True(Thread.CurrentThread.IsThreadPoolThread);
                Assert.Equal(ThreadPriority.Normal, Thread.CurrentThread.Priority);

                _ = encodeWavMethod.Invoke(null, [wavPath, 256, CancellationToken.None]);
                Assert.Equal(ThreadPriority.Normal, Thread.CurrentThread.Priority);

                using var preCancelled = new CancellationTokenSource();
                preCancelled.Cancel();
                var tie = Assert.Throws<TargetInvocationException>(() =>
                    encodeWavMethod.Invoke(null, [wavPath, 256, preCancelled.Token]));
                Assert.IsType<OperationCanceledException>(tie.InnerException);
                Assert.Equal(ThreadPriority.Normal, Thread.CurrentThread.Priority);
            });

            Assert.Equal(ProcessPriorityClass.Normal, Process.GetCurrentProcess().PriorityClass);
        }
        finally
        {
            await orch.UnloadScopeAsync("cod46-tp");
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class PriorityInspectingCodecService : ICodecService
    {
        public ConcurrentQueue<(ThreadPriority Priority, bool IsThreadPoolThread, bool IsBackground)> ObservedPriorities { get; } = new();

        public Ea3TagMetadata ExtractMetadata(string sourceFilePath) =>
            new(Path.GetFileNameWithoutExtension(sourceFilePath), "Apollo", "COD-46", "Test", 2026, 1, 1000);

        public Task<TranscodeResult> ProcessToOmaAsync(TranscodeRequest request, CancellationToken ct = default)
        {
            var cur = Thread.CurrentThread;
            ObservedPriorities.Enqueue((cur.Priority, cur.IsThreadPoolThread, cur.IsBackground));
            Thread.Sleep(20);

            byte[] fakeOma = new byte[1024];
            BinaryPrimitives.WriteInt32BigEndian(fakeOma, request.TrackId);
            return Task.FromResult(new TranscodeResult(
                Success: true,
                OutputOmaPath: request.StagingOutputPath,
                DurationMs: 1000,
                FrameCount: 40,
                CodecParams24: 0x002010u,
                ErrorMessage: null,
                InMemoryOmaBytes: fakeOma));
        }

        public Task<bool> ExtractFromOmaAsync(string sourceOmaPath, string destinationAudioPath, uint? hardwareDeviceKey, CancellationToken ct = default) =>
            Task.FromResult(false);

        public Task<TranscodeResult> RekeyOmaAsync(string sourceOmaPath, string stagingOutputPath, int targetTrackId, uint? sourceDeviceKey, uint? targetDeviceKey, OmaEncryptionMode targetEncryptionMode, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class PriorityInspectingTransportDriver : ITransportDriver
    {
        public ConcurrentQueue<ThreadPriority> ObservedWritePriorities { get; } = new();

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

        public Task WriteFileAtomicAsync(ConnectedDeviceIdentity device, string relativePath, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
        {
            ObservedWritePriorities.Enqueue(Thread.CurrentThread.Priority);
            return Task.CompletedTask;
        }

        public Task DeleteFileAsync(ConnectedDeviceIdentity device, string relativePath, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class PriorityInspectingDatabaseEngine : IDatabaseEngine
    {
        public DatabaseFormat Format => DatabaseFormat.OmgV1;
        public ThreadPriority ObservedCommitPriority { get; private set; }

        public Task<OmgDatabaseSnapshot> ReadDatabaseAsync(ConnectedDeviceIdentity device, CancellationToken ct = default) =>
            Task.FromResult(new OmgDatabaseSnapshot(Array.Empty<AudioTrackDto>(), Array.Empty<TrackGroupDto>(), 0));

        public Task CommitTransactionAsync(ConnectedDeviceIdentity device, OmgDatabaseTransaction transaction, CancellationToken ct = default)
        {
            ObservedCommitPriority = Thread.CurrentThread.Priority;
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
            double s = 0.4 * Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate);
            short sample = (short)Math.Clamp((int)Math.Round(s * 32767.0), short.MinValue, short.MaxValue);
            bw.Write(sample);
            bw.Write(sample);
        }
    }
}
