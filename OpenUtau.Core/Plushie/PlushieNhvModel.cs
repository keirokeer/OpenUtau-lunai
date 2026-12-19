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
    /// Shared default: Singers/PlushieShared/nhv (same idea as PlushieShared/dsdur).
    /// </summary>
    static class PlushieNhvModel {
        public const string IdV33 = "v3_3x";
        public const string PlushieSharedNhvRelative = "PlushieShared/nhv";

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
                    ". Expected under Singers/PlushieShared/nhv/, singer/nhv/, or Dependencies/nhvsing/.");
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
            foreach (var dir in CandidateDirs(singer)) {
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

        static IEnumerable<string> CandidateDirs(PlushieSinger singer) {
            string singerLocation = singer?.Location;
            if (!string.IsNullOrEmpty(singerLocation)) {
                // Local override (e.g. experimental bank) wins.
                yield return Path.Combine(singerLocation, "nhv");
                yield return Path.Combine(singerLocation, "nhvsing");
            }

            string configured = singer?.NhvConfigured;
            if (string.IsNullOrWhiteSpace(configured)) {
                configured = TryReadConfiguredNhv(singerLocation);
            }
            if (!string.IsNullOrWhiteSpace(configured) && !string.IsNullOrEmpty(singerLocation)) {
                yield return ResolveNhvPathString(singerLocation, configured.Trim().Trim('"'));
            }

            if (!string.IsNullOrEmpty(singerLocation)) {
                string parent = Directory.GetParent(singerLocation)?.FullName;
                if (!string.IsNullOrEmpty(parent)) {
                    yield return Path.Combine(parent, "PlushieShared", "nhv");
                }
            }
            foreach (var root in PathManager.Inst.SingersPaths) {
                if (!string.IsNullOrEmpty(root)) {
                    yield return Path.Combine(root, "PlushieShared", "nhv");
                }
            }

            yield return Path.Combine(PathManager.Inst.DependencyPath, "nhvsing");
            yield return Path.Combine(PathManager.Inst.DependencyPath, "NHVSing");
        }

        static string? TryReadConfiguredNhv(string singerLocation) {
            if (string.IsNullOrEmpty(singerLocation)) {
                return null;
            }
            foreach (var name in new[] { "character.yaml", "plushie.yaml", "plushvoice.yaml" }) {
                var path = Path.Combine(singerLocation, name);
                if (!File.Exists(path)) {
                    continue;
                }
                try {
                    foreach (var raw in File.ReadLines(path)) {
                        var line = raw.Split('#')[0].Trim();
                        if (line.StartsWith("nhv:", StringComparison.OrdinalIgnoreCase)
                                || line.StartsWith("nhv_path:", StringComparison.OrdinalIgnoreCase)) {
                            int colon = line.IndexOf(':');
                            return line.Substring(colon + 1).Trim().Trim('"').Trim('\'');
                        }
                    }
                } catch {
                    // ignore
                }
            }
            return null;
        }

        static string ResolveNhvPathString(string singerLocation, string configured) {
            if (Path.IsPathRooted(configured)) {
                return Path.GetFullPath(configured);
            }
            var norm = configured.Replace('\\', '/');
            if (norm.StartsWith("PlushieShared/", StringComparison.OrdinalIgnoreCase)) {
                string singersRoot = Directory.GetParent(singerLocation)?.FullName;
                if (!string.IsNullOrEmpty(singersRoot)) {
                    return Path.GetFullPath(Path.Combine(singersRoot, configured));
                }
            }
            return Path.GetFullPath(Path.Combine(singerLocation, configured));
        }
    }
}
