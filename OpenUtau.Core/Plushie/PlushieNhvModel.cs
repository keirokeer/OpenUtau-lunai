using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using Microsoft.ML.OnnxRuntime;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Plushie {
    /// <summary>
    /// NHVSing V3.3 ONNX pack for Plushie (mel+F0+UV → waveform).
    /// </summary>
    static class PlushieNhvModel {
        public const string IdV33 = "v3_3x";

        public sealed class Pack {
            public string Id { get; init; }
            public string DisplayName { get; init; }
            public string OnnxFileName { get; init; }
            public int HopSize { get; init; } = 512;
            public int SampleRate { get; init; } = 44100;
            public int MelBins { get; init; } = 128;
        }

        public static readonly Pack V33 = new Pack {
            Id = IdV33,
            DisplayName = "NHVSing V3.3",
            OnnxFileName = "nhv_v3_3x.onnx",
        };

        static readonly ConcurrentDictionary<string, InferenceSession> sessions =
            new ConcurrentDictionary<string, InferenceSession>(StringComparer.OrdinalIgnoreCase);
        static readonly object loadLock = new object();

        public static Pack ResolvePack(string id) {
            if (string.IsNullOrWhiteSpace(id)
                || string.Equals(id, IdV33, StringComparison.OrdinalIgnoreCase)
                || string.Equals(id, V33.OnnxFileName, StringComparison.OrdinalIgnoreCase)) {
                return V33;
            }
            return new Pack {
                Id = id,
                DisplayName = id,
                OnnxFileName = id.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)
                    ? id
                    : id + ".onnx",
            };
        }

        public static InferenceSession GetSession(PlushieSinger singer, string modelId) {
            var pack = ResolvePack(modelId);
            string path = ResolveOnnxPath(singer, pack)
                ?? throw new FileNotFoundException(
                    "Plushie NHV model not found: " + pack.OnnxFileName +
                    ". Expected under Dependencies/nhvsing/ or singer/nhv/.");
            return sessions.GetOrAdd(path, Load);
        }

        static InferenceSession Load(string path) {
            lock (loadLock) {
                // NHVSing ONNX uses Scan / dynamic Reshape — DirectML fails on those nodes.
                Log.Information("Plushie loading NHV ONNX (CPU) from {Path}", path);
                return Onnx.getInferenceSession(path, OnnxRunnerChoice.CPU);
            }
        }

        public static string ResolveOnnxPath(PlushieSinger singer, Pack pack) {
            foreach (var dir in CandidateDirs(singer?.Location)) {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) {
                    continue;
                }
                string direct = Path.Combine(dir, pack.OnnxFileName);
                if (File.Exists(direct)) {
                    return direct;
                }
                string nested = Path.Combine(dir, pack.Id, pack.OnnxFileName);
                if (File.Exists(nested)) {
                    return nested;
                }
            }
            return null;
        }

        static IEnumerable<string> CandidateDirs(string singerLocation) {
            if (!string.IsNullOrEmpty(singerLocation)) {
                yield return Path.Combine(singerLocation, "nhv");
                yield return Path.Combine(singerLocation, "nhvsing");
            }
            yield return Path.Combine(PathManager.Inst.DependencyPath, "nhvsing");
            yield return Path.Combine(PathManager.Inst.DependencyPath, "NHVSing");
        }
    }
}
