using System;
using System.IO;
using System.Runtime.InteropServices;
using Serilog;

namespace OpenUtau.Core.Plushie {
    /// <summary>
    /// P/Invoke bridge to plushie_engine.dll for the shipping Worldline backend.
    /// </summary>
    public static class PlushieNative {
        public const int Ok = 0;

        const string DllName = "plushie_engine";

        static readonly object initLock = new object();
        static bool resolverInstalled;
        static bool? available;

        public static bool IsAvailable {
            get {
                EnsureResolver();
                if (available.HasValue) {
                    return available.Value;
                }
                try {
                    var v = plushie_version();
                    available = v != IntPtr.Zero;
                } catch (Exception e) {
                    Log.Warning(e, "plushie_engine.dll not available");
                    available = false;
                }
                return available.Value;
            }
        }

        public static string Version {
            get {
                if (!IsAvailable) {
                    return null;
                }
                try {
                    return Marshal.PtrToStringAnsi(plushie_version());
                } catch {
                    return null;
                }
            }
        }

        internal static void EnsureResolver() {
            if (resolverInstalled) {
                return;
            }
            lock (initLock) {
                if (resolverInstalled) {
                    return;
                }
                try {
                    NativeLibrary.SetDllImportResolver(typeof(PlushieNative).Assembly, Resolve);
                } catch (InvalidOperationException) {
                    // Resolver already set for this assembly.
                }
                resolverInstalled = true;
            }
        }

        static IntPtr Resolve(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath) {
            if (!libraryName.Equals(DllName, StringComparison.OrdinalIgnoreCase) &&
                !libraryName.Equals(DllName + ".dll", StringComparison.OrdinalIgnoreCase)) {
                return IntPtr.Zero;
            }
            foreach (var candidate in CandidatePaths()) {
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle)) {
                    Log.Information("Loaded Plushie native engine: {Path}", candidate);
                    return handle;
                }
            }
            if (NativeLibrary.TryLoad(DllName, assembly, searchPath, out var def)) {
                return def;
            }
            return IntPtr.Zero;
        }

        static string[] CandidatePaths() {
            string baseDir = AppContext.BaseDirectory;
            return new[] {
                Path.Combine(baseDir, "plushie_engine.dll"),
                Path.Combine(baseDir, "native", "plushie_engine.dll"),
                Path.Combine(baseDir, "runtimes", "win-x64", "native", "plushie_engine.dll"),
            };
        }

        // EntryPoint strings match the current plushie_engine C ABI export names.
        [DllImport(DllName, EntryPoint = "plushvoice_version", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr plushie_version();

        [DllImport(DllName, EntryPoint = "plushvoice_last_error", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr LastErrorPtr();

        [DllImport(DllName, EntryPoint = "plushvoice_xl_estimate_samples", CallingConvention = CallingConvention.Cdecl)]
        static extern int plushie_worldline_estimate_samples(int nFrames, double framePeriodMs, int sampleRate);

        [DllImport(DllName, EntryPoint = "plushvoice_xl_synthesize", CallingConvention = CallingConvention.Cdecl)]
        static extern int plushie_worldline_synthesize(
            double[] f0, int nFrames,
            double[] sp, double[] ap,
            int spBins, int fftSize,
            double framePeriodMs, int sampleRate,
            double[] gender, double[] tension, double[] breathiness, double[] voicing,
            float[] output, int outCap, ref int outLen);

        public static float[] WorldlineSynthesize(
                double[] f0,
                double[] spRowMajor,
                double[] apRowMajor,
                int spBins,
                int fftSize,
                double framePeriodMs,
                int sampleRate,
                double[] gender,
                double[] tension,
                double[] breathiness,
                double[] voicing) {
            EnsureResolver();
            if (f0 == null || f0.Length == 0) {
                return Array.Empty<float>();
            }
            if (sampleRate <= 0) {
                sampleRate = 44100;
            }
            int nFrames = f0.Length;
            int cap = plushie_worldline_estimate_samples(nFrames, framePeriodMs, sampleRate);
            if (cap <= 0) {
                throw new InvalidOperationException($"plushie_worldline_estimate_samples failed: {cap}");
            }
            cap = Math.Max(cap + fftSize, (int)(cap * 1.05) + 1);
            var output = new float[cap];
            int outLen = 0;
            int rc = plushie_worldline_synthesize(
                f0, nFrames, spRowMajor, apRowMajor,
                spBins, fftSize, framePeriodMs, sampleRate,
                gender, tension, breathiness, voicing,
                output, cap, ref outLen);
            if (rc != Ok) {
                string err = null;
                try {
                    err = Marshal.PtrToStringAnsi(LastErrorPtr());
                } catch { /* ignore */ }
                throw new InvalidOperationException(
                    $"plushie_worldline_synthesize failed: {rc} {(err ?? string.Empty)}");
            }
            if (outLen <= 0) {
                return Array.Empty<float>();
            }
            if (outLen == output.Length) {
                return output;
            }
            var trimmed = new float[outLen];
            Array.Copy(output, trimmed, outLen);
            return trimmed;
        }
    }
}
