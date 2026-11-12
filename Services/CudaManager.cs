using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PaDDY.Helpers;
using Whisper.net.LibraryLoader;

namespace PaDDY.Services
{
    /// <summary>
    /// Manages the on-demand download, verification, extraction, and runtime registration
    /// of the NVIDIA CUDA Whisper acceleration pack (~670 MB uncompressed, ~270 MB download).
    /// </summary>
    public static class CudaManager
    {
        private const uint SEM_FAILCRITICALERRORS = 0x0001;
        private const uint SEM_NOOPENFILEERRORBOX = 0x8000;
        private const uint LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR = 0x00000100;
        private const uint LOAD_LIBRARY_SEARCH_DEFAULT_DIRS = 0x00001000;

        [DllImport("kernel32.dll", SetLastError = false)]
        private static extern uint SetErrorMode(uint uMode);

        [DllImport("kernel32.dll", SetLastError = false)]
        private static extern bool SetThreadErrorMode(uint dwNewMode, out uint lpOldMode);

        [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

        private sealed class ThreadErrorModeScope : IDisposable
        {
            private readonly bool _changed;
            private readonly uint _previousMode;

            public ThreadErrorModeScope()
            {
                _changed = SetThreadErrorMode(SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX, out _previousMode);
            }

            public void Dispose()
            {
                if (_changed)
                    SetThreadErrorMode(_previousMode, out _);
            }
        }

        /// <summary>
        /// Suppresses OS system-modal "Bad Image" dialogs process-wide so blocked or invalid optional native libraries fail via Win32 error codes.
        /// </summary>
        public static void SuppressProcessCriticalErrorDialogs()
        {
            try
            {
                uint current = SetErrorMode(0);
                SetErrorMode(current | SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX);
            }
            catch { }
        }

        /// <summary>
        /// Temporarily sets thread error mode to suppress OS critical-error modal boxes during native library probing.
        /// </summary>
        public static IDisposable SuppressThreadCriticalErrorDialogs() => new ThreadErrorModeScope();

        // ── Constants & URLs ───────────────────────────────────────────────────
        private const string CublasArchiveName = "libcublas-windows-x86_64-13.0.0.19-archive";
        private const string CudartArchiveName = "cuda_cudart-windows-x86_64-13.0.48-archive";

        private const string CublasZipUrl =
            $"https://developer.download.nvidia.com/compute/cuda/redist/libcublas/windows-x86_64/{CublasArchiveName}.zip";
        private const string CudartZipUrl =
            $"https://developer.download.nvidia.com/compute/cuda/redist/cuda_cudart/windows-x86_64/{CudartArchiveName}.zip";
        private const string WhisperCudaNupkgUrl =
            "https://www.nuget.org/api/v2/package/Whisper.net.Runtime.Cuda.Windows/1.9.1";

        private const string CublasZipSha256 =
            "c8fb12715b9639f51983315cc4b195e272128c675aa3766b13c4f470b892e6c8";
        private const string CudartZipSha256 =
            "82fb29001895810ce02e88b180cbaa90607b852a7f67a63f18f202079eaa2966";

        // ── Paths ─────────────────────────────────────────────────────────────
        public static string CudaBaseDir => Path.Combine(AppDataPaths.AppDataRoot, "cuda");
        public static string CudaWinX64Dir => Path.Combine(CudaBaseDir, "runtimes", "cuda", "win-x64");
        public static string AppBundledCudaDir => Path.Combine(AppContext.BaseDirectory, "runtimes", "cuda", "win-x64");
        private static string CudaStagingDir => Path.Combine(AppDataPaths.AppDataRoot, "cuda.staging");

        private static readonly string[] RequiredWinX64Dlls =
        {
            "whisper.dll",
            "ggml-whisper.dll",
            "ggml-base-whisper.dll",
            "ggml-cpu-whisper.dll",
            "ggml-cuda-whisper.dll",
            "cublas64_13.dll",
            "cublasLt64_13.dll"
        };

        // ── State ─────────────────────────────────────────────────────────────
        public static bool IsDownloading { get; private set; }
        public static double ActiveDownloadPercent { get; private set; } = -1;
        public static string ActiveStatusText { get; private set; } = string.Empty;
        public static bool IsCudaRuntimeBlocked { get; private set; }
        public static bool IsCudaBlockedByPolicy { get; private set; }
        public static string? CudaRuntimeFailureMessage { get; private set; }
        public static bool IsCudaUsableInSession => IsCudaPackInstalled() && !IsCudaRuntimeBlocked;

        public static event Action<double, string>? DownloadProgressUpdated;
        public static event Action<string, bool>? CudaRuntimeBlocked;

        private static readonly object _stateLock = new object();
        private static CancellationTokenSource? _activeDownloadCts;
        private static bool _dllDirectoriesConfigured;
        private static bool _cudaBackendVerified;

        /// <summary>
        /// Checks if all necessary CUDA binaries are installed and non-empty (either in AppData or bundled).
        /// </summary>
        public static bool IsCudaPackInstalled()
        {
            return HasValidCudaFiles(CudaWinX64Dir, CudaBaseDir) ||
                   HasValidCudaFiles(AppBundledCudaDir, AppContext.BaseDirectory);
        }

        private static bool HasValidCudaFiles(string winX64Dir, string baseDir)
        {
            foreach (string dll in RequiredWinX64Dlls)
            {
                if (!HasNonEmptyFile(Path.Combine(winX64Dir, dll)))
                    return false;
            }

            return HasNonEmptyFile(Path.Combine(winX64Dir, "cudart64_13.dll")) ||
                   HasNonEmptyFile(Path.Combine(baseDir, "cudart64_13.dll"));
        }

        private static bool HasNonEmptyFile(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists && info.Length > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Computes total size of the installed CUDA acceleration pack in bytes.
        /// </summary>
        public static long GetInstalledCudaSizeBytes()
        {
            if (!Directory.Exists(CudaBaseDir)) return 0;
            try
            {
                long total = 0;
                var dirInfo = new DirectoryInfo(CudaBaseDir);
                foreach (var file in dirInfo.GetFiles("*", SearchOption.AllDirectories))
                {
                    total += file.Length;
                }
                return total;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// Deletes the downloaded CUDA acceleration pack to reclaim disk space (~670 MB).
        /// </summary>
        public static bool DeleteCudaPack()
        {
            lock (_stateLock)
            {
                bool deleted = true;
                foreach (string dir in new[] { CudaBaseDir, CudaStagingDir })
                {
                    if (!Directory.Exists(dir)) continue;
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                    catch
                    {
                        deleted = false;
                    }
                }

                if (!deleted) return false;

                ResetCudaRuntimeEnvironmentLocked();
                ClearRuntimeFailureStateLocked();
                return true;
            }
        }

        private static void ClearRuntimeFailureStateLocked()
        {
            IsCudaRuntimeBlocked = false;
            IsCudaBlockedByPolicy = false;
            CudaRuntimeFailureMessage = null;
            _cudaBackendVerified = false;
        }

        private static void ResetCudaRuntimeEnvironmentLocked()
        {
            try
            {
                string expectedLibPath = Path.Combine(CudaBaseDir, "whisper.dll");
                if (string.Equals(RuntimeOptions.LibraryPath, expectedLibPath, StringComparison.OrdinalIgnoreCase))
                {
                    RuntimeOptions.LibraryPath = null;
                }
            }
            catch { }

            RemoveProcessPathDirectories(CudaWinX64Dir, CudaBaseDir);
            _dllDirectoriesConfigured = false;
        }

        /// <summary>
        /// Clears CUDA library overrides and search path entries so CPU fallback runs strictly from app binaries.
        /// </summary>
        public static void ResetCudaRuntimeEnvironment()
        {
            lock (_stateLock)
            {
                ResetCudaRuntimeEnvironmentLocked();
            }
        }

        /// <summary>
        /// Records a session-level CUDA load failure, cleans CUDA path overrides, and notifies listeners once.
        /// </summary>
        public static void MarkCudaRuntimeBlocked(string reason, bool blockedByPolicy)
        {
            bool notify = false;
            lock (_stateLock)
            {
                if (!IsCudaRuntimeBlocked)
                    notify = true;

                IsCudaRuntimeBlocked = true;
                IsCudaBlockedByPolicy |= blockedByPolicy;
                if (string.IsNullOrEmpty(CudaRuntimeFailureMessage))
                    CudaRuntimeFailureMessage = reason;
                _cudaBackendVerified = false;
                ResetCudaRuntimeEnvironmentLocked();
            }

            GpuHelper.InvalidateCudaCache();
            if (notify)
            {
                try { CudaRuntimeBlocked?.Invoke(reason, blockedByPolicy); } catch { }
            }
        }

        /// <summary>
        /// Cancels any active CUDA pack download.
        /// </summary>
        public static void CancelDownload()
        {
            lock (_stateLock)
            {
                try
                {
                    _activeDownloadCts?.Cancel();
                }
                catch { }
            }
        }

        /// <summary>
        /// Verifies that the Whisper CUDA native backend DLL can be loaded under current OS security policy
        /// without showing modal system Bad Image dialogs. On failure, cleans CUDA paths and falls back cleanly.
        /// </summary>
        public static bool TryPrepareCudaRuntime(out string? failureReason, out bool blockedByPolicy)
        {
            string? activeDir = null;
            lock (_stateLock)
            {
                if (IsCudaRuntimeBlocked)
                {
                    failureReason = CudaRuntimeFailureMessage;
                    blockedByPolicy = IsCudaBlockedByPolicy;
                    return false;
                }

                if (_cudaBackendVerified)
                {
                    InitializeCudaRuntimeEnvironment();
                    failureReason = null;
                    blockedByPolicy = false;
                    return true;
                }

                if (HasValidCudaFiles(CudaWinX64Dir, CudaBaseDir))
                    activeDir = CudaWinX64Dir;
                else if (HasValidCudaFiles(AppBundledCudaDir, AppContext.BaseDirectory))
                    activeDir = AppBundledCudaDir;
            }

            if (activeDir == null)
            {
                failureReason = "CUDA acceleration pack is not installed.";
                blockedByPolicy = false;
                return false;
            }

            InitializeCudaRuntimeEnvironment();

            string cudaDllPath = Path.Combine(activeDir, "ggml-cuda-whisper.dll");
            IntPtr handle;
            int win32Error = 0;
            using (SuppressThreadCriticalErrorDialogs())
            {
                handle = LoadLibraryExW(
                    cudaDllPath,
                    IntPtr.Zero,
                    LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
                if (handle == IntPtr.Zero)
                    win32Error = Marshal.GetLastWin32Error();
            }

            if (handle != IntPtr.Zero)
            {
                lock (_stateLock)
                {
                    _cudaBackendVerified = true;
                }
                failureReason = null;
                blockedByPolicy = false;
                return true;
            }

            // 4551 = ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION (Smart App Control / WDAC 0xC0E90002)
            // 577  = ERROR_INVALID_IMAGE_HASH, 4550 = ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION_*, 1260/1275 = policy/driver blocks
            blockedByPolicy = win32Error is 4551 or 577 or 4550 or 1260 or 1275;
            string sysMessage = win32Error != 0
                ? new Win32Exception(win32Error).Message
                : "Native CUDA backend could not be loaded.";

            failureReason = blockedByPolicy
                ? $"Windows App Control blocked {Path.GetFileName(cudaDllPath)} (Win32 {win32Error}): {sysMessage}"
                : $"Failed to load {Path.GetFileName(cudaDllPath)} (Win32 {win32Error}): {sysMessage}";

            MarkCudaRuntimeBlocked(failureReason, blockedByPolicy);
            return false;
        }

        /// <summary>
        /// Registers CUDA runtime directory with process PATH and Whisper.net runtime options
        /// without overriding process-wide default DLL search directories.
        /// </summary>
        public static void InitializeCudaRuntimeEnvironment()
        {
            lock (_stateLock)
            {
                if (_dllDirectoriesConfigured) return;

                bool hasAppDataCuda = HasValidCudaFiles(CudaWinX64Dir, CudaBaseDir);
                bool hasBundledCuda = !hasAppDataCuda && HasValidCudaFiles(AppBundledCudaDir, AppContext.BaseDirectory);
                if (!hasAppDataCuda && !hasBundledCuda)
                    return;

                if (hasAppDataCuda)
                {
                    // Whisper.net's NativeLibraryLoader uses Path.GetDirectoryName(RuntimeOptions.LibraryPath)
                    RuntimeOptions.LibraryPath = Path.Combine(CudaBaseDir, "whisper.dll");
                    PrependProcessPathDirectories(CudaWinX64Dir, CudaBaseDir);
                }
                else
                {
                    PrependProcessPathDirectories(AppBundledCudaDir);
                }

                _dllDirectoriesConfigured = true;
            }
        }

        private static void PrependProcessPathDirectories(params string[] dirsToAdd)
        {
            string currentPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process) ?? string.Empty;
            var existing = currentPath
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .ToList();

            var toPrepend = new List<string>();
            foreach (string dir in dirsToAdd)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                    continue;

                string normalized = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                bool alreadyPresent = existing.Any(p =>
                {
                    try
                    {
                        return string.Equals(
                            Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                            normalized,
                            StringComparison.OrdinalIgnoreCase);
                    }
                    catch
                    {
                        return string.Equals(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalized, StringComparison.OrdinalIgnoreCase);
                    }
                });

                if (!alreadyPresent)
                {
                    toPrepend.Add(normalized);
                }
            }

            if (toPrepend.Count > 0)
            {
                toPrepend.AddRange(existing);
                Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, toPrepend), EnvironmentVariableTarget.Process);
            }
        }

        private static void RemoveProcessPathDirectories(params string[] dirsToRemove)
        {
            string currentPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process) ?? string.Empty;
            if (string.IsNullOrEmpty(currentPath)) return;

            var removeSet = new HashSet<string>(
                dirsToRemove.Select(d => Path.GetFullPath(d).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                StringComparer.OrdinalIgnoreCase);

            var filtered = currentPath
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(p =>
                {
                    try
                    {
                        return !removeSet.Contains(Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    }
                    catch
                    {
                        return true;
                    }
                });

            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, filtered), EnvironmentVariableTarget.Process);
        }

        /// <summary>
        /// Downloads, validates, and extracts the full CUDA pack on-demand.
        /// </summary>
        public static async Task DownloadCudaPackAsync(
            IProgress<(double Percent, string StatusText)>? progress = null,
            CancellationToken ct = default)
        {
            CancellationTokenSource linkedCts;
            lock (_stateLock)
            {
                if (IsDownloading) return;
                IsDownloading = true;
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _activeDownloadCts = linkedCts;
                ActiveDownloadPercent = 0.0;
                ActiveStatusText = "Preparing CUDA download...";
            }

            ReportProgress(progress, 0.0, ActiveStatusText);

            string tempDir = Path.Combine(Path.GetTempPath(), $"paddy-cuda-temp-{Guid.NewGuid():N}");
            string stagingBaseDir = CudaStagingDir;
            string stagingWinX64Dir = Path.Combine(stagingBaseDir, "runtimes", "cuda", "win-x64");

            try
            {
                await Task.Run(async () =>
                {
                    CancellationToken token = linkedCts.Token;

                    Directory.CreateDirectory(tempDir);
                    if (Directory.Exists(stagingBaseDir))
                    {
                        Directory.Delete(stagingBaseDir, recursive: true);
                    }
                    Directory.CreateDirectory(stagingWinX64Dir);

                    using var httpClient = new HttpClient
                    {
                        Timeout = TimeSpan.FromMinutes(30)
                    };
                    httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("PaDDY-Soundboard/2.3 (+https://github.com/NoID1290/Paddy)");

                    // ── 1. Whisper.net.Runtime.Cuda.Windows (~142 MB nupkg / zip) ─────────
                    string whisperNupkgPath = Path.Combine(tempDir, "whisper_cuda.zip");
                    await DownloadFileWithProgressAsync(
                        httpClient,
                        WhisperCudaNupkgUrl,
                        whisperNupkgPath,
                        "Whisper CUDA Kernels (1/3)",
                        0.0,
                        0.25,
                        expectedSha256: null,
                        progress,
                        token).ConfigureAwait(false);

                    token.ThrowIfCancellationRequested();
                    ReportProgress(progress, 0.25, "Extracting Whisper CUDA runtime...");
                    await ExtractWhisperCudaFilesAsync(whisperNupkgPath, stagingWinX64Dir, token).ConfigureAwait(false);
                    try { File.Delete(whisperNupkgPath); } catch { }

                    // ── 2. NVIDIA CUDA Runtime - cudart (~2.9 MB zip) ──────────────────────
                    string cudartZipPath = Path.Combine(tempDir, "cudart.zip");
                    await DownloadFileWithProgressAsync(
                        httpClient,
                        CudartZipUrl,
                        cudartZipPath,
                        "NVIDIA cuDART (2/3)",
                        0.25,
                        0.30,
                        expectedSha256: CudartZipSha256,
                        progress,
                        token).ConfigureAwait(false);

                    token.ThrowIfCancellationRequested();
                    ReportProgress(progress, 0.30, "Extracting NVIDIA cuDART...");
                    await ExtractCudartFilesAsync(cudartZipPath, stagingWinX64Dir, stagingBaseDir, token).ConfigureAwait(false);
                    try { File.Delete(cudartZipPath); } catch { }

                    // ── 3. NVIDIA CUDA Linear Algebra - cuBLAS (~400 MB zip) ───────────────
                    string cublasZipPath = Path.Combine(tempDir, "cublas.zip");
                    await DownloadFileWithProgressAsync(
                        httpClient,
                        CublasZipUrl,
                        cublasZipPath,
                        "NVIDIA cuBLAS Acceleration (3/3)",
                        0.30,
                        0.92,
                        expectedSha256: CublasZipSha256,
                        progress,
                        token).ConfigureAwait(false);

                    token.ThrowIfCancellationRequested();
                    ReportProgress(progress, 0.92, "Extracting NVIDIA cuBLAS libraries (this may take a moment)...");
                    await ExtractCublasFilesAsync(cublasZipPath, stagingWinX64Dir, stagingBaseDir, progress, 0.92, 0.99, token).ConfigureAwait(false);
                    try { File.Delete(cublasZipPath); } catch { }

                    token.ThrowIfCancellationRequested();
                    if (!HasValidCudaFiles(stagingWinX64Dir, stagingBaseDir))
                    {
                        throw new InvalidDataException("Downloaded CUDA acceleration pack is incomplete or corrupted.");
                    }

                    ReportProgress(progress, 0.99, "Finalizing CUDA installation...");
                    lock (_stateLock)
                    {
                        if (Directory.Exists(CudaBaseDir))
                        {
                            Directory.Delete(CudaBaseDir, recursive: true);
                        }
                        Directory.Move(stagingBaseDir, CudaBaseDir);
                        _dllDirectoriesConfigured = false;
                        ClearRuntimeFailureStateLocked();
                    }

                    // Initialize runtime paths for newly downloaded libraries
                    InitializeCudaRuntimeEnvironment();

                    ReportProgress(progress, 1.0, "CUDA Acceleration Pack installed successfully!");
                }, linkedCts.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_stateLock)
                {
                    IsDownloading = false;
                    _activeDownloadCts = null;
                    ActiveDownloadPercent = -1;
                    ActiveStatusText = string.Empty;
                }

                linkedCts.Dispose();
                DownloadProgressUpdated?.Invoke(-1, string.Empty);

                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, recursive: true);
                    }
                }
                catch { }

                try
                {
                    if (Directory.Exists(stagingBaseDir))
                    {
                        Directory.Delete(stagingBaseDir, recursive: true);
                    }
                }
                catch { }
            }
        }

        private static void ReportProgress(IProgress<(double Percent, string StatusText)>? progress, double percent, string text)
        {
            ActiveDownloadPercent = percent;
            ActiveStatusText = text;
            progress?.Report((percent, text));
            DownloadProgressUpdated?.Invoke(percent, text);
        }

        private static async Task DownloadFileWithProgressAsync(
            HttpClient client,
            string url,
            string destinationPath,
            string label,
            double startFraction,
            double endFraction,
            string? expectedSha256,
            IProgress<(double Percent, string StatusText)>? progress,
            CancellationToken ct)
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? totalBytes = response.Content.Headers.ContentLength;
            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using (var fileStream = new FileStream(
                destinationPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 131072,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                byte[] buffer = new byte[131072]; // 128 KB buffer
                int bytesRead;
                long totalRead = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long lastReportTime = 0;
                long lastReportBytes = 0;

                while ((bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    totalRead += bytesRead;

                    if (sw.ElapsedMilliseconds - lastReportTime > 200)
                    {
                        double fileProgress = totalBytes.HasValue && totalBytes.Value > 0
                            ? (double)totalRead / totalBytes.Value
                            : 0.5;

                        double overallProgress = startFraction + (fileProgress * (endFraction - startFraction));

                        double elapsedSec = (sw.ElapsedMilliseconds - lastReportTime) / 1000.0;
                        double bytesPerSec = elapsedSec > 0 ? (totalRead - lastReportBytes) / elapsedSec : 0;
                        string speed = bytesPerSec > 1048576
                            ? $"{(bytesPerSec / 1048576.0):F1} MB/s"
                            : $"{(bytesPerSec / 1024.0):F0} KB/s";

                        string sizeInfo = totalBytes.HasValue
                            ? $"{(totalRead / 1048576.0):F1} / {(totalBytes.Value / 1048576.0):F1} MB"
                            : $"{(totalRead / 1048576.0):F1} MB";

                        string status = $"Downloading {label}... {sizeInfo} ({speed})";
                        ReportProgress(progress, overallProgress, status);

                        lastReportTime = sw.ElapsedMilliseconds;
                        lastReportBytes = totalRead;
                    }
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);
            }

            // Hash verification if required
            if (!string.IsNullOrEmpty(expectedSha256))
            {
                ReportProgress(progress, endFraction, $"Verifying {label} integrity...");
                using var fs = new FileStream(
                    destinationPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 131072,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
                string computedHash = Convert.ToHexStringLower(hash);
                if (!string.Equals(computedHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"SHA-256 mismatch for {label}. Expected {expectedSha256}, got {computedHash}");
                }
            }
        }

        private static async Task ExtractEntryToFileAsync(
            ZipArchiveEntry entry,
            string destinationPath,
            CancellationToken ct,
            Action<long>? onBytesWritten = null)
        {
            using Stream source = entry.Open();
            using var destination = new FileStream(
                destinationPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 131072,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            byte[] buffer = new byte[131072];
            int bytesRead;
            while ((bytesRead = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                onBytesWritten?.Invoke(bytesRead);
            }

            await destination.FlushAsync(ct).ConfigureAwait(false);
        }

        private static async Task ExtractWhisperCudaFilesAsync(string zipPath, string targetDir, CancellationToken ct)
        {
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                // Nupkg puts win-x64 dlls under build/win-x64/
                string fullName = entry.FullName.Replace('\\', '/');
                if (fullName.StartsWith("build/win-x64/", StringComparison.OrdinalIgnoreCase) &&
                    fullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    string fileName = Path.GetFileName(fullName);
                    string dest = Path.Combine(targetDir, fileName);
                    await ExtractEntryToFileAsync(entry, dest, ct).ConfigureAwait(false);
                }
            }
        }

        private static async Task ExtractCudartFilesAsync(string zipPath, string winX64Dir, string baseDir, CancellationToken ct)
        {
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(entry.FullName);
                if (string.Equals(name, "cudart64_13.dll", StringComparison.OrdinalIgnoreCase))
                {
                    string winX64Dest = Path.Combine(winX64Dir, name);
                    string baseDest = Path.Combine(baseDir, name);
                    await ExtractEntryToFileAsync(entry, winX64Dest, ct).ConfigureAwait(false);
                    File.Copy(winX64Dest, baseDest, overwrite: true);
                }
            }
        }

        private static async Task ExtractCublasFilesAsync(
            string zipPath,
            string winX64Dir,
            string baseDir,
            IProgress<(double Percent, string StatusText)>? progress,
            double startFraction,
            double endFraction,
            CancellationToken ct)
        {
            using var archive = ZipFile.OpenRead(zipPath);
            long totalUncompressed = archive.Entries
                .Where(e =>
                {
                    string n = Path.GetFileName(e.FullName);
                    return string.Equals(n, "cublas64_13.dll", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(n, "cublasLt64_13.dll", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(n, "LICENSE", StringComparison.OrdinalIgnoreCase);
                })
                .Sum(e => Math.Max(0L, e.Length));

            long extractedBytes = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long lastReportMs = 0;

            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(entry.FullName);
                if (string.Equals(name, "cublas64_13.dll", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "cublasLt64_13.dll", StringComparison.OrdinalIgnoreCase))
                {
                    await ExtractEntryToFileAsync(entry, Path.Combine(winX64Dir, name), ct, written =>
                    {
                        extractedBytes += written;
                        if (totalUncompressed > 0 && sw.ElapsedMilliseconds - lastReportMs > 200)
                        {
                            double frac = Math.Clamp((double)extractedBytes / totalUncompressed, 0.0, 1.0);
                            double overall = startFraction + frac * (endFraction - startFraction);
                            ReportProgress(progress, overall, $"Extracting {name}... {(int)(frac * 100)}%");
                            lastReportMs = sw.ElapsedMilliseconds;
                        }
                    }).ConfigureAwait(false);
                }
                else if (string.Equals(name, "LICENSE", StringComparison.OrdinalIgnoreCase))
                {
                    string licDest = Path.Combine(baseDir, "NVIDIA-CUDA-LICENSE.txt");
                    await ExtractEntryToFileAsync(entry, licDest, ct).ConfigureAwait(false);
                }
            }
        }
    }
}
