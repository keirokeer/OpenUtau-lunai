using System;
using System.Collections.Generic;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Render {
    /// <summary>Info about a rest inside a merged render phrase (phantom SP/AP).</summary>
    public readonly struct MergeGapInfo {
        public readonly int StartTick;
        public readonly int EndTick;
        public readonly string Phoneme;

        public MergeGapInfo(int startTick, int endTick, string phoneme) {
            StartTick = startTick;
            EndTick = endTick;
            Phoneme = phoneme;
        }
    }

    /// <summary>Helpers for DiffSinger merge-gap bridge phonemes (SP/AP).</summary>
    public static class MergeGapUtil {
        public static string Normalize(string? phoneme) {
            return string.Equals(phoneme, UMergeGapPhoneme.Breath, StringComparison.OrdinalIgnoreCase)
                ? UMergeGapPhoneme.Breath
                : UMergeGapPhoneme.Silence;
        }

        public static string GetPhoneme(UVoicePart part, int gapStartTick) {
            if (part.mergeGapPhonemes == null) {
                return UMergeGapPhoneme.Silence;
            }
            for (int i = 0; i < part.mergeGapPhonemes.Count; i++) {
                var entry = part.mergeGapPhonemes[i];
                if (entry != null && entry.position == gapStartTick) {
                    return Normalize(entry.phoneme);
                }
            }
            return UMergeGapPhoneme.Silence;
        }

        public static void SetPhoneme(UVoicePart part, int gapStartTick, string phoneme) {
            phoneme = Normalize(phoneme);
            part.mergeGapPhonemes ??= new List<UMergeGapPhoneme>();
            for (int i = 0; i < part.mergeGapPhonemes.Count; i++) {
                var entry = part.mergeGapPhonemes[i];
                if (entry == null || entry.position != gapStartTick) {
                    continue;
                }
                if (phoneme == UMergeGapPhoneme.Silence) {
                    part.mergeGapPhonemes.RemoveAt(i);
                } else {
                    entry.phoneme = phoneme;
                }
                return;
            }
            if (phoneme != UMergeGapPhoneme.Silence) {
                part.mergeGapPhonemes.Add(new UMergeGapPhoneme {
                    position = gapStartTick,
                    phoneme = phoneme,
                });
            }
        }

        /// <summary>
        /// Rests between consecutive phonemes that fall inside the same render phrase
        /// (i.e. were kept together by phrase merge), plus Smart-merge seams between
        /// adjacent sub-phrases that share a logical outer group.
        /// </summary>
        public static IEnumerable<MergeGapInfo> Enumerate(UVoicePart part) {
            if (part?.renderPhrases == null || part.renderPhrases.Count == 0
                || part.phonemes == null || part.phonemes.Count == 0) {
                yield break;
            }
            var emitted = new HashSet<int>();
            foreach (var phrase in part.renderPhrases) {
                int phraseStart = phrase.position - part.position;
                int phraseEnd = phraseStart + phrase.duration;
                UPhoneme? prev = null;
                for (int i = 0; i < part.phonemes.Count; i++) {
                    var ph = part.phonemes[i];
                    if (ph.Parent == null || ph.Parent.OverlapError) {
                        continue;
                    }
                    if (ph.End <= phraseStart) {
                        continue;
                    }
                    if (ph.position >= phraseEnd) {
                        break;
                    }
                    if (prev != null && prev.End < ph.position) {
                        if (emitted.Add(prev.End)) {
                            yield return new MergeGapInfo(
                                prev.End, ph.position, GetPhoneme(part, prev.End));
                        }
                    }
                    prev = ph;
                }
            }
            // Gaps between Smart-merge sub-phrases (cut at SP/AP) are not inside any
            // single render phrase — surface them so the phoneme panel / hit-test
            // can show and edit the phantom SP/AP on the seam.
            for (int i = 0; i < part.renderPhrases.Count - 1; i++) {
                var left = part.renderPhrases[i];
                var right = part.renderPhrases[i + 1];
                if (left?.phones == null || left.phones.Length == 0
                    || right?.phones == null || right.phones.Length == 0) {
                    continue;
                }
                if (!left.smartTrailingSeam && !right.smartLeadingSeam) {
                    continue;
                }
                int gapStart = left.position + left.phones[^1].end - part.position;
                int gapEnd = right.position + right.phones[0].position - part.position;
                if (gapStart >= gapEnd || !emitted.Add(gapStart)) {
                    continue;
                }
                yield return new MergeGapInfo(gapStart, gapEnd, GetPhoneme(part, gapStart));
            }
        }
    }
}
