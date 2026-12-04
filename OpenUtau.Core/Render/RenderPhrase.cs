using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using K4os.Hash.xxHash;
using OpenUtau.Classic;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Render {
    /// <summary>Neighbor phoneme attached for DiffSinger Smart merge context (duration capped).</summary>
    public readonly struct SmartMergeContextPhone {
        public readonly string Phoneme;
        public readonly double DurationMs;
        public readonly int Tone;
        /// <summary>Absolute ms where this (possibly truncated) context segment starts.</summary>
        public readonly double PositionMs;
        /// <summary>
        /// Part-relative tick for note-to-note portamento: previous note end (leading)
        /// or next note start (trailing). Same target as in-phrase merge gaps.
        /// </summary>
        public readonly int NeighborNotePosition;
        /// <summary>Adjusted tone of <see cref="NeighborNotePosition"/>'s note.</summary>
        public readonly float NeighborNoteTone;

        public SmartMergeContextPhone(
                string phoneme, double durationMs, int tone, double positionMs,
                int neighborNotePosition, float neighborNoteTone) {
            Phoneme = phoneme;
            DurationMs = durationMs;
            Tone = tone;
            PositionMs = positionMs;
            NeighborNotePosition = neighborNotePosition;
            NeighborNoteTone = neighborNoteTone;
        }

        public double EndMs => PositionMs + DurationMs;
    }

    public class RenderNote {
        public readonly string lyric;
        public readonly int tone;
        public readonly int tuning;
        public readonly float adjustedTone;

        /// <summary>Index of the note in the part's note list.</summary>
        public readonly int noteIndex;
        /// <summary>Part note index of the note this one extends with "+", or -1.</summary>
        public readonly int extends;

        public readonly int position;
        public readonly int duration;
        public readonly int end;

        public readonly double positionMs;
        public readonly double durationMs;
        public readonly double endMs;

        public RenderNote(Pipeline.NoteSource note, TimeAxis axis, int partPosition, int phrasePosition) {
            lyric = note.Lyric;
            tone = note.Tone;
            tuning = note.Tuning;
            adjustedTone = note.AdjustedTone;
            noteIndex = note.Index;
            extends = note.Extends;

            position = partPosition + note.Position - phrasePosition;
            duration = note.Duration;
            end = position + duration;

            positionMs = axis.TickPosToMsPos(partPosition + note.Position);
            endMs = axis.TickPosToMsPos(partPosition + note.End);
            durationMs = endMs - positionMs;
        }
    }

    public class RenderPhone {
        // Relative ticks
        public readonly int position;
        public readonly int duration;
        public readonly int end;
        public readonly int leading;

        // Absolute milliseconds
        public readonly double positionMs;
        public readonly double durationMs;
        public readonly double endMs;
        public readonly double leadingMs;

        public readonly string phoneme;
        /// <summary>Optional DiffSinger blend target phoneme; null/empty = off.</summary>
        public readonly string? blendPhoneme;
        /// <summary>0–100 blend toward <see cref="blendPhoneme"/>; 0 = off.</summary>
        public readonly int blendWeight;
        public readonly int tone;
        /// <summary>Index of the owning note in the part's note list, or -1.</summary>
        public readonly int noteIndex;
        public readonly double tempo;
        public readonly UTempo[] tempos;

        // classic args
        public readonly double preutterMs;
        public readonly double overlapMs;
        public readonly double durCorrectionMs;
        public readonly string resampler;
        public readonly double adjustedTempo;
        public readonly Tuple<string, int?, string>[] flags;// flag, value, abbr. Abbr is kept here for flag filtering.
        public readonly string suffix;
        public readonly string suffix2; // only set when the part has an xsy curve
        public readonly float volume;
        public readonly float velocity;
        public readonly float modulation;
        public readonly bool direct;
        public readonly Vector2[] envelope;
        /// <summary>The per-phoneme values the expression graph drove, for display. Not part of the hash.</summary>
        public readonly IReadOnlyDictionary<string, float>? drivenExpressions;

        // voicevox & enunu args
        public readonly int toneShift;

        public UOto oto { get; private set; }
        public readonly UOto oto2;
        public ulong hash { get; private set; }

        // Masks the hashes of an xsy secondary-variant render so its cache
        // files stay distinct from the primary render's.
        internal const ulong Oto2HashMask = 0x5858585858585858;

        /// <summary>
        /// A copy of this phone carrying a different oto (the secondary oto of an
        /// xsy render) with the matching hash mask.
        /// </summary>
        internal RenderPhone WithOto(UOto oto) {
            var copy = (RenderPhone)MemberwiseClone();
            copy.oto = oto;
            copy.hash = hash ^ Oto2HashMask;
            return copy;
        }

        internal RenderPhone(Pipeline.PhraseSource source, Pipeline.PhonemeSource phoneme, int phrasePosition) {
            position = source.PartPosition + phoneme.Position - phrasePosition;
            duration = phoneme.Duration;
            end = position + duration;
            positionMs = phoneme.PositionMs;
            durationMs = phoneme.DurationMs;
            endMs = phoneme.EndMs;
            leadingMs = phoneme.Preutter;
            leading = phoneme.Leading;

            this.phoneme = phoneme.Phoneme;
            blendPhoneme = phoneme.BlendPhoneme;
            blendWeight = phoneme.BlendWeight;
            tone = phoneme.Tone;
            noteIndex = phoneme.NoteIndex;
            tempos = phoneme.Tempos;
            tempo = phoneme.Tempo;
            adjustedTempo = phoneme.AdjustedTempo;

            preutterMs = phoneme.Preutter;
            overlapMs = phoneme.Overlap;
            durCorrectionMs = phoneme.Preutter - phoneme.TailIntrude + phoneme.TailOverlap;

            resampler = phoneme.Resampler;
            flags = phoneme.Flags;
            suffix = phoneme.Suffix;
            suffix2 = phoneme.Suffix2;
            volume = phoneme.Volume;
            velocity = phoneme.Velocity;
            modulation = phoneme.Modulation;
            envelope = phoneme.Envelope;
            direct = phoneme.Direct;
            toneShift = phoneme.ToneShift;
            drivenExpressions = phoneme.Driven;

            oto = phoneme.Oto;
            oto2 = phoneme.Oto2;
            hash = Hash();
        }
        private ulong Hash() {
            using (var stream = new MemoryStream()) {
                using (var writer = new BinaryWriter(stream)) {
                    writer.Write(adjustedTempo);
                    writer.Write(duration);
                    writer.Write(phoneme ?? string.Empty);
                    writer.Write(blendPhoneme ?? string.Empty);
                    writer.Write(blendWeight);
                    writer.Write(tone);

                    writer.Write(resampler ?? string.Empty);
                    foreach (var flag in flags) {
                        writer.Write(flag.Item1);
                        if (flag.Item2.HasValue) {
                            writer.Write(flag.Item2.Value);
                        }
                    }
                    writer.Write(suffix);
                    if (suffix2 != null) {
                        writer.Write(suffix2);
                    }
                    writer.Write(volume);
                    writer.Write(velocity);
                    writer.Write(modulation);
                    writer.Write(direct);
                    writer.Write(leadingMs);
                    foreach (var point in envelope) {
                        writer.Write(point.X);
                        writer.Write(point.Y);
                    }
                    return XXH64.DigestOf(stream.ToArray());
                }
            }
        }
    }

    public class RenderPhrase {
        public readonly USinger singer;
        public readonly TimeAxis timeAxis;

        public readonly int position;
        public readonly int duration;
        public readonly int end;
        public readonly int leading;
        /// <summary>
        /// Ticks before <see cref="position"/> covered by <see cref="pitches"/>[0].
        /// Usually <see cref="leading"/>; DiffSinger may be larger to include head SP.
        /// </summary>
        public readonly int pitchLeading;
        /// <summary>
        /// Ticks after <see cref="end"/> covered by <see cref="pitches"/>.
        /// DiffSinger tail SP; 0 for other renderers.
        /// </summary>
        public readonly int pitchTrailing;

        public readonly double positionMs;
        public readonly double durationMs;
        public readonly double endMs;
        public readonly double leadingMs;

        public readonly RenderNote[] notes;
        public RenderPhone[] phones { get; private set; }
        /// <summary>
        /// Merge-gap bridge phoneme between phones[i] and phones[i+1] when they
        /// do not touch ("SP" or "AP"); null when there is no gap.
        /// </summary>
        public readonly string?[] interPhoneGapPhonemes;

        /// <summary>Smart merge: last phone of previous sub-phrase (capped), or null.</summary>
        public readonly SmartMergeContextPhone? smartLeadingContext;
        /// <summary>Smart merge: first phone of next sub-phrase (capped), or null.</summary>
        public readonly SmartMergeContextPhone? smartTrailingContext;
        /// <summary>Smart merge: this sub-phrase shares a seam SP/AP with the previous one.</summary>
        public readonly bool smartLeadingSeam;
        /// <summary>Smart merge: this sub-phrase shares a seam SP/AP with the next one.</summary>
        public readonly bool smartTrailingSeam;
        /// <summary>"SP" or "AP" on the leading seam (when <see cref="smartLeadingSeam"/>).</summary>
        public readonly string smartLeadingSeamPhoneme;
        /// <summary>"SP" or "AP" on the trailing seam (when <see cref="smartTrailingSeam"/>).</summary>
        public readonly string smartTrailingSeamPhoneme;

        public readonly float[] pitches;
        public readonly float[] pitchesBeforeBend;
        public readonly float[] pitchesBeforeDeviation;
        public readonly float[] dynamics;
        public readonly float[] gender;
        public readonly float[] breathiness;
        public readonly float[] toneShift;
        public readonly float[] vocoderPitch;
        public readonly float[] acousticF0Zero;
        public readonly float[] tension;
        public readonly float[] mouthOpening;
        public readonly float[] voicing;
        public readonly float[] xsy;
        public readonly Tuple<string, float[]>[] curves;//custom curves defined by renderer
        /// <summary>
        /// The curves the expression graph drove, in the curves' own units on the pitch grid, for display.
        /// Not part of the hash.
        /// </summary>
        public readonly IReadOnlyDictionary<string, float[]>? drivenCurves;
        public readonly ulong preEffectHash;
        public ulong hash { get; private set; }

        internal readonly IRenderer renderer;
        public readonly string wavtool;

        /// <summary>
        /// Precomputed phrase audio layout in absolute project milliseconds,
        /// including the leading pre-utter and the release tail, matching the
        /// slot layout used by the mix.
        /// </summary>
        public readonly PhraseLayout Layout;

        private readonly object cacheFilesLock = new object();
        private List<string> cacheFiles = new List<string>();

        /// <summary>
        /// The heavy phrase build over an immutable snapshot; pure over the
        /// snapshot, safe off the UI thread.
        /// </summary>
        internal RenderPhrase(
                Pipeline.PhraseSource source,
                Pipeline.PhonemeSource[] phonemes,
                int phraseStart,
                int phraseEnd,
                SmartMergeContextPhone? leadingContext = null,
                SmartMergeContextPhone? trailingContext = null,
                bool leadingSeam = false,
                bool trailingSeam = false,
                string leadingSeamPhoneme = "SP",
                string trailingSeamPhoneme = "SP") {
            smartLeadingContext = leadingContext;
            smartTrailingContext = trailingContext;
            smartLeadingSeam = leadingSeam;
            smartTrailingSeam = trailingSeam;
            smartLeadingSeamPhoneme = string.IsNullOrEmpty(leadingSeamPhoneme) ? "SP" : leadingSeamPhoneme;
            smartTrailingSeamPhoneme = string.IsNullOrEmpty(trailingSeamPhoneme) ? "SP" : trailingSeamPhoneme;
            var phrasePhonemes = phonemes
                .Skip(phraseStart)
                .Take(phraseEnd - phraseStart)
                .ToList();
            var notesOf = source.Notes;
            var uNotes = source.PhraseNotes(phraseStart, phraseEnd);
            if (notesOf[uNotes.First()].Prev != -1
                && notesOf[notesOf[uNotes.First()].Prev].End == notesOf[uNotes.First()].Position) {
                uNotes.Insert(0, notesOf[uNotes.First()].Prev);
            }
            if (notesOf[uNotes.Last()].Next != -1
                && notesOf[uNotes.Last()].End == notesOf[notesOf[uNotes.Last()].Next].Position) {
                uNotes.Add(notesOf[uNotes.Last()].Next);
            }

            singer = source.Singer;
            renderer = source.Renderer;
            wavtool = source.Wavtool;
            timeAxis = source.Axis;

            position = source.PartPosition + phrasePhonemes.First().Position;
            end = source.PartPosition + phrasePhonemes.Last().End;
            duration = end - position;

            notes = uNotes
                .Select(n => new RenderNote(notesOf[n], timeAxis, source.PartPosition, position))
                .ToArray();
            phones = phrasePhonemes
                .Select(p => new RenderPhone(source, p, position))
                .ToArray();
            interPhoneGapPhonemes = new string?[Math.Max(0, phrasePhonemes.Count - 1)];
            for (int gi = 1; gi < phrasePhonemes.Count; gi++) {
                if (phrasePhonemes[gi].Position > phrasePhonemes[gi - 1].End) {
                    interPhoneGapPhonemes[gi - 1] = source.GetMergeGapPhoneme(phrasePhonemes[gi - 1].End);
                }
            }

            leading = phones.First().leading;

            positionMs = phones.First().positionMs;
            endMs = phones.Last().endMs;
            durationMs = endMs - positionMs;
            leadingMs = phones.First().leadingMs;

            // DiffSinger model pads head/tail SP around the phones; extend the
            // pitch grid so piano-roll final pitch (and PITD) cover that padding.
            // Smart-merge seams also extend across the full shared SP/AP so the
            // curve between sub-phrases stays continuous.
            pitchLeading = leading;
            pitchTrailing = 0;
            if (singer is DiffSingerSinger dsSinger) {
                double frameMs = dsSinger.dsConfig.frameMs();
                float headMs = DiffSingerUtils.GetHeadMs(frameMs);
                float tailMs = DiffSingerUtils.GetTailMs(frameMs);
                int headStartAbs = timeAxis.MsPosToTickPos(positionMs - headMs);
                int tailEndAbs = timeAxis.MsPosToTickPos(endMs + tailMs);
                pitchLeading = Math.Max(leading, position - headStartAbs);
                pitchTrailing = Math.Max(0, tailEndAbs - end);
                if (smartLeadingSeam && smartLeadingContext is { } leadCtx) {
                    int seamStartAbs = timeAxis.MsPosToTickPos(leadCtx.EndMs);
                    pitchLeading = Math.Max(pitchLeading, position - seamStartAbs);
                    // Cover back to the previous note end for note-to-note portamento.
                    int partRelStart = position - source.PartPosition;
                    pitchLeading = Math.Max(pitchLeading, partRelStart - leadCtx.NeighborNotePosition);
                }
                if (smartTrailingSeam && smartTrailingContext is { } trailCtx) {
                    int seamEndAbs = timeAxis.MsPosToTickPos(trailCtx.PositionMs);
                    pitchTrailing = Math.Max(pitchTrailing, seamEndAbs - end);
                    // Cover forward to the next note start for note-to-note portamento.
                    int partRelEnd = end - source.PartPosition;
                    pitchTrailing = Math.Max(pitchTrailing, trailCtx.NeighborNotePosition - partRelEnd);
                }
            }

            const int pitchInterval = 5;
            int pitchStart = position - source.PartPosition - pitchLeading;
            int pitchEnd = end - source.PartPosition + pitchTrailing;
            pitches = new float[(pitchEnd - pitchStart) / pitchInterval + 1];
            int index = 0;
            // Create flat pitches
            foreach (int noteIdx in uNotes) {
                var note = notesOf[noteIdx];
                while (pitchStart + index * pitchInterval < note.End && index < pitches.Length) {
                    pitches[index] = note.AdjustedTone * 100;
                    index++;
                }
            }
            index = Math.Max(1, index);
            while (index < pitches.Length) {
                pitches[index] = pitches[index - 1];
                index++;
            }
            // The note pitch as steps, before vibrato and bends: for expression graphs to tell vibrato from pitch
            // bends, and where rendered pitch falls back to.
            float[]? pitchesBeforeVibrato = source.ExpressionGraph != null ? pitches.ToArray() : null;
            // Vibrato (skip notes bound to VPIT — those modulate vocoderPitch later)
            foreach (int noteIdx in uNotes) {
                var note = notesOf[noteIdx];
                if (note.Vibrato.Length <= 0 || note.VibratoToVpit) {
                    continue;
                }
                int startIndex = Math.Max(0, (int)Math.Ceiling((float)(note.Position - pitchStart) / pitchInterval));
                int endIndex = Math.Min(pitches.Length, (note.End - pitchStart) / pitchInterval);
                // Use tempo at note start to calculate vibrato period.
                float nPeriod = (float)(note.Vibrato.Period / note.DurationMs);
                for (int i = startIndex; i < endIndex; ++i) {
                    float nPos = (float)(pitchStart + i * pitchInterval - note.Position) / note.Duration;
                    var point = note.Vibrato.Evaluate(nPos, nPeriod, note);
                    pitches[i] = point.Y * 100;
                }
            }
            // Smooth merged-phrase rests from the previous note end to the next
            // note start (default portamento shape over the whole gap).
            ApplyInPhraseGapPortamento(pitches, uNotes, notesOf, pitchStart, pitchInterval);
            ApplySmartSeamPortamento(
                pitches, uNotes, notesOf, pitchStart, pitchInterval, timeAxis, source.PartPosition,
                smartLeadingContext, smartTrailingContext, smartLeadingSeam, smartTrailingSeam);
            // Snapshot for DiffSinger "acoustic flat pitch": notes + vibrato + gap
            // glide (before pitch points / PITD). Vocoder still uses full pitches.
            pitchesBeforeBend = pitches.ToArray();
            float[]? vibratoPitches = source.ExpressionGraph != null ? pitches.ToArray() : null;
            // Pitch points
            foreach (int noteIdx in uNotes) {
                var note = notesOf[noteIdx];
                var pitchPoints = note.PitchPoints
                    .Select(point => {
                        double nodePosMs = timeAxis.TickPosToMsPos(source.PartPosition + note.Position);
                        return new PitchPoint(
                               timeAxis.MsPosToTickPos(nodePosMs + point.X) - source.PartPosition,
                               point.Y * 10 + note.AdjustedTone * 100,
                               point.shape);
                    })
                    .ToList();
                if (pitchPoints.Count == 0) {
                    pitchPoints.Add(new PitchPoint(note.Position, note.AdjustedTone * 100, PitchPointShape.io, true));
                    pitchPoints.Add(new PitchPoint(note.End, note.AdjustedTone * 100, PitchPointShape.io, true));
                }
                // Smart-merge leading seam: do not stretch pitch points back into the
                // shared SP/AP — that would flatten note-to-note portamento.
                bool protectLeadingSeam = smartLeadingSeam && noteIdx == uNotes.First();
                if (noteIdx == uNotes.First() && pitchPoints[0].X > pitchStart && !protectLeadingSeam) {
                    pitchPoints.Insert(0, new PitchPoint(pitchStart, pitchPoints[0].Y, PitchPointShape.io, true));
                } else if (pitchPoints[0].X > note.Position) {
                    pitchPoints.Insert(0, new PitchPoint(note.Position, pitchPoints[0].Y, PitchPointShape.io, true));
                }
                if (pitchPoints.Last().X < note.End) {
                    pitchPoints.Add(new PitchPoint(note.End, pitchPoints.Last().Y, PitchPointShape.io, true));
                }
                // Default portamento starts ~40ms before the note. On short merged
                // rests that overlaps the gap and would flatten our full-gap glide.
                int pitchWriteMinX = pitchStart;
                int uPos = uNotes.IndexOf(noteIdx);
                if (uPos > 0 && notesOf[uNotes[uPos - 1]].End < note.Position) {
                    pitchWriteMinX = note.Position;
                }
                if (protectLeadingSeam) {
                    pitchWriteMinX = Math.Max(pitchWriteMinX, note.Position);
                }
                index = Math.Max(0, (int)((pitchPoints[0].X - pitchStart) / pitchInterval));
                if (pitchWriteMinX > pitchStart) {
                    index = Math.Max(index, Math.Max(0, (int)((pitchWriteMinX - pitchStart) / pitchInterval)));
                }

                for (int i = 0; i < pitchPoints.Count - 1; i++) {
                    PitchPoint point_1 = i == 0 ? pitchPoints[i] : pitchPoints[i - 1];
                    PitchPoint point0 = pitchPoints[i];
                    PitchPoint point1 = pitchPoints[i + 1];
                    PitchPoint point2 = i >= pitchPoints.Count - 2 ? pitchPoints[i + 1] : pitchPoints[i + 2];
                    int x = pitchStart + index * pitchInterval;

                    if (note.PitchPoints.Count > 2 && point0.shape == PitchPointShape.sp && !point1.autoCompleted) {
                        var curve = new CubicSplineSegment(
                            point_1.X, point_1.Y,
                            point0.X, point0.Y,
                            point1.X, point1.Y,
                            point2.X, point2.Y);
                        while (x < point1.X && index < pitches.Length) {
                            if (x >= pitchWriteMinX) {
                                float pitch = (float)curve.GetY(x);
                                float basePitch = note.Prev != -1 && x < notesOf[note.Prev].End
                                    ? notesOf[note.Prev].AdjustedTone * 100
                                    : note.AdjustedTone * 100;
                                pitches[index] += pitch - basePitch;
                            }
                            index++;
                            x += pitchInterval;
                        }
                    } else {
                        while (x < point1.X && index < pitches.Length) {
                            if (x >= pitchWriteMinX) {
                                float pitch = (float)MusicMath.InterpolateShape(point0.X, point1.X, point0.Y, point1.Y, x, point0.shape);
                                float basePitch = note.Prev != -1 && x < notesOf[note.Prev].End
                                    ? notesOf[note.Prev].AdjustedTone * 100
                                    : note.AdjustedTone * 100;
                                pitches[index] += pitch - basePitch;
                            }
                            index++;
                            x += pitchInterval;
                        }
                    }
                }
            }
            // Restore full-gap glide after pitch points (short gaps were inside the
            // next note's default -40ms portamento window).
            ApplyInPhraseGapPortamento(pitches, uNotes, notesOf, pitchStart, pitchInterval);
            ApplySmartSeamPortamento(
                pitches, uNotes, notesOf, pitchStart, pitchInterval, timeAxis, source.PartPosition,
                smartLeadingContext, smartTrailingContext, smartLeadingSeam, smartTrailingSeam);
            // Notes, pitch bends and vibrato, for expression graphs.
            float[]? parametricPitches = source.ExpressionGraph != null ? pitches.ToArray() : null;
            // Mod plus
            if (source.ModpSupported && source.ClassicSinger != null) {
                var cSinger = source.ClassicSinger;
                foreach (var phoneme in phrasePhonemes) {
                    var phonemeModp = phoneme.ModpRaw;
                    if (phonemeModp == 0) {
                        continue;
                    }

                    try {
                        if (phoneme.Oto.Frq == null) {
                            phoneme.Oto.Frq = new OtoFrq(phoneme.Oto, cSinger.Frqs);
                        }
                        if (phoneme.Oto.Frq.loaded == false) {
                            continue;
                        }
                        var frq = phoneme.Oto.Frq;
                        UTempo[] noteTempos = phoneme.NoteTempos;
                        var tempo = noteTempos.Length > 0 ? noteTempos[0].bpm : source.DefaultBpm; // compromise 妥協！
                        var frqIntervalTick = MusicMath.TempoMsToTick(tempo, (double)1 * 1000 / 44100 * frq.hopSize);
                        double consonantStretch = Math.Pow(2f, 1.0f - phoneme.VelRaw / 100f);

                        var preutter = MusicMath.TempoMsToTick(tempo, Math.Min(phoneme.Preutter, phoneme.Oto.Preutter * consonantStretch));
                        int startIndex = Math.Max(0, (int)Math.Floor((phoneme.Position - pitchStart - preutter) / pitchInterval));
                        int position = (int)Math.Round((double)((phoneme.Position - pitchStart) / pitchInterval));
                        int startStretch = position + (int)Math.Round(MusicMath.TempoMsToTick(tempo, (phoneme.Oto.Consonant - phoneme.Oto.Preutter) * consonantStretch) / pitchInterval);
                        int endIndex = Math.Min(pitches.Length, (int)Math.Ceiling(phoneme.End - pitchStart - MusicMath.TempoMsToTick(tempo, phoneme.TailIntrude - phoneme.TailOverlap)) / pitchInterval);

                        double stretch = 1;
                        if (frq.toneDiffStretch.Length * frqIntervalTick < ((double)endIndex - startStretch) * pitchInterval) {
                            stretch = ((double)endIndex - startStretch) * pitchInterval / (frq.toneDiffStretch.Length * frqIntervalTick);
                        }
                        var env0 = new Vector2(0, 0);
                        var env1 = new Vector2((phoneme.Envelope[1].X - phoneme.Envelope[0].X) / (phoneme.Envelope[4].X - phoneme.Envelope[0].X), 100);
                        var env3 = new Vector2((phoneme.Envelope[3].X - phoneme.Envelope[0].X) / (phoneme.Envelope[4].X - phoneme.Envelope[0].X), 100);
                        var env4 = new Vector2(1, 0);

                        for (int i = 0; startStretch + i <= endIndex; i++) {
                            var pit = startStretch + i;
                            if (pit >= pitches.Length) break;
                            var frqPoint = i * (pitchInterval / frqIntervalTick) / stretch;
                            var frqPointMin = Math.Clamp((int)Math.Floor(frqPoint), 0, frq.toneDiffStretch.Length - 1);
                            var frqPointMax = Math.Clamp((int)Math.Ceiling(frqPoint), 0, frq.toneDiffStretch.Length - 1);
                            var diff = MusicMath.Linear(frqPointMin, frqPointMax, frq.toneDiffStretch[frqPointMin], frq.toneDiffStretch[frqPointMax], frqPoint);
                            diff = diff * phonemeModp / 100;
                            diff = Fade(diff, pit);
                            pitches[pit] = pitches[pit] + (float)(diff * 100);
                        }
                        for (int i = 0; startStretch + i - 1 >= startIndex; i--) {
                            var pit = startStretch + i - 1;
                            if (pit > endIndex || pit >= pitches.Length) continue;
                            var frqPoint = frq.toneDiffFix.Length + (i * (pitchInterval / frqIntervalTick) / consonantStretch);
                            var frqPointMin = Math.Clamp((int)Math.Floor(frqPoint), 0, frq.toneDiffFix.Length - 1);
                            var frqPointMax = Math.Clamp((int)Math.Ceiling(frqPoint), 0, frq.toneDiffFix.Length - 1);
                            var diff = MusicMath.Linear(frqPointMin, frqPointMax, frq.toneDiffFix[frqPointMin], frq.toneDiffFix[frqPointMax], frqPoint);
                            diff = diff * phonemeModp / 100;
                            diff = Fade(diff, pit);
                            pitches[pit] = pitches[pit] + (float)(diff * 100);
                        }
                        double Fade(double diff, int pit) {
                            var percentage = (double)(pit - startIndex) / (endIndex - startIndex);
                            if (phoneme.NextAdjacent && percentage > env3.X) {
                                diff = diff * Math.Clamp(MusicMath.Linear(env3.X, env4.X, env3.Y, env4.Y, percentage), 0, 100) / 100;
                            }
                            if (phoneme.PrevAdjacent && percentage < env1.X) {
                                diff = diff * Math.Clamp(MusicMath.Linear(env0.X, env1.X, env0.Y, env1.Y, percentage), 0, 100) / 100;
                            }
                            return diff;
                        }
                    } catch(Exception e) {
                        Log.Error(e, "Failed to compute mod plus.");
                    }
                }
            }

            // PITD
            pitchesBeforeDeviation = pitches.ToArray();
            var pitchCurve = source.Curves.FirstOrDefault(c => c.Abbr == Format.Ustx.PITD);
            if (pitchCurve != null && !pitchCurve.IsEmpty) {
                for (int i = 0; i < pitches.Length; ++i) {
                    pitches[i] += pitchCurve.Sample(pitchStart + i * pitchInterval);
                }
            }

            // The track's expression graph, on the same tick grid as the drawn curves: first the pitch, then the curves.
            Dictionary<string, float[]>? graphCurves = null;
            Dictionary<string, float[]>? drivenCurveValues = null;
            if (source.ExpressionGraph != null) {
                var ticks = new int[pitches.Length];
                var modPlus = new float[pitches.Length];
                var vibrato = new float[pitches.Length];
                var pitchBend = new float[pitches.Length];
                for (int i = 0; i < ticks.Length; ++i) {
                    ticks[i] = pitchStart + i * pitchInterval;
                    modPlus[i] = pitchesBeforeDeviation[i] - parametricPitches![i];
                    vibrato[i] = vibratoPitches![i] - pitchesBeforeVibrato![i];
                    pitchBend[i] = parametricPitches[i] - vibrato[i];
                }
                var phrasePitch = new ExpressionGraph.PhrasePitch(pitchStart, pitchInterval,
                    pitchBend, vibrato, modPlus, pitchesBeforeVibrato);
                var context = new ExpressionGraph.GraphContext(source, phrasePitch, phraseStart);
                var drivenPitch = source.ExpressionGraph.EvaluatePitch(context, ticks);
                if (drivenPitch != null) {
                    Array.Copy(drivenPitch, pitches, pitches.Length);
                }
                graphCurves = source.ExpressionGraph.Evaluate(context, ticks);
            }

            var curves = new List<Tuple<string, float[]>>();

            for (int d = 0; d < source.CurveDescriptors.Length; ++d) {
                var descriptor = source.CurveDescriptors[d];
                var curve = source.Curves.FirstOrDefault(c => c.Abbr == descriptor.abbr)
                    ?? Pipeline.CurveSource.Empty(
                        descriptor.abbr, source.CurveDescriptorDefaults[d], (float)descriptor.min);
                Func<float, Pipeline.CurveSource, float> convert = ((x, _) => x);
                if (curve.Abbr == Format.Ustx.DYN) {
                    convert = ((x, c) => x == c.Min ? 0 : (float)MusicMath.DecibelToLinear(x * 0.1));
                }
                float[] curveSampled;
                if (graphCurves != null && curve.Abbr != Format.Ustx.PITD
                        && graphCurves.TryGetValue(curve.Abbr, out var driven)) {
                    // Kept within the range the curve could be drawn in.
                    curveSampled = new float[driven.Length];
                    var shown = new float[driven.Length];
                    for (int i = 0; i < driven.Length; ++i) {
                        shown[i] = Math.Clamp(driven[i], descriptor.min, descriptor.max);
                        curveSampled[i] = convert(shown[i], curve);
                    }
                    drivenCurveValues ??= new Dictionary<string, float[]>();
                    drivenCurveValues[curve.Abbr] = shown;
                } else {
                    curveSampled = SampleCurve(curve, pitchStart, pitches.Length, convert);
                }
                switch (curve.Abbr) {
                    case Format.Ustx.PITD: break;
                    case Format.Ustx.DYN : dynamics = curveSampled; break;
                    case Format.Ustx.SHFC: toneShift = curveSampled; break;
                    case DiffSinger.DiffSingerUtils.VPIT: vocoderPitch = curveSampled; break;
                    case DiffSinger.DiffSingerUtils.AF0Z: acousticF0Zero = curveSampled; break;
                    case Format.Ustx.GENC: gender = curveSampled; break;
                    case Format.Ustx.TENC: tension = curveSampled; break;
                    case Format.Ustx.OPEC: mouthOpening = curveSampled; break;
                    case Format.Ustx.BREC: breathiness = curveSampled; break;
                    case Format.Ustx.VOIC: voicing = curveSampled; break;
                    case Format.Ustx.XSY:
                        xsy = curveSampled;
                        foreach (var phone in phones) {
                            int startIdx = Math.Max(0, (phone.position - phone.leading - pitchStart) / pitchInterval);
                            int endIdx = Math.Min(xsy.Length, Math.Max(0, (phone.position - pitchStart) / pitchInterval));
                            for (int k = startIdx; k < endIdx; k++) {
                                xsy[k] = 0f;
                            }
                        }
                        break;
                    default:
                        curves.Add(Tuple.Create(curve.Abbr,curveSampled));
                        break;
                }
            }
            // Vibrato bound to VPIT: add cents onto vocoder pitch (acoustic stays flat).
            foreach (int noteIdx in uNotes) {
                var note = notesOf[noteIdx];
                if (!note.VibratoToVpit || note.Vibrato.Length <= 0 || note.DurationMs <= 0) {
                    continue;
                }
                if (vocoderPitch == null) {
                    vocoderPitch = new float[pitches.Length];
                }
                int startIndex = Math.Max(0, (int)Math.Ceiling((float)(note.Position - pitchStart) / pitchInterval));
                int endIndex = Math.Min(pitches.Length, (note.End - pitchStart) / pitchInterval);
                float nPeriod = (float)(note.Vibrato.Period / note.DurationMs);
                for (int i = startIndex; i < endIndex; ++i) {
                    float nPos = (float)(pitchStart + i * pitchInterval - note.Position) / note.Duration;
                    var point = note.Vibrato.Evaluate(nPos, nPeriod, note);
                    vocoderPitch[i] += point.Y * 100 - note.AdjustedTone * 100;
                }
            }
            // Linking vibrato and volume
            // int dynamicsInterval = 5;
            foreach (int noteIdx in uNotes) {
                var note = notesOf[noteIdx];
                if (note.Vibrato.Length <= 0 || note.Vibrato.VolLink == 0) {
                    continue;
                }
                if (dynamics == null) {
                    dynamics = new float[pitches.Length];
                }
                int startIndex = Math.Max(0, (int)Math.Ceiling((float)(note.Position - pitchStart) / pitchInterval));
                int endIndex = Math.Min(pitches.Length, (note.End - pitchStart) / pitchInterval);
                float nPeriod = (float)(note.Vibrato.Period / note.DurationMs);
                for (int i = startIndex; i < endIndex; ++i) {
                    float nPos = (float)(pitchStart + i * pitchInterval - note.Position) / note.Duration;
                    float ratio = note.Vibrato.EvaluateVolume(nPos, nPeriod);
                    dynamics[i] = dynamics[i] * ratio;
                }
            }
            this.curves = curves.ToArray();
            drivenCurves = drivenCurveValues;
            preEffectHash = Hash(false);
            hash = Hash(true);

            try {
                var layout = renderer.Layout(this);
                double startMs = layout.positionMs - layout.leadingMs;
                Layout = new PhraseLayout(startMs, startMs + layout.estimatedLengthMs, layout.leadingMs, layout.estimatedLengthMs);
            } catch {
                // Layout can fail when the singer is not usable; fall back
                // to the phoneme span.
                Layout = new PhraseLayout(positionMs, endMs, 0, endMs - positionMs);
            }
        }

        private static float[] SampleCurve(Pipeline.CurveSource curve, int start, int length, Func<float, Pipeline.CurveSource, float> convert) {
            const int interval = 5;
            var result = new float[length];
            for (int i = 0; i < length; ++i) {
                result[i] = convert(curve.Sample(start + i * interval), curve);
            }
            return result;
        }

        /// <summary>
        /// Note-to-note portamento across a Smart-merge seam — same span/shape as
        /// <see cref="ApplyInPhraseGapPortamento"/> (prev note end → next note start).
        /// </summary>
        static void ApplySmartSeamPortamento(
                float[] pitches,
                List<int> uNotes,
                Pipeline.NoteSource[] notesOf,
                int pitchStart,
                int pitchInterval,
                TimeAxis timeAxis,
                int partPosition,
                SmartMergeContextPhone? leadingContext,
                SmartMergeContextPhone? trailingContext,
                bool leadingSeam,
                bool trailingSeam) {
            if (pitches.Length == 0 || uNotes.Count == 0) {
                return;
            }
            var shape = NotePresets.Default.DefaultPitchShape;
            void WriteGlide(int glideStartTick, int glideEndTick, float y0, float y1) {
                if (glideEndTick <= glideStartTick) {
                    return;
                }
                int iStart = Math.Max(0, (int)Math.Ceiling((double)(glideStartTick - pitchStart) / pitchInterval));
                int iEnd = Math.Min(pitches.Length, (int)Math.Ceiling((double)(glideEndTick - pitchStart) / pitchInterval));
                for (int i = iStart; i < iEnd; i++) {
                    int x = pitchStart + i * pitchInterval;
                    pitches[i] = (float)MusicMath.InterpolateShape(glideStartTick, glideEndTick, y0, y1, x, shape);
                }
            }
            if (trailingSeam && trailingContext is { } trail) {
                var last = notesOf[uNotes[^1]];
                // Target the next musical note start — not the next phone / fade end.
                WriteGlide(
                    last.End, trail.NeighborNotePosition,
                    last.AdjustedTone * 100, trail.NeighborNoteTone * 100f);
            }
            if (leadingSeam && leadingContext is { } lead) {
                var first = notesOf[uNotes[0]];
                WriteGlide(
                    lead.NeighborNotePosition, first.Position,
                    lead.NeighborNoteTone * 100f, first.AdjustedTone * 100);
            }
        }

        /// <summary>
        /// Across rests inside one phrase (merged phrases), glide from the previous
        /// note's end to the next note's start with the default portamento shape.
        /// </summary>
        static void ApplyInPhraseGapPortamento(
                float[] pitches,
                List<int> uNotes,
                Pipeline.NoteSource[] notesOf,
                int pitchStart,
                int pitchInterval) {
            if (pitches.Length == 0 || uNotes.Count < 2) {
                return;
            }
            var shape = NotePresets.Default.DefaultPitchShape;
            for (int n = 1; n < uNotes.Count; n++) {
                var prev = notesOf[uNotes[n - 1]];
                var next = notesOf[uNotes[n]];
                if (prev.End >= next.Position) {
                    continue;
                }
                int glideStart = prev.End;
                int glideEnd = next.Position;
                float y0 = prev.AdjustedTone * 100;
                float y1 = next.AdjustedTone * 100;
                int iStart = Math.Max(0, (int)Math.Ceiling((double)(glideStart - pitchStart) / pitchInterval));
                int iEnd = Math.Min(pitches.Length, (int)Math.Ceiling((double)(glideEnd - pitchStart) / pitchInterval));
                for (int i = iStart; i < iEnd; i++) {
                    int x = pitchStart + i * pitchInterval;
                    pitches[i] = (float)MusicMath.InterpolateShape(glideStart, glideEnd, y0, y1, x, shape);
                }
            }
        }

        private ulong Hash(bool postEffect) {
            using (var stream = new MemoryStream()) {
                using (var writer = new BinaryWriter(stream)) {
                    writer.Write(singer?.Id ?? string.Empty);
                    writer.Write(renderer?.ToString() ?? "");
                    writer.Write(wavtool ?? "");
                    writer.Write(timeAxis.Timestamp);
                    foreach (var phone in phones) {
                        writer.Write(phone.hash);
                    }
                    if (interPhoneGapPhonemes != null) {
                        foreach (var gapPh in interPhoneGapPhonemes) {
                            writer.Write(gapPh ?? string.Empty);
                        }
                    }
                    writer.Write(smartLeadingSeam);
                    writer.Write(smartTrailingSeam);
                    writer.Write(smartLeadingSeamPhoneme ?? "SP");
                    writer.Write(smartTrailingSeamPhoneme ?? "SP");
                    if (smartLeadingContext is { } leadCtx) {
                        writer.Write(leadCtx.Phoneme ?? string.Empty);
                        writer.Write(leadCtx.DurationMs);
                        writer.Write(leadCtx.Tone);
                        writer.Write(leadCtx.NeighborNotePosition);
                        writer.Write(leadCtx.NeighborNoteTone);
                    } else {
                        writer.Write(string.Empty);
                        writer.Write(0.0);
                        writer.Write(0);
                        writer.Write(0);
                        writer.Write(0f);
                    }
                    if (smartTrailingContext is { } trailCtx) {
                        writer.Write(trailCtx.Phoneme ?? string.Empty);
                        writer.Write(trailCtx.DurationMs);
                        writer.Write(trailCtx.Tone);
                        writer.Write(trailCtx.NeighborNotePosition);
                        writer.Write(trailCtx.NeighborNoteTone);
                    } else {
                        writer.Write(string.Empty);
                        writer.Write(0.0);
                        writer.Write(0);
                        writer.Write(0);
                        writer.Write(0f);
                    }
                    if (postEffect) {
                        foreach (var array in new float[][] { pitches, dynamics, gender, breathiness, toneShift, vocoderPitch, acousticF0Zero, tension, mouthOpening, voicing, xsy }) {
                            if (array == null) {
                                writer.Write("null");
                            } else {
                                foreach (var v in array) {
                                    writer.Write(v);
                                }
                            }
                        }
                        foreach(var curve in curves) {
                            writer.Write(curve.Item1);
                            foreach(var v in curve.Item2) {
                                writer.Write(v);
                            }
                        }
                    }
                    return XXH64.DigestOf(stream.ToArray());
                }
            }
        }

        /// <summary>
        /// The secondary variant of an xsy cross-synthesis render: a separate phrase
        /// in which every phone that has an oto2 carries the oto2 instead of the oto,
        /// with the xsy hash mask applied. The live phrase is never mutated. The copy
        /// shares the cache-file list, so both variants' cache files are cleaned up
        /// together.
        /// </summary>
        internal static RenderPhrase BuildXsyVariant(RenderPhrase src) {
            var variant = (RenderPhrase)src.MemberwiseClone();
            var phones = new RenderPhone[src.phones.Length];
            for (int i = 0; i < src.phones.Length; ++i) {
                var phone = src.phones[i];
                phones[i] = phone.oto2 != null ? phone.WithOto(phone.oto2) : phone;
            }
            variant.phones = phones;
            variant.hash = src.hash ^ RenderPhone.Oto2HashMask;
            return variant;
        }

        /// <summary>
        /// Synchronous snapshot + build, for script and test callers.
        /// </summary>
        public static List<RenderPhrase> FromPart(UProject project, UTrack track, UVoicePart part) {
            var source = Pipeline.PhraseSource.FromPart(project, track, part, 0);
            if (source == null) {
                return new List<RenderPhrase>();
            }
            return source.BuildPhrases().ToList();
        }

        public void AddCacheFile(string file) {
            if (string.IsNullOrWhiteSpace(file)) return;
            var filename = Path.GetFileNameWithoutExtension(file);
            lock (cacheFilesLock) {
                if (!cacheFiles.Contains(filename)) {
                    cacheFiles.Add(filename);
                }
            }
        }

        public void DeleteCacheFiles() {
            string[] filenames;
            lock (cacheFilesLock) {
                filenames = cacheFiles.ToArray();
                cacheFiles.Clear();
            }
            foreach (var filename in filenames) {
                var files = Directory.EnumerateFiles(PathManager.Inst.CachePath, $"{filename}*");
                foreach (var file in files) {
                    try {
                        File.Delete(file);
                    } catch (Exception e) {
                        Log.Error(e, $"Failed to delete file {file}");
                    }
                }
            }

            if (singer is ClassicSinger cSinger && cSinger.Frqs != null) {
                foreach (var oto in phones.Select(p => p.oto).Distinct()) {
                    oto.Frq = null;
                    cSinger.Frqs.Remove(oto.File);
                }
            }
        }
    }
}
