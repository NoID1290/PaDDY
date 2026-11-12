using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using NAudio.Wave;

namespace NoIDSoftwork.AudioProcessor
{
    /// <summary>
    /// Implements EBU R128 / ITU-R BS.1770-4 integrated loudness (LUFS) measurement
    /// and peak-limited normalization for PCM audio.
    /// </summary>
    public static class LoudnessNormalizer
    {
        public const double DefaultTargetLufs = -14.0;
        public const double DefaultMaxPeakDb = -0.5;

        /// <summary>
        /// Measure integrated loudness (in LUFS) of an audio file using ITU-R BS.1770-4 specification.
        /// </summary>
        public static double MeasureIntegratedLoudness(string filePath)
        {
            if (!File.Exists(filePath))
                return -70.0;

            using IUnifiedAudioReader reader = AudioReaderFactory.Open(filePath);
            ISampleProvider sampleProvider = reader.AsSampleProvider();
            return MeasureIntegratedLoudness(sampleProvider);
        }

        /// <summary>
        /// Measure integrated loudness (in LUFS) of an ISampleProvider in streaming O(1)-memory chunks.
        /// </summary>
        public static double MeasureIntegratedLoudness(ISampleProvider sampleProvider)
            => MeasureLoudnessAndPeak(sampleProvider, out _);

        private static double MeasureLoudnessAndPeak(ISampleProvider sampleProvider, out float maxPeakLinear)
        {
            maxPeakLinear = 0f;
            WaveFormat format = sampleProvider.WaveFormat;
            int channels = format.Channels;
            int sampleRate = format.SampleRate;

            if (channels <= 0 || sampleRate <= 0)
                return -70.0;

            KWeightingFilter[] filters = new KWeightingFilter[channels];
            for (int ch = 0; ch < channels; ch++)
            {
                filters[ch] = new KWeightingFilter(sampleRate);
            }

            // EBU R128: 400ms window stepped by 100ms (four 100ms chunks per 400ms block)
            int stepSamples = Math.Max(1, sampleRate / 10);
            int windowSamples = stepSamples * 4;

            var weightedChunkSums = new List<double>();
            double currentChunkWeightedSum = 0.0;
            int currentChunkFrames = 0;
            double totalWeightedSum = 0.0;
            long totalFramesRead = 0;

            int bufLen = 4096 * channels;
            float[] readBuffer = ArrayPool<float>.Shared.Rent(bufLen);
            try
            {
                int samplesRead;
                while ((samplesRead = sampleProvider.Read(readBuffer, 0, bufLen)) > 0)
                {
                    int frames = samplesRead / channels;
                    for (int i = 0; i < frames; i++)
                    {
                        double frameWeightedEnergy = 0.0;
                        int baseIdx = i * channels;
                        for (int ch = 0; ch < channels; ch++)
                        {
                            float rawSample = readBuffer[baseIdx + ch];
                            float abs = Math.Abs(rawSample);
                            if (abs > maxPeakLinear) maxPeakLinear = abs;

                            double kSample = filters[ch].Process(rawSample);
                            frameWeightedEnergy += kSample * kSample;
                        }

                        currentChunkWeightedSum += frameWeightedEnergy;
                        totalWeightedSum += frameWeightedEnergy;
                        currentChunkFrames++;
                        totalFramesRead++;

                        if (currentChunkFrames == stepSamples)
                        {
                            weightedChunkSums.Add(currentChunkWeightedSum);
                            currentChunkWeightedSum = 0.0;
                            currentChunkFrames = 0;
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(readBuffer);
            }

            if (totalFramesRead < windowSamples)
            {
                if (totalFramesRead == 0 || totalWeightedSum <= 1e-12) return -70.0;
                double meanSq = totalWeightedSum / (totalFramesRead * (double)channels);
                return Math.Round(-0.691 + 10.0 * Math.Log10(Math.Max(1e-12, meanSq)), 2);
            }

            // Sliding 400ms (4-chunk) mean square energies in single O(numChunks) pass
            int numBlocks = weightedChunkSums.Count - 3;
            double[] blockWeightedEnergies = new double[numBlocks];
            double absSum = 0.0;
            int validAbsCount = 0;

            double rolling4 = weightedChunkSums[0] + weightedChunkSums[1] + weightedChunkSums[2] + weightedChunkSums[3];
            for (int b = 0; b < numBlocks; b++)
            {
                if (b > 0)
                {
                    rolling4 += weightedChunkSums[b + 3] - weightedChunkSums[b - 1];
                }

                double blockEnergy = rolling4 / windowSamples;
                blockWeightedEnergies[b] = blockEnergy;

                double lufs = -0.691 + 10.0 * Math.Log10(Math.Max(1e-12, blockEnergy));
                if (lufs >= -70.0)
                {
                    absSum += blockEnergy;
                    validAbsCount++;
                }
            }

            if (validAbsCount == 0)
                return -70.0;

            double zAvgAbs = absSum / validAbsCount;
            double relativeThreshold = -0.691 + 10.0 * Math.Log10(Math.Max(1e-12, zAvgAbs)) - 10.0;

            double sumFinalEnergy = 0.0;
            int validBlocksRel = 0;
            for (int b = 0; b < numBlocks; b++)
            {
                double e = blockWeightedEnergies[b];
                double lufs = -0.691 + 10.0 * Math.Log10(Math.Max(1e-12, e));
                if (lufs >= relativeThreshold)
                {
                    sumFinalEnergy += e;
                    validBlocksRel++;
                }
            }

            if (validBlocksRel == 0)
                return -70.0;

            double finalMeanSq = sumFinalEnergy / validBlocksRel;
            double integratedLufs = -0.691 + 10.0 * Math.Log10(Math.Max(1e-12, finalMeanSq));
            return Math.Round(integratedLufs, 2);
        }

        /// <summary>
        /// Normalizes a WAV file in-place or to an output path so its integrated loudness matches targetLufs.
        /// Peak limiting is applied so peak amplitude does not exceed maxPeakDb.
        /// </summary>
        public static bool NormalizeWavFile(string sourceWavPath, string outputWavPath, double targetLufs = DefaultTargetLufs, double maxPeakDb = DefaultMaxPeakDb)
        {
            if (!File.Exists(sourceWavPath))
                return false;

            string ext = Path.GetExtension(sourceWavPath).ToLowerInvariant();
            if (ext != ".wav")
                return false;

            // Pass 1: measure LUFS + peak in a single streaming read pass
            double measuredLufs;
            float maxPeakLinear;
            try
            {
                using var reader = new AudioFileReader(sourceWavPath);
                measuredLufs = MeasureLoudnessAndPeak(reader, out maxPeakLinear);
            }
            catch
            {
                try
                {
                    using var reader = new WaveFileReader(sourceWavPath);
                    measuredLufs = MeasureLoudnessAndPeak(reader.ToSampleProvider(), out maxPeakLinear);
                }
                catch
                {
                    return false;
                }
            }

            if (measuredLufs <= -69.0 || maxPeakLinear <= 1e-6f)
            {
                if (!string.Equals(sourceWavPath, outputWavPath, StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(sourceWavPath, outputWavPath, true);
                }
                return true;
            }

            double requiredGainDb = targetLufs - measuredLufs;
            float gainLinear = (float)Math.Pow(10.0, requiredGainDb / 20.0);

            float maxAllowedPeakLinear = (float)Math.Pow(10.0, maxPeakDb / 20.0);
            if (maxPeakLinear * gainLinear > maxAllowedPeakLinear)
            {
                gainLinear = maxAllowedPeakLinear / maxPeakLinear;
            }

            // Pass 2: stream gain application directly to temp WAV then move atomically
            string tempFile = Path.Combine(Path.GetDirectoryName(outputWavPath) ?? Path.GetTempPath(), $"norm_{Guid.NewGuid():N}.wav");
            try
            {
                StreamGainToTempFile(sourceWavPath, tempFile, gainLinear);
                File.Move(tempFile, outputWavPath, overwrite: true);
                return true;
            }
            catch
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                return false;
            }
        }

        private static void StreamGainToTempFile(string sourceWavPath, string tempFile, float gainLinear)
        {
            WaveStream? waveStream = null;
            try
            {
                ISampleProvider provider;
                WaveFormat outFormat;
                try
                {
                    var afr = new AudioFileReader(sourceWavPath);
                    waveStream = afr;
                    provider = afr;
                    outFormat = afr.WaveFormat;
                }
                catch
                {
                    var wfr = new WaveFileReader(sourceWavPath);
                    waveStream = wfr;
                    provider = wfr.ToSampleProvider();
                    outFormat = wfr.WaveFormat;
                }

                int chunkLen = 4096 * Math.Max(1, outFormat.Channels);
                float[] chunk = ArrayPool<float>.Shared.Rent(chunkLen);
                try
                {
                    using var writer = new WaveFileWriter(tempFile, outFormat);
                    int read;
                    while ((read = provider.Read(chunk, 0, chunkLen)) > 0)
                    {
                        for (int i = 0; i < read; i++)
                        {
                            chunk[i] = Math.Clamp(chunk[i] * gainLinear, -1.0f, 1.0f);
                        }
                        writer.WriteSamples(chunk, 0, read);
                    }
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(chunk);
                }
            }
            finally
            {
                waveStream?.Dispose();
            }
        }

        // ── K-Weighting Filter Implementation ───────────────────────────────────────

        private sealed class KWeightingFilter
        {
            // Stage 1: High shelf filter coefficients
            private double _b0, _b1, _b2, _a1, _a2;
            private double _s1_x1, _s1_x2, _s1_y1, _s1_y2;

            // Stage 2: High pass filter coefficients
            private double _hp_b0, _hp_b1, _hp_b2, _hp_a1, _hp_a2;
            private double _s2_x1, _s2_x2, _s2_y1, _s2_y2;

            public KWeightingFilter(double sampleRate)
            {
                ComputeCoefficients(sampleRate);
            }

            private void ComputeCoefficients(double fs)
            {
                // High shelf (Stage 1) - ITU-R BS.1770
                double f0 = 1681.9744509555319;
                double G = 3.999843853973347;
                double Q = 0.7071752369554193;

                double K = Math.Tan(Math.PI * f0 / fs);
                double Vh = Math.Pow(10.0, G / 20.0);
                double Vb = Math.Pow(Vh, 0.4996667741994154);

                double a0 = 1.0 + K / Q + K * K;
                _b0 = (Vh + Vb * K / Q + K * K) / a0;
                _b1 = 2.0 * (K * K - Vh) / a0;
                _b2 = (Vh - Vb * K / Q + K * K) / a0;
                _a1 = 2.0 * (K * K - 1.0) / a0;
                _a2 = (1.0 - K / Q + K * K) / a0;

                // High pass (Stage 2) - 38 Hz 2nd order Butterworth
                double f0_hp = 38.13547087602444;
                double Q_hp = 0.5003270373238773;

                double K_hp = Math.Tan(Math.PI * f0_hp / fs);
                double a0_hp = 1.0 + K_hp / Q_hp + K_hp * K_hp;
                _hp_b0 = 1.0 / a0_hp;
                _hp_b1 = -2.0 / a0_hp;
                _hp_b2 = 1.0 / a0_hp;
                _hp_a1 = 2.0 * (K_hp * K_hp - 1.0) / a0_hp;
                _hp_a2 = (1.0 - K_hp / Q_hp + K_hp * K_hp) / a0_hp;
            }

            public double Process(double sample)
            {
                // Stage 1 (High shelf)
                double y1 = _b0 * sample + _b1 * _s1_x1 + _b2 * _s1_x2 - _a1 * _s1_y1 - _a2 * _s1_y2;
                _s1_x2 = _s1_x1;
                _s1_x1 = sample;
                _s1_y2 = _s1_y1;
                _s1_y1 = y1;

                // Stage 2 (High pass)
                double y2 = _hp_b0 * y1 + _hp_b1 * _s2_x1 + _hp_b2 * _s2_x2 - _hp_a1 * _s2_y1 - _hp_a2 * _s2_y2;
                _s2_x2 = _s2_x1;
                _s2_x1 = y1;
                _s2_y2 = _s2_y1;
                _s2_y1 = y2;

                return y2;
            }
        }
    }
}
