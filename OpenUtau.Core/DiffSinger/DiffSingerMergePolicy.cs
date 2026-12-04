using System;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.DiffSinger {
    /// <summary>
    /// Effective DiffSinger phrase-merge settings. Smart merge is self-contained
    /// (gap 0.5s, no length cap) and does not rewrite the manual prefs.
    /// </summary>
    public static class DiffSingerMergePolicy {
        public const float SmartExtraGapSec = 0.5f;
        public const float SmartMaxSubPhraseSec = 3f;
        public const float SmartContextPhoneCapSec = 0.5f;

        public static bool SmartMerge => Preferences.Default.DiffSingerSmartMerge;

        public static bool MergeEnabled =>
            SmartMerge || Preferences.Default.DiffSingerMergeOverlappingPhrases;

        public static float ExtraGapSec =>
            SmartMerge ? SmartExtraGapSec : Math.Max(0, Preferences.Default.DiffSingerMergeGapExtraSec);

        /// <summary>0 = no limit on the logical merged span before sub-phrase packing.</summary>
        public static float MaxMergeSec =>
            SmartMerge ? 0f : Preferences.Default.MergePhrasesSec;
    }
}
