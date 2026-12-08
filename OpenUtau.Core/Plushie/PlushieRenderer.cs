using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Plushie {
    public class PlushieRenderer : IRenderer {
        static readonly object lockObj = new object();
        static string lastNotifiedError;

        /// <summary>
        /// Expressions that Worldline.WorldSynthesis actually consumes for Plushie,
        /// plus dynamics/pitch and DiffSinger-style voice color (CLR + clXX).
        /// Classic-only flags (VEL/MOD/...) stay unsupported without oto/resampler.
        /// </summary>
        static readonly HashSet<string> supportedExp = new HashSet<string> {
            Format.Ustx.DYN,
            Format.Ustx.PITD,
            Format.Ustx.CLR,
            Format.Ustx.GENC,
            Format.Ustx.BREC,
            Format.Ustx.TENC,
            Format.Ustx.VOIC,
        };

        const string VoiceColorHeader = DiffSinger.DiffSingerUtils.VoiceColorHeader;
        const int PitchInterval = 5;
        const double AttackMs = 10;
        const double ReleaseMs = 60;

        readonly string rendererId;

        public PlushieRenderer() : this(Renderers.PLUSHIE_WORLDLINE) { }

        public PlushieRenderer(string rendererId) {
            this.rendererId = string.IsNullOrEmpty(rendererId)
                ? Renderers.PLUSHIE_WORLDLINE
                : rendererId;
        }

        public USingerType SingerType => USingerType.Plushie;
        public bool SupportsRenderPitch => false;
        public bool SupportsPhonemeEnvelope => false;
        public string ExpressionGraphSlot => Renderers.PLUSHIE;

        public bool SupportsExpression(UExpressionDescriptor descriptor) {
            return supportedExp.Contains(descriptor.abbr) ||
                (descriptor.abbr.StartsWith(VoiceColorHeader)
                 && int.TryParse(descriptor.abbr.Substring(2), out _));
        }

        public bool IsVoiceColorCurve(string abbr, out int subBankId) {
            subBankId = 0;
            if (abbr.StartsWith(VoiceColorHeader) && int.TryParse(abbr.Substring(2), out subBankId)) {
                subBankId -= 1;
                return true;
            }
            return false;
        }

        public RenderResult Layout(RenderPhrase phrase) {
            return new RenderResult() {
                leadingMs = phrase.leadingMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = phrase.durationMs + phrase.leadingMs,
            };
        }

        public Task<RenderResult> Render(
                RenderPhrase phrase,
                Progress progress,
                int trackNo,
                CancellationTokenSource cancellation,
                bool isPreRender = false,
                RenderPhraseEvents? renderEvents = null) {
            return Task.Run(() => {
                lock (lockObj) {
                    var result = Layout(phrase);
                    string progressInfo = $"Track {trackNo + 1}: {rendererId} \"{phrase.phones[0].phoneme}\"";
                    progress.Complete(0, progressInfo);
                    if (cancellation.IsCancellationRequested) {
                        return result;
                    }
                    try {
                        result.samples = Synthesize(phrase, result);
                        if (result.samples != null) {
                            Renderers.ApplyDynamics(phrase, result);
                        }
                    } catch (Exception e) {
                        Log.Error(e, "Plushie render failed ({Renderer})", rendererId);
                        result.samples = Array.Empty<float>();
                        string msg = $"Plushie {rendererId}: {e.Message}";
                        if (!string.Equals(lastNotifiedError, msg, StringComparison.Ordinal)) {
                            lastNotifiedError = msg;
                            DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(msg, e));
                        }
                    }
                    progress.Complete(phrase.phones.Length, progressInfo);
                    return result;
                }
            });
        }

        float[] Synthesize(RenderPhrase phrase, RenderResult layout) {
            if (phrase.singer is not PlushieSinger singer || singer.Bank == null) {
                return Array.Empty<float>();
            }
            var bank = singer.Bank;
            int fs = bank.SampleRate > 0 ? bank.SampleRate : 44100;
            double framePeriod = bank.FramePeriodMs > 0 ? bank.FramePeriodMs : 5.0;
            int fftSize = bank.FftSize > 0 ? bank.FftSize : 2048;
            int spBins = bank.SpBins > 0 ? bank.SpBins : fftSize / 2 + 1;

            double startMs = layout.positionMs - layout.leadingMs;
            double endMs = startMs + layout.estimatedLengthMs;
            int totalFrames = Math.Max(2, (int)Math.Ceiling((endMs - startMs) / framePeriod));

            var spans = phrase.phones.Select(p => (
                phone: p.phoneme,
                t0: p.positionMs,
                t1: p.positionMs + p.durationMs
            )).ToArray();
            var t0Ms = spans.Select(s => s.t0).ToArray();
            var t1Ms = spans.Select(s => s.t1).ToArray();
            var fingerprints = PlushieLocalRetake.BuildPhoneFingerprints(phrase);
            ulong scopeKey = PlushieLocalRetake.BuildScopeKey(phrase, rendererId);

            // Mix / dynamics always use 44.1 kHz PCM (Worldline may resample up).
            const int outFs = 44100;
            bool[] frameMask = null;
            float[] previousSamples = null;
            bool partial = false;
            int expectLen = ExpectedSampleCount(layout, outFs);
            if (PlushieLocalRetake.TryGet(scopeKey, out var prev)
                && prev.samples != null
                && prev.samples.Length > 0) {
                var dirty = PlushieLocalRetake.BuildDirtyPhones(
                    prev, fingerprints, t0Ms, t1Ms, totalFrames, framePeriod);
                if (dirty != null && dirty.Count == 0
                    && Math.Abs(prev.samples.Length - expectLen) <= outFs / 50) {
                    // Nothing changed — reuse previous waveform.
                    return (float[])prev.samples.Clone();
                }
                if (dirty != null && dirty.Count > 0) {
                    frameMask = PlushieLocalRetake.BuildFrameMask(
                        dirty, t0Ms, t1Ms, startMs, framePeriod, totalFrames);
                    if (prev.samples.Length == expectLen && frameMask.Any(x => x) && !frameMask.All(x => x)) {
                        previousSamples = prev.samples;
                        partial = true;
                    } else {
                        frameMask = null; // length mismatch → full retake
                    }
                }
            }

            var predicted = SynthesizeCore(
                phrase, layout, singer, bank, spans, fs, framePeriod, fftSize, spBins,
                startMs, totalFrames, frameMask);

            float[] result = predicted;
            if (partial && previousSamples != null && predicted.Length == previousSamples.Length) {
                result = PlushieLocalRetake.HardComposeSamples(
                    previousSamples, predicted, frameMask, framePeriod, outFs);
            }

            PlushieLocalRetake.Set(scopeKey, new PlushieRetakeState(
                (float[])result.Clone(),
                outFs,
                framePeriod,
                totalFrames,
                fingerprints,
                t0Ms,
                t1Ms));
            return result;
        }

        static int ExpectedSampleCount(RenderResult layout, int fs) {
            return Math.Max(1, (int)Math.Ceiling(layout.estimatedLengthMs / 1000.0 * fs));
        }

        float[] SynthesizeCore(
                RenderPhrase phrase,
                RenderResult layout,
                PlushieSinger singer,
                PlushieBank bank,
                (string phone, double t0, double t1)[] spans,
                int fs,
                double framePeriod,
                int fftSize,
                int spBins,
                double startMs,
                int totalFrames,
                bool[] frameMask) {
            var f0 = new double[totalFrames];
            var pitchHz = new double[totalFrames];
            var sp = new double[totalFrames, Math.Max(1, spBins)];
            var ap = new double[totalFrames, Math.Max(1, spBins)];
            bool any = false;

            int pitchStartTick = phrase.position - phrase.pitchLeading;
            for (int i = 0; i < totalFrames; i++) {
                if (frameMask != null && !frameMask[i]) {
                    continue;
                }
                double posMs = startMs + i * framePeriod;
                int ticks = phrase.timeAxis.MsPosToTickPos(posMs) - pitchStartTick;
                int index = Math.Clamp(ticks / PitchInterval, 0, phrase.pitches.Length - 1);
                pitchHz[i] = MusicMath.ToneToFreq(phrase.pitches[index] * 0.01);
                f0[i] = pitchHz[i];
            }

            var locked = new PlushiePhonemePrototype[spans.Length];
            var clrColorIds = new string[spans.Length];
            for (int pi = 0; pi < spans.Length; pi++) {
                bank.TryResolvePrimary(spans[pi].phone, out locked[pi]);
                string suffix = phrase.phones[pi].suffix;
                clrColorIds[pi] = bank.ColorIdFromSuffix(suffix);
            }
            var colorAmounts = SampleVoiceColorAmounts(phrase, singer, totalFrames, framePeriod);
            var colorIdBySubbank = BuildColorIdBySubbank(bank, singer);
            string backend = ResolveBackend(bank);

            for (int i = 0; i < totalFrames; i++) {
                if (frameMask != null && !frameMask[i]) {
                    continue;
                }
                double posMs = startMs + i * framePeriod;
                int spanIdx = -1;
                for (int pi = 0; pi < spans.Length; pi++) {
                    if (posMs >= spans[pi].t0 && posMs < spans[pi].t1) {
                        spanIdx = pi;
                        break;
                    }
                }
                if (spanIdx < 0) {
                    f0[i] = 0;
                    continue;
                }
                var span = spans[spanIdx];
                var proto = locked[spanIdx];
                if (proto == null) {
                    f0[i] = 0;
                    continue;
                }
                any = true;
                double dur = Math.Max(framePeriod, span.t1 - span.t0);
                double u = Math.Clamp((posMs - span.t0) / dur, 0.0, 1.0);
                if (proto.Type is "silence") {
                    f0[i] = 0;
                } else if (PlushieBank.EnableStopReleaseTemplates
                           && !proto.Stretch
                           && proto.ReleaseFraction > 0.05) {
                    double rel = Math.Clamp(proto.ReleaseFraction, 0.15, 0.6);
                    if (u < 1.0 - rel || proto.Unvoiced) {
                        f0[i] = 0;
                    }
                } else if (proto.Unvoiced) {
                    f0[i] = 0;
                }
                SamplePhoneFrame(
                    bank, span.phone, proto, clrColorIds[spanIdx], colorAmounts, colorIdBySubbank, i,
                    pitchHz[i], u, spBins, out var spRow, out var apRow);
                var rp = phrase.phones[spanIdx];
                if (!string.IsNullOrWhiteSpace(rp.blendPhoneme) && rp.blendWeight > 0
                    && bank.TryResolvePrimary(rp.blendPhoneme, out var blendProto)
                    && blendProto != null) {
                    double w = Math.Clamp(rp.blendWeight, 0, 100) / 100.0;
                    SamplePhoneFrame(
                        bank, rp.blendPhoneme, blendProto, clrColorIds[spanIdx],
                        colorAmounts, colorIdBySubbank, i,
                        pitchHz[i], u, spBins, out var spB, out var apB);
                    for (int c = 0; c < spBins; c++) {
                        double logA = Math.Log(Math.Max(spRow[c], 1e-12));
                        double logB = Math.Log(Math.Max(spB[c], 1e-12));
                        spRow[c] = Math.Exp(logA + w * (logB - logA));
                        apRow[c] = Math.Clamp(apRow[c] + w * (apB[c] - apRow[c]), 0.0, 1.0);
                    }
                }
                for (int c = 0; c < spBins; c++) {
                    sp[i, c] = spRow[c];
                    ap[i, c] = apRow[c];
                }
            }

            return SynthesizeWithBackend(
                phrase, layout, singer, bank, spans, locked, clrColorIds,
                colorAmounts, colorIdBySubbank, pitchHz, f0, sp, ap,
                startMs, framePeriod, totalFrames, spBins, fftSize, fs, any, backend,
                frameMask);
        }

        float[] SynthesizeWithBackend(
                RenderPhrase phrase,
                RenderResult layout,
                PlushieSinger singer,
                PlushieBank bank,
                (string phone, double t0, double t1)[] spans,
                PlushiePhonemePrototype[] locked,
                string[] clrColorIds,
                float[,] colorAmounts,
                string[] colorIdBySubbank,
                double[] pitchHz,
                double[] f0,
                double[,] sp,
                double[,] ap,
                double startMs,
                double framePeriod,
                int totalFrames,
                int spBins,
                int fftSize,
                int fs,
                bool any,
                string backend,
                bool[] frameMask = null) {
            bool neural = backend is "nsf" or "nhv";
            double residualGain = neural ? 0.55 : 1.0;
            double residualClamp = neural ? 1.25 : 99.0;
            double residualFloorLog = neural ? 1.0 : 99.0;
            ApplyTransitions(
                bank, spans, locked, clrColorIds, pitchHz, startMs, framePeriod, totalFrames, spBins, sp, ap,
                residualGain, residualClamp, residualFloorLog);

            if (!any) {
                int n = ExpectedSampleCount(layout, 44100);
                return n > 0 ? new float[n] : Array.Empty<float>();
            }

            if (neural) {
                PlushieWorldMel.FillShortUvGaps(f0, maxGap: 3);
                PlushieWorldMel.LiftQuietFrames(sp, ap, f0);
                PlushieWorldMel.SmoothLogSp(sp);
            }

            var gender = SampleCurve(phrase, phrase.gender, 0.5, totalFrames, framePeriod, x => 0.5 + 0.005 * x);
            var tension = SampleCurve(phrase, phrase.tension, 0.5, totalFrames, framePeriod, x => 0.5 + 0.005 * x);
            var breathiness = SampleCurve(phrase, phrase.breathiness, 0.5, totalFrames, framePeriod, x => 0.5 + 0.005 * x);
            var voicing = SampleCurve(phrase, phrase.voicing, 1.0, totalFrames, framePeriod, x => 0.01 * x);

            bool partial = frameMask != null && frameMask.Any(x => x) && !frameMask.All(x => x);
            if (!partial) {
                return VocodeFull(
                    singer, bank, backend, f0, sp, ap, gender, tension, breathiness, voicing,
                    framePeriod, fftSize, fs);
            }

            // Vocode only dirty frame islands; leave zeros elsewhere for HardCompose.
            int hop = Math.Max(1, (int)Math.Round(fs * framePeriod / 1000.0));
            int outLen = ExpectedSampleCount(layout, fs);
            if (fs != 44100) {
                outLen = ExpectedSampleCount(layout, 44100);
            }
            var composed = new float[outLen];
            int t = 0;
            while (t < totalFrames) {
                if (!frameMask[t]) {
                    t++;
                    continue;
                }
                int t0 = t;
                while (t < totalFrames && frameMask[t]) {
                    t++;
                }
                int nFrames = t - t0;
                if (nFrames < 2) {
                    continue;
                }
                var f0s = Slice1D(f0, t0, nFrames);
                var sps = Slice2D(sp, t0, nFrames);
                var aps = Slice2D(ap, t0, nFrames);
                var g = Slice1D(gender, t0, nFrames);
                var te = Slice1D(tension, t0, nFrames);
                var br = Slice1D(breathiness, t0, nFrames);
                var vo = Slice1D(voicing, t0, nFrames);
                float[] chunk = VocodeFull(
                    singer, bank, backend, f0s, sps, aps, g, te, br, vo,
                    framePeriod, fftSize, fs);
                int destFs = 44100;
                int destHop = Math.Max(1, (int)Math.Round(destFs * framePeriod / 1000.0));
                int destStart = Math.Min(t0 * destHop, composed.Length);
                int copy = Math.Min(chunk.Length, composed.Length - destStart);
                if (copy > 0) {
                    Array.Copy(chunk, 0, composed, destStart, copy);
                }
            }
            return composed;
        }

        static float[] VocodeFull(
                PlushieSinger singer,
                PlushieBank bank,
                string backend,
                double[] f0,
                double[,] sp,
                double[,] ap,
                double[] gender,
                double[] tension,
                double[] breathiness,
                double[] voicing,
                double framePeriod,
                int fftSize,
                int fs) {
            if (backend == "nsf") {
                return PlushieNsfSynth.Synthesize(singer, f0, sp, ap, framePeriod, fftSize);
            }
            if (backend == "nhv") {
                string nhvModel = string.IsNullOrWhiteSpace(bank?.NhvModel)
                    ? PlushieNhvModel.IdV33
                    : bank.NhvModel;
                return PlushieNhvSynth.Synthesize(singer, nhvModel, f0, sp, ap, framePeriod, fftSize);
            }
            float[] floats = PlushieWorldlineSynth.Synthesize(
                f0, sp, ap, framePeriod, fftSize, fs,
                gender, tension, breathiness, voicing);
            Wave.CorrectSampleScale(floats);
            ApplyFade(floats, fs);
            if (fs != 44100) {
                var signal = new NWaves.Signals.DiscreteSignal(fs, floats);
                signal = NWaves.Operations.Operation.Resample(signal, 44100);
                floats = signal.Samples;
            }
            return floats;
        }

        static double[] Slice1D(double[] src, int start, int count) {
            var dst = new double[count];
            Array.Copy(src, start, dst, 0, count);
            return dst;
        }

        static double[,] Slice2D(double[,] src, int startRow, int rows) {
            int cols = src.GetLength(1);
            var dst = new double[rows, cols];
            for (int r = 0; r < rows; r++) {
                for (int c = 0; c < cols; c++) {
                    dst[r, c] = src[startRow + r, c];
                }
            }
            return dst;
        }

        string ResolveBackend(PlushieBank bank) {
            if (rendererId == Renderers.PLUSHIE_NSF) {
                return "nsf";
            }
            if (rendererId == Renderers.PLUSHIE_NHV) {
                return "nhv";
            }
            if (rendererId == Renderers.PLUSHIE_WORLDLINE) {
                return "worldline";
            }
            if (bank?.IsMelFormat == true) {
                return "nhv";
            }
            var b = bank.Backend?.Trim().ToLowerInvariant() ?? "worldline";
            return b is "nsf" or "nhv" or "worldline" ? b : "worldline";
        }

        /// <summary>
        /// Soft join around each A|B boundary (incl. silence edges SV/VS/SC/CS):
        /// 1) Widen the window a bit past the stored template.
        /// 2) Build target = lerp(locked A/B steady) [+ residual].
        /// 3) Soft-overlay onto existing body with sin² (0 at edges → no edge seam).
        /// 4) Temporal smooth inside join frames.
        /// Returns join-frame mask (for pulse/EXE spectral overlay).
        /// </summary>
        static bool[] ApplyTransitions(
                PlushieBank bank,
                (string phone, double t0, double t1)[] spans,
                PlushiePhonemePrototype[] locked,
                string[] clrColorIds,
                double[] pitchHz,
                double startMs,
                double framePeriod,
                int totalFrames,
                int spBins,
                double[,] sp,
                double[,] ap,
                double residualGain = 1.0,
                double residualClamp = 99.0,
                double residualFloorLog = 99.0) {
            var joinMask = new bool[Math.Max(0, totalFrames)];
            if (spans.Length < 1 || totalFrames < 1) {
                return joinMask;
            }
            // Slightly longer than the baked ±40ms template → slower spectral morph.
            double defaultLeft = Math.Max(55.0, (bank.TransitionLeftMs > 0 ? bank.TransitionLeftMs : 40.0) * 1.4);
            double defaultRight = Math.Max(55.0, (bank.TransitionRightMs > 0 ? bank.TransitionRightMs : 40.0) * 1.4);
            // Silence edges get a bit more room for natural onset/offset gestures.
            double silenceLeft = Math.Max(defaultLeft, 70.0);
            double silenceRight = Math.Max(defaultRight, 70.0);
            var silenceProto = bank.SilencePrototype();

            for (int pi = 0; pi < spans.Length - 1; pi++) {
                var a = spans[pi];
                var b = spans[pi + 1];
                bool silA = IsSilencePhone(a.phone);
                bool silB = IsSilencePhone(b.phone);
                if (silA && silB) {
                    continue;
                }
                // Identical steady phones: keep the continuum — no residual join.
                if (PlushieBank.IsSkipSelfTransition(a.phone, b.phone)) {
                    continue;
                }
                var protoA = locked[pi] ?? (silA ? silenceProto : null);
                var protoB = locked[pi + 1] ?? (silB ? silenceProto : null);
                if (protoA == null || protoB == null) {
                    continue;
                }

                double boundary = a.t1;
                double f0A = SampleF0Near(pitchHz, startMs, framePeriod, totalFrames, boundary - framePeriod);
                double f0B = SampleF0Near(pitchHz, startMs, framePeriod, totalFrames, boundary + framePeriod);
                double leftCap = silA ? silenceLeft : defaultLeft;
                double rightCap = silB ? silenceRight : defaultRight;
                double leftFrac = silA ? 0.85 : 0.55;
                double rightFrac = silB ? 0.85 : 0.55;
                double leftMs = Math.Min(leftCap, Math.Max(8.0, (a.t1 - a.t0) * leftFrac));
                double rightMs = Math.Min(rightCap, Math.Max(8.0, (b.t1 - b.t0) * rightFrac));
                string joinColor = PreferJoinColor(clrColorIds, pi, pi + 1);
                ApplyOneJoin(
                    bank, a.phone, b.phone, protoA, protoB, f0A, f0B,
                    boundary, leftMs, rightMs,
                    startMs, framePeriod, totalFrames, spBins, sp, ap, joinMask,
                    residualGain, residualClamp, residualFloorLog, joinColor);
            }

            // Virtual silence → first phone (phrase onset).
            var first = spans[0];
            var firstProto = locked[0];
            if (!IsSilencePhone(first.phone) && firstProto != null) {
                double f0First = SampleF0Near(pitchHz, startMs, framePeriod, totalFrames, first.t0 + framePeriod);
                double rightMs = Math.Min(silenceRight, Math.Max(12.0, (first.t1 - first.t0) * 0.45));
                double leftMs = Math.Min(silenceLeft, Math.Max(12.0, rightMs));
                string onsetColor = PreferJoinColor(clrColorIds, 0, 0);
                ApplyOneJoin(
                    bank, "SP", first.phone, silenceProto, firstProto, 0, f0First,
                    first.t0, leftMs, rightMs,
                    startMs, framePeriod, totalFrames, spBins, sp, ap, joinMask,
                    residualGain, residualClamp, residualFloorLog, onsetColor);
            }

            // Last phone → virtual silence (phrase offset).
            var last = spans[spans.Length - 1];
            var lastProto = locked[spans.Length - 1];
            if (!IsSilencePhone(last.phone) && lastProto != null) {
                double f0Last = SampleF0Near(pitchHz, startMs, framePeriod, totalFrames, last.t1 - framePeriod);
                double leftMs = Math.Min(silenceLeft, Math.Max(12.0, (last.t1 - last.t0) * 0.45));
                double rightMs = Math.Min(silenceRight, Math.Max(12.0, leftMs));
                string offsetColor = PreferJoinColor(clrColorIds, spans.Length - 1, spans.Length - 1);
                ApplyOneJoin(
                    bank, last.phone, "SP", lastProto, silenceProto, f0Last, 0,
                    last.t1, leftMs, rightMs,
                    startMs, framePeriod, totalFrames, spBins, sp, ap, joinMask,
                    residualGain, residualClamp, residualFloorLog, offsetColor);
            }

            SmoothJoinFrames(sp, ap, joinMask, spBins);
            return joinMask;
        }

        static string PreferJoinColor(string[] clrColorIds, int idxA, int idxB) {
            if (clrColorIds == null || clrColorIds.Length == 0) {
                return null;
            }
            string b = (idxB >= 0 && idxB < clrColorIds.Length) ? clrColorIds[idxB] : null;
            if (!string.IsNullOrEmpty(b)) {
                return b;
            }
            string a = (idxA >= 0 && idxA < clrColorIds.Length) ? clrColorIds[idxA] : null;
            return string.IsNullOrEmpty(a) ? null : a;
        }

        /// <summary>
        /// Soft-overlay worldline A→B join audio onto per-phone pulse/EXE mix.
        /// Body stays macres/tn_fnds; only join islands are replaced with spectral morph.
        /// </summary>
        static void OverlaySpectralJoins(
                float[] mix,
                bool[] joinMask,
                double[] f0,
                double[] pitchHz,
                double[,] sp,
                double[,] ap,
                double startMs,
                double framePeriod,
                int totalFrames,
                int spBins,
                int fftSize,
                int fs,
                RenderResult layout) {
            if (mix == null || mix.Length == 0 || joinMask == null || joinMask.Length == 0) {
                return;
            }
            const int outFs = 44100;
            double phraseStartMs = layout.positionMs - layout.leadingMs;
            var gender = (double[])null;
            var tension = (double[])null;
            var breathiness = (double[])null;
            var voicing = (double[])null;

            int i = 0;
            while (i < totalFrames) {
                while (i < totalFrames && !joinMask[i]) {
                    i++;
                }
                if (i >= totalFrames) {
                    break;
                }
                int j = i;
                while (j < totalFrames && joinMask[j]) {
                    j++;
                }
                // Pad one frame so WORLD has context at island edges.
                int a = Math.Max(0, i - 1);
                int b = Math.Min(totalFrames, j + 1);
                int n = b - a;
                if (n < 2) {
                    i = j;
                    continue;
                }

                var f0s = new double[n];
                var sps = new double[n, spBins];
                var aps = new double[n, spBins];
                for (int k = 0; k < n; k++) {
                    int fi = a + k;
                    // Prefer ungated phrase pitch so joins stay in tune.
                    double hz = pitchHz != null && fi < pitchHz.Length ? pitchHz[fi] : 0;
                    if (hz <= 0 && f0 != null && fi < f0.Length) {
                        hz = f0[fi];
                    }
                    f0s[k] = hz > 0 ? hz : 0;
                    for (int c = 0; c < spBins; c++) {
                        sps[k, c] = sp[fi, c];
                        aps[k, c] = ap[fi, c];
                    }
                }
                gender ??= Enumerable.Repeat(0.5, n).ToArray();
                tension ??= Enumerable.Repeat(0.5, n).ToArray();
                breathiness ??= Enumerable.Repeat(0.5, n).ToArray();
                voicing ??= Enumerable.Repeat(1.0, n).ToArray();
                if (gender.Length != n) {
                    gender = Enumerable.Repeat(0.5, n).ToArray();
                    tension = Enumerable.Repeat(0.5, n).ToArray();
                    breathiness = Enumerable.Repeat(0.5, n).ToArray();
                    voicing = Enumerable.Repeat(1.0, n).ToArray();
                }

                double[] synth;
                try {
                    synth = Worldline.WorldSynthesis(
                        f0s, sps, false, spBins, aps, false, fftSize, framePeriod, fs,
                        gender, tension, breathiness, voicing);
                } catch (Exception e) {
                    Log.Warning(e, "Plushie spectral join synth failed");
                    i = j;
                    continue;
                }
                if (synth == null || synth.Length == 0) {
                    i = j;
                    continue;
                }

                float[] join = new float[synth.Length];
                for (int s = 0; s < synth.Length; s++) {
                    join[s] = (float)synth[s];
                }
                Wave.CorrectSampleScale(join);
                if (fs != outFs) {
                    var signal = new NWaves.Signals.DiscreteSignal(fs, join);
                    signal = NWaves.Operations.Operation.Resample(signal, outFs);
                    join = signal.Samples;
                }

                double regionStartMs = startMs + a * framePeriod;
                int dst0 = (int)Math.Round((regionStartMs - phraseStartMs) * outFs / 1000.0);
                double joinDurMs = Math.Max(framePeriod, (j - i) * framePeriod);
                double join0Ms = startMs + i * framePeriod;

                for (int s = 0; s < join.Length; s++) {
                    int dst = dst0 + s;
                    if (dst < 0 || dst >= mix.Length) {
                        continue;
                    }
                    double ms = regionStartMs + s * 1000.0 / outFs;
                    double u = (ms - join0Ms) / joinDurMs;
                    if (u < 0 || u > 1) {
                        continue;
                    }
                    double w = Math.Sin(Math.PI * u);
                    w *= w; // sin² — 0 at edges, 1 at center
                    mix[dst] = (float)(mix[dst] * (1.0 - w) + join[s] * w);
                }
                i = j;
            }
        }

        static double SampleF0Near(
                double[] pitchHz, double startMs, double framePeriod, int totalFrames, double posMs) {
            if (pitchHz == null || pitchHz.Length == 0 || totalFrames < 1) {
                return 0;
            }
            int i = (int)Math.Round((posMs - startMs) / framePeriod);
            i = Math.Clamp(i, 0, Math.Min(totalFrames, pitchHz.Length) - 1);
            return pitchHz[i];
        }

        static void ApplyOneJoin(
                PlushieBank bank,
                string phoneA,
                string phoneB,
                PlushiePhonemePrototype protoA,
                PlushiePhonemePrototype protoB,
                double f0A,
                double f0B,
                double boundary,
                double leftMs,
                double rightMs,
                double startMs,
                double framePeriod,
                int totalFrames,
                int spBins,
                double[,] sp,
                double[,] ap,
                bool[] joinMask,
                double residualGain = 1.0,
                double residualClamp = 99.0,
                double residualFloorLog = 99.0,
                string preferredColorId = null) {
            double win0 = boundary - leftMs;
            double win1 = boundary + rightMs;
            double winDur = Math.Max(framePeriod, win1 - win0);

            // Prefer residual matching join F0 when pitch-band trajectories exist.
            double joinF0 = 0;
            if (f0A > 0 && f0B > 0) {
                joinF0 = Math.Sqrt(f0A * f0B);
            } else if (f0A > 0) {
                joinF0 = f0A;
            } else if (f0B > 0) {
                joinF0 = f0B;
            }
            bool hasTraj = bank.TryGetTransition(phoneA, phoneB, joinF0, preferredColorId, out var traj)
                && traj != null && traj.Frames > 1;
            bool residual = hasTraj && traj.IsResidual;
            double[] trajHeadSp = null, trajHeadAp = null, trajTailSp = null, trajTailAp = null;
            if (hasTraj && !residual) {
                SampleTrajectory(traj, 0.0, spBins, out trajHeadSp, out trajHeadAp);
                SampleTrajectory(traj, 1.0, spBins, out trajTailSp, out trajTailAp);
            }
            // Pitch-morph steadies so join anchors match the soft-blended body.
            PlushieBank.SampleSteadyBlended(protoA, f0A, spBins, out var steadyASp, out var steadyAAp);
            PlushieBank.SampleSteadyBlended(protoB, f0B, spBins, out var steadyBSp, out var steadyBAp);

            int i0 = Math.Max(0, (int)Math.Floor((win0 - startMs) / framePeriod));
            int i1 = Math.Min(totalFrames, (int)Math.Ceiling((win1 - startMs) / framePeriod));
            var joinSp = new double[spBins];
            var joinAp = new double[spBins];
            for (int i = i0; i < i1; i++) {
                double posMs = startMs + i * framePeriod;
                double u = Math.Clamp((posMs - win0) / winDur, 0.0, 1.0);
                double us = u * u * (3.0 - 2.0 * u); // smoothstep
                double wB = 0.5 - 0.5 * Math.Cos(Math.PI * us);
                double wA = 1.0 - wB;
                // Soft overlay: keep painted body at window edges (kills edge seams).
                double overlay = Math.Sin(Math.PI * us);
                overlay *= overlay;

                if (hasTraj && residual) {
                    SampleTrajectory(traj, us, spBins, out double[] rsp, out double[] rap);
                    for (int c = 0; c < spBins; c++) {
                        double sa = c < steadyASp.Length ? steadyASp[c] : 1e-12;
                        double sb = c < steadyBSp.Length ? steadyBSp[c] : 1e-12;
                        double aa = c < steadyAAp.Length ? steadyAAp[c] : 1.0;
                        double ab = c < steadyBAp.Length ? steadyBAp[c] : 1.0;
                        double baseLog = wA * Math.Log(Math.Max(sa, 1e-12))
                            + wB * Math.Log(Math.Max(sb, 1e-12));
                        double r = Math.Clamp(rsp[c] * residualGain, -residualClamp, residualClamp);
                        double joinLog = baseLog + r;
                        // Keep neural joins from collapsing into mel silence.
                        if (residualFloorLog < 90.0) {
                            joinLog = Math.Max(joinLog, baseLog - residualFloorLog);
                        }
                        joinSp[c] = Math.Exp(joinLog);
                        double rapClamped = Math.Clamp(rap[c] * residualGain, -0.35, 0.35);
                        joinAp[c] = Math.Clamp(wA * aa + wB * ab + rapClamped, 0.0, 1.0);
                    }
                } else if (hasTraj) {
                    double trajW = Math.Sin(Math.PI * us);
                    trajW *= trajW;
                    SampleTrajectory(traj, us, spBins, out double[] tsp, out double[] tap);
                    for (int c = 0; c < spBins; c++) {
                        double sa = c < steadyASp.Length ? steadyASp[c] : 1e-12;
                        double sb = c < steadyBSp.Length ? steadyBSp[c] : 1e-12;
                        double aa = c < steadyAAp.Length ? steadyAAp[c] : 1.0;
                        double ab = c < steadyBAp.Length ? steadyBAp[c] : 1.0;
                        double baseSp = Math.Exp(
                            wA * Math.Log(Math.Max(sa, 1e-12)) + wB * Math.Log(Math.Max(sb, 1e-12)));
                        double baseAp = Math.Clamp(wA * aa + wB * ab, 0.0, 1.0);
                        double th = c < trajHeadSp.Length ? trajHeadSp[c] : tsp[c];
                        double tt = c < trajTailSp.Length ? trajTailSp[c] : tsp[c];
                        double anchoredSp = Math.Exp(
                            Math.Log(Math.Max(tsp[c], 1e-12))
                            + wA * (Math.Log(Math.Max(sa, 1e-12)) - Math.Log(Math.Max(th, 1e-12)))
                            + wB * (Math.Log(Math.Max(sb, 1e-12)) - Math.Log(Math.Max(tt, 1e-12))));
                        double ah = c < trajHeadAp.Length ? trajHeadAp[c] : tap[c];
                        double at = c < trajTailAp.Length ? trajTailAp[c] : tap[c];
                        double anchoredAp = Math.Clamp(
                            tap[c] + wA * (aa - ah) + wB * (ab - at), 0.0, 1.0);
                        joinSp[c] = Math.Exp(
                            (1.0 - trajW) * Math.Log(Math.Max(baseSp, 1e-12))
                            + trajW * Math.Log(Math.Max(anchoredSp, 1e-12)));
                        joinAp[c] = Math.Clamp((1.0 - trajW) * baseAp + trajW * anchoredAp, 0.0, 1.0);
                    }
                } else {
                    for (int c = 0; c < spBins; c++) {
                        double sa = c < steadyASp.Length ? steadyASp[c] : 1e-12;
                        double sb = c < steadyBSp.Length ? steadyBSp[c] : 1e-12;
                        double aa = c < steadyAAp.Length ? steadyAAp[c] : 1.0;
                        double ab = c < steadyBAp.Length ? steadyBAp[c] : 1.0;
                        joinSp[c] = Math.Exp(
                            wA * Math.Log(Math.Max(sa, 1e-12)) + wB * Math.Log(Math.Max(sb, 1e-12)));
                        joinAp[c] = Math.Clamp(wA * aa + wB * ab, 0.0, 1.0);
                    }
                }

                for (int c = 0; c < spBins; c++) {
                    double existSp = Math.Max(sp[i, c], 1e-12);
                    double existAp = ap[i, c];
                    sp[i, c] = Math.Exp(
                        (1.0 - overlay) * Math.Log(existSp)
                        + overlay * Math.Log(Math.Max(joinSp[c], 1e-12)));
                    ap[i, c] = Math.Clamp((1.0 - overlay) * existAp + overlay * joinAp[c], 0.0, 1.0);
                }
                joinMask[i] = true;
            }
        }

        static void SampleTrajectory(
                PlushieTransition traj, double u, int spBins,
                out double[] spRow, out double[] apRow) {
            spRow = new double[spBins];
            apRow = new double[spBins];
            if (traj == null || traj.Frames < 1 || traj.Sp == null) {
                return;
            }
            u = Math.Clamp(u, 0.0, 1.0);
            double pos = u * (traj.Frames - 1);
            int i0 = (int)Math.Floor(pos);
            int i1 = Math.Min(traj.Frames - 1, i0 + 1);
            double frac = pos - i0;
            int bins = traj.SpBins;
            bool residual = traj.IsResidual;
            for (int c = 0; c < spBins && c < bins; c++) {
                double s0 = traj.Sp[i0 * bins + c];
                double s1 = traj.Sp[i1 * bins + c];
                double a0 = traj.Ap[i0 * bins + c];
                double a1 = traj.Ap[i1 * bins + c];
                if (residual) {
                    // Linear in residual_log_sp / residual_ap (may be negative).
                    spRow[c] = (1.0 - frac) * s0 + frac * s1;
                    apRow[c] = (1.0 - frac) * a0 + frac * a1;
                } else {
                    spRow[c] = Math.Exp(
                        (1.0 - frac) * Math.Log(Math.Max(s0, 1e-12))
                        + frac * Math.Log(Math.Max(s1, 1e-12)));
                    apRow[c] = Math.Clamp((1.0 - frac) * a0 + frac * a1, 0.0, 1.0);
                }
            }
        }

        /// <summary>3-tap log-SP / linear-AP smooth restricted to join frames.</summary>
        static void SmoothJoinFrames(double[,] sp, double[,] ap, bool[] joinMask, int spBins) {
            int n = joinMask.Length;
            if (n < 3) {
                return;
            }
            var spOut = new double[n, spBins];
            var apOut = new double[n, spBins];
            for (int i = 0; i < n; i++) {
                for (int c = 0; c < spBins; c++) {
                    spOut[i, c] = sp[i, c];
                    apOut[i, c] = ap[i, c];
                }
            }
            for (int i = 1; i < n - 1; i++) {
                if (!joinMask[i]) {
                    continue;
                }
                // Only smooth when neighbors are also in a join (or edge of join).
                bool left = joinMask[i - 1];
                bool right = joinMask[i + 1];
                if (!left && !right) {
                    continue;
                }
                double wl = left ? 0.25 : 0.0;
                double wr = right ? 0.25 : 0.0;
                double wc = 1.0 - wl - wr;
                for (int c = 0; c < spBins; c++) {
                    spOut[i, c] = Math.Exp(
                        wl * Math.Log(Math.Max(sp[i - 1, c], 1e-12))
                        + wc * Math.Log(Math.Max(sp[i, c], 1e-12))
                        + wr * Math.Log(Math.Max(sp[i + 1, c], 1e-12)));
                    apOut[i, c] = Math.Clamp(
                        wl * ap[i - 1, c] + wc * ap[i, c] + wr * ap[i + 1, c], 0.0, 1.0);
                }
            }
            for (int i = 0; i < n; i++) {
                if (!joinMask[i]) {
                    continue;
                }
                for (int c = 0; c < spBins; c++) {
                    sp[i, c] = spOut[i, c];
                    ap[i, c] = apOut[i, c];
                }
            }
        }

        static bool IsSilencePhone(string phone) => PlushieBank.IsSilenceName(phone);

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

        static double[] SampleCurve(
                RenderPhrase phrase, float[] curve, double defaultValue,
                int length, double frameMs, Func<double, double> convert) {
            var result = new double[length];
            if (curve == null) {
                Array.Fill(result, defaultValue);
                return result;
            }
            for (int i = 0; i < length; i++) {
                double posMs = phrase.positionMs - phrase.leadingMs + i * frameMs;
                int ticks = phrase.timeAxis.MsPosToTickPos(posMs) - (phrase.position - phrase.pitchLeading);
                int index = Math.Max(0, ticks / PitchInterval);
                if (index < curve.Length) {
                    result[i] = convert(curve[index]);
                } else {
                    result[i] = defaultValue;
                }
            }
            return result;
        }

        static void ApplyFade(float[] samples, int fs) {
            int attack = Math.Max(1, (int)(AttackMs / 1000.0 * fs));
            int release = Math.Max(1, (int)(ReleaseMs / 1000.0 * fs));
            attack = Math.Min(attack, samples.Length / 2);
            release = Math.Min(release, samples.Length / 2);
            for (int i = 0; i < attack; i++) {
                samples[i] *= (float)i / attack;
            }
            for (int i = 0; i < release; i++) {
                samples[samples.Length - 1 - i] *= (float)i / release;
            }
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) => null;

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            var result = new List<UExpressionDescriptor> {
                new UExpressionDescriptor("gender (curve)", Format.Ustx.GENC, -100, 100, 0) {
                    type = UExpressionType.Curve,
                },
                new UExpressionDescriptor("breathiness (curve)", Format.Ustx.BREC, -100, 100, 0) {
                    type = UExpressionType.Curve,
                },
                new UExpressionDescriptor("tension (curve)", Format.Ustx.TENC, -100, 100, 0) {
                    type = UExpressionType.Curve,
                },
                new UExpressionDescriptor("voicing (curve)", Format.Ustx.VOIC, 0, 100, 100) {
                    type = UExpressionType.Curve,
                },
            };
            if (singer?.Subbanks != null && singer.Subbanks.Count > 0) {
                float voiceColorCeiling = Preferences.GetVoiceColorCurveMax();
                float voiceColorMin = Math.Min(0f, voiceColorCeiling);
                float voiceColorMax = Math.Max(0f, voiceColorCeiling);
                result.AddRange(Enumerable.Zip(
                    singer.Subbanks,
                    Enumerable.Range(1, singer.Subbanks.Count),
                    (subbank, index) => new UExpressionDescriptor {
                        name = $"voice color {subbank.Color}",
                        abbr = VoiceColorHeader + index.ToString("D2"),
                        type = UExpressionType.Curve,
                        min = voiceColorMin,
                        max = voiceColorMax,
                        defaultValue = 0,
                        isFlag = false,
                    }));
            }
            return result.ToArray();
        }

        /// <summary>
        /// Per-frame amounts for each subbank (curve%/100), DiffSinger-compatible.
        /// Index matches singer.Subbanks; cl01 → [0], cl02 → [1], …
        /// </summary>
        float[,] SampleVoiceColorAmounts(
                RenderPhrase phrase, PlushieSinger singer, int totalFrames, double framePeriod) {
            int nSub = singer.Subbanks?.Count ?? 0;
            var amounts = new float[totalFrames, Math.Max(1, nSub)];
            if (nSub == 0 || phrase.curves == null) {
                return amounts;
            }
            foreach (var curve in phrase.curves) {
                if (!IsVoiceColorCurve(curve.Item1, out int subBankId) || subBankId < 0 || subBankId >= nSub) {
                    continue;
                }
                var sampled = SampleCurve(phrase, curve.Item2, 0, totalFrames, framePeriod, x => x * 0.01);
                for (int i = 0; i < totalFrames; i++) {
                    amounts[i, subBankId] += (float)sampled[i];
                }
            }
            return amounts;
        }

        /// <summary>
        /// CLR picks a color pack; clXX curves blend standard↔colors in log-SP.
        /// Applies to any phone present in the color pack (vowels + shade consonants).
        /// </summary>
        static string[] BuildColorIdBySubbank(PlushieBank bank, PlushieSinger singer) {
            int n = singer.Subbanks?.Count ?? 0;
            var ids = new string[n];
            for (int i = 0; i < n; i++) {
                ids[i] = bank.ColorIdFromSuffix(singer.Subbanks[i].Suffix);
            }
            return ids;
        }

        static void SamplePhoneFrame(
                PlushieBank bank,
                string phone,
                PlushiePhonemePrototype standard,
                string clrColorId,
                float[,] colorAmounts,
                string[] colorIdBySubbank,
                int frame,
                double f0Hz,
                double u,
                int spBins,
                out double[] spRow,
                out double[] apRow) {
            // Color packs may include vowels and selected consonants; missing keys stay standard.
            bool colorable = standard != null && bank.ColorIds != null && bank.ColorIds.Count > 0;
            if (!colorable) {
                PlushieBank.SampleContourBlended(standard, f0Hz, u, spBins, out spRow, out apRow);
                return;
            }

            int nSub = colorAmounts.GetLength(1);
            bool anyCurve = false;
            for (int s = 0; s < nSub; s++) {
                if (Math.Abs(colorAmounts[frame, s]) >= 1e-8f) {
                    anyCurve = true;
                    break;
                }
            }

            if (!anyCurve) {
                var active = standard;
                if (!string.IsNullOrEmpty(clrColorId)
                    && bank.TryResolveColor(clrColorId, phone, out var colored)
                    && colored != null) {
                    active = colored;
                }
                PlushieBank.SampleContourBlended(active, f0Hz, u, spBins, out spRow, out apRow);
                return;
            }

            // DiffSinger-style: out = base + Σ a_i * (color_i − base); a on standard is a no-op.
            PlushieBank.SampleContourBlended(standard, f0Hz, u, spBins, out spRow, out apRow);
            var logStd = new double[spBins];
            var apStd = new double[spBins];
            for (int c = 0; c < spBins; c++) {
                logStd[c] = Math.Log(Math.Max(spRow[c], 1e-12));
                apStd[c] = apRow[c];
            }
            for (int s = 0; s < nSub; s++) {
                float amount = colorAmounts[frame, s];
                if (Math.Abs(amount) < 1e-8f) {
                    continue;
                }
                string colorId = (colorIdBySubbank != null && s < colorIdBySubbank.Length)
                    ? colorIdBySubbank[s]
                    : null;
                if (colorId == null) {
                    continue;
                }
                if (!bank.TryResolveColor(colorId, phone, out var colored) || colored == null) {
                    continue;
                }
                PlushieBank.SampleContourBlended(colored, f0Hz, u, spBins, out var spC, out var apC);
                for (int c = 0; c < spBins; c++) {
                    double logC = Math.Log(Math.Max(spC[c], 1e-12));
                    logStd[c] += amount * (logC - Math.Log(Math.Max(spRow[c], 1e-12)));
                    apStd[c] += amount * (apC[c] - apRow[c]);
                }
            }
            for (int c = 0; c < spBins; c++) {
                spRow[c] = Math.Exp(logStd[c]);
                apRow[c] = Math.Clamp(apStd[c], 0.0, 1.0);
            }
        }

        public override string ToString() => rendererId;
    }
}