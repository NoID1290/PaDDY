using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NoIDSoftwork.AudioProcessor;
using PaDDY.Helpers;
using Whisper.net;
using Whisper.net.Ggml;
using Whisper.net.LibraryLoader;

namespace PaDDY.Services
{
    /// <summary>
    /// Offline speech-to-text using Whisper.net. Decodes a recorded clip to
    /// 16 kHz mono and transcribes it. The ggml model is downloaded once on
    /// first use and cached under the app data folder.
    /// </summary>
    public sealed class SpeechRecognitionService : IDisposable
    {
        private static readonly SemaphoreSlim _downloadGate = new(1, 1);
        private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "a", "an", "and", "or", "but", "in", "on", "at", "to", "for", "with",
            "of", "by", "from", "up", "about", "into", "over", "after", "is", "are", "was",
            "were", "be", "been", "being", "have", "has", "had", "do", "does", "did", "i",
            "you", "he", "she", "it", "we", "they", "this", "that", "these", "those"
        };
        private static readonly char[] TagSeparators = { ' ', ',', '.', '!', '?', ';', ':', '-', '_', '"', '\'', '\r', '\n' };

        private readonly SemaphoreSlim _gate = new(1, 1);
        private WhisperFactory? _factory;
        private string? _loadedModelKey;
        private bool _loadedUseCuda;
        private bool _loadedRequestedUseCuda;
        private bool _disposed;

        private static GgmlType MapModel(string? model) => (model ?? "tiny").Trim().ToLowerInvariant() switch
        {
            "tiny" => GgmlType.Tiny,
            "base" => GgmlType.Base,
            "small" => GgmlType.Small,
            "medium" => GgmlType.Medium,
            "large" => GgmlType.LargeV3,
            _ => GgmlType.Tiny,
        };

        private static string ModelFileName(GgmlType type) => $"ggml-{type.ToString().ToLowerInvariant()}.bin";

        private static string ModelsFolder
        {
            get
            {
                string dir = Path.Combine(AppDataPaths.AppDataRoot, "models");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static bool IsModelDownloaded(string? model)
        {
            GgmlType type = MapModel(model);
            string fileName = ModelFileName(type);
            string bundledPath = Path.Combine(AppContext.BaseDirectory, "models", fileName);
            string appDataPath = Path.Combine(ModelsFolder, fileName);
            return File.Exists(bundledPath) || File.Exists(appDataPath);
        }

        public static string GetExpectedModelSizeString(string? model)
        {
            GgmlType type = MapModel(model);
            return type switch
            {
                GgmlType.Tiny => "75 MB",
                GgmlType.Base => "142 MB",
                GgmlType.Small => "466 MB",
                GgmlType.Medium => "1.5 GB",
                GgmlType.LargeV3 => "2.9 GB",
                _ => "Unknown"
            };
        }

        public static string GetModelSizeString(string? model)
        {
            GgmlType type = MapModel(model);
            string fileName = ModelFileName(type);
            string bundledPath = Path.Combine(AppContext.BaseDirectory, "models", fileName);
            string appDataPath = Path.Combine(ModelsFolder, fileName);

            string? path = File.Exists(appDataPath) ? appDataPath : (File.Exists(bundledPath) ? bundledPath : null);
            if (path != null)
            {
                long bytes = new FileInfo(path).Length;
                if (bytes >= 1048576 * 1024L) // >= 1 GB
                    return $"{(bytes / (1048576.0 * 1024.0)):F2} GB";
                return $"{(bytes / 1048576.0):F0} MB";
            }
            return string.Empty;
        }

        public static bool DeleteModel(string? model)
        {
            GgmlType type = MapModel(model);
            string fileName = ModelFileName(type);
            string appDataPath = Path.Combine(ModelsFolder, fileName);

            // We only delete from appDataPath, we cannot delete bundled models
            if (File.Exists(appDataPath))
            {
                try
                {
                    File.Delete(appDataPath);
                    return true;
                }
                catch { }
            }
            return false;
        }

        public static string? ActiveDownloadingModel { get; private set; }
        public static double ActiveDownloadPercent { get; private set; } = -1;
        public static string ActiveDownloadStatusText { get; private set; } = string.Empty;
        public static event Action<string, double, string>? DownloadProgressUpdated;

        public static async Task DownloadModelAsync(string? model, IProgress<(double Percent, string StatusText)>? progress, CancellationToken ct = default)
        {
            await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
            GgmlType type = MapModel(model);
            string fileName = ModelFileName(type);
            string appDataPath = Path.Combine(ModelsFolder, fileName);
            string tmp = appDataPath + ".part";

            try
            {
                if (File.Exists(appDataPath))
                    return;

                Directory.CreateDirectory(ModelsFolder);

                ActiveDownloadingModel = model;
                ActiveDownloadPercent = -1;
                ActiveDownloadStatusText = $"Downloading {model} model...";
                DownloadProgressUpdated?.Invoke(model ?? string.Empty, ActiveDownloadPercent, ActiveDownloadStatusText);

                string urlType = type switch
                {
                    GgmlType.Tiny => "tiny",
                    GgmlType.Small => "small",
                    GgmlType.Medium => "medium",
                    GgmlType.LargeV3 => "large-v3",
                    _ => "base"
                };
                string url = $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-{urlType}.bin";

                using var httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
                using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                long? totalBytes = response.Content.Headers.ContentLength;
                await using var modelStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                await using (var fileWriter = File.Create(tmp))
                {
                    byte[] buffer = new byte[81920];
                    int read;
                    long totalRead = 0;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    long lastReportTime = 0;
                    long lastReportBytes = 0;

                    while ((read = await modelStream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        await fileWriter.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                        totalRead += read;

                        if (sw.ElapsedMilliseconds - lastReportTime > 250)
                        {
                            double percent = totalBytes.HasValue ? (double)totalRead / totalBytes.Value : -1;

                            double elapsedSec = (sw.ElapsedMilliseconds - lastReportTime) / 1000.0;
                            double bytesPerSec = elapsedSec > 0 ? (totalRead - lastReportBytes) / elapsedSec : 0;

                            string speed = bytesPerSec > 1048576
                                ? $"{(bytesPerSec / 1048576):F1} MB/s"
                                : $"{(bytesPerSec / 1024):F1} KB/s";

                            string dataInfo = totalBytes.HasValue
                                ? $"{(totalRead / 1048576.0):F1} / {(totalBytes.Value / 1048576.0):F1} MB"
                                : $"{(totalRead / 1048576.0):F1} MB";

                            string statusMsg = $"Downloading {model} model... {dataInfo} ({speed})";
                            ActiveDownloadPercent = percent;
                            ActiveDownloadStatusText = statusMsg;

                            progress?.Report((percent, statusMsg));
                            DownloadProgressUpdated?.Invoke(model ?? string.Empty, percent, statusMsg);

                            lastReportTime = sw.ElapsedMilliseconds;
                            lastReportBytes = totalRead;
                        }
                    }
                }
                File.Move(tmp, appDataPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
            finally
            {
                ActiveDownloadingModel = null;
                ActiveDownloadPercent = -1;
                ActiveDownloadStatusText = string.Empty;
                DownloadProgressUpdated?.Invoke(model ?? string.Empty, -1, string.Empty);
                _downloadGate.Release();
            }
        }

        /// <summary>
        /// Transcribes the given audio file. Returns the recognised text, or an
        /// empty string if nothing was recognised. Never throws.
        /// </summary>
        public async Task<string> TranscribeAsync(string audioFilePath, string? model, string? language, bool useCuda = false, CancellationToken ct = default)
        {
            try
            {
                float[] samples = DecodeToMono16k(audioFilePath);
                if (samples.Length < 16000 / 4) // less than ~0.25s of audio
                    return string.Empty;

                var factory = await GetFactoryAsync(model, useCuda, ct).ConfigureAwait(false);
                if (factory == null) return string.Empty;

                string lang = string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim();

                using var processor = factory.CreateBuilder()
                    .WithLanguage(lang)
                    .Build();

                var sb = new StringBuilder();
                await foreach (var segment in processor.ProcessAsync(samples, ct).ConfigureAwait(false))
                {
                    sb.Append(segment.Text);
                }

                return CleanTranscript(sb.ToString());
            }
            catch
            {
                return string.Empty;
            }
        }

        private static readonly System.Text.RegularExpressions.Regex NonSpeechTokenRegex =
            new(@"\[.*?\]|\(.*?\)|<.*?>|\*.*?\*|【.*?】|《.*?》|[♪♫♬♩🎵🎶]|(?i)\b(blank[_\s]audio|xbox[_\-\s]sound)\b", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// Cleans Whisper transcription output by removing non-speech annotations
        /// such as [BLANK_AUDIO], [MUSIC], [XBOX-SOUND], [LAUGHTER], (applause), etc.
        /// Returns empty string if no actual speech/words remain.
        /// </summary>
        public static string CleanTranscript(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            // Remove bracketed tokens, music symbols, sound effect annotations
            string cleaned = NonSpeechTokenRegex.Replace(text, " ");

            // Normalize whitespace
            cleaned = string.Join(" ", cleaned.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();

            // Check if there are any actual alphanumeric/letter characters (supports all unicode languages)
            bool hasWordChars = false;
            foreach (char c in cleaned)
            {
                if (char.IsLetterOrDigit(c))
                {
                    hasWordChars = true;
                    break;
                }
            }

            if (!hasWordChars)
                return string.Empty;

            return cleaned;
        }

        /// <summary>
        /// Extracts key search tags from a speech transcript.
        /// </summary>
        public static string ExtractTags(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            var words = text.Split(TagSeparators, StringSplitOptions.RemoveEmptyEntries);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var tags = new List<string>(Math.Min(words.Length, 32));

            foreach (var w in words)
            {
                string clean = w.Trim().ToLowerInvariant();
                if (clean.Length >= 2 && !StopWords.Contains(clean) && seen.Add(clean))
                {
                    tags.Add(clean);
                }
            }

            return string.Join(", ", tags);
        }

        public async Task PreloadModelAsync(string? model, bool useCuda, CancellationToken ct = default)
        {
            await GetFactoryAsync(model, useCuda, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The native Whisper runtime is loaded once per process; switching
        /// between CPU and CUDA afterwards has no effect until restart.
        /// </summary>
        public static bool RequiresRestartForCudaChange(bool useCuda)
        {
            RuntimeLibrary? loaded = RuntimeOptions.LoadedLibrary;
            if (loaded == null) return false;
            return useCuda != (loaded == RuntimeLibrary.Cuda);
        }

        private async Task<WhisperFactory?> GetFactoryAsync(string? model, bool useCuda, CancellationToken ct)
        {
            GgmlType type = MapModel(model);
            string key = type.ToString();

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                bool shouldUseCuda = useCuda && CudaManager.IsCudaUsableInSession;
                if (_factory != null &&
                    _loadedModelKey == key &&
                    (_loadedUseCuda == shouldUseCuda ||
                     (_loadedRequestedUseCuda == useCuda && !_loadedUseCuda && CudaManager.IsCudaRuntimeBlocked)))
                    return _factory;

                string fileName = ModelFileName(type);
                string bundledPath = Path.Combine(AppContext.BaseDirectory, "models", fileName);
                string appDataPath = Path.Combine(ModelsFolder, fileName);
                string? finalModelPath = null;

                if (File.Exists(bundledPath))
                {
                    finalModelPath = bundledPath;
                }
                else if (File.Exists(appDataPath))
                {
                    finalModelPath = appDataPath;
                }
                else
                {
                    Directory.CreateDirectory(ModelsFolder);
                    using var modelStream = await WhisperGgmlDownloader.Default
                        .GetGgmlModelAsync(type, cancellationToken: ct).ConfigureAwait(false);
                    string tmp = appDataPath + ".part";
                    try
                    {
                        await using (var fileWriter = File.Create(tmp))
                            await modelStream.CopyToAsync(fileWriter, ct).ConfigureAwait(false);
                        File.Move(tmp, appDataPath, overwrite: true);
                    }
                    catch
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                        throw;
                    }
                    finalModelPath = appDataPath;
                }

                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();

                    _factory?.Dispose();
                    _factory = null;

                    using var errorSuppression = CudaManager.SuppressThreadCriticalErrorDialogs();
                    bool actualUseCuda = false;

                    if (shouldUseCuda && CudaManager.TryPrepareCudaRuntime(out _, out _))
                    {
                        try
                        {
                            RuntimeOptions.RuntimeLibraryOrder = new List<RuntimeLibrary>
                            {
                                RuntimeLibrary.Cuda
                            };
                            var cudaOptions = new WhisperFactoryOptions { UseGpu = true };
                            var cudaFactory = WhisperFactory.FromPath(finalModelPath, cudaOptions);

                            if (RuntimeOptions.LoadedLibrary == RuntimeLibrary.Cuda)
                            {
                                _factory = cudaFactory;
                                actualUseCuda = true;
                            }
                            else
                            {
                                cudaFactory.Dispose();
                                CudaManager.MarkCudaRuntimeBlocked(
                                    $"Whisper loaded '{RuntimeOptions.LoadedLibrary}' instead of CUDA — falling back to CPU.",
                                    blockedByPolicy: false);
                            }
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine(
                                $"Whisper: CUDA initialization failed ({ex.Message}) — falling back to CPU.");
                            CudaManager.MarkCudaRuntimeBlocked(
                                $"Whisper CUDA initialization failed: {ex.Message}",
                                blockedByPolicy: false);
                        }
                    }

                    if (_factory == null)
                    {
                        // Ensure no stale CUDA RuntimeOptions.LibraryPath or PATH entry triggers ggml-cuda-whisper.dll during CPU init
                        CudaManager.ResetCudaRuntimeEnvironment();
                        RuntimeOptions.RuntimeLibraryOrder = new List<RuntimeLibrary>
                        {
                            RuntimeLibrary.Cpu
                        };
                        _factory = WhisperFactory.FromPath(finalModelPath, new WhisperFactoryOptions { UseGpu = false });
                        actualUseCuda = false;
                    }

                    _loadedModelKey = key;
                    _loadedUseCuda = actualUseCuda;
                    _loadedRequestedUseCuda = useCuda;

                    if (useCuda && !actualUseCuda)
                    {
                        System.Diagnostics.Debug.WriteLine("Whisper: Running on CPU fallback.");
                    }
                }, ct).ConfigureAwait(false);

                return _factory;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Decodes any supported audio file to a 16 kHz mono float buffer.
        /// </summary>
        private static float[] DecodeToMono16k(string audioFilePath)
        {
            using IUnifiedAudioReader reader = AudioReaderFactory.Open(audioFilePath);
            ISampleProvider source = reader.AsSampleProvider();

            // Resample to 16 kHz while preserving channel count, then downmix.
            ISampleProvider resampled = source.WaveFormat.SampleRate == 16000
                ? source
                : new WdlResamplingSampleProvider(source, 16000);

            int channels = resampled.WaveFormat.Channels;
            int estimatedSamples = (int)Math.Clamp(reader.TotalTime.TotalSeconds * 16000.0 + 1024, 16000 * 2, 16000 * 600);
            var mono = new List<float>(estimatedSamples);
            int bufSize = 16000 * channels;
            var buffer = ArrayPool<float>.Shared.Rent(bufSize);
            try
            {
                int read;
                while ((read = resampled.Read(buffer, 0, bufSize)) > 0)
                {
                    if (channels == 1)
                    {
                        for (int i = 0; i < read; i++)
                            mono.Add(buffer[i]);
                    }
                    else
                    {
                        for (int i = 0; i + channels <= read; i += channels)
                        {
                            float sum = 0f;
                            for (int c = 0; c < channels; c++)
                                sum += buffer[i + c];
                            mono.Add(sum / channels);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(buffer);
            }

            return mono.ToArray();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _factory?.Dispose();
            _factory = null;
            _gate.Dispose();
        }
    }
}
