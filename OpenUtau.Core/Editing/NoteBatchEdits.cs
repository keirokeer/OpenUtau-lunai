using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Format;
using Serilog;

namespace OpenUtau.Core.Editing {
    public class AddTailNote : BatchEdit {
        public string Name => name;

        private string lyric;
        private string name;

        public AddTailNote(string lyric, string name) {
            this.lyric = lyric;
            this.name = name;
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            List<UNote> toAdd = new List<UNote>();
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            foreach (var note in notes) {
                if (note.lyric != lyric && (note.Next == null || note.Next.position > note.End + 120)) {
                    var addNote = project.CreateNote(note.tone, note.End, 120);
                    foreach (var exp in note.phonemeExpressions.OrderBy(exp => exp.index)) {
                        addNote.SetExpression(project, project.tracks[part.trackNo], exp.abbr, new float?[] { exp.value });
                    }
                    toAdd.Add(addNote);
                }
            }
            if (toAdd.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            foreach (var note in toAdd) {
                note.lyric = lyric;
                docManager.ExecuteCmd(new AddNoteCommand(part, note));
            }
            docManager.EndUndoGroup();
        }
    }

    public class RemoveTailNote : BatchEdit {
        public string Name => name;

        private string lyric;
        private string name;

        public RemoveTailNote(string lyric, string name) {
            this.lyric = lyric;
            this.name = name;
        }

        bool NeedToBeRemoved(UNote note) {
            return note.lyric == lyric
                && (note.Next == null || note.Next.position > note.End);
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            List<UNote> toRemove = notes.Where(NeedToBeRemoved).ToList();
            if (toRemove.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            foreach (var note in toRemove) {
                note.lyric = lyric;
                docManager.ExecuteCmd(new RemoveNoteCommand(part, note));
            }
            docManager.EndUndoGroup();
        }
    }

    public class AddBreathNote : BatchEdit {
        public string Name => name;

        private string lyric;
        private string name;

        public AddBreathNote(string lyric) {
            this.lyric = lyric;
            this.name = "pianoroll.menu.notes.addbreath";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            List<UNote> toAdd = new List<UNote>();
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            foreach (var note in notes) {
                if (note.lyric != lyric) {
                    int duration;
                    if (note.Prev == null) {
                        duration = 480;
                    } else if (note.Prev.lyric == lyric || note.position - 120 <= note.Prev.End) {
                        continue;
                    } else if (note.Prev.End < note.position - 960) {
                        duration = 480;
                    } else {
                        duration = note.position - note.Prev.End;
                    }
                    var addNote = project.CreateNote(note.tone, note.position - duration, duration);
                    foreach (var exp in note.phonemeExpressions.Where(exp => exp.index == 0)) {
                        addNote.SetExpression(project, project.tracks[part.trackNo], exp.abbr, new float?[] { exp.value });
                    }
                    toAdd.Add(addNote);
                }
            }
            if (toAdd.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            foreach (var note in toAdd) {
                note.lyric = lyric;
                docManager.ExecuteCmd(new AddNoteCommand(part, note));
            }
            docManager.EndUndoGroup();
        }
    }

    public class Transpose : BatchEdit {
        public string Name => name;

        private int deltaNoteNum;
        private string name;

        public Transpose(int deltaNoteNum, string name) {
            this.deltaNoteNum = deltaNoteNum;
            this.name = name;
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            docManager.StartUndoGroup("command.batch.note", true);
            foreach (var note in notes) {
                docManager.ExecuteCmd(new MoveNoteCommand(part, note, 0, deltaNoteNum));
            }
            docManager.EndUndoGroup();
        }
    }

    public class QuantizeNotes : BatchEdit {
        public virtual string Name => name;

        private int quantize;
        private string name;

        public QuantizeNotes(int quantize) {
            this.quantize = quantize;
            name = $"pianoroll.menu.notes.quantize";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            docManager.StartUndoGroup("command.batch.note", true);
            foreach (var note in notes) {
                int pos = note.position;
                int end = note.End;
                int newPos = (int)Math.Round(1.0 * pos / quantize) * quantize;
                int newEnd = (int)Math.Round(1.0 * end / quantize) * quantize;
                if (newPos != pos) {
                    docManager.ExecuteCmd(new MoveNoteCommand(part, note, newPos - pos, 0));
                    docManager.ExecuteCmd(new ResizeNoteCommand(part, note, newEnd - newPos - note.duration));
                } else if (newEnd != end) {
                    docManager.ExecuteCmd(new ResizeNoteCommand(part, note, newEnd - newPos - note.duration));
                }
            }
            docManager.EndUndoGroup();
        }
    }

    public class AutoLegato : BatchEdit {
        public virtual string Name => name;

        private string name;

        public AutoLegato() {
            name = $"pianoroll.menu.notes.autolegato";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            notes.Sort((a, b) => a.position.CompareTo(b.position));
            docManager.StartUndoGroup("command.batch.note", true);
            for (int i = 0; i < notes.Count - 1; i++) {
                docManager.ExecuteCmd(new ResizeNoteCommand(part, notes[i], notes[i + 1].position - notes[i].position - notes[i].duration));
            }
            docManager.EndUndoGroup();
        }
    }

    public class FixOverlap : BatchEdit {
        /// <summary>
        /// Fix overlapping notes.
        /// If multiple notes start at the same time, only the one with the highest tone will be kept
        /// If one notes's end is overlapped by another note, the end will be moved to the start of the next note
        /// </summary>
        public virtual string Name => name;

        private string name;

        public FixOverlap() {
            name = $"pianoroll.menu.notes.fixoverlap";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note");
            var currentNote = notes[0];
            foreach (var note in notes.Skip(1)) {
                if (note.position == currentNote.position) {
                    if (note.tone > currentNote.tone) {
                        docManager.ExecuteCmd(new RemoveNoteCommand(part, currentNote));
                        currentNote = note;
                    } else {
                        docManager.ExecuteCmd(new RemoveNoteCommand(part, note));
                    }
                } else if (note.position < currentNote.End) {
                    docManager.ExecuteCmd(new ResizeNoteCommand(part, currentNote, note.position - currentNote.End));
                    currentNote = note;
                } else {
                    currentNote = note;
                }
            }
            docManager.EndUndoGroup();
        }
    }

    public class CommonnoteCopy : BatchEdit {
        public virtual string Name => name;

        private string name;

        public CommonnoteCopy() {
            name = $"pianoroll.menu.notes.commonnotecopy";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            Commonnote.CopyToClipboard(notes, project);
        }
    }

    public class CommonnotePaste : BatchEdit {
        public virtual string Name => name;

        private string name;

        public CommonnotePaste() {
            name = $"pianoroll.menu.notes.commonnotepaste";
        }
        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = Commonnote.LoadFromClipboard(project);
            if (notes == null) {
                return;
            }
            int left = DocManager.Inst.playPosTick;
            int minPosition = notes.Select(note => note.position).Min();
            if (left < part.position) {
                return;
            }
            int offset = left - minPosition - part.position;
            notes.ForEach(note => note.position += offset);
            DocManager.Inst.StartUndoGroup("command.batch.note");
            DocManager.Inst.ExecuteCmd(new AddNoteCommand(part, notes));
            int minDurTick = part.GetMinDurTick(project);
            if (part.Duration < minDurTick) {
                DocManager.Inst.ExecuteCmd(new ResizeVoicePartCommand(project, part, minDurTick - part.Duration, false));
            }
            DocManager.Inst.EndUndoGroup();
        }
    }

    public class HanziToPinyin : BatchEdit {
        public virtual string Name => name;

        private string name;

        public HanziToPinyin() {
            name = "pianoroll.menu.notes.hanzitopinyin";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var pinyinResult = BaseChinesePhonemizer.Romanize(selectedNotes.Select(note => note.lyric));
            docManager.StartUndoGroup("command.batch.lyric", true);
            foreach (var t in Enumerable.Zip(selectedNotes, pinyinResult,
                (note, pinyin) => Tuple.Create(note, pinyin))) {
                docManager.ExecuteCmd(new ChangeNoteLyricCommand(part, t.Item1, t.Item2));
            }
            docManager.EndUndoGroup();
        }
    }

    public class LengthenCrossfade : BatchEdit {
        public virtual string Name => name;
        private string name;
        private double ratio;

        public LengthenCrossfade(double ratio) {
            name = "pianoroll.menu.notes.lengthencrossfade";
            this.ratio = ratio;
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            var track = project.tracks[part.trackNo];
            foreach (var note in notes) {
                foreach (UPhoneme phoneme in part.phonemes) {
                    if (phoneme.Parent == note && phoneme.Prev != null && phoneme.PositionMs == phoneme.Prev.EndMs) {
                        var max = Math.Min(phoneme.maxOtoPreutter, phoneme.Prev.DurationMs - 5);
                        docManager.ExecuteCmd(new PhonemePreutterCommand(part, note, phoneme.index, phoneme, (float)(max - phoneme.autoPreutter)));
                        if (phoneme.autoOverlap > 0) {
                            var overlap = max * ratio;
                            if (overlap > phoneme.autoOverlap) {
                                docManager.ExecuteCmd(new PhonemeOverlapCommand(part, note, phoneme.index, phoneme, (float)(overlap - phoneme.autoOverlap)));
                            }
                        }
                    }
                }
            }
            docManager.EndUndoGroup();
        }
    }

    public class RandomizeTiming : BatchEdit {
        public virtual string Name => name;
        private string name;

        public RandomizeTiming() {
            name = "pianoroll.menu.notes.randomizetiming";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            const int maxTick = 20;
            int delta;
            Random random = new Random();
            foreach (var note in notes) {
                if (random.Next(2) == 0) { // +
                    var max = Math.Min(maxTick, (int)Math.Round(note.duration / 4f));
                    delta = random.Next(max / 4, max + 1);
                } else { // -
                    var max = maxTick;
                    if (note.Prev != null && note.Prev.End == note.position) {
                        max = Math.Min(maxTick, (int)Math.Round(note.Prev.duration / 4f));
                    }
                    delta = - random.Next(max / 4, max + 1);
                }
                
                if (note.Prev != null && note.Prev.End == note.position) {
                    docManager.ExecuteCmd(new ResizeNoteCommand(part, note.Prev, delta));
                }
                docManager.ExecuteCmd(new MoveNoteCommand(part, note, delta, 0));
                docManager.ExecuteCmd(new ResizeNoteCommand(part, note, -delta));
            }
            docManager.EndUndoGroup();
        }
    }

    public class RandomizePhonemeOffset : BatchEdit {
        public virtual string Name => name;
        private string name;

        public RandomizePhonemeOffset() {
            name = "pianoroll.menu.notes.randomizeoffset";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            const int maxTick = 20 ;
            Random random = new Random();
            foreach (var note in notes) {
                for (int i = 0; i < part.phonemes.Count; i++) {
                    UPhoneme phoneme = part.phonemes[i];
                    if (phoneme.Parent == note) {
                        if (random.Next(2) == 0) { // +
                            var tempo = project.timeAxis.GetBpmAtTick(phoneme.position);
                            var max = Math.Min(maxTick, (int)Math.Round(MusicMath.TempoTickToMs(tempo, phoneme.Duration) / 4));
                            docManager.ExecuteCmd(new PhonemeOffsetCommand(part, note, phoneme.index, random.Next(max / 4, max + 1)));
                        } else { // -
                            var max = maxTick;
                            if (phoneme.Prev != null && phoneme.Prev.End == phoneme.position) {
                                var tempo = project.timeAxis.GetBpmAtTick(part.phonemes[i - 1].position);
                                max = Math.Min(maxTick, (int)Math.Round(MusicMath.TempoTickToMs(tempo, part.phonemes[i - 1].Duration) / 4));
                            }
                            var delta = random.Next(max / 4, max + 1);
                            docManager.ExecuteCmd(new PhonemeOffsetCommand(part, note, phoneme.index, -delta));
                        }
                    }
                }
            }
            docManager.EndUndoGroup();
        }
    }

    public class RandomizeTuning : BatchEdit {
        public virtual string Name => name;
        private string name;
        private int max;

        public RandomizeTuning(int max) {
            name = "pianoroll.menu.notes.randomizetuning";
            this.max = max;
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) {
                return;
            }
            docManager.StartUndoGroup("command.batch.note", true);
            Random random = new Random();
            foreach (var note in notes) {
                if (random.Next(2) == 0) { // +
                    docManager.ExecuteCmd(new ChangeNoteTuningCommand(part, note, random.Next(max / 4, max + 1)));
                } else { // -
                    var delta = random.Next(max / 4, max + 1);
                    docManager.ExecuteCmd(new ChangeNoteTuningCommand(part, note, -delta));
                }
            }
            docManager.EndUndoGroup();
        }
    }

    public class LoadRenderedPitch : BatchEdit {
        public virtual string Name => name;

        public bool IsAsync => true;

        protected string name;

        public LoadRenderedPitch() {
            name = "pianoroll.menu.notes.loadrenderedpitch";
        }

        /// <summary>When true, uses <see cref="DiffSinger.DiffSingerPitchSource"/> instead of the track singer.</summary>
        protected virtual bool UseConfiguredPitchSource => false;

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            RunAsync(
                project, part, selectedNotes, docManager,
                (current, total) => { }, CancellationToken.None);
        }

        public void RunAsync(
            UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken) {
            // The pre-render pass holds the same ONNX locks for whole audio phrases, which
            // would cost one audio render per phrase of this edit.
            using var preRenderHold = PlaybackManager.Inst.HoldPreRender();
            RunInternal(
                project, part, selectedNotes, docManager,
                setProgressCallback, cancellationToken);
        }

        /// <summary>Live pitch only; must not replace <see cref="RunAsync"/> (BatchEdit interface).</summary>
        internal void RunLive(
            UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager,
            CancellationToken cancellationToken, double pitchSteps, bool fastRealtime) {
            RunInternal(
                project, part, selectedNotes, docManager,
                (_, _) => { }, cancellationToken,
                recordUndo: false,
                showUnsupportedError: false,
                pitchSteps: pitchSteps,
                fastRealtime: fastRealtime);
        }

        void RunInternal(
            UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken,
            bool recordUndo = true, bool showUnsupportedError = true, double? pitchSteps = null,
            bool fastRealtime = false) {
            var pitchSource = UseConfiguredPitchSource
                ? DiffSinger.DiffSingerPitchSource.TryResolveConfigured()
                : null;
            if (UseConfiguredPitchSource && pitchSource == null) {
                if (showUnsupportedError) {
                    var e = new MessageCustomizableException(
                        "No DiffSinger pitch source singer configured",
                        "<translate:errors.editing.autopitch.nosource>",
                        new Exception());
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                }
                return;
            }
            var renderer = project.tracks[part.trackNo].RendererSettings.Renderer;
            if (pitchSource == null && (renderer == null || !renderer.SupportsRenderPitch)) {
                if (showUnsupportedError) {
                    var e = new MessageCustomizableException(
                        "Current renderer doesn't support generating pitch curve",
                        $"<translate:errors.editing.autopitch.unsupported>",
                        new Exception());
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                }
                return;
            }
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            var positions = notes.Select(n => n.position + part.position).ToHashSet();
            var phrases = part.renderPhrases.Where(phrase => phrase.notes.Any(n => positions.Contains(phrase.position + n.position))).ToArray();
            var allPhrases = part.renderPhrases;
            float minPitD = -1200;
            UExpressionDescriptor? pitdDescriptor = null;
            if (project.expressions.TryGetValue(Format.Ustx.PITD, out var descriptor)) {
                minPitD = descriptor.min;
                pitdDescriptor = descriptor;
            }

            int finished = 0;
            setProgressCallback(0, phrases.Length);
            // Points, not commands: one command per point meant a publish, a snapshot
            // invalidation and a validate merge each, tens of thousands of times.
            var points = new List<(int x, int y, int lastX, int lastY)>();
            // The model's own pitch goes into the rendered pitch masked curve too, for expression graphs to read.
            var cleared = new List<(int from, int to)>();
            var rendered = new List<(int x, float y)>();
            // A track whose graph prefers the pitch override keeps PITD as the user's own.
            bool prefersOverride = ExpressionGraph.ExpressionGraphProgram
                .PrefersPitchOverride(project, project.tracks[part.trackNo]);
            for (int ph_i = phrases.Count() - 1; ph_i >= 0; ph_i--) {
                var phrase = phrases[ph_i];
                int allIdx = IndexOfPhrase(allPhrases, phrase);
                var prevPhrase = allIdx > 0 ? allPhrases[allIdx - 1] : null;
                var nextPhrase = allIdx >= 0 && allIdx + 1 < allPhrases.Count
                    ? allPhrases[allIdx + 1] : null;
                RenderPitchResult result;
                if (pitchSource != null) {
                    if (phrase.phones == null || phrase.phones.Length == 0) {
                        finished += 1;
                        setProgressCallback(finished, phrases.Length);
                        continue;
                    }
                    var dsr = renderer as DiffSinger.DiffSingerRenderer
                        ?? new DiffSinger.DiffSingerRenderer();
                    try {
                        result = dsr.LoadRenderedPitchFromSource(phrase, positions, pitchSource);
                    } catch (Exception ex) {
                        Log.Error(ex, "Pitch-from-source failed for phrase at {Position}", phrase.position);
                        if (showUnsupportedError) {
                            var e = new MessageCustomizableException(
                                "Failed to generate pitch from source singer",
                                "<translate:errors.editing.autopitch.sourcefailed>",
                                ex);
                            DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                            showUnsupportedError = false; // one dialog per run
                        }
                        finished += 1;
                        setProgressCallback(finished, phrases.Length);
                        continue;
                    }
                } else if (pitchSteps.HasValue && renderer is DiffSinger.DiffSingerRenderer diffSingerRenderer) {
                    result = diffSingerRenderer.LoadRenderedPitchLive(
                        phrase, positions, pitchSteps.Value, fastRealtime);
                } else {
                    result = renderer!.LoadRenderedPitch(phrase, positions);
                }
                if (result == null) {
                    continue;
                }
                int clearedBefore = cleared.Count;
                int phraseStart = phrase.position - part.position;
                CollectRenderedPitch(result, phraseStart, phrase.duration, cleared, rendered);
                // The result's padding (1 s for Voicevox) overlaps the neighbouring phrases; only clear the
                // phrase's own span, so their rendered pitch is not erased.
                ClampRanges(cleared, clearedBefore, phraseStart - phrase.leading, phraseStart + phrase.duration);
                // TODO: Optimize interpolation.
                if (cancellationToken.IsCancellationRequested) break;
                if (prefersOverride) {
                    finished += 1;
                    setProgressCallback(finished, phrases.Length);
                    continue;
                }
                // Reverse traversal: later phrases write first; phoneme frames always
                // overwrite as usual. Overlapping DiffSinger SP is split at the midpoint
                // (each phrase writes up to mid); SP on a neighbour's body is withheld.
                // Classic pitch-from-source marks SP/gaps unvoiced (voiced != null).
                // DiffSinger (incl. Ctrl+Alt+Shift+R) leaves voiced null so SP/AP + pads write.
                bool writeSpPads = result.voiced == null;
                foreach (var (start, end) in DiffSingerRetake.GetRetakeFrameRanges(
                    result.retakeMask, result.tones.Length)) {
                    int? lastX = null;
                    int? lastY = null;
                    for (int i = start; i < end; i++) {
                        if (result.tones[i] < 0) {
                            continue;
                        }
                        // Padding and inter-phoneme gap frames are silence: the
                        // pitch model's output there is an artifact, and writing
                        // it back produces a spike at the phrase/gap boundary.
                        if (result.voiced != null && i < result.voiced.Length && !result.voiced[i]) {
                            // Break the polyline so Set() does not draw a diagonal across the gap.
                            lastX = null;
                            lastY = null;
                            continue;
                        }
                        int x = phrase.position - part.position + (int)result.ticks[i];
                        bool inHeadSp = result.ticks[i] < 0;
                        bool inTailSp = result.ticks[i] > phrase.duration;
                        if (!writeSpPads) {
                            // Non-DS: keep the old bridge-only head sample and stop at phrase end.
                            if (inHeadSp) {
                                if (!(i + 1 < result.ticks.Length && result.ticks[i + 1] > 0)) {
                                    continue;
                                }
                            }
                            if (x >= phrase.position - part.position + phrase.duration) {
                                i = end - 1;
                            }
                        } else if ((inHeadSp || inTailSp) &&
                                   SpTickConflictsWithNeighbor(
                                       x, inHeadSp, phrase, prevPhrase, nextPhrase, part.position)) {
                            // SP only: leave a gap. Phoneme ticks never enter this branch.
                            lastX = null;
                            lastY = null;
                            continue;
                        }
                        int pitchIndex = Math.Clamp(
                            (x - (phrase.position - part.position - phrase.pitchLeading)) / 5,
                            0, phrase.pitchesBeforeDeviation.Length - 1);
                        float basePitch = phrase.pitchesBeforeDeviation[pitchIndex];
                        float tone = result.tones[i];
                        int y = (int)(tone * 100 - basePitch);
                        lastX ??= x;
                        lastY ??= y;
                        if (y > minPitD) {
                            points.Add((x, y, lastX.Value, lastY.Value));
                        }
                        lastX = x;
                        lastY = y;
                    }
                }
                finished += 1;
                setProgressCallback(finished, phrases.Length);
            }

            if (points.Count == 0 && cleared.Count == 0) {
                return;
            }
            var validateOptions = new ValidateOptions {
                SkipTiming = true,
                Part = part,
                SkipPhonemizer = true,
                SkipPhoneme = true,
            };
            DocManager.Inst.PostOnUIThread(() => {
                var all = new List<UCommand>();
                if (points.Count > 0 && pitdDescriptor != null) {
                    // Same curve as one command per point, but one undo step and one publish.
                    // part.curves is only touched here, on the UI thread.
                    var curve = part.curves.FirstOrDefault(c => c.abbr == Format.Ustx.PITD);
                    var oldXs = curve?.xs.ToArray();
                    var oldYs = curve?.ys.ToArray();
                    var edited = curve?.Clone() ?? new UCurve(pitdDescriptor);
                    foreach (var (x, y, lastX, lastY) in points) {
                        edited.Set(x,
                            (int)Math.Clamp(y, pitdDescriptor.min, pitdDescriptor.max),
                            lastX,
                            (int)Math.Clamp(lastY, pitdDescriptor.min, pitdDescriptor.max));
                    }
                    all.Add(new MergedSetCurveCommand(project, part, Format.Ustx.PITD,
                        oldXs, oldYs, edited.xs.ToArray(), edited.ys.ToArray()));
                }
                if (cleared.Count > 0 && project.expressions.ContainsKey(Format.Ustx.RPIT)) {
                    var curve = part.maskedCurves.FirstOrDefault(c => c.abbr == Format.Ustx.RPIT)?.Clone()
                        ?? new UMaskedCurve(Format.Ustx.RPIT);
                    // Every retaken range first, so neighbouring phrases don't clear each other's values.
                    foreach (var (from, to) in cleared) {
                        curve.Clear(from, to);
                    }
                    curve.SetValues(rendered);
                    all.Add(new ReplaceMaskedCurveCommand(part, Format.Ustx.RPIT, curve));
                }
                if (recordUndo) {
                    docManager.StartUndoGroup("command.batch.note", true);
                    all.ForEach(docManager.ExecuteCmd);
                    docManager.EndUndoGroup();
                } else {
                    docManager.ApplyTransient(all, validateOptions, preRender: !fastRealtime);
                }
            });
        }

        /// <summary>
        /// Limits the ranges from <paramref name="startIndex"/> on to [<paramref name="min"/>, <paramref name="max"/>],
        /// dropping those left empty. A phrase's result also covers its silent padding, which overlaps the
        /// neighbouring phrases; clearing the pitch stored there would erase pitch the phrase does not own.
        /// </summary>
        internal static void ClampRanges(List<(int from, int to)> ranges, int startIndex, int min, int max) {
            for (int i = ranges.Count - 1; i >= startIndex; i--) {
                var (from, to) = ranges[i];
                from = Math.Max(from, min);
                to = Math.Min(to, max);
                if (from >= to) {
                    ranges.RemoveAt(i);
                } else {
                    ranges[i] = (from, to);
                }
            }
        }

        static int IndexOfPhrase(IReadOnlyList<RenderPhrase> phrases, RenderPhrase phrase) {
            for (int i = 0; i < phrases.Count; i++) {
                if (ReferenceEquals(phrases[i], phrase)) {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// Part-relative [start, end) of DiffSinger head SP before the first phone.
        /// </summary>
        internal static bool TryDiffSingerHeadSpRange(
            RenderPhrase phrase, int partPosition, out int start, out int end) {
            start = end = 0;
            if (phrase.singer is not DiffSingerSinger) {
                return false;
            }
            float headMs = DiffSingerUtils.GetHeadMs(phrase);
            start = phrase.timeAxis.MsPosToTickPos(phrase.positionMs - headMs) - partPosition;
            end = phrase.position - partPosition;
            return start < end;
        }

        /// <summary>
        /// Part-relative [start, end) of DiffSinger tail SP after the last phone.
        /// </summary>
        internal static bool TryDiffSingerTailSpRange(
            RenderPhrase phrase, int partPosition, out int start, out int end) {
            start = end = 0;
            if (phrase.singer is not DiffSingerSinger) {
                return false;
            }
            float tailMs = DiffSingerUtils.GetTailMs(phrase);
            start = phrase.end - partPosition;
            end = phrase.timeAxis.MsPosToTickPos(phrase.endMs + tailMs) - partPosition;
            return start < end;
        }

        internal static bool IsSmartSeamPair(RenderPhrase left, RenderPhrase right) =>
            left != null && right != null && left.smartTrailingSeam && right.smartLeadingSeam;

        /// <summary>
        /// End-of-gap fade window [fadeStart, fadeEnd) in part-relative ticks for a
        /// Smart-merge SP/AP seam (matches audio ownership).
        /// </summary>
        internal static bool TrySmartSeamFadeTicks(
                RenderPhrase left, RenderPhrase right, int partPosition,
                out int fadeStart, out int fadeEnd) {
            fadeStart = fadeEnd = 0;
            if (!TrySmartSeamDivisions(left, right, partPosition, out _, out fadeStart, out fadeEnd)) {
                return false;
            }
            return fadeEnd > fadeStart;
        }

        /// <summary>
        /// Three Smart-merge pitch divisions in part-relative ticks:
        /// d1 = end of first sub-phrase, d2 = audio fade start, d3 = fade end / start of second.
        /// </summary>
        internal static bool TrySmartSeamDivisions(
                RenderPhrase? left, RenderPhrase? right, int partPosition,
                out int d1, out int d2, out int d3) {
            d1 = d2 = d3 = 0;
            if (left == null || right == null || !IsSmartSeamPair(left, right)) {
                return false;
            }
            if (!SmartMergeAudioTrim.TryGetSeamMs(left, trailing: true, out var seamStartMs, out var seamEndMs)
                && !SmartMergeAudioTrim.TryGetSeamMs(right, trailing: false, out seamStartMs, out seamEndMs)) {
                return false;
            }
            double fadeMs = SmartMergeAudioTrim.FadeMsForSeam(seamEndMs - seamStartMs);
            d1 = left.timeAxis.MsPosToTickPos(seamStartMs) - partPosition;
            d3 = left.timeAxis.MsPosToTickPos(seamEndMs) - partPosition;
            d2 = left.timeAxis.MsPosToTickPos(seamEndMs - fadeMs) - partPosition;
            if (d2 <= d1) {
                d2 = d1 + 1;
            }
            if (d3 <= d2) {
                d3 = d2 + 1;
            }
            return d3 > d1;
        }

        /// <summary>
        /// Generated-pitch (PITD) weights on a Smart-merge seam:
        /// d1→d2 A: 1→0 (B: 0); at d2 both 0; d2→d3 B: 0→1 (A: 0).
        /// </summary>
        internal static bool TrySmartSeamGeneratedWeights(
                int xPartRel, RenderPhrase? left, RenderPhrase? right, int partPosition,
                out float wA, out float wB) {
            wA = wB = 0;
            if (!TrySmartSeamDivisions(left, right, partPosition, out int d1, out int d2, out int d3)) {
                return false;
            }
            if (xPartRel <= d1) {
                wA = 1f;
                return true;
            }
            if (xPartRel >= d3) {
                wB = 1f;
                return true;
            }
            if (xPartRel <= d2) {
                float t = (xPartRel - d1) / (float)(d2 - d1);
                wA = 1f - Math.Clamp(t, 0f, 1f);
                return true;
            }
            float u = (xPartRel - d2) / (float)(d3 - d2);
            wB = Math.Clamp(u, 0f, 1f);
            return true;
        }

        /// <summary>
        /// Max head/tail pitch-curve lead-in before/after the note (ms), including
        /// any phonemes that already sit before/after the note boundary.
        /// </summary>
        public const double PitchSpDisplayMs = 50;
        /// <summary>
        /// At SP seams between close phrases, shorten the later phrase's head stub
        /// so it doesn't meet the earlier tail as aggressively.
        /// </summary>
        public const double SeamHeadShortenMs = 10;

        /// <summary>
        /// Extra SP head to draw: <see cref="PitchSpDisplayMs"/> minus phonemes
        /// already covering time before the first note (e.g. leading consonants).
        /// When <paramref name="atSeamWithPrev"/>, subtract <see cref="SeamHeadShortenMs"/>.
        /// </summary>
        public static double HeadSpDisplayMs(RenderPhrase phrase, bool atSeamWithPrev = false) {
            double budget = PitchSpDisplayMs;
            if (phrase.notes != null && phrase.notes.Length > 0) {
                double covered = PhonesCoveredMsBefore(phrase, phrase.notes[0].positionMs);
                budget = Math.Max(0, PitchSpDisplayMs - covered);
            }
            if (atSeamWithPrev) {
                budget = Math.Max(0, budget - SeamHeadShortenMs);
            }
            return budget;
        }

        /// <summary>
        /// Extra SP tail to draw: <see cref="PitchSpDisplayMs"/> minus phonemes
        /// already covering time after the last note.
        /// </summary>
        public static double TailSpDisplayMs(RenderPhrase phrase) {
            if (phrase.notes == null || phrase.notes.Length == 0) {
                return PitchSpDisplayMs;
            }
            double covered = PhonesCoveredMsAfter(phrase, phrase.notes[^1].endMs);
            return Math.Max(0, PitchSpDisplayMs - covered);
        }

        /// <summary>Phoneme duration (ms) that falls strictly before <paramref name="noteStartMs"/>.</summary>
        public static double PhonesCoveredMsBefore(RenderPhrase phrase, double noteStartMs) {
            if (phrase.phones == null || phrase.phones.Length == 0) {
                return 0;
            }
            double covered = 0;
            foreach (var ph in phrase.phones) {
                if (ph.positionMs >= noteStartMs) {
                    break;
                }
                covered += Math.Min(ph.endMs, noteStartMs) - ph.positionMs;
            }
            return Math.Max(0, covered);
        }

        /// <summary>Phoneme duration (ms) that falls strictly after <paramref name="noteEndMs"/>.</summary>
        public static double PhonesCoveredMsAfter(RenderPhrase phrase, double noteEndMs) {
            if (phrase.phones == null || phrase.phones.Length == 0) {
                return 0;
            }
            double covered = 0;
            foreach (var ph in phrase.phones) {
                if (ph.endMs <= noteEndMs) {
                    continue;
                }
                covered += ph.endMs - Math.Max(ph.positionMs, noteEndMs);
            }
            return Math.Max(0, covered);
        }

        /// <summary>
        /// Midpoint of overlapping SP between <paramref name="left"/>'s tail and
        /// <paramref name="right"/>'s head (smart-merge seam, or DiffSinger head/tail pads).
        /// </summary>
        public static bool TrySpOverlapMid(
                RenderPhrase left, RenderPhrase right, int partPosition, out int mid) {
            mid = 0;
            if (IsSmartSeamPair(left, right)
                && (SmartMergeAudioTrim.TryGetSeamMs(left, trailing: true, out var seamStartMs, out var seamEndMs)
                    || SmartMergeAudioTrim.TryGetSeamMs(right, trailing: false, out seamStartMs, out seamEndMs))) {
                int o0 = left.timeAxis.MsPosToTickPos(seamStartMs) - partPosition;
                int o1 = left.timeAxis.MsPosToTickPos(seamEndMs) - partPosition;
                if (o1 > o0) {
                    mid = o0 + (o1 - o0) / 2;
                    return true;
                }
            }
            if (TryDiffSingerTailSpRange(left, partPosition, out int ts, out int te)
                && TryDiffSingerHeadSpRange(right, partPosition, out int hs, out int he)
                && TryIntersectMid(ts, te, hs, he, out mid)) {
                return true;
            }
            // Fallback: pitchLeading/Trailing windows (any singer / short pads).
            int a0 = left.end - partPosition;
            int a1 = a0 + left.pitchTrailing;
            int b1 = right.position - partPosition;
            int b0 = b1 - right.pitchLeading;
            return TryIntersectMid(a0, a1, b0, b1, out mid);
        }

        /// <summary>Midpoint of [max(a0,b0), min(a1,b1)) when the ranges overlap.</summary>
        internal static bool TryIntersectMid(int a0, int a1, int b0, int b1, out int mid) {
            mid = 0;
            int o0 = Math.Max(a0, b0);
            int o1 = Math.Min(a1, b1);
            if (o1 <= o0) {
                return false;
            }
            mid = o0 + (o1 - o0) / 2;
            return true;
        }

        /// <summary>
        /// True when a head/tail SP sample should not be written.
        /// Overlapping SP (normal or smart-merge): each phrase owns up to the
        /// midpoint — A writes through mid, B from mid onward. Otherwise only
        /// withhold SP that lands on a neighbour's body.
        /// </summary>
        internal static bool SpTickConflictsWithNeighbor(
            int xPartRel, bool inHeadSp,
            RenderPhrase? phrase,
            RenderPhrase? prevPhrase, RenderPhrase? nextPhrase, int partPosition) {
            if (inHeadSp) {
                if (prevPhrase == null) {
                    return false;
                }
                // Overlapping SP: B skips everything before the midpoint.
                if (phrase != null
                    && TrySpOverlapMid(prevPhrase, phrase, partPosition, out int mid)
                    && xPartRel < mid) {
                    return true;
                }
                int prevBodyStart = prevPhrase.position - partPosition - prevPhrase.leading;
                int prevBodyEnd2 = prevPhrase.end - partPosition;
                return xPartRel >= prevBodyStart && xPartRel < prevBodyEnd2;
            }
            if (nextPhrase == null) {
                return false;
            }
            // Overlapping SP: A skips everything after the midpoint.
            if (phrase != null
                && TrySpOverlapMid(phrase, nextPhrase, partPosition, out int midTail)
                && xPartRel > midTail) {
                return true;
            }
            int nextBodyStart = nextPhrase.position - partPosition - nextPhrase.leading;
            int nextBodyEnd = nextPhrase.end - partPosition;
            return xPartRel >= nextBodyStart && xPartRel < nextBodyEnd;
        }

        /// <summary>
        /// Part-relative tick delta for <paramref name="ms"/> at <paramref name="partRelTick"/>.
        /// Returns 0 when <paramref name="ms"/> ≤ 0 (no stub).
        /// </summary>
        public static int TicksForMs(RenderPhrase phrase, int partRelTick, int partPosition, double ms) {
            if (ms <= 0) {
                return 0;
            }
            int abs = partRelTick + partPosition;
            double atMs = phrase.timeAxis.TickPosToMsPos(abs);
            return Math.Max(1, phrase.timeAxis.MsPosToTickPos(atMs + ms) - abs);
        }

        /// <summary>
        /// Split a gap so A's tail stub and B's head stub never overlap.
        /// Stub lengths respect per-phrase consonant budgets; each side is also
        /// capped to half the gap.
        /// </summary>
        public static void SeamDisplaySplit(
                RenderPhrase left, RenderPhrase right,
                int gapStart, int gapEnd, int partPosition,
                out int aTailEnd, out int bHeadStart) {
            int gapLen = gapEnd - gapStart;
            if (gapLen <= 0) {
                aTailEnd = gapStart;
                bHeadStart = gapEnd;
                return;
            }
            int maxEach = Math.Max(0, gapLen / 2);
            int aStub = Math.Min(
                TicksForMs(left, gapStart, partPosition, TailSpDisplayMs(left)), maxEach);
            int bStub = Math.Min(
                TicksForMs(right, gapEnd, partPosition, HeadSpDisplayMs(right, atSeamWithPrev: true)),
                maxEach);
            aTailEnd = gapStart + aStub;
            bHeadStart = gapEnd - bStub;
            if (aTailEnd > bHeadStart) {
                int mid = gapStart + gapLen / 2;
                aTailEnd = mid;
                bHeadStart = mid;
            }
        }

        /// <summary>
        /// Piano-roll display: skip SP samples that should not be drawn.
        /// Head/tail only extend so that phonemes-before/after-note + stub ≤
        /// <see cref="PitchSpDisplayMs"/>; close neighbours never cross.
        /// </summary>
        public static bool SkipSpPitchSampleForDisplay(
            int xPartRel, int phraseStartPartRel, int phraseEndPartRel,
            RenderPhrase phrase,
            RenderPhrase? prevPhrase, RenderPhrase? nextPhrase, int partPosition) {
            bool inHeadSp = xPartRel < phraseStartPartRel;
            bool inTailSp = xPartRel >= phraseEndPartRel;
            if (!inHeadSp && !inTailSp) {
                return false;
            }
            if (inHeadSp) {
                int headStub = TicksForMs(
                    phrase, phraseStartPartRel, partPosition,
                    HeadSpDisplayMs(phrase, atSeamWithPrev: prevPhrase != null));
                if (headStub <= 0 || xPartRel < phraseStartPartRel - headStub) {
                    return true;
                }
                if (prevPhrase == null) {
                    return false;
                }
                int prevBodyStart = prevPhrase.position - partPosition - prevPhrase.leading;
                int prevEnd = prevPhrase.end - partPosition;
                if (xPartRel >= prevBodyStart && xPartRel < prevEnd) {
                    return true;
                }
                if (prevEnd <= phraseStartPartRel) {
                    SeamDisplaySplit(prevPhrase, phrase, prevEnd, phraseStartPartRel, partPosition,
                        out _, out int bHeadStart);
                    return xPartRel < bHeadStart;
                }
                return false;
            }
            int tailStub = TicksForMs(phrase, phraseEndPartRel, partPosition, TailSpDisplayMs(phrase));
            if (tailStub <= 0 || xPartRel > phraseEndPartRel + tailStub) {
                return true;
            }
            if (nextPhrase == null) {
                return false;
            }
            int nextStart = nextPhrase.position - partPosition;
            int nextEnd = nextPhrase.end - partPosition;
            if (xPartRel >= nextStart && xPartRel < nextEnd) {
                return true;
            }
            if (nextStart >= phraseEndPartRel) {
                SeamDisplaySplit(phrase, nextPhrase, phraseEndPartRel, nextStart, partPosition,
                    out int aTailEnd, out _);
                return xPartRel >= aTailEnd;
            }
            return false;
        }

        /// <summary>
        /// Inclusive part-relative tick window of pitch samples worth iterating for display.
        /// Clamps head/tail pads to non-overlapping consonant-aware stubs.
        /// </summary>
        public static (int Start, int End) PitchDisplayTickWindow(
            RenderPhrase phrase, int phraseStartPartRel, int phraseEndPartRel,
            int pitchStart, int pitchEnd, int partPosition,
            RenderPhrase? prevPhrase = null, RenderPhrase? nextPhrase = null) {
            int headStub = TicksForMs(
                phrase, phraseStartPartRel, partPosition,
                HeadSpDisplayMs(phrase, atSeamWithPrev: prevPhrase != null));
            int tailStub = TicksForMs(phrase, phraseEndPartRel, partPosition, TailSpDisplayMs(phrase));
            int start = headStub > 0
                ? Math.Max(pitchStart, phraseStartPartRel - headStub)
                : Math.Max(pitchStart, phraseStartPartRel);
            int end = tailStub > 0
                ? Math.Min(pitchEnd, phraseEndPartRel + tailStub)
                : Math.Min(pitchEnd, phraseEndPartRel);
            if (prevPhrase != null) {
                int prevEnd = prevPhrase.end - partPosition;
                if (prevEnd <= phraseStartPartRel) {
                    SeamDisplaySplit(prevPhrase, phrase, prevEnd, phraseStartPartRel, partPosition,
                        out _, out int bHeadStart);
                    start = Math.Max(start, bHeadStart);
                } else {
                    start = Math.Max(start, phraseStartPartRel);
                }
            }
            if (nextPhrase != null) {
                int nextStart = nextPhrase.position - partPosition;
                if (nextStart >= phraseEndPartRel) {
                    SeamDisplaySplit(phrase, nextPhrase, phraseEndPartRel, nextStart, partPosition,
                        out int aTailEnd, out _);
                    end = Math.Min(end, aTailEnd);
                } else {
                    end = Math.Min(end, phraseEndPartRel);
                }
            }
            if (end < start) {
                return (phraseStartPartRel, phraseEndPartRel);
            }
            return (start, end);
        }

        /// <summary>
        /// A result's pitch resampled onto the masked curve grid, in absolute cents: the part-relative tick ranges it
        /// retakes, and values on the grid between voiced frames, linear from frame to frame. Padding, unvoiced
        /// frames and rests leave gaps.
        /// </summary>
        /// <param name="offset">The part-relative tick of the result's tick 0, i.e. of the phrase.</param>
        /// <param name="limit">The last tick of the phrase, relative to it; frames after it are padding.</param>
        internal static void CollectRenderedPitch(Render.RenderPitchResult result, int offset, int limit,
                List<(int from, int to)> cleared, List<(int x, float y)> values) {
            bool Voiced(int i) => result.tones[i] >= 0 && result.ticks[i] <= limit
                && (result.voiced == null || i >= result.voiced.Length || result.voiced[i]);
            foreach (var (start, end) in DiffSingerRetake.GetRetakeFrameRanges(result.retakeMask, result.tones.Length)) {
                cleared.Add((offset + (int)Math.Floor(result.ticks[start]), offset + (int)Math.Ceiling(result.ticks[end - 1])));
                int i = start;
                while (i < end) {
                    if (!Voiced(i)) {
                        i++;
                        continue;
                    }
                    int last = i;
                    while (last + 1 < end && Voiced(last + 1)) {
                        last++;
                    }
                    // Grid ticks from the first voiced frame to the last, linear between the frames around each.
                    int k = i;
                    int first = (int)Math.Ceiling((offset + result.ticks[i]) / UMaskedCurve.interval) * UMaskedCurve.interval;
                    for (int x = first; x <= offset + result.ticks[last]; x += UMaskedCurve.interval) {
                        double tick = x - offset;
                        while (k < last && result.ticks[k + 1] <= tick) {
                            k++;
                        }
                        float y = k == last || result.ticks[k + 1] == result.ticks[k]
                            ? result.tones[k]
                            : (float)(result.tones[k] + (tick - result.ticks[k]) / (result.ticks[k + 1] - result.ticks[k])
                                * (result.tones[k + 1] - result.tones[k]));
                        values.Add((x, y * 100));
                    }
                    i = last + 1;
                }
            }
        }
    }

    /// <summary>
    /// Ctrl+Shift+R: generate PITD with the DiffSinger pitch bank chosen in preferences.
    /// </summary>
    public class LoadPitchFromSourceSinger : LoadRenderedPitch {
        public LoadPitchFromSourceSinger() {
            name = "pianoroll.menu.notes.loadpitchfromsource";
        }

        protected override bool UseConfiguredPitchSource => true;
    }

    public class BakePitch : BatchEdit {
        public virtual string Name => name;
        private string name;
        public BakePitch() {
            name = "pianoroll.menu.notes.bakepitch";
        }

        struct Point {
            public int X;
            public double Y;
            public PitchPointShape shape;
            public Point(int X, double Y, PitchPointShape shape = PitchPointShape.l) {
                this.X = X;
                this.Y = Y;
                this.shape = shape;
            }

            public Point ChangeShape(PitchPointShape shape) {
                return new Point(X, Y, shape);
            }
        }

        double deltaY(Point pt, Point lineStart, Point lineEnd, PitchPointShape shape) {
            return pt.Y - MusicMath.InterpolateShape(lineStart.X, lineEnd.X, lineStart.Y, lineEnd.Y, pt.X, shape);
        }

        PitchPointShape DetermineShape(Point start, Point middle, Point end) {
            if (start.Y == end.Y) {
                return PitchPointShape.l;
            }
            var k = (middle.Y - start.Y) / (end.Y - start.Y);
            if (k > 0.67) {
                return PitchPointShape.o;
            }
            if (k < 0.33) {
                return PitchPointShape.i;
            }
            return PitchPointShape.l;
        }

        //reference: https://github.com/sdercolin/utaformatix3/blob/0f026f7024386ca8362972043c3471c6f2ac9859/src/main/kotlin/process/RdpSimplification.kt#L43
        /*
        * The Ramer–Douglas–Peucker algorithm is a line simplification algorithm
        * for reducing the number of points used to define its shape.
        *
        * Wikipedia: https://en.wikipedia.org/wiki/Ramer%E2%80%93Douglas%E2%80%93Peucker_algorithm
        * Implementation reference: https://rosettacode.org/wiki/Ramer-Douglas-Peucker_line_simplification
        * */
        //perpendicularDistance is replaced with deltaY, because the units of X and Y are different. 
        //result doesn't contain the last point to enhance performance in recursion
        List<Point> simplifyShape(List<Point> pointList, Double epsilon) {
            if (pointList.Count <= 2) {
                return pointList;
            }

            // Determine line shape
            var middlePoint = pointList[pointList.Count / 2];
            var startPoint = pointList[0];
            var endPoint = pointList[^1];
            var shape = DetermineShape(startPoint, middlePoint, endPoint);

            // Find the point with the maximum distance from line between start and end
            var dmax = 0.0;
            var index = 0;
            var end = pointList.Count - 1;
            for (var i = 1; i < end; i++) {
                var d = Math.Abs(deltaY(pointList[i], pointList[0], pointList[end], shape));
                if (d > dmax) {
                    index = i;
                    dmax = d;
                }
            }
            // If max distance is greater than epsilon, recursively simplify
            List<Point> results = new List<Point>();
            if (dmax > epsilon) {
                // Recursive call
                var recResults1 = simplifyShape(pointList.GetRange(0, index + 1), epsilon);
                var recResults2 = simplifyShape(pointList.GetRange(index, pointList.Count - index), epsilon);

                // Build the result list
                results.AddRange(recResults1);
                results.AddRange(recResults2);
                if (results.Count < 2) {
                    throw new Exception("Problem assembling output");
                }
            } else {
                //Just return the start point
                results.Add(pointList[0].ChangeShape(shape));
            }
            return results;
        }

        public static int LastIndexOfMin<T>(IList<T> self, Func<T, double> selector, int startIndex, int endIndex) {
            if (self == null) {
                throw new ArgumentNullException("self");
            }

            if (self.Count == 0) {
                throw new ArgumentException("List is empty.", "self");
            }

            var min = selector(self[endIndex - 1]);
            int minIndex = endIndex - 1;

            for (int i = endIndex - 1; i >= startIndex; --i) {
                var value = selector(self[i]);
                if (value < min) {
                    min = value;
                    minIndex = i;
                }
            }

            return minIndex;
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            TimeAxis timeAxis = project.timeAxis;
            const int pitchInterval = 5;
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            var positions = notes.Select(n => n.position + part.position).ToHashSet();
            var phrases = part.renderPhrases.Where(phrase => phrase.notes.Any(n => positions.Contains(phrase.position + n.position)));
            float minPitD = -1200;
            if (project.expressions.TryGetValue(Format.Ustx.PITD, out var descriptor)) {
                minPitD = descriptor.min;
            }
            //Dictionary from note start tick to pitch point
            //value is a tuple of (starttick, endtick, pitch points)
            //Here starttick and endtick are project absolute tick, and pitch points are ms relative to the starttick
            var pitchPointsPerNote = new Dictionary<int, Tuple<int, int, List<PitchPoint>>>();
            foreach (var phrase in phrases) {
                var pitchStart = -phrase.pitchLeading;
                //var ticks = Enumerable.Range(0, phrase.duration).Select(i => i * 5).ToArray();
                var pitches = phrase.pitches;
                var points = Enumerable.Zip(
                    Enumerable.Range(0, pitches.Length),
                    pitches,
                    (i, pitch) => new Point(pitchStart + i * pitchInterval, pitch)
                ).ToList();

                //Reduce pitch point
                var mustIncludeIndices = phrase.notes
                    .SelectMany(n => new[] {
                        n.position,
                        n.duration>160 ? n.end-80 : n.position+n.duration/2 })
                    .Select(t => (t - pitchStart) / pitchInterval)
                    .Prepend(0)
                    .Append(points.Count - 1)
                    .ToList();
                //pairwise(mustIncludePointIndices) 
                points = mustIncludeIndices.Zip(mustIncludeIndices.Skip(1),
                        (a, b) => simplifyShape(points.GetRange(a, b - a), 10))
                    .SelectMany(x => x).Append(points[^1]).ToList();

                //determine where to distribute pitch point
                int idx = 0;
                //note_boundary[i] is the index of the first pitch point after the end of note i
                var note_boundaries = new int[phrase.notes.Length + 1];
                note_boundaries[0] = 2;
                foreach (int i in Enumerable.Range(0, phrase.notes.Length)) {
                    var note = phrase.notes[i];
                    while (idx < points.Count
                        && points[idx].X < note.end) {
                        idx++;
                    }
                    note_boundaries[i + 1] = idx;
                }
                //if there is zero point in the note, adjusted_boundaries is the index of the last zero point
                //otherwise, it is the index of the pitch point with minimal y-distance to the note
                var adjusted_boundaries = new int[phrase.notes.Length + 1];
                adjusted_boundaries[0] = 2;
                foreach (int i in Enumerable.Range(0, phrase.notes.Length - 1)) {
                    var note = phrase.notes[i];
                    var notePitch = note.tone * 100;
                    //var zero_point = points.FindIndex(note_boundaries[i], note_boundaries[i + 1] - note_boundaries[i], p => p.Y == 0);
                    var zero_point = Enumerable.Range(0, note_boundaries[i + 1] - note_boundaries[i])
                        .Select(j => note_boundaries[i + 1] - 1 - j)
                        .Where(j => (points[j].Y - notePitch) * (points[j - 1].Y - notePitch) <= 0)
                        .DefaultIfEmpty(-1)
                        .First();
                    if (zero_point != -1) {
                        adjusted_boundaries[i + 1] = zero_point + 1;
                    } else {
                        adjusted_boundaries[i + 1] = LastIndexOfMin(points, p => Math.Abs(p.Y - notePitch), note_boundaries[i], note_boundaries[i + 1]) + 2;
                    }
                }
                adjusted_boundaries[^1] = note_boundaries[^1];
                //distribute pitch point to each note
                foreach (int i in Enumerable.Range(0, phrase.notes.Length)) {
                    var note = phrase.notes[i];
                    var pitch = points.GetRange(adjusted_boundaries[i] - 2, adjusted_boundaries[i + 1] - (adjusted_boundaries[i] - 2))
                        .Select(p => new PitchPoint(
                            (float)timeAxis.MsBetweenTickPos(note.position + part.position, p.X + part.position),
                            (float)(p.Y - note.tone * 100) / 10,
                            p.shape))
                        .ToList();
                    pitchPointsPerNote[note.position + phrase.position - part.position]
                        = Tuple.Create(
                            points[adjusted_boundaries[i] - 2].X + phrase.position,
                            points[adjusted_boundaries[i + 1] - 1].X + phrase.position,
                            pitch);
                }
            }
            docManager.StartUndoGroup("command.batch.note", true);
            //Apply pitch points to notes
            foreach (var note in notes) {
                if (pitchPointsPerNote.TryGetValue(note.position, out var tickRangeAndPitch)) {
                    var pitch = tickRangeAndPitch.Item3;
                    docManager.ExecuteCmd(new ResetPitchPointsCommand(part, note));
                    int index = 0;
                    foreach (var point in pitch) {
                        docManager.ExecuteCmd(new AddPitchPointCommand(part, note, point, index));
                        index++;
                    }
                    docManager.ExecuteCmd(new DeletePitchPointCommand(part, note, index));
                    docManager.ExecuteCmd(new DeletePitchPointCommand(part, note, index));
                    var lastPitch = note.pitch.data[^1];
                    docManager.ExecuteCmd(new MovePitchPointCommand(part, lastPitch, 0, -lastPitch.Y));

                }
            }
            //Erase PITD curve that has been converted to pitch points
            foreach (var note in notes) {
                if (pitchPointsPerNote.TryGetValue(note.position, out var tickRangeAndPitch)) {
                    var start = tickRangeAndPitch.Item1 - part.position;
                    var end = tickRangeAndPitch.Item2 - part.position;
                    docManager.ExecuteCmd(new PasteCurveCommand(project, part, Format.Ustx.PITD,
                        start, 0,
                        end, 0));
                }
            }
            //Clear vibratos for selected notes
            foreach (var note in notes) {
                if (note.vibrato.length > 0) {
                    docManager.ExecuteCmd(new VibratoLengthCommand(part, note, 0));
                }
            }
            //Clear MOD+ expressions for selected notes
            docManager.ExecuteCmd(new SetNotesSameExpressionCommand(DocManager.Inst.Project, project.tracks[part.trackNo], part, notes, "mod+", null));
            docManager.EndUndoGroup();
        }
    }

    public class RefreshRealCurves : BatchEdit {
        public virtual string Name => name;

        public bool IsAsync => true;

        private string name;

        public RefreshRealCurves() {
            name = "pianoroll.menu.notes.refreshrealcurves";
        }

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            RunAsync(
                project, part, selectedNotes, docManager,
                (current, total) => { }, CancellationToken.None);
        }

        public void RunAsync(
            UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken) {
            var renderer = project.tracks[part.trackNo].RendererSettings.Renderer;
            if (renderer == null || !renderer.SupportsRealCurve) {
                docManager.ExecuteCmd(new ErrorMessageNotification("Not supported"));
                return;
            }

            // Same reason as LoadRenderedPitch: the variance runs need the locks the
            // pre-render pass holds for whole audio phrases.
            using var preRenderHold = PlaybackManager.Inst.HoldPreRender();
            int finished = 0;
            setProgressCallback(0, part.renderPhrases.Count);
            var curveDict = new Dictionary<string, UCurve?>();
            var newXsDict = new Dictionary<string, List<int>>();
            var newYsDict = new Dictionary<string, List<int>>();
            for (int ph_i = 0; ph_i < part.renderPhrases.Count; ++ph_i) {
                var phrase = part.renderPhrases[ph_i];
                var results = renderer.LoadRenderedRealCurves(phrase);
                if (results.Count == 0) {
                    continue;
                }
                if (cancellationToken.IsCancellationRequested) break;
                foreach (var result in results) {
                    if (!curveDict.ContainsKey(result.abbr)) {
                        var curve = part.curves.FirstOrDefault(c => c.abbr == result.abbr);
                        curveDict[result.abbr] = curve;
                        newXsDict[result.abbr] = new List<int>();
                        newYsDict[result.abbr] = new List<int>();
                    }
                    var xs = newXsDict[result.abbr];
                    var ys = newYsDict[result.abbr];
                    var ticks = result.ticks.Select(t => phrase.position - part.position + (int)t).ToArray();
                    if (ticks.Length == 0) {
                        continue;
                    }
                    while (xs.Count > 0 && xs[^1] >= ticks[0]) {
                        xs.RemoveAt(xs.Count - 1);
                        ys.RemoveAt(ys.Count - 1);
                    }
                    xs.Add(ticks[0]);
                    ys.Add(-1);
                    xs.AddRange(ticks);
                    ys.AddRange(result.values.Select(v => (int)(v * 1000.0)));
                }
                finished += 1;
                setProgressCallback(finished, part.renderPhrases.Count);
            }
            var commands = curveDict
                .Select(kv => new MergedSetCurveCommand(
                    project, part, kv.Key,
                    kv.Value?.realXs.ToArray() ?? Array.Empty<int>(),
                    kv.Value?.realYs.ToArray() ?? Array.Empty<int>(),
                    newXsDict[kv.Key].ToArray(),
                    newYsDict[kv.Key].ToArray(),
                    true))
                .ToList();

            DocManager.Inst.PostOnUIThread(() => {
                docManager.StartUndoGroup("command.batch.note", true);
                commands.ForEach(docManager.ExecuteCmd);
                docManager.EndUndoGroup();
            });
        }
    }

    /// <summary>
    /// Explicit DiffSinger acoustic retake for selected notes (retake + gt_mel banks only).
    /// </summary>
    public class AcousticRetakeNotes : BatchEdit {
        public string Name => "context.note.acousticretake";

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            var track = project.tracks[part.trackNo];
            if (!DiffSinger.DiffSingerAcousticRetake.Supports(track.Singer)) {
                return;
            }
            var notes = selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList();
            if (notes.Count == 0) {
                return;
            }
            var positions = notes.Select(n => n.position + part.position).ToHashSet();
            var phrases = part.renderPhrases
                .Where(phrase => phrase.notes.Any(n => positions.Contains(phrase.position + n.position)))
                .ToArray();
            if (phrases.Length == 0) {
                return;
            }
            uint nonce = (uint)Random.Shared.Next(1, int.MaxValue);
            docManager.StartUndoGroup("context.note.acousticretake");
            docManager.ExecuteCmd(new AcousticRetakeCommand(part, phrases, positions, nonce));
            docManager.EndUndoGroup();
            int focusTick = notes[0].position + part.position;
            docManager.ExecuteCmd(new PreRenderNotification(part, focusTick, force: true));
        }
    }

    /// <summary>
    /// Toggle DiffSinger "vibrato → VPIT" binding on notes. Vibrato stays editable;
    /// when bound it modulates vocoder pitch instead of the acoustic F0.
    /// </summary>
    public class ToggleVibratoToVpit : BatchEdit {
        public virtual string Name => "pianoroll.menu.notes.vibratotovpit";

        public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) {
            if (part.trackNo < 0 || part.trackNo >= project.tracks.Count) {
                return;
            }
            var track = project.tracks[part.trackNo];
            if (track.Singer is not { Found: true, SingerType: USingerType.DiffSinger }) {
                return;
            }
            var notes = (selectedNotes.Count > 0 ? selectedNotes : part.notes.ToList())
                .Where(n => n.vibrato.length > 0)
                .ToList();
            if (notes.Count == 0) {
                return;
            }
            // Bind if any note is unbound; unbind only when all selected are already bound.
            bool enable = notes.Any(n => !n.vibratoToVpit);
            docManager.StartUndoGroup(Name, deferValidate: true);
            try {
                foreach (var note in notes) {
                    if (note.vibratoToVpit != enable) {
                        docManager.ExecuteCmd(new VibratoToVpitCommand(part, note, enable));
                    }
                }
            } finally {
                docManager.EndUndoGroup();
            }
        }
    }
}
