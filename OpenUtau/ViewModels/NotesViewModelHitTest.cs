using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Media.TextFormatting;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.App.ViewModels {
    public struct NoteHitInfo {
        public UNote note;
        public UPhoneme phoneme;
        public bool hitBody;
        public bool hitResizeArea;
        public bool hitResizeAreaFromStart;
        public bool hitX;
    }

    public struct PitchPointHitInfo {
        public UNote Note;
        public int Index;
        public bool OnPoint;
        public float X;
        public float Y;
    }

    public struct VibratoHitInfo {
        public UNote note;
        public bool hit;
        public bool hitToggle;
        public bool hitStart;
        public bool hitIn;
        public bool hitOut;
        public bool hitDepth;
        public bool hitShift;
        public bool hitPeriod;
        public Point point;
        public float initialShift;
    }

    public struct PhonemeHitInfo {
        public UPhoneme phoneme;
        public bool hit;
        public bool hitPosition;
        public bool hitPreutter;
        public bool hitOverlap;
        public bool hitAttackTime;
        public bool hitReleaseTime;
        public Point point;
    }

    public struct AliasHitInfo {
        public UPhoneme phoneme;
        public bool hit;
        /// <summary>When true, tag line was hit; when false (and hit), phoneme line was hit. Only in DiffSinger phoneme panel mode.</summary>
        public bool hitTagLine;
        public Point point;
    }

    public struct MergeGapHitInfo {
        public bool hit;
        public int startTick;
        public int endTick;
        public string phoneme;
        public Point point;
    }

    class NotesViewModelHitTest {
        private readonly NotesViewModel viewModel;

        public NotesViewModelHitTest(NotesViewModel viewModel) {
            this.viewModel = viewModel;
        }

        public NoteHitInfo HitTestNote(Point point) {
            if (viewModel.Part == null) {
                return default;
            }
            NoteHitInfo result = default;
            int tick = viewModel.PointToTick(point);
            foreach (UNote note in viewModel.Part.notes) {
                if (note.position > tick || note.End < tick) {
                    continue;
                }
                result.note = note;
                result.hitX = true;
                var tone = viewModel.PointToToneDouble(point);
                if (tone > note.AdjustedTone + 0.5 || tone < note.AdjustedTone - 0.5) {
                    continue;
                }
                result.hitBody = true;
                double x1 = viewModel.TickToneToPoint(note.position, note.AdjustedTone).X;
                double x2 = viewModel.TickToneToPoint(note.End, tone).X;
                var hitLeftResizeArea = point.X >= x1 && point.X < x1 + ViewConstants.ResizeMargin;
                var hitRightResizeArea = point.X <= x2 && point.X > x2 - ViewConstants.ResizeMargin;
                result.hitResizeAreaFromStart = hitLeftResizeArea && !hitRightResizeArea;  // prefer resizing from end
                result.hitResizeArea = hitLeftResizeArea || hitRightResizeArea;  // hit either of the areas
                break;
            }
            return result;
        }

        /// <summary>
        /// The other voice part on the track that a click on the notes at the point is for: one with a
        /// note there, or, outside the open part, the part the point is in. Null when the open part
        /// takes the click, as when one of its notes, pitch points or vibrato handles is there; pitch
        /// points can lie before the open part's start.
        /// </summary>
        public UVoicePart? HitTestOtherPartNote(Point point, bool pitchPointTool) {
            var part = viewModel.Part;
            if (part == null || HitTestNote(point).hitBody
                || HitTestPitchPoint(point, pitchPointTool).Note != null
                || HitTestVibrato(point).hit) {
                return null;
            }
            int tick = viewModel.PointToTick(point) + part.position;
            double tone = viewModel.PointToToneDouble(point);
            return OtherPartAt(tick, other => other.notes.Any(note =>
                other.position + note.position <= tick && tick <= other.position + note.End &&
                Math.Abs(tone - note.AdjustedTone) <= 0.5));
        }

        /// <summary>As <see cref="HitTestOtherPartNote"/>, for a click on the phonemes at the point.</summary>
        public UVoicePart? HitTestOtherPartPhoneme(Point point) {
            var part = viewModel.Part;
            if (part == null || !viewModel.ShowPhoneme || HitTestPhoneme(point).hit) {
                return null;
            }
            int tick = viewModel.PointToTick(point) + part.position;
            return OtherPartAt(tick, other => other.phonemes.Any(phoneme =>
                other.position + phoneme.position <= tick && tick <= other.position + phoneme.End));
        }

        UVoicePart? OtherPartAt(int tick, Func<UVoicePart, bool> hits) {
            // Parts later in the project are drawn on top in the parts panel, so they come first here too.
            var others = viewModel.OtherPartsOnTrack.Reverse().ToList();
            var hit = others.FirstOrDefault(hits);
            if (hit != null) {
                return hit;
            }
            var part = viewModel.Part!;
            if (part.position <= tick && tick < part.End) {
                return null;
            }
            return others.FirstOrDefault(other => other.position <= tick && tick < other.End);
        }

        public NoteHitInfo HitTestExp(Point point) {
            if (viewModel.Part == null) {
                return default;
            }
            int tick = viewModel.PointToTick(point);
            foreach (var phoneme in viewModel.Part.phonemes) {
                double leftBound = phoneme.position;
                double rightBound = phoneme.End;
                var note = phoneme.Parent;
                if (leftBound > tick || rightBound < tick) {
                    continue;
                }
                int left = phoneme.position;
                int right = phoneme.End;
                if (left <= tick && tick <= right) {
                    return new NoteHitInfo {
                        note = note,
                        phoneme = phoneme,
                        hitX = true,
                    };
                }
            }
            return default;
        }

        public List<NoteHitInfo> HitTestExpRange(Point point1, Point point2) {
            var hits = new List<NoteHitInfo>();
            if (viewModel.Part == null) {
                return hits;
            }
            int tick1 = viewModel.PointToTick(point1);
            int tick2 = viewModel.PointToTick(point2);
            foreach (var phoneme in viewModel.Part.phonemes) {
                double leftBound = phoneme.position;
                double rightBound = phoneme.End;
                var note = phoneme.Parent;
                if (leftBound > tick2 || rightBound < tick1) {
                    continue;
                }
                int left = phoneme.position;
                int right = phoneme.End;
                if (left <= tick2 && tick1 <= right) {
                    hits.Add(new NoteHitInfo {
                        note = note,
                        phoneme = phoneme,
                        hitX = true,
                    });
                }
            }
            return hits;
        }

        public PitchPointHitInfo HitTestPitchPoint(Point point, bool pitchPointTool = false) {
            if (viewModel.Part == null || !viewModel.ShowPitch) {
                return default;
            }
            double leftTick = viewModel.TickOffset - 480;
            double rightTick = leftTick + viewModel.ViewportTicks + 480;
            foreach (var note in viewModel.Part.notes) {
                if (note.LeftBound >= rightTick || note.RightBound <= leftTick || note.Error) {
                    continue;
                }
                if (Preferences.Default.LockUnselectedNotesPitch && viewModel.Selection.Count > 0 && !viewModel.Selection.Contains(note)) {
                    continue;
                }
                double lastX = 0, lastY = 0;
                double x_1 = 0, y_1 = 0;
                PitchPointShape lastShape = PitchPointShape.l;
                var timeAxis = viewModel.Project.timeAxis;
                for (int i = 0; i < note.pitch.data.Count; i++) {
                    var pit = note.pitch.data[i];
                    int posTick = timeAxis.MsPosToTickPos(note.PositionMs + pit.X) - viewModel.Part.position;
                    double tone = note.AdjustedTone + pit.Y / 10;
                    var pitPoint = viewModel.TickToneToPoint(posTick, tone);
                    double x = pitPoint.X;
                    double y = pitPoint.Y + viewModel.TrackHeight / 2;
                    if (Math.Abs(point.X - x) < 4 && Math.Abs(point.Y - y) < 4)
                        return new PitchPointHitInfo() {
                            Note = note,
                            Index = i,
                            OnPoint = true,
                        };
                    else if (point.X < x && i > 0 && point.X > lastX) {
                        // Hit test curve
                        double castY;
                        CubicSplineSegment? curve = null;
                        if (pitchPointTool) {
                            double msX = timeAxis.TickPosToMsPos(viewModel.PointToTick(point) + viewModel.Part.position) - note.PositionMs;
                            double decCentY = (viewModel.PointToToneDouble(point) - note.AdjustedTone) * 10;
                            return new PitchPointHitInfo() {
                                Note = note,
                                Index = i - 1,
                                OnPoint = false,
                                X = (float)msX,
                                Y = (float)decCentY,
                            };
                        } else if (note.pitch.data.Count > 2 && note.pitch.data[i - 1].shape == PitchPointShape.sp) {
                            double x2 = x, y2 = y;
                            if (i == 1) {
                                if (note.pitch.data[0].X > 0) {
                                    var pitPoint_1 = viewModel.TickToneToPoint(note.position, note.AdjustedTone);
                                    x2 = pitPoint_1.X;
                                } else {
                                    x_1 = lastX;
                                }
                                y_1 = lastY;
                            }
                            if (i < note.pitch.data.Count - 1) {
                                var pit2 = note.pitch.data[i + 1];
                                int posTick2 = timeAxis.MsPosToTickPos(note.PositionMs + pit2.X) - viewModel.Part.position;
                                double tone2 = note.AdjustedTone + pit2.Y / 10;
                                var pitPoint2 = viewModel.TickToneToPoint(posTick2, tone2);
                                x2 = pitPoint2.X;
                                y2 = pitPoint2.Y + viewModel.TrackHeight / 2;
                            } else if (note.pitch.data[i].X < note.DurationMs) {
                                var pitPoint2 = viewModel.TickToneToPoint(note.End, note.AdjustedTone);
                                x2 = pitPoint2.X;
                                y2 = pitPoint2.Y + viewModel.TrackHeight / 2;
                            }
                            curve = new CubicSplineSegment(
                                        x_1, y_1,
                                        lastX, lastY,
                                        x, y,
                                        x2, y2);
                            castY = curve.GetY(point.X) - point.Y;
                        } else {
                            if (y >= lastY) {
                                if (point.Y - y > 3 || lastY - point.Y > 3) break;
                            } else {
                                if (y - point.Y > 3 || point.Y - lastY > 3) break;
                            }
                            castY = MusicMath.InterpolateShape(lastX, x, lastY, y, point.X, lastShape) - point.Y;
                        }
                        double castX = (curve?.GetX(point.Y) ?? MusicMath.InterpolateShapeX(lastX, x, lastY, y, point.Y, lastShape)) - point.X;
                        double dis = double.IsNaN(castX) ? Math.Abs(castY) : Math.Cos(Math.Atan2(Math.Abs(castY), Math.Abs(castX))) * Math.Abs(castY);
                        if (dis < 3) {
                            double msX = timeAxis.TickPosToMsPos(viewModel.PointToTick(point) + viewModel.Part.position) - note.PositionMs;
                            double decCentY = (viewModel.PointToToneDouble(point) - note.AdjustedTone) * 10;
                            return new PitchPointHitInfo() {
                                Note = note,
                                Index = i - 1,
                                OnPoint = false,
                                X = (float)msX,
                                Y = (float)decCentY,
                            };
                        } else break;
                    }
                    x_1 = lastX;
                    y_1 = lastY;
                    lastX = x;
                    lastY = y;
                    lastShape = pit.shape;
                }
            }
            return default;
        }

        public double? SamplePitch(Point point) {
            if (viewModel.Part == null) {
                return null;
            }
            double tick = viewModel.PointToTick(point);
            var note = viewModel.Part.notes.FirstOrDefault(n => n.End >= tick);
            if (note == null && viewModel.Part.notes.Count > 0) {
                note = viewModel.Part.notes.Last();
            }
            if (note == null) {
                return null;
            }
            // Outside the note body (rest / lead-in / smart-merge seam): use the
            // render-phrase curve so full-gap portamento matches Overwrite mode.
            // note.pitch.Sample only knows the default ~40ms scoop and warps seams.
            if (tick < note.position || tick >= note.End) {
                var gapPitch = SamplePhrasePitchBeforeDeviation(tick);
                if (gapPitch != null) {
                    return gapPitch;
                }
            }
            double pitch = note.AdjustedTone * 100;
            pitch += note.pitch.Sample(viewModel.Project, viewModel.Part, note, tick) ?? 0;
            if (note.Next != null && note.Next.position == note.End) {
                double? delta = note.Next.pitch.Sample(viewModel.Project, viewModel.Part, note.Next, tick);
                if (delta != null) {
                    pitch += delta.Value + note.Next.AdjustedTone * 100 - note.AdjustedTone * 100;
                }
            }
            return pitch;
        }

        public double? SampleOverwritePitch(Point point) {
            if (viewModel.Part == null) {
                return null;
            }
            return SamplePhrasePitchBeforeDeviation(viewModel.PointToTick(point));
        }

        /// <summary>
        /// Phrase pitch before PITD (notes + vibrato + bends + merge/smart-seam portamento).
        /// Phrase body wins; overlapping SP pads split at the midpoint (same as PITD write).
        /// </summary>
        double? SamplePhrasePitchBeforeDeviation(double partRelTick) {
            if (viewModel.Part == null || viewModel.Part.renderPhrases.Count == 0) {
                return null;
            }
            var phrase = FindPhraseForPitchTick(viewModel.Part, partRelTick);
            if (phrase == null || phrase.pitchesBeforeDeviation.Length == 0) {
                return null;
            }
            int pitchStartRel = phrase.position - viewModel.Part.position - phrase.pitchLeading;
            int pitchIndex = (int)Math.Round((partRelTick - pitchStartRel) / 5.0);
            pitchIndex = Math.Clamp(pitchIndex, 0, phrase.pitchesBeforeDeviation.Length - 1);
            return phrase.pitchesBeforeDeviation[pitchIndex];
        }

        /// <summary>
        /// Which render phrase owns <paramref name="partRelTick"/> for pitch sampling /
        /// draw-tool base pitch. Must not pick a neighbour whose trailing SP merely
        /// overlaps this phrase's notes (that warped draw/overwrite on phrase B).
        /// </summary>
        internal static RenderPhrase? FindPhraseForPitchTick(UVoicePart part, double partRelTick) {
            var phrases = part.renderPhrases;
            if (phrases.Count == 0) {
                return null;
            }
            // 1) Phone body always wins — never sample A's tail while on B's notes.
            for (int i = 0; i < phrases.Count; i++) {
                var p = phrases[i];
                int bodyStart = p.position - part.position;
                int bodyEnd = p.end - part.position;
                if (partRelTick >= bodyStart && partRelTick < bodyEnd) {
                    return p;
                }
            }
            // 2) Head/tail SP: midpoint ownership when pads overlap (normal or smart).
            for (int i = 0; i < phrases.Count; i++) {
                var p = phrases[i];
                int phraseStart = p.position - part.position;
                int phraseEnd = p.end - part.position;
                double pitchStart = phraseStart - p.pitchLeading;
                double pitchEnd = phraseEnd + p.pitchTrailing;
                if (partRelTick < pitchStart || partRelTick > pitchEnd) {
                    continue;
                }
                var prev = i > 0 ? phrases[i - 1] : null;
                var next = i + 1 < phrases.Count ? phrases[i + 1] : null;
                if (partRelTick < phraseStart) {
                    if (prev != null
                        && LoadRenderedPitch.TrySpOverlapMid(prev, p, part.position, out int mid)
                        && partRelTick < mid) {
                        continue; // earlier phrase owns this half of the overlap
                    }
                    return p;
                }
                if (partRelTick >= phraseEnd) {
                    if (next != null
                        && LoadRenderedPitch.TrySpOverlapMid(p, next, part.position, out int mid)
                        && partRelTick > mid) {
                        continue; // later phrase owns this half
                    }
                    return p;
                }
            }
            return phrases.FirstOrDefault(p => p.end - part.position >= partRelTick)
                ?? phrases.LastOrDefault();
        }

        /// <summary>
        /// Final piano-roll pitch (notes + vibrato + pitch points + PITD), in tone*100 units.
        /// Used by VPIT draw so the vocoder curve follows the mouse absolutely.
        /// </summary>
        public double? SampleFinalPitch(Point point) {
            if (viewModel.Part == null || viewModel.Part.renderPhrases.Count == 0) {
                return null;
            }
            double tick = viewModel.PointToTick(point);
            var phrase = FindPhraseForPitchTick(viewModel.Part, tick);
            if (phrase == null || phrase.pitches.Length == 0) {
                return null;
            }
            int pitchStartRel = phrase.position - viewModel.Part.position - phrase.pitchLeading;
            var pitchIndex = (int)Math.Round((tick - pitchStartRel) / 5.0);
            pitchIndex = Math.Clamp(pitchIndex, 0, phrase.pitches.Length - 1);
            return phrase.pitches[pitchIndex];
        }

        public VibratoHitInfo HitTestVibrato(Point mousePos) {
            if (viewModel.Part == null || !viewModel.ShowVibrato) {
                return default;
            }
            VibratoHitInfo result = default;
            result.point = mousePos;
            foreach (var note in viewModel.Part.notes) {
                if (Preferences.Default.LockUnselectedNotesVibrato && viewModel.Selection.Count > 0 && !viewModel.Selection.Contains(note)) {
                    continue;
                }
                result.note = note;
                UVibrato vibrato = note.vibrato;
                Point toggle = viewModel.TickToneToPoint(vibrato.GetToggle(note));
                toggle = toggle.WithX(toggle.X - 10);
                if (WithIn(toggle, mousePos, 5)) {
                    result.hit = true;
                    result.hitToggle = true;
                    return result;
                }
                if (vibrato.length == 0) {
                    continue;
                }
                Point start = viewModel.TickToneToPoint(vibrato.GetEnvelopeStart(note));
                Point fadeIn = viewModel.TickToneToPoint(vibrato.GetEnvelopeFadeIn(note));
                Point fadeOut = viewModel.TickToneToPoint(vibrato.GetEnvelopeFadeOut(note));
                if (WithIn(start, mousePos, 3)) {
                    result.hit = true;
                    result.hitStart = true;
                } else if (WithIn(fadeIn, mousePos, 3)) {
                    result.hit = true;
                    result.hitIn = true;
                } else if (WithIn(fadeOut, mousePos, 3)) {
                    result.hit = true;
                    result.hitOut = true;
                } else if (Math.Abs(fadeIn.Y - mousePos.Y) < 3 && fadeIn.X < mousePos.X && mousePos.X < fadeOut.X) {
                    result.hit = true;
                    result.hitDepth = true;
                }

                vibrato.GetPeriodStartEnd(DocManager.Inst.Project, note, out var periodStartPos, out var periodEndPos);
                Point periodStart = viewModel.TickToneToPoint(periodStartPos);
                Point periodEnd = viewModel.TickToneToPoint(periodEndPos);
                if (Math.Abs(mousePos.Y - periodEnd.Y) < viewModel.TrackHeight / 6) {
                    if (Math.Abs(mousePos.X - periodEnd.X) < 3) {
                        result.hit = true;
                        result.hitPeriod = true;
                    } else if (mousePos.X > periodStart.X && mousePos.X < periodEnd.X) {
                        result.hit = true;
                        result.hitShift = true;
                        result.initialShift = vibrato.shift;
                    }
                }
                if (result.hit) {
                    return result;
                }
            }
            return default;
        }

        public MergeGapHitInfo HitTestMergeGap(Point mousePos) {
            var part = viewModel.Part;
            if (part == null || !viewModel.ShowPhoneme || !Preferences.Default.DiffSingerPhonemePanelMode) {
                return default;
            }
            double tagStripH = 0;
            if (part.trackNo < viewModel.Project.tracks.Count) {
                var track = viewModel.Project.tracks[part.trackNo];
                if (!PhonemeUIRender.ShouldHideLangPrefixForDisplay(track)) {
                    tagStripH = ViewConstants.PhonemeTagStripHeight;
                }
            }
            double barY = tagStripH;
            double barH = viewModel.PhonemePanelHeight;
            if (mousePos.Y < barY || mousePos.Y > barY + barH) {
                return default;
            }
            foreach (var gap in MergeGapUtil.Enumerate(part)) {
                double xLeft = viewModel.TickToneToPoint(gap.StartTick, 0).X;
                double xRight = viewModel.TickToneToPoint(gap.EndTick, 0).X;
                if (xRight < xLeft + 2) {
                    xRight = xLeft + 2;
                }
                if (mousePos.X >= xLeft && mousePos.X <= xRight) {
                    return new MergeGapHitInfo {
                        hit = true,
                        startTick = gap.StartTick,
                        endTick = gap.EndTick,
                        phoneme = gap.Phoneme,
                        point = mousePos,
                    };
                }
            }
            return default;
        }

        public PhonemeHitInfo HitTestPhoneme(Point mousePos) {
            var part = viewModel.Part;
            if (part == null || !viewModel.ShowPhoneme) {
                return default;
            }
            var timeAxis = viewModel.Project.timeAxis;
            PhonemeHitInfo result = default;
            result.point = mousePos;
            double leftTick = viewModel.TickOffset - 480;
            double rightTick = leftTick + viewModel.ViewportTicks + 480;
            int startIndex = OpenUtau.App.Controls.PhonemeViewport.FirstIndexPossiblyVisible(part.phonemes, leftTick);
            for (int pi = startIndex; pi < part.phonemes.Count; pi++) {
                var phoneme = part.phonemes[pi];
                double leftBound = timeAxis.MsPosToTickPos(phoneme.PositionMs - phoneme.preutter) - part.position;
                double rightBound = phoneme.End;
                var note = phoneme.Parent;
                if (rightBound <= leftTick) {
                    continue;
                }
                if (leftBound >= rightTick) {
                    break;
                }
                if (note.Error || note.OverlapError) {
                    continue;
                }
                Point point;
                // Skip envelope handles when DiffSinger panel mode is on, or the renderer ignores envelopes.
                if (!Preferences.Default.DiffSingerPhonemePanelMode
                    && PhonemeUIRender.SupportsPhonemeEnvelope(part)) {
                    var (barY, barHeight) = ViewConstants.GetClassicPhonemeEnvelopeLayout();
                    int p0Tick = timeAxis.MsPosToTickPos(phoneme.PositionMs + phoneme.envelope.data[0].X) - part.position;
                    double p0x = viewModel.TickToneToPoint(p0Tick, 0).X;
                    var pt = new Point(p0x, barY + (1 - phoneme.envelope.data[0].Y / 100) * barHeight - 1);
                    if (WithIn(pt, mousePos, 3)) {
                        result.phoneme = phoneme;
                        result.hit = true;
                        result.hitPreutter = true;
                        return result;
                    }
                    int p1Tick = timeAxis.MsPosToTickPos(phoneme.PositionMs + phoneme.envelope.data[1].X) - part.position;
                    double p1x = viewModel.TickToneToPoint(p1Tick, 0).X;
                    pt = new Point(p1x, barY + (1 - phoneme.envelope.data[1].Y / 100) * barHeight);
                    if (WithIn(pt, mousePos, 3)) {
                        result.phoneme = phoneme;
                        result.hit = true;
                        result.hitAttackTime = true;
                        return result;
                    }
                    int p3Tick = timeAxis.MsPosToTickPos(phoneme.PositionMs + phoneme.envelope.data[3].X) - part.position;
                    double p3x = viewModel.TickToneToPoint(p3Tick, 0).X;
                    pt = new Point(p3x, barY + (1 - phoneme.envelope.data[3].Y / 100) * barHeight);
                    if (WithIn(pt, mousePos, 3)) {
                        result.phoneme = phoneme;
                        result.hit = true;
                        result.hitReleaseTime = true;
                        return result;
                    }
                    int p4Tick = timeAxis.MsPosToTickPos(phoneme.PositionMs + phoneme.envelope.data[4].X) - part.position;
                    double p4x = viewModel.TickToneToPoint(p4Tick, 0).X;
                    pt = new Point(p4x, barY + (1 - phoneme.envelope.data[4].Y / 100) * barHeight - 1);
                    if (phoneme.Next != null && phoneme.Next.position == phoneme.End && WithIn(pt, mousePos, 3)) {
                        result.phoneme = phoneme;
                        result.hit = true;
                        result.hitOverlap = true;
                        return result;
                    }
                }
                point = viewModel.TickToneToPoint(phoneme.position, 0);
                double xLeft = point.X;
                // DiffSinger: use rect-based hit (strip centered on bar) within bar Y bounds for reliable grabbing
                if (Preferences.Default.DiffSingerPhonemePanelMode) {
                    double tagStripH = 0;
                    if (part.trackNo < viewModel.Project.tracks.Count) {
                        var track = viewModel.Project.tracks[part.trackNo];
                        if (!PhonemeUIRender.ShouldHideLangPrefixForDisplay(track)) {
                            tagStripH = ViewConstants.PhonemeTagStripHeight;
                        }
                    }
                    double barY = tagStripH;
                    double barH = viewModel.PhonemePanelHeight;
                    double grabHalf = OpenUtau.App.Controls.PhonemeViewport.StickGrabHalfWidth;
                    var grabRect = new Rect(xLeft - grabHalf, barY, grabHalf * 2, barH);
                    if (grabRect.Contains(mousePos)) {
                        result.phoneme = phoneme;
                        result.hit = true;
                        result.hitPosition = true;
                        return result;
                    }
                } else if (Math.Abs(xLeft - mousePos.X) < 3) {
                    result.phoneme = phoneme;
                    result.hit = true;
                    result.hitPosition = true;
                    return result;
                }
            }
            return result;
        }

        public AliasHitInfo HitTestAlias(Point mousePos) {
            var part = viewModel.Part;
            if (part == null || !viewModel.ShowPhoneme) {
                return default;
            }
            AliasHitInfo result = default;
            result.point = mousePos;
            double lastTextEndX = double.NegativeInfinity;
            bool raiseText = false;
            double leftTick = viewModel.TickOffset - 480;
            double rightTick = leftTick + viewModel.ViewportTicks + 480;
            string langCode = PhonemeUIRender.getLangCode(part);
            int startIndex = OpenUtau.App.Controls.PhonemeViewport.FirstIndexPossiblyVisible(part.phonemes, leftTick);
            for (int pi = startIndex; pi < part.phonemes.Count; pi++) {
                var phoneme = part.phonemes[pi];
                double leftBound = viewModel.Project.timeAxis.MsPosToTickPos(phoneme.PositionMs - phoneme.preutter) - part.position;
                double rightBound = phoneme.End;
                var note = phoneme.Parent;
                if (rightBound <= leftTick) {
                    continue;
                }
                if (leftBound >= rightTick) {
                    break;
                }
                if (note.OverlapError) {
                    continue;
                }
                if (viewModel.TickWidth <= ViewConstants.PianoRollTickWidthShowDetails) {
                    continue;
                }
                // DiffSinger mode: tag above bars (tag strip +20px, hidden when DiffSingerLangCodeHide), phoneme inside bars; bar height = PhonemePanelHeight
                if (Preferences.Default.DiffSingerPhonemePanelMode) {
                    double tagStripHeight = 0;
                    if (part.trackNo < viewModel.Project.tracks.Count) {
                        var track = viewModel.Project.tracks[part.trackNo];
                        if (!PhonemeUIRender.ShouldHideLangPrefixForDisplay(track)) {
                            tagStripHeight = ViewConstants.PhonemeTagStripHeight;
                        }
                    }
                    double barY = tagStripHeight;
                    double barHeight = viewModel.PhonemePanelHeight;
                    // Leave this stick's right half for grab (left edge inset), and 1px left of
                    // the *next* stick center so the resize cursor hits the stick line itself.
                    // The rest of the next stick's left half stays covered — avoids neighbor steals.
                    double leftEdge = OpenUtau.App.Controls.PhonemeViewport.StickGrabHalfWidth;
                    double nextStickLeftPx = OpenUtau.App.Controls.PhonemeViewport.StickCenterLeftCursorPx;
                    double xLeft = viewModel.TickToneToPoint(phoneme.position, 0).X;
                    double xRight = viewModel.TickToneToPoint(phoneme.End, 0).X;
                    double w = Math.Max(0, xRight - xLeft - leftEdge - nextStickLeftPx);
                    var tagRect = new Rect(xLeft + leftEdge, 0, w, tagStripHeight);
                    var phonemeRect = new Rect(xLeft + leftEdge, barY, w, barHeight);
                    if (tagRect.Contains(mousePos)) {
                        result.phoneme = phoneme;
                        result.hit = true;
                        result.hitTagLine = true;
                        return result;
                    }
                    if (phonemeRect.Contains(mousePos)) {
                        result.phoneme = phoneme;
                        result.hit = true;
                        result.hitTagLine = false;
                        return result;
                    }
                    continue;
                }
                string phonemeText = !string.IsNullOrEmpty(phoneme.phonemeMapped) ? phoneme.phonemeMapped : phoneme.phoneme;
                if (string.IsNullOrEmpty(phonemeText)) {
                    continue;
                }
                (double textX, double textY, Size size, TextLayout textLayout)
                    = PhonemeUIRender.AliasPosition(viewModel, phoneme, langCode, ref lastTextEndX, ref raiseText);
                var rect = new Rect(new Point(textX - 2, textY + 1.5), size);
                if (rect.Contains(mousePos)) {
                    result.phoneme = phoneme;
                    result.hit = true;
                    return result;
                }
            }
            return result;
        }

        private bool WithIn(Point p0, Point p1, double dist) {
            return Math.Abs(p0.X - p1.X) < dist && Math.Abs(p0.Y - p1.Y) < dist;
        }
    }
}
