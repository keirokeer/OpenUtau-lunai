using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Plushie {
    /// <summary>
    /// WORLD (f0/sp/ap @ framePeriod) → DiffSinger-compatible ln-mel via Worldline mel.onnx.
    /// Shared by NSF and NHV backends (hop512 / 128 bins / mel_base e).
    /// </summary>
    static class PlushieWorldMel {
        const double SpFloor = 1e-12;
        static readonly object sessionLock = new object();
        static InferenceSession melSession;

        public const int DefaultHop = 512;
        public const int DefaultSampleRate = 44100;

        public static void Convert(
                double[] f0World,
                double[,] sp,
                double[,] ap,
                double worldFrameMs,
                int fftSize,
                int hop,
                int sampleRate,
                out float[] f0Hop,
                out Tensor<float> mel,
                out int frames,
                out int leftPadding,
                out int paddedLength) {
            int spBins = sp.GetLength(1);
            if (spBins != fftSize / 2 + 1) {
                Log.Warning("Plushie mel: sp bins {SpBins} != fft/2+1 {Expect}", spBins, fftSize / 2 + 1);
            }

            ResampleToHop(
                f0World, sp, ap, worldFrameMs, hop, sampleRate,
                out f0Hop, out float[] spFlat, out float[] apFlat, out frames);

            // Same padding as Worldline-R2 / NSF path.
            paddedLength = frames + 8;
            paddedLength = (int)Math.Ceiling((paddedLength + 4) / 16.0) * 16;
            leftPadding = 4;

            var f0Pad = new float[paddedLength];
            var spPad = new float[paddedLength * spBins];
            var apPad = new float[paddedLength * spBins];
            for (int i = 0; i < leftPadding; i++) {
                for (int c = 0; c < spBins; c++) {
                    apPad[i * spBins + c] = 1f;
                    spPad[i * spBins + c] = (float)SpFloor;
                }
            }
            for (int i = leftPadding + frames; i < paddedLength; i++) {
                for (int c = 0; c < spBins; c++) {
                    apPad[i * spBins + c] = 1f;
                    spPad[i * spBins + c] = (float)SpFloor;
                }
            }
            Array.Copy(f0Hop, 0, f0Pad, leftPadding, frames);
            Array.Copy(spFlat, 0, spPad, leftPadding * spBins, frames * spBins);
            Array.Copy(apFlat, 0, apPad, leftPadding * spBins, frames * spBins);

            var f0Tensor = new DenseTensor<float>(f0Pad, new[] { 1, paddedLength });
            var spTensor = new DenseTensor<float>(spPad, new[] { 1, paddedLength, spBins });
            var apTensor = new DenseTensor<float>(apPad, new[] { 1, paddedLength, spBins });

            lock (sessionLock) {
                melSession ??= Onnx.getInferenceSession(
                    Classic.Data.Resources.mel, OnnxRunnerChoice.CPU);
                var melInputs = new List<NamedOnnxValue> {
                    NamedOnnxValue.CreateFromTensor("f0", f0Tensor),
                    NamedOnnxValue.CreateFromTensor("sp_env", spTensor),
                    NamedOnnxValue.CreateFromTensor("ap", apTensor),
                };
                using var melResults = melSession.Run(melInputs);
                mel = melResults.First(r => r.Name == "mel").AsTensor<float>().Clone();
            }

            // Expose padded f0 for vocoders that need it (NSF).
            f0Hop = f0Pad;
        }

        /// <summary>
        /// Interpolate UV runs shorter than <paramref name="maxGap"/> frames.
        /// Keeps real stop closures (long UV) while restoring mel energy on brief glitches
        /// that neural vocoders otherwise gate as silence.
        /// </summary>
        public static void FillShortUvGaps(double[] f0, int maxGap = 3) {
            if (f0 == null || f0.Length < 3 || maxGap < 1) {
                return;
            }
            int n = f0.Length;
            int i = 0;
            while (i < n) {
                if (f0[i] > 0) {
                    i++;
                    continue;
                }
                int j = i;
                while (j < n && f0[j] <= 0) {
                    j++;
                }
                int gap = j - i;
                if (gap <= maxGap && i > 0 && j < n && f0[i - 1] > 0 && f0[j] > 0) {
                    double a = f0[i - 1];
                    double b = f0[j];
                    for (int k = i; k < j; k++) {
                        double t = (k - i + 1) / (double)(gap + 1);
                        f0[k] = a * (1.0 - t) + b * t;
                    }
                }
                i = j;
            }
        }

        /// <summary>
        /// Soft-lift frames that are audible to WORLD but below the neural mel gate.
        /// True silence / stop closures stay down; quiet fricatives and soft voiced phones rise.
        /// </summary>
        public static void LiftQuietFrames(double[,] sp, double[,] ap, double[] f0 = null) {
            if (sp == null) {
                return;
            }
            int frames = sp.GetLength(0);
            int bins = sp.GetLength(1);
            if (frames < 1 || bins < 1) {
                return;
            }
            var energy = new double[frames];
            int audible = 0;
            double energySum = 0;
            for (int i = 0; i < frames; i++) {
                double e = 0;
                for (int c = 0; c < bins; c++) {
                    e += Math.Max(sp[i, c], SpFloor);
                }
                e /= bins;
                energy[i] = e;
                if (e > 1e-9) {
                    energySum += Math.Log(e);
                    audible++;
                }
            }
            if (audible < 4) {
                return;
            }
            // Geometric mean of audible frames as reference loudness.
            double refE = Math.Exp(energySum / audible);
            double floor = refE * 0.03;     // ~-30 dB relative
            double silence = refE * 1e-4;   // stop closures / rests stay below this
            for (int i = 0; i < frames; i++) {
                double e = energy[i];
                if (e <= silence || e >= floor) {
                    continue;
                }
                bool voiced = f0 != null && i < f0.Length && f0[i] > 0;
                // Soft sqrt lift — less aggressive than a hard gate inverse.
                double scale = Math.Sqrt(floor / Math.Max(e, SpFloor));
                // UV frames (fricatives): smaller cap so closures near the silence edge stay quiet.
                scale = Math.Min(scale, voiced ? 6.0 : 3.5);
                for (int c = 0; c < bins; c++) {
                    sp[i, c] = Math.Max(sp[i, c], SpFloor) * scale;
                }
                // Quiet consonants are usually noisy; nudge AP up so mel keeps breath/fricative.
                if (ap != null && !voiced) {
                    for (int c = 0; c < bins; c++) {
                        ap[i, c] = Math.Clamp(ap[i, c] + 0.06 * (scale - 1.0), 0.0, 1.0);
                    }
                }
            }
        }

        /// <summary>
        /// 5-tap log-SP smooth across frequency — removes residual harmonic ripples from
        /// pitch-band morphs that mel.onnx+neural otherwise render as layered partials.
        /// </summary>
        public static void SmoothLogSp(double[,] sp) {
            if (sp == null) {
                return;
            }
            int frames = sp.GetLength(0);
            int bins = sp.GetLength(1);
            if (bins < 5) {
                return;
            }
            var tmp = new double[bins];
            for (int i = 0; i < frames; i++) {
                for (int c = 0; c < bins; c++) {
                    tmp[c] = Math.Log(Math.Max(sp[i, c], SpFloor));
                }
                for (int c = 0; c < bins; c++) {
                    double acc = 0;
                    double wsum = 0;
                    for (int d = -2; d <= 2; d++) {
                        int j = c + d;
                        if (j < 0 || j >= bins) {
                            continue;
                        }
                        double w = d == 0 ? 0.35 : (Math.Abs(d) == 1 ? 0.225 : 0.1);
                        acc += w * tmp[j];
                        wsum += w;
                    }
                    sp[i, c] = Math.Exp(acc / wsum);
                }
            }
        }

        /// <summary>0=unvoiced F0 → continuous F0 + uv (1=unvoiced), NHVSing prep_f0.</summary>
        public static void PrepF0(float[] f0Raw, int offset, int length, out float[] cf0, out float[] uv) {
            cf0 = new float[length];
            uv = new float[length];
            var voicedIdx = new List<int>();
            var voicedVal = new List<float>();
            for (int i = 0; i < length; i++) {
                float v = f0Raw[offset + i];
                if (v > 0) {
                    voicedIdx.Add(i);
                    voicedVal.Add(v);
                    cf0[i] = v;
                    uv[i] = 0f;
                } else {
                    cf0[i] = 0f;
                    uv[i] = 1f;
                }
            }
            if (voicedIdx.Count == 0 || voicedIdx.Count == length) {
                return;
            }
            // Linear interpolate unvoiced gaps (and edges → nearest voiced).
            for (int i = 0; i < length; i++) {
                if (uv[i] < 0.5f) {
                    continue;
                }
                // Find surrounding voiced frames.
                int hi = 0;
                while (hi < voicedIdx.Count && voicedIdx[hi] < i) {
                    hi++;
                }
                if (hi == 0) {
                    cf0[i] = voicedVal[0];
                } else if (hi >= voicedIdx.Count) {
                    cf0[i] = voicedVal[voicedIdx.Count - 1];
                } else {
                    int i0 = voicedIdx[hi - 1];
                    int i1 = voicedIdx[hi];
                    float t = (i - i0) / (float)(i1 - i0);
                    cf0[i] = voicedVal[hi - 1] * (1f - t) + voicedVal[hi] * t;
                }
            }
        }

        static void ResampleToHop(
                double[] f0World,
                double[,] sp,
                double[,] ap,
                double worldFrameMs,
                int hop,
                int sampleRate,
                out float[] f0Out,
                out float[] spFlat,
                out float[] apFlat,
                out int frames) {
            int worldFrames = sp.GetLength(0);
            int spBins = sp.GetLength(1);
            double vocoderFrameMs = 1000.0 * hop / sampleRate;
            double durationMs = Math.Max(worldFrameMs, worldFrames * worldFrameMs);
            frames = Math.Max(1, (int)Math.Ceiling(durationMs / vocoderFrameMs));
            f0Out = new float[frames];
            spFlat = new float[frames * spBins];
            apFlat = new float[frames * spBins];

            for (int t = 0; t < frames; t++) {
                double worldPos = (t * vocoderFrameMs) / worldFrameMs;
                int i0 = Math.Clamp((int)Math.Floor(worldPos), 0, worldFrames - 1);
                int i1 = Math.Min(worldFrames - 1, i0 + 1);
                double frac = worldFrames == 1 ? 0 : Math.Clamp(worldPos - i0, 0, 1);

                double f0a = f0World[i0];
                double f0b = f0World[i1];
                // Only mark UV when *both* neighbors are UV. The old OR-zero expanded every
                // V↔UV boundary to a full hop of silence and made NSF/NHV swallow onsets.
                if (f0a <= 0 && f0b <= 0) {
                    f0Out[t] = 0f;
                } else if (f0a <= 0) {
                    f0Out[t] = (float)f0b;
                } else if (f0b <= 0) {
                    f0Out[t] = (float)f0a;
                } else {
                    f0Out[t] = (float)((1.0 - frac) * f0a + frac * f0b);
                }

                int o = t * spBins;
                for (int c = 0; c < spBins; c++) {
                    double sa = Math.Max(sp[i0, c], SpFloor);
                    double sb = Math.Max(sp[i1, c], SpFloor);
                    spFlat[o + c] = (float)Math.Exp(
                        (1.0 - frac) * Math.Log(sa) + frac * Math.Log(sb));
                    apFlat[o + c] = (float)Math.Clamp(
                        (1.0 - frac) * ap[i0, c] + frac * ap[i1, c], 0.0, 1.0);
                }
            }
        }
    }
}
