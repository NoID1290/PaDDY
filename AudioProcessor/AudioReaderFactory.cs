using System;
using System.Buffers;
using System.IO;
using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;
using CUETools.Codecs;
using CUETools.Codecs.FLAKE;
using ManagedBass;
using NAudio.Flac;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using WaveFormat = NAudio.Wave.WaveFormat;

namespace NoIDSoftwork.AudioProcessor
{
    /// <summary>
    /// Opens the right <see cref="IUnifiedAudioReader"/> based on file extension.
    /// </summary>
    public static class AudioReaderFactory
    {
        public static IUnifiedAudioReader Open(string filePath)
        {
            string ext = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();

            // When BASS is loaded, route MP3/AAC/M4A/WMA directly through BASS
            // to completely eliminate Windows Media Foundation COM apartment restrictions
            if (BassEngineManager.IsAvailable && (ext == "mp3" || ext == "m4a" || ext == "aac" || ext == "wma"))
            {
                try
                {
                    return new BassReaderAdapter(filePath);
                }
                catch { }
            }

            try
            {
                return ext switch
                {
                    "ogg" => new VorbisReaderAdapter(filePath),
                    "opus" => new OpusReaderAdapter(filePath),
                    "flac" => new FlacReaderAdapter(filePath),
                    "m4a" => BassEngineManager.IsAvailable ? new BassReaderAdapter(filePath) : new AacReaderAdapter(filePath),
                    "aac" => BassEngineManager.IsAvailable ? new BassReaderAdapter(filePath) : new AacReaderAdapter(filePath),
                    _ => new WavMp3ReaderAdapter(filePath)   // wav, mp3
                };
            }
            catch (Exception) when (BassEngineManager.IsAvailable)
            {
                return new BassReaderAdapter(filePath);
            }
        }
    }

    // ── WAV / MP3 ─────────────────────────────────────────────────────────────

    internal sealed class WavMp3ReaderAdapter : IUnifiedAudioReader
    {
        private readonly AudioFileReader? _reader;
        private readonly IUnifiedAudioReader? _fallback;

        public WavMp3ReaderAdapter(string filePath)
        {
            try
            {
                _reader = new AudioFileReader(filePath);
            }
            catch (Exception) when (BassEngineManager.IsAvailable)
            {
                _fallback = new BassReaderAdapter(filePath);
            }
        }

        public WaveFormat WaveFormat => _reader?.WaveFormat ?? _fallback!.WaveFormat;
        public TimeSpan TotalTime => _reader?.TotalTime ?? _fallback!.TotalTime;
        public TimeSpan CurrentTime
        {
            get => _reader?.CurrentTime ?? _fallback!.CurrentTime;
            set
            {
                if (_reader != null) _reader.CurrentTime = value;
                else if (_fallback != null) _fallback.CurrentTime = value;
            }
        }

        public IWaveProvider AsWaveProvider() => _reader != null ? _reader : _fallback!.AsWaveProvider();
        public ISampleProvider AsSampleProvider() => _reader != null ? _reader : _fallback!.AsSampleProvider();
        public int Read(byte[] buffer, int offset, int count) => _reader?.Read(buffer, offset, count) ?? _fallback!.Read(buffer, offset, count);

        public void Dispose()
        {
            _reader?.Dispose();
            _fallback?.Dispose();
        }
    }

    // ── FLAC ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// FLAC reader adapter.
    ///
    /// Ground-truth decoder: CUETools <see cref="FlakeReader"/>.
    ///   • <see cref="TotalTime"/>   – derived from <c>FlakeReader.Length</c> (actual frame count).
    ///   • <see cref="CurrentTime"/> – seeks via <c>FlakeReader.Position</c> (sample-frame accurate).
    ///   • <see cref="Read"/>        – delivers integer PCM from FlakeReader (used for trim export).
    ///   • <see cref="AsSampleProvider"/> – wraps FlakeReader to yield IEEE-float samples (waveform).
    ///
    /// Playback only: <see cref="NAudio.Flac.FlacReader"/> is kept solely for
    /// <see cref="AsWaveProvider()"/> because WASAPI requires a WaveStream.
    /// All duration/seek/sample logic uses FlakeReader to stay consistent.
    /// </summary>
    internal sealed class FlacReaderAdapter : IUnifiedAudioReader
    {
        // Playback only — provides WaveStream for WASAPI
        private readonly FlacReader _playbackReader;

        // Ground-truth decoder — owns duration, seeking, raw byte output, and float samples
        private readonly FlakeReader _flakeReader;
        private readonly AudioPCMConfig _pcm;
        private readonly AudioBuffer _decodeBuffer;
        private readonly WaveFormat _waveFormat;
        private readonly TimeSpan _totalTime;
        private readonly string _filePath;

        // Rolling byte window from the last decoded FlakeReader block
        private byte[]? _pendingBytes;
        private int _pendingOffset;
        private int _pendingEnd;

        public FlacReaderAdapter(string filePath)
        {
            _filePath = filePath;
            _playbackReader = new FlacReader(filePath);

            _flakeReader = new FlakeReader(filePath, null);
            _pcm = _flakeReader.PCM;

            // Build a WaveFormat that exactly matches the integer PCM FlakeReader outputs
            _waveFormat = new WaveFormat(_pcm.SampleRate, _pcm.BitsPerSample, _pcm.ChannelCount);

            // FlakeReader.Length is the total number of PCM frames — the authoritative count
            _totalTime = TimeSpan.FromSeconds((double)_flakeReader.Length / _pcm.SampleRate);

            _decodeBuffer = new AudioBuffer(_pcm, 4096);
        }

        public WaveFormat WaveFormat => _waveFormat;
        public TimeSpan TotalTime => _totalTime;

        public TimeSpan CurrentTime
        {
            get => TimeSpan.FromSeconds((double)_flakeReader.Position / _pcm.SampleRate);
            set
            {
                // Seek via FlakeReader.Position (sample-frame granularity, no silent failures)
                long targetFrame = (long)(value.TotalSeconds * _pcm.SampleRate);
                targetFrame = Math.Clamp(targetFrame, 0L, _flakeReader.Length);
                _flakeReader.Position = targetFrame;

                // Discard any pending decoded bytes from before the seek
                _pendingBytes = null;
                _pendingOffset = 0;
                _pendingEnd = 0;

                // Keep the playback reader loosely in sync (best-effort; only used for WASAPI)
                try { _playbackReader.CurrentTime = value; } catch { }
            }
        }

        /// <summary>WASAPI playback only. Do not use for sample data.</summary>
        public IWaveProvider AsWaveProvider() => _playbackReader;

        /// <summary>
        /// Waveform rendering or playback — IEEE float samples decoded by FlakeReader.
        /// Wraps the adapter's own <see cref="_flakeReader"/>, which has already been seeked
        /// to the desired start position via <see cref="CurrentTime"/>.
        /// </summary>
        public ISampleProvider AsSampleProvider() => new FlakeReaderSampleProvider(_pcm, _flakeReader);

        /// <summary>
        /// Raw integer PCM bytes from FlakeReader — used by trim/export.
        /// Bytes are in the same format as <see cref="WaveFormat"/> (little-endian signed PCM).
        /// </summary>
        public int Read(byte[] buffer, int offset, int count)
        {
            int bytesPerSample = (_pcm.BitsPerSample + 7) / 8;
            int bytesPerFrame = bytesPerSample * _pcm.ChannelCount;
            int targetCount = count - (count % bytesPerFrame);
            if (targetCount <= 0) return 0;

            int written = 0;

            while (written < targetCount)
            {
                // Drain any already-decoded bytes first
                if (_pendingOffset < _pendingEnd)
                {
                    int toCopy = Math.Min(targetCount - written, _pendingEnd - _pendingOffset);
                    Buffer.BlockCopy(_pendingBytes!, _pendingOffset, buffer, offset + written, toCopy);
                    _pendingOffset += toCopy;
                    written += toCopy;
                    continue;
                }

                // Decode the next block
                int framesDecoded = _flakeReader.Read(_decodeBuffer, 4096);
                if (framesDecoded == 0) break;

                _pendingBytes = _decodeBuffer.Bytes;
                _pendingOffset = 0;
                _pendingEnd = framesDecoded * bytesPerFrame;
            }

            return written;
        }

        public void Dispose()
        {
            try
            {
                _playbackReader.Dispose();
            }
            finally
            {
                _flakeReader.Dispose();
            }
        }

        // ── Float sample provider (waveform rendering) ─────────────────────

        private sealed class FlakeReaderSampleProvider : ISampleProvider, IDisposable
        {
            private readonly FlakeReader _flakeReader;
            private readonly bool _ownsReader;
            private AudioBuffer _buf = null!;
            private int _channels;
            private int _bytesPerSample;
            private float _scale;
            private byte[]? _rawBytes;
            private int _bufByteOffset;
            private int _bufByteEnd;
            private bool _disposed;

            /// <summary>
            /// Shared-reader constructor: wraps an existing <see cref="FlakeReader"/> at
            /// its current position (used for playback after a seek).
            /// </summary>
            public FlakeReaderSampleProvider(AudioPCMConfig pcm, FlakeReader sharedReader)
            {
                _flakeReader = sharedReader;
                _ownsReader = false;
                Init(pcm);
            }

            /// <summary>
            /// File-open constructor: opens an independent reader from position 0
            /// (kept for any caller that needs a standalone reader at the start of the file).
            /// </summary>
            public FlakeReaderSampleProvider(AudioPCMConfig pcm, string filePath)
            {
                // Open an independent FlakeReader so callers don't share read position
                _flakeReader = new FlakeReader(filePath, null);
                _ownsReader = true;
                Init(pcm);
            }

            private void Init(AudioPCMConfig pcm)
            {
                _channels = pcm.ChannelCount;
                _bytesPerSample = (pcm.BitsPerSample + 7) / 8;
                _scale = pcm.BitsPerSample <= 16 ? 32768f
                       : pcm.BitsPerSample <= 24 ? 8388608f
                       : 2147483648f;
                _buf = new AudioBuffer(pcm, 4096);
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(pcm.SampleRate, pcm.ChannelCount);
            }

            public WaveFormat WaveFormat { get; private set; } = null!;


            public int Read(float[] buffer, int offset, int count)
            {
                int written = 0;
                while (written < count)
                {
                    if (_bufByteOffset >= _bufByteEnd)
                    {
                        int framesRead = _flakeReader.Read(_buf, 4096);
                        if (framesRead == 0) break;
                        _rawBytes = _buf.Bytes;
                        _bufByteOffset = 0;
                        _bufByteEnd = framesRead * _channels * _bytesPerSample;
                    }

                    int samplesAvail = (_bufByteEnd - _bufByteOffset) / _bytesPerSample;
                    int toCopy = Math.Min(samplesAvail, count - written);
                    for (int i = 0; i < toCopy; i++)
                        buffer[offset + written + i] = ToFloat(_rawBytes!, _bufByteOffset + i * _bytesPerSample);
                    _bufByteOffset += toCopy * _bytesPerSample;
                    written += toCopy;
                }
                return written;
            }

            private float ToFloat(byte[] buf, int off) => _bytesPerSample switch
            {
                1 => (buf[off] - 128) / 128f,
                2 => BitConverter.ToInt16(buf, off) / _scale,
                3 => Read24(buf, off) / _scale,
                _ => BitConverter.ToInt32(buf, off) / _scale,
            };

            private static int Read24(byte[] buf, int off)
            {
                int s = buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16);
                return (s & 0x800000) != 0 ? s | unchecked((int)0xFF000000) : s;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                if (_ownsReader)
                {
                    _flakeReader.Dispose();
                }
            }
        }
    }

    // ── Ogg Vorbis ────────────────────────────────────────────────────────────

    internal sealed class VorbisReaderAdapter : IUnifiedAudioReader
    {
        private readonly VorbisWaveReader _reader;

        public VorbisReaderAdapter(string filePath) => _reader = new VorbisWaveReader(filePath);

        public WaveFormat WaveFormat => _reader.WaveFormat;
        public TimeSpan TotalTime => _reader.TotalTime;
        public TimeSpan CurrentTime { get => _reader.CurrentTime; set => _reader.CurrentTime = value; }

        public IWaveProvider AsWaveProvider() => _reader;

        public ISampleProvider AsSampleProvider()
        {
            // VorbisWaveReader outputs IEEE float (32-bit); ToSampleProvider() wraps it correctly.
            return _reader.ToSampleProvider();
        }

        public int Read(byte[] buffer, int offset, int count) => _reader.Read(buffer, offset, count);

        public void Dispose() => _reader.Dispose();
    }

    // ── Opus ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Opus reader adapter. OpusOggReadStream.SeekTo() works directly on a seekable FileStream.
    /// </summary>
    internal sealed class OpusReaderAdapter : IUnifiedAudioReader, IWaveProvider, ISampleProvider
    {
        private readonly string _filePath;
        private readonly FileStream _fileStream;
        private readonly OpusOggReadStream _readStream;
        private short[] _decodeBuf = Array.Empty<short>();
        private int _decodeBufOffset;
        private int _decodeBufCount;

        // Standard Opus output: 48 kHz, stereo, 16-bit
        private const int OpusSampleRate = 48000;
        private const int OpusChannels = 2;
        private readonly WaveFormat _waveFormat;
        private readonly TimeSpan _totalTime;
        private TimeSpan _currentTime;

        public OpusReaderAdapter(string filePath)
        {
            _filePath = filePath;
            _waveFormat = new WaveFormat(OpusSampleRate, 16, OpusChannels);

            _fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = OpusCodecFactory.CreateDecoder(OpusSampleRate, OpusChannels);
            _readStream = new OpusOggReadStream(decoder, _fileStream);
            _totalTime = _readStream.TotalTime;
        }

        public WaveFormat WaveFormat => _waveFormat;
        public TimeSpan TotalTime => _totalTime;

        public TimeSpan CurrentTime
        {
            get => _currentTime;
            set => SeekTo(value);
        }

        private void SeekTo(TimeSpan target)
        {
            // OpusOggReadStream.SeekTo() works directly on a seekable FileStream
            _readStream.SeekTo(target);
            _decodeBuf = Array.Empty<short>();
            _decodeBufOffset = 0;
            _decodeBufCount = 0;
            _currentTime = target;
        }

        public IWaveProvider AsWaveProvider() => this;
        public ISampleProvider AsSampleProvider() => this;

        // IWaveProvider / ISampleProvider share the same underlying decode
        WaveFormat IWaveProvider.WaveFormat => _waveFormat;
        WaveFormat ISampleProvider.WaveFormat => WaveFormat.CreateIeeeFloatWaveFormat(_waveFormat.SampleRate, _waveFormat.Channels);

        public int Read(byte[] buffer, int offset, int count)
        {
            int targetCount = count - (count % 2);
            if (targetCount <= 0) return 0;

            int written = 0;
            while (written < targetCount)
            {
                // Drain existing decode buffer first
                while (_decodeBufCount > 0 && written + 1 < targetCount)
                {
                    buffer[offset + written] = (byte)(_decodeBuf[_decodeBufOffset] & 0xFF);
                    buffer[offset + written + 1] = (byte)((_decodeBuf[_decodeBufOffset] >> 8) & 0xFF);
                    written += 2;
                    _decodeBufOffset++;
                    _decodeBufCount--;
                }
                if (written >= targetCount) break;

                // Decode next packet
                if (!_readStream.HasNextPacket) break;
                _decodeBuf = _readStream.DecodeNextPacket() ?? Array.Empty<short>();
                _decodeBufOffset = 0;
                _decodeBufCount = _decodeBuf.Length;
            }

            if (written > 0)
                _currentTime += TimeSpan.FromSeconds(written / 2.0 / (_waveFormat.SampleRate * _waveFormat.Channels));

            return written;
        }

        int ISampleProvider.Read(float[] buffer, int offset, int count)
        {
            int byteCount = count * 2;
            byte[] pcm = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                int got = Read(pcm, 0, byteCount);
                int samples = got / 2;
                for (int i = 0; i < samples; i++)
                {
                    short s = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
                    buffer[offset + i] = s / 32768f;
                }
                return samples;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pcm);
            }
        }

        public void Dispose()
        {
            _fileStream.Dispose();
        }
    }

    // ── AAC (.m4a) ────────────────────────────────────────────────────────────

    internal sealed class AacReaderAdapter : IUnifiedAudioReader
    {
        private readonly MediaFoundationReader? _reader;
        private readonly IUnifiedAudioReader? _fallback;

        public AacReaderAdapter(string filePath)
        {
            try
            {
                _reader = new MediaFoundationReader(filePath, new MediaFoundationReader.MediaFoundationReaderSettings { SingleReaderObject = true });
            }
            catch (Exception) when (BassEngineManager.IsAvailable)
            {
                _fallback = new BassReaderAdapter(filePath);
            }
        }

        public WaveFormat WaveFormat => _reader?.WaveFormat ?? _fallback!.WaveFormat;
        public TimeSpan TotalTime => _reader?.TotalTime ?? _fallback!.TotalTime;
        public TimeSpan CurrentTime
        {
            get => _reader?.CurrentTime ?? _fallback!.CurrentTime;
            set
            {
                if (_reader != null) _reader.CurrentTime = value;
                else if (_fallback != null) _fallback.CurrentTime = value;
            }
        }

        public IWaveProvider AsWaveProvider() => _reader != null ? _reader : _fallback!.AsWaveProvider();
        public ISampleProvider AsSampleProvider() => _reader != null ? _reader.ToSampleProvider() : _fallback!.AsSampleProvider();
        public int Read(byte[] buffer, int offset, int count) => _reader?.Read(buffer, offset, count) ?? _fallback!.Read(buffer, offset, count);

        public void Dispose()
        {
            _reader?.Dispose();
            _fallback?.Dispose();
        }
    }

    // ── BASS DECODER (Universal Fallback / Standalone) ──────────────────────────

    /// <summary>
    /// BASS-backed audio decoder for robust decoding of MP3, AAC, M4A, WAV, etc.
    /// without relying on Windows Media Foundation COM objects.
    /// </summary>
    internal sealed class BassReaderAdapter : IUnifiedAudioReader, IWaveProvider, ISampleProvider
    {
        private readonly int _streamHandle;
        private readonly WaveFormat _waveFormat;
        private readonly TimeSpan _totalTime;
        private readonly string _filePath;
        private bool _disposed;
        private readonly object _lock = new();

        public BassReaderAdapter(string filePath)
        {
            _filePath = filePath;
            BassEngineManager.EnsureNativeLibraryLoaded();
            BassEngineManager.EnsureDeviceInitialized(0);

            // Create a decode stream with 32-bit float samples
            _streamHandle = Bass.CreateStream(filePath, 0, 0, BassFlags.Decode | BassFlags.Float);
            if (_streamHandle == 0)
            {
                // Fallback to 16-bit integer PCM decode stream
                _streamHandle = Bass.CreateStream(filePath, 0, 0, BassFlags.Decode);
            }

            if (_streamHandle == 0)
            {
                var err = Bass.LastError;
                throw new InvalidOperationException($"BASS failed to open audio file '{Path.GetFileName(filePath)}': {err}");
            }

            var info = Bass.ChannelGetInfo(_streamHandle);
            bool isFloat = (info.Flags & BassFlags.Float) != 0;
            _waveFormat = isFloat
                ? WaveFormat.CreateIeeeFloatWaveFormat(info.Frequency, info.Channels)
                : new WaveFormat(info.Frequency, 16, info.Channels);

            long lengthBytes = Bass.ChannelGetLength(_streamHandle, PositionFlags.Bytes);
            double totalSecs = Bass.ChannelBytes2Seconds(_streamHandle, lengthBytes);
            _totalTime = totalSecs > 0 ? TimeSpan.FromSeconds(totalSecs) : TimeSpan.Zero;
        }

        public WaveFormat WaveFormat => _waveFormat;
        public TimeSpan TotalTime => _totalTime;

        public TimeSpan CurrentTime
        {
            get
            {
                lock (_lock)
                {
                    if (_disposed || _streamHandle == 0) return TimeSpan.Zero;
                    long posBytes = Bass.ChannelGetPosition(_streamHandle, PositionFlags.Bytes);
                    double secs = Bass.ChannelBytes2Seconds(_streamHandle, posBytes);
                    return secs > 0 ? TimeSpan.FromSeconds(secs) : TimeSpan.Zero;
                }
            }
            set
            {
                lock (_lock)
                {
                    if (_disposed || _streamHandle == 0) return;
                    long posBytes = Bass.ChannelSeconds2Bytes(_streamHandle, value.TotalSeconds);
                    Bass.ChannelSetPosition(_streamHandle, posBytes, PositionFlags.Bytes);
                }
            }
        }

        public IWaveProvider AsWaveProvider() => this;
        public ISampleProvider AsSampleProvider()
        {
            if (_waveFormat.Encoding == WaveFormatEncoding.IeeeFloat)
                return this;
            return this.ToSampleProvider();
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            lock (_lock)
            {
                if (_disposed || _streamHandle == 0) return 0;
                if (offset == 0)
                {
                    int bytesRead = Bass.ChannelGetData(_streamHandle, buffer, count);
                    return Math.Max(0, bytesRead);
                }
                else
                {
                    byte[] temp = ArrayPool<byte>.Shared.Rent(count);
                    try
                    {
                        int bytesRead = Bass.ChannelGetData(_streamHandle, temp, count);
                        if (bytesRead > 0)
                        {
                            Buffer.BlockCopy(temp, 0, buffer, offset, bytesRead);
                        }
                        return Math.Max(0, bytesRead);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(temp);
                    }
                }
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            lock (_lock)
            {
                if (_disposed || _streamHandle == 0) return 0;
                int bytesRequired = count * 4;
                if (offset == 0)
                {
                    int bytesRead = Bass.ChannelGetData(_streamHandle, buffer, bytesRequired);
                    return bytesRead > 0 ? bytesRead / 4 : 0;
                }
                else
                {
                    float[] temp = ArrayPool<float>.Shared.Rent(count);
                    try
                    {
                        int bytesRead = Bass.ChannelGetData(_streamHandle, temp, bytesRequired);
                        if (bytesRead > 0)
                        {
                            int floatsRead = bytesRead / 4;
                            Array.Copy(temp, 0, buffer, offset, floatsRead);
                            return floatsRead;
                        }
                        return 0;
                    }
                    finally
                    {
                        ArrayPool<float>.Shared.Return(temp);
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    if (_streamHandle != 0)
                    {
                        Bass.StreamFree(_streamHandle);
                    }
                }
            }
        }
    }
}
