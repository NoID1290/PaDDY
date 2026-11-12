using System;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;

namespace PaDDY.Helpers
{
    /// <summary>
    /// Detects whether an NVIDIA GPU is present on the system by querying
    /// WMI. The result is cached because GPU hardware does not change at
    /// runtime.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class GpuHelper
    {
        private static readonly object _nvidiaLock = new object();
        private static readonly object _cudaLock = new object();
        private static bool? _isNvidiaAvailable;
        private static bool? _isCudaRuntimeAvailable;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int CudaIntOutDelegate(out int value);

        /// <summary>
        /// Returns <c>true</c> when at least one NVIDIA video adapter is
        /// reported by the OS.
        /// </summary>
        public static bool IsNvidiaGpuAvailable
        {
            get
            {
                bool? cached = _isNvidiaAvailable;
                if (cached.HasValue) return cached.Value;

                lock (_nvidiaLock)
                {
                    _isNvidiaAvailable ??= DetectNvidiaGpu();
                    return _isNvidiaAvailable.Value;
                }
            }
        }

        /// <summary>
        /// Returns <c>true</c> when the Whisper CUDA native runtime is present
        /// and can be initialized by the NVIDIA driver.
        /// </summary>
        public static bool IsCudaRuntimeAvailable
        {
            get
            {
                bool? cached = _isCudaRuntimeAvailable;
                if (cached.HasValue) return cached.Value;

                lock (_cudaLock)
                {
                    _isCudaRuntimeAvailable ??= DetectCudaRuntime();
                    return _isCudaRuntimeAvailable.Value;
                }
            }
        }

        public static Task<bool> IsNvidiaGpuAvailableAsync() => Task.Run(() => IsNvidiaGpuAvailable);

        public static Task<bool> IsCudaRuntimeAvailableAsync() => Task.Run(() => IsCudaRuntimeAvailable);

        public static void InvalidateCudaCache()
        {
            lock (_cudaLock)
            {
                _isCudaRuntimeAvailable = null;
            }
        }

        private static bool DetectCudaRuntime()
        {
            if (!IsNvidiaGpuAvailable)
                return false;

            if (!Services.CudaManager.IsCudaPackInstalled() || Services.CudaManager.IsCudaRuntimeBlocked)
                return false;

            IntPtr cudartHandle = IntPtr.Zero;
            using var errorSuppression = Services.CudaManager.SuppressThreadCriticalErrorDialogs();
            try
            {
                Services.CudaManager.InitializeCudaRuntimeEnvironment();

                // Probe only cudart64_13 (matching Whisper.net's CudaHelper check) and never load/unload
                // ggml-cuda-whisper.dll on a detection probe.
                if (!NativeLibrary.TryLoad("cudart64_13", out cudartHandle))
                    return false;

                if (!NativeLibrary.TryGetExport(cudartHandle, "cudaRuntimeGetVersion", out IntPtr getVersionPtr) ||
                    !NativeLibrary.TryGetExport(cudartHandle, "cudaGetDeviceCount", out IntPtr getCountPtr))
                    return false;

                var cudaRuntimeGetVersion = Marshal.GetDelegateForFunctionPointer<CudaIntOutDelegate>(getVersionPtr);
                var cudaGetDeviceCount = Marshal.GetDelegateForFunctionPointer<CudaIntOutDelegate>(getCountPtr);

                if (cudaRuntimeGetVersion(out int runtimeVersion) != 0 || runtimeVersion / 1000 != 13)
                    return false;

                if (cudaGetDeviceCount(out int deviceCount) != 0 || deviceCount <= 0)
                    return false;

                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (cudartHandle != IntPtr.Zero)
                {
                    NativeLibrary.Free(cudartHandle);
                }
            }
        }

        private static bool DetectNvidiaGpu()
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT Name FROM Win32_VideoController");
                using var results = searcher.Get();

                foreach (ManagementBaseObject obj in results)
                {
                    using (obj)
                    {
                        string? name = obj["Name"]?.ToString();
                        if (!string.IsNullOrEmpty(name) &&
                            name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
                // WMI unavailable – assume no NVIDIA GPU.
            }

            return false;
        }
    }
}
