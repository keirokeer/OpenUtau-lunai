using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.ML.OnnxRuntime.Tensors;
using Newtonsoft.Json;
using OpenUtau.Api;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.DiffSinger {
    public static class DiffSingerUtils {
        public const string VELC = "velc";
        public const string ENE = "ene";
        public const string PEXP = "pexp";
        /// <summary>Vocoder-only pitch offset curve (cents). Melodyne-style heard-pitch tuning.</summary>
        public const string VPIT = "vpit";
        /// <summary>Acoustic F0 zero amount (0=off, 100=full Zero). DiffSinger-only whisper-ish control.</summary>
        public const string AF0Z = "af0z";
        public const string VoiceColorHeader = "cl";
        public const string VoiceColorNamePrefix = "voice color ";
        public const int headFrames = 8;
        public const int tailFrames = 8;

        public static readonly Dictionary<string, Func<float, float, float>> VarianceDeltaFunctions =
            new() {
                {ENE, (x, y) => x + y * 12 / 100},
                {Format.Ustx.BREC, (x, y) => x + y * 12 / 100},
                {Format.Ustx.VOIC, (x, y) => x + (y - 100) * 12 / 100},
                {Format.Ustx.TENC, (x, y) => x + y / 20},
                {Format.Ustx.OPEC, (x, y) => Math.Clamp(x + (y - 50f) / 100f, 0f, 1f)},
            };

        /// <summary>
        /// Applies the user delta to a predicted variance curve and clamps it to the
        /// range the acoustic model expects. Shared by the renderer and the .ds export
        /// so the exported conditioning matches what is actually fed to the model.
        /// </summary>
        public static float ApplyVarianceDelta(string abbr, float predicted, float user) {
            float value = VarianceDeltaFunctions[abbr](predicted, user);
            if (abbr == ENE || abbr == Format.Ustx.BREC || abbr == Format.Ustx.VOIC) {
                return Math.Clamp(value, -96f, 0f);
            }
            if (abbr == Format.Ustx.TENC) {
                return Math.Clamp(value, -10f, 10f);
            }
            return value;
        }

        /// <summary>
        /// Whether this voicebank actually consumes the expression.
        /// DiffSinger: acoustic/pitch embeds. Voice-color curves (cl##) are capped to the
        /// singer's subbanks. Other non-DiffSinger singers return true for non-color abbrs.
        /// </summary>
        public static bool IsExpressionAvailable(USinger? singer, string abbr) {
            if (string.IsNullOrEmpty(abbr)) {
                return false;
            }
            abbr = abbr.ToLowerInvariant();
            if (IsVoiceColorAbbr(abbr, out int colorIndex)) {
                if (singer is DiffSingerSinger dsForColor && dsForColor.Found) {
                    if (dsForColor.dsConfig.speakers == null || dsForColor.dsConfig.speakers.Count == 0) {
                        return false;
                    }
                    return colorIndex >= 1 && colorIndex <= dsForColor.Subbanks.Count;
                }
                // Plushie / Classic / etc.: only cl01..clN for this singer's subbanks.
                if (singer != null && singer.Found && singer.Subbanks != null && singer.Subbanks.Count > 0) {
                    return colorIndex >= 1 && colorIndex <= singer.Subbanks.Count;
                }
                return false;
            }
            if (singer is not DiffSingerSinger dsSinger || !dsSinger.Found) {
                return true;
            }
            return abbr switch {
                Format.Ustx.DYN or Format.Ustx.PITD or Format.Ustx.CLR or Format.Ustx.SHFC or VPIT => true,
                AF0Z => Preferences.Default.DiffSingerAcousticF0ZeroEnabled,
                Format.Ustx.BREC => dsSinger.dsConfig.useBreathinessEmbed,
                ENE => dsSinger.dsConfig.useEnergyEmbed,
                Format.Ustx.VOIC => dsSinger.dsConfig.useVoicingEmbed,
                Format.Ustx.TENC => dsSinger.dsConfig.useTensionEmbed,
                Format.Ustx.OPEC => dsSinger.dsConfig.useMouthOpeningEmbed,
                VELC => dsSinger.dsConfig.useSpeedEmbed,
                Format.Ustx.GENC => dsSinger.dsConfig.useKeyShiftEmbed,
                PEXP => dsSinger.PitchPredictorUsesExpr,
                _ => true,
            };
        }

        public static bool IsVoiceColorAbbr(string? abbr) => IsVoiceColorAbbr(abbr, out _);

        public static bool IsVoiceColorAbbr(string? abbr, out int colorIndex) {
            colorIndex = 0;
            if (string.IsNullOrEmpty(abbr) || abbr.Length < 3) {
                return false;
            }
            if (!abbr.StartsWith(VoiceColorHeader, StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            return int.TryParse(abbr.Substring(2), out colorIndex);
        }

        public static string FormatVoiceColorDisplayName(string? name) {
            if (string.IsNullOrEmpty(name)) {
                return string.Empty;
            }
            if (name.StartsWith(VoiceColorNamePrefix, StringComparison.OrdinalIgnoreCase)) {
                return name.Substring(VoiceColorNamePrefix.Length);
            }
            return name;
        }

        /// <summary>
        /// Splits "01: standard" / "01 standard" into ordinal "01" and body "standard".
        /// </summary>
        public static bool TrySplitVoiceColorDisplayName(
            string? displayName, out string? ordinal, out string body) {
            ordinal = null;
            body = displayName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(displayName)) {
                return false;
            }
            var text = displayName.Trim();
            // "01: sweet" or "01：sweet" (fullwidth colon) or "01 sweet"
            int i = 0;
            while (i < text.Length && char.IsDigit(text[i])) {
                i++;
            }
            if (i == 0 || i > 3) {
                return false;
            }
            int afterDigits = i;
            while (i < text.Length && char.IsWhiteSpace(text[i])) {
                i++;
            }
            bool hadColon = false;
            if (i < text.Length && (text[i] == ':' || text[i] == '：')) {
                hadColon = true;
                i++;
                while (i < text.Length && char.IsWhiteSpace(text[i])) {
                    i++;
                }
            }
            // Require separator (colon or space after digits) and a non-empty body.
            if (!hadColon && afterDigits == text.Length) {
                return false;
            }
            if (!hadColon && afterDigits < text.Length && !char.IsWhiteSpace(text[afterDigits])) {
                return false;
            }
            if (i >= text.Length) {
                return false;
            }
            ordinal = text.Substring(0, afterDigits);
            body = text.Substring(i);
            return !string.IsNullOrWhiteSpace(body);
        }

        public static float GetHeadMs(double frameMs) {
            return (float)(frameMs * headFrames);
        }

        public static float GetHeadMs(RenderPhrase phrase) {
            var singer = phrase.singer as DiffSingerSinger;
            if (singer == null) {
                throw new InvalidDataException("Singer is not DiffSingerSinger.");
            }
            return GetHeadMs(singer.dsConfig.frameMs());
        }

        public static float GetTailMs(double frameMs) {
            return (float)(frameMs * tailFrames);
        }

        public static float GetTailMs(RenderPhrase phrase) {
            var singer = phrase.singer as DiffSingerSinger;
            if (singer == null) {
                throw new InvalidDataException("Singer is not DiffSingerSinger.");
            }
            return GetTailMs(singer.dsConfig.frameMs());
        }

        /// <summary>
        /// Absolute ms of frame 0 in the padded model timeline (head SP, then any
        /// Smart-merge leading context + seam, then owned phones). Subsequent
        /// sub-phrases must use this — not <c>firstPhone - headMs</c> alone —
        /// or pitch/curves shift by the context duration.
        /// </summary>
        public static double InferenceStartMs(RenderPhrase phrase, double headMs) {
            if (phrase.phones == null || phrase.phones.Length == 0) {
                return phrase.positionMs - headMs;
            }
            double beforeFirstPhoneMs = headMs;
            if (phrase.smartLeadingContext is { } lead && lead.DurationMs > 0) {
                beforeFirstPhoneMs += lead.DurationMs;
                beforeFirstPhoneMs += Math.Max(0, phrase.phones[0].positionMs - lead.EndMs);
                return phrase.phones[0].positionMs - beforeFirstPhoneMs;
            }
            // Historic SampleCurve / layout anchor when there is no smart context.
            return phrase.positionMs - headMs;
        }

        /// <summary>Pitch/note timelines historically anchored at first phone − head.</summary>
        public static double PitchInferenceStartMs(RenderPhrase phrase, double headMs) {
            if (phrase.phones == null || phrase.phones.Length == 0) {
                return phrase.positionMs - headMs;
            }
            double beforeFirstPhoneMs = headMs;
            if (phrase.smartLeadingContext is { } lead && lead.DurationMs > 0) {
                beforeFirstPhoneMs += lead.DurationMs;
                beforeFirstPhoneMs += Math.Max(0, phrase.phones[0].positionMs - lead.EndMs);
            }
            return phrase.phones[0].positionMs - beforeFirstPhoneMs;
        }

        public static int[] DurationsMsToFrames(IEnumerable<double> durationsMs, double frameMs) {
            var result = new List<int>();
            double accumulatedMs = 0;
            int previousFrame = 0;
            foreach (var durationMs in durationsMs) {
                if (durationMs < 0) {
                    throw new InvalidDataException($"Negative DiffSinger duration: {durationMs} ms.");
                }
                accumulatedMs += durationMs;
                int frame = (int)Math.Round(accumulatedMs / frameMs + 0.5, MidpointRounding.ToEven);
                result.Add(frame - previousFrame);
                previousFrame = frame;
            }
            return result.ToArray();
        }

        /// <summary>
        /// Model segments of a phrase: head "SP", optional Smart-merge leading
        /// context, phonemes (with SP/AP per inter-phoneme gap), optional trailing
        /// context, and tail "SP". PhoneIndex is -1 for non-phonemes / context.
        /// </summary>
        public static List<(string Phoneme, double DurationMs, int PhoneIndex)> PaddedSegments(
            RenderPhrase phrase, double frameMs, int headFrames, int tailFrames) {
            var result = new List<(string, double, int)> { ("SP", headFrames * frameMs, -1) };
            if (phrase.smartLeadingContext is { } lead && lead.DurationMs > 0) {
                result.Add((lead.Phoneme, lead.DurationMs, -1));
                // Gap between leading context end and first owned phone (seam SP/AP).
                if (phrase.phones.Length > 0) {
                    double seamMs = phrase.phones[0].positionMs - lead.EndMs;
                    if (seamMs > 0) {
                        result.Add((phrase.smartLeadingSeamPhoneme ?? "SP", seamMs, -1));
                    }
                }
            }
            for (int i = 0; i < phrase.phones.Length; ++i) {
                if (i > 0) {
                    double gapMs = phrase.phones[i].positionMs - phrase.phones[i - 1].endMs;
                    if (gapMs > 0) {
                        string gapPh = "SP";
                        int gapIndex = i - 1;
                        if (phrase.interPhoneGapPhonemes != null
                            && gapIndex >= 0
                            && gapIndex < phrase.interPhoneGapPhonemes.Length
                            && !string.IsNullOrEmpty(phrase.interPhoneGapPhonemes[gapIndex])) {
                            gapPh = phrase.interPhoneGapPhonemes[gapIndex]!;
                        }
                        result.Add((gapPh, gapMs, -1));
                    }
                }
                result.Add((phrase.phones[i].phoneme, phrase.phones[i].durationMs, i));
            }
            if (phrase.smartTrailingContext is { } trail && trail.DurationMs > 0) {
                if (phrase.phones.Length > 0) {
                    double seamMs = trail.PositionMs - phrase.phones[^1].endMs;
                    if (seamMs > 0) {
                        result.Add((phrase.smartTrailingSeamPhoneme ?? "SP", seamMs, -1));
                    }
                }
                result.Add((trail.Phoneme, trail.DurationMs, -1));
            }
            result.Add(("SP", tailFrames * frameMs, -1));
            return result;
        }

        public static int[] PaddedPhoneDurations(RenderPhrase phrase, double frameMs, int headFrames, int tailFrames) {
            return DurationsMsToFrames(
                PaddedSegments(phrase, frameMs, headFrames, tailFrames).Select(s => s.DurationMs),
                frameMs);
        }

        /// <summary>
        /// The score notes the pitch predictor and the script export cover: notes
        /// that have at least one phoneme, plus the extension notes ("+") that
        /// continue one of them.
        ///
        /// A note without phonemes has no frames in the phone layout. An error note
        /// (or a note the phonemizer skipped, or a context note from the previous
        /// phrase) therefore must not get a note duration: it would push every
        /// following note later than its phonemes, which shifts the rendered pitch.
        /// </summary>
        public static RenderNote[] NotesForPitch(RenderPhrase phrase) {
            var withPhonemes = phrase.phones
                .Select(phone => phone.noteIndex)
                .ToHashSet();
            // UVoicePart.Validate resolves Extends to the root of the chain, so one
            // level is enough.
            return phrase.notes
                .Where(note => withPhonemes.Contains(note.noteIndex)
                    || (note.extends >= 0 && withPhonemes.Contains(note.extends)))
                .ToArray();
        }

        /// <summary>
        /// The pitch predictor's note timeline (note_midi, note_dur, note_rest) for
        /// the padded frame layout that starts at <paramref name="startMs"/>.
        /// <c>PaddedToRealNoteIndex</c> maps each entry to the index of the phrase
        /// note it follows, for the retake frame mask.
        /// </summary>
        public static (int[] NoteDur, float[] NoteMidi, bool[] NoteRest, int[] PaddedToRealNoteIndex) PaddedNoteTimeline(
            RenderPhrase phrase, double startMs, double frameMs, int totalFrames, Func<string, bool> isVowel) {
            var included = NotesForPitch(phrase);
            if (included.Length == 0) {
                throw new InvalidDataException("DiffSinger pitch prediction requires at least one note.");
            }
            var phraseIndexByNote = new Dictionary<RenderNote, int>();
            for (int i = 0; i < phrase.notes.Length; ++i) {
                phraseIndexByNote[phrase.notes[i]] = i;
            }
            var noteDurMsList = new List<double>();
            var noteMidiList = new List<float>();
            var noteRestList = new List<bool>();
            var paddedToRealNoteIndex = new List<int>();
            // Head padding. When the first note starts before the frame origin, only
            // its frames from startMs belong to the layout; trim that overlap from
            // the note instead of counting it a second time.
            double firstNoteStartMs = included[0].positionMs;
            double firstNoteOverlapMs = Math.Max(0, startMs - firstNoteStartMs);
            noteDurMsList.Add(Math.Max(0, firstNoteStartMs - startMs));
            noteMidiList.Add(included[0].adjustedTone);
            noteRestList.Add(true);
            paddedToRealNoteIndex.Add(phraseIndexByNote[included[0]]);
            double prevNoteEndMs = firstNoteStartMs;
            int prevRealIndex = -1;
            bool isFirstNote = true;
            foreach (var note in included) {
                int realIndex = phraseIndexByNote[note];
                double gapMs = note.positionMs - prevNoteEndMs;
                if (gapMs > 0) {
                    // Insert a rest note for the gap; associate it with the previous real note
                    noteDurMsList.Add(gapMs);
                    noteMidiList.Add(note.adjustedTone);
                    noteRestList.Add(true);
                    paddedToRealNoteIndex.Add(prevRealIndex);
                }
                double noteMs = note.durationMs;
                if (isFirstNote) {
                    noteMs = Math.Max(0, noteMs - firstNoteOverlapMs);
                    isFirstNote = false;
                }
                noteDurMsList.Add(noteMs);
                noteMidiList.Add(note.adjustedTone);
                paddedToRealNoteIndex.Add(realIndex);
                // Slur notes follow the previous note's rest status
                if (note.lyric.StartsWith("+")) {
                    noteRestList.Add(noteRestList[^1]);
                } else {
                    var phs = phrase.phones
                        .SkipWhile(ph => ph.end <= note.position + 1)
                        .TakeWhile(ph => ph.position < note.end - 1)
                        .ToArray();
                    bool isRest = phs.Length == 0
                        || phs.All(ph => ph.phoneme == "AP" || ph.phoneme == "SP"
                            || ph.phoneme == "PAU" || ph.phoneme == "sil"
                            || !isVowel(ph.phoneme));
                    noteRestList.Add(isRest);
                }
                prevNoteEndMs = note.positionMs + note.durationMs;
                prevRealIndex = realIndex;
            }
            // Tail padding
            noteDurMsList.Add(GetTailMs(frameMs));
            noteMidiList.Add(included[^1].adjustedTone);
            noteRestList.Add(true);
            paddedToRealNoteIndex.Add(prevRealIndex);

            // Set tone for each rest group using nearest non-rest note
            var noteRest = noteRestList;
            var noteMidi = noteMidiList.ToArray();
            if (noteRest.All(rest => rest)) {
                Array.Fill(noteMidi, 60f);
            } else {
                var restGroups = new List<Tuple<int, int>>();
                for (var i = 0; i < noteRest.Count; ++i) {
                    if (!noteRest[i]) continue;
                    var j = i + 1;
                    for (; j < noteRest.Count && noteRest[j]; ++j) { }
                    restGroups.Add(new Tuple<int, int>(i, j));
                    i = j;
                }
                foreach (var restGroup in restGroups) {
                    if (restGroup.Item1 == 0) {
                        Array.Fill(noteMidi, noteMidi[restGroup.Item2], 0, restGroup.Item2);
                    } else if (restGroup.Item2 == noteRest.Count) {
                        Array.Fill(noteMidi, noteMidi[restGroup.Item1 - 1], restGroup.Item1, noteRest.Count - restGroup.Item1);
                    } else {
                        int mid = (restGroup.Item1 + restGroup.Item2 + 1) / 2;
                        Array.Fill(noteMidi, noteMidi[restGroup.Item1 - 1], restGroup.Item1, mid - restGroup.Item1);
                        Array.Fill(noteMidi, noteMidi[restGroup.Item2], mid, restGroup.Item2 - mid);
                    }
                }
            }

            var noteDur = FitDurationSum(DurationsMsToFrames(noteDurMsList, frameMs), totalFrames);
            return (noteDur, noteMidi, noteRest.ToArray(), paddedToRealNoteIndex.ToArray());
        }

        /// <summary>
        /// The note arrays of the .ds export (note_seq, note_dur, note_slur) for the
        /// same notes as the pitch predictor, in milliseconds from the script offset.
        /// </summary>
        public static (int[] NoteSeq, double[] NoteDurMs, int[] NoteSlur) ScriptNoteTimeline(
            RenderPhrase phrase, double headMs, double tailMs) {
            var notes = NotesForPitch(phrase);
            if (notes.Length == 0) {
                throw new InvalidDataException("DiffSinger script export requires at least one note.");
            }
            double offsetMs = PitchInferenceStartMs(phrase, headMs);
            var noteSeq = new List<int> { 0 };
            var noteDurMs = new List<double> { Math.Max(0, notes[0].positionMs - offsetMs) };
            var noteSlur = new List<int> { 0 };
            double firstNoteOverlapMs = Math.Max(0, offsetMs - notes[0].positionMs);
            bool isFirstNote = true;
            double prevNoteEndMs = notes[0].positionMs;
            foreach (var note in notes) {
                double gapMs = note.positionMs - prevNoteEndMs;
                if (gapMs > 0) {
                    // Insert a rest note for the gap
                    noteSeq.Add(0);
                    noteDurMs.Add(gapMs);
                    noteSlur.Add(0);
                }
                double noteMs = note.durationMs;
                if (isFirstNote) {
                    noteMs = Math.Max(0, noteMs - firstNoteOverlapMs);
                    isFirstNote = false;
                }
                noteSeq.Add((note.lyric == "SP" || note.lyric == "AP") ? 0 : note.tone);
                noteDurMs.Add(noteMs);
                noteSlur.Add(note.lyric.StartsWith("+") ? 1 : 0);
                prevNoteEndMs = note.positionMs + note.durationMs;
            }
            noteSeq.Add(0);//tail padding
            noteDurMs.Add(tailMs);
            noteSlur.Add(0);//tail padding
            return (noteSeq.ToArray(), noteDurMs.ToArray(), noteSlur.ToArray());
        }

        public static long[] PaddedLanguageIds(
            RenderPhrase phrase, double frameMs, int headFrames, int tailFrames, Func<string, long> langIdByPhoneme) {
            return PaddedSegments(phrase, frameMs, headFrames, tailFrames)
                .Select(s => s.PhoneIndex >= 0 ? langIdByPhoneme(phrase.phones[s.PhoneIndex].phoneme) : 0L)
                .ToArray();
        }

        public static (Int64[] wordDiv, Int64[] wordDur) PaddedWordDivAndDur(
            RenderPhrase phrase, int[] phDur, Func<string, bool> isVowel, double frameMs, int headFrames, int tailFrames) {
            return WordDivAndDur(
                PaddedSegments(phrase, frameMs, headFrames, tailFrames), phDur, isVowel);
        }

        internal static (Int64[] wordDiv, Int64[] wordDur) WordDivAndDur(
            IReadOnlyList<(string Phoneme, double DurationMs, int PhoneIndex)> segments,
            int[] phDur, Func<string, bool> isVowel) {
            if (segments.Count == 0) {
                throw new InvalidDataException("DiffSinger word mode requires at least one phoneme.");
            }
            if (phDur.Length != segments.Count) {
                throw new InvalidDataException(
                    $"DiffSinger word mode duration length mismatch: {phDur.Length} durations for {segments.Count} padded tokens.");
            }

            var vowelIds = Enumerable.Range(0, segments.Count)
                .Where(i => segments[i].PhoneIndex >= 0 && isVowel(segments[i].Phoneme))
                .ToArray();
            if (vowelIds.Length == 0) {
                // The last real phoneme (the tail "SP" is the last segment).
                vowelIds = new int[] { segments.Count - 2 };
            }

            // Vowel indexes are in segment space (phones shifted by +1 for the
            // head "SP"), hence no +1 on the first word. The tail SP is its own
            // word in the .ds format, so do not merge it into the last vowel group.
            int tailIndex = segments.Count - 1;
            var wordDiv = vowelIds.Zip(vowelIds.Skip(1), (a, b) => (Int64)(b - a))
                .Prepend((Int64)vowelIds[0])
                .Append((Int64)(tailIndex - vowelIds[^1]))
                .Append(1L)
                .ToArray();

            if (wordDiv.Any(d => d <= 0)) {
                throw new InvalidDataException("DiffSinger word mode generated an empty word division.");
            }
            if (wordDiv.Sum() != phDur.Length) {
                throw new InvalidDataException(
                    $"DiffSinger word mode division mismatch: word_div sums to {wordDiv.Sum()} for {phDur.Length} padded tokens.");
            }

            var wordDur = new Int64[wordDiv.Length];
            int offset = 0;
            for (int i = 0; i < wordDiv.Length; ++i) {
                int length = (int)wordDiv[i];
                long sum = 0;
                for (int j = 0; j < length; ++j) {
                    sum += phDur[offset + j];
                }
                wordDur[i] = sum;
                offset += length;
            }
            if (wordDur.Sum() != phDur.Sum()) {
                throw new InvalidDataException(
                    $"DiffSinger word mode duration mismatch: word_dur sums to {wordDur.Sum()} for {phDur.Sum()} phone frames.");
            }
            return (wordDiv, wordDur);
        }

        public static int[] FitDurationSum(int[] durations, int totalFrames) {
            if (durations.Length == 0) {
                return durations;
            }
            var result = durations.ToArray();
            int delta = totalFrames - result.Sum();
            result[^1] += delta;
            if (result[^1] < 0) {
                int deficit = -result[^1];
                result[^1] = 0;
                for (int i = result.Length - 2; i >= 0 && deficit > 0; --i) {
                    int take = Math.Min(result[i], deficit);
                    result[i] -= take;
                    deficit -= take;
                }
                if (deficit > 0) {
                    throw new InvalidDataException(
                        $"Cannot fit DiffSinger durations to {totalFrames} frames.");
                }
            }
            return result;
        }

        public static double[] SampleCurve(RenderPhrase phrase, float[] curve, double defaultValue, double frameMs, int length, int headFrames, int tailFrames, Func<double, double> convert) {
            const int interval = 5;
            var result = new double[length];
            if (curve == null || curve.Length == 0) {
                Array.Fill(result, defaultValue);
                return result;
            }

            var startMs = InferenceStartMs(phrase, headFrames * frameMs);
            // Batch ms→tick once per curve sample instead of per-frame MsPosToTickPos.
            Span<int> tickBuf = length <= 4096
                ? stackalloc int[length]
                : new int[length];
            phrase.timeAxis.SampleMsToTickPos(startMs, frameMs, tickBuf);
            // pitches[0] is at position - pitchLeading (may include DiffSinger head SP).
            int leadingOffset = phrase.position - phrase.pitchLeading;
            for (int i = 0; i < length; i++) {
                int ticks = tickBuf[i] - leadingOffset;
                double index = (double)ticks / interval;
                if (index <= 0) {
                    result[i] = convert(curve[0]);
                } else if (index >= curve.Length - 1) {
                    result[i] = convert(curve[^1]);
                } else {
                    int index0 = (int)Math.Floor(index);
                    int index1 = index0 + 1;
                    double value = curve[index0] + (curve[index1] - curve[index0]) * (index - index0);
                    result[i] = convert(value);
                }
            }
            return result;
        }

        /// <summary>
        /// Shift base F0 (Hz) by a per-frame vocoder pitch curve in cents.
        /// Used only for the vocoder ONNX <c>f0</c> input (Melodyne-style tuning).
        /// </summary>
        public static float[] ApplyVocoderPitchCents(float[] baseF0Hz, double[] vocoderPitchCents) {
            if (baseF0Hz == null) {
                throw new ArgumentNullException(nameof(baseF0Hz));
            }
            var result = new float[baseF0Hz.Length];
            if (vocoderPitchCents == null || vocoderPitchCents.Length == 0) {
                Array.Copy(baseF0Hz, result, baseF0Hz.Length);
                return result;
            }
            int n = Math.Min(baseF0Hz.Length, vocoderPitchCents.Length);
            for (int i = 0; i < n; i++) {
                double cents = vocoderPitchCents[i];
                result[i] = cents == 0
                    ? baseF0Hz[i]
                    : baseF0Hz[i] * (float)Math.Pow(2, cents / 1200.0);
            }
            for (int i = n; i < baseF0Hz.Length; i++) {
                result[i] = baseF0Hz[i];
            }
            return result;
        }

        /// <summary>
        /// Scale acoustic F0 toward zero by AF0Z amount (0=unchanged, 100=full Zero). In-place.
        /// </summary>
        public static void ApplyAcousticF0ZeroAmount(float[] f0Hz, double[] amount0To100) {
            if (f0Hz == null || f0Hz.Length == 0 || amount0To100 == null || amount0To100.Length == 0) {
                return;
            }
            int n = Math.Min(f0Hz.Length, amount0To100.Length);
            for (int i = 0; i < n; i++) {
                double amount = Math.Clamp(amount0To100[i], 0, 100);
                if (amount <= 1e-6) {
                    continue;
                }
                f0Hz[i] *= (float)(1.0 - amount / 100.0);
            }
        }

        //MusicMath.Linear, but float numbers are used instead of double
        public static float LinearF(float x0, float x1, float y0, float y1, float x) {
            const float ep = 0.001f;
            if(x1 - x0 < ep){
                return y1;
            }
            return y0 + (y1 - y0) * (x - x0) / (x1 - x0);
        }

        /// <summary>
        /// Resample a curve to a new length.
        /// Used when the hopsize of the variance model is different from the hopsize of the acoustic model.
        /// </summary>
        /// <param name="curve">The curve to resample.</param>
        /// <param name="length">The new length of the curve.</param>
        public static float[] ResampleCurve(float[] curve, int length) {
            if (curve == null || curve.Length == 0) {
                return null;
            }
            if(length == curve.Length){
                return curve;
            }
            if(length == 1){
                return new float[]{curve[0]};
            }
            float[] result = new float[length];
            for (int i = 0; i < length; i++) {
                var x = (float)i / (length - 1) * (curve.Length - 1);
                int x0 = (int)x;
                int x1 = Math.Min(x0 + 1, curve.Length - 1);
                float y0 = curve[x0];
                float y1 = curve[x1];
                result[i] = LinearF(x0, x1, y0, y1, x);
            }
            return result;
        }

        public static float[] ResamplePaddedCurve(
                float[] curve, int length,
                int sourceHeadFrames, int sourceTailFrames,
                int targetHeadFrames, int targetTailFrames,
                float sourceFrameMs, float targetFrameMs) {
            if (curve == null || curve.Length == 0) {
                return null;
            }
            if (length == curve.Length
                    && sourceHeadFrames == targetHeadFrames
                    && sourceTailFrames == targetTailFrames
                    && Math.Abs(sourceFrameMs - targetFrameMs) < 0.001f) {
                return curve;
            }
            int sourceBodyFrames = curve.Length - sourceHeadFrames - sourceTailFrames;
            int targetBodyFrames = length - targetHeadFrames - targetTailFrames;
            if (sourceBodyFrames < 0 || targetBodyFrames < 0) {
                return ResampleCurve(curve, length, sourceFrameMs, targetFrameMs);
            }

            var result = new float[length];
            CopyResampledSegment(curve, 0, sourceHeadFrames, result, 0, targetHeadFrames,
                sourceFrameMs, targetFrameMs);
            CopyResampledSegment(curve, sourceHeadFrames, sourceBodyFrames,
                result, targetHeadFrames, targetBodyFrames, sourceFrameMs, targetFrameMs);
            CopyResampledSegment(curve, curve.Length - sourceTailFrames, sourceTailFrames,
                result, length - targetTailFrames, targetTailFrames, sourceFrameMs, targetFrameMs);
            return result;
        }

        static void CopyResampledSegment(
                float[] source, int sourceStart, int sourceLength,
                float[] target, int targetStart, int targetLength,
                float sourceFrameMs, float targetFrameMs) {
            if (targetLength <= 0) {
                return;
            }
            if (sourceLength <= 0) {
                Array.Fill(target, 0f, targetStart, targetLength);
                return;
            }
            var segment = new float[sourceLength];
            Array.Copy(source, sourceStart, segment, 0, sourceLength);
            var resampled = ResampleCurve(segment, targetLength, sourceFrameMs, targetFrameMs);
            Array.Copy(resampled, 0, target, targetStart, targetLength);
        }

        public static float[] ResampleCurve(float[] curve, int length, float sourceFrameMs, float targetFrameMs) {
            if (curve == null || curve.Length == 0) {
                return null;
            }
            if (length == curve.Length && Math.Abs(sourceFrameMs - targetFrameMs) < 0.001f) {
                return curve;
            }
            if (length == 1 || curve.Length == 1 || sourceFrameMs <= 0 || targetFrameMs <= 0) {
                return ResampleCurve(curve, length);
            }

            float[] result = new float[length];
            for (int i = 0; i < length; i++) {
                var x = i * targetFrameMs / sourceFrameMs;
                if (x <= 0) {
                    result[i] = curve[0];
                } else if (x >= curve.Length - 1) {
                    result[i] = curve[^1];
                } else {
                    int x0 = (int)Math.Floor(x);
                    int x1 = x0 + 1;
                    result[i] = LinearF(x0, x1, curve[x0], curve[x1], x);
                }
            }
            return result;
        }

        /// <summary>
        /// Validate the shape of a tensor.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="tensor">Tensor to be validated</param>
        /// <param name="expectedShape">Expected shape of the tensor, -1 means the length of the axis is dynamic</param>
        /// <returns></returns>
        public static bool ValidateShape<T>(Tensor<T> tensor, int[] expectedShape){
            var shape = tensor.Dimensions;
            if(shape.Length != expectedShape.Length){
                return false;
            }
            for (int i = 0; i < shape.Length; i++) {
                if(shape[i] != expectedShape[i] && expectedShape[i] != -1){
                    return false;
                }
            }
            return true;
        }

        public static string ShapeString<T>(Tensor<T> tensor){
            var shape = tensor.Dimensions;
            return "(" + string.Join(", ", shape.ToArray()) + ")";
        }

        public static Dictionary<string, int> LoadPhonemes(string filePath){
            switch(Path.GetExtension(filePath).ToLower()){
                case ".json":
                    return LoadPhonemesFromJson(filePath);
                default:
                    return LoadPhonemesFromTxt(filePath);
            }
        }

        static Dictionary<string, int> LoadPhonemesFromJson(string filePath){
            var json = File.ReadAllText(filePath, Encoding.UTF8);
            return JsonConvert.DeserializeObject<Dictionary<string, int>>(json);
        }

        static Dictionary<string, int> LoadPhonemesFromTxt(string filePath){
            var lines = File.ReadAllLines(filePath, Encoding.UTF8);
            var result = new Dictionary<string, int>();
            for (int i = 0; i < lines.Length; i++) {
                result[lines[i]] = i;
            }
            return result;
        }

        public static Dictionary<string, int> LoadLanguageIds(string filePath){
            var json = File.ReadAllText(filePath, Encoding.UTF8);
            return JsonConvert.DeserializeObject<Dictionary<string, int>>(json);
        }

        public static string PhonemeLanguage(string phoneme){
            if(phoneme.Contains("/")){
                return phoneme.Split("/")[0];
            }
            return "";
        }

        static readonly ConcurrentDictionary<Type, string?> phonemizerDictionaryCache = new();

        /// <summary>
        /// Shared Plushie duration pack under a Singers root.
        /// </summary>
        public const string PlushieSharedDsdurRelative = "PlushieShared/dsdur";

        /// <summary>
        /// Resolve the DiffSinger <c>dsdur</c> directory for a singer.
        /// Order: local <c>dsdur/</c> → <c>character.yaml</c>/<c>plushie.yaml</c> <c>dsdur:</c> →
        /// sibling/global <c>PlushieShared/dsdur</c> → local path (even if missing, for clear errors).
        /// </summary>
        public static string ResolveDsdurDirectory(USinger? singer) {
            if (singer == null || string.IsNullOrEmpty(singer.Location)) {
                return "dsdur";
            }
            string loc = singer.Location;
            string local = Path.Combine(loc, "dsdur");
            if (File.Exists(Path.Combine(local, "dsconfig.yaml"))) {
                return local;
            }

            string configured = singer.DsdurConfigured;
            if (string.IsNullOrWhiteSpace(configured)) {
                configured = TryReadConfiguredDsdur(loc);
            }

            if (!string.IsNullOrWhiteSpace(configured)) {
                string resolved = ResolveDsdurPathString(loc, configured.Trim().Trim('"'));
                if (File.Exists(Path.Combine(resolved, "dsconfig.yaml"))) {
                    return resolved;
                }
            }

            foreach (var shared in EnumeratePlushieSharedDsdurCandidates(loc)) {
                if (File.Exists(Path.Combine(shared, "dsconfig.yaml"))) {
                    return shared;
                }
            }

            return local;
        }

        static string? TryReadConfiguredDsdur(string singerLocation) {
            foreach (var name in new[] { "character.yaml", "plushie.yaml", "plushvoice.yaml" }) {
                var path = Path.Combine(singerLocation, name);
                if (!File.Exists(path)) {
                    continue;
                }
                try {
                    foreach (var raw in File.ReadLines(path)) {
                        var line = raw.Split('#')[0].Trim();
                        if (line.StartsWith("dsdur:", StringComparison.OrdinalIgnoreCase)
                                || line.StartsWith("dsdur_path:", StringComparison.OrdinalIgnoreCase)) {
                            int colon = line.IndexOf(':');
                            return line.Substring(colon + 1).Trim().Trim('"').Trim('\'');
                        }
                    }
                } catch {
                    // ignore unreadable config
                }
            }
            return null;
        }

        static string ResolveDsdurPathString(string singerLocation, string configured) {
            if (Path.IsPathRooted(configured)) {
                return Path.GetFullPath(configured);
            }
            // Singers-root relative: PlushieShared/dsdur
            if (configured.Replace('\\', '/').StartsWith("PlushieShared/", StringComparison.OrdinalIgnoreCase)
                    || configured.Replace('\\', '/').Equals("PlushieShared/dsdur", StringComparison.OrdinalIgnoreCase)) {
                string? singersRoot = Directory.GetParent(singerLocation)?.FullName;
                if (!string.IsNullOrEmpty(singersRoot)) {
                    return Path.GetFullPath(Path.Combine(singersRoot, configured));
                }
            }
            return Path.GetFullPath(Path.Combine(singerLocation, configured));
        }

        static IEnumerable<string> EnumeratePlushieSharedDsdurCandidates(string singerLocation) {
            string? parent = Directory.GetParent(singerLocation)?.FullName;
            if (!string.IsNullOrEmpty(parent)) {
                yield return Path.Combine(parent, "PlushieShared", "dsdur");
            }
            foreach (var root in PathManager.Inst.SingersPaths) {
                if (string.IsNullOrEmpty(root)) {
                    continue;
                }
                yield return Path.Combine(root, "PlushieShared", "dsdur");
            }
        }

        /// <summary>
        /// Filenames of dsdict*.yaml present in the voicebank root or resolved dsdur folder.
        /// </summary>
        public static HashSet<string> ListPhonemizerDictionaryFiles(USinger? singer) {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (singer == null || string.IsNullOrEmpty(singer.Location) || !Directory.Exists(singer.Location)) {
                return names;
            }
            void Scan(string dir) {
                if (!Directory.Exists(dir)) {
                    return;
                }
                foreach (var path in Directory.EnumerateFiles(dir, "dsdict*.yaml")) {
                    names.Add(Path.GetFileName(path));
                }
            }
            Scan(singer.Location);
            Scan(ResolveDsdurDirectory(singer));
            return names;
        }

        /// <summary>
        /// Dedicated dictionary filename for a DiffSinger phonemizer, or null if unknown
        /// (plugins / rhythmizer / non-DiffSinger).
        /// </summary>
        public static string? TryGetPhonemizerDictionaryFileName(PhonemizerFactory? factory) {
            if (factory?.type == null || !PhonemizerFactory.IsDiffSingerPhonemizer(factory)) {
                return null;
            }
            return phonemizerDictionaryCache.GetOrAdd(factory.type, _ => {
                try {
                    var phonemizer = factory.Create();
                    return phonemizer switch {
                        DiffSingerBasePhonemizer basePhonemizer => basePhonemizer.GetRequiredDictionaryFileName(),
                        DiffSingerRefinedPhonemizer refined => refined.GetRequiredDictionaryFileName(),
                        _ => null,
                    };
                } catch {
                    return null;
                }
            });
        }

        /// <summary>
        /// Splits DiffSinger phonemizers into those whose dedicated dictionary exists in the
        /// voicebank vs those that do not. Other singer types: all supported, none unsupported.
        /// </summary>
        public static void PartitionPhonemizersByDictionary(
            USinger? singer,
            IEnumerable<PhonemizerFactory> phonemizers,
            out PhonemizerFactory[] supported,
            out PhonemizerFactory[] unsupported) {
            var all = phonemizers?.ToArray() ?? Array.Empty<PhonemizerFactory>();
            if (singer?.SingerType != USingerType.DiffSinger) {
                supported = all;
                unsupported = Array.Empty<PhonemizerFactory>();
                return;
            }
            var present = ListPhonemizerDictionaryFiles(singer);
            if (present.Count == 0) {
                supported = all;
                unsupported = Array.Empty<PhonemizerFactory>();
                return;
            }
            var supportedList = new List<PhonemizerFactory>();
            var unsupportedList = new List<PhonemizerFactory>();
            foreach (var factory in all) {
                var dict = TryGetPhonemizerDictionaryFileName(factory);
                if (dict == null || present.Contains(dict)) {
                    supportedList.Add(factory);
                } else {
                    unsupportedList.Add(factory);
                }
            }
            supported = supportedList.ToArray();
            unsupported = unsupportedList
                .OrderBy(factory => factory.tag)
                .ThenBy(factory => factory.name)
                .ToArray();
        }
    }
}
