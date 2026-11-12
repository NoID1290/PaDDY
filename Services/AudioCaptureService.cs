using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NoIDSoftwork.AudioProcessor;
using NoIDSoftwork.EffectProcessor;
using PaDDY.Helpers;
using PaDDY.Models;

namespace PaDDY.Services
{
    public enum CaptureSourceMode
    {
        Microphone = 0,
        OutputLoopback = 1,
        AppLoopback = 2
    }

    public enum AudioRecordingMode
    {
        AutoVAD = 0,
        KeyBuffer = 1
    }

    /// <summary>
    /// Core voice-activity detection and recording engine.
    /// Uses a ring pre-buffer so the first syllables are never clipped.
    /// Supports AutoVAD (silence-based auto-clip) and KeyBuffer (save on demand) modes.
    /// </summary>
    public sealed class AudioCaptureService : IDisposable
    {
        // â”€â”€ Events â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        public event Action<RecordingEntry>? RecordingCompleted;
        /// <summary>Fired with (left, right) normalised 0-100 values. Mono sources fire identical L/R.</summary>
        public event Action<double, double>? RmsLevelChanged;
        public event Action<bool>? RecordingStateChanged; // true = started, false = stopped
        public event Action<string>? CodecCompatibilityWarning;

        // â”€â”€ Configuration properties â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        /// <summary>RMS threshold 0-100. Voice above this is recorded (AutoVAD mode).</summary>
        public double Sensitivity { get; set; } = 30.0;

        /// <summary>How long (ms) silence must persist before closing a clip (AutoVAD mode).</summary>
        public double SilenceTimeoutMs { get; set; } = 700.0;

        /// <summary>Voice-detection algorithm: 0 = RMS threshold (classic), 1 = adaptive VAD.</summary>
        public int DetectionAlgorithm { get; set; } = 0;

        public string SaveFolder { get; set; } = RecordingStore.InternalTempRecDir;

        /// <summary>Mic recording: sample rate in Hz (e.g., 16000, 44100, 48000).</summary>
        public int RecordSampleRate { get; set; } = 16000;

        /// <summary>Mic recording: bits per sample (16 or 32). 32 = IEEE float.</summary>
        public int RecordBitDepth { get; set; } = 16;

        /// <summary>Mic recording: number of channels (1=mono, 2=stereo).</summary>
        public int RecordChannels { get; set; } = 1;

        /// <summary>Output codec: "wav", "mp3", "aac", "opus", or "ogg".</summary>
        public string RecordCodec { get; set; } = "wav";

        /// <summary>Duration of the past-audio ring buffer in milliseconds.</summary>
        public int PastBufferDurationMs { get; set; } = 10000;

        /// <summary>AutoVAD or KeyBuffer.</summary>
        public AudioRecordingMode RecordingMode { get; set; } = AudioRecordingMode.AutoVAD;

        /// <summary>Input gain multiplier 0.0–1.0. Applied to captured samples before metering and recording.</summary>
        public float InputGain { get; set; } = 0.8f;

        private int _clipSeq;

        /// <summary>
        /// Optional effect chain applied to each captured buffer after gain but before recording.
        /// Set to null to bypass all effects.
        /// </summary>
        public IEffectChain? CaptureEffectChain
        {
            get => _captureEffectChain;
            set => _captureEffectChain = value;
        }
        private volatile IEffectChain? _captureEffectChain;

        /// <summary>Current active capture format, if monitoring is running.</summary>
        public WaveFormat? CurrentCaptureFormat => _captureFormat;

        // â”€â”€ Internal state â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private IWaveIn? _captureIn;
        private WaveFormat? _captureFormat;
        private IStreamingRecorder _recorder = new WaveFileRecorder();
        private bool _isRecording;
        private DateTime _lastVoiceTime;

        // Adaptive VAD: rolling noise-floor estimate in dBFS.
        private double _noiseFloorDb = -60.0;

        // Ring pre-buffer
        private readonly struct PreBufferChunk
        {
            public readonly byte[] Buffer;
            public readonly int Length;

            public PreBufferChunk(byte[] buffer, int length)
            {
                Buffer = buffer;
                Length = length;
            }
        }

        private readonly Queue<PreBufferChunk> _preBuffer = new();
        private int _preBufferBytes;
        private int _preBufferCapacity;

        private void ClearPreBuffer()
        {
            while (_preBuffer.Count > 0)
            {
                var chunk = _preBuffer.Dequeue();
                System.Buffers.ArrayPool<byte>.Shared.Return(chunk.Buffer);
            }
            _preBufferBytes = 0;
        }

        // KeyBuffer trigger flag (set from any thread, consumed on audio thread)
        private volatile bool _captureBufferNow;
        private volatile bool _suppressDataAvailable;
        private bool _recorderFaulted;

        private bool _disposed;

        // â”€â”€ Input device enumeration â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        public static List<(int Index, string Name)> GetInputDevices()
        {
            var devices = new List<(int, string)>();
            for (int i = 0; i < WaveInEvent.DeviceCount; i++)
            {
                var caps = WaveInEvent.GetCapabilities(i);
                devices.Add((i, caps.ProductName));
            }
            return devices;
        }

        public static List<(string Id, string Name)> GetLoopbackDevices()
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            var list = new List<(string Id, string Name)>(devices.Count);
            foreach (var d in devices)
            {
                using (d)
                    list.Add((d.ID, d.FriendlyName));
            }
            return list;
        }

        // â”€â”€ Start / Stop â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        public void Start(int deviceIndex)
        {
            Start(deviceIndex, CaptureSourceMode.Microphone, null);
        }

        /// <summary>Process ID to capture when using AppLoopback mode.</summary>
        public uint AppLoopbackProcessId { get; set; }

        public void Start(int microphoneDeviceIndex, CaptureSourceMode sourceMode, string? loopbackDeviceId)
        {
            _suppressDataAvailable = true;
            if (_captureIn != null)
            {
                var prev = _captureIn;
                _captureIn = null;
                prev.DataAvailable -= OnDataAvailable;
                prev.RecordingStopped -= OnRecordingStopped;
                try { prev.StopRecording(); } catch { }
                try { prev.Dispose(); } catch { }
            }

            _suppressDataAvailable = false;

            WaveFormat micFormat = RecordBitDepth == 32
                ? WaveFormat.CreateIeeeFloatWaveFormat(RecordSampleRate, RecordChannels)
                : new WaveFormat(RecordSampleRate, RecordBitDepth, RecordChannels);

            IWaveIn capture = sourceMode switch
            {
                CaptureSourceMode.OutputLoopback => CreateLoopbackCapture(loopbackDeviceId),
                CaptureSourceMode.AppLoopback => new ProcessLoopbackCapture(
                    AppLoopbackProcessId, true, RecordSampleRate, RecordChannels),
                _ => new WaveInEvent
                {
                    DeviceNumber = microphoneDeviceIndex,
                    WaveFormat = micFormat,
                    BufferMilliseconds = 50
                }
            };

            _captureIn = capture;
            _captureFormat = capture.WaveFormat;
            _preBufferCapacity = (_captureFormat.AverageBytesPerSecond * PastBufferDurationMs) / 1000;
            ClearPreBuffer();
            _isRecording = false;
            _captureBufferNow = false;

            _captureIn.DataAvailable += OnDataAvailable;
            _captureIn.RecordingStopped += OnRecordingStopped;
            try
            {
                _captureIn.StartRecording();
            }
            catch
            {
                _captureIn.DataAvailable -= OnDataAvailable;
                _captureIn.RecordingStopped -= OnRecordingStopped;
                _captureIn = null;
                try { capture.Dispose(); } catch { }
                throw;
            }
        }

        public void Stop()
        {
            _suppressDataAvailable = true;
            _captureIn?.StopRecording();
        }

        /// <summary>
        /// In KeyBuffer mode: saves the current ring buffer contents as a new clip immediately.
        /// Safe to call from any thread.
        /// </summary>
        public void TriggerBufferCapture()
        {
            _captureBufferNow = true;
        }

        // â”€â”€ Audio processing â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (_suppressDataAvailable) return;
            if (e.BytesRecorded == 0) return;

            // Apply input gain to the buffer before any processing
            ApplyGain(e.Buffer, e.BytesRecorded, _captureFormat, InputGain);

            // Apply capture effect chain (Noise Gate, Echo, EQ, etc.) if configured
            if (CaptureEffectChain != null)
                ApplyCaptureEffects(e.Buffer, e.BytesRecorded, _captureFormat, CaptureEffectChain);

            (double L, double R) = ComputeNormalisedLevels(e.Buffer, e.BytesRecorded, _captureFormat);
            RmsLevelChanged?.Invoke(L, R);

            if (RecordingMode == AudioRecordingMode.KeyBuffer)
            {
                // Only maintain ring buffer and fire when triggered
                var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(e.BytesRecorded);
                Buffer.BlockCopy(e.Buffer, 0, rented, 0, e.BytesRecorded);
                _preBuffer.Enqueue(new PreBufferChunk(rented, e.BytesRecorded));
                _preBufferBytes += e.BytesRecorded;

                while (_preBufferBytes > _preBufferCapacity && _preBuffer.Count > 0)
                {
                    var removed = _preBuffer.Dequeue();
                    _preBufferBytes -= removed.Length;
                    System.Buffers.ArrayPool<byte>.Shared.Return(removed.Buffer);
                }

                if (_captureBufferNow)
                {
                    _captureBufferNow = false;
                    if (StartClip())
                        FinaliseClip();
                }
                return;
            }

            // ── AutoVAD mode ──
            // Convert the linear sensitivity (0-100) to a dB threshold that
            // matches the dB-scaled meter.  Slider 0 → -60 dB, 100 → 0 dB.
            double dbThreshold = (Sensitivity / 100.0) * 60.0 - 60.0;
            double dbL = (L <= 0) ? -100.0 : 20.0 * Math.Log10(L / 100.0);
            bool hasVoice;

            if (DetectionAlgorithm == 1)
            {
                // Adaptive VAD: trigger when the level rises a margin above the
                // continuously-estimated background noise floor. The Sensitivity
                // slider controls that margin (higher = harder to trigger).
                double margin = 6.0 + (Sensitivity / 100.0) * 18.0; // 6..24 dB
                hasVoice = dbL > _noiseFloorDb + margin;

                if (!hasVoice)
                {
                    // Track the noise floor: rise slowly, fall a bit faster so the
                    // estimate follows a quietening room without chasing speech.
                    double coeff = dbL > _noiseFloorDb ? 0.0008 : 0.05;
                    _noiseFloorDb += (dbL - _noiseFloorDb) * coeff;
                    if (_noiseFloorDb < -80.0) _noiseFloorDb = -80.0;
                    if (_noiseFloorDb > -20.0) _noiseFloorDb = -20.0;
                }
            }
            else
            {
                hasVoice = dbL > dbThreshold;
            }

            if (hasVoice)
            {
                if (!_isRecording)
                {
                    if (!StartClip())
                        return;
                }

                _lastVoiceTime = DateTime.UtcNow;
                if (!TryAppendSamples(e.Buffer, e.BytesRecorded))
                    return;
            }
            else
            {
                if (_isRecording)
                {
                    if (!TryAppendSamples(e.Buffer, e.BytesRecorded))
                        return;

                    double silentMs = (DateTime.UtcNow - _lastVoiceTime).TotalMilliseconds;
                    if (silentMs >= SilenceTimeoutMs)
                        FinaliseClip();
                }
                else
                {
                    var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(e.BytesRecorded);
                    Buffer.BlockCopy(e.Buffer, 0, rented, 0, e.BytesRecorded);
                    _preBuffer.Enqueue(new PreBufferChunk(rented, e.BytesRecorded));
                    _preBufferBytes += e.BytesRecorded;

                    while (_preBufferBytes > _preBufferCapacity && _preBuffer.Count > 0)
                    {
                        var removed = _preBuffer.Dequeue();
                        _preBufferBytes -= removed.Length;
                        System.Buffers.ArrayPool<byte>.Shared.Return(removed.Buffer);
                    }
                }
            }
        }

        private bool StartClip()
        {
            try
            {
                _isRecording = true;
                _recorderFaulted = false;
                _lastVoiceTime = DateTime.UtcNow;

                var format = _captureFormat ?? new WaveFormat(16000, 16, 1);
                string requestedCodec = (RecordCodec ?? "wav").ToLowerInvariant();
                string codecToUse = requestedCodec;

                if (!IsCodecCompatibleWithFormat(requestedCodec, format, out string incompatibilityReason))
                {
                    codecToUse = "wav";
                    CodecCompatibilityWarning?.Invoke(
                        $"{requestedCodec.ToUpperInvariant()} is not compatible with current input format ({format.SampleRate} Hz, {format.Channels} channel(s)). {incompatibilityReason} Falling back to WAV.");
                }

                if (codecToUse != "wav" && format.Channels > 2)
                {
                    codecToUse = "wav";
                    CodecCompatibilityWarning?.Invoke(
                        $"{requestedCodec.ToUpperInvariant()} is not compatible with current input format ({format.SampleRate} Hz, {format.Channels} channel(s)). Multichannel input is currently supported only with WAV. Falling back to WAV.");
                }

                int seq = System.Threading.Interlocked.Increment(ref _clipSeq);
                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                string folder = Path.IsPathRooted(SaveFolder)
                    ? SaveFolder
                    : Path.Combine(AppDataPaths.AppDataRoot, SaveFolder);
                Directory.CreateDirectory(folder);
                string ext = StreamingRecorderFactory.ExtensionFor(codecToUse);
                string filePath = Path.Combine(folder, $"Recording_{timestamp}_{seq}.{ext}");

                try { _recorder.Dispose(); } catch { }
                _recorder = StreamingRecorderFactory.Create(codecToUse);
                _recorder.BeginRecording(filePath, format);

                // Reset effect state at the start of each clip so fade/envelope begins fresh
                CaptureEffectChain?.Reset();

                bool appendSuccess = true;
                while (_preBuffer.Count > 0)
                {
                    var chunk = _preBuffer.Dequeue();
                    if (appendSuccess)
                    {
                        if (!TryAppendSamples(chunk.Buffer, chunk.Length))
                            appendSuccess = false;
                    }
                    System.Buffers.ArrayPool<byte>.Shared.Return(chunk.Buffer);
                }

                _preBufferBytes = 0;
                if (!appendSuccess) return false;

                RecordingStateChanged?.Invoke(true);
                return true;
            }
            catch (Exception ex)
            {
                _isRecording = false;
                _recorderFaulted = true;
                CodecCompatibilityWarning?.Invoke($"Failed to start recorder ({RecordCodec.ToUpperInvariant()}): {ex.Message}");
                try { _recorder.Dispose(); } catch { }
                return false;
            }
        }

        private bool TryAppendSamples(byte[] buffer, int count)
        {
            if (_recorderFaulted) return false;

            try
            {
                _recorder.AppendSamples(buffer, 0, count);
                return true;
            }
            catch (Exception ex)
            {
                _recorderFaulted = true;
                _isRecording = false;
                CodecCompatibilityWarning?.Invoke($"Recorder write failed ({RecordCodec.ToUpperInvariant()}): {ex.Message}");
                try { _recorder.Dispose(); } catch { }
                RecordingStateChanged?.Invoke(false);
                return false;
            }
        }

        private static bool IsCodecCompatibleWithFormat(string codec, WaveFormat format, out string reason)
        {
            reason = string.Empty;

            if (codec == "mp3")
            {
                int[] validRates = { 8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000 };

                if (format.Channels > 2)
                {
                    reason = "MP3 supports only mono or stereo input.";
                    return false;
                }

                if (!validRates.Contains(format.SampleRate))
                {
                    reason = "MP3 requires one of these sample rates: 8k, 11.025k, 12k, 16k, 22.05k, 24k, 32k, 44.1k, 48k.";
                    return false;
                }

                return true;
            }

            if (codec == "opus")
            {
                int[] validRates = { 8000, 12000, 16000, 24000, 48000 };

                if (format.Channels > 2)
                {
                    reason = "Opus supports only mono or stereo input.";
                    return false;
                }

                if (!validRates.Contains(format.SampleRate))
                {
                    reason = "Opus requires one of these sample rates: 8k, 12k, 16k, 24k, 48k.";
                    return false;
                }

                return true;
            }

            if (codec == "ogg")
            {
                int[] validRates = { 8000, 11025, 16000, 22050, 32000, 44100, 48000 };

                if (!validRates.Contains(format.SampleRate))
                {
                    reason = "OGG/Vorbis requires one of these sample rates: 8k, 11.025k, 16k, 22.05k, 32k, 44.1k, 48k.";
                    return false;
                }

                return true;
            }

            if (codec == "aac")
            {
                int[] validRates = { 44100, 48000 };

                try
                {
                    var mediaTypes = NAudio.Wave.MediaFoundationEncoder.GetOutputMediaTypes(NAudio.MediaFoundation.AudioSubtypes.MFAudioFormat_AAC);
                    if (mediaTypes == null || mediaTypes.Length == 0)
                    {
                        reason = "Windows Media Foundation AAC encoder is not available on this system.";
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    reason = $"AAC encoder initialization failed: {ex.Message}";
                    return false;
                }

                if (format.Channels > 2)
                {
                    reason = "AAC supports only mono or stereo input.";
                    return false;
                }

                if (!validRates.Contains(format.SampleRate))
                {
                    reason = "AAC requires a sample rate of 44.1k or 48k.";
                    return false;
                }

                return true;
            }

            return true;
        }

        private void FinaliseClip()
        {
            _isRecording = false;
            string? path = _recorder.CurrentFilePath;
            TimeSpan duration = TimeSpan.Zero;

            try
            {
                if (!_recorderFaulted)
                    duration = _recorder.Finish();
                else
                    _recorder.Dispose();
            }
            catch (Exception ex)
            {
                _recorderFaulted = true;
                CodecCompatibilityWarning?.Invoke($"Recorder finalize failed ({RecordCodec.ToUpperInvariant()}): {ex.Message}");
                try { _recorder.Dispose(); } catch { }
            }

            RecordingStateChanged?.Invoke(false);

            if (path != null && File.Exists(path) && duration.TotalMilliseconds > 200)
            {
                string extCodec = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
                if (string.IsNullOrEmpty(extCodec)) extCodec = "wav";

                RecordingCompleted?.Invoke(new RecordingEntry
                {
                    FilePath = path,
                    Codec = extCodec,
                    Duration = duration
                });
            }
            else if (path != null && File.Exists(path))
            {
                try { File.Delete(path); } catch { }
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            if (!ReferenceEquals(sender, _captureIn))
            {
                try { (sender as IDisposable)?.Dispose(); } catch { }
                return;
            }

            if (_isRecording)
                FinaliseClip();

            _captureIn?.Dispose();
            _captureIn = null;
            _captureFormat = null;
        }

        // â”€â”€ RMS computation â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        /// <summary>
        /// Applies a gain multiplier to all samples in the buffer in-place.
        /// </summary>
        private static void ApplyGain(byte[] buffer, int count, WaveFormat? format, float gain)
        {
            if (format == null || gain == 1.0f) return;

            bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32;
            int bytesPerSample = format.BitsPerSample / 8;

            if (isFloat && bytesPerSample == 4)
            {
                Span<float> samples = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, count));
                for (int i = 0; i < samples.Length; i++)
                    samples[i] *= gain;
            }
            else
            {
                if (bytesPerSample == 2)
                {
                    // PCM 16-bit
                    Span<short> samples = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, count));
                    for (int i = 0; i < samples.Length; i++)
                        samples[i] = (short)Math.Clamp((int)(samples[i] * gain), short.MinValue, short.MaxValue);
                }
                else if (bytesPerSample == 3)
                {
                    // PCM 24-bit
                    for (int i = 0; i <= count - 3; i += 3)
                    {
                        int sample = ReadPcm24(buffer, i);
                        int scaled = (int)(sample * gain);
                        scaled = Math.Clamp(scaled, -8388608, 8388607);
                        WritePcm24(buffer, i, scaled);
                    }
                }
                else if (bytesPerSample == 4)
                {
                    // PCM 32-bit integer
                    Span<int> samples = MemoryMarshal.Cast<byte, int>(buffer.AsSpan(0, count));
                    for (int i = 0; i < samples.Length; i++)
                    {
                        long scaled = (long)(samples[i] * gain);
                        samples[i] = (int)Math.Clamp(scaled, int.MinValue, int.MaxValue);
                    }
                }
            }
        }

        /// <summary>
        /// Converts the raw PCM buffer to float[], runs it through the effect chain,
        /// then converts back. Supports IEEE-float-32 and PCM 16-bit buffers.
        /// Other formats are passed through unmodified.
        /// </summary>
        private static void ApplyCaptureEffects(byte[] buffer, int count, WaveFormat? format, IEffectChain chain)
        {
            if (format == null || count <= 0) return;

            int channels = format.Channels;
            int bitsPerSample = format.BitsPerSample;
            bool isFloat32 = format.Encoding == WaveFormatEncoding.IeeeFloat && bitsPerSample == 32;
            bool isPcm16 = format.Encoding == WaveFormatEncoding.Pcm && bitsPerSample == 16;

            if (!isFloat32 && !isPcm16) return;

            int bytesPerSample = bitsPerSample / 8;
            int sampleCount = count / bytesPerSample;
            float[] floatBuf = System.Buffers.ArrayPool<float>.Shared.Rent(sampleCount);
            try
            {
                // Decode to float[]
                if (isFloat32)
                    MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, count)).CopyTo(floatBuf);
                else // PCM 16-bit
                {
                    Span<short> src = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, count));
                    for (int i = 0; i < sampleCount; i++) floatBuf[i] = src[i] / 32768.0f;
                }

                chain.ProcessBuffer(floatBuf, 0, sampleCount, channels, format.SampleRate);

                // Encode back
                if (isFloat32)
                    floatBuf.AsSpan(0, sampleCount).CopyTo(MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, count)));
                else // PCM 16-bit
                {
                    Span<short> dst = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, count));
                    for (int i = 0; i < sampleCount; i++)
                        dst[i] = (short)Math.Clamp((int)(floatBuf[i] * 32768.0f), short.MinValue, short.MaxValue);
                }
            }
            finally { System.Buffers.ArrayPool<float>.Shared.Return(floatBuf); }
        }

        /// <summary>
        /// Returns normalised (L, R) levels 0-100.
        /// Mono: L == R. Stereo/multi-channel: uses channels 0/1 as front-left/front-right.
        /// </summary>
        private static (double L, double R) ComputeNormalisedLevels(byte[] buffer, int count, WaveFormat? format)
        {
            if (count <= 0 || format == null) return (0, 0);

            int channels = format.Channels;
            bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32;
            int bytesPerSample = format.BitsPerSample / 8;
            if (bytesPerSample <= 0) return (0, 0);

            double rmsL, rmsR;

            if (isFloat && bytesPerSample == 4)
            {
                int sampleCount = count / 4;
                if (sampleCount == 0) return (0, 0);

                // Zero-copy cast: no per-sample method call overhead
                ReadOnlySpan<float> floatSamples = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, count));

                if (channels >= 2)
                {
                    // Stereo or multi-channel: track front-left/front-right channels.
                    double sumL = 0, sumR = 0;
                    int samplesL = 0, samplesR = 0;
                    for (int si = 0; si < floatSamples.Length; si++)
                    {
                        float s = floatSamples[si];
                        int channelIndex = si % channels;
                        if (channelIndex == 0) { sumL += s * s; samplesL++; }
                        else if (channelIndex == 1) { sumR += s * s; samplesR++; }
                    }
                    rmsL = samplesL > 0 ? Math.Sqrt(sumL / samplesL) : 0;
                    rmsR = samplesR > 0 ? Math.Sqrt(sumR / samplesR) : 0;
                }
                else
                {
                    // Mono source
                    double sum = 0;
                    for (int si = 0; si < floatSamples.Length; si++)
                    {
                        float s = floatSamples[si];
                        sum += s * s;
                    }
                    rmsL = floatSamples.Length > 0 ? Math.Sqrt(sum / floatSamples.Length) : 0;
                    rmsR = rmsL;
                }
            }
            else if (bytesPerSample == 2)
            {
                // PCM 16-bit optimized span branch: zero-copy cast, no per-sample method calls
                ReadOnlySpan<short> samples16 = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, count));
                if (channels >= 2)
                {
                    double sumL = 0, sumR = 0;
                    int samplesL = 0, samplesR = 0;
                    for (int si = 0; si < samples16.Length; si++)
                    {
                        double normalized = samples16[si] / 32768.0;
                        double sq = normalized * normalized;
                        int channelIndex = si % channels;
                        if (channelIndex == 0) { sumL += sq; samplesL++; }
                        else if (channelIndex == 1) { sumR += sq; samplesR++; }
                    }
                    rmsL = samplesL > 0 ? Math.Sqrt(sumL / samplesL) : 0;
                    rmsR = samplesR > 0 ? Math.Sqrt(sumR / samplesR) : 0;
                }
                else
                {
                    double sum = 0;
                    for (int si = 0; si < samples16.Length; si++)
                    {
                        double normalized = samples16[si] / 32768.0;
                        sum += normalized * normalized;
                    }
                    rmsL = samples16.Length > 0 ? Math.Sqrt(sum / samples16.Length) : 0;
                    rmsR = rmsL;
                }
            }
            else
            {
                // PCM 24/32-bit integer fallback
                if (channels >= 2)
                {
                    double sumL = 0, sumR = 0;
                    int samplesL = 0, samplesR = 0;
                    int sampleIndex = 0;
                    for (int i = 0; i <= count - bytesPerSample; i += bytesPerSample)
                    {
                        double normalized = ReadIntPcmSampleAsDouble(buffer, i, bytesPerSample);
                        double sq = normalized * normalized;
                        int channelIndex = sampleIndex % channels;
                        if (channelIndex == 0) { sumL += sq; samplesL++; }
                        else if (channelIndex == 1) { sumR += sq; samplesR++; }
                        sampleIndex++;
                    }
                    double rawL = samplesL > 0 ? Math.Sqrt(sumL / samplesL) : 0;
                    double rawR = samplesR > 0 ? Math.Sqrt(sumR / samplesR) : 0;
                    rmsL = rawL;
                    rmsR = rawR;
                }
                else
                {
                    // Mono source
                    double sum = 0;
                    int samples = 0;
                    for (int i = 0; i <= count - bytesPerSample; i += bytesPerSample)
                    {
                        double normalized = ReadIntPcmSampleAsDouble(buffer, i, bytesPerSample);
                        sum += normalized * normalized;
                        samples++;
                    }
                    double raw = samples > 0 ? Math.Sqrt(sum / samples) : 0;
                    rmsL = raw;
                    rmsR = raw;
                }
            }

            double normL = Math.Min(100.0, rmsL * 500.0);
            double normR = Math.Min(100.0, rmsR * 500.0);
            return (normL, normR);
        }

        private static int ReadPcm24(byte[] buffer, int byteOffset)
        {
            int sample = buffer[byteOffset] | (buffer[byteOffset + 1] << 8) | (buffer[byteOffset + 2] << 16);
            if ((sample & 0x800000) != 0)
                sample |= unchecked((int)0xFF000000);
            return sample;
        }

        private static void WritePcm24(byte[] buffer, int byteOffset, int sample)
        {
            buffer[byteOffset] = (byte)(sample & 0xFF);
            buffer[byteOffset + 1] = (byte)((sample >> 8) & 0xFF);
            buffer[byteOffset + 2] = (byte)((sample >> 16) & 0xFF);
        }

        private static double ReadIntPcmSampleAsDouble(byte[] buffer, int byteOffset, int bytesPerSample)
        {
            return bytesPerSample switch
            {
                2 => BitConverter.ToInt16(buffer, byteOffset) / 32768.0,
                3 => ReadPcm24(buffer, byteOffset) / 8388608.0,
                4 => BitConverter.ToInt32(buffer, byteOffset) / 2147483648.0,
                _ => 0.0
            };
        }

        private static WasapiLoopbackCapture CreateLoopbackCapture(string? loopbackDeviceId)
        {
            using var enumerator = new MMDeviceEnumerator();

            MMDevice? device = null;
            if (!string.IsNullOrWhiteSpace(loopbackDeviceId))
            {
                try { device = enumerator.GetDevice(loopbackDeviceId); }
                catch { device = null; }
            }

            device ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return new WasapiLoopbackCapture(device);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            ClearPreBuffer();
            _recorder.Dispose();
        }
    }
}
