using System;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Threading;
using OpenUtau.App;
using OpenUtau.Classic;
using OpenUtau.Core;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class SplashWindow : Window, IDisposable {
        public SplashWindow() {
            InitializeComponent();
            SetStatusKey("progress.splash.starting");
            this.Cursor = new Cursor(StandardCursorType.AppStarting);
            Closed += (_, _) => disposable.Dispose();
            // Screens are not populated yet when Opened fires on X11 and
            // Wayland, so retry on activation changes until they are. This
            // fires several times per launch (GetObservable also pushes the
            // current value on subscribe), so Start() is guarded to run once.
            disposable.Add(this.GetObservable(Window.IsActiveProperty)
                .Subscribe(_ => SplashWindow_Opened()));
        }

        private readonly CompositeDisposable disposable = new();
        private bool started;

        public void Dispose() {
            disposable.Dispose();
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
