using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Plushie {
    /// <summary>
    /// Plushie NSF path: WORLD (f0/sp/ap) → Worldline mel.onnx → pc-nsf HiFi-GAN.
    /// Same stack as Worldline-R2; keep the vocoder matched to mel.onnx.
    /// </summary>
    static class PlushieNsfSynth {
        const double SpFloor = 1e-12;
        static readonly object sessionLock = new object();
        static InferenceSession melSession;

        public static float[] Synthesize(
                PlushieSinger singer,
                double[] f0World,
                double[,] sp,
                double[,] ap,
                double worldFrameMs,
                int fftSize,
                string vocoderOverride = null) {
            var vocoder = PlushieVocoder.Get(singer, vocoderOverride);
            int spBins = sp.GetLength(1);
            if (spBins != fftSize / 2 + 1) {
                Log.Warning("Plushie NSF: sp bins {SpBins} != fft/2+1 {Expect}", spBins, fftSize / 2 + 1);
            }

            ResampleToVocoderHop(
                f0World, sp, ap, worldFrameMs,
                vocoder.hop_size, vocoder.sample_rate,
                out float[] f0, out float[] spFlat, out float[] apFlat, out int frames);

            // Worldline-R2 pads to a multiple of 16 with 4 frames of headroom.
            int paddedLength = frames + 8;
            paddedLength = (int)Math.Ceiling((paddedLength + 4) / 16.0) * 16;
            int leftPadding = 4;

            var f0Pad = new float[paddedLength];
            var spPad = new float[paddedLength * spBins];
            var apPad = new float[paddedLength * spBins];
            // Unvoiced head/tail; AP=1 (full aperiodicity) like WorldlineRenderer.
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
            Array.Copy(f0, 0, f0Pad, leftPadding, frames);
            Array.Copy(spFlat, 0, spPad, leftPadding * spBins, frames * spBins);
            Array.Copy(apFlat, 0, apPad, leftPadding * spBins, frames * spBins);

            var f0Tensor = new DenseTensor<float>(f0Pad, new[] { 1, paddedLength });
            var spTensor = new DenseTensor<float>(spPad, new[] { 1, paddedLength, spBins });
            var apTensor = new DenseTensor<float>(apPad, new[] { 1, paddedLength, spBins });

            Tensor<float> mel;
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

            var vocoderInputs = new List<NamedOnnxValue> {
                NamedOnnxValue.CreateFromTensor("mel", mel),
                NamedOnnxValue.CreateFromTensor("f0", f0Tensor),
            };

            float[] samples;
            using (Onnx.EnterDmlScope()) {
                lock (sessionLock) {
                    using var results = vocoder.session.Run(vocoderInputs);
                    samples = results.First().AsTensor<float>().ToArray();
                }
            }

            int hop = vocoder.hop_size;
            int start = leftPadding * hop;
            int length = frames * hop;
            if (start + length > samples.Length) {
                length = Math.Max(0, samples.Length - start);
            }
            var trimmed = new float[length];
            Array.Copy(samples, start, trimmed, 0, length);

            // Same short ease as Worldline-R2 (one hop). No extra 60ms release here —
            // that was dulling NSF vs Worldline.
            int ease = Math.Min(trimmed.Length, hop);
            for (int i = 0; i < ease; ++i) {
                float a = (float)i / ease;
                trimmed[i] *= a;
                trimmed[trimmed.Length - ease + i] *= (float)(ease - i) / ease;
            }

            if (vocoder.sample_rate != 44100 && trimmed.Length > 0) {
                var signal = new NWaves.Signals.DiscreteSignal(vocoder.sample_rate, trimmed);
                signal = NWaves.Operations.Operation.Resample(signal, 44100);
                trimmed = signal.Samples;
            }
            return trimmed;
        }

        static void ResampleToVocoderHop(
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
                // Match WorldMel: do not expand UV across V↔UV hop boundaries.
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
                    // Log-domain SP blend keeps formants sharper when downsampling 5ms → hop.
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
