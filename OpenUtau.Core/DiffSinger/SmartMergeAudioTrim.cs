using System;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.DiffSinger {
    /// <summary>
    /// Trims Smart-merge inference PCM to the owned window and applies equal-power
    /// fades on shared SP/AP seams so adjacent sub-phrases mix cleanly.
    /// Crossfade sits at the <b>end</b> of the SP/AP gap (not the midpoint).
    /// </summary>
    public static class SmartMergeAudioTrim {
        const int SampleRate = 44100;
        /// <summary>Preferred crossfade length; capped by the seam duration.</summary>
        public const double DefaultFadeMs = 100;

        public readonly struct OwnedWindow {
            public readonly double StartMs;
            public readonly double EndMs;
            public readonly double LeadingMs;
            public readonly double EstimatedLengthMs;

            public OwnedWindow(double startMs, double endMs, double phrasePositionMs) {
                StartMs = startMs;
                EndMs = Math.Max(endMs, startMs);
                LeadingMs = Math.Max(0, phrasePositionMs - startMs);
                EstimatedLengthMs = EndMs - StartMs;
            }
        }

        public static bool NeedsTrim(RenderPhrase phrase) =>
            phrase.smartLeadingSeam || phrase.smartTrailingSeam
            || phrase.smartLeadingContext != null || phrase.smartTrailingContext != null;

        /// <summary>
        /// Absolute ms of sample 0 in the full (untrimmed) inference wav: start of head SP
        /// in the concatenated PaddedSegments timeline.
        /// </summary>
        public static double FullInferenceStartMs(RenderPhrase phrase, double headMs) =>
            DiffSingerUtils.PitchInferenceStartMs(phrase, headMs);

        /// <summary>
        /// Shared SP/AP between this phrase and its Smart-merge neighbour.
        /// Trailing: after last owned phone → next context phone.
        /// Leading: after previous context phone → first owned phone.
        /// </summary>
        public static bool TryGetSeamMs(
                RenderPhrase phrase, bool trailing,
                out double seamStartMs, out double seamEndMs) {
            seamStartMs = seamEndMs = 0;
            if (trailing) {
                if (!phrase.smartTrailingSeam || phrase.smartTrailingContext is not { } trail
                    || phrase.phones.Length == 0) {
                    return false;
                }
                seamStartMs = phrase.phones[^1].endMs;
                seamEndMs = trail.PositionMs;
            } else {
                if (!phrase.smartLeadingSeam || phrase.smartLeadingContext is not { } lead
                    || phrase.phones.Length == 0) {
                    return false;
                }
                seamStartMs = lead.EndMs;
                seamEndMs = phrase.phones[0].positionMs;
            }
            return seamEndMs > seamStartMs;
        }

        /// <summary>Fade length for a seam (preferred 100 ms, capped by full seam).</summary>
        public static double FadeMsForSeam(double seamMs) {
            if (seamMs <= 0) {
                return 1;
            }
            return Math.Max(1, Math.Min(DefaultFadeMs, seamMs));
        }

        /// <summary>
        /// Fade for one edge of this phrase. Prefer that edge's own seam — do not
        /// steal the shorter of leading/trailing (that made long seams click).
        /// </summary>
        public static double FadeMsForEdge(RenderPhrase phrase, bool trailing) {
            if (TryGetSeamMs(phrase, trailing, out var s, out var e)) {
                return FadeMsForSeam(e - s);
            }
            return DefaultFadeMs;
        }

        /// <summary>Shortest seam fade on this phrase (layout helpers / pitch divisions).</summary>
        public static double FadeMs(RenderPhrase phrase) {
            double best = double.MaxValue;
            if (phrase.smartTrailingSeam) {
                best = Math.Min(best, FadeMsForEdge(phrase, trailing: true));
            }
            if (phrase.smartLeadingSeam) {
                best = Math.Min(best, FadeMsForEdge(phrase, trailing: false));
            }
            return best < double.MaxValue / 2 ? best : DefaultFadeMs;
        }

        /// <summary>
        /// Absolute-ms owned window for MixPlanner placement (after context trim).
        /// A owns the full SP/AP and fades out in the last fadeMs; B overlaps only
        /// that same end-of-gap window and fades in.
        /// </summary>
        public static OwnedWindow GetOwnedWindow(RenderPhrase phrase, double headMs, double tailMs) {
            double fullStart = phrase.positionMs - headMs;
            double fullEnd = phrase.endMs + tailMs;
            double start = fullStart;
            double end = fullEnd;

            if (TryGetSeamMs(phrase, trailing: false, out _, out var leadSeamEnd)) {
                double fadeMs = FadeMsForEdge(phrase, trailing: false);
                // B starts only for the end-of-gap crossfade.
                start = leadSeamEnd - fadeMs;
            }
            if (TryGetSeamMs(phrase, trailing: true, out _, out var trailSeamEnd)) {
                // A owns through the end of SP/AP (fade-out in the last fadeMs).
                end = trailSeamEnd;
            }
            return new OwnedWindow(start, end, phrase.positionMs);
        }

        public static float[] TrimAndFade(
                float[] fullSamples,
                RenderPhrase phrase,
                double headMs,
                double tailMs,
                double fullLayoutStartMs) {
            if (fullSamples == null || fullSamples.Length == 0 || !NeedsTrim(phrase)) {
                return fullSamples;
            }
            var owned = GetOwnedWindow(phrase, headMs, tailMs);
            int startSample = MsToSample(owned.StartMs - fullLayoutStartMs);
            int endSample = MsToSample(owned.EndMs - fullLayoutStartMs);
            startSample = Math.Clamp(startSample, 0, fullSamples.Length);
            endSample = Math.Clamp(endSample, startSample, fullSamples.Length);
            int len = endSample - startSample;
            if (len <= 0) {
                return Array.Empty<float>();
            }
            var trimmed = new float[len];
            Array.Copy(fullSamples, startSample, trimmed, 0, len);

            // Fade-in at the start of B's owned window (0 → 1, equal-power).
            if (phrase.smartLeadingSeam) {
                int fadeIn = Math.Min(
                    MsToSample(FadeMsForEdge(phrase, trailing: false)),
                    Math.Max(1, len / 2));
                for (int i = 0; i < fadeIn && i < trimmed.Length; i++) {
                    float t = (i + 1f) / fadeIn;
                    trimmed[i] *= DiffSingerAcousticRetake.EqualPowerIn(t);
                }
            }
            // Fade-out at the end of A's owned window (1 → 0). Must run forward from
            // the start of the fade region — the old reverse index inverted the curve
            // (silence then loud cut) and caused clicks on short seams.
            if (phrase.smartTrailingSeam) {
                int fadeOut = Math.Min(
                    MsToSample(FadeMsForEdge(phrase, trailing: true)),
                    Math.Max(1, len / 2));
                int fadeStart = trimmed.Length - fadeOut;
                for (int i = 0; i < fadeOut; i++) {
                    int idx = fadeStart + i;
                    float t = (i + 1f) / fadeOut; // 0→1 across the fade region
                    trimmed[idx] *= DiffSingerAcousticRetake.EqualPowerIn(1f - t);
                }
            }
            return trimmed;
        }

        static int MsToSample(double ms) =>
            Math.Max(0, (int)Math.Round(ms * SampleRate / 1000.0));
    }
}
