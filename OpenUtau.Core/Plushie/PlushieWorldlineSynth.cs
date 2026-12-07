using System;
using Serilog;

namespace OpenUtau.Core.Plushie {
    /// <summary>
    /// Plushie (Worldline): native WORLD synthesis adapted from OpenUtau Worldline
    /// (GENC/TENC/BREC/VOIC). Uses plushie_engine; falls back to managed Worldline on failure.
    /// </summary>
    static class PlushieWorldlineSynth {
        public static float[] Synthesize(
                double[] f0,
                double[,] sp,
                double[,] ap,
                double framePeriodMs,
                int fftSize,
                int sampleRate,
                double[] gender,
                double[] tension,
                double[] breathiness,
                double[] voicing) {
            if (f0 == null || f0.Length == 0 || sp == null || ap == null) {
                return Array.Empty<float>();
            }

            int spBins = sp.GetLength(1);
            var spFlat = Flatten(sp);
            var apFlat = Flatten(ap);

            if (PlushieNative.IsAvailable) {
                try {
                    var wave = PlushieNative.WorldlineSynthesize(
                        f0, spFlat, apFlat,
                        spBins, fftSize, framePeriodMs, sampleRate,
                        gender, tension, breathiness, voicing);
                    if (wave != null && wave.Length > 0) {
                        return wave;
                    }
                    Log.Warning("Plushie Worldline native returned empty audio; falling back to managed Worldline");
                } catch (Exception e) {
                    Log.Warning(e, "Plushie Worldline native failed; falling back to managed Worldline");
                }
            } else {
                Log.Warning("plushie_engine.dll unavailable; falling back to managed Worldline");
            }

            var samples = OpenUtau.Core.Render.Worldline.WorldSynthesis(
                f0, sp, false, spBins, ap, false, fftSize, framePeriodMs, sampleRate,
                gender, tension, breathiness, voicing);
            var floats = new float[samples.Length];
            for (int i = 0; i < samples.Length; i++) {
                floats[i] = (float)samples[i];
            }
            return floats;
        }

        static double[] Flatten(double[,] m) {
            int rows = m.GetLength(0);
            int cols = m.GetLength(1);
            var flat = new double[rows * cols];
            for (int r = 0; r < rows; r++) {
                for (int c = 0; c < cols; c++) {
                    flat[r * cols + c] = m[r, c];
                }
            }
            return flat;
        }
    }
}
