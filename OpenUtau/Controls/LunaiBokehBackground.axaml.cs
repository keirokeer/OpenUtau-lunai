using System;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using OpenUtau.Colors;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.Controls {
    public partial class LunaiBokehBackground : UserControl {
        private readonly CompositeDisposable disposable = new();
        private readonly DispatcherTimer bokehTimer = new() {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        private double bokehTime;
        private bool lightBokeh;

        public LunaiBokehBackground() {
            InitializeComponent();
            ApplyThemeVisuals();
            disposable.Add(MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => ApplyThemeVisuals()));
            StartBokeh();
            DetachedFromVisualTree += (_, _) => {
                bokehTimer.Stop();
                disposable.Dispose();
            };
        }

        private void ApplyThemeVisuals() {
            lightBokeh = !ResolveDarkMode();
        }

        private static bool ResolveDarkMode() {
            if (ThemeManager.IsDarkMode) {
                return true;
            }
            string themeName = Preferences.Default.ThemeName;
            if (string.Equals(themeName, BuiltInThemeLoader.DarkThemeName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(themeName, BuiltInThemeLoader.OriginalDarkThemeName, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
            if (string.Equals(themeName, BuiltInThemeLoader.LightThemeName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(themeName, BuiltInThemeLoader.OriginalLightThemeName, StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            if (BuiltInThemeLoader.TryCreateThemeByName(themeName, out var builtIn)) {
                return builtIn.IsDarkMode;
            }
            if (Application.Current?.RequestedThemeVariant == ThemeVariant.Dark) {
                return true;
            }
            if (Application.Current?.RequestedThemeVariant == ThemeVariant.Light) {
                return false;
            }
            return ThemeManager.IsDarkMode;
        }

        private void StartBokeh() {
            bokehTimer.Tick += (_, _) => {
                bokehTime += 0.033;
                double t = bokehTime;
                double w = Math.Max(Bounds.Width, 400);
                double h = Math.Max(Bounds.Height, 200);
                double sx = w / 400.0;
                double sy = h / 200.0;

                double o1 = lightBokeh ? 0.28 : 0.14;
                double o2 = lightBokeh ? 0.22 : 0.10;
                double o3 = lightBokeh ? 0.20 : 0.09;
                double o4 = lightBokeh ? 0.16 : 0.07;
                double pulse = lightBokeh ? 0.10 : 0.06;

                Bokeh1.Width = 380 * sx;
                Bokeh1.Height = 380 * sx;
                Canvas.SetLeft(Bokeh1, (-120 + Math.Sin(t * 0.35) * 55) * sx);
                Canvas.SetTop(Bokeh1, (-90 + Math.Cos(t * 0.28) * 28) * sy);
                Bokeh1.Opacity = o1 + pulse * (0.5 + 0.5 * Math.Sin(t * 0.45));

                Bokeh2.Width = 300 * sx;
                Bokeh2.Height = 300 * sx;
                Canvas.SetLeft(Bokeh2, (180 + Math.Cos(t * 0.30) * 45) * sx);
                Canvas.SetTop(Bokeh2, (-100 + Math.Sin(t * 0.40) * 35) * sy);
                Bokeh2.Opacity = o2 + pulse * (0.5 + 0.5 * Math.Cos(t * 0.38));

                Bokeh3.Width = 340 * sx;
                Bokeh3.Height = 340 * sx;
                Canvas.SetLeft(Bokeh3, (80 + Math.Sin(t * 0.25 + 1.2) * 60) * sx);
                Canvas.SetTop(Bokeh3, (20 + Math.Cos(t * 0.33 + 0.6) * 30) * sy);
                Bokeh3.Opacity = o3 + pulse * (0.5 + 0.5 * Math.Sin(t * 0.50 + 0.8));

                Bokeh4.Width = 220 * sx;
                Bokeh4.Height = 220 * sx;
                Canvas.SetLeft(Bokeh4, (-20 + Math.Cos(t * 0.42 + 2.0) * 50) * sx);
                Canvas.SetTop(Bokeh4, (70 + Math.Sin(t * 0.36 + 1.5) * 25) * sy);
                Bokeh4.Opacity = o4 + pulse * (0.5 + 0.5 * Math.Cos(t * 0.55 + 1.1));
            };
            bokehTimer.Start();
            disposable.Add(Disposable.Create(() => bokehTimer.Stop()));
        }
    }
}
