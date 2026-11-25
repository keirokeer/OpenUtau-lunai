using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Colors;
using Serilog;

namespace OpenUtau.App {
    public class App : Application {
        public override void Initialize() {
            Log.Information("Initializing application.");
            AvaloniaXamlLoader.Load(this);
#if DEBUG
            this.AttachDeveloperTools();
#endif
            InitializeCulture();
            InitializeTheme();
            InitializeUiScale();
            Log.Information("Initialized application.");
        }

        public override void OnFrameworkInitializationCompleted() {
            Log.Information("Framework initialization completed.");
            UnhandledExceptionGuard.InstallUiThreadHandlers();
            SmoothScrollViewer.RegisterClassHandlers();
            WorkspaceScrollbarHelper.RegisterClassHandlers();
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
                desktop.MainWindow = new SplashWindow();
            }

            base.OnFrameworkInitializationCompleted();
            UiFontManager.Apply();
        }

        public void InitializeCulture() {
            Log.Information("Initializing culture.");
            string sysLang = CultureInfo.InstalledUICulture.Name;
            string prefLang = Core.Util.Preferences.Default.Language;
            var languages = GetLanguages();
            if (languages.ContainsKey(prefLang)) {
                SetLanguage(prefLang);
            } else if (languages.ContainsKey(sysLang)) {
                SetLanguage(sysLang);
                Core.Util.Preferences.Default.Language = sysLang;
                Core.Util.Preferences.Save();
            } else {
                SetLanguage("en-US");
            }

            // Force using InvariantCulture to prevent issues caused by culture dependent string conversion, especially for floating point numbers.
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;
            UiFontManager.Apply();
            Log.Information("Initialized culture.");
        }

        public static Dictionary<string, IResourceProvider> GetLanguages() {
            if (Current == null) {
                return new();
            }
            var result = new Dictionary<string, IResourceProvider>();
            foreach (string key in Current.Resources.Keys.OfType<string>()) {
                if (key.StartsWith("strings-") &&
                    !key.StartsWith("lunai-strings-") &&
                    Current.Resources.TryGetResource(key, ThemeVariant.Default, out var res) &&
                    res is IResourceProvider rp) {
                    result.Add(key.Replace("strings-", ""), rp);
                }
            }
            return result;
        }

        static Dictionary<string, IResourceProvider> GetLunaiLanguages() {
            if (Current == null) {
                return new();
            }
            var result = new Dictionary<string, IResourceProvider>();
            foreach (string key in Current.Resources.Keys.OfType<string>()) {
                if (key.StartsWith("lunai-strings-") &&
                    Current.Resources.TryGetResource(key, ThemeVariant.Default, out var res) &&
                    res is IResourceProvider rp) {
                    result.Add(key.Replace("lunai-strings-", ""), rp);
                }
            }
            return result;
        }

        public static void SetLanguage(string language) {
            if (Current == null) {
                return;
            }
            var languages = GetLanguages();
            var lunaiLanguages = GetLunaiLanguages();
            foreach (var res in languages.Values.Concat(lunaiLanguages.Values)) {
                Current.Resources.MergedDictionaries.Remove(res);
            }
            // Upstream: en-US fallback, then selected locale.
            if (language != "en-US") {
                Current.Resources.MergedDictionaries.Add(languages["en-US"]);
            }
            if (languages.TryGetValue(language, out var res1)) {
                Current.Resources.MergedDictionaries.Add(res1);
            }
            // Lunai overlay: English Lunai keys, then locale Lunai overrides.
            if (lunaiLanguages.TryGetValue("en-US", out var lunaiEn)) {
                Current.Resources.MergedDictionaries.Add(lunaiEn);
            }
            if (language != "en-US" && lunaiLanguages.TryGetValue(language, out var lunaiLocale)) {
                Current.Resources.MergedDictionaries.Add(lunaiLocale);
            }
            UiFontManager.Apply();
        }

        static async void InitializeTheme() {
            Log.Information("Initializing theme.");
            try {
                CustomTheme.ListThemes();
                await OudepLoaderRegistry.LoadAllAsync();
            } catch (Exception e) {
                Log.Error(e, "Failed to load themes from packages.");
            }
            SetTheme();
            Log.Information("Initialized theme.");
        }

        /// <summary>
        /// Runs the package loaders again and re-applies the theme after packages
        /// were installed, removed or edited (developer live-reload / JS phonemizers).
        /// </summary>
        public static async void ReloadPackages() {
            try {
                await OudepLoaderRegistry.LoadAllAsync();
            } catch (Exception e) {
                Log.Error(e, "Failed to load themes from packages.");
            }
            SetTheme();
        }

        public static void SetTheme() {
            if (Current == null) {
                return;
            }
            var light = (IResourceDictionary) Current.Resources["themes-light"]!;
            var dark = (IResourceDictionary) Current.Resources["themes-dark"]!;
            switch (Core.Util.Preferences.Default.ThemeName) {
                case BuiltInThemeLoader.LightThemeName:
                    ApplyTheme(light);
                    Current.RequestedThemeVariant = ThemeVariant.Light;
                    OpenUtau.Colors.ThemeTemperature.ApplyToCurrentResources(
                        Core.Util.Preferences.Default.ThemeTemperature);
                    OpenUtau.Colors.ThemeTint.ApplyToCurrentResources(
                        Core.Util.Preferences.Default.ThemeTintAmount,
                        Core.Util.Preferences.Default.ThemeTintColor);
                    break;
                case BuiltInThemeLoader.DarkThemeName:
                    ApplyTheme(dark);
                    Current.RequestedThemeVariant = ThemeVariant.Dark;
                    OpenUtau.Colors.ThemeTemperature.ApplyToCurrentResources(
                        Core.Util.Preferences.Default.ThemeTemperature);
                    OpenUtau.Colors.ThemeTint.ApplyToCurrentResources(
                        Core.Util.Preferences.Default.ThemeTintAmount,
                        Core.Util.Preferences.Default.ThemeTintColor);
                    break;
                default:
                    if (BuiltInThemeLoader.TryCreateThemeByName(Core.Util.Preferences.Default.ThemeName, out var builtInTheme)) {
                        ThemeApplicator.Apply(builtInTheme);
                        Current.RequestedThemeVariant = builtInTheme.IsDarkMode ? ThemeVariant.Dark : ThemeVariant.Light;
                    } else {
                        CustomTheme.ApplyTheme(Core.Util.Preferences.Default.ThemeName);
                    }
                    break;
            }
            ThemeManager.LoadTheme();
        }

        private static void ApplyTheme(IResourceDictionary resDict) { 
            var res = Current?.Resources;
            foreach (var item in resDict) {
                res![item.Key] = item.Value;
            }
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, object> scaledWindows = new();

        public static void InitializeUiScale() {
            SetUiScale(Core.Util.Preferences.Default.UiScale);

            Window.WindowOpenedEvent.AddClassHandler<Window>((window, args) => {
                // MainWindow and PianoRollDetachedWindow already persist their own sizes.
                if (window is Views.MainWindow || window is Views.PianoRollDetachedWindow) {
                    return;
                }
                if (!scaledWindows.TryAdd(window, new object())) {
                    return;
                }

                double scale = Core.Util.Preferences.Default.UiScale;
                if (Math.Abs(scale - 1.0) < 0.001) {
                    return;
                }

                var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
                double maxWidth = screen != null ? (screen.WorkingArea.Width / screen.Scaling) * 0.95 : double.PositiveInfinity;
                double maxHeight = screen != null ? (screen.WorkingArea.Height / screen.Scaling) * 0.95 : double.PositiveInfinity;

                double targetWidth = !double.IsNaN(window.Width) ? window.Width : window.MinWidth;
                if ((window.SizeToContent == SizeToContent.Manual || window.SizeToContent == SizeToContent.Height)
                    && targetWidth > 0 && !double.IsInfinity(targetWidth)) {
                    if (window.MinWidth > 0 && !double.IsInfinity(window.MinWidth)) {
                        window.MinWidth = Math.Min(window.MinWidth * scale, maxWidth);
                    }
                    window.Width = Math.Min(targetWidth * scale, maxWidth);
                }

                double targetHeight = !double.IsNaN(window.Height) ? window.Height : window.MinHeight;
                if ((window.SizeToContent == SizeToContent.Manual || window.SizeToContent == SizeToContent.Width)
                    && targetHeight > 0 && !double.IsInfinity(targetHeight)) {
                    if (window.MinHeight > 0 && !double.IsInfinity(window.MinHeight)) {
                        window.MinHeight = Math.Min(window.MinHeight * scale, maxHeight);
                    }
                    window.Height = Math.Min(targetHeight * scale, maxHeight);
                }
            });
        }

        public static void SetUiScale(double scale) {
            scale = Math.Clamp(scale, 0.75, 2.0);
            if (Current != null) {
                Current.Resources["UiScale"] = scale;
            }
        }
    }
}
