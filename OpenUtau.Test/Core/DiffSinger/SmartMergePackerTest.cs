using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.DiffSinger {
    public class SmartMergePackerTest {
        static readonly PropertyInfo DurationProp =
            typeof(UPhoneme).GetProperty(nameof(UPhoneme.Duration))!;
        static readonly PropertyInfo PositionMsProp =
            typeof(UPhoneme).GetProperty(nameof(UPhoneme.PositionMs))!;
        static readonly PropertyInfo EndMsProp =
            typeof(UPhoneme).GetProperty(nameof(UPhoneme.EndMs))!;

        static UPhoneme Phone(int position, int duration, double positionMs, double durationMs) {
            var ph = new UPhoneme { position = position };
            DurationProp.SetValue(ph, duration);
            PositionMsProp.SetValue(ph, positionMs);
            EndMsProp.SetValue(ph, positionMs + durationMs);
            return ph;
        }

        [Fact]
        public void PackSplitsOnlyAtGapsWhenOverMax() {
            // Four islands of 1400ms with tick gaps between them.
            // 1400+1400=2800 ≤ 3000; adding a third island exceeds → cut at gap.
            var phones = new List<UPhoneme> {
                Phone(0, 100, 0, 1400),
                // gap
                Phone(150, 100, 1500, 1400),
                // gap
                Phone(300, 100, 3000, 1400),
                // gap
                Phone(450, 100, 4500, 1400),
            };
            var packed = SmartMergePacker.Pack(phones, 0, phones.Count, maxSubPhraseMs: 3000);
            Assert.Equal(2, packed.Count);
            Assert.Equal((0, 2), packed[0]);
            Assert.Equal((2, 4), packed[1]);
            foreach (var (start, end) in packed) {
                double span = phones[end - 1].EndMs - phones[start].PositionMs;
                Assert.True(span <= 3000 + 0.1, $"span {span} for [{start},{end})");
            }
        }

        [Fact]
        public void PackKeepsTouchingPhonesAsOneIsland() {
            var phones = new List<UPhoneme> {
                Phone(0, 100, 0, 800),
                Phone(100, 100, 800, 800), // End == next.position → same island
                // gap
                Phone(250, 100, 1700, 800),
            };
            var packed = SmartMergePacker.Pack(phones, 0, phones.Count, maxSubPhraseMs: 3000);
            Assert.Single(packed);
            Assert.Equal((0, 3), packed[0]);
            // Touching phones stay in one pack even when a later gap island is appended.
            Assert.True(phones[0].End == phones[1].position);
            Assert.True(phones[1].End < phones[2].position);
        }

        [Fact]
        public void PackKeepsSingleLongIsland() {
            var phones = new List<UPhoneme> {
                Phone(0, 100, 0, 5000),
            };
            var packed = SmartMergePacker.Pack(phones, 0, phones.Count, maxSubPhraseMs: 3000);
            Assert.Single(packed);
            Assert.Equal((0, 1), packed[0]);
        }

        [Fact]
        public void PackGroupsPreservesOuterIndex() {
            var phones = new List<UPhoneme> {
                Phone(0, 50, 0, 2000),
                Phone(100, 50, 2200, 2000),
                Phone(200, 50, 4400, 500),
                Phone(1000, 50, 10000, 1000),
            };
            var logical = new List<(int, int)> { (0, 3), (3, 4) };
            var ranges = SmartMergePacker.PackGroups(phones, logical, maxSubPhraseMs: 3000);
            Assert.True(ranges.Count >= 2);
            Assert.All(ranges.Where(r => r.Start < 3), r => Assert.Equal(0, r.OuterGroupIndex));
            Assert.Contains(ranges, r => r.OuterGroupIndex == 1 && r.Start == 3);
        }
    }
}
