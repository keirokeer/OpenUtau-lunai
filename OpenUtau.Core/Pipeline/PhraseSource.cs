using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using OpenUtau.Classic;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Pipeline {
    /// <summary>
    /// Immutable copy of a note's phrase-build inputs.
    /// </summary>
    public sealed class NoteSource {
        public readonly int Index;
        public readonly int Position;
        public readonly int Duration;
        public readonly int End;
        public readonly int ExtendedDuration;
        public readonly string Lyric;
        public readonly int Tone;
        public readonly int Tuning;
        public readonly float AdjustedTone;
        public readonly double DurationMs;
        public readonly bool OverlapError;
        // Index into PhraseSource.Notes, or -1.
        public readonly int Prev;
        public readonly int Next;
        public readonly int Extends;
        public readonly VibratoSource Vibrato;
        /// <summary>When true, vibrato modulates VPIT instead of the main pitch array.</summary>
        public readonly bool VibratoToVpit;
        public readonly List<PitchPoint> PitchPoints;

        internal NoteSource(
                int index, UNote note, TimeAxis axis, int partPosition,
                int prev, int next, int extends) {
            Index = index;
            Position = note.position;
            Duration = note.duration;
            End = note.End;
            ExtendedDuration = note.ExtendedDuration;
            Lyric = note.lyric;
            Tone = note.tone;
            Tuning = note.tuning;
            AdjustedTone = note.AdjustedTone;
            DurationMs = axis.MsBetweenTickPos(partPosition + note.position, partPosition + note.End);
            OverlapError = note.OverlapError;
            Prev = prev;
            Next = next;
            Extends = extends;
            Vibrato = new VibratoSource(note.vibrato);
            VibratoToVpit = note.vibratoToVpit;
            PitchPoints = note.pitch.data
                .Select(p => new PitchPoint(p.X, p.Y, p.shape, p.autoCompleted))
                .ToList();
        }
    }

    /// <summary>
    /// Immutable copy of the vibrato curve; the evaluation math must stay
    /// bit-identical to the live one.
    /// </summary>
    public sealed class VibratoSource {
        public readonly float Length;
        public readonly float Period;
        public readonly float Depth;
        public readonly float In;
        public readonly float Out;
        public readonly float Shift;
        public readonly float Drift;
        public readonly float VolLink;

        public VibratoSource(UVibrato source) {
            Length = source.length;
            Period = source.period;
            Depth = source.depth;
            In = source.@in;
            Out = source.@out;
            Shift = source.shift;
            Drift = source.drift;
            VolLink = source.volLink;
        }

        public float NormalizedStart => 1f - Length / 100f;

        public Vector2 Evaluate(float nPos, float nPeriod, NoteSource note) {
            float nStart = NormalizedStart;
            float nIn = Length / 100f * In / 100f;
            float nInPos = nStart + nIn;
            float nOut = Length / 100f * Out / 100f;
            float nOutPos = 1f - nOut;
            float t = (nPos - nStart) / nPeriod + Shift / 100f;
            float y = (float)Math.Sin(2 * Math.PI * t) * Depth + (Depth / 100 * Drift);
            if (nPos < nStart) {
                y = 0;
            } else if (nPos < nInPos) {
                y *= (nPos - nStart) / nIn;
            } else if (nPos > nOutPos) {
                y *= (1f - nPos) / nOut;
            }
            return new Vector2(note.Position + note.Duration * nPos, note.AdjustedTone + y / 100f);
        }

        public float EvaluateVolume(float nPos, float nPeriod) {
            float nStart = NormalizedStart;
            float nIn = Length / 100f * In / 100f;
            float nInPos = nStart + nIn;
            float nOut = Length / 100f * Out / 100f;
            float nOutPos = 1f - nOut;
            float shift = Shift;
            float volLink = VolLink;
            if (volLink < 0) {
                shift += 50;
                if (shift > 100) {
                    shift -= 100;
                }
                volLink *= -1;
            }
            float t = (nPos - nStart) / nPeriod + Shift / 100f;
            float reduction = (-(float)Math.Sin(2 * Math.PI * t) / 2 + 0.3f) * volLink / 100;
            if (nPos < nStart) {
                reduction = 0;
            } else if (nPos < nInPos) {
                reduction *= (nPos - nStart) / nIn;
            } else if (nPos > nOutPos) {
                reduction *= (1f - nPos) / nOut;
            }
            float y = 1 - reduction;
            return y;
        }
    }

    /// <summary>
    /// Immutable copy of a part curve; <see cref="Sample"/> must stay
    /// bit-identical to <see cref="UCurve.Sample"/>.
    /// </summary>
    public sealed class CurveSource {
        public readonly string Abbr;
        public readonly int[] Xs;
        public readonly int[] Ys;
        /// <summary>Erase breaks; sampling across one yields <see cref="DefaultY"/>.</summary>
        public readonly int[] Breaks;
        /// <summary>
        /// The value an unedited position samples as: the track's effective
        /// expression default, resolved at snapshot time.
        /// </summary>
        public readonly int DefaultY;
        public readonly float Min;
        public readonly bool IsEmpty;

        internal CurveSource(UCurve curve, int defaultY) {
            Abbr = curve.abbr;
            Xs = curve.xs.ToArray();
            Ys = curve.ys.ToArray();
            Breaks = curve.breaks?.ToArray() ?? Array.Empty<int>();
            DefaultY = defaultY;
            Min = (float)(curve.descriptor?.min ?? 0f);
            IsEmpty = curve.IsEmpty;
        }

        /// <summary>An absent curve: sampling always returns the default value.</summary>
        internal CurveSource(string abbr, int[] xs, int[] ys, int[] breaks, int defaultY, float min, bool isEmpty) {
            Abbr = abbr;
            Xs = xs;
            Ys = ys;
            Breaks = breaks;
            DefaultY = defaultY;
            Min = min;
            IsEmpty = isEmpty;
        }

        internal static CurveSource Empty(string abbr, int defaultY, float min) =>
            new CurveSource(abbr, Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>(),
                defaultY, min, true);

        public int Sample(int x) {
            int idx = Array.BinarySearch(Xs, x);
            if (idx >= 0) {
                return Ys[idx];
            }
            idx = ~idx;
            if (idx > 0 && idx < Xs.Length) {
                if (HasBreakBetween(Xs[idx - 1], Xs[idx])) {
                    return DefaultY;
                }
                return (int)Math.Round(MusicMath.Linear(Xs[idx - 1], Xs[idx], Ys[idx - 1], Ys[idx], x));
            }
            return DefaultY;
        }

        public bool HasBreakBetween(int x0, int x1) {
            if (Breaks.Length == 0 || x0 >= x1) {
                return false;
            }
            int lo = Array.BinarySearch(Breaks, x0 + 1);
            if (lo < 0) {
                lo = ~lo;
            }
            return lo < Breaks.Length && Breaks[lo] < x1;
        }
    }

    /// <summary>
    /// Immutable copy of one validated phoneme's phrase-build inputs, with
    /// expressions resolved at snapshot time.
    /// </summary>
    public sealed class PhonemeSource {
        // Geometry (part-relative ticks / absolute ms).
        public readonly int Position;
        public readonly int Duration;
        public readonly int End;
        public readonly double PositionMs;
        public readonly double DurationMs;
        public readonly double EndMs;
        public readonly double Preutter;
        public readonly double Overlap;
        public readonly double TailIntrude;
        public readonly double TailOverlap;
        public readonly int Leading;
        public readonly bool PrevAdjacent;
        public readonly bool NextAdjacent;

        // Identity.
        public readonly string Phoneme;
        /// <summary>Optional DiffSinger blend target phoneme; null = off.</summary>
        public readonly string? BlendPhoneme;
        /// <summary>0–100 blend toward <see cref="BlendPhoneme"/>; 0 = off.</summary>
        public readonly int BlendWeight;
        public readonly int Tone;
        public readonly int NoteIndex;

        // Time.
        public readonly UTempo[] Tempos;
        public readonly UTempo[] NoteTempos;
        public readonly double Tempo;
        public readonly double AdjustedTempo;

        // Resolved render arguments (classic).
        public readonly string Resampler;
        public Tuple<string, int?, string>[] Flags { get; private set; }
        public readonly string Suffix;
        public readonly string Suffix2;
        public float Volume { get; private set; }
        public readonly float Velocity;
        public float Modulation { get; private set; }
        public readonly bool Direct;
        public readonly int ToneShift;
        public Vector2[] Envelope { get; private set; }

        // MOD+ inputs (raw values; the builder applies them).
        public readonly float VelRaw;
        public float ModpRaw { get; private set; }
        /// <summary>The per-phoneme values the expression graph drove, for display; null when it drove none.</summary>
        public IReadOnlyDictionary<string, float>? Driven { get; private set; }

        /// <summary>
        /// The value of each of the track's per-phoneme expressions, as <see cref="UPhoneme.GetExpression"/>
        /// resolves it. Only copied when the track has an expression graph.
        /// </summary>
        public readonly IReadOnlyDictionary<string, float>? Values;

        // Voicebank resources, stable per singer.
        public readonly UOto Oto;
        public readonly UOto Oto2;

        internal PhonemeSource(UPhoneme phoneme, int noteIndex, TimeAxis axis,
                int partPosition, UTrack track, UProject project,
                string trackResampler, bool xsyAvailable, IReadOnlyList<UExpressionDescriptor>? graphExpressions) {
            Position = phoneme.position;
            Duration = phoneme.Duration;
            End = phoneme.End;
            PositionMs = phoneme.PositionMs;
            DurationMs = phoneme.DurationMs;
            EndMs = phoneme.EndMs;
            Preutter = phoneme.preutter;
            Overlap = phoneme.overlap;
            TailIntrude = phoneme.tailIntrude;
            TailOverlap = phoneme.tailOverlap;
            Leading = Math.Max(0, axis.TicksBetweenMsPos(PositionMs - phoneme.preutter, PositionMs));
            PrevAdjacent = phoneme.Prev != null && phoneme.Prev.End == phoneme.position;
            NextAdjacent = phoneme.Next != null && phoneme.End == phoneme.Next.position;

            UNote note = phoneme.Parent;
            Phoneme = phoneme.phoneme;
            BlendPhoneme = string.IsNullOrWhiteSpace(phoneme.blendPhoneme)
                ? null
                : phoneme.blendPhoneme.Trim();
            BlendWeight = Math.Clamp(phoneme.blendWeight, 0, 100);
            Tone = note?.tone ?? 0;
            NoteIndex = noteIndex;
            int absStart = partPosition + phoneme.position;
            int absEnd = partPosition + phoneme.End;
            Tempos = axis.TemposBetweenTicks(absStart - Leading, absEnd);
            NoteTempos = axis.TemposBetweenTicks(absStart, absEnd);
            double fallbackBpm = project.tempos.Count > 0 ? project.tempos[0].bpm : 120;
            Tempo = NoteTempos.Length > 0 ? NoteTempos[0].bpm : fallbackBpm;

            double actualTickDuration = 0;
            for (int i = 0; i < NoteTempos.Length; i++) {
                int tempoStart = Math.Max(absStart, NoteTempos[i].position);
                int tempoEnd = i + 1 < NoteTempos.Length ? NoteTempos[i + 1].position : absEnd;
                int tempoLength = tempoEnd - tempoStart;
                actualTickDuration += (double)(tempoLength * (Tempo / NoteTempos[i].bpm));
            }
            AdjustedTempo = Duration / actualTickDuration * Tempo;

            int eng = (int)phoneme.GetExpression(project, track, Format.Ustx.ENG).Item1;
            Resampler = trackResampler;
            if (track.TryGetExpDescriptor(project, Format.Ustx.ENG, out var engDescriptor)
                && eng >= 0 && eng < engDescriptor.options.Length
                && !string.IsNullOrEmpty(engDescriptor.options[eng])) {
                Resampler = engDescriptor.options[eng];
            }
            Flags = phoneme.GetResamplerFlags(project, track);
            string voiceColor = phoneme.GetVoiceColor(project, track);
            Suffix = track.Singer.Subbanks
                .FirstOrDefault(subbank => subbank.Color == voiceColor)?.Suffix ?? string.Empty;
            string targetColor = xsyAvailable ? phoneme.GetVoiceColor2(project, track) : null;
            if (!string.IsNullOrEmpty(targetColor)) {
                Suffix2 = track.Singer.Subbanks
                    .FirstOrDefault(subbank => subbank.Color == targetColor)?.Suffix ?? string.Empty;
            }
            Volume = phoneme.GetExpression(project, track, Format.Ustx.VOL).Item1 * 0.01f;
            float vel = phoneme.GetExpression(project, track, Format.Ustx.VEL).Item1;
            VelRaw = vel;
            Velocity = vel * 0.01f;
            Modulation = phoneme.GetExpression(project, track, Format.Ustx.MOD).Item1 * 0.01f;
            Direct = phoneme.GetExpression(project, track, Format.Ustx.DIR).Item1 == 1;
            ToneShift = (int)phoneme.GetExpression(project, track, Format.Ustx.SHFT).Item1;
            Envelope = phoneme.envelope.data.ToArray();
            // mod+ is an optional descriptor; the original code only resolved
            // the value when the descriptor existed, so an absent one means
            // "off" (0) rather than an error.
            bool hasModp = track.TryGetExpDescriptor(project, Format.Ustx.MODP, out _);
            ModpRaw = hasModp ? phoneme.GetExpression(project, track, Format.Ustx.MODP).Item1 : 0f;

            if (graphExpressions != null) {
                var values = new Dictionary<string, float>();
                foreach (var descriptor in graphExpressions) {
                    values[descriptor.abbr] = phoneme.GetExpression(project, track, descriptor.abbr).Item1;
                }
                Values = values;
            }

            Oto = phoneme.oto;
            if (Oto != null && !string.IsNullOrEmpty(targetColor)) {
                string basePhoneme = Oto.Phonetic ?? phoneme.phoneme;
                if (track.Singer.TryGetMappedOto(basePhoneme, note.tone, targetColor, out var secondaryOto)) {
                    Oto2 = secondaryOto;
                }
            }
        }

        internal PhonemeSource(NoteSource note, TimeAxis axis, int partPosition, string phoneme) {
            Position = note.Position;
            Duration = note.Duration;
            End = note.End;
            PositionMs = axis.TickPosToMsPos(partPosition + note.Position);
            EndMs = axis.TickPosToMsPos(partPosition + note.End);
            DurationMs = EndMs - PositionMs;
            Preutter = 0;
            Overlap = 0;
            TailIntrude = 0;
            TailOverlap = 0;
            Leading = 0;
            PrevAdjacent = false;
            NextAdjacent = false;

            Phoneme = phoneme;
            Tone = note.Tone;
            NoteIndex = note.Index;
            Tempos = axis.TemposBetweenTicks(partPosition + note.Position, partPosition + note.End);
            NoteTempos = Tempos;
            Tempo = Tempos.Length > 0 ? Tempos[0].bpm : 120;
            AdjustedTempo = Tempo;

            Resampler = null;
            Flags = Array.Empty<Tuple<string, int?, string>>();
            Suffix = string.Empty;
            Suffix2 = null;
            Volume = 1;
            Velocity = 1;
            Modulation = 0;
            Direct = false;
            ToneShift = 0;
            Envelope = Array.Empty<Vector2>();
            VelRaw = 100;
            ModpRaw = 0;
            Oto = null;
            Oto2 = null;
        }

        /// <summary>
        /// A copy with graph-driven values in place of the drawn ones, recomputing what they feed: volume, modulation,
        /// MOD+, the envelope's levels and the resampler flags. Unchanged values are computed as the snapshot did.
        /// </summary>
        internal PhonemeSource WithDriven(IReadOnlyDictionary<string, float> driven, PhraseSource source) {
            float Value(string abbr) => driven.TryGetValue(abbr, out var v) ? v : Values != null && Values.TryGetValue(abbr, out v) ? v : 0;
            var copy = (PhonemeSource)MemberwiseClone();
            copy.Driven = driven;
            if (driven.ContainsKey(Format.Ustx.VOL)) {
                copy.Volume = Value(Format.Ustx.VOL) * 0.01f;
            }
            if (driven.ContainsKey(Format.Ustx.MOD)) {
                copy.Modulation = Value(Format.Ustx.MOD) * 0.01f;
            }
            if (driven.ContainsKey(Format.Ustx.MODP)) {
                copy.ModpRaw = Value(Format.Ustx.MODP);
            }
            if (driven.ContainsKey(Format.Ustx.VOL) || driven.ContainsKey(Format.Ustx.ATK) || driven.ContainsKey(Format.Ustx.DEC)) {
                // The levels as UPhoneme.ValidateEnvelope sets them; the times don't depend on these values.
                float vol = Value(Format.Ustx.VOL);
                float atk = Value(Format.Ustx.ATK);
                float dec = Value(Format.Ustx.DEC);
                var envelope = Envelope.ToArray();
                envelope[1].Y = atk * vol / 100f;
                envelope[2].Y = vol;
                envelope[3].Y = vol * (1f - dec / 100f);
                copy.Envelope = envelope;
            }
            if (source.FlagExpressions.Any(d => driven.ContainsKey(d.abbr))) {
                copy.Flags = UPhoneme.BuildResamplerFlags(source.FlagExpressions, Value);
            }
            return copy;
        }
    }

    /// <summary>
    /// Everything the phrase build reads, copied off the live document on the
    /// UI thread. The builder consumes it on a background thread and never
    /// touches the document; the document keeps its back-reference slot
    /// (<see cref="UVoicePart.renderPhrases"/>) filled from the result.
    /// </summary>
    public sealed class PhraseSource {
        public readonly PartId PartId;
        public readonly DocRevision Revision;
        /// <summary>Monotonic per-part build generation; stale results are dropped.</summary>
        public readonly long Generation;

        public readonly int PartPosition;
        /// <summary>A clone of the project time axis; never mutated after handoff.</summary>
        public readonly TimeAxis Axis;
        public readonly double DefaultBpm;

        // Stable resources, not per-keystroke document state.
        public readonly USinger Singer;
        public readonly IRenderer Renderer;
        public readonly string Resampler;
        public readonly string Wavtool;
        public readonly ClassicSinger ClassicSinger;
        public readonly bool ModpSupported;

        public readonly NoteSource[] Notes;
        public readonly CurveSource[] Curves;
        /// <summary>The supported curve descriptors in document order.</summary>
        public readonly UExpressionDescriptor[] CurveDescriptors;
        /// <summary>
        /// The effective (track-override aware) empty value of each entry of
        /// <see cref="CurveDescriptors"/>, resolved on the UI thread.
        /// </summary>
        public readonly int[] CurveDescriptorDefaults;
        public readonly bool XsyAvailable;
        public readonly int Resolution;
        /// <summary>The default value of every curve expression, for curves the part doesn't have.</summary>
        public readonly IReadOnlyDictionary<string, int> CurveDefaults;
        /// <summary>The track's expression graph; null when it has none.</summary>
        public readonly ExpressionGraph.ExpressionGraphProgram? ExpressionGraph;
        /// <summary>The part's masked curves, by abbreviation. Only set when the track has a graph.</summary>
        public readonly IReadOnlyDictionary<string, UMaskedRun[]>? MaskedCurves;
        /// <summary>The per-phoneme values graph inputs read. Only set when the track has a graph.</summary>
        public readonly ExpressionGraph.PhonemeAnchors? PhonemeAnchors;
        /// <summary>The track's expressions in flag order. Only set when the track has a graph.</summary>
        public readonly UExpressionDescriptor[] FlagExpressions = Array.Empty<UExpressionDescriptor>();
        /// <summary>The per-phoneme expressions a graph can drive, by abbreviation.</summary>
        public readonly IReadOnlyDictionary<string, UExpressionDescriptor> DrivablePhonemeExpressions =
            new Dictionary<string, UExpressionDescriptor>();


        public readonly PhonemeSource[] Phonemes;
        /// <summary>Half-open [start, end) index ranges into <see cref="Phonemes"/> (render units / sub-phrases).</summary>
        public readonly (int Start, int End)[] PhraseGroups;
        /// <summary>
        /// Logical merge spans before Smart-merge packing. Same as <see cref="PhraseGroups"/>
        /// when Smart merge is off.
        /// </summary>
        public (int Start, int End)[] LogicalMergeGroups { get; private set; }
        /// <summary>Outer logical-group index per <see cref="PhraseGroups"/> entry (-1 if none).</summary>
        public int[] PhraseOuterGroupIndex { get; private set; }
        /// <summary>True when this snapshot used DiffSinger Smart merge packing.</summary>
        public readonly bool SmartMerge;
        /// <summary>
        /// Part-relative gap-start tick → "SP"/"AP" for merged DiffSinger rests.
        /// Missing keys mean silence ("SP").
        /// </summary>
        public readonly IReadOnlyDictionary<int, string> MergeGapPhonemes;
        // Shared by graph contexts for this immutable snapshot; unused graphs pay no indexing cost.
        internal readonly Lazy<int[][]> PhraseNoteIndex;

        internal PhraseSource(
                PartId partId, DocRevision revision, long generation,
                UProject project, UTrack track, UVoicePart part,
                List<UPhoneme> phonemes, (int Start, int End)[] groups,
                (int Start, int End)[]? logicalGroups = null,
                int[]? outerGroupIndex = null,
                bool smartMerge = false) {
            PartId = partId;
            Revision = revision;
            Generation = generation;
            PartPosition = part.position;
            MergeGapPhonemes = CopyMergeGapPhonemes(part);
            SmartMerge = smartMerge;
            LogicalMergeGroups = logicalGroups ?? groups;
            PhraseOuterGroupIndex = outerGroupIndex ?? CreateDefaultOuterIndexes(groups.Length);
            Axis = project.timeAxis.Clone();
            DefaultBpm = project.tempos.Count > 0 ? project.tempos[0].bpm : 120;
            Singer = track.Singer;
            Renderer = track.RendererSettings.Renderer;
            Resampler = track.RendererSettings.resampler;
            Wavtool = track.RendererSettings.wavtool;
            ClassicSinger = Singer as ClassicSinger;
            ModpSupported = track.TryGetExpDescriptor(project, Format.Ustx.MODP, out var modp)
                && Renderer.SupportsExpression(modp);
            XsyAvailable = part.curves.Any(c => c.abbr == Format.Ustx.XSY);

            var noteIndexByNote = new Dictionary<UNote, int>();
            var notes = part.notes.ToList();
            for (int i = 0; i < notes.Count; i++) {
                noteIndexByNote[notes[i]] = i;
            }
            Notes = new NoteSource[notes.Count];
            for (int i = 0; i < notes.Count; i++) {
                var n = notes[i];
                Notes[i] = new NoteSource(i, n, Axis, part.position,
                    n.Prev != null ? noteIndexByNote[n.Prev] : -1,
                    n.Next != null ? noteIndexByNote[n.Next] : -1,
                    n.Extends != null ? noteIndexByNote[n.Extends] : -1);
            }
            Curves = part.curves
                .Select(c => new CurveSource(
                    c, Util.ExpressionDefaultResolver.GetEffectiveDefaultInt(project, track, c.abbr)))
                .ToArray();
            // The supported project curve descriptors, in document order.
            CurveDescriptors = project.expressions.Values
                .Where(d => d.type == UExpressionType.Curve && Renderer.SupportsExpression(d))
                .ToArray();
            CurveDescriptorDefaults = CurveDescriptors
                .Select(d => Util.ExpressionDefaultResolver.GetEffectiveDefaultInt(project, track, d.abbr))
                .ToArray();
            Resolution = project.resolution;
            CurveDefaults = project.expressions.Values
                .Where(d => d.type == UExpressionType.Curve)
                .ToDictionary(d => d.abbr, d => Util.ExpressionDefaultResolver.GetEffectiveDefaultInt(project, track, d.abbr));
            ExpressionGraph = OpenUtau.Core.ExpressionGraph.ExpressionGraphProgram.ForTrack(project, track);
            List<UExpressionDescriptor>? graphExpressions = null;
            if (ExpressionGraph != null) {
                FlagExpressions = UPhoneme.GetExpressionDescriptors(project, track).ToArray();
                graphExpressions = FlagExpressions
                    .Where(d => d.type is UExpressionType.Numerical or UExpressionType.Options)
                    .ToList();
                MaskedCurves = part.maskedCurves
                    .GroupBy(c => c.abbr)
                    .ToDictionary(g => g.Key, g => g.First().runs.Select(r => r.Clone()).ToArray());
                DrivablePhonemeExpressions = graphExpressions
                    .Where(d => OpenUtau.Core.ExpressionGraph.GraphNodeTypes.CanDrivePhonemeExpression(d, Renderer))
                    .ToDictionary(d => d.abbr);
            }

            bool sine = Renderer is SineRenderer;
            if (sine) {
                var sinePhonemes = new List<PhonemeSource>();
                var phraseGroups = new List<(int Start, int End)>();
                int groupStart = 0;
                foreach (var note in Notes.Where(n => !n.OverlapError)) {
                    // Each note (except slur extensions) is its own tone (#2581).
                    if (!(note.Extends != -1 && IsSlur(note.Lyric)) && sinePhonemes.Count > groupStart) {
                        phraseGroups.Add((groupStart, sinePhonemes.Count));
                        groupStart = sinePhonemes.Count;
                    }
                    sinePhonemes.Add(new PhonemeSource(note, Axis, part.position, "sine"));
                }
                if (sinePhonemes.Count > groupStart) {
                    phraseGroups.Add((groupStart, sinePhonemes.Count));
                }
                Phonemes = sinePhonemes.ToArray();
                PhraseGroups = phraseGroups.ToArray();
                LogicalMergeGroups = PhraseGroups;
                PhraseOuterGroupIndex = CreateDefaultOuterIndexes(PhraseGroups.Length);
            } else {
                Phonemes = new PhonemeSource[phonemes.Count];
                for (int i = 0; i < phonemes.Count; i++) {
                    var p = phonemes[i];
                    Phonemes[i] = new PhonemeSource(p,
                        p.Parent != null ? noteIndexByNote[p.Parent] : -1,
                        Axis, part.position, track, project, Resampler, XsyAvailable, graphExpressions);
                }
                PhraseGroups = groups;
            }
            PhraseNoteIndex = new Lazy<int[][]>(() => PhraseGroups
                .Select(g => PhraseNotes(g.Start, g.End).ToArray()).ToArray());
            if (!sine && ExpressionGraph != null) {
                // Options expressions are indices, not values; the graph neither reads nor drives them.
                var numerical = graphExpressions!.Where(d => d.type == UExpressionType.Numerical).Select(d => d.abbr);
                PhonemeAnchors = new ExpressionGraph.PhonemeAnchors(
                    Phonemes.Select(p => p.Position).ToArray(),
                    numerical.ToDictionary(abbr => abbr, abbr => Phonemes.Select(p => p.Values![abbr]).ToArray()));
            }
        }

        // The musical notes of a phrase, including extension notes but not pitch-context neighbors.
        static bool IsSlur(string? lyric) {
            return lyric != null && (lyric.StartsWith("+~") || lyric.StartsWith("+*"));
        }

        /// <summary>
        /// Copies the part's phrase-build inputs on the UI thread and groups the
        /// phonemes into phrases; the heavy build is deferred to
        /// <see cref="BuildPhrases"/>.
        /// </summary>
        public static PhraseSource FromPart(UProject project, UTrack track, UVoicePart part,
                long generation) {
            var phonemes = part.phonemes
                .Where(phoneme => !phoneme.Error)
                .ToList();
            var renderer = track.RendererSettings.Renderer;
            bool sine = renderer is SineRenderer;
            if (sine ? part.notes.Count == 0 : phonemes.Count == 0) {
                return null;
            }
            float maxMergeSec = OpenUtau.Core.DiffSinger.DiffSingerMergePolicy.MaxMergeSec;
            float maxMergeMs = maxMergeSec * 1000;
            bool smartMerge = OpenUtau.Core.DiffSinger.DiffSingerMergePolicy.SmartMerge
                && renderer is OpenUtau.Core.DiffSinger.DiffSingerRenderer;
            var logicalGroups = new List<(int, int)>();
            if (!sine) {
                int start = 0;
                for (int i = 1; i < phonemes.Count; ++i) {
                    if (phonemes[i - 1].End == phonemes[i].position) {
                        continue;   // No gap: same phrase
                    }
                    // A gap normally starts a new phrase, but the renderer may ask to keep
                    // adjacent phrases together when their padded audio would overlap
                    // (e.g. DiffSinger input padding). The merged phrase is capped so a run
                    // of short gaps cannot chain into one huge render unit.
                    bool merge = renderer != null
                        && renderer.ShouldMergePhrases(project, track, phonemes[i - 1], phonemes[i])
                        && (maxMergeMs <= 0 || phonemes[i].EndMs - phonemes[start].PositionMs <= maxMergeMs);
                    if (!merge) {
                        logicalGroups.Add((start, i));
                        start = i;
                    }
                }
                logicalGroups.Add((start, phonemes.Count));
            }
            (int Start, int End)[] groups;
            int[] outerIndexes;
            if (smartMerge && logicalGroups.Count > 0) {
                var packed = OpenUtau.Core.DiffSinger.SmartMergePacker.PackGroups(phonemes, logicalGroups);
                groups = packed.Select(p => (p.Start, p.End)).ToArray();
                outerIndexes = packed.Select(p => p.OuterGroupIndex).ToArray();
            } else {
                groups = logicalGroups.Select(g => (g.Item1, g.Item2)).ToArray();
                outerIndexes = CreateDefaultOuterIndexes(groups.Length);
            }
            return new PhraseSource(
                part.Id,
                DocManager.Inst.Revision,
                generation, project, track, part, phonemes,
                groups,
                logicalGroups.Select(g => (g.Item1, g.Item2)).ToArray(),
                outerIndexes,
                smartMerge);
        }

        static int[] CreateDefaultOuterIndexes(int count) {
            var indexes = new int[count];
            for (int i = 0; i < count; i++) {
                indexes[i] = i;
            }
            return indexes;
        }

        /// <summary>Bridge phoneme for a merged rest starting at <paramref name="gapStartTick"/>.</summary>
        public string GetMergeGapPhoneme(int gapStartTick) {
            if (MergeGapPhonemes != null
                && MergeGapPhonemes.TryGetValue(gapStartTick, out var phoneme)
                && string.Equals(phoneme, UMergeGapPhoneme.Breath, StringComparison.OrdinalIgnoreCase)) {
                return UMergeGapPhoneme.Breath;
            }
            return UMergeGapPhoneme.Silence;
        }

        static IReadOnlyDictionary<int, string> CopyMergeGapPhonemes(UVoicePart part) {
            var map = new Dictionary<int, string>();
            if (part.mergeGapPhonemes == null) {
                return map;
            }
            foreach (var entry in part.mergeGapPhonemes) {
                if (entry == null) {
                    continue;
                }
                string ph = string.Equals(entry.phoneme, UMergeGapPhoneme.Breath, StringComparison.OrdinalIgnoreCase)
                    ? UMergeGapPhoneme.Breath
                    : UMergeGapPhoneme.Silence;
                map[entry.position] = ph;
            }
            return map;
        }

        // The musical notes of a phrase, including extension notes but not pitch-context neighbors.
        internal List<int> PhraseNotes(int start, int end) {
            var result = new List<int> { Phonemes[start].NoteIndex };
            int last = Phonemes[end - 1].NoteIndex;
            while (Notes[last].Next != -1 && Notes[Notes[last].Next].Extends != -1) {
                last = Notes[last].Next;
            }
            while (result.Last() != last) {
                result.Add(Notes[result.Last()].Next);
            }
            int tail = result.Last();
            int next = Notes[tail].Next;
            while (next != -1 && Notes[next].Extends == tail) {
                result.Add(next);
                next = Notes[next].Next;
            }
            return result;
        }

        public RenderPhrase[] BuildPhrases() {
            var phonemes = DrivenPhonemes();
            var phrases = new RenderPhrase[PhraseGroups.Length];
            for (int i = 0; i < PhraseGroups.Length; ++i) {
                var ctx = ResolveSmartMergeContext(i, phonemes);
                phrases[i] = new RenderPhrase(
                    this, phonemes, PhraseGroups[i].Start, PhraseGroups[i].End,
                    ctx.Leading, ctx.Trailing, ctx.LeadingSeam, ctx.TrailingSeam,
                    ctx.LeadingSeamPhoneme, ctx.TrailingSeamPhoneme);
            }
            return phrases;
        }

        /// <summary>
        /// Neighbor context phones for Smart merge sub-phrases that share an outer group.
        /// </summary>
        (Render.SmartMergeContextPhone? Leading, Render.SmartMergeContextPhone? Trailing,
         bool LeadingSeam, bool TrailingSeam, string LeadingSeamPhoneme, string TrailingSeamPhoneme)
            ResolveSmartMergeContext(int phraseIndex, PhonemeSource[] phonemes) {
            if (!SmartMerge || phraseIndex < 0 || phraseIndex >= PhraseGroups.Length) {
                return (null, null, false, false, "SP", "SP");
            }
            int outer = PhraseOuterGroupIndex[phraseIndex];
            Render.SmartMergeContextPhone? leading = null;
            Render.SmartMergeContextPhone? trailing = null;
            bool leadSeam = false;
            bool trailSeam = false;
            string leadSeamPh = "SP";
            string trailSeamPh = "SP";
            double capMs = DiffSinger.DiffSingerMergePolicy.SmartContextPhoneCapSec * 1000.0;

            if (phraseIndex > 0 && PhraseOuterGroupIndex[phraseIndex - 1] == outer) {
                leadSeam = true;
                int prevEnd = PhraseGroups[phraseIndex - 1].End;
                if (prevEnd > PhraseGroups[phraseIndex - 1].Start) {
                    var src = phonemes[prevEnd - 1];
                    double dur = Math.Min(src.DurationMs, capMs);
                    var prevNote = src.NoteIndex >= 0 && src.NoteIndex < Notes.Length
                        ? Notes[src.NoteIndex] : null;
                    leading = new Render.SmartMergeContextPhone(
                        src.Phoneme, dur, src.Tone, src.EndMs - dur,
                        neighborNotePosition: prevNote?.End ?? src.End,
                        neighborNoteTone: prevNote?.AdjustedTone ?? src.Tone);
                    // Gap starts at previous phone end (part-relative tick).
                    leadSeamPh = GetMergeGapPhoneme(src.End);
                }
            }
            if (phraseIndex + 1 < PhraseGroups.Length && PhraseOuterGroupIndex[phraseIndex + 1] == outer) {
                trailSeam = true;
                var (start, end) = PhraseGroups[phraseIndex];
                if (end > start) {
                    trailSeamPh = GetMergeGapPhoneme(phonemes[end - 1].End);
                }
                int nextStart = PhraseGroups[phraseIndex + 1].Start;
                if (nextStart < phonemes.Length) {
                    var src = phonemes[nextStart];
                    double dur = Math.Min(src.DurationMs, capMs);
                    var nextNote = src.NoteIndex >= 0 && src.NoteIndex < Notes.Length
                        ? Notes[src.NoteIndex] : null;
                    trailing = new Render.SmartMergeContextPhone(
                        src.Phoneme, dur, src.Tone, src.PositionMs,
                        neighborNotePosition: nextNote?.Position ?? src.Position,
                        neighborNoteTone: nextNote?.AdjustedTone ?? src.Tone);
                }
            }
            return (leading, trailing, leadSeam, trailSeam, leadSeamPh, trailSeamPh);
        }

        /// <summary>
        /// The phonemes with the graph's per-phoneme outputs applied. The graph runs once over the whole part,
        /// reading each phoneme's value at its own position, so no value is ever resampled.
        /// </summary>
        PhonemeSource[] DrivenPhonemes() {
            if (ExpressionGraph == null || ExpressionGraph.PhonemeOutputs.Count == 0) {
                return Phonemes;
            }
            var outputs = ExpressionGraph.EvaluatePhonemes(new ExpressionGraph.GraphContext(this))
                .Where(kv => DrivablePhonemeExpressions.ContainsKey(kv.Key))
                .ToList();
            if (outputs.Count == 0) {
                return Phonemes;
            }
            var result = new PhonemeSource[Phonemes.Length];
            for (int i = 0; i < result.Length; ++i) {
                var driven = new Dictionary<string, float>();
                foreach (var (abbr, values) in outputs) {
                    // Kept within the range the value could be set in.
                    var descriptor = DrivablePhonemeExpressions[abbr];
                    driven[abbr] = Math.Clamp(values[i], descriptor.min, descriptor.max);
                }
                result[i] = Phonemes[i].WithDriven(driven, this);
            }
            return result;
        }
    }
}
