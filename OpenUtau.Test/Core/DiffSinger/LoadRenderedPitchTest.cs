using System.Linq;
using OpenUtau.Core.Editing;
using Xunit;

namespace OpenUtau.Core.DiffSinger {
    public class LoadRenderedPitchTest {
        [Fact]
        public void SpConflicts_NullNeighborsDoNotBlock() {
            Assert.False(LoadRenderedPitch.SpTickConflictsWithNeighbor(
                100, inHeadSp: true, phrase: null!, prevPhrase: null, nextPhrase: null, partPosition: 0));
            Assert.False(LoadRenderedPitch.SpTickConflictsWithNeighbor(
                100, inHeadSp: false, phrase: null!, prevPhrase: null, nextPhrase: null, partPosition: 0));
        }

        [Fact]
        public void PitchSpDisplayMs_IsFifty() {
            Assert.Equal(50, LoadRenderedPitch.PitchSpDisplayMs);
        }

        [Fact]
        public void TryIntersectMid_SplitsOverlapAtCenter() {
            Assert.True(LoadRenderedPitch.TryIntersectMid(0, 100, 50, 150, out int mid));
            Assert.Equal(75, mid); // overlap [50,100) → mid 75
        }

        [Fact]
        public void TryIntersectMid_NoOverlapReturnsFalse() {
            Assert.False(LoadRenderedPitch.TryIntersectMid(0, 40, 50, 90, out _));
        }

        [Fact]
        public void GetRetakeFrameRanges_NullMaskReturnsFullRange() {
            var ranges = DiffSingerRetake.GetRetakeFrameRanges(null, 5).ToArray();

            Assert.Equal(new[] { (0, 5) }, ranges);
        }

        [Fact]
        public void GetRetakeFrameRanges_SeparatesNonAdjacentRetakeRegions() {
            var mask = new[] { false, true, true, false, false, true, true, false };

            var ranges = DiffSingerRetake.GetRetakeFrameRanges(mask, mask.Length).ToArray();

            Assert.Equal(new[] { (1, 3), (5, 7) }, ranges);
        }

        [Fact]
        public void GetRetakeFrameRanges_TreatsFramesPastMaskAsUnselected() {
            var mask = new[] { false, true, true };

            var ranges = DiffSingerRetake.GetRetakeFrameRanges(mask, 6).ToArray();

            Assert.Equal(new[] { (1, 3) }, ranges);
        }

        [Fact]
        public void GetRetakeFrameRanges_EmptySelectionReturnsNoRanges() {
            var ranges = DiffSingerRetake.GetRetakeFrameRanges(
                new[] { false, false, false }, 3).ToArray();

            Assert.Empty(ranges);
        }
    }
}
