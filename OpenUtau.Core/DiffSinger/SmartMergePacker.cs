using System;
using System.Collections.Generic;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.DiffSinger {
    /// <summary>Half-open phoneme index range [Start, End) for a smart sub-phrase.</summary>
    public readonly struct SmartSubPhraseRange {
        public readonly int Start;
        public readonly int End;
        /// <summary>Index of the outer logical merge group this sub-phrase belongs to.</summary>
        public readonly int OuterGroupIndex;

        public SmartSubPhraseRange(int start, int end, int outerGroupIndex) {
            Start = start;
            End = end;
            OuterGroupIndex = outerGroupIndex;
        }
    }

    /// <summary>
    /// Packs a merged phoneme span into ≤3s sub-phrases, cutting only at SP/AP gaps
    /// (where consecutive phonemes do not touch).
    /// </summary>
    public static class SmartMergePacker {
        public static List<(int Start, int End)> Pack(
                IReadOnlyList<UPhoneme> phonemes,
                int groupStart,
                int groupEnd,
                double maxSubPhraseMs = -1) {
            if (maxSubPhraseMs < 0) {
                maxSubPhraseMs = DiffSingerMergePolicy.SmartMaxSubPhraseSec * 1000.0;
            }
            var result = new List<(int, int)>();
            if (groupStart >= groupEnd || phonemes == null || phonemes.Count == 0) {
                return result;
            }
            groupStart = Math.Clamp(groupStart, 0, phonemes.Count);
            groupEnd = Math.Clamp(groupEnd, groupStart, phonemes.Count);

            // Islands: contiguous phone runs; seams at i where phonemes[i-1].End < phonemes[i].position.
            var islandStarts = new List<int> { groupStart };
            for (int i = groupStart + 1; i < groupEnd; i++) {
                if (phonemes[i - 1].End < phonemes[i].position) {
                    islandStarts.Add(i);
                }
            }

            int packStart = groupStart;
            int packIslandFrom = 0;
            for (int island = 0; island < islandStarts.Count; island++) {
                int islandStart = islandStarts[island];
                int islandEnd = island + 1 < islandStarts.Count ? islandStarts[island + 1] : groupEnd;
                double candidateEndMs = phonemes[islandEnd - 1].EndMs;
                double packStartMs = phonemes[packStart].PositionMs;
                double spanMs = candidateEndMs - packStartMs;
                if (island > packIslandFrom && spanMs > maxSubPhraseMs) {
                    // Cut before this island (at the seam after the previous island).
                    result.Add((packStart, islandStart));
                    packStart = islandStart;
                    packIslandFrom = island;
                }
            }
            result.Add((packStart, groupEnd));
            return result;
        }

        /// <summary>
        /// Logical merge groups → packed sub-phrase ranges with outer-group index.
        /// </summary>
        public static List<SmartSubPhraseRange> PackGroups(
                IReadOnlyList<UPhoneme> phonemes,
                IReadOnlyList<(int Start, int End)> logicalGroups,
                double maxSubPhraseMs = -1) {
            var result = new List<SmartSubPhraseRange>();
            for (int g = 0; g < logicalGroups.Count; g++) {
                var packed = Pack(phonemes, logicalGroups[g].Start, logicalGroups[g].End, maxSubPhraseMs);
                foreach (var (start, end) in packed) {
                    result.Add(new SmartSubPhraseRange(start, end, g));
                }
            }
            return result;
        }
    }
}
