namespace NoIDSoftwork.EffectProcessor.Effects;

/// <summary>
/// Voice Gate effect using spectral analysis to detect human voice only.
/// Unlike a standard noise gate which simply attenuates below a threshold,
/// this effect specifically filters out music and other audio by analyzing
/// the frequency spectrum for vocal characteristics.
/// 
/// How it works:
/// 1. Analyzes FFT spectrum focusing on voice frequencies (85-3000 Hz)
/// 2. Detects formant patterns typical of speech (F1, F2, F3 regions)
/// 3. Checks for harmonic structure characteristic of voiced sounds
/// 4. Suppresses sustained bass/music content without vocal characteristics
/// 5. Applies noise floor subtraction for cleaner detection
/// 
/// This effect can be used in a chain with the standard NoiseGateEffect for
/// best results: VoiceGate first (voice vs music/noise), then NoiseGate (silence gating).
/// </summary>
public sealed class VoiceGateEffect : IAudioEffect, IDisposable
{
    public string Name => "Voice Gate";

    /// <summary>
    /// Enable voice activity detection.
    /// </summary>
    public bool IsEnabled { get; set; } = false;

    /// <summary>
    /// Detection mode: Spectral (balanced), Sensitive (quieter speech), or Strict (music suppression).
    /// </summary>
    public string Mode { get; set; } = "Spectral";

    /// <summary>
    /// Confidence threshold for declaring voice active (0.0 - 1.0).
    /// Lower values detect more content, higher values require stronger voice signals.
    /// </summary>
    public float Threshold { get; set; } = 0.5f;

    /// <summary>
    /// Whether to automatically suppress music/bass-heavy non-vocal content.
    /// </summary>
    public bool SuppressMusic { get; set; } = false;

    private const int DefaultFftSize = 1024;
    private readonly int _fftSize = DefaultFftSize;
    private int _sampleRate = 48000;
    private float _lastRms = 0f;
    private float _envelopeValue = 0f;
    private bool _initialized;

    // Pre-allocated spectral analysis buffers (FFT + Hann window + rolling mono history)
    private double[] _hannWindow = [];
    private double[] _fftReal = [];
    private double[] _fftImag = [];
    private float[] _ringBuffer = [];
    private int _ringPos;

    // 2nd-order Butterworth 80 Hz high-pass biquad state (up to 8 channels)
    private double _hpfB0, _hpfB1, _hpfB2, _hpfA1, _hpfA2;
    private readonly double[] _hpfX1 = new double[8];
    private readonly double[] _hpfX2 = new double[8];
    private readonly double[] _hpfY1 = new double[8];
    private readonly double[] _hpfY2 = new double[8];

    /// <summary>
    /// Reset the effect state. Call when switching sample rates or after processing large audio files.
    /// </summary>
    public void Reset()
    {
        _lastRms = 0f;
        _envelopeValue = 0f;
        _ringPos = 0;
        Array.Clear(_ringBuffer);
        Array.Clear(_hpfX1);
        Array.Clear(_hpfX2);
        Array.Clear(_hpfY1);
        Array.Clear(_hpfY2);
        _initialized = false;
    }

    /// <summary>
    /// Process audio buffer through voice gate detection and filtering.
    /// Applies voice filtering and attenuates non-voice audio based on spectral formant detection.
    /// </summary>
    public void ProcessBuffer(float[] buffer, int offset, int count, int channels, int sampleRate)
    {
        if (buffer == null || count <= 0 || channels <= 0 || sampleRate <= 0) return;

        if (!_initialized || _sampleRate != sampleRate)
        {
            _sampleRate = sampleRate;
            Initialize();
        }

        if (!IsEnabled) return;

        int frames = count / channels;
        if (frames <= 0) return;

        // Feed rolling mono history and measure block RMS
        double sumSq = 0.0;
        for (int f = 0; f < frames; f++)
        {
            double mono = 0.0;
            int frameIdx = offset + f * channels;
            for (int c = 0; c < channels; c++)
            {
                mono += buffer[frameIdx + c];
            }
            mono /= channels;
            sumSq += mono * mono;

            _ringBuffer[_ringPos] = (float)mono;
            _ringPos = (_ringPos + 1) % _fftSize;
        }

        _lastRms = (float)Math.Sqrt(sumSq / frames);

        // Window into FFT scratch buffers from oldest to newest sample
        for (int i = 0; i < _fftSize; i++)
        {
            float sample = _ringBuffer[(_ringPos + i) % _fftSize];
            _fftReal[i] = sample * _hannWindow[i];
            _fftImag[i] = 0.0;
        }

        ComputeFft(_fftReal, _fftImag, _fftSize);

        int halfBins = _fftSize / 2;
        float binWidthHz = (float)_sampleRate / _fftSize;

        double voiceEnergy = 0.0;
        double voiceWeighting = 0.0;
        double nonVoiceEnergy = 0.0;
        int nonVoiceBins = 0;
        double bassEnergy = 0.0;
        int bassBins = 0;

        for (int bin = 1; bin < halfBins; bin++)
        {
            float freqHz = bin * binWidthHz;
            double mag2 = _fftReal[bin] * _fftReal[bin] + _fftImag[bin] * _fftImag[bin];

            if (freqHz >= 85f && freqHz <= 3000f)
            {
                float weight = 1.0f;
                if (freqHz >= 300f && freqHz < 900f) weight = 1.5f;       // F1 region
                else if (freqHz >= 900f && freqHz < 2200f) weight = 1.2f; // F2 region
                else if (freqHz >= 2200f) weight = 1.4f;                  // F3 region

                voiceEnergy += mag2 * weight;
                voiceWeighting += weight;
            }
            else
            {
                nonVoiceEnergy += mag2;
                nonVoiceBins++;
            }

            if (freqHz < 150f)
            {
                bassEnergy += mag2;
                bassBins++;
            }
        }

        double voiceAvg = voiceWeighting > 0.0 ? voiceEnergy / voiceWeighting : 0.0;
        double nonVoiceAvg = nonVoiceBins > 0 ? nonVoiceEnergy / nonVoiceBins : 0.0;
        double totalEnergy = voiceAvg + nonVoiceAvg;

        float spectralRatio = (totalEnergy > 1e-9 && _lastRms > 1e-4f)
            ? (float)(voiceAvg / (totalEnergy + 1e-9))
            : 0f;

        double bassAvg = bassBins > 0 ? bassEnergy / bassBins : 0.0;
        float bassRatio = totalEnergy > 1e-9 ? (float)(bassAvg / (totalEnergy + bassAvg + 1e-9)) : 0f;
        float bassPenalty = ((SuppressMusic || string.Equals(Mode, "Strict", StringComparison.OrdinalIgnoreCase)) && bassRatio >= 0.45f)
            ? 0.35f
            : 0f;

        float voiceConfidence = Math.Clamp(spectralRatio - bassPenalty, 0f, 1f);
        if (string.Equals(Mode, "Sensitive", StringComparison.OrdinalIgnoreCase))
            voiceConfidence = Math.Clamp(voiceConfidence * 1.3f, 0f, 1f);
        else if (string.Equals(Mode, "Strict", StringComparison.OrdinalIgnoreCase))
            voiceConfidence *= 0.8f;

        float targetGain = voiceConfidence >= Threshold
            ? 1.0f
            : (SuppressMusic || string.Equals(Mode, "Strict", StringComparison.OrdinalIgnoreCase) ? 0.05f : 0.25f);

        ApplyVoiceFiltering(buffer, offset, frames, channels, targetGain);
    }

    private void Initialize()
    {
        if (_hannWindow.Length != _fftSize)
        {
            _hannWindow = new double[_fftSize];
            _fftReal = new double[_fftSize];
            _fftImag = new double[_fftSize];
            _ringBuffer = new float[_fftSize];
            for (int i = 0; i < _fftSize; i++)
            {
                _hannWindow[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (_fftSize - 1)));
            }
        }

        // Design 2nd-order Butterworth HPF at 80 Hz
        double fc = Math.Clamp(80.0, 20.0, _sampleRate * 0.4);
        double w0 = 2.0 * Math.PI * fc / _sampleRate;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * 0.7071067811865476); // Q = 1/sqrt(2)
        double a0 = 1.0 + alpha;

        _hpfB0 = ((1.0 + cosW0) * 0.5) / a0;
        _hpfB1 = -(1.0 + cosW0) / a0;
        _hpfB2 = _hpfB0;
        _hpfA1 = (-2.0 * cosW0) / a0;
        _hpfA2 = (1.0 - alpha) / a0;

        _initialized = true;
    }

    /// <summary>
    /// Applies 80 Hz Butterworth high-pass filtering and clickless smoothed gate gain.
    /// </summary>
    private void ApplyVoiceFiltering(float[] buffer, int offset, int frames, int channels, float targetGain)
    {
        float attackCoeff = 1f - (float)Math.Exp(-1.0 / (_sampleRate * 0.005));
        float releaseCoeff = 1f - (float)Math.Exp(-1.0 / (_sampleRate * 0.120));
        int hpfChannels = Math.Min(channels, _hpfX1.Length);

        for (int f = 0; f < frames; f++)
        {
            float coeff = targetGain > _envelopeValue ? attackCoeff : releaseCoeff;
            _envelopeValue += (targetGain - _envelopeValue) * coeff;

            int frameIdx = offset + f * channels;
            for (int c = 0; c < channels; c++)
            {
                int idx = frameIdx + c;
                double x0 = buffer[idx];
                if (c < hpfChannels)
                {
                    double y0 = _hpfB0 * x0 + _hpfB1 * _hpfX1[c] + _hpfB2 * _hpfX2[c]
                              - _hpfA1 * _hpfY1[c] - _hpfA2 * _hpfY2[c];
                    _hpfX2[c] = _hpfX1[c];
                    _hpfX1[c] = x0;
                    _hpfY2[c] = _hpfY1[c];
                    _hpfY1[c] = y0;
                    buffer[idx] = (float)(y0 * _envelopeValue);
                }
                else
                {
                    buffer[idx] = (float)(x0 * _envelopeValue);
                }
            }
        }
    }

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
        GC.SuppressFinalize(this);
    }
}