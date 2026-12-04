using System;
using System.Linq;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.DiffSinger {
    public static class PhonemeVarianceRemapPreview {
        public static bool TryBuildEffectiveCurve(
            RenderPhrase phrase,
            int partPosition,
            string abbr,
            float[]? userCurve,
            double defaultValue,
            out float[] ticks,
            out float[] values) {
            ticks = Array.Empty<float>();
            values = Array.Empty<float>();
            if (!PhonemeVarianceRemap.ShouldApply(phrase, abbr)) {
                return false;
            }
            if (phrase.singer is not DiffSingerSinger singer) {
                return false;
            }
            float frameMs = singer.dsConfig.frameMs();
            int headFrames = DiffSingerUtils.headFrames;
            int tailFrames = DiffSingerUtils.tailFrames;
            var durations = DiffSingerUtils.PaddedPhoneDurations(phrase, frameMs, headFrames, tailFrames);
            int totalFrames = durations.Sum();
            if (totalFrames <= 0) {
                return false;
            }
            var userSamples = DiffSingerUtils.SampleCurve(
                phrase, userCurve, defaultValue, frameMs, totalFrames, headFrames, tailFrames,
                x => x).Select(x => (float)x).ToArray();
            var types = PhonemeTypeLookup.TryFromSinger(singer);
            var remapped = PhonemeVarianceRemap.ApplyIfEnabled(
                phrase, userSamples, abbr, frameMs, headFrames, tailFrames, types);
            double startMs = DiffSingerUtils.InferenceStartMs(phrase, headFrames * frameMs);
            var tickScratch = new int[totalFrames];
            phrase.timeAxis.SampleMsToTickPos(startMs, frameMs, tickScratch.AsSpan());
            ticks = new float[totalFrames];
            for (int i = 0; i < totalFrames; i++) {
                ticks[i] = tickScratch[i] - partPosition;
            }
            values = remapped;
            return values.Length >= 2;
        }
    }
}
