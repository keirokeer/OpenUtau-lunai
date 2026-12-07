using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;
using NumSharp;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.DiffSinger {
    public class DiffSingerRenderer : IRenderer {
        const string VELC = DiffSingerUtils.VELC;
        const string ENE = DiffSingerUtils.ENE;
        const string PEXP = DiffSingerUtils.PEXP;
        const string VoiceColorHeader = DiffSingerUtils.VoiceColorHeader;

        static readonly HashSet<string> supportedExp = new HashSet<string>(){
            Format.Ustx.DYN,
            Format.Ustx.PITD,
            Format.Ustx.GENC,
            Format.Ustx.CLR,
            Format.Ustx.BREC,
            Format.Ustx.VOIC,
            Format.Ustx.TENC,
            Format.Ustx.OPEC,
            VELC,
            ENE,
            PEXP,
            Format.Ustx.SHFC,
            DiffSingerUtils.VPIT,
            DiffSingerUtils.AF0Z,
        };

        private static readonly Dictionary<string, Func<float, float, float>> varianceDeltaFunctions =
            DiffSingerUtils.VarianceDeltaFunctions;

        /// <summary>
        /// Serializes DiffSinger render vs <see cref="DiffSingerSinger.FreeMemory"/> so a
        /// session cannot be disposed while another thread still holds a Run reference.
        /// </summary>
        internal static readonly object LifecycleLock = new object();
        static readonly object lockObj = LifecycleLock;

        public USingerType SingerType => USingerType.DiffSinger;

        public bool SupportsRenderPitch => true;

        public bool SupportsRealCurve => true;

        public bool SupportsPhonemeEnvelope => false;

        public bool IsVoiceColorCurve(string abbr, out int subBankId) {
            subBankId = 0;
            if (abbr.StartsWith(VoiceColorHeader) && int.TryParse(abbr.Substring(2), out subBankId)) {;
                subBankId -= 1;
                return true;
            } else {
                return false;
            }
        }

        public bool SupportsExpression(UExpressionDescriptor descriptor) {
            if (descriptor?.abbr == null) {
                return false;
            }
            return supportedExp.Contains(descriptor.abbr) ||
                (descriptor.abbr.StartsWith(VoiceColorHeader) && int.TryParse(descriptor.abbr.Substring(2), out int _));
        }

        //Calculate the Timing layout of the RenderPhrase, 
        //including the position of the phrase, 
        //the length of the head consonant, and the estimated total length
        public RenderResult Layout(RenderPhrase phrase) {
            var singer = phrase.singer as DiffSingerSinger;
            if (singer == null) {
                throw new InvalidDataException("Singer is not DiffSingerSinger.");
            }
            float headMs = DiffSingerUtils.GetHeadMs(phrase);
            float tailMs = DiffSingerUtils.GetTailMs(phrase);
            if (SmartMergeAudioTrim.NeedsTrim(phrase)) {
                var owned = SmartMergeAudioTrim.GetOwnedWindow(phrase, headMs, tailMs);
                return new RenderResult() {
                    leadingMs = owned.LeadingMs,
                    positionMs = phrase.positionMs,
                    estimatedLengthMs = owned.EstimatedLengthMs,
                };
            }
            return new RenderResult() {
                leadingMs = headMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = headMs + phrase.durationMs + tailMs,
            };
        }

        public (double HeadMs, double TailMs) PhrasePadding(USinger singer, IEnumerable<UPhoneme> phonemes) {
            var dsSinger = singer as DiffSingerSinger;
            if (dsSinger == null) {
                return (0, 0);
            }
            double frameMs = dsSinger.dsConfig.frameMs();
            return (DiffSingerUtils.GetHeadMs(frameMs), DiffSingerUtils.GetTailMs(frameMs));
        }

        /// <summary>
        /// Merging is opt-in (manual toggle or Smart merge): it changes how the model
        /// sees a passage, so it stays off unless the user enables it.
        /// Default gap rule matches <see cref="IRenderer.GapOverlapsPadding"/> (SP touch);
        /// effective extra gap comes from <see cref="DiffSingerMergePolicy"/>.
        /// </summary>
        public bool ShouldMergePhrases(UProject project, UTrack track, UPhoneme prev, UPhoneme next) {
            if (!DiffSingerMergePolicy.MergeEnabled || prev == null || next == null) {
                return false;
            }
            double gapMs = next.PositionMs - prev.EndMs;
            var (_, tailMs) = PhrasePadding(track.Singer, new[] { prev });
            var (headMs, _) = PhrasePadding(track.Singer, new[] { next });
            double extraMs = DiffSingerMergePolicy.ExtraGapSec * 1000.0;
            return gapMs < headMs + tailMs + extraMs;
        }

        public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender, RenderPhraseEvents? renderEvents = null) {
            var task = Task.Run(() => {
                lock (lockObj) {
                    // The static lock serializes DiffSinger renders; the DirectML scope additionally
                    // keeps them from overlapping pitch/variance work or session disposal.
                    using var dmlScope = Onnx.EnterDmlScope();
                    if (cancellation.IsCancellationRequested) {
                        return new RenderResult();
                    }
                    var result = Layout(phrase);

                    // calculate real depth
                    var singer = (DiffSingerSinger) phrase.singer;
                    double depth;
                    int steps = Preferences.Default.DiffSingerSteps;
                    if (singer.dsConfig.useVariableDepth) {
                        double maxDepth = singer.dsConfig.maxDepth;
                        if (maxDepth < 0) {
                            throw new InvalidDataException("Max depth is unset or is negative.");
                        }
                        depth = Math.Min(Preferences.Default.DiffSingerDepth, maxDepth);
                    } else {
                        depth = 1.0;
                    }
                    var wavName = Preferences.Default.DiffSingerAcousticFlatPitch
                        ? $"ds-{phrase.hash:x16}-depth{depth:f2}-steps{steps}-flatac"
                        : $"ds-{phrase.hash:x16}-depth{depth:f2}-steps{steps}";
                    wavName += ".wav";
                    var wavPath = Path.Join(PathManager.Inst.CachePath, wavName);
                    phrase.AddCacheFile(wavPath);
                    string progressInfo = $"Track {trackNo + 1}: {this} depth={depth:f2} steps={steps} \"{string.Join(" ", phrase.phones.Select(p => p.phoneme))}\"";
                    int progressDone = 0;
                    bool skipWavCache = DiffSingerAcousticRetake.HasPendingForceRetake(phrase);
                    if (!skipWavCache && File.Exists(wavPath)) {
                        try {
                            using (var waveStream = Wave.OpenFile(wavPath)) {
                                result.samples = Wave.GetSamples(waveStream.ToSampleProvider().ToMono(1, 0));
                            }
                        } catch (Exception e) {
                            Log.Error(e, "Failed to read cached render, re-rendering.");
                        }
                    }
                    if (result.samples == null) {
                        result.samples = InvokeDiffsinger(phrase, depth, steps, cancellation, progress, progressInfo, trackNo, out progressDone, renderEvents, out var waveformSamples);
                        result.waveformSamples = waveformSamples;
                        if (result.samples != null) {
                            Wave.WriteMono16Wav(wavPath, result.samples);
                        }
                    }
                    if (result.samples != null && SmartMergeAudioTrim.NeedsTrim(phrase)) {
                        // Cache stores full inference; trim+fade for owned MixPlanner window.
                        float fullHead = DiffSingerUtils.GetHeadMs(phrase);
                        float fullTail = DiffSingerUtils.GetTailMs(phrase);
                        double fullStartMs = SmartMergeAudioTrim.FullInferenceStartMs(phrase, fullHead);
                        result.samples = SmartMergeAudioTrim.TrimAndFade(
                            result.samples, phrase, fullHead, fullTail, fullStartMs);
                        if (result.waveformSamples != null) {
                            result.waveformSamples = SmartMergeAudioTrim.TrimAndFade(
                                result.waveformSamples, phrase, fullHead, fullTail, fullStartMs);
                        }
                        var owned = SmartMergeAudioTrim.GetOwnedWindow(phrase, fullHead, fullTail);
                        result.leadingMs = owned.LeadingMs;
                        result.estimatedLengthMs = owned.EstimatedLengthMs;
                    }
                    if (result.samples != null) {
                        Renderers.ApplyDynamics(phrase, result);
                        if (result.waveformSamples != null &&
                            !ReferenceEquals(result.waveformSamples, result.samples)) {
                            var waveResult = new RenderResult {
                                samples = result.waveformSamples,
                                leadingMs = result.leadingMs,
                                positionMs = result.positionMs,
                                estimatedLengthMs = result.estimatedLengthMs,
                            };
                            Renderers.ApplyDynamics(phrase, waveResult);
                            result.waveformSamples = waveResult.samples;
                        }
                    }
                    int phones = phrase.phones.Length;
                    if (progressDone < phones) {
                        progress.Complete(phones - progressDone, progressInfo);
                    }
                    return result;
                }
            });
            return task;
        }
        /*result format: 
        result.samples: Rendered audio, float[]
        leadingMs、positionMs、estimatedLengthMs: timeaxis layout in Ms, double
         */

        float[] InvokeDiffsinger(RenderPhrase phrase, double depth, int steps, CancellationTokenSource cancellation, Progress progress, string progressInfo, int trackNo, out int progressDone, RenderPhraseEvents? renderEvents, out float[]? waveformSamples) {
            waveformSamples = null;
            progressDone = 0;
            int done = 0;
            int phones = phrase.phones.Length;
            int stepVariance = phones / 3;
            int stepAcoustic = (phones - stepVariance) / 2;
            int stepVocoder = phones - stepVariance - stepAcoustic;
            void Advance(int n) {
                if (n <= 0) {
                    return;
                }
                progress.Complete(n, progressInfo);
                done += n;
            }

            var singer = phrase.singer as DiffSingerSinger;
            //Check if dsconfig.yaml is correct
            if(String.IsNullOrEmpty(singer.dsConfig.vocoder) ||
                String.IsNullOrEmpty(singer.dsConfig.acoustic) ||
                String.IsNullOrEmpty(singer.dsConfig.phonemes)){
                if(singer.Errors.Count > 0) {
                    throw new Exception(singer.Errors[0]);
                }
                throw new Exception("Invalid dsconfig.yaml. Please ensure that dsconfig.yaml contains keys \"vocoder\", \"acoustic\" and \"phonemes\".");
            }

            if (!singer.IsVocoderLoaded) {
                ReportDiffSingerStage(progress, trackNo, "progress.diffsinger.loading.vocoder");
            }
            var vocoder = singer.getVocoder();
            //mel specification validity checks
            //num_mel_bins must be a sane vocoder value. This is a hard-coded
            //upper bound (see DsVocoderConfig.MaxMelBins): voicebank authors
            //cannot override it. Not checking this lets a malformed vocoder
            //smuggle in a non-vocoder onnx model that requires an unusually
            //large mel tensor for inputs.
            if (vocoder.num_mel_bins < 1 || vocoder.num_mel_bins > DsVocoderConfig.MaxMelBins) {
                throw new Exception(
                    $"Vocoder num_mel_bins must be between 1 and {DsVocoderConfig.MaxMelBins}, but got {vocoder.num_mel_bins}");
            }
            if (singer.dsConfig.num_mel_bins < 1 || singer.dsConfig.num_mel_bins > DsVocoderConfig.MaxMelBins) {
                throw new Exception(
                    $"Acoustic model num_mel_bins must be between 1 and {DsVocoderConfig.MaxMelBins}, but got {singer.dsConfig.num_mel_bins}");
            }
            //mel base must be 10 or e
            if (vocoder.mel_base != "10" && vocoder.mel_base != "e") {
                throw new Exception(
                    $"Mel base must be \"10\" or \"e\", but got \"{vocoder.mel_base}\" from vocoder");
            }
            if (singer.dsConfig.mel_base != "10" && singer.dsConfig.mel_base != "e") {
                throw new Exception(
                    $"Mel base must be \"10\" or \"e\", but got \"{singer.dsConfig.mel_base}\" from acoustic model");
            }
            //mel scale must be slaney or htk
            if (vocoder.mel_scale != "slaney" && vocoder.mel_scale != "htk") {
                throw new Exception(
                    $"Mel scale must be \"slaney\" or \"htk\", but got \"{vocoder.mel_scale}\" from vocoder");
            }
            if (singer.dsConfig.mel_scale != "slaney" && singer.dsConfig.mel_scale != "htk") {
                throw new Exception(
                    $"Mel scale must be \"slaney\" or \"htk\", but got \"{singer.dsConfig.mel_scale}\" from acoustic model");
            }
            //mel specification matching checks
            if(vocoder.sample_rate != singer.dsConfig.sample_rate) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching sample rate ({vocoder.sample_rate} != {singer.dsConfig.sample_rate})");
            }
            if(vocoder.hop_size != singer.dsConfig.hop_size){
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching hop size ({vocoder.hop_size} != {singer.dsConfig.hop_size})");
            }
            if(vocoder.win_size != singer.dsConfig.win_size){
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching win size ({vocoder.win_size} != {singer.dsConfig.win_size})");
            }
            if(vocoder.fft_size != singer.dsConfig.fft_size){
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching FFT size ({vocoder.fft_size} != {singer.dsConfig.fft_size})");
            }
            if (vocoder.num_mel_bins != singer.dsConfig.num_mel_bins) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching mel bins ({vocoder.num_mel_bins} != {singer.dsConfig.num_mel_bins})");
            }
            if (Math.Abs(vocoder.mel_fmin - singer.dsConfig.mel_fmin) > 1e-5) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching fmin ({vocoder.mel_fmin} != {singer.dsConfig.mel_fmin})");
            }
            if (Math.Abs(vocoder.mel_fmax - singer.dsConfig.mel_fmax) > 1e-5) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching fmax ({vocoder.mel_fmax} != {singer.dsConfig.mel_fmax})");
            }
            // mismatching mel base can be transformed
            // if (vocoder.mel_base != singer.dsConfig.mel_base) {
            //     throw new Exception(
            //         $"Vocoder and acoustic model has mismatching mel base ({vocoder.mel_base} != {singer.dsConfig.mel_base})");
            // }
            if (vocoder.mel_scale != singer.dsConfig.mel_scale) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching mel scale ({vocoder.mel_scale} != {singer.dsConfig.mel_scale})");
            }

            if (!singer.IsAcousticSessionLoaded) {
                ReportDiffSingerStage(progress, trackNo, "progress.diffsinger.loading.acoustic");
            }
            var acousticModel = singer.getAcousticSession();
            var frameMs = vocoder.frameMs();
            var frameSec = frameMs / 1000;
            int headFrames = DiffSingerUtils.headFrames;
            int tailFrames = DiffSingerUtils.tailFrames;
            var result = Layout(phrase);
            //acoustic
            //mel = session.run(['mel'], {'tokens': tokens, 'durations': durations, 'f0': f0, 'speedup': speedup})[0]
            //tokens: phoneme index in the phoneme set
            //durations: phoneme duration in frames
            //f0: pitch curve in Hz by frame
            //speedup: Diffusion render speedup, int
            var segments = DiffSingerUtils.PaddedSegments(phrase, frameMs, headFrames, tailFrames);
            var tokens = segments
                .Select(segment => (Int64)singer.PhonemeTokenize(segment.Phoneme))
                .ToList();
            var durations = DiffSingerUtils.PaddedPhoneDurations(phrase, frameMs, headFrames, tailFrames)
                .ToList();
            int totalFrames = durations.Sum();
            Func<string, int?> tryBlendToken = p =>
                singer.TryPhonemeTokenize(p, out int tok) ? tok : null;
            var tokensArr = tokens.ToArray();
            var segmentPhoneIndexes = segments.Select(s => s.PhoneIndex).ToArray();
            var tokensB = DiffSingerPhonemeBlend.BuildTokensB(tokensArr, phrase.phones, segmentPhoneIndexes, tryBlendToken);
            var tokenBlendWeights = DiffSingerPhonemeBlend.BuildTokenBlendWeights(
                tokensArr, phrase.phones, segmentPhoneIndexes, tryBlendToken);
            var frameBlendWeights = DiffSingerPhonemeBlend.ExpandToFrames(tokenBlendWeights, durations);
            float[] f0Source = Preferences.Default.DiffSingerAcousticFlatPitch
                ? phrase.pitchesBeforeBend
                : phrase.pitches;
            float[] f0 = DiffSingerUtils.SampleCurve(phrase, phrase.pitches, 0, frameMs, totalFrames, headFrames, tailFrames, 
                x => MusicMath.ToneToFreq(x * 0.01))
                .Select(f => (float)f).ToArray();
            float[] acousticF0 = DiffSingerUtils.SampleCurve(phrase, f0Source, 0, frameMs, totalFrames, headFrames, tailFrames,
                x => MusicMath.ToneToFreq(x * 0.01))
                .Select(f => (float)f).ToArray();
            DiffSingerUnvoicedConsonantPatch.ApplyAcousticF0(phrase, durations, (float)frameMs, acousticF0);
            if (Preferences.Default.DiffSingerAcousticF0ZeroEnabled) {
                DiffSingerUtils.ApplyAcousticF0ZeroAmount(
                    acousticF0,
                    DiffSingerUtils.SampleCurve(
                        phrase, phrase.acousticF0Zero, 0, frameMs, totalFrames, headFrames, tailFrames, x => x));
            }
            float[] shiftedF0 = acousticF0.Zip(DiffSingerUtils.SampleCurve(phrase, phrase.toneShift, 0, frameMs, totalFrames,
                headFrames, tailFrames, x => x),
                (x, d) => x * (float) Math.Pow(2, d / 1200)).ToArray();
            float[] vocoderF0 = DiffSingerUtils.ApplyVocoderPitchCents(
                f0,
                DiffSingerUtils.SampleCurve(phrase, phrase.vocoderPitch, 0, frameMs, totalFrames,
                    headFrames, tailFrames, x => x));

            var acousticInputs = new List<NamedOnnxValue>();
            acousticInputs.Add(NamedOnnxValue.CreateFromTensor("tokens",
                new DenseTensor<long>(tokens.ToArray(), new int[] { tokens.Count },false)
                .Reshape(new int[] { 1, tokens.Count })));
            acousticInputs.Add(NamedOnnxValue.CreateFromTensor("durations",
                new DenseTensor<long>(durations.Select(x=>(long)x).ToArray(), new int[] { durations.Count }, false)
                .Reshape(new int[] { 1, durations.Count })));
            var f0Tensor = new DenseTensor<float>(acousticF0, new int[] { acousticF0.Length })
                .Reshape(new int[] { 1, acousticF0.Length });
            if (vocoder.pitch_controllable) {
                var shiftedF0Tensor = new DenseTensor<float>(shiftedF0, new int[] { shiftedF0.Length })
                    .Reshape(new int[] { 1, shiftedF0.Length });
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("f0", shiftedF0Tensor));
            } else {
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("f0", f0Tensor));
            }

            // sampling acceleration related
            if (singer.dsConfig.useContinuousAcceleration) {
                if (singer.dsConfig.useVariableDepth) {
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("depth",
                        new DenseTensor<float>(new float[] {(float)depth}, new int[] { 1 }, false)));
                }
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("steps",
                    new DenseTensor<long>(new long[] { steps }, new int[] { 1 }, false)));
            } else {
                long speedup;
                if (singer.dsConfig.useVariableDepth) {
                    long int64Depth = (long) Math.Round(depth * 1000);
                    speedup = Math.Max(1, int64Depth / steps);
                    int64Depth = int64Depth / speedup * speedup;  // make sure depth can be divided by speedup
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("depth",
                        new DenseTensor<long>(new long[] { int64Depth }, new int[] { 1 }, false)));
                } else {
                    // find a largest integer speedup that are less than 1000 / steps and is a factor of 1000
                    speedup = Math.Max(1, 1000 / steps);
                    while (1000 % speedup != 0 && speedup > 1) {
                        speedup--;
                    }
                }
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("speedup",
                    new DenseTensor<long>(new long[] { speedup }, new int[] { 1 }, false)));
            }
            //Language id
            if(singer.dsConfig.use_lang_id){
                var langIdByPhone = DiffSingerUtils.PaddedLanguageIds(
                    phrase, frameMs, headFrames, tailFrames,
                    phoneme => (long)singer.languageIds.GetValueOrDefault(
                        DiffSingerUtils.PhonemeLanguage(phoneme), 0));
                var langIdTensor = new DenseTensor<Int64>(langIdByPhone, new int[] { langIdByPhone.Length }, false)
                    .Reshape(new int[] { 1, langIdByPhone.Length });
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("languages", langIdTensor));
            }
            //speaker
            if(singer.dsConfig.speakers != null) {
                var speakerEmbedManager = singer.getSpeakerEmbedManager();
                var spkEmbedTensor = speakerEmbedManager.PhraseSpeakerEmbedByFrame(phrase, durations, frameMs, totalFrames, headFrames, tailFrames);
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("spk_embed", spkEmbedTensor));
            }
            //gender
            //Definition of GENC: 100 = 12 semitones of formant shift, positive GENC means shift down
            if (singer.dsConfig.useKeyShiftEmbed) {
                var range = singer.dsConfig.augmentationArgs.randomPitchShifting.range;
                var positiveScale = (range[1]==0) ? 0 : (12/range[1]/100);
                var negativeScale = (range[0]==0) ? 0 : (-12/range[0]/100);
                float[] gender = DiffSingerUtils.SampleCurve(phrase, phrase.gender,
                    0, frameMs, totalFrames, headFrames, tailFrames,
                    x=> (x<0)?(-x * positiveScale):(-x * negativeScale))
                    .Select(f => (float)f).ToArray();
                var genderTensor = new DenseTensor<float>(gender, new int[] { gender.Length })
                    .Reshape(new int[] { 1, gender.Length });
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("gender", genderTensor));
            }

            //velocity
            //Definition of VELC: logarithmic scale, Default value 100 = original speed,
            //each 100 increase means speed x2
            if (singer.dsConfig.useSpeedEmbed) {
                var velocityCurve = phrase.curves.FirstOrDefault(curve => curve.Item1 == VELC);
                float[] velocity;
                if (velocityCurve != null) {
                    velocity = DiffSingerUtils.SampleCurve(phrase, velocityCurve.Item2,
                        1, frameMs, totalFrames, headFrames, tailFrames,
                        x => Math.Pow(2, (x - 100) / 100))
                        .Select(f => (float)f).ToArray();
                } else {
                    velocity = Enumerable.Repeat(1f, totalFrames).ToArray();
                }
                var velocityTensor = new DenseTensor<float>(velocity, new int[] { velocity.Length })
                    .Reshape(new int[] { 1, velocity.Length });
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("velocity", velocityTensor));
            }

            //Variance: Energy, Breathiness, Voicing and Tension
            if(
                singer.dsConfig.useBreathinessEmbed
                || singer.dsConfig.useEnergyEmbed
                || singer.dsConfig.useVoicingEmbed
                || singer.dsConfig.useTensionEmbed
                || singer.dsConfig.useMouthOpeningEmbed) {
                if(!singer.HasVariancePredictor){
                    throw new Exception(
                        "This singer has no variance predictor but its acoustic model requires one.");
                }
                if (!singer.IsVariancePredictorLoaded) {
                    ReportDiffSingerStage(progress, trackNo, "progress.diffsinger.loading.variance");
                }
                VarianceResult varianceResult;
                lock(singer.SessionLock){
                    if(cancellation.IsCancellationRequested) {
                        progressDone = done;
                        return null;
                    }
                    varianceResult = singer.getVariancePredictor().Process(phrase);
                }
                Advance(stepVariance);
                renderEvents?.ReportRealCurves(BuildRenderedRealCurves(phrase, varianceResult));
                //TODO: let user edit variance curves
                if(singer.dsConfig.useEnergyEmbed){
                    var energyCurve = phrase.curves.FirstOrDefault(curve => curve.Item1 == ENE);
                    IEnumerable<float> userEnergy;
                    if(energyCurve!=null){
                        userEnergy = DiffSingerUtils.SampleCurve(phrase, energyCurve.Item2,
                            0, frameMs, totalFrames, headFrames, tailFrames,
                            x => x).Select(x => (float) x);
                    } else{
                        userEnergy = Enumerable.Repeat(0f, totalFrames);
                    }
                    if (varianceResult.energy == null) {
                        throw new KeyNotFoundException(
                            "The parameter \"energy\" required by acoustic model is not found in variance predictions.");
                    }
                    var predictedEnergy = DiffSingerUtils.ResamplePaddedCurve(
                        varianceResult.energy, totalFrames,
                        varianceResult.headFrames, varianceResult.tailFrames,
                        headFrames, tailFrames,
                        varianceResult.frameMs, frameMs);
                    var energy = predictedEnergy.Zip(userEnergy, (p, u) => DiffSingerUtils.ApplyVarianceDelta(ENE, p, u))
                        .ToArray();
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("energy",
                        new DenseTensor<float>(energy, new int[] { energy.Length })
                        .Reshape(new int[] { 1, energy.Length })));
                }
                if(singer.dsConfig.useBreathinessEmbed){
                    var userBreathiness = DiffSingerUtils.SampleCurve(phrase, phrase.breathiness,
                        0, frameMs, totalFrames, headFrames, tailFrames,
                        x => x).Select(x => (float) x);
                    if (varianceResult.breathiness == null) {
                        throw new KeyNotFoundException(
                            "The parameter \"breathiness\" required by acoustic model is not found in variance predictions.");
                    }
                    var predictedBreathiness = DiffSingerUtils.ResamplePaddedCurve(
                        varianceResult.breathiness, totalFrames,
                        varianceResult.headFrames, varianceResult.tailFrames,
                        headFrames, tailFrames,
                        varianceResult.frameMs, frameMs);
                    var breathiness = predictedBreathiness.Zip(userBreathiness,
                            (p, u) => DiffSingerUtils.ApplyVarianceDelta(Format.Ustx.BREC, p, u))
                        .ToArray();
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("breathiness",
                        new DenseTensor<float>(breathiness, new int[] { breathiness.Length })
                        .Reshape(new int[] { 1, breathiness.Length })));
                }
                if(singer.dsConfig.useVoicingEmbed){
                    var userVoicing = DiffSingerUtils.SampleCurve(phrase, phrase.voicing,
                        0, frameMs, totalFrames, headFrames, tailFrames,
                        x => x).Select(x => (float) x);
                    if (varianceResult.voicing == null) {
                        throw new KeyNotFoundException(
                            "The parameter \"voicing\" required by acoustic model is not found in variance predictions.");
                    }
                    var predictedVoicing = DiffSingerUtils.ResamplePaddedCurve(
                        varianceResult.voicing, totalFrames,
                        varianceResult.headFrames, varianceResult.tailFrames,
                        headFrames, tailFrames,
                        varianceResult.frameMs, frameMs);
                    var voicing = predictedVoicing.Zip(userVoicing,
                            (p, u) => DiffSingerUtils.ApplyVarianceDelta(Format.Ustx.VOIC, p, u))
                        .ToArray();
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("voicing",
                        new DenseTensor<float>(voicing, new int[] { voicing.Length })
                        .Reshape(new int[] { 1, voicing.Length })));
                }
                if(singer.dsConfig.useTensionEmbed){
                    var userTension = DiffSingerUtils.SampleCurve(phrase, phrase.tension,
                        0, frameMs, totalFrames, headFrames, tailFrames,
                        x => x).Select(x => (float) x).ToArray();
                    userTension = PhonemeVarianceRemap.ApplyIfEnabled(
                        phrase, userTension, Format.Ustx.TENC, (float)frameMs, headFrames, tailFrames);
                    if (varianceResult.tension == null) {
                        throw new KeyNotFoundException(
                            "The parameter \"tension\" required by acoustic model is not found in variance predictions.");
                    }
                    var predictedTension = DiffSingerUtils.ResamplePaddedCurve(
                        varianceResult.tension, totalFrames,
                        varianceResult.headFrames, varianceResult.tailFrames,
                        headFrames, tailFrames,
                        varianceResult.frameMs, frameMs);
                    var tension = predictedTension.Zip(userTension,
                            (p, u) => DiffSingerUtils.ApplyVarianceDelta(Format.Ustx.TENC, p, u))
                        .ToArray();
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("tension",
                        new DenseTensor<float>(tension, new int[] { tension.Length })
                        .Reshape(new int[] { 1, tension.Length })));
                }
                if(singer.dsConfig.useMouthOpeningEmbed){
                    var userMouthOpening = DiffSingerUtils.SampleCurve(phrase, phrase.mouthOpening,
                        50, frameMs, totalFrames, headFrames, tailFrames,
                        x => x).Select(x => (float) x).ToArray();
                    userMouthOpening = PhonemeVarianceRemap.ApplyIfEnabled(
                        phrase, userMouthOpening, Format.Ustx.OPEC, (float)frameMs, headFrames, tailFrames);
                    if (varianceResult.mouthOpening == null) {
                        throw new KeyNotFoundException(
                            "The parameter \"mouth_opening\" required by acoustic model is not found in variance predictions.");
                    }
                    var predictedMouthOpening = DiffSingerUtils.ResamplePaddedCurve(
                        varianceResult.mouthOpening, totalFrames,
                        varianceResult.headFrames, varianceResult.tailFrames,
                        headFrames, tailFrames,
                        varianceResult.frameMs, frameMs);
                    var mouthOpening = predictedMouthOpening.Zip(userMouthOpening, varianceDeltaFunctions[Format.Ustx.OPEC])
                        .Select(x => Math.Clamp(x, 0f, 1f)).ToArray();
                    PhonemeVarianceRemap.AttenuateCombinedMouthOpening(
                        phrase, mouthOpening, (float)frameMs, headFrames, tailFrames);
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("mouth_opening",
                        new DenseTensor<float>(mouthOpening, new int[] { mouthOpening.Length })
                        .Reshape(new int[] { 1, mouthOpening.Length })));
                }
            } else {
                Advance(stepVariance);
            }
            ulong? acousticRetakeKey = null;
            AcousticRetakeState? previousAcoustic = null;
            bool[]? acousticRetakeMask = null;
            Tensor<float>? gtMel = null;
            Tensor<float>? mel = null;
            bool skipVocoderReuseSamples = false;
            var acousticConditions = DiffSingerAcousticRetake.CaptureConditions(acousticInputs);
            int hopSize = vocoder.hop_size;
            int sampleRate = vocoder.sample_rate;
            bool supportsAcousticRetake = DiffSingerAcousticRetake.Supports(acousticModel, singer.dsConfig);
            bool useAcousticLocalRetake =
                Preferences.Default.DiffSingerTensorCache &&
                Preferences.Default.DiffSingerAcousticLocalRetake &&
                supportsAcousticRetake;
            uint noiseSeed = unchecked((uint)(phrase.hash & 0xFFFFFFFFUL)) | 1u;
            bool forceAcousticRetake = false;
            if (supportsAcousticRetake &&
                DiffSingerAcousticRetake.TryConsumeForceRetake(
                    phrase, durations, totalFrames, (float)frameMs,
                    out var forceMask, out uint forceNonce)) {
                forceAcousticRetake = true;
                acousticRetakeMask = forceMask;
                noiseSeed ^= forceNonce;
                if (noiseSeed == 0) {
                    noiseSeed = 1u;
                }
            }
            if (useAcousticLocalRetake || forceAcousticRetake) {
                acousticRetakeKey = DiffSingerAcousticRetake.BuildScopeKey(
                    singer.acousticHash, acousticInputs, phrase.position, phrase.end);
                if (DiffSingerAcousticRetake.TryGetState(acousticRetakeKey.Value, out var cachedAcoustic) &&
                    cachedAcoustic.totalFrames == totalFrames &&
                    cachedAcoustic.melBins == singer.dsConfig.num_mel_bins &&
                    Math.Abs(cachedAcoustic.frameMs - (float)frameMs) < 1e-4f) {
                    if (forceAcousticRetake) {
                        previousAcoustic = cachedAcoustic;
                        if (acousticRetakeMask != null &&
                            acousticRetakeMask.Any(x => x) &&
                            !acousticRetakeMask.All(x => x)) {
                            gtMel = DiffSingerAcousticRetake.RestoreMel(cachedAcoustic);
                        } else {
                            // Full force retake — regenerate entire phrase with new noise.
                            acousticRetakeMask = Enumerable.Repeat(true, totalFrames).ToArray();
                            previousAcoustic = null;
                            gtMel = null;
                        }
                    } else {
                        acousticRetakeMask = DiffSingerAcousticRetake.BuildRetakeMask(
                            cachedAcoustic, acousticConditions, totalFrames, (float)frameMs);
                        if (acousticRetakeMask != null &&
                            !acousticRetakeMask.Any(x => x) &&
                            DiffSingerAcousticRetake.IsMelCompatibleWithState(
                                cachedAcoustic, DiffSingerAcousticRetake.RestoreMel(cachedAcoustic))) {
                            // Conditions unchanged — reuse previous mel; skip vocoder only when F0 matches
                            // (VPIT / vocoder pitch must still re-run the vocoder).
                            mel = DiffSingerAcousticRetake.RestoreMel(cachedAcoustic);
                            previousAcoustic = cachedAcoustic;
                            ulong vocoderF0Hash = DiffSingerAcousticRetake.HashVocoderF0(vocoderF0);
                            if (cachedAcoustic.rawSamples != null &&
                                cachedAcoustic.hopSize == hopSize &&
                                cachedAcoustic.vocoderF0Hash == vocoderF0Hash) {
                                skipVocoderReuseSamples = true;
                            }
                        } else if (acousticRetakeMask != null &&
                            acousticRetakeMask.Any(x => x) &&
                            !acousticRetakeMask.All(x => x)) {
                            previousAcoustic = cachedAcoustic;
                            gtMel = DiffSingerAcousticRetake.RestoreMel(cachedAcoustic);
                        }
                    }
                } else if (forceAcousticRetake) {
                    acousticRetakeMask = Enumerable.Repeat(true, totalFrames).ToArray();
                }
            }
            if (mel is null) {
                DiffSingerOnnxExtras.FillMissingInputs(acousticModel, acousticInputs, new DiffSingerOnnxFillContext {
                    TotalFrames = totalFrames,
                    MelBins = singer.dsConfig.num_mel_bins,
                    HiddenSize = singer.dsConfig.hiddenSize,
                    Tokens = tokensArr,
                    TokensB = tokensB,
                    BlendWeights = frameBlendWeights,
                    BlendLength = totalFrames,
                    GtMel = gtMel,
                    RetakeMask = acousticRetakeMask,
                    NoiseStage = DiffSingerNoise.StageAcoustic,
                    NoiseSeed = noiseSeed,
                });
                Onnx.VerifyInputNames(acousticModel, acousticInputs);
                var acousticCache = Preferences.Default.DiffSingerTensorCache
                    ? new DiffSingerCache(singer.acousticHash, acousticInputs)
                    : null;
                var acousticOutputs = acousticCache?.Load();
                if (acousticOutputs is null) {
                    lock(singer.SessionLock){
                        if(cancellation.IsCancellationRequested) {
                            progressDone = done;
                            return null;
                        }
                        try {
                            acousticOutputs = acousticModel.Run(acousticInputs).Cast<NamedOnnxValue>().ToList();
                        } catch (Exception e) {
                            Serilog.Log.Error(e, "DiffSinger acoustic ONNX failed for phrase {Hash:x16}", phrase.hash);
                            try { acousticCache?.Delete(); } catch { }
                            throw;
                        }
                    }
                    acousticCache?.Save(acousticOutputs);
                    phrase.AddCacheFile(acousticCache?.Filename);
                }
                mel = acousticOutputs.First().AsTensor<float>().Clone();
                if (previousAcoustic != null && acousticRetakeMask != null) {
                    var previousMel = DiffSingerAcousticRetake.RestoreMel(previousAcoustic);
                    mel = DiffSingerAcousticRetake.HardComposeMel(previousMel, mel, acousticRetakeMask);
                }
            }
            Advance(stepAcoustic);
            // Keep pre-transform mel for state (restore must not double-apply mel_base).
            Tensor<float> melForState = mel.Clone();
            float[] samples;
            if (skipVocoderReuseSamples &&
                previousAcoustic?.rawSamples != null) {
                samples = (float[])previousAcoustic.rawSamples.Clone();
            } else {
                //mel transforms for different mel base
                if (vocoder.mel_base != singer.dsConfig.mel_base) {
                    float k;
                    if (vocoder.mel_base == "e" && singer.dsConfig.mel_base == "10") {
                        k = 2.30259f;
                    }
                    else if (vocoder.mel_base == "10" && singer.dsConfig.mel_base == "e") {
                        k = 0.434294f;
                    } else {
                        // this should never happen
                        throw new Exception("This should never happen");
                    }
                    for (int b = 0; b < mel.Dimensions[0]; ++b) {
                        for (int t = 0; t < mel.Dimensions[1]; ++t) {
                            for (int c = 0; c < mel.Dimensions[2]; ++c) {
                                mel[b, t, c] *= k;
                            }
                        }
                    }
                }
                //vocoder
                //waveform = session.run(['waveform'], {'mel': mel, 'f0': f0})[0]
                var vocoderInputs = new List<NamedOnnxValue>();
                vocoderInputs.Add(NamedOnnxValue.CreateFromTensor("mel", mel));
                vocoderInputs.Add(NamedOnnxValue.CreateFromTensor("f0",
                    new DenseTensor<float>(vocoderF0, new int[] { vocoderF0.Length })
                    .Reshape(new int[] { 1, vocoderF0.Length })));
                var vocoderCache = Preferences.Default.DiffSingerTensorCache
                    ? new DiffSingerCache(vocoder.hash, vocoderInputs)
                    : null;
                var vocoderOutputs = vocoderCache?.Load();
                if (vocoderOutputs is null) {
                    lock(singer.SessionLock){
                        if(cancellation.IsCancellationRequested) {
                            progressDone = done;
                            return null;
                        }
                        try {
                            vocoderOutputs = vocoder.session.Run(vocoderInputs).Cast<NamedOnnxValue>().ToList();
                        } catch (Exception e) {
                            Serilog.Log.Error(e, "DiffSinger vocoder ONNX failed for phrase {Hash:x16}", phrase.hash);
                            try { vocoderCache?.Delete(); } catch { }
                            throw;
                        }
                    }
                    vocoderCache?.Save(vocoderOutputs);
                    phrase.AddCacheFile(vocoderCache?.Filename);
                }
                Tensor<float> samplesTensor = vocoderOutputs.First().AsTensor<float>();
                //Check the size of samplesTensor
                int[] expectedShape = new int[] { 1, -1 };
                if(!DiffSingerUtils.ValidateShape(samplesTensor, expectedShape)){
                    throw new Exception($"The shape of vocoder output should be (1, length), but the actual shape is {DiffSingerUtils.ShapeString(samplesTensor)}");
                }
                samples = samplesTensor.ToArray();
            }
            Advance(stepVocoder);
            // Play/export: continuous vocoder output after mel inpaint (no sample splice).
            // Piano-roll waveform: optional HardCompose so only the retake region redraws.
            if (previousAcoustic?.rawSamples != null &&
                acousticRetakeMask != null &&
                acousticRetakeMask.Any(x => x) &&
                !acousticRetakeMask.All(x => x) &&
                previousAcoustic.hopSize == hopSize &&
                previousAcoustic.rawSamples.Length == samples.Length) {
                waveformSamples = DiffSingerAcousticRetake.HardComposeSamples(
                    previousAcoustic.rawSamples,
                    samples,
                    acousticRetakeMask,
                    hopSize,
                    DiffSingerAcousticRetake.DefaultCrossfadeSamples(hopSize, sampleRate));
            }
            if (acousticRetakeKey.HasValue) {
                DiffSingerAcousticRetake.SetState(
                    acousticRetakeKey.Value,
                    DiffSingerAcousticRetake.CaptureState(
                        acousticConditions,
                        melForState,
                        totalFrames,
                        singer.dsConfig.num_mel_bins,
                        (float)frameMs,
                        samples,
                        sampleRate,
                        hopSize,
                        DiffSingerAcousticRetake.HashVocoderF0(vocoderF0)),
                    phrase.position,
                    phrase.end);
            }
            // OpenUtau playback/export is fixed at 44.1 kHz; resample vocoder output if needed.
            // Keep acoustic-retake cache/compose above at the vocoder native rate.
            if (vocoder.sample_rate != 44100) {
                samples = ResampleTo44100(samples, vocoder.sample_rate);
                if (waveformSamples != null) {
                    waveformSamples = ResampleTo44100(waveformSamples, vocoder.sample_rate);
                }
            }
            progressDone = done;
            return samples;
        }

        static float[] ResampleTo44100(float[] samples, int sourceSampleRate) {
            var signal = new NWaves.Signals.DiscreteSignal(sourceSampleRate, samples);
            signal = NWaves.Operations.Operation.Resample(signal, 44100);
            return signal.Samples;
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) {
            return LoadRenderedPitch(phrase, pitchSteps: null);
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase, double? pitchSteps, bool fastRealtime = false) {
            DiffSingerSinger singer = (DiffSingerSinger) phrase.singer;
            if (!singer.HasPitchPredictor) {
                throw new Exception("This singer has no pitch predictor.");
            }
            using var dmlScope = Onnx.EnterDmlScope();
            // Use the reference inside SessionLock so a concurrent FreeMemory cannot dispose it first.
            lock (singer.SessionLock) {
                return singer.getPitchPredictor()!.Process(phrase, pitchSteps, fastRealtime);
            }
        }

        public RenderPitchResult? LoadRenderedPitch(RenderPhrase phrase, HashSet<int> selectedNotePositions) {
            // Manual Ctrl+R / menu: new diffusion noise each time so repeated presses retake pitch.
            uint seed = (uint)Random.Shared.Next(1, int.MaxValue);
            return LoadRenderedPitch(phrase, selectedNotePositions, pitchSteps: null, fastRealtime: false, noiseSeed: seed, pitchSinger: null);
        }

        /// <summary>
        /// Generate pitch with another DiffSinger bank's pitch model (phonemes remapped as needed).
        /// </summary>
        internal RenderPitchResult? LoadRenderedPitchFromSource(
            RenderPhrase phrase, HashSet<int> selectedNotePositions, DiffSingerSinger pitchSinger) {
            uint seed = (uint)Random.Shared.Next(1, int.MaxValue);
            return LoadRenderedPitch(
                phrase, selectedNotePositions, pitchSteps: null, fastRealtime: false,
                noiseSeed: seed, pitchSinger: pitchSinger);
        }

        /// <summary>Live pitch: partial retake for changed notes with fast sampling settings.</summary>
        internal RenderPitchResult? LoadRenderedPitchLive(
            RenderPhrase phrase, HashSet<int> selectedNotePositions, double pitchSteps, bool fastRealtime) {
            return LoadRenderedPitch(phrase, selectedNotePositions, pitchSteps, fastRealtime, noiseSeed: null, pitchSinger: null);
        }

        RenderPitchResult? LoadRenderedPitch(
            RenderPhrase phrase,
            HashSet<int> selectedNotePositions,
            double? pitchSteps,
            bool fastRealtime,
            uint? noiseSeed,
            DiffSingerSinger? pitchSinger) {
            DiffSingerSinger singer = pitchSinger ?? (DiffSingerSinger)phrase.singer;
            if (!singer.HasPitchPredictor) {
                throw new Exception("This singer has no pitch predictor.");
            }
            using var dmlScope = Onnx.EnterDmlScope();
            // Retake only makes sense for notes that own frames in the pitch
            // timeline. A failed note is still in phrase.notes (as pitch context),
            // but it is excluded from the model's note sequence, so selecting it
            // must not produce an all-false retake mask.
            var includedNotes = DiffSingerUtils.NotesForPitch(phrase);
            var noteRelativePositions = includedNotes.Select(note => note.position).ToArray();
            var includedRetakeIndexes = DiffSingerRetake.MapSelectedPositionsToNoteIndexes(
                phrase.position, noteRelativePositions, selectedNotePositions);
            // Use the reference inside SessionLock so a concurrent FreeMemory cannot dispose it first.
            lock (singer.SessionLock) {
                var pitchPredictor = singer.getPitchPredictor()!;
                // Always remap when using a configured pitch-source bank so Classic/Enunu/Voicevox
                // aliases and cross-DiffSinger language tags resolve into the pitch vocab.
                Func<string, string>? remap = pitchSinger != null
                    ? DiffSingerPhonemeMapper.ForPitch(pitchPredictor).Map
                    : null;
                if (selectedNotePositions == null || selectedNotePositions.Count == 0
                    || includedRetakeIndexes.Count == includedNotes.Length) {
                    return pitchPredictor.Process(
                        phrase, pitchSteps, fastRealtime, noiseSeed: noiseSeed, remapPhoneme: remap);
                }
                if (includedRetakeIndexes.Count == 0) {
                    // Only notes without a pitch timeline segment are selected.
                    return null;
                }
                var retakeNoteIndexes = new HashSet<int>();
                for (int i = 0; i < includedNotes.Length; ++i) {
                    if (includedRetakeIndexes.Contains(i)) {
                        retakeNoteIndexes.Add(Array.IndexOf(phrase.notes, includedNotes[i]));
                    }
                }
                var frameMs = pitchPredictor.FrameMs;
                int headFrames = DiffSingerUtils.headFrames;
                int tailFrames = DiffSingerUtils.tailFrames;
                var ph_dur = DiffSingerUtils.PaddedPhoneDurations(phrase, frameMs, headFrames, tailFrames);
                int totalFrames = ph_dur.Sum();
                var existingPitch = DiffSingerUtils.SampleCurve(phrase, phrase.pitches, 0, frameMs, totalFrames, headFrames, tailFrames,
                    x => x * 0.01).Select(f => (float)f).ToArray();
                return pitchPredictor.Process(
                    phrase, pitchSteps, fastRealtime,
                    retakeNoteIndexes: retakeNoteIndexes, existingPitch: existingPitch, noiseSeed: noiseSeed,
                    remapPhoneme: remap);
            }
        }

        public void ScheduleRealCurveRefresh(UProject project, UVoicePart part, UCommand command) {
            DiffSingerRealCurveScheduler.TrySchedule(project, part, command);
        }

        public List<RenderRealCurveResult> LoadRenderedRealCurves(RenderPhrase phrase) {
            if (!Preferences.Default.DiffSingerTensorCache) {
                throw new Exception("Please enable DiffSinger tensor cache and re-render the phrase to display correct base curves.");
            }
            DiffSingerSinger singer = (DiffSingerSinger) phrase.singer;
            if (!singer.HasVariancePredictor) {
                return new List<RenderRealCurveResult>(0);
            }
            using var dmlScope = Onnx.EnterDmlScope();
            // Use the reference inside SessionLock so a concurrent FreeMemory cannot dispose it first.
            lock (singer.SessionLock) {
                var result = singer.getVariancePredictor()!.Process(phrase);
                return BuildRenderedRealCurves(phrase, result);
            }
        }

        internal static bool ShouldRefreshRealCurvesOnCurveEdit(string abbr) {
            return abbr == ENE ||
                abbr == Format.Ustx.BREC ||
                abbr == Format.Ustx.VOIC ||
                abbr == Format.Ustx.TENC ||
                abbr == Format.Ustx.OPEC;
        }

        public static bool TryBuildAcousticF0PatchPreview(RenderPhrase phrase, out float frameMs, out float[] acousticF0Hz) {
            return DiffSingerUnvoicedConsonantPatch.TryBuildAcousticF0Preview(phrase, out frameMs, out acousticF0Hz);
        }

        private List<RenderRealCurveResult> BuildRenderedRealCurves(RenderPhrase phrase, VarianceResult result) {
            var frameMs = result.frameMs;
            var headFrames = result.headFrames;
            var tailFrames = result.tailFrames;
            var startMs = DiffSingerUtils.InferenceStartMs(phrase, headFrames * frameMs);
            var realCurves = new (string, float[], float[], Func<float, float>)[] {
                (
                    ENE, result.energy ?? Array.Empty<float>(),
                    phrase.curves.FirstOrDefault(curve => curve.Item1 == ENE)?.Item2
                    ?? Array.Empty<float>(),
                    x => Math.Clamp(x, -96f, 0f) / 96f + 1f
                ),
                (
                    Format.Ustx.BREC, result.breathiness ?? Array.Empty<float>(), phrase.breathiness,
                    x => Math.Clamp(x, -96f, 0f) / 96f + 1f
                ),
                (
                    Format.Ustx.VOIC, result.voicing ?? Array.Empty<float>(), phrase.voicing,
                    x => Math.Clamp(x, -96f, 0f) / 96f + 1f
                ),
                (
                    Format.Ustx.TENC, result.tension ?? Array.Empty<float>(), phrase.tension,
                    x => Math.Clamp(x, -10f, 10f) / 20f + 0.5f
                ),
                (
                    Format.Ustx.OPEC, result.mouthOpening ?? Array.Empty<float>(), phrase.mouthOpening,
                    x => Math.Clamp(x, 0f, 1f)
                ),
            }.Select(t => {
                var abbr = t.Item1;
                var realCurve = t.Item2;
                if (realCurve.Length == 0) {
                    return new RenderRealCurveResult {
                        abbr = abbr,
                        ticks = Array.Empty<float>(),
                        values = Array.Empty<float>(),
                    };
                }
                var deltaCurve = DiffSingerUtils.SampleCurve(
                    phrase, t.Item3,
                    abbr == Format.Ustx.OPEC ? 50 : 0,
                    frameMs, realCurve.Length,
                    headFrames, tailFrames, x => x)
                    .Select(x => (float)x)
                    .ToArray();
                if (abbr == Format.Ustx.TENC || abbr == Format.Ustx.OPEC) {
                    deltaCurve = PhonemeVarianceRemap.ApplyIfEnabled(
                        phrase, deltaCurve, abbr, frameMs, headFrames, tailFrames);
                }
                var combined = realCurve.Zip(deltaCurve, varianceDeltaFunctions[abbr]).ToArray();
                if (abbr == Format.Ustx.OPEC) {
                    PhonemeVarianceRemap.AttenuateCombinedMouthOpening(
                        phrase, combined, frameMs, headFrames, tailFrames);
                }
                var normFunc = t.Item4;
                var tickScratch = new int[realCurve.Length];
                phrase.timeAxis.SampleMsToTickPos(startMs, frameMs, tickScratch.AsSpan());
                var ticks = new float[realCurve.Length];
                for (int i = 0; i < realCurve.Length; i++) {
                    ticks[i] = tickScratch[i] - phrase.position;
                }
                return new RenderRealCurveResult {
                    abbr = abbr,
                    ticks = ticks,
                    values = combined.Select(normFunc).ToArray()
                };
            }).ToList();
            return realCurves;
        }

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            var result = new List<UExpressionDescriptor>();
            var dsSinger = singer as DiffSingerSinger;

            //velocity
            if (dsSinger == null || dsSinger.dsConfig.useSpeedEmbed) {
                result.Add(new UExpressionDescriptor {
                    name = "velocity (curve)",
                    abbr = VELC,
                    type = UExpressionType.Curve,
                    min = 0,
                    max = 200,
                    defaultValue = 100,
                    isFlag = false,
                });
            }
            //energy
            if (dsSinger == null || dsSinger.dsConfig.useEnergyEmbed) {
                result.Add(new UExpressionDescriptor {
                    name = "energy (curve)",
                    abbr = ENE,
                    type = UExpressionType.Curve,
                    min = -100,
                    max = 100,
                    defaultValue = 0,
                    isFlag = false,
                });
            }
            //expressiveness (read yaml flag only — do not load ONNX on UI suggestion sync)
            if (dsSinger == null || dsSinger.PitchPredictorUsesExpr) {
                result.Add(new UExpressionDescriptor {
                    name = "pitch expressiveness (curve)",
                    abbr = PEXP,
                    type = UExpressionType.Curve,
                    min = 0,
                    max = 100,
                    defaultValue = 100,
                    isFlag = false,
                });
            }
            // vocoder pitch (Melodyne-style; always available for DiffSinger)
            result.Add(new UExpressionDescriptor {
                name = "vocoder pitch (curve)",
                abbr = DiffSingerUtils.VPIT,
                type = UExpressionType.Curve,
                min = -1200,
                max = 1200,
                defaultValue = 0,
                isFlag = false,
            });
            // acoustic F0 zero (opt-in via prefs; DiffSinger-only)
            if (Preferences.Default.DiffSingerAcousticF0ZeroEnabled) {
                result.Add(new UExpressionDescriptor {
                    name = "acoustic f0 zero (curve)",
                    abbr = DiffSingerUtils.AF0Z,
                    type = UExpressionType.Curve,
                    min = 0,
                    max = 100,
                    defaultValue = 0,
                    isFlag = false,
                });
            }
            //speakers
            if (dsSinger != null && dsSinger.dsConfig.speakers != null) {
                float voiceColorCeiling = Preferences.GetVoiceColorCurveMax();
                // Prefer keeps a single "ceiling"; negative values flip the curve below 0
                // so descriptor.min <= descriptor.max always holds for Clamp/sliders.
                float voiceColorMin = Math.Min(0f, voiceColorCeiling);
                float voiceColorMax = Math.Max(0f, voiceColorCeiling);
                result.AddRange(Enumerable.Zip(
                    dsSinger.Subbanks,
                    Enumerable.Range(1, dsSinger.Subbanks.Count),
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

        static void ReportDiffSingerStage(Progress progress, int trackNo, string translateKey) {
            progress?.Info($"Track {trackNo + 1}: DIFFSINGER — <translate:{translateKey}>");
        }

        public override string ToString() => Renderers.DIFFSINGER;
    }
}
