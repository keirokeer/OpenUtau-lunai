using System;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using OpenUtau.App;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using ReactiveUI;
using Avalonia.Threading;

namespace OpenUtau.App.Controls {
    class TrackBackground : TemplatedControl {
        public static readonly DirectProperty<TrackBackground, double> TrackHeightProperty =
            AvaloniaProperty.RegisterDirect<TrackBackground, double>(
                nameof(TrackHeight),
                o => o.TrackHeight,
                (o, v) => o.TrackHeight = v);
        public static readonly DirectProperty<TrackBackground, double> TrackOffsetProperty =
            AvaloniaProperty.RegisterDirect<TrackBackground, double>(
                nameof(TrackOffset),
                o => o.TrackOffset,
                (o, v) => o.TrackOffset = v);
        public static readonly DirectProperty<TrackBackground, bool> IsPianoRollProperty =
            AvaloniaProperty.RegisterDirect<TrackBackground, bool>(
                nameof(IsPianoRoll),
                o => o.IsPianoRoll,
                (o, v) => o.IsPianoRoll = v);
        public static readonly DirectProperty<TrackBackground, bool> IsKeyboardProperty =
            AvaloniaProperty.RegisterDirect<TrackBackground, bool>(
                nameof(IsKeyboard),
                o => o.IsKeyboard,
                (o, v) => o.IsKeyboard = v);
        public static readonly DirectProperty<TrackBackground, int> KeyProperty =
            AvaloniaProperty.RegisterDirect<TrackBackground, int>(
                nameof(Key),
                o => o.Key,
                (o, v) => o.Key = v);
        public static readonly DirectProperty<TrackBackground, bool> KeyIsMajorProperty =
            AvaloniaProperty.RegisterDirect<TrackBackground, bool>(
                nameof(KeyIsMajor),
                o => o.KeyIsMajor,
                (o, v) => o.KeyIsMajor = v);
        public static readonly DirectProperty<TrackBackground, bool> ShowKeyScaleProperty =
            AvaloniaProperty.RegisterDirect<TrackBackground, bool>(
                nameof(ShowKeyScale),
                o => o.ShowKeyScale,
                (o, v) => o.ShowKeyScale = v);
        public static readonly DirectProperty<TrackBackground, int> PianoRollHighlightTrackNoProperty =
            AvaloniaProperty.RegisterDirect<TrackBackground, int>(
                nameof(PianoRollHighlightTrackNo),
                o => o.PianoRollHighlightTrackNo,
                (o, v) => o.PianoRollHighlightTrackNo = v);

        public double TrackHeight {
            get => _trackHeight;
            private set => SetAndRaise(TrackHeightProperty, ref _trackHeight, value);
        }
        public double TrackOffset {
            get => _trackOffset;
            private set => SetAndRaise(TrackOffsetProperty, ref _trackOffset, value);
        }
        public bool IsPianoRoll {
            get => _isPianoRoll;
            set => SetAndRaise(IsPianoRollProperty, ref _isPianoRoll, value);
        }
        public bool IsKeyboard {
            get => _isKeyboard;
            set => SetAndRaise(IsKeyboardProperty, ref _isKeyboard, value);
        }
        public int Key {
            get => _key;
            set => SetAndRaise(KeyProperty, ref _key, value);
        }
        public bool KeyIsMajor {
            get => _keyIsMajor;
            set => SetAndRaise(KeyIsMajorProperty, ref _keyIsMajor, value);
        }
        public bool ShowKeyScale {
            get => _showKeyScale;
            set => SetAndRaise(ShowKeyScaleProperty, ref _showKeyScale, value);
        }
        public int PianoRollHighlightTrackNo {
            get => _pianoRollHighlightTrackNo;
            set => SetAndRaise(PianoRollHighlightTrackNoProperty, ref _pianoRollHighlightTrackNo, value);
        }

        private double _trackHeight;
        private double _trackOffset;
        private bool _isPianoRoll;
        private bool _isKeyboard;
        private int _key;
        private bool _keyIsMajor = true;
        private bool _showKeyScale;
        private int _pianoRollHighlightTrackNo = -1;
        const double KeyScaleLineOpacity = 0.5;
        const double KeyScaleFadeMs = 200;
        double _keyScaleOpacity;
        double _keyScaleOpacityFrom;
        double _keyScaleOpacityTarget;
        long _keyScaleFadeStart;
        bool _keyScaleFading;
        /// <summary>True after visual-tree attach; only then do ShowKeyScale toggles fade.</summary>
        bool _keyScaleFadeReady;
        IBrush? cachedWhiteTintBrush;
        Color cachedWhiteBase;
        Color cachedWhiteCard;
        IBrush? cachedBlackTintBrush;
        Color cachedBlackBase;
        Color cachedBlackAlt;
        Color cachedBlackTrack;

        public TrackBackground() {
            MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => {
                    ClearTintBrushCache();
                    RequestInvalidateVisual();
                });
            MessageBus.Current.Listen<PianorollRefreshEvent>()
                .Subscribe(_ => {
                    ClearTintBrushCache();
                    RequestInvalidateVisual();
                });
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            // Snap to the bound value once; user toggles after this always fade.
            _keyScaleOpacity = _showKeyScale ? KeyScaleLineOpacity : 0;
            _keyScaleOpacityTarget = _keyScaleOpacity;
            _keyScaleFading = false;
            _keyScaleFadeReady = true;
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            _keyScaleFadeReady = false;
            _keyScaleFading = false;
            base.OnDetachedFromVisualTree(e);
        }

        void ClearTintBrushCache() {
            cachedWhiteTintBrush = null;
            cachedBlackTintBrush = null;
        }

        void RequestInvalidateVisual() {
            if (Dispatcher.UIThread.CheckAccess()) {
                CoalescedInvalidate.Request(this);
            } else {
                Dispatcher.UIThread.Post(() => CoalescedInvalidate.Request(this));
            }
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == ForegroundProperty ||
                change.Property == BackgroundProperty ||
                change.Property == PianoRollHighlightTrackNoProperty) {
                ClearTintBrushCache();
            }
            if (change.Property == ShowKeyScaleProperty) {
                StartKeyScaleFade(_showKeyScale ? KeyScaleLineOpacity : 0);
            }
            if (change.Property == TrackHeightProperty ||
                change.Property == TrackOffsetProperty ||
                change.Property == ForegroundProperty ||
                change.Property == BackgroundProperty ||
                change.Property == KeyProperty ||
                change.Property == KeyIsMajorProperty ||
                change.Property == ShowKeyScaleProperty ||
                change.Property == PianoRollHighlightTrackNoProperty) {
                CoalescedInvalidate.Request(this);
            }
        }

        void StartKeyScaleFade(double target) {
            _keyScaleOpacityTarget = target;
            // Before attach (initial binding): keep opacity in sync without animating.
            if (!_keyScaleFadeReady) {
                _keyScaleOpacity = target;
                _keyScaleFading = false;
                return;
            }
            if (Preferences.Default.ReduceAnimations || !IsPianoRoll) {
                _keyScaleOpacity = target;
                _keyScaleFading = false;
                CoalescedInvalidate.Request(this);
                return;
            }
            if (Math.Abs(_keyScaleOpacity - target) < 0.001) {
                _keyScaleOpacity = target;
                _keyScaleFading = false;
                return;
            }
            _keyScaleOpacityFrom = _keyScaleOpacity;
            _keyScaleFadeStart = Stopwatch.GetTimestamp();
            if (!_keyScaleFading) {
                _keyScaleFading = true;
                var topLevel = TopLevel.GetTopLevel(this);
                if (topLevel == null) {
                    _keyScaleOpacity = target;
                    _keyScaleFading = false;
                    CoalescedInvalidate.Request(this);
                    return;
                }
                topLevel.RequestAnimationFrame(OnKeyScaleFadeFrame);
            }
        }

        void OnKeyScaleFadeFrame(TimeSpan _) {
            if (!_keyScaleFading) {
                return;
            }
            double elapsedMs = (Stopwatch.GetTimestamp() - _keyScaleFadeStart) * 1000.0 / Stopwatch.Frequency;
            double t = Math.Clamp(elapsedMs / KeyScaleFadeMs, 0, 1);
            // Smoothstep ease
            t = t * t * (3 - 2 * t);
            _keyScaleOpacity = _keyScaleOpacityFrom + (_keyScaleOpacityTarget - _keyScaleOpacityFrom) * t;
            CoalescedInvalidate.Request(this);
            if (t < 1) {
                TopLevel.GetTopLevel(this)?.RequestAnimationFrame(OnKeyScaleFadeFrame);
            } else {
                _keyScaleOpacity = _keyScaleOpacityTarget;
                _keyScaleFading = false;
            }
        }

        int mod(int a, int b){
            return (a % b + b) % b;
        }

        public override void Render(DrawingContext context) {
            if (TrackHeight == 0) {
                return;
            }
            int track = (int)TrackOffset;
            double top = TrackHeight * (track - TrackOffset);
            string[] degreeNames;
            switch(Preferences.Default.DegreeStyle){
                case 1:
                    degreeNames = MusicMath.Solfeges;
                    break;
                case 2:
                    degreeNames = MusicMath.NumberedNotations;
                    break;
                default:
                    degreeNames = Enumerable.Repeat("", 12).ToArray();
                    break;
            }
            while (top < Bounds.Height) {
                bool isAltTrack = IsAltTrack(track) ^ (ThemeManager.IsDarkMode && !IsKeyboard);
                bool isCenterKey = IsKeyboard && IsCenterKey(track);
                int tone = ViewConstants.MaxTone - 1 - track;
                var musicalKey = new MusicalKey(Key, KeyIsMajor);
                bool isScaleTone = IsPianoRoll && !IsKeyboard && _keyScaleOpacity > 0.01 && tone >= 0
                    && KeySignatureHelper.IsInScale(tone, musicalKey);
                var pianoRollBase = Background ?? ThemeManager.BackgroundBrush;
                IBrush brush;
                if (isCenterKey) {
                    brush = ThemeManager.CenterKeyBrush;
                } else if (IsKeyboard) {
                    brush = isAltTrack ? ThemeManager.BlackKeyBrush : ThemeManager.WhiteKeyBrush;
                } else if (!IsPianoRoll) {
                    brush = isAltTrack
                        ? Foreground ?? ThemeManager.TrackBackgroundAltBrush
                        : pianoRollBase;
                } else if (isAltTrack) {
                    var altBrush = Foreground ?? ThemeManager.TrackBackgroundAltBrush;
                    brush = GetPianoRollBlackKeyTintedBrush(pianoRollBase, altBrush);
                } else {
                    brush = GetPianoRollWhiteKeyTintedBrush(pianoRollBase);
                }
                var rowRect = new Rect(0, (int)top, Bounds.Width, TrackHeight);
                context.DrawRectangle(
                    brush,
                    null,
                    rowRect);
                if (isScaleTone) {
                    double centerY = top + TrackHeight / 2;
                    var lineStart = new Point(0, centerY);
                    var lineEnd = new Point(Bounds.Width, centerY);
                    using (context.PushOpacity(_keyScaleOpacity)) {
                        context.DrawLine(ThemeManager.NoteBorderPenPressed, lineStart, lineEnd);
                    }
                }
                if (IsKeyboard && TrackHeight >= 12) {
                    brush = isCenterKey ? ThemeManager.CenterKeyNameBrush
                        : isAltTrack ? ThemeManager.BlackKeyNameBrush
                            : ThemeManager.WhiteKeyNameBrush;
                    string toneName = MusicMath.GetToneName(tone);
                    var toneTextLayout = TextLayoutCache.Get(toneName, brush, 12);
                    var toneTextPosition = new Point(Bounds.Width - 4 - (int)toneTextLayout.Width, (int)(top + (TrackHeight - toneTextLayout.Height) / 2));
                    using (var state = context.PushTransform(Matrix.CreateTranslation(toneTextPosition))) {
                        toneTextLayout.Draw(context, new Point());
                    }
                    //scale degree display
                    int degree = mod(tone - Key, 12);
                    string degreeName = degreeNames[degree];
                    var degreeTextLayout = TextLayoutCache.Get(degreeName, brush, 12);
                    var degreeTextPosition = new Point(4, (int)(top + (TrackHeight - degreeTextLayout.Height) / 2));
                    using (var state = context.PushTransform(Matrix.CreateTranslation(degreeTextPosition))) {
                        degreeTextLayout.Draw(context, new Point());
                    }
                }
                track++;
                top += TrackHeight;
            }
        }

        IBrush GetPianoRollWhiteKeyTintedBrush(IBrush backgroundBrush) {
            if (!IsPianoRoll
                || !Preferences.Default.UseTrackColor
                || !Preferences.Default.TintPianoRollBackgroundWithTrackColor) {
                return backgroundBrush;
            }
            if (backgroundBrush is not SolidColorBrush backgroundColorBrush
                || ThemeManager.WorkspaceCardBrush is not SolidColorBrush cardBrush) {
                return backgroundBrush;
            }
            if (cachedWhiteTintBrush != null
                && cachedWhiteBase == backgroundColorBrush.Color
                && cachedWhiteCard == cardBrush.Color) {
                return cachedWhiteTintBrush;
            }
            cachedWhiteBase = backgroundColorBrush.Color;
            cachedWhiteCard = cardBrush.Color;
            cachedWhiteTintBrush = new SolidColorBrush(
                BlendColors(backgroundColorBrush.Color, cardBrush.Color, 0.08));
            return cachedWhiteTintBrush;
        }

        IBrush GetPianoRollBlackKeyTintedBrush(IBrush backgroundBrush, IBrush altBrush) {
            if (!IsPianoRoll
                || !Preferences.Default.UseTrackColor
                || !Preferences.Default.TintPianoRollBackgroundWithTrackColor) {
                return altBrush;
            }
            if (backgroundBrush is not SolidColorBrush backgroundColorBrush
                || altBrush is not SolidColorBrush altColorBrush
                || ThemeManager.NoteBrush is not SolidColorBrush trackBrush) {
                return altBrush;
            }
            if (cachedBlackTintBrush != null
                && cachedBlackBase == backgroundColorBrush.Color
                && cachedBlackAlt == altColorBrush.Color
                && cachedBlackTrack == trackBrush.Color) {
                return cachedBlackTintBrush;
            }
            cachedBlackBase = backgroundColorBrush.Color;
            cachedBlackAlt = altColorBrush.Color;
            cachedBlackTrack = trackBrush.Color;
            cachedBlackTintBrush = new SolidColorBrush(BlendColors(
                backgroundColorBrush.Color, altColorBrush.Color, trackBrush.Color,
                0.75, 0.18, 0.07));
            return cachedBlackTintBrush;
        }

        static Color BlendColors(Color baseColor, Color trackColor, double trackWeight) {
            double baseWeight = 1.0 - trackWeight;
            return Color.FromArgb(
                255,
                (byte)Math.Clamp((int)Math.Round(baseColor.R * baseWeight + trackColor.R * trackWeight), 0, 255),
                (byte)Math.Clamp((int)Math.Round(baseColor.G * baseWeight + trackColor.G * trackWeight), 0, 255),
                (byte)Math.Clamp((int)Math.Round(baseColor.B * baseWeight + trackColor.B * trackWeight), 0, 255));
        }

        static Color BlendColors(Color backgroundColor, Color altColor, Color trackColor,
            double backgroundWeight, double altWeight, double trackWeight) {
            return Color.FromArgb(
                255,
                (byte)Math.Clamp((int)Math.Round(
                    backgroundColor.R * backgroundWeight + altColor.R * altWeight + trackColor.R * trackWeight), 0, 255),
                (byte)Math.Clamp((int)Math.Round(
                    backgroundColor.G * backgroundWeight + altColor.G * altWeight + trackColor.G * trackWeight), 0, 255),
                (byte)Math.Clamp((int)Math.Round(
                    backgroundColor.B * backgroundWeight + altColor.B * altWeight + trackColor.B * trackWeight), 0, 255));
        }

        private bool IsAltTrack(int track) {
            if (!IsPianoRoll) {
                return track % 2 == 1;
            }
            int tone = ViewConstants.MaxTone - 1 - track;
            if (tone < 0) {
                return false;
            }
            return MusicMath.IsBlackKey(tone);
        }

        private bool IsCenterKey(int track) {
            int tone = ViewConstants.MaxTone - 1 - track;
            return MusicMath.IsCenterKey(tone);
        }
    }
}
