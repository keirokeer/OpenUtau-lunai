using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Colors;
using OpenUtau.Core;
using Avalonia.Input;

namespace OpenUtau.App.Views {
    public partial class PreferencesDialog : Window {
        private PreferencesViewModel? viewModel => this.DataContext as PreferencesViewModel;   

        public PreferencesDialog() {
            InitializeComponent();
            Opened += (_, _) => ApplyOverlayScrollbars();
            ContentScroll.AttachedToVisualTree += (_, _) => ApplyOverlayScrollbars();
            ShortcutsScroll.AttachedToVisualTree += (_, _) => ApplyOverlayScrollbars();
            DrawerList.AttachedToVisualTree += (_, _) => ApplyOverlayScrollbars();
        }

        void ApplyOverlayScrollbars() {
            ApplyOne(ContentScroll);
            ApplyOne(ShortcutsScroll);
            ApplyDrawerListScroll();
            Dispatcher.UIThread.Post(() => {
                ApplyOne(ContentScroll);
                ApplyOne(ShortcutsScroll);
                ApplyDrawerListScroll();
            }, DispatcherPriority.Loaded);
        }

        static void ApplyOne(ScrollViewer? scrollViewer) {
            if (scrollViewer != null && WorkspaceScrollbarHelper.IsInVisualTree(scrollViewer)) {
                WorkspaceScrollbarHelper.ApplyScrollViewer(
                    scrollViewer, WorkspaceScrollbarHelper.UseClassicScrollbars);
            }
        }

        void ApplyDrawerListScroll() {
            if (!WorkspaceScrollbarHelper.IsInVisualTree(DrawerList)) {
                return;
            }
            var drawerScroll = DrawerList.GetVisualDescendants()
                .OfType<ScrollViewer>()
                .FirstOrDefault();
            if (drawerScroll == null) {
                return;
            }
            if (!drawerScroll.Classes.Contains("workspaceScroll")) {
                drawerScroll.Classes.Add("workspaceScroll");
            }
            if (!drawerScroll.Classes.Contains("workspaceDockPanelScroll")) {
                drawerScroll.Classes.Add("workspaceDockPanelScroll");
            }
            if (!drawerScroll.Classes.Contains("tightOverlayInset")) {
                drawerScroll.Classes.Add("tightOverlayInset");
            }
            drawerScroll.AllowAutoHide = false;
            WorkspaceScrollbarHelper.ApplyScrollViewer(
                drawerScroll, WorkspaceScrollbarHelper.UseClassicScrollbars);
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (DataContext is PreferencesViewModel vm && vm.ActiveShortcut != null) {
                // If they hit escape without modifiers, cancel listening
                if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) {
                    vm.ActiveShortcut.IsListening = false;
                    vm.ActiveShortcut.RefreshDisplay();
                    vm.ActiveShortcut = null;
                    e.Handled = true;
                    return;
                }

                vm.AssignShortcut(e.Key, e.KeyModifiers);
                e.Handled = true;
                return;
            }

            base.OnKeyDown(e);
        }

        public void OnShortcutRightClick(object sender, PointerReleasedEventArgs e) {
            if (e.InitialPressMouseButton == MouseButton.Right && 
                sender is Button btn && 
                btn.DataContext is ShortcutItemViewModel item) {
                
                if (DataContext is PreferencesViewModel vm) {
                    vm.ResetShortcut(item);
                    e.Handled = true;
                }
            }
        }

        void OpenSingersFolder(object sender, RoutedEventArgs e) {
            try {
                Directory.CreateDirectory(viewModel!.SingerPath);
                OS.OpenFolder(viewModel!.SingerPath);
            } catch (Exception ex) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(ex));
            }
        }

        void OpenAddlSingersFolder(object sender, RoutedEventArgs e) {
            try {
                if (Directory.Exists(viewModel!.AdditionalSingersPath)) {
                    OS.OpenFolder(viewModel!.AdditionalSingersPath);
                }
            } catch (Exception ex) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(ex));
            }
        }

        void ResetAddlSingersPath(object sender, RoutedEventArgs e) {
            viewModel!.SetAddlSingersPath(string.Empty);
        }

        async void SelectAddlSingersPath(object sender, RoutedEventArgs e) {
            var path = await FilePicker.OpenFolderAboutSinger(this, "prefs.paths.addlsinger");
            if (string.IsNullOrEmpty(path)) {
                return;
            }
            if (Directory.Exists(path)) {
                viewModel!.SetAddlSingersPath(path);
            }
        }

        async void ReloadSingers(object sender, RoutedEventArgs e) {
            LoadingWindow.BeginLoading(this);
            await Task.Run(() => {
                SingerManager.Inst.SearchAllSingers();
            });
            DocManager.Inst.ExecuteCmd(new SingersRefreshedNotification());
            LoadingWindow.EndLoading();
        }

        void ResetVLabelerPath(object sender, RoutedEventArgs e) {
            viewModel!.SetVLabelerPath(string.Empty);
        }

        async void SelectVLabelerPath(object sender, RoutedEventArgs e) {
            var type = OS.IsWindows() ? FilePicker.EXE : OS.IsMacOS() ? FilePicker.APP : FilePickerFileTypes.All;
            var path = await FilePicker.OpenFile(this, "prefs.advanced.vlabelerpath", type);
            if (string.IsNullOrEmpty(path)) {
                return;
            }
            if (OS.AppExists(path)) {
                viewModel!.SetVLabelerPath(path);
            }
        }

        void ResetSetParamPath(object sender, RoutedEventArgs e) {
            viewModel!.SetSetParamPath(string.Empty);
        }

        async void SelectSetParamPath(object sender, RoutedEventArgs e) {
            var path = await FilePicker.OpenFile(this, "prefs.otoeditor.setparampath", FilePicker.EXE);
            if (string.IsNullOrEmpty(path)) {
                return;
            }
            if (File.Exists(path)) {
                viewModel!.SetSetParamPath(path);
            }
        }

        void ResetWinePath(object sender, RoutedEventArgs e) {
            ((PreferencesViewModel)DataContext!).SetWinePath(string.Empty);
        }

        async void SelectWinePath(object sender, RoutedEventArgs e) {
            var path = await FilePicker.OpenFile(this, "prefs.advanced.winepath", FilePicker.UnixExecutable);
            if (string.IsNullOrEmpty(path)) {
                return;
            }
            if (File.Exists(path)) {
                ((PreferencesViewModel)DataContext!).SetWinePath(path);
            }
        }

        void DetectWinePath(object sender, RoutedEventArgs e) {
            string[] wineNames = { "wine", "wine64", "wine32", "wine32on64" };
            string winePath = string.Empty;

            foreach (string wineName in wineNames) {
                winePath = OS.WhereIs(wineName);
                if (!string.IsNullOrEmpty(winePath)) {
                    break;
                }
            }

            if (string.IsNullOrEmpty(winePath)) {
                return;
            }

            ((PreferencesViewModel)DataContext!).SetWinePath(winePath);
        }

        /// <summary>
        /// Whole engine pill toggles; CheckBox keeps its own click (skip when source is the box).
        /// </summary>
        void OnPreRenderEnginePillTapped(object? sender, TappedEventArgs e) {
            if (sender is not Border border) {
                return;
            }
            if ((e.Source as Visual)?.FindAncestorOfType<CheckBox>(includeSelf: true) != null) {
                return;
            }
            var cb = border.GetVisualDescendants().OfType<CheckBox>().FirstOrDefault();
            if (cb != null) {
                cb.IsChecked = !(cb.IsChecked ?? false);
            }
        }
    }
}
