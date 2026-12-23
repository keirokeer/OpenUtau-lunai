using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using OpenUtau.App;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.Controls {
    class TickBackground : TemplatedControl {
        private static readonly IDashStyle DashStyle = new ImmutableDashStyle(new double[] { 2, 4 }, 0);

        public static readonly DirectProperty<TickBackground, int> ResolutionProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, int>(
                nameof(Resolution),
                o => o.Resolution,
                (o, v) => o.Resolution = v);
        public static readonly DirectProperty<TickBackground, double> TickWidthProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, double>(
                nameof(TickWidth),
                o => o.TickWidth,
                (o, v) => o.TickWidth = v);
        public static readonly DirectProperty<TickBackground, double> TickOffsetProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, double>(
                nameof(TickOffset),
                o => o.TickOffset,
                (o, v) => o.TickOffset = v);
        public static readonly DirectProperty<TickBackground, int> TickOriginProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, int>(
                nameof(TickOrigin),
                o => o.TickOrigin,
                (o, v) => o.TickOrigin = v);
        public static readonly DirectProperty<TickBackground, int> SnapDivProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, int>(
                nameof(SnapDiv),
                o => o.SnapDiv,
                (o, v) => o.SnapDiv = v);
        public static readonly DirectProperty<TickBackground, ObservableCollection<int>?> SnapTicksProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, ObservableCollection<int>?>(
                nameof(SnapTicks),
                o => o.SnapTicks,
                (o, v) => o.SnapTicks = v);
        public static readonly DirectProperty<TickBackground, bool> ShowBarProperty =
            AvaloniaProperty.RegisterDirect<TickBackground, bool>(
                nameof(ShowBar),
                o => o.ShowBar,
                (o, v) => o.ShowBar = v);
        public int Resolution {
            get => _resolution;
            private set => SetAndRaise(ResolutionProperty, ref _resolution, value);
        }
        // Tick width in pixel.
        public double TickWidth {
            get => _tickWidth;
            private set => SetAndRaise(TickWidthProperty, ref _tickWidth, value);
        }
        public double TickOffset {
            get => _tickOffset;
            private set => SetAndRaise(TickOffsetProperty, ref _tickOffset, value);
        }
        public int TickOrigin {
            get => _tickOrigin;
            private set => SetAndRaise(TickOriginProperty, ref _tickOrigin, value);
        }
        public int SnapDiv {
            get => _snapDiv;
            set => SetAndRaise(SnapDivProperty, ref _snapDiv, value);
        }
        public ObservableCollection<int>? SnapTicks {
            get => _snapTicks;
            set => SetAndRaise(SnapTicksProperty, ref _snapTicks, value);
        }
        public bool ShowBar {
            get => _showBar;
            set => SetAndRaise(ShowBarProperty, ref _showBar, value);
        }
        private int _resolution = 480;
        private double _tickWidth;
        private double _tickOffset;
        private int _tickOrigin;
        private int _snapDiv;
        private ObservableCollection<int>? _snapTicks;
        private bool _showBar = true;
        private readonly List<int> _snapScratch = new();

        private Pen penBar = null!;
        private Pen penBeatUnit = null!;
        private Pen penDanshed = null!;

        public TickBackground() {
            RebuildPens();
            MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => {
                    RebuildPens();
                    CoalescedInvalidate.Request(this);
                });
            MessageBus.Current.Listen<TickGridLinesStyleChangedEvent>()
                .Subscribe(_ => {
                    RebuildPens();
                    CoalescedInvalidate.Request(this);
                });
            MessageBus.Current.Listen<TimeAxisChangedEvent>()
                .Subscribe(_ => CoalescedInvalidate.Request(this));
        }

        void RebuildPens() {
            penBar = new Pen(Foreground, 1);
            var tickLow = Background ?? Brushes.Transparent;
            penBeatUnit = new Pen(tickLow, 1);
            bool solidSubLines = Preferences.Default.SolidTickGridLines;
            IBrush dashedTickBrush = tickLow;
            if (solidSubLines) {
                dashedTickBrush = HalveEffectiveOpacity(tickLow);
            }
            penDanshed = new Pen(dashedTickBrush, 1);
            if (!solidSubLines) {
                penDanshed.DashStyle = DashStyle;
            }
        }

        /// <summary>
        /// Solid grid reads heavier than dashed; halve effective alpha vs the same brush.
        /// </summary>
        static IBrush HalveEffectiveOpacity(IBrush brush) {
            if (brush is not SolidColorBrush scb) {
                return brush;
            }
            var c = scb.Color;
            double effective = (c.A / 255.0) * scb.Opacity * 0.5;
            byte newA = (byte)Math.Clamp((int)Math.Round(effective * 255.0), 0, 255);
            return new SolidColorBrush(Color.FromArgb(newA, c.R, c.G, c.B));
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == ForegroundProperty ||
                change.Property == BackgroundProperty) {
                RebuildPens();
            }
            if (change.Property == ResolutionProperty ||
                change.Property == TickOriginProperty ||
                change.Property == TickWidthProperty ||
                change.Property == TickOffsetProperty ||
                change.Property == SnapDivProperty ||
                change.Property == ShowBarProperty) {
                CoalescedInvalidate.Request(this);
            }
        }

        private int tempoPreviewTick = -1;
        private double tempoPreviewBpm;
        private bool showTempoPreviewLabel;

        public void SetTempoPreview(int tick, double bpm = 0, bool showLabel = true) {
            tempoPreviewTick = tick;
            tempoPreviewBpm = bpm;
            showTempoPreviewLabel = showLabel;
            CoalescedInvalidate.Request(this);
        }

        public double GetTempoLabelX(int tick) {
            return Math.Round((tick - TickOffset - TickOrigin) * TickWidth) + 3.5;
        }

        public bool HitTempoLabel(UTempo tempo, Point point) {
            var layout = TextLayoutCache.Get(tempo.bpm.ToString("0.00"), ThemeManager.BarNumberBrush, 10);
            return new Rect(GetTempoLabelX(tempo.position), 0, layout.Width, layout.Height).Contains(point);
        }

        public override void Render(DrawingContext context) {
            if (TickWidth <= 0) {
                return;
            }
            bool showBar = ShowBar;
            double subLineY = showBar ? 24 : 0;
            var project = Core.DocManager.Inst.Project;
            int snapUnit = project.resolution * 4 / SnapDiv;
            while (snapUnit * TickWidth < ViewConstants.MinTicklineWidth) {
                snapUnit *= 2; // Avoid drawing too dense.
            }
            double minLineTick = ViewConstants.MinTicklineWidth / TickWidth;
            double pixelOffset = (TickOffset + TickOrigin) * TickWidth;
            double leftTick = TickOffset + TickOrigin;
            double rightTick = TickOffset + TickOrigin + Bounds.Width / TickWidth;

            // From the bar at the left of the view: the piano roll can show the track before the open part.
            project.timeAxis.TickPosToBarBeat(Math.Max(0, (int)Math.Floor(leftTick)), out int bar, out int beat, out int remainingTicks);
            int barTick = project.timeAxis.BarBeatToTickPos(bar, 0);
            _snapScratch.Clear();
            while (barTick <= rightTick) {
                _snapScratch.Add(barTick);
                double x = Math.Round(barTick * TickWidth - pixelOffset) + 0.5;
                double y = -0.5;
                if (showBar) {
                    var textLayout = TextLayoutCache.Get((bar + 1).ToString(), ThemeManager.BarNumberBrush, 10);
                    using (var state = context.PushTransform(Matrix.CreateTranslation(x + 3, 10))) {
                        textLayout.Draw(context, new Point());
                    }
                }
                context.DrawLine(penBar, new Point(x, y), new Point(x, Bounds.Height + 0.5f));
                // Lines between bars.
                var timeSig = project.timeAxis.TimeSignatureAtBar(bar);
                int nextBarTick = project.timeAxis.BarBeatToTickPos(bar + 1, 0);
                int ticksPerBeat = project.resolution * 4 * timeSig.beatPerBar / timeSig.beatUnit;
                int ticksPerLine = snapUnit;
                if (ticksPerBeat < snapUnit) {
                    ticksPerLine = ticksPerBeat;
                } else if (ticksPerBeat % snapUnit != 0) {
                    if (ticksPerBeat > minLineTick) {
                        ticksPerLine = ticksPerBeat;
                    } else {
                        ticksPerLine = nextBarTick - barTick;
                    }
                }
                if (nextBarTick > leftTick) {
                    for (int tick = barTick + ticksPerLine; tick < nextBarTick; tick += ticksPerLine) {
                        _snapScratch.Add(tick);
                        project.timeAxis.TickPosToBarBeat(tick, out int snapBar, out int snapBeat, out int snapRemainingTicks);
                        var pen = snapRemainingTicks != 0 ? penDanshed : penBeatUnit;
                        x = Math.Round(tick * TickWidth - pixelOffset) + 0.5;
                        context.DrawLine(pen, new Point(x, subLineY), new Point(x, Bounds.Height + 0.5f));
                    }
                }
                barTick = nextBarTick;
                bar++;
            }
            _snapScratch.Add(barTick);
            ReplaceSnapTicks(_snapScratch);

            if (showBar) {
                foreach (var tempo in project.tempos) {
                    double labelX = GetTempoLabelX(tempo.position);
                    double x = labelX - 3;
                    context.DrawLine(penDanshed, new Point(x, 0), new Point(x, 24));
                    if (tempo.position == tempoPreviewTick && !showTempoPreviewLabel) {
                        continue;
                    }
                    double bpm = tempo.position == tempoPreviewTick ? tempoPreviewBpm : tempo.bpm;
                    var textLayout = TextLayoutCache.Get(bpm.ToString("0.00"), ThemeManager.BarNumberBrush, 10);
                    using (var state = context.PushTransform(Matrix.CreateTranslation(labelX, 0))) {
                        textLayout.Draw(context, new Point());
                    }
                }

                foreach (var timeSig in project.timeSignatures) {
                    int tick = project.timeAxis.BarBeatToTickPos(timeSig.barPosition, 0);
                    var barTextLayout = TextLayoutCache.Get((timeSig.barPosition + 1).ToString(), ThemeManager.BarNumberBrush, 10);
                    double x = Math.Round(tick * TickWidth - pixelOffset) + 0.5 + barTextLayout.Width + 4;
                    var textLayout = TextLayoutCache.Get($"{timeSig.beatPerBar}/{timeSig.beatUnit}", ThemeManager.BarNumberBrush, 10);
                    using (var state = context.PushTransform(Matrix.CreateTranslation(x + 3, 10))) {
                        textLayout.Draw(context, new Point());
                    }
                }
            }
        }

        /// <summary>
        /// Avoid ObservableCollection Clear/Add spam on every paint when the grid
        /// did not change — subscribers (snap) otherwise churn on scroll.
        /// </summary>
        void ReplaceSnapTicks(List<int> source) {
            var target = SnapTicks;
            if (target == null) {
                return;
            }
            if (target.Count == source.Count) {
                bool same = true;
                for (int i = 0; i < source.Count; i++) {
                    if (target[i] != source[i]) {
                        same = false;
                        break;
                    }
                }
                if (same) {
                    return;
                }
            }
            target.Clear();
            for (int i = 0; i < source.Count; i++) {
                target.Add(source[i]);
            }
        }
    }
}
