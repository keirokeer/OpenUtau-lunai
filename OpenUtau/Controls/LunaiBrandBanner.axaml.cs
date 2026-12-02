using System;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using OpenUtau.Colors;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.Controls {
    public partial class LunaiBrandBanner : UserControl {
        private readonly CompositeDisposable disposable = new();

        public LunaiBrandBanner() {
            InitializeComponent();
            VersionText.Text = $"v{Assembly.GetEntryAssembly()?.GetName().Version}";
            ApplyThemeVisuals();
            disposable.Add(MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => ApplyThemeVisuals()));
            DetachedFromVisualTree += (_, _) => disposable.Dispose();
        }

        private void ApplyThemeVisuals() {
            bool dark = ResolveDarkMode();
            SplashLogoDark.IsVisible = dark;
            SplashLogoLight.IsVisible = !dark;
        }

        /// <summary>
        /// ThemeManager.IsDarkMode can still be false while InitializeTheme awaits package load.
        /// </summary>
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
    }
}
