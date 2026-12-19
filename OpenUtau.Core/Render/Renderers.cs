using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Render {
    public static class Renderers {
        public const string CLASSIC = "CLASSIC";
        public const string WORLDLINE_R = "WORLDLINE-R";
        public const string WORLDLINE_R2 = "WORLDLINE-R2";
        public const string WORLDLINE_R11 = "WORLDLINE-R1.1";
        public const string ENUNU = "ENUNU";
        public const string VOGEN = "VOGEN";
        public const string DIFFSINGER = "DIFFSINGER";
        public const string VOICEVOX = "VOICEVOX";

        /// <summary>
        /// Native WORLD synth adapted from OpenUtau Worldline (GENC/TENC/BREC/VOIC).
        /// </summary>
        public const string PLUSHIE_WORLDLINE = "PLUSHIE-WORLDLINE";
        public const string PLUSHIE_NHV = "PLUSHIE-NHV";
        public const string PLUSHIE_NSF = "PLUSHIE-NSF";

        /// <summary>Shared expression-graph slot for all Plushie backends.</summary>
        public const string PLUSHIE = "PLUSHIE";

        static readonly string[] classicRenderers = new[] { WORLDLINE_R, WORLDLINE_R11, CLASSIC };
        static readonly string[] enunuRenderers = new[] { ENUNU };
        static readonly string[] vogenRenderers = new[] { VOGEN };
        static readonly string[] diffSingerRenderers = new[] { DIFFSINGER };
        static readonly string[] voicevoxRenderers = new[] { VOICEVOX };
        static readonly string[] plushieRenderers = new[] {
            PLUSHIE_WORLDLINE,
            PLUSHIE_NHV,
            PLUSHIE_NSF,
        };
        static readonly string[] noRenderers = new string[0];

        public static string[] GetSupportedRenderers(USingerType singerType) {
            switch (singerType) {
                case USingerType.Classic:
                    return classicRenderers;
                case USingerType.Enunu:
                    return enunuRenderers;
                case USingerType.Vogen:
                    return vogenRenderers;
                case USingerType.DiffSinger:
                    return diffSingerRenderers;
                case USingerType.Voicevox:
                    return voicevoxRenderers;
                case USingerType.Plushie:
                    return plushieRenderers;
                default:
                    return noRenderers;
            }
        }

        public static List<string> getRendererOptions() {
            return new List<string> { WORLDLINE_R, WORLDLINE_R11, CLASSIC };
        }

        public static string GetDefaultRenderer(USingerType singerType) {
            if (singerType == USingerType.Classic && classicRenderers.Contains(Preferences.Default.DefaultRenderer)) {
                return Preferences.Default.DefaultRenderer;
            } else {
                return GetSupportedRenderers(singerType)[0];
            }
        }

        /// <summary>
        /// <see cref="IRenderer.ExpressionGraphSlot"/> of a renderer id; an unknown id is its own slot.
        /// </summary>
        public static string GetExpressionGraphSlot(string renderer) =>
            GetOrCreate(renderer)?.ExpressionGraphSlot ?? renderer;

        public static IRenderer CreateRenderer(string renderer) {
            if (renderer == CLASSIC) {
                return new ClassicRenderer();
            } else if (renderer == WORLDLINE_R2) {
                return new WorldlineRenderer(version: 20);
            } else if (renderer == WORLDLINE_R11) {
                return new WorldlineRenderer(version: 11);
            } else if (renderer?.StartsWith(WORLDLINE_R.Substring(0, 9)) ?? false) {
                return new WorldlineRenderer(version: 10);
            } else if (renderer == ENUNU) {
                return new Enunu.EnunuRenderer();
            } else if (renderer == VOGEN) {
                return new Vogen.VogenRenderer();
            } else if (renderer == DIFFSINGER) {
                return new DiffSinger.DiffSingerRenderer();
            } else if (renderer == VOICEVOX) {
                return new Voicevox.VoicevoxRenderer();
            } else if (renderer == PLUSHIE_WORLDLINE
                       || renderer == PLUSHIE_NHV
                       || renderer == PLUSHIE_NSF) {
                return new Plushie.PlushieRenderer(renderer);
            }
            return null;
        }

        static readonly ConcurrentDictionary<string, IRenderer> rendererCache =
            new ConcurrentDictionary<string, IRenderer>();

        public static IRenderer GetOrCreate(string renderer) {
            var key = renderer ?? string.Empty;
            return rendererCache.GetOrAdd(key, CreateRenderer);
        }

        readonly static ConcurrentDictionary<string, object> cacheLockMap
            = new ConcurrentDictionary<string, object>();

        public static object GetCacheLock(string key) {
            return cacheLockMap.GetOrAdd(key, _ => new object());
        }

        public static void ApplyDynamics(RenderPhrase phrase, RenderResult result) {
            const int interval = 5;
            if (phrase.dynamics == null || result.samples == null || result.samples.Length == 0) {
                return;
            }
            int startTick = phrase.position - phrase.pitchLeading;
            double startMs = result.positionMs - result.leadingMs;
            int startSample = 0;
            int sampleLen = result.samples.Length;
            for (int i = 0; i < phrase.dynamics.Length; ++i) {
                int endTick = startTick + interval;
                double endMs = phrase.timeAxis.TickPosToMsPos(endTick);
                // Smart-merge owned windows (and any shorter PCM) can start after the
                // dynamics timeline; clamp so early intervals do not produce negative
                // sample indices that later explode into IndexOutOfRange.
                int endSample = Math.Clamp(
                    (int)((endMs - startMs) / 1000 * 44100), 0, sampleLen);
                startSample = Math.Clamp(startSample, 0, sampleLen);
                float a = phrase.dynamics[i];
                float b = (i + 1) == phrase.dynamics.Length ? phrase.dynamics[i] : phrase.dynamics[i + 1];
                if (endSample > startSample) {
                    float denom = endSample - startSample;
                    for (int j = startSample; j < endSample; ++j) {
                        result.samples[j] *= a + (b - a) * (j - startSample) / denom;
                    }
                }
                startTick = endTick;
                startSample = endSample;
            }
        }

        public static IReadOnlyList<IResampler> GetSupportedResamplers(IWavtool? wavtool) {
            if (wavtool is SharpWavtool or SharpWavtoolCoalesce) {
                return ToolsManager.Inst.Resamplers;
            } else {
                return ToolsManager.Inst.Resamplers
                    .Where(r => !(r is WorldlineResampler))
                    .ToArray();
            }
        }

        public static IReadOnlyList<IWavtool> GetSupportedWavtools(IResampler? resampler) {
            return ToolsManager.Inst.Wavtools;
        }
    }
}
