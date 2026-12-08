using System;
using System.Collections.Generic;
using System.Linq;
using K4os.Hash.xxHash;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.Plushie {
    /// <summary>
    /// Cached pre-dynamics samples + per-phone fingerprints for Plushie local retake.
    /// </summary>
    sealed class PlushieRetakeState {
        public readonly float[] samples;
        public readonly int sampleRate;
        public readonly double framePeriodMs;
        public readonly int totalFrames;
        public readonly ulong[] phoneFingerprints;
        public readonly double[] phoneT0Ms;
        public readonly double[] phoneT1Ms;

        public PlushieRetakeState(
                float[] samples,
                int sampleRate,
                double framePeriodMs,
                int totalFrames,
                ulong[] phoneFingerprints,
                double[] phoneT0Ms,
                double[] phoneT1Ms) {
            this.samples = samples;
            this.sampleRate = sampleRate;
            this.framePeriodMs = framePeriodMs;
            this.totalFrames = totalFrames;
            this.phoneFingerprints = phoneFingerprints;
            this.phoneT0Ms = phoneT0Ms;
            this.phoneT1Ms = phoneT1Ms;
        }
    }

    /// <summary>
    /// SynthV / DiffSinger-style local retake for Plushie: re-synthesize only dirty
    /// phones (± neighbors for joins) and HardCompose into the previous waveform.
    /// </summary>
    static class PlushieLocalRetake {
        public const float JoinPadMs = 80f;
        public const float FullRetakeFraction = 0.85f;
        public const float SampleCrossfadeMs = 12f;
        const int CacheCapacity = 48;

        static readonly object gate = new object();
        static readonly Dictionary<ulong, LinkedListNode<(ulong key, PlushieRetakeState state)>> entries = new();
        static readonly LinkedList<(ulong key, PlushieRetakeState state)> recency = new();

        public static ulong BuildScopeKey(RenderPhrase phrase, string rendererId) {
            var h = new XXH64();
            void Add(ReadOnlySpan<byte> b) => h.Update(b);
            void AddLong(long v) {
                Span<byte> b = stackalloc byte[8];
                BitConverter.TryWriteBytes(b, v);
                Add(b);
            }
            void AddStr(string? s) {
                if (string.IsNullOrEmpty(s)) {
                    return;
                }
                Add(System.Text.Encoding.UTF8.GetBytes(s));
            }
            AddStr(rendererId);
            AddStr(phrase.singer?.Id);
            // Stable phrase identity: tick span, not content hash.
            AddLong(phrase.position);
            AddLong(phrase.end);
            AddLong(phrase.notes?.Length ?? 0);
            return h.Digest();
        }

        public static ulong[] BuildPhoneFingerprints(RenderPhrase phrase) {
            var phones = phrase.phones;
            var fps = new ulong[phones.Length];
            for (int i = 0; i < phones.Length; i++) {
                fps[i] = FingerprintPhone(phrase, i);
            }
            return fps;
        }

        static ulong FingerprintPhone(RenderPhrase phrase, int index) {
            var phone = phrase.phones[index];
            var h = new XXH64();
            void AddStr(string? s) {
                if (!string.IsNullOrEmpty(s)) {
                    h.Update(System.Text.Encoding.UTF8.GetBytes(s));
                }
            }
            void AddI32(int v) {
                Span<byte> b = stackalloc byte[4];
                BitConverter.TryWriteBytes(b, v);
                h.Update(b);
            }
            void AddI64(long v) {
                Span<byte> b = stackalloc byte[8];
                BitConverter.TryWriteBytes(b, v);
                h.Update(b);
            }
            AddStr(phone.phoneme);
            AddStr(phone.blendPhoneme);
            AddI32(phone.blendWeight);
            AddStr(phone.suffix);
            AddI32(phone.tone);
            // Quantize timing to 0.1 ms so tiny float noise does not dirty.
            AddI64((long)Math.Round(phone.positionMs * 10.0));
            AddI64((long)Math.Round(phone.durationMs * 10.0));
            HashPitchSpan(h, phrase, phone.positionMs - JoinPadMs, phone.endMs + JoinPadMs);
            HashCurveSpan(h, phrase.gender, phrase, phone.positionMs, phone.endMs);
            HashCurveSpan(h, phrase.tension, phrase, phone.positionMs, phone.endMs);
            HashCurveSpan(h, phrase.breathiness, phrase, phone.positionMs, phone.endMs);
            HashCurveSpan(h, phrase.voicing, phrase, phone.positionMs, phone.endMs);
            if (phrase.curves != null) {
                foreach (var curve in phrase.curves) {
                    AddStr(curve.Item1);
                    HashFloatSpan(h, curve.Item2, phrase, phone.positionMs - JoinPadMs, phone.endMs + JoinPadMs);
                }
            }
            return h.Digest();
        }

        static void HashPitchSpan(XXH64 h, RenderPhrase phrase, double t0Ms, double t1Ms) {
            if (phrase.pitches == null || phrase.pitches.Length == 0) {
                return;
            }
            const int pitchInterval = 5;
            int pitchStartTick = phrase.position - phrase.pitchLeading;
            var timeAxis = phrase.timeAxis;
            int tick0 = timeAxis != null
                ? timeAxis.MsPosToTickPos(t0Ms) - pitchStartTick
                : 0;
            int tick1 = timeAxis != null
                ? timeAxis.MsPosToTickPos(t1Ms) - pitchStartTick
                : phrase.pitches.Length * pitchInterval;
            int i0 = Math.Clamp(tick0 / pitchInterval, 0, phrase.pitches.Length - 1);
            int i1 = Math.Clamp(tick1 / pitchInterval, 0, phrase.pitches.Length - 1);
            if (i1 < i0) {
                (i0, i1) = (i1, i0);
            }
            Span<byte> b = stackalloc byte[4];
            for (int i = i0; i <= i1; i++) {
                // Quantize to cent.
                int q = (int)Math.Round(phrase.pitches[i]);
                BitConverter.TryWriteBytes(b, q);
                h.Update(b);
            }
        }

        static void HashCurveSpan(XXH64 h, float[]? curve, RenderPhrase phrase, double t0Ms, double t1Ms) {
            HashFloatSpan(h, curve, phrase, t0Ms, t1Ms);
        }

        static void HashFloatSpan(XXH64 h, float[]? curve, RenderPhrase phrase, double t0Ms, double t1Ms) {
            if (curve == null || curve.Length == 0) {
                return;
            }
            const int pitchInterval = 5;
            int pitchStartTick = phrase.position - phrase.pitchLeading;
            var timeAxis = phrase.timeAxis;
            int tick0 = timeAxis != null ? timeAxis.MsPosToTickPos(t0Ms) - pitchStartTick : 0;
            int tick1 = timeAxis != null ? timeAxis.MsPosToTickPos(t1Ms) - pitchStartTick : curve.Length * pitchInterval;
            int i0 = Math.Clamp(tick0 / pitchInterval, 0, curve.Length - 1);
            int i1 = Math.Clamp(tick1 / pitchInterval, 0, curve.Length - 1);
            if (i1 < i0) {
                (i0, i1) = (i1, i0);
            }
            Span<byte> b = stackalloc byte[4];
            for (int i = i0; i <= i1; i++) {
                int q = (int)Math.Round(curve[i] * 1000f);
                BitConverter.TryWriteBytes(b, q);
                h.Update(b);
            }
        }

        /// <summary>
        /// Returns null → full retake. Empty dirty set → reuse previous samples.
        /// Otherwise dirty phone indices (already expanded by ±1 neighbor).
        /// </summary>
        public static HashSet<int>? BuildDirtyPhones(
                PlushieRetakeState previous,
                ulong[] currentFingerprints,
                double[] t0Ms,
                double[] t1Ms,
                int totalFrames,
                double framePeriodMs) {
            if (previous.phoneFingerprints.Length != currentFingerprints.Length
                || previous.totalFrames != totalFrames
                || Math.Abs(previous.framePeriodMs - framePeriodMs) > 1e-4
                || previous.phoneT0Ms.Length != t0Ms.Length) {
                return null;
            }
            var dirty = new HashSet<int>();
            for (int i = 0; i < currentFingerprints.Length; i++) {
                if (previous.phoneFingerprints[i] != currentFingerprints[i]
                    || Math.Abs(previous.phoneT0Ms[i] - t0Ms[i]) > 0.5
                    || Math.Abs(previous.phoneT1Ms[i] - t1Ms[i]) > 0.5) {
                    dirty.Add(i);
                }
            }
            if (dirty.Count == 0) {
                return dirty;
            }
            // Neighbors for A|B residual joins.
            foreach (var i in dirty.ToArray()) {
                if (i > 0) {
                    dirty.Add(i - 1);
                }
                if (i + 1 < currentFingerprints.Length) {
                    dirty.Add(i + 1);
                }
            }
            double dirtyMs = dirty.Sum(i => Math.Max(0, t1Ms[i] - t0Ms[i]));
            double totalMs = Math.Max(framePeriodMs, totalFrames * framePeriodMs);
            if (dirtyMs >= totalMs * FullRetakeFraction || dirty.Count >= currentFingerprints.Length) {
                return null;
            }
            return dirty;
        }

        public static bool[] BuildFrameMask(
                HashSet<int> dirtyPhones,
                double[] t0Ms,
                double[] t1Ms,
                double startMs,
                double framePeriodMs,
                int totalFrames) {
            var mask = new bool[totalFrames];
            int pad = Math.Max(1, (int)Math.Round(JoinPadMs / Math.Max(framePeriodMs, 1e-3)));
            foreach (int pi in dirtyPhones) {
                if (pi < 0 || pi >= t0Ms.Length) {
                    continue;
                }
                int f0 = (int)Math.Floor((t0Ms[pi] - startMs) / framePeriodMs) - pad;
                int f1 = (int)Math.Ceiling((t1Ms[pi] - startMs) / framePeriodMs) + pad;
                f0 = Math.Clamp(f0, 0, totalFrames - 1);
                f1 = Math.Clamp(f1, 0, totalFrames);
                for (int f = f0; f < f1; f++) {
                    mask[f] = true;
                }
            }
            return mask;
        }

        public static bool TryGet(ulong key, out PlushieRetakeState state) {
            lock (gate) {
                if (!entries.TryGetValue(key, out var node)) {
                    state = null!;
                    return false;
                }
                recency.Remove(node);
                recency.AddFirst(node);
                state = node.Value.state;
                return true;
            }
        }

        public static void Set(ulong key, PlushieRetakeState state) {
            lock (gate) {
                if (entries.TryGetValue(key, out var existing)) {
                    existing.Value = (key, state);
                    recency.Remove(existing);
                    recency.AddFirst(existing);
                    return;
                }
                var node = recency.AddFirst((key, state));
                entries.Add(key, node);
                while (entries.Count > CacheCapacity) {
                    var oldest = recency.Last!;
                    recency.RemoveLast();
                    entries.Remove(oldest.Value.key);
                }
            }
        }

        public static float[] HardComposeSamples(
                float[] previous,
                float[] predicted,
                bool[] frameMask,
                double framePeriodMs,
                int sampleRate) {
            if (previous.Length != predicted.Length || frameMask == null || frameMask.Length == 0) {
                return (float[])predicted.Clone();
            }
            if (!frameMask.Any(x => x)) {
                return (float[])previous.Clone();
            }
            if (frameMask.All(x => x)) {
                return (float[])predicted.Clone();
            }
            int hop = Math.Max(1, (int)Math.Round(sampleRate * framePeriodMs / 1000.0));
            int fade = Math.Max(hop * 2, (int)Math.Round(sampleRate * SampleCrossfadeMs / 1000.0));
            // Reuse DiffSinger equal-power compose via the same math inline.
            var result = (float[])previous.Clone();
            int t = 0;
            while (t < frameMask.Length) {
                if (!frameMask[t]) {
                    t++;
                    continue;
                }
                int t0 = t;
                while (t < frameMask.Length && frameMask[t]) {
                    t++;
                }
                int start = Math.Min(t0 * hop, predicted.Length);
                int end = t >= frameMask.Length
                    ? predicted.Length
                    : Math.Min(t * hop, predicted.Length);
                if (end <= start) {
                    continue;
                }
                ApplyRangeWithCrossfade(result, predicted, start, end, fade);
            }
            return result;
        }

        static void ApplyRangeWithCrossfade(float[] dest, float[] predicted, int start, int end, int fade) {
            int n = dest.Length;
            int fadeIn0 = Math.Max(0, start - fade);
            int fadeOut1 = Math.Min(n, end + fade);
            for (int i = fadeIn0; i < fadeOut1; i++) {
                float w;
                if (i < start) {
                    w = EqualPowerIn((i - fadeIn0 + 1f) / Math.Max(1, start - fadeIn0));
                } else if (i >= end) {
                    w = 1f - EqualPowerIn((i - end + 1f) / Math.Max(1, fadeOut1 - end));
                } else {
                    w = 1f;
                }
                dest[i] = dest[i] * (1f - w) + predicted[i] * w;
            }
        }

        static float EqualPowerIn(float t) {
            t = Math.Clamp(t, 0f, 1f);
            return MathF.Sin(t * (MathF.PI * 0.5f));
        }
    }
}
