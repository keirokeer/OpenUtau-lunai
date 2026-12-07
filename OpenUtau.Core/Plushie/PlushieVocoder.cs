using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Plushie {
    /// <summary>
    /// Resolves and caches NSF/HiFi-GAN vocoders for Plushie NSF backends.
    /// Default: pc-nsf (matched to Worldline mel.onnx). Optional: lunai_nsf_hifigan_v1, etc.
    /// </summary>
    static class PlushieVocoder {
        public const string LunaiNsfId = "lunai_nsf_hifigan_v1";

        static readonly ConcurrentDictionary<string, DsVocoder> cache =
            new ConcurrentDictionary<string, DsVocoder>(StringComparer.OrdinalIgnoreCase);
        static readonly object loadLock = new object();

        public static DsVocoder Get(PlushieSinger singer, string vocoderOverride = null) {
            string path = ResolvePath(singer, vocoderOverride)
                ?? throw new FileNotFoundException(
                    "Plushie NSF vocoder not found. Install " +
                    (string.IsNullOrWhiteSpace(vocoderOverride) ? HifiVocoder.PackageId : vocoderOverride) +
                    " under Dependencies, or place it next to the singer / Lunai Pack.");
            return cache.GetOrAdd(path, Load);
        }

        static DsVocoder Load(string path) {
            lock (loadLock) {
                using var dmlScope = Onnx.EnterDmlScope();
                Log.Information("Plushie loading NSF vocoder from {Path}", path);
                return new DsVocoder(path);
            }
        }

        public static string ResolvePath(PlushieSinger singer, string vocoderOverride = null) {
            string name = vocoderOverride;
            if (string.IsNullOrWhiteSpace(name)) {
                name = singer?.Bank?.Vocoder;
            }
            if (string.IsNullOrWhiteSpace(name)) {
                name = HifiVocoder.PackageId;
            }

            foreach (var dir in CandidateDirs(singer?.Location, name)) {
                if (HasVocoderYaml(dir) && CanLoadModel(dir)) {
                    return dir;
                }
            }

            // Known absolute fallbacks for Lunai custom NSF (pack + Dependencies).
            if (IsLunaiNsf(name)) {
                foreach (var dir in LunaiFallbackDirs()) {
                    if (HasVocoderYaml(dir) && CanLoadModel(dir)) {
                        Log.Information("Plushie NSF: using Lunai vocoder at {Path}", dir);
                        return dir;
                    }
                }
            }

            // Last resort: matched pc-nsf (only when caller did not force another package).
            if (string.IsNullOrWhiteSpace(vocoderOverride)
                && !string.Equals(name, HifiVocoder.PackageId, StringComparison.OrdinalIgnoreCase)) {
                string pc = Path.Combine(PathManager.Inst.DependencyPath, HifiVocoder.PackageId);
                if (HasVocoderYaml(pc) && CanLoadModel(pc)) {
                    Log.Information(
                        "Plushie NSF: {Requested} missing, using matched vocoder {Id}",
                        name, HifiVocoder.PackageId);
                    return pc;
                }
            }

            return null;
        }

        static bool IsLunaiNsf(string name) =>
            !string.IsNullOrEmpty(name)
            && (name.Equals(LunaiNsfId, StringComparison.OrdinalIgnoreCase)
                || name.IndexOf("lunai_nsf", StringComparison.OrdinalIgnoreCase) >= 0);

        static IEnumerable<string> LunaiFallbackDirs() {
            yield return Path.Combine(PathManager.Inst.DependencyPath, LunaiNsfId);
            // Pack layout used by DiffSinger Lunai banks (relative model paths).
            yield return @"G:\Docs\OpenUtau\Singers\268\Lunai Pack v268 Beta10\lunai_nsf_hifigan_v1";
            string singers = PathManager.Inst.SingersPath;
            if (!string.IsNullOrEmpty(singers)) {
                yield return Path.Combine(singers, "268", "Lunai Pack v268 Beta10", LunaiNsfId);
            }
            string extra = PathManager.Inst.AdditionalSingersPath;
            if (!string.IsNullOrEmpty(extra)) {
                yield return Path.Combine(extra, "268", "Lunai Pack v268 Beta10", LunaiNsfId);
            }
        }

        static IEnumerable<string> CandidateDirs(string singerLocation, string name) {
            if (!string.IsNullOrEmpty(singerLocation)) {
                yield return Path.Combine(singerLocation, "dsvocoder");
                yield return Path.Combine(singerLocation, "vocoder");
                yield return Path.Combine(singerLocation, name);
                yield return Path.GetFullPath(Path.Combine(singerLocation, name));
            }
            if (Path.IsPathRooted(name)) {
                yield return name;
            }
            yield return Path.Combine(PathManager.Inst.DependencyPath, name);
        }

        static bool HasVocoderYaml(string dir) =>
            !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "vocoder.yaml"));

        /// <summary>
        /// True only when DsVocoder can open config.model via Path.Combine(dir, model).
        /// Pack yaml with ../../… paths is for singer/dsvocoder layouts — skip those here;
        /// Dependencies/lunai_nsf_hifigan_v1 uses a same-folder onnx and loads cleanly.
        /// </summary>
        static bool CanLoadModel(string dir) {
            try {
                var cfg = Yaml.DefaultDeserializer.Deserialize<DsVocoderConfig>(
                    File.ReadAllText(Path.Combine(dir, "vocoder.yaml")));
                if (string.IsNullOrWhiteSpace(cfg?.model)) {
                    return false;
                }
                return File.Exists(Path.GetFullPath(Path.Combine(dir, cfg.model)));
            } catch {
                return false;
            }
        }
    }
}
