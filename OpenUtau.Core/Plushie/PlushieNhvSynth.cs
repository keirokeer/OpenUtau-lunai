using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Plushie {
    /// <summary>
    /// Plushie NHVSing path: WORLD (f0/sp/ap) → Worldline mel.onnx → NHVSing V3X ONNX.
    /// Mel is DiffSinger ln-mel (mel_base e); F0 is continuous with separate UV flag.
    /// </summary>
    static class PlushieNhvSynth {
        static readonly object sessionLock = new object();

        public static float[] Synthesize(
                PlushieSinger singer,
                string modelId,
                double[] f0World,
                double[,] sp,
                double[,] ap,
                double worldFrameMs,
                int fftSize) {
            var pack = PlushieNhvModel.ResolvePack(modelId);
            var session = PlushieNhvModel.GetSession(singer, pack.Id);

            PlushieWorldMel.Convert(
                f0World, sp, ap, worldFrameMs, fftSize,
                pack.HopSize, pack.SampleRate,
                out float[] f0Pad, out var melFull, out int frames,
                out int leftPadding, out int paddedLength);

            // Slice mel/f0 to the padded grid; NHV wants mel [B,T,128], f0/uv [B,1,T].
            int melBins = pack.MelBins;
            EnsureMelLayout(melFull, paddedLength, melBins, out float[] melFlat);

            PlushieWorldMel.PrepF0(f0Pad, 0, paddedLength, out float[] cf0, out float[] uv);

            var melTensor = new DenseTensor<float>(melFlat, new[] { 1, paddedLength, melBins });
            var f0Tensor = new DenseTensor<float>(cf0, new[] { 1, 1, paddedLength });
            var uvTensor = new DenseTensor<float>(uv, new[] { 1, 1, paddedLength });

            var inputs = new List<NamedOnnxValue> {
                NamedOnnxValue.CreateFromTensor("mel", melTensor),
                NamedOnnxValue.CreateFromTensor("f0", f0Tensor),
                NamedOnnxValue.CreateFromTensor("uv", uvTensor),
            };

            float[] samples;
            // CPU only — DML cannot run NHVSing Scan/Reshape graphs.
            lock (sessionLock) {
                using var results = session.Run(inputs);
                var wave = results.First(r => r.Name == "waveform").AsTensor<float>();
                samples = wave.ToArray();
            }

            int hop = pack.HopSize;
            int start = leftPadding * hop;
            int length = frames * hop;
            if (start + length > samples.Length) {
                length = Math.Max(0, samples.Length - start);
            }
            if (length <= 0) {
                Log.Warning("Plushie NHV produced empty audio (model={Model})", pack.Id);
                return Array.Empty<float>();
            }
            var trimmed = new float[length];
            Array.Copy(samples, start, trimmed, 0, length);

            int ease = Math.Min(trimmed.Length, hop);
            for (int i = 0; i < ease; ++i) {
                float a = (float)i / ease;
                trimmed[i] *= a;
                trimmed[trimmed.Length - ease + i] *= (float)(ease - i) / ease;
            }

            if (pack.SampleRate != 44100 && trimmed.Length > 0) {
                var signal = new NWaves.Signals.DiscreteSignal(pack.SampleRate, trimmed);
                signal = NWaves.Operations.Operation.Resample(signal, 44100);
                trimmed = signal.Samples;
            }
            return trimmed;
        }

        static void EnsureMelLayout(
                Tensor<float> mel, int frames, int melBins, out float[] flat) {
            // Expected [1, T, melBins]. Some graphs may emit [1, melBins, T].
            var dims = mel.Dimensions.ToArray();
            flat = new float[frames * melBins];
            if (dims.Length == 3 && dims[1] == frames && dims[2] == melBins) {
                var arr = mel.ToArray();
                Array.Copy(arr, flat, Math.Min(arr.Length, flat.Length));
                return;
            }
            if (dims.Length == 3 && dims[1] == melBins && dims[2] == frames) {
                var arr = mel.ToArray();
                for (int t = 0; t < frames; t++) {
                    for (int c = 0; c < melBins; c++) {
                        flat[t * melBins + c] = arr[c * frames + t];
                    }
                }
                return;
            }
            // Fallback: copy what we can.
            var raw = mel.ToArray();
            Array.Copy(raw, flat, Math.Min(raw.Length, flat.Length));
            Log.Warning(
                "Plushie NHV: unexpected mel shape [{Shape}], assumed [1,T,M]",
                string.Join(",", dims));
        }
    }
}
