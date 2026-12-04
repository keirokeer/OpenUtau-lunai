using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using OpenUtau.App;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.Controls {
    class PhonemeCanvas : Control {
        private static readonly IPen ErrorPen = new Pen(Brushes.Red, 1);

        public static readonly DirectProperty<PhonemeCanvas, IBrush> BackgroundProperty =
            AvaloniaProperty.RegisterDirect<PhonemeCanvas, IBrush>(
                nameof(Background),
                o => o.Background,
                (o, v) => o.Background = v);
        public static readonly DirectProperty<PhonemeCanvas, double> TickWidthProperty =
            AvaloniaProperty.RegisterDirect<PhonemeCanvas, double>(
                nameof(TickWidth),
                o => o.TickWidth,
                (o, v) => o.TickWidth = v);
        public static readonly DirectProperty<PhonemeCanvas, double> TickOffsetProperty =
            AvaloniaProperty.RegisterDirect<PhonemeCanvas, double>(
                nameof(TickOffset),
                o => o.TickOffset,
                (o, v) => o.TickOffset = v);
        public static readonly DirectProperty<PhonemeCanvas, UVoicePart?> PartProperty =
            AvaloniaProperty.RegisterDirect<PhonemeCanvas, UVoicePart?>(
                nameof(Part),
                o => o.Part,
                (o, v) => o.Part = v);
        public static readonly DirectProperty<PhonemeCanvas, bool> ShowPhonemeProperty =
            AvaloniaProperty.RegisterDirect<PhonemeCanvas, bool>(
                nameof(ShowPhoneme),
                o => o.ShowPhoneme,
                (o, v) => o.ShowPhoneme = v);

        public IBrush Background {
            get => background;
            private set => SetAndRaise(BackgroundProperty, ref background, value);
        }
        public double TickWidth {
            get => tickWidth;
            private set => SetAndRaise(TickWidthProperty, ref tickWidth, value);
        }
        public double TickOffset {
            get => tickOffset;
            private set => SetAndRaise(TickOffsetProperty, ref tickOffset, value);
        }
        public UVoicePart? Part {
            get => part;
            set => SetAndRaise(PartProperty, ref part, value);
        }
        public bool ShowPhoneme {
            get => showPhoneme;
            private set => SetAndRaise(ShowPhonemeProperty, ref showPhoneme, value);
        }

        private IBrush background = Brushes.Transparent;
        private double tickWidth;
        private double tickOffset;
        private UVoicePart? part;
        private bool showPhoneme = true;

        private HashSet<UNote> selectedNotes = new HashSet<UNote>();
        private Geometry pointGeometry;
        private UPhoneme? mouseoverPhoneme;
        private IBrush? embeddedBackgroundBrush;

        public PhonemeCanvas() {
            ClipToBounds = true;
            pointGeometry = new EllipseGeometry(new Rect(-2.5, -2.5, 5, 5));
            MessageBus.Current.Listen<NotesRefreshEvent>()
                .Subscribe(_ => CoalescedInvalidate.Request(this));
            MessageBus.Current.Listen<NotesSelectionEvent>()
                .Subscribe(e => {
                    selectedNotes.Clear();
                    selectedNotes.UnionWith(e.selectedNotes);
                    selectedNotes.UnionWith(e.tempSelectedNotes);
                    CoalescedInvalidate.Request(this);
                });
            MessageBus.Current.Listen<PhonemeMouseoverEvent>()
                .Subscribe(e => {
                    if (mouseoverPhoneme != e.mouseoverPhoneme) {
                        mouseoverPhoneme = e.mouseoverPhoneme;
                        CoalescedInvalidate.Request(this);
                    }
                });
            MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => {
                    embeddedBackgroundBrush = null;
                    CoalescedInvalidate.Request(this);
                });
        }

        IBrush GetEmbeddedBackgroundBrush() {
            if (embeddedBackgroundBrush != null) {
                return embeddedBackgroundBrush;
            }
            var canvasColor = Avalonia.Media.Colors.Transparent;
            if (Application.Current?.TryGetResource("WorkspaceCanvasColor", ActualThemeVariant, out var resource) == true
                && resource is Color color) {
                canvasColor = color;
            }
            var transparent = Color.FromArgb(0, canvasColor.R, canvasColor.G, canvasColor.B);
            byte bottomAlpha = (byte)Math.Round(255 * ViewConstants.PhonemeEmbeddedBackgroundBottomOpacity);
            var bottom = Color.FromArgb(bottomAlpha, canvasColor.R, canvasColor.G, canvasColor.B);
            embeddedBackgroundBrush = new LinearGradientBrush {
                StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                GradientStops = {
                    new GradientStop(transparent, 0),
                    new GradientStop(bottom, 1),
                },
            };
            return embeddedBackgroundBrush;
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == PartProperty ||
                change.Property == TickWidthProperty ||
                change.Property == TickOffsetProperty ||
                change.Property == ShowPhonemeProperty ||
                change.Property == BoundsProperty ||
                change.Property == DataContextProperty ||
                change.Property == BackgroundProperty) {
                CoalescedInvalidate.Request(this);
            }
        }

        public override void Render(DrawingContext context) {
            base.Render(context);
            if (Part == null || !ShowPhoneme) {
                return;
            }
            var viewModel = ((PianoRollViewModel?)DataContext)?.NotesViewModel;
            if (viewModel == null) {
                return;
            }
            bool diffSingerMode = Preferences.Default.DiffSingerPhonemePanelMode;
            if (!diffSingerMode) {
                context.DrawRectangle(GetEmbeddedBackgroundBrush(), null, Bounds.WithX(0).WithY(0));
            } else if (Background is IBrush bg) {
                context.DrawRectangle(bg, null, Bounds.WithX(0).WithY(0));
            }
            double leftTick = TickOffset - 480;
            double rightTick = TickOffset + Bounds.Width / TickWidth + 480;
            // The phonemes of the other parts on the track, see-through as their notes are.
            using (context.PushOpacity(NotesCanvas.OtherPartOpacity)) {
                foreach (var other in viewModel.OtherPartsOnTrack) {
                    int offset = other.position - Part.position;
                    if (other.Duration + offset <= leftTick || rightTick <= offset) {
                        continue;
                    }
                    using var moved = context.PushTransform(Matrix.CreateTranslation(offset * TickWidth, 0));
                    RenderPhonemes(context, viewModel, other, leftTick - offset, rightTick - offset);
                }
            }
            RenderPhonemes(context, viewModel, Part, leftTick, rightTick);
        }

        /// <summary>Draws a part's phonemes between two ticks of that part, in that part's ticks.</summary>
        private void RenderPhonemes(DrawingContext context, NotesViewModel viewModel, UVoicePart part, double leftTick, double rightTick) {
            string langCode = PhonemeUIRender.getLangCode(part);
            bool diffSingerMode = Preferences.Default.DiffSingerPhonemePanelMode;
            bool usePhonemeBars = diffSingerMode || !PhonemeUIRender.SupportsPhonemeEnvelope(part);
            var track = part.trackNo < viewModel.Project.tracks.Count ? viewModel.Project.tracks[part.trackNo] : null;
            bool hideLangPrefix = PhonemeUIRender.ShouldHideLangPrefixForDisplay(track);
            bool raiseText = false;
            double lastTextEndX = double.NegativeInfinity;

            // In DiffSinger mode: tag strip at top (hidden when DiffSingerLangCodeHide), bars below; in UTAU mode: use original layout
            double tagStripHeight = 0, barY, barHeight;
            if (diffSingerMode) {
                tagStripHeight = hideLangPrefix ? 0 : ViewConstants.PhonemeTagStripHeight;
                barY = tagStripHeight;
                barHeight = Math.Max(0, Bounds.Height - tagStripHeight);
            } else {
                (barY, barHeight) = ViewConstants.GetClassicPhonemeEnvelopeLayout();
            }
            // Right-edge sticks only at render-phrase ends (not every phoneme bar).
            var phraseEndPhonemes = BuildPhraseEndPhonemes(part, usePhonemeBars);
            int startIndex = PhonemeViewport.FirstIndexPossiblyVisible(
                part.phonemes, leftTick);
            for (int pi = startIndex; pi < part.phonemes.Count; pi++) {
                var phoneme = part.phonemes[pi];
                double leftBound = viewModel.Project.timeAxis.MsPosToTickPos(phoneme.PositionMs - phoneme.preutter) - part.position;
                double rightBound = phoneme.End;
                if (rightBound < leftTick) {
                    continue;
                }
                if (leftBound > rightTick) {
                    break;
                }
                if (phoneme.Parent.OverlapError) {
                    continue;
                }
                var timeAxis = viewModel.Project.timeAxis;
                double x = Math.Round(viewModel.TickToneToPoint(phoneme.position, 0).X) + 0.5;
                double posMs = phoneme.PositionMs;
                if (!phoneme.Error) {
                    var pen = selectedNotes.Contains(phoneme.Parent) ? ThemeManager.NoteBorderPenPressed : ThemeManager.NoteBorderPen;
                    IBrush brush;

                    if (usePhonemeBars) {
                        brush = selectedNotes.Contains(phoneme.Parent) ? ThemeManager.PhonemeBrush : ThemeManager.PhonemeEmptyBrush;
                        double xLeft = viewModel.TickToneToPoint(phoneme.position, 0).X;
                        double xRight = viewModel.TickToneToPoint(phoneme.End, 0).X;
                        // Draw delta region (original → new position) when timing was moved, using NoteColor
                        if (phoneme.rawPosition != phoneme.position) {
                            double xRaw = viewModel.TickToneToPoint(phoneme.rawPosition, 0).X;
                            double xMin = Math.Min(xRaw, xLeft);
                            double xMax = Math.Max(xRaw, xLeft);
                            var deltaRect = new Rect(xMin, barY, xMax - xMin, barHeight);
                            context.DrawRectangle(ThemeManager.PhonemeBrush, null, deltaRect);
                        }
                        var rect = new Rect(xLeft, barY, xRight - xLeft, barHeight);
                        context.DrawRectangle(brush, null, rect);
                        if (phraseEndPhonemes.Contains(phoneme)) {
                            var penBar = selectedNotes.Contains(phoneme.Parent) ? ThemeManager.NoteBorderPenPressed : ThemeManager.NoteBorderPen;
                            context.DrawLine(penBar, new Point(xRight, barY), new Point(xRight, barY + barHeight));
                        }
                    } else {
                        brush = selectedNotes.Contains(phoneme.Parent) ? ThemeManager.NoteBrushPressed : ThemeManager.PhonemeBrush;
                        // Standard UTAU mode: draw envelope shape with preutter/overlap points
                        double x0 = viewModel.TickToneToPoint(timeAxis.MsPosToTickPos(posMs + phoneme.envelope.data[0].X) - part.position, 0).X;
                        double y0 = (1 - phoneme.envelope.data[0].Y / 100) * barHeight;
                        double x1 = viewModel.TickToneToPoint(timeAxis.MsPosToTickPos(posMs + phoneme.envelope.data[1].X) - part.position, 0).X;
                        double y1 = (1 - phoneme.envelope.data[1].Y / 100) * barHeight;
                        double x2 = viewModel.TickToneToPoint(timeAxis.MsPosToTickPos(posMs + phoneme.envelope.data[2].X) - part.position, 0).X;
                        double y2 = (1 - phoneme.envelope.data[2].Y / 100) * barHeight;
                        double x3 = viewModel.TickToneToPoint(timeAxis.MsPosToTickPos(posMs + phoneme.envelope.data[3].X) - part.position, 0).X;
                        double y3 = (1 - phoneme.envelope.data[3].Y / 100) * barHeight;
                        double x4 = viewModel.TickToneToPoint(timeAxis.MsPosToTickPos(posMs + phoneme.envelope.data[4].X) - part.position, 0).X;
                        double y4 = (1 - phoneme.envelope.data[4].Y / 100) * barHeight;

                        var point0 = new Point(x0, barY + y0);
                        var point1 = new Point(x1, barY + y1);
                        var point2 = new Point(x2, barY + y2);
                        var point3 = new Point(x3, barY + y3);
                        var point4 = new Point(x4, barY + y4);
                        var polyline = new PolylineGeometry(new Point[] { point0, point1, point2, point3, point4 }, true);
                        context.DrawGeometry(brush, pen, polyline);

                        brush = phoneme.preutterDelta.HasValue ? pen!.Brush! : ThemeManager.BackgroundBrush!;
                        using (var state = context.PushTransform(Matrix.CreateTranslation(x0, barY + y0 - 1))) {
                            context.DrawGeometry(brush, pen, pointGeometry);
                        }
                        brush = phoneme.attackTimeDelta.HasValue ? pen!.Brush! : ThemeManager.BackgroundBrush!;
                        using (var state = context.PushTransform(Matrix.CreateTranslation(point1))) {
                            context.DrawGeometry(brush, pen, pointGeometry);
                        }
                        brush = phoneme.releaseTimeDelta.HasValue ? pen!.Brush! : ThemeManager.BackgroundBrush!;
                        using (var state = context.PushTransform(Matrix.CreateTranslation(point3))) {
                            context.DrawGeometry(brush, pen, pointGeometry);
                        }
                        if (phoneme.Next != null && phoneme.Next.adjacent) {
                            brush = phoneme.Next.overlapDelta.HasValue ? pen!.Brush! : ThemeManager.BackgroundBrush!;
                            using (var state = context.PushTransform(Matrix.CreateTranslation(x4, barY + y4 - 1))) {
                                context.DrawGeometry(brush, pen, pointGeometry);
                            }
                        }
                    }
                }

                var penPos = ThemeManager.NoteBorderPen;
                if (phoneme.rawPosition != phoneme.position) {
                    penPos = ThemeManager.NoteBorderPenThickness3;
                }
                if (diffSingerMode) {
                    // Left border / timing indicator (thicker when moved).
                    var xLeft = viewModel.TickToneToPoint(phoneme.position, 0).X;
                    context.DrawLine(penPos, new Point(xLeft, barY), new Point(xLeft, barY + barHeight));
                } else {
                    context.DrawLine(penPos, new Point(x, barY), new Point(x, barY + barHeight));
                }

                // FIXME: Changing code below may break `HitTestAlias`.
                if (viewModel.TickWidth > ViewConstants.PianoRollTickWidthShowDetails) {
                    string phonemeText = !string.IsNullOrEmpty(phoneme.phonemeMapped) ? phoneme.phonemeMapped : phoneme.phoneme;
                    if (!string.IsNullOrEmpty(phonemeText)) {
                        if (diffSingerMode) {
                            (string tagText, string phonemeOnlyText) = PhonemeUIRender.SplitTagAndPhoneme(phonemeText, langCode);
                            double xLeft = viewModel.TickToneToPoint(phoneme.position, 0).X;
                            double xRight = viewModel.TickToneToPoint(phoneme.End, 0).X;
                            double barWidth = Math.Max(0, xRight - xLeft);
                            var brush = ThemeManager.ForegroundBrush!;
                            var bold = phoneme.phoneme != phoneme.rawPhoneme;
                            const int fontSize = 14;
                            // Tag above bars (in tag strip)
                            if (!hideLangPrefix && !string.IsNullOrEmpty(tagText)) {
                                var tagRect = new Rect(xLeft, 0, barWidth, tagStripHeight);
                                using (context.PushClip(tagRect)) {
                                    var tagLayout = TextLayoutCache.Get(tagText, brush, fontSize, false);
                                    double tagY = (tagStripHeight - tagLayout.Height) / 2;
                                    using (context.PushTransform(Matrix.CreateTranslation(xLeft + 2, tagY))) {
                                        tagLayout.Draw(context, new Point());
                                    }
                                }
                            }
                            // Phoneme only inside bar, vertically centered.
                            // With active blend: primary on first line, blend target on second (e.g. sh / s).
                            if (!string.IsNullOrEmpty(phonemeOnlyText)) {
                                var barRect = new Rect(xLeft, barY, barWidth, barHeight);
                                using (context.PushClip(barRect)) {
                                    var phonemeLayout = TextLayoutCache.Get(phonemeOnlyText, brush, fontSize, bold);
                                    TextLayout? blendLayout = null;
                                    if (PhonemeUIRender.HasActiveBlend(phoneme)) {
                                        string blendOnly = PhonemeUIRender.DisplayPhonemeOnly(
                                            phoneme.blendPhoneme, langCode);
                                        if (!string.IsNullOrEmpty(blendOnly)) {
                                            blendLayout = TextLayoutCache.Get(blendOnly, brush, fontSize, false);
                                        }
                                    }
                                    const double lineGap = 0;
                                    double totalHeight = phonemeLayout.Height
                                        + (blendLayout != null ? lineGap + blendLayout.Height : 0);
                                    double phonemeY = barY + (barHeight - totalHeight) / 2;
                                    using (context.PushTransform(Matrix.CreateTranslation(xLeft + 2, phonemeY))) {
                                        phonemeLayout.Draw(context, new Point());
                                    }
                                    if (blendLayout != null) {
                                        double blendY = phonemeY + phonemeLayout.Height + lineGap;
                                        using (context.PushTransform(Matrix.CreateTranslation(xLeft + 2, blendY))) {
                                            blendLayout.Draw(context, new Point());
                                        }
                                    }
                                }
                            }
                        } else {
                            (double textX, double textY, Size size, TextLayout textLayout)
                                = PhonemeUIRender.AliasPosition(viewModel, phoneme, langCode, ref lastTextEndX, ref raiseText);
                            using (var state = context.PushTransform(Matrix.CreateTranslation(textX + 2, textY))) {
                                var pen = mouseoverPhoneme == phoneme ? ThemeManager.AccentPen1Thickness2
                                    : phoneme.Error ? ErrorPen
                                    : ThemeManager.NeutralAccentPenSemi;
                                context.DrawRectangle(ThemeManager.BackgroundBrush, pen, new Rect(new Point(-2, 1.5), size), 6, 6);
                                textLayout.Draw(context, new Point());
                            }
                        }
                    }
                }
            }

            if (diffSingerMode && usePhonemeBars) {
                RenderMergeGaps(context, viewModel, part, leftTick, rightTick, barY, barHeight);
            }
        }

        void RenderMergeGaps(
                DrawingContext context, NotesViewModel viewModel, UVoicePart part,
                double leftTick, double rightTick, double barY, double barHeight) {
            foreach (var gap in MergeGapUtil.Enumerate(part)) {
                if (gap.EndTick < leftTick || gap.StartTick > rightTick) {
                    continue;
                }
                double xLeft = viewModel.TickToneToPoint(gap.StartTick, 0).X;
                double xRight = viewModel.TickToneToPoint(gap.EndTick, 0).X;
                double width = Math.Max(2, xRight - xLeft);
                var rect = new Rect(xLeft, barY, width, barHeight);
                // Same bar as a normal phoneme, fill at half opacity.
                using (context.PushOpacity(0.5)) {
                    context.DrawRectangle(ThemeManager.PhonemeEmptyBrush, null, rect);
                }
                context.DrawLine(ThemeManager.NoteBorderPen, new Point(xLeft, barY), new Point(xLeft, barY + barHeight));
                if (viewModel.TickWidth > ViewConstants.PianoRollTickWidthShowDetails) {
                    string label = gap.Phoneme;
                    var brush = ThemeManager.ForegroundBrush!;
                    var layout = TextLayoutCache.Get(label, brush, 14, false);
                    var clip = new Rect(xLeft, barY, width, barHeight);
                    using (context.PushClip(clip)) {
                        double textY = barY + (barHeight - layout.Height) / 2;
                        using (context.PushTransform(Matrix.CreateTranslation(xLeft + 2, textY))) {
                            layout.Draw(context, new Point());
                        }
                    }
                }
            }
        }

        static HashSet<UPhoneme> BuildPhraseEndPhonemes(UVoicePart part, bool usePhonemeBars) {
            var phraseEndPhonemes = new HashSet<UPhoneme>();
            if (!usePhonemeBars || part.renderPhrases == null) {
                return phraseEndPhonemes;
            }
            var phonemes = part.phonemes;
            foreach (var phrase in part.renderPhrases) {
                int phraseStart = phrase.position - part.position;
                int phraseEnd = phraseStart + phrase.duration;
                UPhoneme? last = null;
                for (int i = 0; i < phonemes.Count; i++) {
                    var ph = phonemes[i];
                    if (ph.Parent.OverlapError) {
                        continue;
                    }
                    int noteStart = ph.Parent.position;
                    int noteEnd = ph.Parent.End;
                    if (noteEnd <= phraseStart) {
                        continue;
                    }
                    if (noteStart >= phraseEnd) {
                        break;
                    }
                    last = ph;
                }
                if (last != null) {
                    phraseEndPhonemes.Add(last);
                }
            }
            if (phraseEndPhonemes.Count == 0 && phonemes.Count > 0) {
                phraseEndPhonemes.Add(phonemes[phonemes.Count - 1]);
            }
            return phraseEndPhonemes;
        }
    }

    /// <summary>Shared viewport helpers for phoneme render and hit-test.</summary>
    static class PhonemeViewport {
        /// <summary>Half-width of the DiffSinger timing-stick grab corridor (px each side).</summary>
        public const double StickGrabHalfWidth = 5;
        /// <summary>
        /// Alias of the previous phoneme stops this many px before the next stick center,
        /// so exactly 1px left of the stick line can show the resize cursor / be grabbed
        /// without opening a wide steal zone between close neighbors.
        /// </summary>
        public const double StickCenterLeftCursorPx = 1;

        /// <summary>
        /// Binary search: first phoneme whose End is not entirely left of <paramref name="leftTick"/>.
        /// Backs up a few entries for preutter that can extend left of position.
        /// </summary>
        public static int FirstIndexPossiblyVisible(IReadOnlyList<UPhoneme> phonemes, double leftTick) {
            int count = phonemes.Count;
            if (count == 0) {
                return 0;
            }
            int lo = 0;
            int hi = count;
            while (lo < hi) {
                int mid = (lo + hi) >> 1;
                if (phonemes[mid].End < leftTick) {
                    lo = mid + 1;
                } else {
                    hi = mid;
                }
            }
            return Math.Max(0, lo - 8);
        }
    }
}
