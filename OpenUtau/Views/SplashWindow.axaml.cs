using System;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using OpenUtau.App;
using OpenUtau.Classic;
using OpenUtau.Colors;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using ReactiveUI;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class SplashWindow : Window, IDisposable {
        public SplashWindow() {
            InitializeComponent();
            VersionText.Text = $"v{Assembly.GetEntryAssembly()?.GetName().Version}";
            SetStatusKey("progress.splash.starting");
            this.Cursor = new Cursor(StandardCursorType.AppStarting);
            ApplyThemeVisuals();
            // Theme finishes loading async after splash is created; refresh logo when ready.
            disposable.Add(MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => ApplyThemeVisuals()));
            StartBokeh();
            Closed += (_, _) => {
                bokehTimer.Stop();
                disposable.Dispose();
            };
            // Screens are not populated yet when Opened fires on X11 and
            // Wayland, so retry on activation changes until they are. This
            // fires several times per launch (GetObservable also pushes the
            // current value on subscribe), so Start() is guarded to run once.
            disposable.Add(this.GetObservable(Window.IsActiveProperty)
                .Subscribe(_ => SplashWindow_Opened()));
        }

        private readonly CompositeDisposable disposable = new();
        private readonly DispatcherTimer bokehTimer = new() {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        private double bokehTime;
        private bool started;
        private bool lightBokeh;

        public void Dispose() {
            bokehTimer.Stop();
            disposable.Dispose();
        }

        private void ApplyThemeVisuals() {
            bool dark = ResolveSplashDarkMode();
            SplashLogoDark.IsVisible = dark;
            SplashLogoLight.IsVisible = !dark;
            lightBokeh = !dark;
        }

        /// <summary>
        /// ThemeManager.IsDarkMode is still false while InitializeTheme awaits package load,
        /// so prefer the saved theme preference / RequestedThemeVariant until LoadTheme runs.
        /// </summary>
        private static bool ResolveSplashDarkMode() {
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
                // Light theme needs stronger orbs so purple reads on a pale canvas.
                double o1 = lightBokeh ? 0.28 : 0.14;
                double o2 = lightBokeh ? 0.22 : 0.10;
                double o3 = lightBokeh ? 0.20 : 0.09;
                double o4 = lightBokeh ? 0.16 : 0.07;
                double pulse = lightBokeh ? 0.10 : 0.06;

                Canvas.SetLeft(Bokeh1, -120 + Math.Sin(t * 0.35) * 55);
                Canvas.SetTop(Bokeh1, -90 + Math.Cos(t * 0.28) * 28);
                Bokeh1.Opacity = o1 + pulse * (0.5 + 0.5 * Math.Sin(t * 0.45));

                Canvas.SetLeft(Bokeh2, 180 + Math.Cos(t * 0.30) * 45);
                Canvas.SetTop(Bokeh2, -100 + Math.Sin(t * 0.40) * 35);
                Bokeh2.Opacity = o2 + pulse * (0.5 + 0.5 * Math.Cos(t * 0.38));

                Canvas.SetLeft(Bokeh3, 80 + Math.Sin(t * 0.25 + 1.2) * 60);
                Canvas.SetTop(Bokeh3, 20 + Math.Cos(t * 0.33 + 0.6) * 30);
                Bokeh3.Opacity = o3 + pulse * (0.5 + 0.5 * Math.Sin(t * 0.50 + 0.8));

                Canvas.SetLeft(Bokeh4, -20 + Math.Cos(t * 0.42 + 2.0) * 50);
                Canvas.SetTop(Bokeh4, 70 + Math.Sin(t * 0.36 + 1.5) * 25);
                Bokeh4.Opacity = o4 + pulse * (0.5 + 0.5 * Math.Cos(t * 0.55 + 1.1));
            };
            bokehTimer.Start();
            disposable.Add(Disposable.Create(() => bokehTimer.Stop()));
        }

        private void SplashWindow_Opened() {
            if (started || (Screens.Primary == null && Screens.ScreenCount == 0)) {
                return;
            }
            started = true;

            Start();
        }

        private void SetStatusKey(string key) {
            void Apply() {
                StatusText.Text = ThemeManager.GetString(key);
            }
            if (Dispatcher.UIThread.CheckAccess()) {
                Apply();
            } else {
                Dispatcher.UIThread.Post(Apply);
            }
        }

        private void Start() {
            var mainThread = Thread.CurrentThread;
            var mainScheduler = TaskScheduler.FromCurrentSynchronizationContext();
            Task.Run(() => {
                Log.Information("Initializing OpenUtau.");
                SetStatusKey("progress.splash.tools");
                ToolsManager.Inst.Initialize();
                // Before the singer search, so the warnings it raises can be published.
                SetStatusKey("progress.splash.plugins");
                DocManager.Inst.Initialize(mainThread, mainScheduler);
                DocManager.Inst.PostOnUIThread = action => Dispatcher.UIThread.Post(action);
                SetStatusKey("progress.loadingsingers");
                SingerManager.Inst.Initialize();
                Log.Information("Initialized OpenUtau.");
                SetStatusKey("progress.splash.audio");
                InitAudio();
            }).ContinueWith(t => {
                if (t.IsFaulted) {
                    Log.Error(t.Exception?.Flatten(), "Failed to Start.");
                    MessageBox.ShowError(this, t.Exception, "Failed to Start OpenUtau").ContinueWith(t1 => { Close(); });
                    return;
                }
                if (App.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
                    SetStatusKey("progress.splash.ui");
                    var mainWindow = new MainWindow();
                    mainWindow.Show();
                    desktop.MainWindow = mainWindow;
                    mainWindow.InitProject();
                    LoadingWindow.InitializeLoadingWindow();
                    Close();
                }
            }, CancellationToken.None, TaskContinuationOptions.None, mainScheduler);
        }

        private static void InitAudio() {
            Log.Information("Initializing audio.");
            if (OS.IsWindows() && Core.Util.Preferences.Default.AudioBackEnd == 0) {
                try {
                    PlaybackManager.Inst.AudioOutput = new NAudioOutput();
                } catch (Exception e0) {
                    Log.Error(e0, "Failed to init NAudio");
                }
            } else {
                switch (Core.Util.Preferences.Default.AudioBackEnd) {
                    case 0:
                    case 1:
                        try {
                            PlaybackManager.Inst.AudioOutput = new Audio.MiniAudioOutput();
                        } catch (Exception e1) {
                            Log.Error(e1, "Failed to init MiniAudio");
                        }
                        break;
                    case 2:
                        try {
                            PlaybackManager.Inst.AudioOutput = new Audio.SDL3AudioOutput();
                        } catch (Exception e2) {
                            Log.Error(e2, "Failed to init SDL3 Audio");
                        }
                        break;
                }
            }
            Log.Information("Initialized audio.");
        }
    }
}
