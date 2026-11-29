using Concentus;
using Concentus.Oggfile;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NVorbis;

namespace Walkman.L2.Codec.Pipeline;

/// <summary>
/// Decodes heterogeneous audio sources (FLAC, WAV, MP3, AAC/M4A, WMA, OGG Vorbis, Opus)
/// and resamples strictly to Sony Walkman hardware PCM format: 44,100 Hz / 16-bit Stereo.
/// </summary>
internal static class AudioResamplerPipeline
{
    public const int TargetSampleRateHz = 44100;
    public const int TargetChannels = 2;
    private const float Atrac3PlusHeadroomGain = 0.9120108f; // -0.8 dB True-Peak headroom guard (RE-14 / COD-44)
    private const int HotPcm16Threshold = 29884; // 0.9120108 * 32767 (-0.8 dBFS)

    public static void TranscodeToMp3File(string sourcePath, string destMp3Path, int bitrateKbps, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var pcm = OpenNormalized44100StereoPcm16(sourcePath, ct);
        LameNativeEncoder.EncodeWaveProviderToMp3(pcm.Provider, destMp3Path, bitrateKbps, ct);
    }

    public static byte[] TranscodeToMp3Bytes(string sourcePath, int bitrateKbps, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var pcm = OpenNormalized44100StereoPcm16(sourcePath, ct);
        return LameNativeEncoder.EncodeWaveProviderToMp3Bytes(pcm.Provider, bitrateKbps, ct);
    }

    public static void DecodeTo44100StereoWav(string sourcePath, string destWavPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var pcm = OpenNormalized44100StereoPcm16(sourcePath, ct);

        using var writer = new WaveFileWriter(destWavPath, pcm.Provider.WaveFormat);
        PumpWaveProviderToStream(pcm.Provider, writer, ct);
    }

    public static NormalizedPcm16Stream OpenNormalized44100StereoPcm16(
        string sourcePath,
        CancellationToken ct,
        bool applyAtrac3PlusHeadroomGuard = false)
    {
        ct.ThrowIfCancellationRequested();

        // COD-41 Phase 2: Fast-path for native 44.1 kHz / 16-bit / stereo PCM WAV — bypasses both
        // 128-tap sinc WdlResampler and float32 round-trip conversion completely.
        // COD-44 (§6.3): When preparing ATRAC3plus PCM, scan for hot peaks > -0.8 dBFS (early exit on first hot sample)
        // so 0 dBFS masters receive clean -0.8 dB headroom (0 DAC clips) while moderate inputs (<= -0.8 dBFS) stay unity!
        if (Path.GetExtension(sourcePath).Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            var wav = new WaveFileReader(sourcePath);
            if (wav.WaveFormat.Encoding == WaveFormatEncoding.Pcm &&
                wav.WaveFormat.SampleRate == TargetSampleRateHz &&
                wav.WaveFormat.Channels == TargetChannels &&
                wav.WaveFormat.BitsPerSample == 16)
            {
                if (applyAtrac3PlusHeadroomGuard && HasHotPcm16Peak(wav, ct))
                {
                    return new NormalizedPcm16Stream(
                        new ScaledPcm16WaveProvider(wav, Atrac3PlusHeadroomGain),
                        wav,
                        usedResampler: false);
                }

                return new NormalizedPcm16Stream(wav, wav, usedResampler: false);
            }

            try
            {
                bool needsResample = wav.WaveFormat.SampleRate != TargetSampleRateHz;
                ISampleProvider stereo44k = NormalizeTo44100Stereo(wav.ToSampleProvider(), applyAtrac3PlusHeadroomGuard);
                return new NormalizedPcm16Stream(new SampleToWaveProvider16(stereo44k), wav, usedResampler: needsResample);
            }
            catch
            {
                wav.Dispose();
                throw;
            }
        }

        var decoded = OpenDecodedSampleStream(sourcePath, ct);
        try
        {
            bool needsResample = decoded.Provider.WaveFormat.SampleRate != TargetSampleRateHz;
            ISampleProvider stereo44k = NormalizeTo44100Stereo(decoded.Provider, applyAtrac3PlusHeadroomGuard);
            return new NormalizedPcm16Stream(new SampleToWaveProvider16(stereo44k), decoded, usedResampler: needsResample);
        }
        catch
        {
            decoded.Dispose();
            throw;
        }
    }

    private static bool HasHotPcm16Peak(WaveFileReader wav, CancellationToken ct)
    {
        long origPos = wav.Position;
        try
        {
            byte[] buf = new byte[65536];
            int read;
            while ((read = wav.Read(buf, 0, buf.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                for (int i = 0; i + 1 < read; i += 2)
                {
                    short s = (short)(buf[i] | (buf[i + 1] << 8));
                    int mag = s == short.MinValue ? 32768 : Math.Abs((int)s);
                    if (mag > HotPcm16Threshold)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        finally
        {
            wav.Position = origPos;
        }
    }

    private sealed class ScaledPcm16WaveProvider : IWaveProvider
    {
        private readonly IWaveProvider _source;
        private readonly float _gain;

        public ScaledPcm16WaveProvider(IWaveProvider source, float gain)
        {
            _source = source;
            _gain = gain;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public int Read(byte[] buffer, int offset, int count)
        {
            int read = _source.Read(buffer, offset, count);
            for (int i = 0; i + 1 < read; i += 2)
            {
                int idx = offset + i;
                short s = (short)(buffer[idx] | (buffer[idx + 1] << 8));
                int scaled = (int)MathF.Round(s * _gain);
                short clamped = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
                buffer[idx] = (byte)(clamped & 0xFF);
                buffer[idx + 1] = (byte)((clamped >> 8) & 0xFF);
            }

            return read;
        }
    }

    internal sealed class NormalizedPcm16Stream : IDisposable
    {
        private readonly IDisposable _resource;

        public NormalizedPcm16Stream(IWaveProvider provider, IDisposable resource, bool usedResampler)
        {
            Provider = provider;
            _resource = resource;
            UsedResampler = usedResampler;
        }

        public IWaveProvider Provider { get; }
        public bool UsedResampler { get; }

        public void Dispose() => _resource.Dispose();
    }

    internal static bool UsesResamplerForFileForTest(string sourcePath)
    {
        using var pcm = OpenNormalized44100StereoPcm16(sourcePath, CancellationToken.None);
        return pcm.UsedResampler;
    }

    public static void ConvertWavToMp3File(string sourceWavPath, string destMp3Path, int bitrateKbps, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var reader = new WaveFileReader(sourceWavPath);
        ISampleProvider stereo44k = NormalizeTo44100Stereo(reader.ToSampleProvider());
        var pcm16 = new SampleToWaveProvider16(stereo44k);

        LameNativeEncoder.EncodeWaveProviderToMp3(pcm16, destMp3Path, bitrateKbps, ct);
    }

    private static ISampleProvider NormalizeTo44100Stereo(ISampleProvider input, bool applyAtrac3PlusHeadroomGuard = false)
    {
        ISampleProvider current = input;

        if (current.WaveFormat.Channels == 1)
        {
            current = new MonoToStereoSampleProvider(current);
        }
        else if (current.WaveFormat.Channels > 2)
        {
            var multiplexer = new MultiplexingSampleProvider([current], 2);
            multiplexer.ConnectInputToOutput(0, 0);
            multiplexer.ConnectInputToOutput(1, 1);
            current = multiplexer;
        }

        if (current.WaveFormat.SampleRate != TargetSampleRateHz)
        {
            current = new HighQualityWdlResamplerProvider(current, TargetSampleRateHz);
            current = new TruePeakHeadroomSampleProvider(current, 0.89125094f); // -1.0 dB True Peak headroom guard
        }
        else if (applyAtrac3PlusHeadroomGuard)
        {
            // COD-44 (§6.3): Apply -0.8 dB headroom guard on 44.1 kHz ATRAC3plus sources while keeping
            // COD-41's 44.1 kHz sinc-resampler bypass intact.
            current = new TruePeakHeadroomSampleProvider(current, Atrac3PlusHeadroomGain);
        }

        return current;
    }

    private sealed class HighQualityWdlResamplerProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly WdlResampler _resampler;
        private readonly int _channels;

        public HighQualityWdlResamplerProvider(ISampleProvider source, int targetSampleRate)
        {
            _source = source;
            _channels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(targetSampleRate, _channels);
            _resampler = new WdlResampler();
            _resampler.SetMode(interp: true, filtercnt: 2, sinc: true, sinc_size: 128, sinc_interpsize: 32);
            _resampler.SetFilterParms();
            _resampler.SetFeedMode(false);
            _resampler.SetRates(source.WaveFormat.SampleRate, targetSampleRate);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int framesRequested = count / _channels;
            if (framesRequested <= 0)
            {
                return 0;
            }

            int totalOutFrames = 0;
            while (totalOutFrames < framesRequested)
            {
                int remainingFrames = framesRequested - totalOutFrames;
                int inNeeded = _resampler.ResamplePrepare(remainingFrames, _channels, out float[] inBuffer, out int inBufferOffset);
                int inAvailable = _source.Read(inBuffer, inBufferOffset, inNeeded * _channels) / _channels;
                int outAvailable = _resampler.ResampleOut(buffer, offset + totalOutFrames * _channels, inAvailable, remainingFrames, _channels);
                totalOutFrames += outAvailable;

                if (outAvailable == 0 && inAvailable == 0)
                {
                    break;
                }
            }

            return totalOutFrames * _channels;
        }
    }

    internal static int ResampleChunkedSineFramesForTest(int sourceSampleRate, int targetSampleRate, int totalFrames, int maxFramesPerRead)
    {
        var src = new ChunkedTestSineProvider(sourceSampleRate, TargetChannels, totalFrames, maxFramesPerRead);
        var provider = new HighQualityWdlResamplerProvider(src, targetSampleRate);
        float[] buf = new float[2048];
        int totalSamples = 0;
        int read;
        while ((read = provider.Read(buf, 0, buf.Length)) > 0)
        {
            totalSamples += read;
        }
        return totalSamples / TargetChannels;
    }

    private sealed class ChunkedTestSineProvider(int sampleRate, int channels, int totalFrames, int maxFramesPerRead) : ISampleProvider
    {
        private int _posFrames;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            int framesWanted = Math.Min(count / channels, maxFramesPerRead);
            int toProduce = Math.Min(framesWanted, totalFrames - _posFrames);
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

    private sealed class TruePeakHeadroomSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly float _gain;

        public TruePeakHeadroomSampleProvider(ISampleProvider source, float gain)
        {
            _source = source;
            _gain = gain;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            int read = _source.Read(buffer, offset, count);
            for (int i = 0; i < read; i++)
            {
                buffer[offset + i] *= _gain;
            }

            return read;
        }
    }

    private static void PumpWaveProviderToStream(IWaveProvider source, Stream destination, CancellationToken ct)
    {
        using var priorityScope = EncodingPriorityScope.EnterBelowNormal();
        byte[] buffer = new byte[65536];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            destination.Write(buffer, 0, read);
        }
    }

    private static DecodedSampleStream OpenDecodedSampleStream(string sourcePath, CancellationToken ct)
    {
        string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        switch (ext)
        {
            case ".ogg":
            {
                var vorbis = new VorbisReader(sourcePath);
                try
                {
                    return new DecodedSampleStream(new VorbisSampleProvider(vorbis), vorbis);
                }
                catch
                {
                    vorbis.Dispose();
                    throw;
                }
            }
            case ".opus":
            {
                var fs = File.OpenRead(sourcePath);
                try
                {
                    var opusProvider = new OpusOggSampleProvider(fs);
                    return new DecodedSampleStream(opusProvider, opusProvider);
                }
                catch
                {
                    fs.Dispose();
                    throw;
                }
            }
            case ".wav":
            {
                var wav = new WaveFileReader(sourcePath);
                try
                {
                    return new DecodedSampleStream(wav.ToSampleProvider(), wav);
                }
                catch
                {
                    wav.Dispose();
                    throw;
                }
            }
            case ".aiff":
            case ".aif":
            {
                var aiff = new AiffFileReader(sourcePath);
                try
                {
                    return new DecodedSampleStream(aiff.ToSampleProvider(), aiff);
                }
                catch
                {
                    aiff.Dispose();
                    throw;
                }
            }
            case ".oma":
            case ".aa3":
            case ".omg":
            case ".at3":
            case ".at9":
            case ".aea":
            case ".wv":
            case ".ape":
            {
                return OpenViaVgmstreamWav(sourcePath, ct);
            }
            default:
            {
                if (OperatingSystem.IsWindows())
                {
                    try
                    {
                        var mf = new MediaFoundationReader(sourcePath);
                        try
                        {
                            return new DecodedSampleStream(mf.ToSampleProvider(), mf);
                        }
                        catch
                        {
                            mf.Dispose();
                            throw;
                        }
                    }
                    catch when (ext == ".flac")
                    {
                        var flac = new FlacWaveStream(sourcePath);
                        try
                        {
                            return new DecodedSampleStream(flac.ToSampleProvider(), flac);
                        }
                        catch
                        {
                            flac.Dispose();
                            throw;
                        }
                    }
                    catch when (ext == ".mp3")
                    {
                        var mp3 = new Mp3FileReader(sourcePath);
                        try
                        {
                            return new DecodedSampleStream(mp3.ToSampleProvider(), mp3);
                        }
                        catch
                        {
                            mp3.Dispose();
                            throw;
                        }
                    }
                }

                if (ext == ".flac")
                {
                    var flac = new FlacWaveStream(sourcePath);
                    try
                    {
                        return new DecodedSampleStream(flac.ToSampleProvider(), flac);
                    }
                    catch
                    {
                        flac.Dispose();
                        throw;
                    }
                }

                var afr = new AudioFileReader(sourcePath);
                return new DecodedSampleStream(afr, afr);
            }
        }
    }

    private sealed class DecodedSampleStream : IDisposable
    {
        private readonly IDisposable _resource;

        public DecodedSampleStream(ISampleProvider provider, IDisposable resource)
        {
            Provider = provider;
            _resource = resource;
        }

        public ISampleProvider Provider { get; }

        public void Dispose() => _resource.Dispose();
    }

    private static DecodedSampleStream OpenViaVgmstreamWav(string sourcePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool isAea = Path.GetExtension(sourcePath).Equals(".aea", StringComparison.OrdinalIgnoreCase);

        // COD-41 Phase 2: Stream decoded PCM WAV directly from vgmstream-cli stdout pipe (-P)
        // into memory with zero temporary WAV disk round-trip.
        if (!isAea)
        {
            try
            {
                string vgmCli = ExternalCodecToolRunner.ResolveToolExecutable("vgmstream", "vgmstream-cli.exe");
                byte[] wavBytes = ExternalCodecToolRunner.RunProcessStdoutBytesAsync(vgmCli, ["-P", sourcePath], ct)
                    .GetAwaiter()
                    .GetResult();

                if (wavBytes.Length >= 44 &&
                    wavBytes[0] == (byte)'R' && wavBytes[1] == (byte)'I' &&
                    wavBytes[2] == (byte)'F' && wavBytes[3] == (byte)'F')
                {
                    RepairInMemoryWavHeader(wavBytes);
                    var ms = new MemoryStream(wavBytes, writable: false);
                    try
                    {
                        var reader = new WaveFileReader(ms);
                        return new DecodedSampleStream(reader.ToSampleProvider(), reader);
                    }
                    catch
                    {
                        ms.Dispose();
                        throw;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Fall back to temp-file decode or Media Foundation below.
            }
        }

        string tempWav = Path.Combine(Path.GetTempPath(), $"apollo_vgm_{Guid.NewGuid():N}.wav");
        try
        {
            if (isAea)
            {
                string atracdencExe = ExternalCodecToolRunner.ResolveToolExecutable("atracdenc", "atracdenc.exe");
                ExternalCodecToolRunner.RunProcessAsync(atracdencExe, ["-d", "-i", sourcePath, "-o", tempWav], ct)
                    .GetAwaiter()
                    .GetResult();
                RepairZeroLengthWavHeader(tempWav);
            }
            else
            {
                string vgmCli = ExternalCodecToolRunner.ResolveToolExecutable("vgmstream", "vgmstream-cli.exe");
                ExternalCodecToolRunner.RunProcessAsync(vgmCli, ["-o", tempWav, sourcePath], ct)
                    .GetAwaiter()
                    .GetResult();
            }
            if (!File.Exists(tempWav))
            {
                throw new InvalidDataException($"External decoder failed to decode '{Path.GetFileName(sourcePath)}'.");
            }

            var reader = new WaveFileReader(tempWav);
            var cleanup = new TempFileDisposable(reader, tempWav);
            try
            {
                return new DecodedSampleStream(reader.ToSampleProvider(), cleanup);
            }
            catch
            {
                cleanup.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            if (File.Exists(tempWav))
            {
                try { File.Delete(tempWav); } catch { }
            }
            throw;
        }
        catch
        {
            if (File.Exists(tempWav))
            {
                try { File.Delete(tempWav); } catch { }
            }

            // Fallback to Windows Media Foundation if a host codec is registered (e.g. WavPack/APE DirectShow/MF).
            if (OperatingSystem.IsWindows())
            {
                var mf = new MediaFoundationReader(sourcePath);
                try
                {
                    return new DecodedSampleStream(mf.ToSampleProvider(), mf);
                }
                catch
                {
                    mf.Dispose();
                    throw;
                }
            }

            throw;
        }
    }

    internal static void RepairInMemoryWavHeader(byte[] wavBytes)
    {
        if (wavBytes.Length < 44 ||
            wavBytes[0] != (byte)'R' || wavBytes[1] != (byte)'I' ||
            wavBytes[2] != (byte)'F' || wavBytes[3] != (byte)'F')
        {
            return;
        }

        int riffSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(wavBytes.AsSpan(4, 4));
        if (riffSize <= 0)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(wavBytes.AsSpan(4, 4), wavBytes.Length - 8);
        }

        int limit = Math.Min(wavBytes.Length, 4096);
        long pos = 12;
        while (pos + 8 <= limit)
        {
            int p = (int)pos;
            bool isData = wavBytes[p] == (byte)'d' && wavBytes[p + 1] == (byte)'a' &&
                          wavBytes[p + 2] == (byte)'t' && wavBytes[p + 3] == (byte)'a';
            int chunkSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(wavBytes.AsSpan(p + 4, 4));
            if (isData)
            {
                if (chunkSize <= 0 && wavBytes.Length > p + 8)
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
                        wavBytes.AsSpan(p + 4, 4),
                        wavBytes.Length - (p + 8));
                }
                break;
            }

            if (chunkSize < 0)
            {
                break;
            }

            pos += 8L + chunkSize + (chunkSize & 1);
        }
    }

    internal static void RepairZeroLengthWavHeader(string wavPath)
    {
        if (!File.Exists(wavPath)) return;
        using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        long fileLen = fs.Length;
        if (fileLen < 44) return;

        int headLen = (int)Math.Min(fileLen, 128L);
        Span<byte> head = stackalloc byte[headLen];
        int read = fs.Read(head);
        if (read < 44 || head[0] != (byte)'R' || head[1] != (byte)'I' || head[2] != (byte)'F' || head[3] != (byte)'F')
        {
            return;
        }

        int riffSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(head.Slice(4, 4));
        if (riffSize == 0)
        {
            Span<byte> lenBytes = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(lenBytes, (int)Math.Min(int.MaxValue, fileLen - 8));
            fs.Position = 4;
            fs.Write(lenBytes);
        }

        long pos = 12;
        while (pos + 8 <= read)
        {
            int p = (int)pos;
            bool isData = head[p] == (byte)'d' && head[p + 1] == (byte)'a' && head[p + 2] == (byte)'t' && head[p + 3] == (byte)'a';
            int chunkSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(head.Slice(p + 4, 4));
            if (isData)
            {
                if (chunkSize == 0 && fileLen > pos + 8)
                {
                    Span<byte> dataLenBytes = stackalloc byte[4];
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dataLenBytes, (int)Math.Min(int.MaxValue, fileLen - (pos + 8)));
                    fs.Position = pos + 4;
                    fs.Write(dataLenBytes);
                }
                break;
            }
            if (chunkSize < 0) break;
            pos += 8L + chunkSize + (chunkSize & 1);
        }
    }

    private sealed class TempFileDisposable : IDisposable
    {
        private readonly IDisposable _inner;
        private readonly string _tempPath;

        public TempFileDisposable(IDisposable inner, string tempPath)
        {
            _inner = inner;
            _tempPath = tempPath;
        }

        public void Dispose()
        {
            try { _inner.Dispose(); } catch { }
            if (File.Exists(_tempPath))
            {
                try { File.Delete(_tempPath); } catch { }
            }
        }
    }

    private sealed class VorbisSampleProvider : ISampleProvider
    {
        private readonly VorbisReader _reader;

        public VorbisSampleProvider(VorbisReader reader)
        {
            _reader = reader;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(reader.SampleRate, reader.Channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count) =>
            _reader.ReadSamples(buffer, offset, count);
    }

    private sealed class OpusOggSampleProvider : ISampleProvider, IDisposable
    {
        private readonly Stream _stream;
        private readonly IOpusDecoder _decoder;
        private readonly OpusOggReadStream _oggStream;
        private short[] _pendingPacket = Array.Empty<short>();
        private int _pendingOffset;

        public OpusOggSampleProvider(Stream stream)
        {
            _stream = stream;
            _decoder = OpusCodecFactory.CreateDecoder(48000, 2);
            _oggStream = new OpusOggReadStream(_decoder, stream);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int written = 0;
            while (written < count)
            {
                if (_pendingOffset >= _pendingPacket.Length)
                {
                    if (!_oggStream.HasNextPacket)
                    {
                        break;
                    }

                    short[]? next = _oggStream.DecodeNextPacket();
                    if (next is null || next.Length == 0)
                    {
                        continue;
                    }

                    _pendingPacket = next;
                    _pendingOffset = 0;
                }

                int available = _pendingPacket.Length - _pendingOffset;
                int toCopy = Math.Min(available, count - written);
                for (int i = 0; i < toCopy; i++)
                {
                    buffer[offset + written + i] = _pendingPacket[_pendingOffset + i] / 32768f;
                }

                _pendingOffset += toCopy;
                written += toCopy;
            }

            return written;
        }

        public void Dispose()
        {
            _stream.Dispose();
        }
    }
}
