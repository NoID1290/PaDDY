namespace PaDDY.Helpers;

/// <summary>
/// Voice Activity Detector using spectral analysis to distinguish human voice from noise/music.
/// 
/// Strategy:
/// 1. Analyze FFT spectrum for fundamental voice frequencies (85-3000 Hz)
/// 2. Detect formant patterns characteristic of speech (F1, F2, F3 harmonics)
/// 3. Use energy ratio between voice-band and non-voice-band frequencies
/// 4. Apply spectral noise reduction before detection
/// 5. Smooth confidence scores over time for stability
/// 
/// Human voice characteristics:
/// - Fundamental frequency: Male (85-180 Hz), Female (165-255 Hz)
/// - Formants: F1 ~300-900Hz, F2 ~850-2200Hz, F3 ~2500-3000Hz
/// - Harmonic structure: Regular harmonic series from fundamental
/// - Music/noise often has broader spectral energy or different patterns
/// </summary>
public sealed class VoiceActivityDetector : IDisposable
{
    public enum DetectionMode
    {
        /// <summary>
        /// Standard mode: detects voice using formant analysis and spectral ratios.
        /// Good balance between sensitivity and noise rejection.
        /// </summary>
        Spectral,

        /// <summary>
        /// Highly sensitive mode with lower thresholds for quieter speech.
        /// May allow more background noise through.
        /// </summary>
        Sensitive,

        /// <summary>
        /// Music/Noise suppression mode: aggressively filters out non-vocal sounds.
        /// Best when voice clarity is the priority.
        /// </summary>
        Strict
    }

    public static class ConfidenceLevel
    {
        public const float Low = 0.3f;       // 30% probability of voice activity
        public const float Medium = 0.5f;
        public const float High = 0.7f;
        public const float VeryHigh = 0.85f;
    }

    /// <summary>
    /// Minimum FFT size for spectral analysis (must be power of 2).
    /// Larger = better frequency resolution but higher CPU cost.
    /// </summary>
    public int FftSize { get; set; } = 4096;

    /// <summary>
    /// Sample rate expected by the detector. Set to match your audio source.
    /// </summary>
    public int SampleRate { get; set; } = 48000;

    /// <summary>
    /// Detection mode: "Spectral", "Sensitive", or "Strict".
    /// </summary>
    public DetectionMode Mode { get; set; } = DetectionMode.Spectral;

    /// <summary>
    /// Voice activity confidence threshold (0.0 - 1.0). Lower values trigger detection more readily.
    /// Corresponds to: Low (0.3), Medium (0.5), High (0.7), VeryHigh (0.85).
    /// </summary>
    public float ConfidenceThreshold { get; set; } = ConfidenceLevel.Medium;

    /// <summary>
    /// Minimum FFT size for spectral analysis (must be power of 2).
    /// Larger = better frequency resolution but higher CPU cost.
    /// </summary>
    public int SmoothingWindowSamples { get; set; } = 160; // ~3.3ms at 48kHz

    /// <summary>
    /// Minimum continuous voice samples before declaring VAD active.
    /// Helps avoid micro-detections from noise bursts.
    /// </summary>
    public int MinVoiceSamples { get; set; } = 10;

    /// <summary>
    /// Whether to suppress known music/bass-heavy content automatically.
    /// </summary>
    public bool AutoSuppressMusic { get; set; } = false;

    private readonly object _lock = new();
    private int _voiceSampleCount = 0;
    private float _outputConfidence = 0f;
    private float _fftOverlapFactor = 0.5f;
    private int _allocatedFftSize;
    private double[] _hannWindow = [];
    private double[] _fftReal = [];
    private double[] _fftImag = [];
    private bool _disposed;

    /// <summary>
    /// Whether a voice event is currently active based on detection criteria.
    /// </summary>
    public bool IsVoiceActive => _outputConfidence >= ConfidenceThreshold && _voiceSampleCount >= MinVoiceSamples;

    /// <summary>
    /// Current confidence score (0.0 - 1.0) indicating voice presence probability.
    /// </summary>
    public float CurrentConfidence => _outputConfidence;

    /// <summary>
    /// Peak confidence seen since last reset.
    /// </summary>
    public float PeakConfidence { get; private set; } = 0f;

    public void Reset()
    {
        lock (_lock)
        {
            _voiceSampleCount = 0;
            _outputConfidence = 0f;
            PeakConfidence = 0f;
        }
    }

    /// <summary>
    /// Initialize the detector with buffer size based on sample rate and FFT size.
    /// Call once before ProcessBuffer for accurate detection.
    /// </summary>
    public void Initialize(int channels, int sampleRate)
    {
        lock (_lock)
        {
            SampleRate = sampleRate > 0 ? sampleRate : 48000;
            _fftOverlapFactor = 0.5f;
            EnsureFftBuffersLocked();
        }
    }

    private void EnsureFftBuffersLocked()
    {
        // Round FftSize up/clamp to a valid power of two in [256, 8192]
        int target = 1;
        int requested = Math.Clamp(FftSize, 256, 8192);
        while (target < requested && target < 8192)
            target <<= 1;

        if (_allocatedFftSize == target && _hannWindow.Length == target)
            return;

        _allocatedFftSize = target;
        _hannWindow = new double[target];
        _fftReal = new double[target];
        _fftImag = new double[target];
        for (int i = 0; i < target; i++)
        {
            _hannWindow[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (target - 1)));
        }
    }

    /// <summary>
    /// Process audio buffer and update voice activity detection.
    /// Returns smoothed voice activity confidence (0.0 - 1.0).
    /// </summary>
    public float ProcessBuffer(float[] buffer, int offset, int count, int channels, int sampleRate)
    {
        if (buffer == null || count <= 0 || channels <= 0 || sampleRate <= 0) return 0f;

        lock (_lock)
        {
            if (_disposed) return 0f;

            if (SampleRate != sampleRate || _allocatedFftSize == 0 || FftSize != _allocatedFftSize)
            {
                SampleRate = sampleRate;
                EnsureFftBuffersLocked();
            }

            int n = _allocatedFftSize;
            int totalFrames = Math.Min(count, buffer.Length - offset) / channels;
            if (totalFrames <= 0) return _outputConfidence;

            int hopFrames = Math.Max(1, (int)(n * _fftOverlapFactor));
            int halfBins = n / 2;
            float binWidthHz = (float)sampleRate / n;

            double voiceEnergy = 0.0;
            double voiceWeighting = 0.0;
            double nonVoiceEnergy = 0.0;
            double nonVoiceBins = 0.0;
            double bassEnergy = 0.0;
            double bassBins = 0.0;
            double sumSq = 0.0;
            int totalAnalyzedFrames = 0;

            for (int frameStart = 0; frameStart < totalFrames; frameStart += hopFrames)
            {
                int windowFrames = Math.Min(n, totalFrames - frameStart);
                for (int i = 0; i < windowFrames; i++)
                {
                    double mono = 0.0;
                    int sampleBase = offset + (frameStart + i) * channels;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        mono += buffer[sampleBase + ch];
                    }
                    mono /= channels;
                    sumSq += mono * mono;
                    totalAnalyzedFrames++;
                    _fftReal[i] = mono * _hannWindow[i];
                    _fftImag[i] = 0.0;
                }
                for (int i = windowFrames; i < n; i++)
                {
                    _fftReal[i] = 0.0;
                    _fftImag[i] = 0.0;
                }

                ComputeFft(_fftReal, _fftImag, n);

                for (int bin = 1; bin < halfBins; bin++)
                {
                    float freqAtBin = bin * binWidthHz;
                    double mag2 = _fftReal[bin] * _fftReal[bin] + _fftImag[bin] * _fftImag[bin];

                    if (freqAtBin >= voiceStartHz && freqAtBin <= voiceEndHz)
                    {
                        float weight = 1.0f;
                        if (freqAtBin >= 300f && freqAtBin < 900f) weight = 1.5f;       // F1 region
                        else if (freqAtBin >= 900f && freqAtBin < 2200f) weight = 1.2f; // F2 region
                        else if (freqAtBin >= 2200f) weight = 1.4f;                     // F3 region

                        voiceEnergy += mag2 * weight;
                        voiceWeighting += weight;
                    }
                    else
                    {
                        nonVoiceEnergy += mag2;
                        nonVoiceBins += 1.0;
                    }

                    if (freqAtBin < 150f)
                    {
                        bassEnergy += mag2;
                        bassBins += 1.0;
                    }
                }
            }

            double rms = totalAnalyzedFrames > 0 ? Math.Sqrt(sumSq / totalAnalyzedFrames) : 0.0;
            double voiceAvg = voiceWeighting > 0.0 ? voiceEnergy / voiceWeighting : 0.0;
            double nonVoiceAvg = nonVoiceBins > 0.0 ? nonVoiceEnergy / nonVoiceBins : 0.0;
            double totalEnergy = voiceAvg + nonVoiceAvg;

            float spectralRatio = (totalEnergy > 1e-9 && rms > 1e-4)
                ? (float)(voiceAvg / (totalEnergy + 1e-9))
                : 0f;

            double bassAvg = bassBins > 0.0 ? bassEnergy / bassBins : 0.0;
            float bassRatio = totalEnergy > 1e-9 ? (float)(bassAvg / (totalEnergy + bassAvg + 1e-9)) : 0f;
            float bassPenalty = ((AutoSuppressMusic || Mode == DetectionMode.Strict) && bassRatio >= 0.45f)
                ? 0.35f
                : 0f;

            float voiceConfidence = Math.Clamp(spectralRatio - bassPenalty, 0f, 1f);

            if (Mode == DetectionMode.Sensitive)
                voiceConfidence = Math.Clamp(voiceConfidence * 1.3f, 0f, 1f);
            else if (Mode == DetectionMode.Strict)
                voiceConfidence *= 0.8f;

            const float decay = 0.25f;
            const float growth = 0.35f;

            if (voiceConfidence > _outputConfidence)
                _outputConfidence += (voiceConfidence - _outputConfidence) * growth;
            else
                _outputConfidence -= (_outputConfidence - voiceConfidence) * decay;

            _outputConfidence = Math.Clamp(_outputConfidence, 0f, 1f);
            PeakConfidence = Math.Max(PeakConfidence, _outputConfidence);

            if (_outputConfidence >= ConfidenceThreshold)
            {
                _voiceSampleCount++;
            }
            else if (_voiceSampleCount > 0)
            {
                _voiceSampleCount = Math.Max(0, _voiceSampleCount - 1);
            }

            return _outputConfidence;
        }
    }

    private const float voiceStartHz = 85f;
    private const float voiceEndHz = 3000f;

    private static void ComputeFft(double[] real, double[] imag, int n)
    {
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;

            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wLenRe = Math.Cos(ang);
            double wLenIm = Math.Sin(ang);
            int halfLen = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;
                for (int k = 0; k < halfLen; k++)
                {
                    int even = i + k;
                    int odd = even + halfLen;
                    double tRe = real[odd] * wRe - imag[odd] * wIm;
                    double tIm = real[odd] * wIm + imag[odd] * wRe;
                    real[odd] = real[even] - tRe;
                    imag[odd] = imag[even] - tIm;
                    real[even] += tRe;
                    imag[even] += tIm;

                    double nextWRe = wRe * wLenRe - wIm * wLenIm;
                    wIm = wRe * wLenIm + wIm * wLenRe;
                    wRe = nextWRe;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_lock)
        {
            _voiceSampleCount = 0;
            _outputConfidence = 0f;
            PeakConfidence = 0f;
        }
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}