using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.Helpers;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Analysis;
using OpenUtau.Core.DawIntegration;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Colors;
using ReactiveUI;
using RxVoid = ReactiveUI.Primitives.RxVoid;
using Serilog;
using SharpCompress;
using Point = Avalonia.Point;
using System.Runtime.InteropServices;

namespace OpenUtau.App.Views {
    public partial class MainWindow : Window, ICmdSubscriber {
        private readonly KeyModifiers cmdKey =
            OS.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        private readonly MainWindowViewModel viewModel;
        private IPointer? bpmPointer;
        private double bpmDragStartX;
        private double bpmDragStartValue;
        private double? bpmDragValue;
        private int bpmDragTick;
        private TextBox? activeBpmEditor;
        private UProject? bpmEditedProject;
        private int bpmEditedTick;
        private bool addingTempo;
        private string? bpmInitialText;

        private readonly ValueGlide hScroll;
        private readonly ValueGlide vScroll;
        private readonly ZoomGlide xZoom;
        private readonly ValueGlide trackHeight;

        private PianoRollDetachedWindow? pianoRollWindow;
        private bool workspaceSplitterDragging;
        private bool workspaceTracksHeightInitialized;
        private PianoRoll? pianoRoll;
        private WindowNotificationManager notificationManager;

        private bool tikTokSavedDetach;
        private double tikTokSavedWidth;
        private double tikTokSavedHeight;
        private int tikTokSavedX;
        private int tikTokSavedY;
        private int tikTokSavedWindowState;
        private bool tikTokSavedModernPlayhead;
        private int tikTokSavedAutoScroll;
        private double tikTokSavedMargin;
        private bool tikTokStateWasSaved;

        private PartEditState? partEditState;

        // Time range selection state
        private bool isSelectingRange;
        private bool rangeSelectDragged;
        private Point rangeSelectStartPoint = default;
        private const double RangeSelectThreshold = 5; // pixels

        private readonly DispatcherTimer timer;
        private readonly DispatcherTimer autosaveTimer;
        private DateTime lastAutosave = DateTime.UtcNow;
        private bool forceClose;

        private bool shouldOpenPartsContextMenu;

        private readonly ReactiveCommand<UPart, RxVoid> PartRenameCommand;
        private readonly ReactiveCommand<UPart, RxVoid> PartGotoFileCommand;
        private readonly ReactiveCommand<UPart, RxVoid> PartReplaceAudioCommand;
        private readonly ReactiveCommand<UPart, RxVoid> PartTranscribeCommand;
        private readonly ReactiveCommand<UPart, RxVoid> PartMergeCommand;
        private readonly ReactiveCommand<UPart, RxVoid> PartSplitCommand;

        public MainWindow() {
            Log.Information("Creating main window.");
            // Set before InitializeComponent, so bindings to the window's view model resolve on first evaluation.
            DataContext = viewModel = new MainWindowViewModel {
                // give the viewmodel a way to prompt/save using the view's existing method
                AskIfSaveAndContinue = AskIfSaveAndContinue
            };
            InitializeComponent();
            Log.Information("Initialized main window component.");

            // Edit commands validate once per frame instead of once per pointer move.
            DocManager.Inst.RequestFrame = action => RequestAnimationFrame(_ => action());

            DawAutoConnector.Inst.Enabled = Preferences.Default.DawAutoConnect;

            var smoothViewport = new SmoothViewport(this);
            hScroll = smoothViewport.Scroll(TracksHScrollBar);
            vScroll = smoothViewport.Scroll(VScrollBar);
            xZoom = smoothViewport.Zoom((position, delta) => viewModel.TracksViewModel.OnXZoomed(position, delta));
            // Track height steps by TrackHeightDelta per wheel step and glides between the steps.
            trackHeight = smoothViewport.Value(
                () => viewModel.TracksViewModel.TrackHeight,
                height => viewModel.TracksViewModel.SetTrackHeight(height),
                () => ViewConstants.TrackHeightMin,
                () => ViewConstants.TrackHeightMax);

            viewModel.AddTempoChangeCmd = ReactiveCommand.Create<int>(tick => AddTempoChange(tick));
            viewModel.DelTempoChangeCmd = ReactiveCommand.Create<int>(tick => DelTempoChange(tick));
            viewModel.AddTimeSigChangeCmd = ReactiveCommand.Create<int>(bar => AddTimeSigChange(bar));
            viewModel.DelTimeSigChangeCmd = ReactiveCommand.Create<int>(bar => DelTimeSigChange(bar));

            timer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(15),
                DispatcherPriority.Normal,
                (sender, args) => {
                    var notesVm = pianoRoll?.ViewModel?.NotesViewModel;
                    if (notesVm == null || !notesVm.PianoRollRenderingActive) {
                        PlaybackManager.Inst.UpdatePlayPos();
                    }
                    var pvm = viewModel.PlaybackViewModel;
                    bool wasPlaying = pvm.IsPlaying;
                    bool wasHighlight = pvm.ShowPlayPosHighlight;
                    pvm.PollPlaybackActiveChanged();
                    bool playing = PlaybackManager.Inst.PlayingMaster
                        || PlaybackManager.Inst.StartingToPlay;
                    if (pvm.IsPlaying != wasPlaying) {
                        pvm.RaisePropertyChanged(nameof(pvm.IsPlaying));
                    }
                    if (pvm.ShowPlayPosHighlight != wasHighlight) {
                        pvm.RaisePropertyChanged(nameof(pvm.ShowPlayPosHighlight));
                    }
                    if (playing) {
                        notesVm?.RefreshPlaybackHighlightVisibility();
                        viewModel.TracksViewModel.RefreshPlaybackHighlightVisibility();
                    }
                    // Always poll meters: while paused/stopped UpdatePlaybackLevel decays toward 0.
                    trackHeaderCanvas?.UpdatePlaybackLevels();
                    notesVm?.SmoothScrollStepFallback();
                    notesVm?.PitchFollowAnimationStepFallback();
                });
            timer.Start();

            autosaveTimer = new DispatcherTimer(
                TimeSpan.FromSeconds(1),
                DispatcherPriority.Normal,
                (_, _) => {
                    if (!Preferences.Default.AutosaveEnabled) {
                        return;
                    }
                    if ((DateTime.UtcNow - lastAutosave).TotalSeconds
                        < Math.Max(1, Preferences.Default.AutosaveIntervalSec)) {
                        return;
                    }
                    lastAutosave = DateTime.UtcNow;

                    bool hasPath = !string.IsNullOrWhiteSpace(DocManager.Inst.Project?.FilePath);
                    if (Preferences.Default.AutosaveInPlace && hasPath) {
                        viewModel.SaveProject();
                        string message = string.Format(
                            ThemeManager.GetString("progress.saved"), DateTime.Now);
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, message, autoClearSeconds: 3));
                    } else {
                        var result = DocManager.Inst.AutoSave();
                        if (result == true) {
                            string message = string.Format(
                                ThemeManager.GetString("progress.autosaved"), DateTime.Now);
                            DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, message, autoClearSeconds: 3));
                            viewModel.RaisePropertyChanged(nameof(viewModel.Title));
                        } else if (result == false) {
                            DocManager.Inst.ExecuteCmd(new ToastNotification(
                                "MainWindow", "Failed to autosave", "errors.failed.autosave"));
                        }
                    }
                });
            autosaveTimer.Start();

            notificationManager = new WindowNotificationManager(this) {
                Position = NotificationPosition.BottomCenter,
                MaxItems = 3
            };

            PartRenameCommand = ReactiveCommand.Create<UPart>(part => RenamePart(part));
            PartGotoFileCommand = ReactiveCommand.Create<UPart>(part => GotoFile(part));
            PartReplaceAudioCommand = ReactiveCommand.Create<UPart>(part => ReplaceAudio(part));
            PartTranscribeCommand = ReactiveCommand.Create<UPart>(part => Transcribe(part));
            PartMergeCommand = ReactiveCommand.Create<UPart>(part => MergePart(part));
            PartSplitCommand = ReactiveCommand.Create<UPart>(async part =>  await SplitPart(part));

            AddHandler(DragDrop.DropEvent, OnDrop);

            SetupWorkspaceRowHeights();

            if (Preferences.Default.MainWindowSize.TryGetPosition(out int x, out int y)) {
                Position = new PixelPoint(x, y);
            }
            WindowState = (WindowState)Preferences.Default.MainWindowSize.State;

            DocManager.Inst.AddSubscriber(this);

            MessageBus.Current.Listen<ScrollbarsStyleChangedEvent>()
                .Subscribe(_ => {
                    ScheduleApplyTracksScrollStyle();
                    ScheduleApplyWelcomeScrollStyle();
                });
            MessageBus.Current.Listen<PianorollRefreshEvent>()
                .Subscribe(e => {
                    if (e.refreshItem == "Attachment") {
                        ApplyPianoRollAttachment(Preferences.Default.DetachPianoRoll);
                    }
                });
            Loaded += (_, _) => {
                ScheduleApplyTracksScrollStyle();
                ScheduleApplyWelcomeScrollStyle();
            };
            Opened += (_, _) => ScheduleApplyTracksScrollStyle();
            Opened += (_, _) => ScheduleApplyWelcomeScrollStyle();
            AttachedToVisualTree += (_, _) => ScheduleApplyWelcomeScrollStyle();
            viewModel.WhenAnyValue(vm => vm.Page)
                .Subscribe(_ => ScheduleApplyTracksScrollStyle());

            Log.Information("Main window checking Update.");
            UpdaterDialog.CheckForUpdate(
                dialog => dialog.Show(this),
                () => (Application.Current?.ApplicationLifetime as IControlledApplicationLifetime)?.Shutdown(),
                TaskScheduler.FromCurrentSynchronizationContext());
            _ = SyncThemeHubAsync();
            Log.Information("Created main window.");
            this.Cursor = null;
            Opened += (_, _) => Dispatcher.UIThread.Post(
                PianoRollViewModel.WarmUpAppearancePreferences,
                DispatcherPriority.Background);

            Closed += (_, _) => {
                if (!Preferences.Default.DeleteAutoSaveOnClose) {
                    return;
                }
                string filePath = DocManager.Inst.Project?.FilePath ?? string.Empty;
                if (string.IsNullOrWhiteSpace(filePath)) {
                    Log.Warning("Project filepath is empty, preserving autosave file.");
                    return;
                }
                if (!DocManager.Inst.DeleteAutoSave(filePath)) {
                    Log.Warning("Project edited is autosaved file, preserving.");
                }
            };
        }

        public void InitProject() {
            viewModel.InitProject(this);
        }

        static async Task SyncThemeHubAsync() {
            try {
                var result = await ThemeHubClient.SyncAsync().ConfigureAwait(false);
                if (result.Changed) {
                    await Dispatcher.UIThread.InvokeAsync(() => {
                        MessageBus.Current.SendMessage(new ThemeHubSyncedEvent {
                            Downloaded = result.Downloaded,
                            Updated = result.Updated,
                        });
                    });
                }
            } catch (Exception ex) {
                Log.Warning(ex, "ThemeHub sync failed");
            }
        }

        void ScheduleApplyTracksScrollStyle() {
            Dispatcher.UIThread.Post(ApplyTracksScrollStyle, DispatcherPriority.Loaded);
        }

        void ScheduleApplyWelcomeScrollStyle() {
            Dispatcher.UIThread.Post(ApplyWelcomeScrollStyle, DispatcherPriority.Loaded);
        }

        void ApplyWelcomeScrollStyle() {
            if (!WorkspaceScrollbarHelper.IsInVisualTree(WelcomeRecentScroll) ||
                !WorkspaceScrollbarHelper.IsInVisualTree(WelcomeTemplateScroll)) {
                return;
            }
            bool classic = WorkspaceScrollbarHelper.UseClassicScrollbars;
            WorkspaceScrollbarHelper.ApplyScrollViewer(WelcomeRecentScroll, classic);
            WorkspaceScrollbarHelper.ApplyScrollViewer(WelcomeTemplateScroll, classic);
        }

        void ApplyTracksScrollStyle() {
            if (!WorkspaceScrollbarHelper.IsInVisualTree(VScrollBar)) {
                return;
            }
            bool classic = WorkspaceScrollbarHelper.UseClassicScrollbars;
            if (TracksHScrollBar.Parent is Grid tracksGrid) {
                if (tracksGrid.RowDefinitions.Count > 2) {
                    tracksGrid.RowDefinitions[2].Height = classic ? new GridLength(24) : new GridLength(0);
                }
                if (tracksGrid.ColumnDefinitions.Count > 2) {
                    tracksGrid.ColumnDefinitions[2].Width = classic ? new GridLength(16) : new GridLength(0);
                }
            }
            Grid.SetRow(TracksHScrollBar, classic ? 2 : 1);
            TracksHScrollBar.ZIndex = classic ? 0 : 400;
            TracksHScrollBar.VerticalAlignment = classic
                ? Avalonia.Layout.VerticalAlignment.Stretch
                : Avalonia.Layout.VerticalAlignment.Bottom;
            TracksHScrollBar.Height = classic ? double.NaN : 10;
            TracksHScrollBar.Margin = classic ? new Thickness(0, 4, 0, 4) : new Thickness(0, 0, 0, 3);
            TracksHScrollBar.Classes.Set("overlay", !classic);
            TracksHScrollBar.Classes.Set("music", classic);

            Grid.SetColumn(VScrollBar, classic ? 2 : 1);
            WorkspaceScrollbarHelper.ApplyVerticalScrollBar(VScrollBar, classic);
        }

        void OnEditTimeSignature(object sender, PointerPressedEventArgs args) {
            var project = DocManager.Inst.Project;
            var timeSig = project.timeSignatures[0];
            var dialog = new TimeSignatureDialog(timeSig.beatPerBar, timeSig.beatUnit);
            dialog.OnOk = (beatPerBar, beatUnit) => {
                viewModel.PlaybackViewModel.SetTimeSignature(beatPerBar, beatUnit);
            };
            dialog.ShowDialog(this);
            // Workaround for https://github.com/AvaloniaUI/Avalonia/issues/3986
            args.Pointer.Capture(null);
        }

        void OnBpmPointerPressed(object sender, PointerPressedEventArgs args) {
            if (activeBpmEditor == BpmEditor || bpmPointer != null ||
                !args.GetCurrentPoint(BpmCell).Properties.IsLeftButtonPressed) {
                return;
            }
            StartBpmDrag(BpmCell, args, DocManager.Inst.Project.tempos[0]);
        }

        void StartBpmDrag(Control surface, PointerPressedEventArgs args, UTempo tempo) {
            if (activeBpmEditor != null) {
                FinishBpmEdit(commit: true);
            }
            bpmPointer = args.Pointer;
            bpmDragTick = tempo.position;
            bpmDragStartX = args.GetPosition(surface).X;
            bpmDragStartValue = tempo.bpm;
            args.Pointer.Capture(surface);
            args.Handled = true;
        }

        void OnBpmPointerMoved(object sender, PointerEventArgs args) {
            if (bpmPointer != args.Pointer) {
                return;
            }
            const double PixelsPerStep = 8;
            const double BpmPerStep = 0.5;
            double steps = Math.Round((args.GetPosition((Control)sender).X - bpmDragStartX) / PixelsPerStep,
                MidpointRounding.AwayFromZero);
            if (steps == 0 && !bpmDragValue.HasValue) {
                return;
            }
            bpmDragValue = Math.Clamp(bpmDragStartValue + steps * BpmPerStep,
                BpmCommand.MinBpm, BpmCommand.MaxBpm);
            if (sender == TimelineCanvas) {
                TracksTickBackground.SetTempoPreview(bpmDragTick, bpmDragValue.Value);
            } else {
                BpmLabel.SetCurrentValue(TextBlock.TextProperty, bpmDragValue.Value.ToString("0.00"));
            }
            args.Handled = true;
        }

        void OnBpmPointerReleased(object sender, PointerReleasedEventArgs args) {
            if (bpmPointer != args.Pointer || args.InitialPressMouseButton != MouseButton.Left) {
                return;
            }
            var bpm = bpmDragValue;
            int tick = bpmDragTick;
            ResetBpmDrag();
            args.Pointer.Capture(null);
            if (bpm.HasValue) {
                viewModel.PlaybackViewModel.SetBpm(bpm.Value, tick);
            } else if (sender == TimelineCanvas) {
                ShowTimelineBpmEditor(tick);
            } else {
                BeginBpmEdit(BpmEditor, 0, viewModel.PlaybackViewModel.Bpm);
            }
            args.Handled = true;
        }

        void OnBpmPointerCaptureLost(object sender, PointerCaptureLostEventArgs args) {
            if (bpmPointer == args.Pointer) {
                ResetBpmDrag();
            }
        }

        void ResetBpmDrag() {
            bpmPointer = null;
            bpmDragValue = null;
            TracksTickBackground.SetTempoPreview(-1);
            BpmLabel.SetCurrentValue(TextBlock.TextProperty, viewModel.PlaybackViewModel.Bpm.ToString("0.00"));
        }

        void ShowTimelineBpmEditor(int tick, bool addTempo = false) {
            var tempo = DocManager.Inst.Project.tempos.LastOrDefault(tempo => tempo.position <= tick);
            double x = Math.Clamp(TracksTickBackground.GetTempoLabelX(tick) - 2, 0,
                Math.Max(0, TimelineCanvas.Bounds.Width - TimelineBpmEditor.Width));
            Canvas.SetLeft(TimelineBpmEditor, x);
            BeginBpmEdit(TimelineBpmEditor, tick, tempo?.bpm ?? viewModel.PlaybackViewModel.Bpm, addTempo);
            TracksTickBackground.SetTempoPreview(tick, showLabel: false);
        }

        void BeginBpmEdit(TextBox editor, int tick, double bpm, bool addTempo = false) {
            if (activeBpmEditor != null) {
                FinishBpmEdit(commit: true);
            }
            activeBpmEditor = editor;
            bpmEditedProject = DocManager.Inst.Project;
            bpmEditedTick = tick;
            addingTempo = addTempo;
            bpmInitialText = bpm.ToString("0.00", CultureInfo.CurrentCulture);
            editor.Text = bpmInitialText;
            BpmLabel.Opacity = editor == BpmEditor ? 0 : 1;
            editor.IsVisible = true;
            editor.Focus();
            editor.SelectAll();
        }

        void OnBpmKeyDown(object sender, KeyEventArgs args) {
            if (activeBpmEditor != null && (args.Key == Key.Enter || args.Key == Key.Escape)) {
                FinishBpmEdit(args.Key == Key.Enter);
                BpmCell.Focus();
                args.Handled = true;
            } else if (BpmCell.IsFocused && args.Key == Key.Enter) {
                BeginBpmEdit(BpmEditor, 0, viewModel.PlaybackViewModel.Bpm);
                args.Handled = true;
            }
        }

        void OnBpmLostFocus(object sender, RoutedEventArgs args) {
            if (sender == activeBpmEditor) {
                FinishBpmEdit(commit: true);
            }
        }

        void FinishBpmEdit(bool commit) {
            if (activeBpmEditor is not TextBox editor) {
                return;
            }
            activeBpmEditor = null;
            editor.IsVisible = false;
            BpmLabel.Opacity = 1;
            TracksTickBackground.SetTempoPreview(-1);
            if (commit && (addingTempo || editor.Text != bpmInitialText) &&
                bpmEditedProject == DocManager.Inst.Project &&
                (double.TryParse(editor.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double bpm)
                || double.TryParse(editor.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out bpm))) {
                viewModel.PlaybackViewModel.SetBpm(bpm, bpmEditedTick, addingTempo);
            }
            bpmEditedProject = null;
        }

        void OnEditBpmScroll(object sender, PointerWheelEventArgs args) {
            if (bpmPointer == null && activeBpmEditor == null && !viewModel.PlaybackViewModel.IsPlaying) {
                viewModel.PlaybackViewModel.SetBpm(HandleBpmScroll(viewModel.PlaybackViewModel.Bpm, args));
            }
        }

        private double HandleBpmScroll(double bpm, PointerWheelEventArgs args, int decimals = 2) {
            var multiplier = 1f;

            if (args.KeyModifiers != KeyModifiers.None) {
                if (args.KeyModifiers.HasFlag(KeyModifiers.Shift)) {
                    multiplier *= 2f;
                }

                if (args.KeyModifiers.HasFlag(KeyModifiers.Control)) {
                    multiplier *= 0.1f;
                } else if (args.KeyModifiers.HasFlag(KeyModifiers.Alt)) {
                    multiplier *= 0.01f;
                }
            } else {
                multiplier = 1f;
            }

            if (args.Delta.Y > 0) {
                bpm += multiplier;
            } else if (args.Delta.Y < 0) {
                bpm -= multiplier;
            }

            if (decimals != -1) {
                bpm = double.Round(bpm, decimals);
            }

            return bpm;
        }

        void OnEditKey(object sender, PointerPressedEventArgs args) {
            if (sender is not Control control) {
                return;
            }
            KeySignatureMenuHelper.OpenPicker(
                control,
                () => DocManager.Inst.Project.parts.OfType<UVoicePart>().SelectMany(part => part.notes),
                key => viewModel.PlaybackViewModel.SetKeySignature(key.Tonic, key.IsMajor),
                MusicalKey.FromProject(DocManager.Inst.Project));
            args.Pointer.Capture(null);
        }

        private void AddTempoChange(int tick) {
            Dispatcher.UIThread.Post(() => ShowTimelineBpmEditor(tick, addTempo: true));
        }

        private void DelTempoChange(int tick) {
            var project = DocManager.Inst.Project;
            DocManager.Inst.StartUndoGroup("command.project.tempo");
            DocManager.Inst.ExecuteCmd(new DelTempoChangeCommand(project, tick));
            DocManager.Inst.EndUndoGroup();
        }

        void OnMenuRemapTimeaxis(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var dialog = new TypeInDialog {
                Title = ThemeManager.GetString("menu.project.remaptimeaxis")
            };
            dialog.Height = 200;
            dialog.SetPrompt(ThemeManager.GetString("dialogs.remaptimeaxis.message"));
            dialog.SetText(project.tempos[0].bpm.ToString());
            dialog.onFinish = s => {
                try {
                    if (double.TryParse(s, out double bpm)) {
                        DocManager.Inst.StartUndoGroup("command.project.tempo");
                        var oldTimeAxis = project.timeAxis.Clone();
                        DocManager.Inst.ExecuteCmd(new BpmCommand(
                            project, bpm));
                        foreach (var tempo in project.tempos.Skip(1)) {
                            DocManager.Inst.ExecuteCmd(new DelTempoChangeCommand(
                                project, tempo.position));
                        }
                        viewModel.RemapTimeAxis(oldTimeAxis, project.timeAxis.Clone());
                        DocManager.Inst.EndUndoGroup();
                    }
                } catch (Exception e) {
                    Log.Error(e, "Failed to open project location");
                    MessageBox.ShowError(this, new MessageCustomizableException("Failed to open project location", "<translate:errors.failed.openlocation>: project location", e));
                }
            };
            dialog.ShowDialog(this);
        }

        private void AddTimeSigChange(int bar) {
            var project = DocManager.Inst.Project;
            var timeSig = project.timeAxis.TimeSignatureAtBar(bar);
            var dialog = new TimeSignatureDialog(timeSig.beatPerBar, timeSig.beatUnit);
            dialog.OnOk = (beatPerBar, beatUnit) => {
                DocManager.Inst.StartUndoGroup("command.project.timesignature");
                DocManager.Inst.ExecuteCmd(new AddTimeSigCommand(
                    project, bar, dialog.BeatPerBar, dialog.BeatUnit));
                DocManager.Inst.EndUndoGroup();
            };
            dialog.ShowDialog(this);
        }

        private void DelTimeSigChange(int bar) {
            var project = DocManager.Inst.Project;
            DocManager.Inst.StartUndoGroup("command.project.timesignature");
            DocManager.Inst.ExecuteCmd(new DelTimeSigCommand(project, bar));
            DocManager.Inst.EndUndoGroup();
        }

        void OnMenuNew(object sender, RoutedEventArgs args) => NewProject();
        async void NewProject() {
            if (!DocManager.Inst.ChangesSaved && !await AskIfSaveAndContinue()) {
                return;
            }
            viewModel.NewProject();
            viewModel.Page = 1;
        }

        void OnMenuOpen(object sender, RoutedEventArgs args) => Open();
        async void Open() {
            if (!DocManager.Inst.ChangesSaved && !await AskIfSaveAndContinue()) {
                return;
            }
            var files = await FilePicker.OpenFilesAboutProject(
                this, "menu.file.open",
                FilePicker.ProjectFiles,
                FilePicker.USTX,
                FilePicker.VSQX,
                FilePicker.UST,
                FilePicker.MIDI,
                FilePicker.UFDATA,
                FilePicker.MUSICXML,
                FilePicker.SVP);
            if (files == null || files.Length == 0) {
                return;
            }
            try {
                var importOptions = await PromptSvpImportOptionsAsync(files);
                if (ContainsSvpFile(files) && importOptions == null) {
                    return;
                }
                await OpenProjectWithVersionPromptAsync(files, importOptions);
                viewModel.Page = 1;
            } catch (Exception e) {
                Log.Error(e, $"Failed to open files {string.Join("\n", files)}");
                _ = await MessageBox.ShowError(this, new MessageCustomizableException($"Failed to open files {string.Join("\n", files)}", $"<translate:errors.failed.openfile>:\n{string.Join("\n", files)}", e));
            }
        }

        void OnMainMenuOpened(object sender, RoutedEventArgs args) {
            viewModel.RefreshOpenRecent();
            viewModel.RefreshTemplates();
            viewModel.RefreshCacheSize();
        }

        void OnMainMenuClosed(object sender, RoutedEventArgs args) {
            Focus(); // Force unfocus menu for key down events.
        }

        void OnMainMenuPointerLeave(object sender, PointerEventArgs args) {
            Focus(); // Force unfocus menu for key down events.
        }

        void OnClearWarnings(object sender, RoutedEventArgs args) {
            WarningsButton.Flyout?.Hide();
            viewModel.ClearWarnings();
        }

        void OnDismissWarning(object sender, RoutedEventArgs args) {
            if (sender is Button { DataContext: WarningItem warning }) {
                viewModel.ClearWarnings(warning.Key);
                if (!viewModel.HasWarnings) {
                    WarningsButton.Flyout?.Hide();
                }
            }
        }

        void OnMenuOpenProjectLocation(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            if (string.IsNullOrEmpty(project.FilePath) || !project.Saved || !System.IO.File.Exists(project.FilePath) || !Path.IsPathRooted(project.FilePath)) {
                MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.export.savefirst"),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            try {
                var fullPath = Path.GetFullPath(project.FilePath);
                var dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(dir) && System.IO.Directory.Exists(dir)) {
                    // Cross-platform folder opening
                    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
                            FileName = "explorer.exe",
                            Arguments = $"\"{dir}\"", // Quotes protect spaces and commas
                            UseShellExecute = true
                        });
                    } else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
                            FileName = "open",
                            Arguments = $"\"{dir}\"",
                            UseShellExecute = false
                        });
                    } else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
                            FileName = "xdg-open",
                            Arguments = $"\"{dir}\"",
                            UseShellExecute = false
                        });
                    }
                } else {
                    Log.Error($"Failed to get project location from {project.FilePath}.");
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to open project location.");
                MessageBox.ShowError(this, new MessageCustomizableException("Failed to open project location.", "<translate:errors.failed.openlocation>: project location", e));
            }
        }

        async void OnMenuSave(object sender, RoutedEventArgs args) => await Save();
        public async Task Save() {
            if (!viewModel.ProjectSaved) {
                await SaveAs();
            } else {
                viewModel.SaveProject();
                string message = ThemeManager.GetString("progress.saved");
                message = string.Format(message, DateTime.Now);
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, message));
            }
        }

        async void OnMenuSaveAs(object sender, RoutedEventArgs args) => await SaveAs();
        async Task SaveAs() {
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.saveas", FilePicker.USTX);
            if (!string.IsNullOrEmpty(file)) {
                viewModel.SaveProject(file);
            }
        }

        void OnMenuSaveTemplate(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            var dialog = new TypeInDialog();
            dialog.Title = ThemeManager.GetString("menu.file.savetemplate");
            dialog.SetText("default");
            dialog.onFinish = file => {
                if (string.IsNullOrEmpty(file)) {
                    return;
                }
                file = Path.GetFileNameWithoutExtension(file);
                file = $"{file}.ustx";
                file = Path.Combine(PathManager.Inst.TemplatesPath, file);
                Ustx.Save(file, project.CloneAsTemplate());
            };
            dialog.ShowDialog(this);
        }

        async void OnMenuImportTracks(object sender, RoutedEventArgs args) {
            var files = await FilePicker.OpenFilesAboutProject(
                this, "menu.file.importtracks",
                FilePicker.ProjectFiles,
                FilePicker.USTX,
                FilePicker.VSQX,
                FilePicker.UST,
                FilePicker.MIDI,
                FilePicker.UFDATA,
                FilePicker.MUSICXML,
                FilePicker.SVP);
            if (files == null || files.Length == 0) {
                return;
            }
            try {
                await ImportProjectFilesAsync(files);
            } catch (Exception e) {
                Log.Error(e, $"Failed to import files");
                _ = await MessageBox.ShowError(this, new MessageCustomizableException("Failed to import files", "<translate:errors.failed.importfiles>", e));
            }
        }

        async void OnMenuImportAudio(object sender, RoutedEventArgs args) {
            var files = await FilePicker.OpenFilesAboutProject(
                this, "menu.file.importaudio", FilePicker.AudioFiles);
            if (files == null || files.Length == 0) {
                return;
            }
            foreach (var file in files) {
                try {
                    viewModel.ImportAudio(file);
                } catch (Exception e) {
                    Log.Error(e, "Failed to import audio");
                    _ = await MessageBox.ShowError(this, new MessageCustomizableException("Failed to import audio", "<translate:errors.failed.importaudio>", e));
                }
            }
        }

        async void OnMenuExportMixdown(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportmixdown", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderMixdown(project, file);
            }
        }

        async void OnMenuExportMixdownRange(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            int startTick = DocManager.Inst.rangeStartTick;
            int endTick = DocManager.Inst.rangeEndTick;
            if (endTick <= startTick) {
                return;
            }
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportmixdownrange", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderMixdown(project, file, startTick, endTick);
            }
        }

        async void OnMenuExportWavRangeTo(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            int startTick = DocManager.Inst.rangeStartTick;
            int endTick = DocManager.Inst.rangeEndTick;
            if (endTick <= startTick) {
                return;
            }
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportwavrangeto", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderToFiles(project, file, startTick, endTick);
            }
        }

        async void OnMenuExportWav(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            if (await WarnToSave(project)) {
                var name = Path.GetFileNameWithoutExtension(project.FilePath);
                var path = Path.GetDirectoryName(project.FilePath);
                path = Path.Combine(path!, "Export", $"{name}.wav");
                await PlaybackManager.Inst.RenderToFiles(project, path);
            }
        }

        async void OnMenuExportWavTo(object sender, RoutedEventArgs args) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportwavto", FilePicker.WAV);
            if (!string.IsNullOrEmpty(file)) {
                await PlaybackManager.Inst.RenderToFiles(project, file);
            }
        }

        async void OnMenuExportDsTo(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            bool allRendered = project.parts
                .OfType<UVoicePart>()
                .All(part => part.renderPhrases.Count > 0 &&
                    part.renderPhrases.All(phrase => {
                        var hashStr = $"{phrase.hash:x16}";
                        return Directory.EnumerateFiles(
                            PathManager.Inst.CachePath, $"*{hashStr}*.wav").Any();
                    }));
            if (!allRendered) {
                await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.exportds.notrendered"),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            var vm = new DsScriptExportViewModel();
            var dialog = new DsScriptExportDialog { DataContext = vm };
            await dialog.ShowDialog(this);
            if (!dialog.Confirmed) {
                return;
            }
            var options = vm.BuildOptions();
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportds", FilePicker.DS);
            if (!string.IsNullOrEmpty(file)) {
                for (var i = 0; i < project.parts.Count; i++) {
                    var part = project.parts[i];
                    if (part is UVoicePart voicePart) {
                        var savePath = PathManager.Inst.GetPartSavePath(file, voicePart.DisplayName, i)[..^4] + ".ds";
                        DiffSingerScript.SavePart(project, voicePart, savePath, options);
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"{savePath}."));
                    }
                }
            }
        }

        async void OnMenuExportUst(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            if (await WarnToSave(project)) {
                var name = Path.GetFileNameWithoutExtension(project.FilePath);
                var path = Path.GetDirectoryName(project.FilePath);
                path = Path.Combine(path!, "Export", $"{name}.ust");
                for (var i = 0; i < project.parts.Count; i++) {
                    var part = project.parts[i];
                    if (part is UVoicePart voicePart) {
                        var savePath = PathManager.Inst.GetPartSavePath(path, voicePart.DisplayName, i);
                        Ust.SavePart(project, voicePart, savePath);
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"{savePath}."));
                    }
                }
            }
        }

        async void OnMenuExportUstTo(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportustto", FilePicker.UST);
            if (!string.IsNullOrEmpty(file)) {
                for (var i = 0; i < project.parts.Count; i++) {
                    var part = project.parts[i];
                    if (part is UVoicePart voicePart) {
                        var savePath = PathManager.Inst.GetPartSavePath(file, voicePart.DisplayName, i);
                        Ust.SavePart(project, voicePart, savePath);
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"{savePath}."));
                    }
                }
            }
        }

        async void OnMenuExportMidi(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportmidi", FilePicker.MIDI);
            if (!string.IsNullOrEmpty(file)) {
                MidiWriter.Save(file, project);
            }
        }

        async void OnMenuExportSvp(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportsvp", FilePicker.SVP);
            if (!string.IsNullOrEmpty(file)) {
                if (string.IsNullOrEmpty(Path.GetExtension(file))) {
                    file += ".svp";
                }
                SVP.Save(file, project);
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Saved {file}."));
            }
        }

        async void OnMenuExportSvpSv1(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportsvpsv1", FilePicker.SVP);
            if (!string.IsNullOrEmpty(file)) {
                if (string.IsNullOrEmpty(Path.GetExtension(file))) {
                    file += ".svp";
                }
                // SV1 dialect: version 113, without the SV2 only fields, so that
                // SynthV Studio 1.x can open the file directly.
                SVP.SaveSv1(file, project);
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Saved {file}."));
            }
        }

        async void OnMenuExportVvproj(object sender, RoutedEventArgs e) {
            var project = DocManager.Inst.Project;
            var file = await FilePicker.SaveFileAboutProject(
                this, "menu.file.exportvvproj", FilePicker.VVPROJ);
            if (!string.IsNullOrEmpty(file)) {
                if (string.IsNullOrEmpty(Path.GetExtension(file))) {
                    file += ".vvproj";
                }
                // VOICEVOX export: singers collapse to a default voice; audio tracks are dropped.
                Vvproj.Save(file, project);
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Saved {file}."));
            }
        }

        private async Task<bool> WarnToSave(UProject project) {
            if (string.IsNullOrEmpty(project.FilePath)) {
                await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.export.savefirst"),
                    ThemeManager.GetString("dialogs.export.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return false;
            }
            return true;
        }

        void OnMenuUndo(object sender, RoutedEventArgs args) => viewModel.Undo();
        void OnMenuRedo(object sender, RoutedEventArgs args) => viewModel.Redo();

        void OnMenuExpressionss(object sender, RoutedEventArgs args) {
            ExpressionsDialog.Open(this);
        }

        async void OnMenuSingers(object sender, RoutedEventArgs args) {
            await OpenSingersWindowAsync();
        }

        /// <summary>
        /// Check if a track has a singer and if it exists.
        /// If the user haven't selected a singer for the track, or the singer specified in ustx project doesn't exist, return null.
        /// Otherwise, return the singer.
        /// </summary>
        public USinger? TrackSingerIfFound(UTrack track) {
            if (track.Singer?.Found ?? false) {
                return track.Singer;
            }
            return null;
        }

        public async Task OpenSingersWindowAsync() {
            var lifetime = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            if (lifetime == null) {
                return;
            }

            LoadingWindow.BeginLoadingImmediate(this);
            var dialog = await Task.Run(() => lifetime.Windows.FirstOrDefault(w => w is SingersDialog));
            try {
                if (dialog == null) {
                    SingersViewModel vm = await Task.Run<SingersViewModel>(() => {
                        USinger? singer = null;
                        if (viewModel.TracksViewModel.SelectedParts.Count > 0) {
                            singer = TrackSingerIfFound(viewModel.TracksViewModel.Tracks[viewModel.TracksViewModel.SelectedParts.First().trackNo]);
                        }
                        if (singer == null && viewModel.TracksViewModel.Tracks.Count > 0) {
                            singer = TrackSingerIfFound(viewModel.TracksViewModel.Tracks.First());
                        }
                        var vm = new SingersViewModel();

                        if (singer != null) {
                            vm.Singer = singer;
                        }

                        return vm;
                    });

                    dialog = new SingersDialog() { DataContext = vm };
                }
                if (dialog.Position.Y < 0) {
                    dialog.Position = dialog.Position.WithY(0);
                }
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            } finally {
                LoadingWindow.EndLoading();
            }
            if (dialog != null) {
                ShowToolWindow(dialog);
            }
        }

        private static void ShowToolWindow(Window window) {
            if (window.WindowState == WindowState.Minimized) {
                window.WindowState = WindowState.Normal;
            }
            window.Show();
            window.Activate();
        }

        async void OnMenuInstallSinger(object sender, RoutedEventArgs args) {
            var file = await FilePicker.OpenFileAboutSinger(
                this, "menu.tools.singer.install", FilePicker.ArchiveFiles);
            if (file == null) {
                return;
            }
            try {
                if (file.EndsWith(Core.Vogen.VogenSingerInstaller.FileExt)) {
                    Core.Vogen.VogenSingerInstaller.Install(file);
                    return;
                }
                if (file.EndsWith(PackageManager.OudepExt)) {
                    await PackageManager.Inst.InstallFromFileAsync(file);
                    return;
                }

                var setup = new SingerSetupDialog() {
                    DataContext = new SingerSetupViewModel() {
                        ArchiveFilePath = file,
                    },
                };
                _ = setup.ShowDialog(this);
                if (setup.Position.Y < 0) {
                    setup.Position = setup.Position.WithY(0);
                }
            } catch (Exception e) {
                Log.Error(e, $"Failed to install singer {file}");
                _ = await MessageBox.ShowError(this, new MessageCustomizableException($"Failed to install singer {file}", $"<translate:errors.failed.installsinger>: {file}", e));
            }
        }

        void OnMenuPackageManager(object sender, RoutedEventArgs args) {
            try {
                var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
                if (desktop == null) {
                    return;
                }
                var dialog = desktop.Windows.FirstOrDefault(w => w is PackageManagerDialog) as PackageManagerDialog;
                if (dialog == null) {
                    dialog = new PackageManagerDialog() { DataContext = new PackageManagerViewModel() };
                }
                if (dialog.Position.Y < 0) dialog.Position = dialog.Position.WithY(0);
                if (dialog.WindowState == WindowState.Minimized) {
                    dialog.WindowState = WindowState.Normal;
                }
                dialog.Show();
                dialog.Activate();
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        void OnMenuSingerHub(object sender, RoutedEventArgs args) {
            try {
                var dialog = new SingerHubDialog();
                dialog.Show();
                if (dialog.Position.Y < 0) dialog.Position = dialog.Position.WithY(0);
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        async void OnMenuInstallWavtoolResampler(object sender, RoutedEventArgs args) {
            var filter = OS.IsWindows()
                ? new[] { FilePicker.EXE }
                : new[] { FilePicker.EXE, FilePicker.UnixExecutable };

            var file = await FilePicker.OpenFile(
                this, "menu.tools.wavtoolresampler.install", filter);
            if (file == null) {
                return;
            }

            if (file.EndsWith(".exe")) {
                var setup = new ExeSetupDialog() {
                    DataContext = new ExeSetupViewModel(file)
                };
                _ = setup.ShowDialog(this);
                if (setup.Position.Y < 0) {
                    setup.Position = setup.Position.WithY(0);
                }
            }
        }

        void OnMenuPreferences(object sender, RoutedEventArgs args) {
            PreferencesViewModel dataContext;
            try {
                dataContext = PianoRollViewModel.GetSharedPreferencesViewModel();
            } catch (Exception e) {
                Log.Error(e, "Failed to load prefs. Initialize it.");
                MessageBox.ShowError(this, new MessageCustomizableException("Failed to load prefs. Initialize it.", "<translate:errors.failed.loadprefs>", e));
                Preferences.Reset();
                PianoRollViewModel.ResetSharedPreferencesViewModel();
                dataContext = PianoRollViewModel.GetSharedPreferencesViewModel();
            }
            var dialog = new PreferencesDialog() {
                DataContext = dataContext
            };
            dialog.ShowDialog(this);
            if (dialog.Position.Y < 0) {
                dialog.Position = dialog.Position.WithY(0);
            }
        }

        void OnMenuFullScreen(object sender, RoutedEventArgs args) {
            this.WindowState = this.WindowState == WindowState.FullScreen
                ? WindowState.Normal
                : WindowState.FullScreen;
        }

        void OnMenuDawIntegration(object sender, RoutedEventArgs args) {
            var dialog = new DawIntegrationDialog() {
                DataContext = new DawIntegrationViewModel(),
            };
            dialog.ShowDialog(this);
            if (dialog.Position.Y < 0) {
                dialog.Position = dialog.Position.WithY(0);
            }
        }

        void OnMenuClearCache(object sender, RoutedEventArgs args) {
            Task.Run(() => {
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, ThemeManager.GetString("progress.clearingcache")));
                PathManager.Inst.ClearCache();
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, ThemeManager.GetString("progress.cachecleared")));
            });
            partsCanvas.SetAllRenderPhrases(false);
        }

        void OnMenuDeveloperWindow(object sender, RoutedEventArgs args) {
            var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            if (desktop == null) {
                return;
            }
            var window = desktop.Windows.FirstOrDefault(w => w is DeveloperWindow);
            if (window == null) {
                window = new DeveloperWindow();
            }
            ShowToolWindow(window);
        }

        void OnMenuPhoneticAssistant(object sender, RoutedEventArgs args) {
            var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            if (desktop == null) {
                return;
            }
            var window = desktop.Windows.FirstOrDefault(w => w is PhoneticAssistant);
            if (window == null) {
                window = new PhoneticAssistant();
            }
            ShowToolWindow(window);
        }

        void OnMenuCheckUpdate(object sender, RoutedEventArgs args) {
            var dialog = new UpdaterDialog();
            dialog.ViewModel.CloseApplication =
                () => (Application.Current?.ApplicationLifetime as IControlledApplicationLifetime)?.Shutdown();
            dialog.ShowDialog(this);
        }

        void OnMenuLogsLocation(object sender, RoutedEventArgs args) {
            try {
                OS.OpenFolder(PathManager.Inst.LogsPath);
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        void OnMenuReportIssue(object sender, RoutedEventArgs args) {
            new ReportIssueDialog().ShowDialog(this);
        }

        void OnMenuWiki(object sender, RoutedEventArgs args) {
            try {
                OS.OpenWeb("https://github.com/stakira/OpenUtau/wiki/Getting-Started");
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        void OnMenuAbout(object sender, RoutedEventArgs args) {
            new AboutDialog().ShowDialog(this);
        }

        void OnMenuLayoutReset(object sender, RoutedEventArgs args) {
            WindowState = WindowState.Normal;
            Position = new PixelPoint(0, 0);
            Width = 1024;
            Height = 576;
            if (pianoRollWindow != null) {
                pianoRollWindow.WindowState = WindowState.Normal;
                pianoRollWindow.Position = new PixelPoint(100, 100);
                pianoRollWindow.Width = 1024;
                pianoRollWindow.Height = 576;
            }
        }

        void OnMenuLayoutVSplit11(object sender, RoutedEventArgs args) => LayoutSplit(null, 1.0 / 2);
        void OnMenuLayoutVSplit12(object sender, RoutedEventArgs args) => LayoutSplit(null, 1.0 / 3);
        void OnMenuLayoutVSplit13(object sender, RoutedEventArgs args) => LayoutSplit(null, 1.0 / 4);
        void OnMenuLayoutHSplit11(object sender, RoutedEventArgs args) => LayoutSplit(1.0 / 2, null);
        void OnMenuLayoutHSplit12(object sender, RoutedEventArgs args) => LayoutSplit(1.0 / 3, null);
        void OnMenuLayoutHSplit13(object sender, RoutedEventArgs args) => LayoutSplit(1.0 / 4, null);

        private void LayoutSplit(double? x, double? y) {
            var mainScreen = Screens.Primary ?? Screens.All[0];
            if (mainScreen == null) {
                return;
            }
            double screenWidth = mainScreen.WorkingArea.Size.Width / mainScreen.Scaling;
            double screenHeight = mainScreen.WorkingArea.Size.Height / mainScreen.Scaling;
            double borderThickness = 0;
            double titleBarHeight = 20;
            if (FrameSize != null) {
                if (OS.IsWindows()) {
                    borderThickness = (FrameSize.Value.Width - ClientSize.Width) / 2;
                }
                titleBarHeight = FrameSize.Value.Height - ClientSize.Height - borderThickness;
            }
            int startX = mainScreen.WorkingArea.Position.X - (int)(borderThickness * mainScreen.Scaling);
            int startY = mainScreen.WorkingArea.Position.Y;

            WindowState = WindowState.Normal;
            // Position in physical pixels
            Position = new PixelPoint(startX, startY);
            // Size in logical pixels (DIPs)
            Width = x != null ? screenWidth * x.Value : screenWidth;
            Height = (y != null ? screenHeight * y.Value : screenHeight) - titleBarHeight;
            if (pianoRollWindow != null) {
                pianoRollWindow.WindowState = WindowState.Normal;
                double offsetX = x != null ? this.Width : 0;
                double offsetY = y != null ? (this.Height + titleBarHeight) : 0;
                int physX = startX + (int)(offsetX * mainScreen.Scaling);
                int physY = startY + (int)(offsetY * mainScreen.Scaling);
                pianoRollWindow.Position = new PixelPoint(physX, physY);
                pianoRollWindow.Width = x != null ? screenWidth - Width : screenWidth;
                pianoRollWindow.Height = (y != null ? screenHeight - offsetY : screenHeight) - titleBarHeight;
            }
        }

        void OnKeyDown(object sender, KeyEventArgs args) {
            if (activeBpmEditor?.IsKeyboardFocusWithin == true) {
                return;
            }
            if (PianoRollContainer.IsKeyboardFocusWithin) {
                args.Handled = false;
                return;
            }

            // Tracks / main chrome stole focus from the piano roll — still allow note
            // command chords (Ctrl+R / Shift+R / Ctrl+Shift+R) when a part is open.
            if (pianoRoll != null && pianoRoll.TryHandleNoteCommandShortcut(args)) {
                args.Handled = true;
                return;
            }

            GlobalHotkey(args);
            if (!args.Handled && viewModel.Page == 1) {
                EditorHotkey(args);
            }
        }

        void GlobalHotkey(KeyEventArgs args) {
            if (args.KeyModifiers == KeyModifiers.None) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.F11:
                        OnMenuFullScreen(this, new RoutedEventArgs());
                        break;
                    default:
                        args.Handled = false;
                        break;
                }
            } else if (args.KeyModifiers == KeyModifiers.Alt) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.F4:
                        (Application.Current?.ApplicationLifetime as IControlledApplicationLifetime)?.Shutdown();
                        break;
                    default:
                        args.Handled = false;
                        break;
                }
            } else if (args.KeyModifiers == cmdKey) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.N: NewProject(); break;
                    case Key.O: Open(); break;
                    default:
                        args.Handled = false;
                        break;
                }
            }
        }

        void EditorHotkey(KeyEventArgs args) {
            var tracksVm = viewModel.TracksViewModel;

            if (args.KeyModifiers == KeyModifiers.None) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.Delete: viewModel.TracksViewModel.DeleteSelectedParts(); break;
                    case Key.Space: PlayOrPause(); break;
                    case Key.Home: viewModel.PlaybackViewModel.MovePlayPos(0); break;
                    case Key.End:
                        if (viewModel.TracksViewModel.Parts.Count > 0) {
                            int endTick = viewModel.TracksViewModel.Parts.Max(part => part.End);
                            viewModel.PlaybackViewModel.MovePlayPos(endTick);
                        }
                        break;
                    default:
                        args.Handled = false;
                        break;
                }
            } else if (args.KeyModifiers == cmdKey) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.A: viewModel.TracksViewModel.SelectAllParts(); break;
                    case Key.S: _ = Save(); break;
                    case Key.Z: viewModel.Undo(); break;
                    case Key.Y: viewModel.Redo(); break;
                    case Key.C: tracksVm.CopyParts(); break;
                    case Key.X: tracksVm.CutParts(); break;
                    case Key.V: tracksVm.PasteParts(); break;
                    default:
                        args.Handled = false;
                        break;
                }
            } else if (args.KeyModifiers == KeyModifiers.Shift) {
                args.Handled = true;
                switch (args.Key) {
                    // solo
                    case Key.S:
                        if (viewModel.TracksViewModel.SelectedParts.Count > 0) {
                            var part = viewModel.TracksViewModel.SelectedParts.First();
                            var track = DocManager.Inst.Project.tracks[part.trackNo];
                            MessageBus.Current.SendMessage(new TracksSoloEvent(part.trackNo, !track.Solo, false));
                        }
                        break;
                    // mute
                    case Key.M:
                        if (viewModel.TracksViewModel.SelectedParts.Count > 0) {
                            var part = viewModel.TracksViewModel.SelectedParts.First();
                            MessageBus.Current.SendMessage(new TracksMuteEvent(part.trackNo, false));
                        }
                        break;
                    default:
                        args.Handled = false;
                        break;
                }
            } else if (args.KeyModifiers == (cmdKey | KeyModifiers.Shift)) {
                args.Handled = true;
                switch (args.Key) {
                    case Key.Z: viewModel.Redo(); break;
                    case Key.S: _ = SaveAs(); break;
                    default:
                        args.Handled = false;
                        break;
                }
            }
        }

        void OnCarouselPageKeyDown(object? sender, KeyEventArgs e) {
            // Avalonia's Carousel navigates pages on arrow/Home/End keys, and it
            // receives them bubbling up from any descendant (e.g. pressing Alt+Left
            // in the lyric box switched the window back to the welcome page).
            // Pages are only switched programmatically via the Page property, so
            // swallow navigation keys the page content did not handle itself.
            switch (e.Key) {
                case Key.Left:
                case Key.Right:
                case Key.Up:
                case Key.Down:
                case Key.Home:
                case Key.End:
                    e.Handled = true;
                    break;
            }
        }

        void OnPointerPressed(object? sender, PointerPressedEventArgs args) {
            if (!PianoRollContainer.IsPointerOver && !args.Handled && args.ClickCount == 1) {
                this.Focus();
            }
        }

        async void OnDrop(object? sender, DragEventArgs args) {
            string[] ProjectExts = { ".ustx", ".ust", ".vsqx", ".ufdata", ".musicxml", ".mid", ".midi", ".svp" };
            string[] ArchiveExts = { ".zip", ".rar", ".uar" };
            string[] AudioExts = { ".mp3", ".wav", ".ogg", ".flac", ".m4a" };
            string[] SupportedExts = ProjectExts
                .Concat(ArchiveExts)
                .Concat(AudioExts)
                .Append(".dll")
                .Append(".exe")
                .Append(Core.Vogen.VogenSingerInstaller.FileExt)
                .Append(PackageManager.OudepExt)
                .ToArray();
            var files = args.DataTransfer.TryGetFiles()?
                .Where(i => i != null)
                .Select(i => i!.Path.LocalPath)
                .ToArray() ?? Array.Empty<string>();
            if (files.Length == 0) {
                return;
            }
            var supportedFiles = files.Where(file => SupportedExts.Contains(Path.GetExtension(file).ToLower())).ToArray();
            if (supportedFiles.Length == 0) {
                _ = await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.unsupportedfile.message") + Path.GetExtension(files[0]),
                    ThemeManager.GetString("dialogs.unsupportedfile.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            string FirstExt = Path.GetExtension(supportedFiles[0]).ToLower();
            //If multiple project/audio files are dropped, open/import them all.
            if (ProjectExts.Contains(FirstExt) || AudioExts.Contains(FirstExt)) {
                var projectFiles = supportedFiles.Where(file => ProjectExts.Contains(Path.GetExtension(file).ToLower())).ToArray();
                viewModel.Page = 1;
                if (projectFiles.Length > 0) {
                    await HandleDroppedProjectFilesAsync(projectFiles);
                }
                var audioFiles = supportedFiles.Where(file => AudioExts.Contains(Path.GetExtension(file).ToLower())).ToArray();
                foreach (var audioFile in audioFiles) {
                    try {
                        viewModel.ImportAudio(audioFile);
                    } catch (Exception e) {
                        Log.Error(e, "Failed to import audio");
                        _ = await MessageBox.ShowError(this, new MessageCustomizableException("Failed to import audio", "<translate:errors.failed.importaudio>", e));
                    }
                }
                return;
            }
            // Otherwise, only one installer file is handled at a time.
            string file = supportedFiles[0];
            var ext = Path.GetExtension(file).ToLower();
            if (ext == ".zip" || ext == ".rar" || ext == ".uar") {
                try {
                    var setup = new SingerSetupDialog() {
                        DataContext = new SingerSetupViewModel() {
                            ArchiveFilePath = file,
                        },
                    };
                    _ = setup.ShowDialog(this);
                    if (setup.Position.Y < 0) {
                        setup.Position = setup.Position.WithY(0);
                    }
                } catch (Exception e) {
                    Log.Error(e, $"Failed to install singer {file}");
                    _ = await MessageBox.ShowError(this, new MessageCustomizableException($"Failed to install singer {file}", $"<translate:errors.failed.installsinger>: {file}", e));
                }
            } else if (ext == Core.Vogen.VogenSingerInstaller.FileExt) {
                Core.Vogen.VogenSingerInstaller.Install(file);
            } else if (ext == ".dll") {
                var result = await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.installdll.message") + file,
                    ThemeManager.GetString("dialogs.installdll.caption"),
                    MessageBox.MessageBoxButtons.OkCancel);
                if (result == MessageBox.MessageBoxResult.Ok) {
                    Core.Api.PhonemizerInstaller.Install(file);
                }
            } else if (ext == ".exe") {
                var setup = new ExeSetupDialog() {
                    DataContext = new ExeSetupViewModel(file)
                };
                _ = setup.ShowDialog(this);
                if (setup.Position.Y < 0) {
                    setup.Position = setup.Position.WithY(0);
                }
            } else if (ext == PackageManager.OudepExt) {
                var result = await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.installdependency.message") + file,
                    ThemeManager.GetString("dialogs.installdependency.caption"),
                    MessageBox.MessageBoxButtons.OkCancel);
                if (result == MessageBox.MessageBoxResult.Ok) {
                    try {
                        await PackageManager.Inst.InstallFromFileAsync(file);
                    } catch (Exception e) {
                        Log.Error(e, $"Failed to install dependency {file}");
                        _ = await MessageBox.ShowError(this, new MessageCustomizableException(
                            $"Failed to install dependency {file}",
                            $"<translate:errors.failed.installdependency>: {file}", e));
                    }
                }
            }
        }

        void OnPlayOrPause(object sender, RoutedEventArgs args) {
            PlayOrPause();
        }

        void PlayOrPause() {
            viewModel.PlaybackViewModel.PlayOrPause();
        }

        public void HScrollPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            hScroll.By(-TracksHScrollBar.SmallChange * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
        }

        public void VScrollPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            vScroll.By(-VScrollBar.SmallChange * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
        }

        public void TimelinePointerWheelChanged(object sender, PointerWheelEventArgs args) {
            var control = (Control)sender;
            var position = args.GetCurrentPoint((Visual)sender).Position;
            var size = control.Bounds.Size;
            position = position.WithX(position.X / size.Width).WithY(position.Y / size.Height);
            xZoom.By(position, 0.1 * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
        }

        public void ViewScalerPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            trackHeight.By(Math.Sign(args.Delta.Y) * ViewConstants.TrackHeightDelta, SmoothViewport.IsWheelStep(args.Delta.Y));
        }

        public void TimelinePointerPressed(object sender, PointerPressedEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (point.Properties.IsLeftButtonPressed) {
                var tempo = DocManager.Inst.Project.tempos.LastOrDefault(tempo =>
                    TracksTickBackground.HitTempoLabel(tempo, point.Position));
                if (tempo != null && args.KeyModifiers == KeyModifiers.None) {
                    StartBpmDrag(control, args, tempo);
                    return;
                }
                args.Pointer.Capture(control);
                viewModel.TracksViewModel.PointToLineTick(point.Position, out int left, out int right);
                viewModel.PlaybackViewModel.MovePlayPos(left);
            } else if (point.Properties.IsRightButtonPressed) {
                isSelectingRange = true;
                rangeSelectDragged = false;
                rangeSelectStartPoint = point.Position;
                viewModel.RefreshTimelineContextMenu(viewModel.TracksViewModel.PointToTick(point.Position));
            }
        }

        public void TimelinePointerMoved(object sender, PointerEventArgs args) {
            if (bpmPointer == args.Pointer) {
                OnBpmPointerMoved(sender, args);
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (point.Properties.IsLeftButtonPressed) {
                viewModel.TracksViewModel.PointToLineTick(point.Position, out int left, out int right);
                viewModel.PlaybackViewModel.MovePlayPos(left);
            } else if (point.Properties.IsRightButtonPressed && isSelectingRange) {
                double dx = Math.Abs(point.Position.X - rangeSelectStartPoint.X);
                if (dx >= RangeSelectThreshold) {
                    rangeSelectDragged = true;
                    UpdateRangeSelection(point.Position);
                }
            }
            Cursor = null;
        }

        public void TimelinePointerReleased(object sender, PointerReleasedEventArgs args) {
            if (bpmPointer == args.Pointer) {
                OnBpmPointerReleased(sender, args);
                return;
            }
            if (isSelectingRange && args.InitialPressMouseButton == MouseButton.Right) {
                isSelectingRange = false;
                var control = (Control)sender;
                var point = args.GetCurrentPoint(control);
                double dx = Math.Abs(point.Position.X - rangeSelectStartPoint.X);
                if (dx >= RangeSelectThreshold) {
                    rangeSelectDragged = true;
                    UpdateRangeSelection(point.Position);
                }
            }
            args.Pointer.Capture(null);
        }

        public void TimelineContextMenuOpening(object sender, CancelEventArgs args) {
            if (rangeSelectDragged) {
                rangeSelectDragged = false;
                args.Cancel = true;
            }
        }

        public void TimelineDoubleTapped(object sender, TappedEventArgs args) {
            DocManager.Inst.ExecuteCmd(new SetRangeSelectionNotification(0, 0));
        }

        private void UpdateRangeSelection(Point currentPoint) {
            var tracksVm = viewModel.TracksViewModel;
            tracksVm.PointToLineTick(rangeSelectStartPoint, out int startLeft, out int startRight);
            tracksVm.PointToLineTick(currentPoint, out int endLeft, out int endRight);
            int left = Math.Min(startLeft, endLeft);
            int right = Math.Max(startRight, endRight);
            DocManager.Inst.ExecuteCmd(new SetRangeSelectionNotification(left, right));
        }

        public void PartsCanvasPointerPressed(object sender, PointerPressedEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            var hitControl = control.InputHitTest(point.Position);
            if (partEditState != null) {
                return;
            }
            if (point.Properties.IsLeftButtonPressed) {
                if (args.KeyModifiers == cmdKey) {
                    partEditState = new PartSelectionEditState(control, viewModel, SelectionBox);
                    Cursor = ViewConstants.cursorCross;
                } else if (pianoRoll != null && control is PartsCanvas partsCanvas
                    && partsCanvas.HitPianoRollViewport(point.Position)
                    && pianoRoll.ViewModel?.NotesViewModel is { } notesVmForViewport) {
                    // The piano roll's view can span parts and the space between them.
                    partEditState = new PartViewportScrollState(control, viewModel, notesVmForViewport);
                    Cursor = ViewConstants.cursorHandGrab;
                } else if (hitControl == control) {
                    viewModel.TracksViewModel.DeselectParts();
                    var part = viewModel.TracksViewModel.MaybeAddPart(point.Position);
                    if (part != null) {
                        // Start moving right away
                        partEditState = new PartMoveEditState(control, viewModel, part);
                        Cursor = ViewConstants.cursorSizeAll;
                    }
                } else if (hitControl is PartControl partControl) {
                    bool fadein = false;
                    bool fadeout = false;
                    if (partControl.part is UWavePart && point.Position.Y < partControl.Bounds.Top + 6) {
                        var fadePos = partControl.Bounds.Left + partControl.FadeIn;
                        fadein = fadePos < point.Position.X && point.Position.X < fadePos + 6;
                        fadePos = partControl.Bounds.Left + partControl.FadeOut;
                        fadeout = fadePos - 6 < point.Position.X && point.Position.X < fadePos;
                    }
                    bool skip = point.Position.X < partControl.Bounds.Left + ViewConstants.ResizeMargin;
                    bool trim = point.Position.X > partControl.Bounds.Right - ViewConstants.ResizeMargin;
                    if (fadein) {
                        partEditState = new PartFadeInState(control, viewModel, (UWavePart)partControl.part);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else if (fadeout) {
                        partEditState = new PartFadeOutState(control, viewModel, (UWavePart)partControl.part);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else if (skip) {
                        partEditState = new PartResizeEditState(control, viewModel, partControl.part, true);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else if (trim) {
                        partEditState = new PartResizeEditState(control, viewModel, partControl.part);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else if (FindCoveredPartEdge(control, partControl, point.Position, out bool coveredStart) is PartControl covered) {
                        partEditState = new PartResizeEditState(control, viewModel, covered.part, coveredStart);
                        Cursor = ViewConstants.cursorSizeWE;
                    } else {
                        partEditState = new PartMoveEditState(control, viewModel, partControl.part);
                        Cursor = ViewConstants.cursorSizeAll;
                    }
                }
            } else if (point.Properties.IsRightButtonPressed) {
                if (hitControl is PartControl partControl) {
                    if (!viewModel.TracksViewModel.SelectedParts.Contains(partControl.part)) {
                        viewModel.TracksViewModel.DeselectParts();
                        viewModel.TracksViewModel.SelectPart(partControl.part);
                    }
                    if (PartsContextMenu != null && viewModel.TracksViewModel.SelectedParts.Count > 0) {
                        var menuArgs = new PartsContextMenuArgs {
                            Part = partControl.part,
                            CanCreateDoubleVocal = DoubleVocalGenerator.CanCreateDoubleVocal(
                                DocManager.Inst.Project, partControl.part),
                            PartDeleteCommand = viewModel.PartDeleteCommand,
                            PartGotoFileCommand = PartGotoFileCommand,
                            PartReplaceAudioCommand = PartReplaceAudioCommand,
                            PartRenameCommand = PartRenameCommand,
                            PartTranscribeCommand = PartTranscribeCommand,
                            PartMergeCommand = PartMergeCommand,
                            PartSplitCommand = PartSplitCommand
                        };
                        if (partControl.part is UVoicePart voicePart) {
                            menuArgs.PartApplyPitchMenuItems = DocManager.Inst.Project.parts
                                .OfType<UWavePart>()
                                .OrderBy(p => p.trackNo)
                                .ThenBy(p => p.position)
                                .Select(p => new MenuItemViewModel {
                                    Header = $"{DocManager.Inst.Project.tracks[p.trackNo].TrackName} - {p.DisplayName}",
                                    Command = ReactiveCommand.CreateFromTask(async () => await ApplyPitchFrom(voicePart, p))
                                })
                                .DefaultIfEmpty(new MenuItemViewModel {
                                    Header = ThemeManager.GetString("context.part.nopitchsource"),
                                    IsEnabled = false
                                })
                                .ToList();
                        }
                        PartsContextMenu.DataContext = menuArgs;
                        shouldOpenPartsContextMenu = true;
                    }
                } else {
                    viewModel.TracksViewModel.DeselectParts();
                }
            } else if (point.Properties.IsMiddleButtonPressed) {
                partEditState = new PartPanningState(control, viewModel);
                Cursor = ViewConstants.cursorHand;
            }
            if (partEditState != null) {
                partEditState.Begin(point.Pointer, point.Position);
                partEditState.Update(point.Pointer, point.Position);
            }
        }

        public void PartsCanvasPointerMoved(object sender, PointerEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (partEditState != null) {
                if (partEditState is PartViewportScrollState) {
                    Cursor = ViewConstants.cursorHandGrab;
                }
                partEditState.Update(point.Pointer, point.Position);
                return;
            }
            var hitControl = control.InputHitTest(point.Position);
            var partsCanvas = control as PartsCanvas;
            partsCanvas?.HoverPianoRollViewport(point.Position);
            if (pianoRoll != null && partsCanvas != null && partsCanvas.HitPianoRollViewport(point.Position)) {
                Cursor = ViewConstants.cursorHand;
            } else if (hitControl is PartControl partControl) {
                bool fadein = false;
                bool fadeout = false;
                if (partControl.part is UWavePart && point.Position.Y < partControl.Bounds.Top + 6) {
                    var fadePos = partControl.Bounds.Left + partControl.FadeIn;
                    fadein = fadePos < point.Position.X && point.Position.X < fadePos + 6;
                    fadePos = partControl.Bounds.Left + partControl.FadeOut;
                    fadeout = fadePos - 6 < point.Position.X && point.Position.X < fadePos;
                }
                bool skip = point.Position.X < partControl.Bounds.Left + ViewConstants.ResizeMargin;
                bool trim = point.Position.X > partControl.Bounds.Right - ViewConstants.ResizeMargin;
                if (fadein || fadeout) {
                    Cursor = ViewConstants.cursorHand;
                } else if (skip || trim || FindCoveredPartEdge(control, partControl, point.Position, out _) != null) {
                    Cursor = ViewConstants.cursorSizeWE;
                } else {
                    Cursor = null;
                }
            } else {
                Cursor = null;
            }
        }

        /// <summary>
        /// The part whose edge is at the point under the part on top there, so the edges of an
        /// overlapped part can still be dragged. Parts drawn higher up come first.
        /// </summary>
        static PartControl? FindCoveredPartEdge(Control canvas, PartControl top, Point point, out bool fromStart) {
            fromStart = false;
            if (canvas is not PartsCanvas partsCanvas) {
                return null;
            }
            foreach (var partControl in partsCanvas.PartsInDrawnOrder().Reverse()) {
                var bounds = partControl.Bounds;
                // A press on a selected part goes to the selection, as dragging the group, not to the
                // edge of a part under it that isn't selected.
                if (top.Selected && !partControl.Selected) {
                    continue;
                }
                if (partControl == top || !partControl.IsVisible
                    || point.Y < bounds.Top || point.Y >= bounds.Bottom
                    || point.X < bounds.Left || point.X > bounds.Right) {
                    continue;
                }
                if (point.X < bounds.Left + ViewConstants.ResizeMargin) {
                    fromStart = true;
                    return partControl;
                }
                if (point.X > bounds.Right - ViewConstants.ResizeMargin) {
                    return partControl;
                }
            }
            return null;
        }

        public void PartsCanvasPointerExited(object sender, PointerEventArgs args) {
            // The hover cursor is set on the window; reset it when leaving the canvas from a part edge,
            // otherwise it stays visible wherever nothing overrides it (e.g. around open popups).
            if (partEditState == null) {
                Cursor = null;
            }
            (sender as PartsCanvas)?.HoverPianoRollViewport(null);
        }

        public void PartsCanvasPointerReleased(object sender, PointerReleasedEventArgs args) {
            if (partEditState?.MouseButton != args.InitialPressMouseButton) {
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            partEditState.End(point.Pointer, point.Position);
            partEditState = null;
            Cursor = null;
        }

        public async void PartsCanvasDoubleTapped(object sender, TappedEventArgs args) {
            if (sender is not Canvas canvas) {
                return;
            }
            var control = canvas.InputHitTest(args.GetPosition(canvas));
            if (control is PartControl partControl && partControl.part is UVoicePart) {
                if (pianoRoll == null) {
                    LoadingWindow.BeginLoading(this);

                    var model = await Task.Run<PianoRollViewModel>(() => new PianoRollViewModel());

                    // Let's attach when needed to avoid startup slowdowns
                    pianoRoll = new PianoRoll(model) {
                        MainWindow = this
                    };

                    if (Preferences.Default.DetachPianoRoll) {
                        viewModel.ShowPianoRoll = false;
                        pianoRollWindow = new(pianoRoll);
                    } else {
                        PianoRollContainer.Content = pianoRoll;
                    }

                    await Task.Run(() =>
                        pianoRoll.InitializePianoRollWindowAsync()
                    );
                    LoadingWindow.EndLoading();

                    pianoRoll.ViewModel.PlaybackViewModel = viewModel.PlaybackViewModel;
                    pianoRoll.ViewModel.PianoRollFullscreen = viewModel.PianoRollFullscreen;
                }
                if (pianoRollWindow != null) {
                    pianoRollWindow.Show();
                    pianoRollWindow.Activate();
                } else {
                    viewModel.ShowPianoRoll = true;
                    pianoRoll.Focus();
                }
                int tick = viewModel.TracksViewModel.PointToTick(args.GetPosition(canvas));
                DocManager.Inst.ExecuteCmd(new LoadPartNotification(partControl.part, DocManager.Inst.Project, tick));
                pianoRoll.AttachExpressions();
            }
        }

        public void TogglePianoRollFullscreen() {
            SetPianoRollFullscreen(!viewModel.PianoRollFullscreen);
        }

        void SetupWorkspaceRowHeights() {
            void BeginSplitterDrag() {
                workspaceSplitterDragging = true;
            }

            void FinishSplitterDrag() {
                Dispatcher.UIThread.Post(() => {
                    SaveTracksPanelHeightFromGrid();
                    workspaceSplitterDragging = false;
                    ApplyTracksPanelHeight();
                    NotifyWorkspaceLayoutChanged();
                }, DispatcherPriority.Loaded);
            }

            PianoRollHeightSplitter.AddHandler(
                PointerPressedEvent,
                (_, _) => BeginSplitterDrag(),
                RoutingStrategies.Tunnel | RoutingStrategies.Bubble,
                true);
            PianoRollHeightSplitter.DragStarted += (_, _) => BeginSplitterDrag();
            PianoRollHeightSplitter.DragCompleted += (_, _) => FinishSplitterDrag();
            PianoRollHeightSplitter.PointerCaptureLost += (_, _) => {
                if (workspaceSplitterDragging) {
                    FinishSplitterDrag();
                }
            };

            Opened += (_, _) => TryInitializeTracksPanelHeight();

            SizeChanged += (_, _) => {
                if (workspaceSplitterDragging) {
                    return;
                }
                TryInitializeTracksPanelHeight();
                viewModel.ClampWorkspaceRowHeights(WorkspaceTracksGrid.Bounds.Height);
                ApplyTracksPanelHeight();
                NotifyWorkspaceLayoutChanged();
            };

            viewModel.WhenAnyValue(vm => vm.PianoRollFullscreen, vm => vm.ShowPianoRoll)
                .Subscribe(_ => {
                    TryInitializeTracksPanelHeight();
                    ApplyTracksPanelHeight();
                });
        }

        void TryInitializeTracksPanelHeight() {
            if (workspaceTracksHeightInitialized || viewModel.PianoRollFullscreen || !viewModel.ShowPianoRoll) {
                return;
            }
            double workspaceHeight = WorkspaceTracksGrid.Bounds.Height;
            if (workspaceHeight <= 0) {
                return;
            }
            const double fixedRows = 8 + 24;
            double available = workspaceHeight - fixedRows;
            if (available <= 0) {
                return;
            }
            viewModel.TracksPanelHeightPx = available * 0.25;
            workspaceTracksHeightInitialized = true;
        }

        void SaveTracksPanelHeightFromGrid() {
            if (viewModel.PianoRollFullscreen || WorkspaceTracksGrid.RowDefinitions.Count < 3) {
                return;
            }
            var tracksLength = WorkspaceTracksGrid.RowDefinitions[0].Height;
            if (tracksLength.IsAbsolute) {
                viewModel.TracksPanelHeightPx = Math.Max(viewModel.TracksRowMinHeight, tracksLength.Value);
            }
        }

        void ApplyTracksPanelHeight() {
            if (WorkspaceTracksGrid.RowDefinitions.Count < 3) {
                return;
            }
            if (workspaceSplitterDragging) {
                return;
            }
            if (viewModel.PianoRollFullscreen) {
                WorkspaceTracksGrid.RowDefinitions[0].Height = new GridLength(0);
                WorkspaceTracksGrid.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
                return;
            }
            // Detached / hidden piano roll: expand tracks to fill leftover space.
            // Leaving the previous absolute tracks height would leave empty area (#14).
            if (!viewModel.ShowPianoRoll) {
                WorkspaceTracksGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
                WorkspaceTracksGrid.RowDefinitions[2].Height = new GridLength(0);
                return;
            }
            if (!workspaceTracksHeightInitialized) {
                return;
            }
            WorkspaceTracksGrid.RowDefinitions[0].Height =
                new GridLength(viewModel.TracksPanelHeightPx, GridUnitType.Pixel);
            WorkspaceTracksGrid.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
        }

        static void NotifyWorkspaceLayoutChanged() {
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("Layout"));
        }

        public void SetPianoRollFullscreen(bool fullscreen) {
            if (Preferences.Default.DetachPianoRoll) {
                return;
            }
            if (fullscreen && pianoRoll == null) {
                return;
            }
            viewModel.PianoRollFullscreen = fullscreen;
            if (fullscreen) {
                viewModel.ShowPianoRoll = true;
            }
            if (pianoRoll != null) {
                pianoRoll.ViewModel.PianoRollFullscreen = fullscreen;
                pianoRoll.PianoRollFullscreenToggle.IsChecked = fullscreen;
                pianoRoll.NotifyDetachedLayoutChanged();
            }
            ApplyTracksPanelHeight();
            NotifyWorkspaceLayoutChanged();
        }

        public void SetPianoRollAttachment() {
            ApplyPianoRollAttachment(!Preferences.Default.DetachPianoRoll);
        }

        public void ApplyPianoRollAttachment(bool detach) {
            if (pianoRoll == null) {
                return;
            }
            if (viewModel.PianoRollFullscreen) {
                SetPianoRollFullscreen(false);
            }
            bool visuallyDetached = PianoRollContainer.Content == null && pianoRollWindow != null;
            if (Preferences.Default.DetachPianoRoll == detach && visuallyDetached == detach) {
                return;
            }
            if (!detach) {
                pianoRollWindow?.ForceClose();
                pianoRollWindow = null;
                PianoRollContainer.Content = pianoRoll;
                viewModel.ShowPianoRoll = true;
                Preferences.Default.DetachPianoRoll = false;
            } else {
                SaveTracksPanelHeightFromGrid();
                PianoRollContainer.Content = null;
                viewModel.ShowPianoRoll = false;
                if (pianoRollWindow == null) {
                    pianoRollWindow = new(pianoRoll);
                    pianoRollWindow.Show();
                }
                Preferences.Default.DetachPianoRoll = true;
            }
            Preferences.Save();
            pianoRoll?.NotifyDetachedLayoutChanged();
            NotifyWorkspaceLayoutChanged();
        }

        public void EnterTikTokMode() {
            if (pianoRoll == null) return;
            var prefs = Preferences.Default;
            tikTokSavedDetach = prefs.DetachPianoRoll;
            tikTokSavedWidth = prefs.PianorollWindowSize.Width;
            tikTokSavedHeight = prefs.PianorollWindowSize.Height;
            tikTokSavedX = prefs.PianorollWindowSize.PositionX ?? 0;
            tikTokSavedY = prefs.PianorollWindowSize.PositionY ?? 0;
            tikTokSavedWindowState = prefs.PianorollWindowSize.State;
            tikTokSavedModernPlayhead = prefs.UseModernPlayhead;
            tikTokSavedAutoScroll = prefs.PlaybackAutoScroll;
            tikTokSavedMargin = prefs.PlayPosMarkerMargin;
            tikTokStateWasSaved = true;

            if (!tikTokSavedDetach) {
                SetPianoRollAttachment();
            }
            if (pianoRollWindow != null) {
                pianoRollWindow.SetTikTokMode(true);
            }

            prefs.UseModernPlayhead = true;
            prefs.PlaybackAutoScroll = 1;
            prefs.PlayPosMarkerMargin = 0.5;
            MessageBus.Current.SendMessage(new NotesViewModel.PlayheadModeChangedEvent(true));
        }

        public void ExitTikTokMode() {
            if (pianoRoll == null) return;
            var prefs = Preferences.Default;
            prefs.UseModernPlayhead = tikTokSavedModernPlayhead;
            prefs.PlaybackAutoScroll = tikTokSavedAutoScroll;
            prefs.PlayPosMarkerMargin = tikTokSavedMargin;
            prefs.PianorollWindowSize.Set(tikTokSavedWidth, tikTokSavedHeight, tikTokSavedX, tikTokSavedY, tikTokSavedWindowState);
            Preferences.Save();

            if (pianoRollWindow != null) {
                pianoRollWindow.SetTikTokMode(false);
            }
            MessageBus.Current.SendMessage(new NotesViewModel.PlayheadModeChangedEvent(tikTokSavedModernPlayhead));

            if (!tikTokSavedDetach) {
                SetPianoRollAttachment();
            }
        }

        /// <summary>
        /// Restores preferences overwritten by TikTok mode and saves. Call when app is closing so TikTok settings are not persisted.
        /// </summary>
        private void RestoreTikTokPreferencesOnClose() {
            var prefs = Preferences.Default;
            prefs.DetachPianoRoll = tikTokSavedDetach;
            prefs.UseModernPlayhead = tikTokSavedModernPlayhead;
            prefs.PlaybackAutoScroll = tikTokSavedAutoScroll;
            prefs.PlayPosMarkerMargin = tikTokSavedMargin;
            Preferences.Save();
        }

        public void MainPagePointerWheelChanged(object sender, PointerWheelEventArgs args) {
            var delta = args.Delta;
            if (args.KeyModifiers == KeyModifiers.None || args.KeyModifiers == KeyModifiers.Shift) {
                if (args.KeyModifiers == KeyModifiers.Shift) {
                    delta = new Vector(delta.Y, delta.X);
                }
                if (delta.X != 0) {
                    hScroll.By(-TracksHScrollBar.SmallChange * delta.X, SmoothViewport.IsWheelStep(delta.X));
                }
                if (delta.Y != 0) {
                    vScroll.By(-VScrollBar.SmallChange * delta.Y, SmoothViewport.IsWheelStep(delta.Y));
                }
            } else if (args.KeyModifiers == KeyModifiers.Alt) {
                ViewScalerPointerWheelChanged(VScaler, args);
            } else if (args.KeyModifiers == cmdKey) {
                TimelinePointerWheelChanged(TimelineCanvas, args);
            }
            if (partEditState != null) {
                var point = args.GetCurrentPoint(partEditState.control);
                partEditState.Update(point.Pointer, point.Position);
            }
        }

        public void PartsContextMenuOpening(object sender, CancelEventArgs args) {
            if (shouldOpenPartsContextMenu) {
                shouldOpenPartsContextMenu = false;
            } else {
                args.Cancel = true;
            }
        }

        async Task ApplyPitchFrom(UVoicePart target, UWavePart source) {
            if (!RmvpeTranscriber.IsInstalled()) {
                await MessageBox.ShowInstallPrompt(
                    this,
                    ThemeManager.GetString("dialogs.transcribe.rmvpe.notfound"),
                    ThemeManager.GetString("dialogs.transcribe.caption"),
                    new InstallPromptOptions {
                        OfferPackageManager = true,
                    });
                return;
            }
            var project = DocManager.Inst.Project;
            if (!project.expressions.ContainsKey(Ustx.PITD)) {
                await MessageBox.Show(
                    this,
                    $"Expression '{Ustx.PITD}' not found.",
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            if (target.notes.Count == 0) {
                await MessageBox.Show(
                    this,
                    ThemeManager.GetString("lyrics.nonote"),
                    ThemeManager.GetString("errors.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }

            bool cancelled = false;
            using var cts = new CancellationTokenSource();
            MessageBox? msgbox = null;
            EventHandler? closedHandler = null;
            try {
                string text = ThemeManager.GetString("context.part.extractingpitch");
                msgbox = MessageBox.ShowModal(this, $"{text} {source.DisplayName}", text);
                closedHandler = (_, __) => {
                    cancelled = true;
                    cts.Cancel();
                };
                msgbox.Closed += closedHandler;

                double srcStartMs = project.timeAxis.TickPosToMsPos(source.position);
                double srcSkipMs = source.GetSkipMs(project);
                double targetStartMs = project.timeAxis.TickPosToMsPos(target.position);
                double targetEndMs = project.timeAxis.TickPosToMsPos(target.End);
                double targetDurMs = targetEndMs - targetStartMs;

                double startSrcFileMs = Math.Max(0, targetStartMs - srcStartMs + srcSkipMs - 1000);
                double endSrcFileMs = Math.Min(source.fileDurationMs, targetEndMs - srcStartMs + srcSkipMs + 1000);

                if (endSrcFileMs <= startSrcFileMs) {
                    await MessageBox.Show(
                        this,
                        ThemeManager.GetString("context.part.nopitchregion"),
                        ThemeManager.GetString("errors.caption"),
                        MessageBox.MessageBoxButtons.Ok);
                    return;
                }
                endSrcFileMs = Math.Max(0, endSrcFileMs);

                RmvpeResult? srcResult = await Task.Run(() => {
                    using var rmvpe = new RmvpeTranscriber();
                    using (cts.Token.Register(() => rmvpe.Interrupt())) {
                        if (cts.Token.IsCancellationRequested) {
                            return null;
                        }
                        return rmvpe.Infer(source, startSrcFileMs, endSrcFileMs);
                    }
                });

                if (srcResult != null && !cancelled) {
                    var frameMs = srcResult.TimeStepSeconds * 1000.0;
                    int targetFrames = (int)Math.Ceiling(targetDurMs / frameMs) + 1;
                    var targetMidi = new float[targetFrames];

                    for (int i = 0; i < targetFrames; i++) {
                        double currentTargetMs = i * frameMs;
                        double absMs = targetStartMs + currentTargetMs;
                        double srcFileMs = absMs - srcStartMs + srcSkipMs;

                        int srcIdx = (int)Math.Round((srcFileMs - startSrcFileMs) / frameMs);
                        if (srcIdx >= 0 && srcIdx < srcResult.MidiPitch.Length) {
                            targetMidi[i] = srcResult.MidiPitch[srcIdx];
                        } else {
                            targetMidi[i] = float.NaN;
                        }
                    }

                    if (targetMidi.All(float.IsNaN)) {
                        await Dispatcher.UIThread.InvokeAsync(() => MessageBox.Show(
                            this,
                            ThemeManager.GetString("context.part.nopitchdetected"),
                            ThemeManager.GetString("errors.caption"),
                            MessageBox.MessageBoxButtons.Ok));
                    } else {
                        var targetResult = new RmvpeResult {
                            TimeStepSeconds = srcResult.TimeStepSeconds,
                            MidiPitch = targetMidi
                        };

                        DocManager.Inst.StartUndoGroup("context.part.applypitch");
                        targetResult.ApplyToPart(project, target);
                        DocManager.Inst.EndUndoGroup();
                    }
                }
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            } finally {
                if (msgbox != null) {
                    if (closedHandler != null) {
                        msgbox.Closed -= closedHandler;
                    }
                    msgbox.Close();
                }
            }
        }

        public void PartsContextMenuClosing(object sender, CancelEventArgs args) {
            if (PartsContextMenu != null) {
                PartsContextMenu.DataContext = null;
            }
        }

        void OnPartGenerateHarmonies(object? sender, RoutedEventArgs e) {
            if (PartsContextMenu?.DataContext is PartsContextMenuArgs args && args.Part is UVoicePart voicePart) {
                ShowGenerateHarmonyDialog(voicePart, this);
            }
        }

        async void OnPartCreateDoubleVocal(object? sender, RoutedEventArgs e) {
            if (PartsContextMenu?.DataContext is PartsContextMenuArgs args && args.Part is UVoicePart voicePart) {
                await ShowCreateDoubleVocalDialog(voicePart, this);
            }
        }

        internal static async Task ShowCreateDoubleVocalDialog(UVoicePart sourcePart, Window? owner = null) {
            var host = owner
                ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            if (!DoubleVocalGenerator.CanCreateDoubleVocal(DocManager.Inst.Project, sourcePart)) {
                return;
            }
            var dialog = new CreateDoubleVocalDialog();
            bool? ok;
            if (host != null) {
                ok = await dialog.ShowDialog<bool?>(host);
            } else {
                dialog.Show();
                return;
            }
            if (ok != true || dialog.Result == null) {
                return;
            }
            await CreateDoubleVocalAsync(sourcePart, dialog.Result, host);
        }

        internal static async Task CreateDoubleVocalAsync(
            UVoicePart sourcePart,
            DoubleVocalOptions options,
            Window? owner = null) {
            options ??= new DoubleVocalOptions();
            int count = Math.Clamp(options.Count, 1, DoubleVocalGenerator.MaxDoubleCount);
            var host = owner
                ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            var project = DocManager.Inst.Project;
            if (!DoubleVocalGenerator.CanCreateDoubleVocal(project, sourcePart)) {
                return;
            }

            var cts = new CancellationTokenSource();
            MessageBox? progressBox = null;
            if (host != null) {
                progressBox = new MessageBox {
                    Title = ThemeManager.GetString("dialogs.doublevocal.running"),
                };
                progressBox.EnableProgress();
                progressBox.SetProgress(ThemeManager.GetString("dialogs.doublevocal.step.clone"), 0);
                var cancelBtn = new Button { Content = ThemeManager.GetString("button.cancel") };
                cancelBtn.Click += (_, __) => progressBox.Close();
                progressBox.Buttons.Children.Add(cancelBtn);
                progressBox.Closed += (_, __) => {
                    if (!cts.IsCancellationRequested) {
                        cts.Cancel();
                    }
                };
                _ = progressBox.ShowDialog(host);
            }

            void Report(string stepKey, double percent) {
                progressBox?.SetProgress(ThemeManager.GetString(stepKey), percent);
            }

            void ReportIndexed(string stepKey, int index, double localPercent) {
                double overall = ((index + localPercent / 100.0) / count) * 100.0;
                string label = ThemeManager.GetString(stepKey);
                if (count > 1) {
                    label = $"{label} ({index + 1}/{count})";
                }
                progressBox?.SetProgress(label, overall);
            }

            DocManager.Inst.StartUndoGroup("command.part.createdoublevocal", deferValidate: true);
            try {
                int insertAt = sourcePart.trackNo + 1;
                for (int i = 0; i < count; i++) {
                    cts.Token.ThrowIfCancellationRequested();

                    ReportIndexed("dialogs.doublevocal.step.clone", i, 5);
                    var cloned = DoubleVocalGenerator.CloneTrackAndPart(project, sourcePart, insertAt);
                    insertAt = cloned.trackNo + 1;

                    if (options.GeneratePitch && !DoubleVocalGenerator.SupportsPitchGeneration(project, cloned)) {
                        throw new InvalidOperationException("Current renderer doesn't support generating pitch curve");
                    }

                    if (options.NeedsPhonemes) {
                        ReportIndexed("dialogs.doublevocal.step.phonemes", i, 15);
                        DoubleVocalGenerator.RequestPhonemes(project, cloned);
                        await DoubleVocalGenerator.WaitForPhonemesAsync(
                            cloned, cts.Token, TimeSpan.FromMinutes(5));
                    }

                    if (options.RandomizePhonemeTimings || options.WarpPitchCurve || options.GeneratePitch) {
                        ReportIndexed("dialogs.doublevocal.step.timings", i, 35);
                        DoubleVocalGenerator.ApplyTimingAndExpression(project, cloned, options);
                    }

                    if (options.GeneratePitch) {
                        ReportIndexed("dialogs.doublevocal.step.phrases", i, 45);
                        await DoubleVocalGenerator.WaitForPhrasesAsync(
                            cloned, cts.Token, TimeSpan.FromMinutes(2));

                        if (cloned.renderPhrases.Count == 0) {
                            throw new InvalidOperationException("No render phrases available for pitch generation.");
                        }

                        ReportIndexed("dialogs.doublevocal.step.pitch", i, 50);
                        var pitchName = ThemeManager.GetString("dialogs.doublevocal.step.pitch");
                        if (count > 1) {
                            pitchName = $"{pitchName} ({i + 1}/{count})";
                        }
                        List<(int x, int y)> generated = await Task.Run(() =>
                            DoubleVocalGenerator.CollectGeneratedPitchPoints(
                                project, cloned,
                                (current, total) => {
                                    double frac = total <= 0 ? 1 : (double)current / total;
                                    double local = 50 + frac * 45;
                                    double overall = ((i + local / 100.0) / count) * 100.0;
                                    progressBox?.SetProgress(
                                        $"{pitchName} ({current}/{total})",
                                        overall);
                                },
                                cts.Token),
                            cts.Token);

                        cts.Token.ThrowIfCancellationRequested();
                        if (generated.Count == 0) {
                            throw new InvalidOperationException("Pitch generation produced no curve points.");
                        }

                        ReportIndexed("dialogs.doublevocal.step.apply", i, 97);
                        DoubleVocalGenerator.ApplyAdditivePitch(project, cloned, generated);
                    }
                }

                DocManager.Inst.EndUndoGroup();
                Report("dialogs.doublevocal.step.done", 100);
            } catch (OperationCanceledException) {
                DocManager.Inst.RollBackUndoGroup();
            } catch (Exception ex) {
                DocManager.Inst.RollBackUndoGroup();
                Log.Error(ex, "Failed to create double vocal");
                if (ex is InvalidOperationException &&
                    ex.Message.Contains("doesn't support generating pitch", StringComparison.Ordinal)) {
                    var e = new MessageCustomizableException(
                        "Current renderer doesn't support generating pitch curve",
                        "<translate:errors.editing.autopitch.unsupported>",
                        ex);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                } else {
                    var customEx = new MessageCustomizableException(
                        "Failed to create double vocal",
                        "<translate:errors.failed.runeditingmacro>",
                        ex);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                }
            } finally {
                if (progressBox != null) {
                    try {
                        progressBox.Close();
                    } catch {
                        // ignored
                    }
                }
            }
        }

        internal static void ShowGenerateHarmonyDialog(UVoicePart voicePart, Window? owner = null) {
            var dialog = new GenerateHarmonyDialog(voicePart);
            var host = owner ?? (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            if (host != null) {
                dialog.ShowDialog(host);
            } else {
                dialog.Show();
            }
        }

        void RenamePart(UPart part) {
            var dialog = new TypeInDialog();
            dialog.Title = ThemeManager.GetString("context.part.rename");
            dialog.SetText(part.name);
            dialog.onFinish = name => {
                if (!string.IsNullOrWhiteSpace(name) && name != part.name) {
                    if (!string.IsNullOrWhiteSpace(name) && name != part.name) {
                        DocManager.Inst.StartUndoGroup("command.part.edit");
                        DocManager.Inst.ExecuteCmd(new RenamePartCommand(DocManager.Inst.Project, part, name));
                        DocManager.Inst.EndUndoGroup();
                    }
                }
            };
            dialog.ShowDialog(this);
        }

        void GotoFile(UPart part) {
            //View the location of the audio file in explorer if the part is a wave part
            if (part is UWavePart wavePart) {
                try {
                    OS.GotoFile(wavePart.FilePath);
                } catch (Exception e) {
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                }
            }
        }

        async void ReplaceAudio(UPart part) {
            var file = await FilePicker.OpenFileAboutProject(
                this, "context.part.replaceaudio", FilePicker.AudioFiles);
            if (file == null) {
                return;
            }
            UWavePart newPart = new UWavePart() {
                FilePath = file,
                trackNo = part.trackNo,
                position = part.position
            };
            newPart.Load(DocManager.Inst.Project);
            DocManager.Inst.StartUndoGroup("command.import.audio");
            DocManager.Inst.ExecuteCmd(new ReplacePartCommand(DocManager.Inst.Project, part, newPart));
            DocManager.Inst.EndUndoGroup();
        }

        async void Transcribe(UPart part) {
            //Convert audio to notes
            if (part is UWavePart wavePart) {
                // Show algorithm selection dialog first
                var transcribeVm = new TranscribeViewModel();
                if (transcribeVm.NoneAvailable) {
                    await MessageBox.ShowInstallPrompt(this,
                        String.Format(ThemeManager.GetString("dialogs.transcribe.allnotfound"),
                            Game.DownloadUrl),
                        ThemeManager.GetString("dialogs.transcribe.caption"),
                        new InstallPromptOptions {
                            OfferPackageManager = true,
                            DownloadUrl = Game.DownloadUrl,
                        });
                    return;
                }
                var transcribeDialog = new TranscribeDialog { DataContext = transcribeVm };
                await transcribeDialog.ShowDialog(this);
                if (!transcribeDialog.Confirmed) {
                    return;
                }

                using var cts = new CancellationTokenSource();
                MessageBox? msgbox = null;
                EventHandler? closedHandler = null;
                try {
                    string midiText = ThemeManager.GetString("context.part.transcribing");
                    string pitchText =  ThemeManager.GetString("context.part.extractingpitch");
                    msgbox = MessageBox.ShowModal(this, $"{midiText} {part.name}", midiText);
                    closedHandler = (_, __) => {
                        cts.Cancel();
                    };
                    msgbox.Closed += closedHandler;
                    Func<bool> confirmLongChunk = () => {
                        return Dispatcher.UIThread.InvokeAsync(async () => {
                            var result = await MessageBox.Show(
                                this,
                                ThemeManager.GetString("dialogs.transcribe.longchunk.message"),
                                ThemeManager.GetString("dialogs.transcribe.caption"),
                                MessageBox.MessageBoxButtons.YesNo);
                            return result == MessageBox.MessageBoxResult.Yes;
                        }).GetAwaiter().GetResult();
                    };
                    // Run the transcription once. If it fails because GAME or RMVPE is not
                    // installed, offer to install it and run once more; never loop further.
                    Exception? lastError = null;
                    for (int attempt = 0; attempt < 2; ++attempt) {
                        try {
                            await RunTranscribe(wavePart, transcribeVm, cts, confirmLongChunk, midiText, pitchText, part.name, msgbox);
                            lastError = null;
                            break;
                        } catch (Exception e) {
                            if (cts.Token.IsCancellationRequested) {
                                return;
                            }
                            var missing = MissingPackageException.Collect(e);
                            if (attempt == 0 && missing.Count > 0) {
                                await PackageInstallPrompt.EnsureInstalledAsync(this, missing, afterFailure: true);
                                continue;
                            }
                            lastError = e;
                            break;
                        }
                    }
                    if (lastError != null) {
                        Log.Error(lastError, $"Failed to transcribe part {part.name}");
                        _ = MessageBox.ShowError(this, lastError);
                    }
                } finally {
                    if (msgbox != null) {
                        if (closedHandler != null) {
                            msgbox.Closed -= closedHandler;
                        }
                        msgbox.Close();
                    }
                }
            }
        }

        /// <summary>Runs one transcription pass. Throws on cancellation or a missing GAME/RMVPE package.</summary>
        async Task RunTranscribe(UWavePart wavePart, TranscribeViewModel transcribeVm, CancellationTokenSource cts,
                Func<bool> confirmLongChunk, string midiText, string pitchText, string partName, MessageBox? msgbox) {
            UVoicePart? voicePart;
            if (transcribeVm.SelectedAlgorithm == TranscribeAlgorithm.SOME) {
                voicePart = await Task.Run(() => {
                    using (var some = new Some()) {
                        using (cts.Token.Register(() => some.Interrupt())) {
                            if (cts.Token.IsCancellationRequested) {
                                return null;
                            }
                            return some.Transcribe(DocManager.Inst.Project, wavePart,
                                null, null,
                                confirmLongChunk,
                                (processedS, totalS) => {
                                    msgbox?.SetText(string.Format("{0} {1}\n{2}s / {3}s", midiText, partName, processedS, totalS));
                                });
                        }
                    }
                });
            } else {
                var gameOptions = transcribeVm.BuildGameOptions();
                var batchingStrategy = transcribeVm.BuildBatchingStrategy();
                voicePart = await Task.Run(() => {
                    using (var game = new Game()) {
                        using (cts.Token.Register(() => game.Interrupt())) {
                            if (cts.Token.IsCancellationRequested) {
                                return null;
                            }
                            return game.Transcribe(DocManager.Inst.Project, wavePart,
                                gameOptions, batchingStrategy,
                                confirmLongChunk,
                                (processedS, totalS) => {
                                    msgbox?.SetText(string.Format("{0} {1}\n{2}s / {3}s", midiText, partName, processedS, totalS));
                                });
                        }
                    }
                });
            }
            RmvpeResult? rmvpeResult = null;
            if (voicePart != null && transcribeVm.PredictPitd) {
                msgbox?.SetText($"{pitchText} {partName}");
                rmvpeResult = await Task.Run(() => {
                    using var rmvpe = new RmvpeTranscriber();
                    using (cts.Token.Register(() => rmvpe.Interrupt())) {
                        if (cts.Token.IsCancellationRequested) {
                            return null;
                        }
                        return rmvpe.Infer(wavePart);
                    }
                });
            }
            if (voicePart != null) {
                var project = DocManager.Inst.Project;
                var track = new UTrack(project);
                track.TrackNo = project.tracks.Count;
                voicePart.trackNo = track.TrackNo;
                DocManager.Inst.StartUndoGroup("command.part.transcribe");
                DocManager.Inst.ExecuteCmd(new AddTrackCommand(project, track));
                DocManager.Inst.ExecuteCmd(new AddPartCommand(project, voicePart));
                if (rmvpeResult != null) {
                    var wavePosMs = project.timeAxis.TickPosToMsPos(wavePart.position);
                    var voicePosMs = project.timeAxis.TickPosToMsPos(voicePart.position);
                    var skipMs = wavePart.GetSkipMs(project);
                    rmvpeResult.ApplyToPart(project, voicePart, wavePosMs - voicePosMs - skipMs);
                }
                DocManager.Inst.EndUndoGroup();
            }
        }

        public async void OnWelcomeRecovery(object sender, RoutedEventArgs args) {
            try {
                await OpenProjectWithVersionPromptAsync(new[] { viewModel.RecoveryPath });
                viewModel.Page = 1;
            } catch (Exception e) {
                Log.Error(e, "Failed to open recovery project");
                _ = await MessageBox.ShowError(this, new MessageCustomizableException(
                    "Failed to open file", "<translate:errors.failed.openfile>", e));
            }
        }

        void MergePart(UPart part) {
            List<UPart> selectedParts = viewModel.TracksViewModel.SelectedParts;
            if (!selectedParts.All(p => p.trackNo.Equals(part.trackNo))) {
                _ = MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.merge.multitracks"),
                    ThemeManager.GetString("dialogs.merge.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            if (selectedParts.Count() <= 1) { return; }
            List<UVoicePart> voiceParts = [];
            foreach (UPart p in selectedParts) {
                if (p is UVoicePart vp) {
                    voiceParts.Add(vp);
                } else {
                    return;
                }
            }
            UVoicePart mergedPart = voiceParts.Aggregate((merging, nextup) => {
                string newComment = merging.comment + nextup.comment; // Not sure how comments are used
                var (leftPart, rightPart) = (merging.position < nextup.position) ? (merging, nextup) : (nextup, merging);
                int newPosition = leftPart.position;
                int newDuration = Math.Max(leftPart.End, rightPart.End) - newPosition;
                int deltaPos = rightPart.position - leftPart.position;
                UVoicePart shiftPart = new UVoicePart();
                foreach (var note in rightPart.notes) {
                    UNote shiftNote = note.Clone();
                    shiftNote.position += deltaPos;
                    shiftPart.notes.Add(shiftNote);
                }
                foreach (var curve in rightPart.curves) {
                    UCurve shiftCurve = curve.Clone();
                    for (var i = 0; i < shiftCurve.xs.Count; i++) {
                        shiftCurve.xs[i] += deltaPos;
                    }
                    shiftPart.curves.Add(shiftCurve);
                }
                SortedSet<UNote> newNotes = [.. leftPart.notes, .. shiftPart.notes];
                List<UCurve> newCurves = UCurve.MergeCurves(leftPart.curves, shiftPart.curves);
                return new UVoicePart() {
                    name = part.name,
                    comment = newComment,
                    trackNo = part.trackNo,
                    position = newPosition,
                    notes = newNotes,
                    curves = newCurves,
                    Duration = newDuration,
                };
            });
            ValidateOptions options = new ValidateOptions() {
                SkipTiming = true,
                Part = mergedPart,
                SkipPhoneme = false,
                SkipPhonemizer = false
            };
            mergedPart.Validate(options, DocManager.Inst.Project, DocManager.Inst.Project.tracks[part.trackNo]);
            DocManager.Inst.StartUndoGroup("command.part.edit");
            for (int i = selectedParts.Count - 1; i >= 0; i--) {
                // The index will shift by removing a part on each loop
                // Workaround by removing backwards from the largest index and going down
                DocManager.Inst.ExecuteCmd(new RemovePartCommand(DocManager.Inst.Project, selectedParts[i]));
            }
            DocManager.Inst.ExecuteCmd(new AddPartCommand(DocManager.Inst.Project, mergedPart));
            DocManager.Inst.EndUndoGroup();
        }
        async Task SplitPart(UPart part) {
            int tick = DocManager.Inst.playPosTick;
            if (part.position >= tick || part.End <= tick) return;
            if (part is not UVoicePart vp) return;
            var notesInTheWay = vp.notes.Where(n => (n.position < tick - vp.position) && (n.End > tick - vp.position));
            if (notesInTheWay.Any()) {
                var res = await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.splitpart.intheway"),
                    ThemeManager.GetString("dialogs.splitpart.caption"),
                    MessageBox.MessageBoxButtons.YesNo);
                if (res == MessageBox.MessageBoxResult.No) { return; }
                do {
                    tick = vp.position + notesInTheWay.Max(n => n.End);
                    notesInTheWay = vp.notes.Where(n => (n.position < tick - vp.position) && (n.End > tick - vp.position));
                } while (notesInTheWay.Any());
            }

            static SortedSet<UNote> GetNotes(IEnumerable<UNote> notes, int relTick, bool after) => after
                ? [.. notes.Where(n => n.position >= relTick).Select(n => { var m = n.Clone(); m.position -= relTick; return m; })]
                : [.. notes.Where(n => n.position < relTick).Select(n => n.Clone())];
            static List<UCurve> GetCurves(IEnumerable<UCurve> curves, int relTick, bool after) =>
                curves.Select(c => {
                    var cloned = c.Clone();
                    var zipped = cloned.xs.Zip(cloned.ys, (x, y) => (x, y));
                    var filtered = after
                        ? zipped.Where(z => z.x >= relTick).Select(z => (x: z.x - relTick, z.y))
                        : zipped.Where(z => z.x < relTick);
                    cloned.xs = [.. filtered.Select(z => z.x)];
                    cloned.ys = [.. filtered.Select(z => z.y)];
                    return cloned;
                }).ToList();

            var notesAfter = GetNotes(vp.notes, tick - vp.position, after: true);
            var notesBefore = GetNotes(vp.notes, tick - vp.position, after: false);
            var curvesAfter = GetCurves(vp.curves, tick - vp.position, after: true);
            var curvesBefore = GetCurves(vp.curves, tick - vp.position, after: false);

            var firstPart = new UVoicePart {
                name = vp.name + "-1",
                comment = vp.comment,
                trackNo = vp.trackNo,
                position = vp.position,
                notes = notesBefore,
                curves = curvesBefore,
                Duration = tick - vp.position
            };
            var secondPart = new UVoicePart {
                name = vp.name + "-2",
                comment = vp.comment,
                trackNo = vp.trackNo,
                position = tick,
                notes = notesAfter,
                curves = curvesAfter,
                Duration = vp.End - tick
            };

            DocManager.Inst.StartUndoGroup();
            DocManager.Inst.ExecuteCmd(new RemovePartCommand(DocManager.Inst.Project, vp));
            DocManager.Inst.ExecuteCmd(new AddPartCommand(DocManager.Inst.Project, firstPart));
            DocManager.Inst.ExecuteCmd(new AddPartCommand(DocManager.Inst.Project, secondPart));
            DocManager.Inst.EndUndoGroup();
        }
        public async void OnWelcomeRecent(object sender, PointerPressedEventArgs args) {
            if (sender is StackPanel panel &&
                panel.DataContext is RecentFileInfo fileInfo) {
                if (!DocManager.Inst.ChangesSaved && !await AskIfSaveAndContinue()) {
                    return;
                }
                viewModel.OpenRecent(fileInfo.PathName);
            }
        }

        public async void OnWelcomeTemplate(object sender, PointerPressedEventArgs args) {
            if (sender is StackPanel panel &&
                panel.DataContext is RecentFileInfo fileInfo) {
                if (!DocManager.Inst.ChangesSaved && !await AskIfSaveAndContinue()) {
                    return;
                }
                viewModel.OpenTemplate(fileInfo.PathName);
            }
        }

        async void ValidateTracksVoiceColor() {
            DocManager.Inst.StartUndoGroup("command.track.remapvc");
            foreach (var track in DocManager.Inst.Project.tracks) {
                if (track.ValidateVoiceColor(out var oldColors, out var newColors)) {
                    await VoiceColorRemappingAsync(track, oldColors, newColors);
                }
                await RemapImportedVocalModesAsync(track);
            }
            DocManager.Inst.EndUndoGroup();
        }

        async Task RemapImportedVocalModesAsync(UTrack track) {
            if (track.Singer?.SingerType != USingerType.DiffSinger) return;
            track.Singer.EnsureLoaded();
            if (!track.Singer.Loaded) return;
            var parts = DocManager.Inst.Project.parts.Where(p => p.trackNo == track.TrackNo && p is UVoicePart).Cast<UVoicePart>().ToArray();
            var modes = parts.SelectMany(p => p.curves)
                .Where(track.IsImportedVocalModeCurve)
                .Select(c => c.descriptor.name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (modes.Length == 0) return;

            var oldModes = new[] { "" }.Concat(modes).ToArray();
            var colors = track.Singer.Subbanks.Select(s => s.Color).ToArray();
            var dialog = new VoiceColorMappingDialog { DataContext = new VoiceColorMappingViewModel(oldModes, colors, track.TrackName) };
            await dialog.ShowDialog(this);
            if (!dialog.Apply) return;

            foreach (var mapping in ((VoiceColorMappingViewModel)dialog.DataContext).ColorMappings.Where(m => m.OldIndex > 0 && m.SelectedIndex > 0)) {
                var sourceName = modes[mapping.OldIndex - 1];
                var sourceDescriptor = DocManager.Inst.Project.expressions.Values.FirstOrDefault(d => d.name.Equals(sourceName, StringComparison.OrdinalIgnoreCase));
                if (sourceDescriptor == null) continue;
                string targetAbbr = $"cl{mapping.SelectedIndex:D2}";
                if (!DocManager.Inst.Project.expressions.TryGetValue(targetAbbr, out var targetDescriptor)) {
                    targetDescriptor = new UExpressionDescriptor($"voice color {colors[mapping.SelectedIndex]}", targetAbbr, 0, 100, 0) { type = UExpressionType.Curve };
                    DocManager.Inst.Project.RegisterExpression(targetDescriptor);
                }
                foreach (var part in parts) {
                    var source = part.curves.FirstOrDefault(c => c.abbr == sourceDescriptor.abbr);
                    if (source == null || part.curves.Any(c => c.abbr == targetAbbr)) continue;
                    part.curves.Add(new UCurve(targetDescriptor) { xs = source.xs.ToList(), ys = source.ys.Select(y => Math.Clamp(y <= 1 ? y * 100 : y, 0, 100)).ToList() });
                }
            }
        }

        async Task VoiceColorRemappingAsync(UTrack track, string[] oldColors, string[] newColors) {
            var parts = DocManager.Inst.Project.parts
                .Where(part => part.trackNo == track.TrackNo && part is UVoicePart)
                .Cast<UVoicePart>()
                .Where(vpart => vpart.notes.Count > 0);
            if (parts.Any()) {
                var dialog = new VoiceColorMappingDialog();
                VoiceColorMappingViewModel vm = new VoiceColorMappingViewModel(oldColors, newColors, track.TrackName);
                dialog.DataContext = vm;
                await dialog.ShowDialog(this);

                if (dialog.Apply) {
                    SetVoiceColorRemapping(track, parts, vm);
                }
            }
        }
        void VoiceColorRemapping(UTrack track, string[] oldColors, string[] newColors, bool manually = false) {
            var parts = DocManager.Inst.Project.parts
                .Where(part => part.trackNo == track.TrackNo && part is UVoicePart)
                .Cast<UVoicePart>()
                .Where(vpart => vpart.notes.Count > 0);
            if (parts.Any()) {
                var dialog = new VoiceColorMappingDialog();
                VoiceColorMappingViewModel vm = new VoiceColorMappingViewModel(oldColors, newColors, track.TrackName);
                dialog.DataContext = vm;
                dialog.onFinish = () => {
                    DocManager.Inst.StartUndoGroup("command.track.remapvc");
                    SetVoiceColorRemapping(track, parts, vm);
                    DocManager.Inst.EndUndoGroup();
                };
                dialog.ShowDialog(this);
            } else if (manually) {
                MessageBox.Show(this, ThemeManager.GetString("lyrics.nonote"), ThemeManager.GetString("errors.caption"), MessageBox.MessageBoxButtons.Ok);
            }
        }
        void SetVoiceColorRemapping(UTrack track, IEnumerable<UVoicePart> parts, VoiceColorMappingViewModel vm) {
            foreach (var part in parts) {
                foreach (var phoneme in part.phonemes) {
                    var tuple = phoneme.GetExpression(DocManager.Inst.Project, track, Ustx.CLR);
                    if (vm.ColorMappings.Any(m => m.OldIndex == tuple.Item1)) {
                        var mapping = vm.ColorMappings.First(m => m.OldIndex == tuple.Item1);
                        if (mapping.OldIndex != mapping.SelectedIndex) {
                            if (mapping.SelectedIndex == 0) {
                                DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(DocManager.Inst.Project, track, part, phoneme, Ustx.CLR, null));
                            } else {
                                DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(DocManager.Inst.Project, track, part, phoneme, Ustx.CLR, mapping.SelectedIndex));
                            }
                        }
                    } else {
                        DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(DocManager.Inst.Project, track, part, phoneme, Ustx.CLR, null));
                    }
                }
            }
        }

        public void WindowClosing(object? sender, WindowClosingEventArgs e) {
            if (forceClose || DocManager.Inst.ChangesSaved) {
                if (pianoRoll?.ViewModel.IsTikTokMode == true && tikTokStateWasSaved) {
                    RestoreTikTokPreferencesOnClose();
                    pianoRoll.ViewModel.IsTikTokMode = false;
                }
                if (Preferences.Default.ClearCacheOnQuit) {
                    Log.Information("Clearing cache...");
                    PathManager.Inst.ClearCache();
                    Log.Information("Cache cleared.");
                }
                PlaybackManager.Inst.StopPlayback();
                Preferences.Default.MainWindowSize.Set(Width, Height, Position.X, Position.Y, (int)WindowState);
                Preferences.Default.RecoveryPath = string.Empty;
                Preferences.Save();
                return;
            }
            e.Cancel = true;
            AskIfSaveAndContinue().ContinueWith(t => {
                if (!t.Result) {
                    return;
                }
                pianoRollWindow?.Close();
                forceClose = true;
                Close();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        async Task<bool?> AskOpenOrImportDroppedProjectAsync() {
            if (DocManager.Inst.Project.parts.Count == 0) {
                return true;
            }
            var result = await MessageBox.Show(
                this,
                ThemeManager.GetString("dialogs.dropproject.message"),
                ThemeManager.GetString("dialogs.dropproject.caption"),
                MessageBox.MessageBoxButtons.DropProjectOpenImportCancel);
            return result switch {
                MessageBox.MessageBoxResult.Yes => true,
                MessageBox.MessageBoxResult.No => false,
                _ => null,
            };
        }

        static bool ContainsSvpFile(string[] files) =>
            files.Any(f => Path.GetExtension(f).Equals(".svp", StringComparison.OrdinalIgnoreCase));

        async Task<ProjectImportOptions?> PromptSvpImportOptionsAsync(string[] files) {
            if (!ContainsSvpFile(files)) {
                return null;
            }
            return await ImportProjectDialog.ShowAsync(this, Path.GetFileName(files.First(f =>
                Path.GetExtension(f).Equals(".svp", StringComparison.OrdinalIgnoreCase))));
        }

        async Task ImportProjectFilesAsync(string[] files) {
            ProjectImportOptions? svpOptions = null;
            if (ContainsSvpFile(files)) {
                svpOptions = await PromptSvpImportOptionsAsync(files);
                if (svpOptions == null) {
                    return;
                }
            }
            // Always open/adapt any ustx_version; warn after if it differed.
            UProject[] loaded = Formats.ReadProjects(files, svpOptions, forceOpenNewer: true);
            if (loaded.Length == 0) {
                return;
            }
            var mismatch = loaded.FirstOrDefault(p =>
                p.openedFromUstxVersion is Version from && from != Ustx.kUstxVersion);
            if (mismatch?.openedFromUstxVersion is Version fromVer) {
                await MessageBox.Show(
                    this,
                    string.Format(
                        ThemeManager.GetString("dialogs.project.versionmismatch.message"),
                        fromVer,
                        Ustx.kUstxVersion,
                        mismatch.FilePath ?? string.Empty),
                    ThemeManager.GetString("dialogs.project.versionmismatch.caption"),
                    MessageBox.MessageBoxButtons.Ok);
            }
            bool? importTempoOverride = svpOptions != null ? svpOptions.ImportTempo : null;
            await ImportProjectsAsync(loaded, importTempoOverride);
        }

        async Task ImportProjectsAsync(UProject[] loadedProjects, bool? importTempoOverride = null) {
            if (loadedProjects == null || loadedProjects.Length == 0) {
                return;
            }
            bool importTempo = importTempoOverride ?? DocManager.Inst.Project.parts.Count == 0;
            if (importTempoOverride == null && !importTempo && loadedProjects[0].tempos.Count > 0) {
                var tempoString = string.Join("\n",
                    loadedProjects[0].tempos
                        .Select(tempo => $"position: {tempo.position}, tempo: {tempo.bpm}")
                    );
                var result = await MessageBox.Show(
                    this,
                    ThemeManager.GetString("dialogs.importtracks.importtempo") + "\n" + tempoString,
                    ThemeManager.GetString("dialogs.importtracks.caption"),
                    MessageBox.MessageBoxButtons.YesNo);
                importTempo = result == MessageBox.MessageBoxResult.Yes;
            }
            viewModel.ImportTracks(loadedProjects, importTempo);
            ValidateTracksVoiceColor();
        }

        async Task HandleDroppedProjectFilesAsync(string[] projectFiles) {
            bool? openProject = await AskOpenOrImportDroppedProjectAsync();
            if (openProject == null) {
                return;
            }
            if (openProject.Value) {
                if (!DocManager.Inst.ChangesSaved && !await AskIfSaveAndContinue()) {
                    return;
                }
                try {
                    var importOptions = await PromptSvpImportOptionsAsync(projectFiles);
                    if (ContainsSvpFile(projectFiles) && importOptions == null) {
                        return;
                    }
                    await OpenProjectWithVersionPromptAsync(projectFiles, importOptions);
                } catch (Exception e) {
                    Log.Error(e, "Failed to open dropped project");
                    _ = await MessageBox.ShowError(this, new MessageCustomizableException("Failed to open file", "<translate:errors.failed.openfile>", e));
                }
                return;
            }
            try {
                await ImportProjectFilesAsync(projectFiles);
            } catch (Exception e) {
                Log.Error(e, "Failed to import project");
                _ = await MessageBox.ShowError(this, new MessageCustomizableException("Failed to import files", "<translate:errors.failed.importfiles>", e));
            }
        }

        private async Task<bool> AskIfSaveAndContinue() {
            var result = await MessageBox.Show(
                this,
                ThemeManager.GetString("dialogs.exitsave.message"),
                ThemeManager.GetString("dialogs.exitsave.caption"),
                MessageBox.MessageBoxButtons.YesNoCancel);
            switch (result) {
                case MessageBox.MessageBoxResult.Yes:
                    await Save();
                    goto case MessageBox.MessageBoxResult.No;
                case MessageBox.MessageBoxResult.No:
                    return true; // Continue.
                default:
                    return false; // Cancel.
            }
        }

        /// <summary>
        /// Opens a project. Any ustx_version is accepted and adapted; a warning
        /// dialog is shown after load when the file version differed.
        /// </summary>
        async Task OpenProjectWithVersionPromptAsync(
                string[] files,
                ProjectImportOptions? importOptions = null) {
            try {
                await viewModel.OpenProject(files, importOptions);
            } catch (Exception e) {
                Log.Error(e, "Failed to open project");
                _ = await MessageBox.ShowError(this, new MessageCustomizableException(
                    "Failed to open file",
                    "<translate:errors.failed.openfile>",
                    e));
            }
        }

        async Task PromptOpenNewerProjectAsync(
                ProjectVersionTooNewException tooNew,
                ProjectImportOptions? importOptions = null) {
            // Legacy path: older builds threw ProjectVersionTooNewException.
            // Current Load never throws for version — open and let OpenProject warn.
            try {
                await viewModel.OpenProject(new[] { tooNew.FilePath }, importOptions, forceOpenNewer: true);
                viewModel.Page = 1;
            } catch (Exception e) {
                Log.Error(e, "Failed to open project {Path}", tooNew.FilePath);
                _ = await MessageBox.ShowError(this, new MessageCustomizableException(
                    $"Failed to open file {tooNew.FilePath}",
                    $"<translate:errors.failed.openfile>: {tooNew.FilePath}",
                    e));
            }
        }

        static bool TryGetProjectVersionTooNew(Exception? e, out ProjectVersionTooNewException? tooNew) {
            tooNew = null;
            while (e != null) {
                if (e is ProjectVersionTooNewException found) {
                    tooNew = found;
                    return true;
                }
                if (e is MessageCustomizableException mce) {
                    e = mce.SubstanceException;
                    continue;
                }
                if (e is AggregateException ae) {
                    foreach (var inner in ae.Flatten().InnerExceptions) {
                        if (TryGetProjectVersionTooNew(inner, out tooNew)) {
                            return true;
                        }
                    }
                    return false;
                }
                e = e.InnerException;
            }
            return false;
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            // Errors from missing packages become an offer to install them.
            var missingPackages = MissingPackageException.Collect((cmd as ErrorMessageNotification)?.e ?? (cmd as ToastNotification)?.e);
            if (missingPackages.Count > 0) {
                _ = PackageInstallPrompt.EnsureInstalledAsync(this, missingPackages, afterFailure: true);
                return;
            }
            if (cmd is ErrorMessageNotification notif) {
                switch (notif.e) {
                    case Core.Render.NoResamplerException:
                    case Core.Render.NoWavtoolException:
                        MessageBox.Show(
                           this,
                           ThemeManager.GetString("dialogs.noresampler.message"),
                           ThemeManager.GetString("dialogs.noresampler.caption"),
                           MessageBox.MessageBoxButtons.Ok);
                        break;
                    case ProjectVersionTooNewException tooNew:
                        _ = PromptOpenNewerProjectAsync(tooNew);
                        break;
                    default:
                        if (TryGetProjectVersionTooNew(notif.e, out var nestedTooNew)) {
                            _ = PromptOpenNewerProjectAsync(nestedTooNew!);
                        } else {
                            MessageBox.ShowError(this, notif.e, notif.message, true);
                        }
                        break;
                }
            } else if (cmd is TrackChangeRenderSettingCommand renderSettingCmd && !isUndo) {
                _ = PackageInstallPrompt.EnsureInstalledAsync(this, PackageRequirements.For(renderSettingCmd.track.RendererSettings), afterFailure: false);
            } else if (cmd is ToastNotification toast) {
                if (toast.windowType == "Pianoroll" && pianoRollWindow != null) {
                    if (pianoRollWindow.Toast(toast)) return;
                }
                notificationManager.Show(ToastControl.GetNotification(toast, this));
            } else if (cmd is VoiceColorRemappingNotification voicecolorNotif) {
                if (voicecolorNotif.TrackNo < 0 || DocManager.Inst.Project.tracks.Count <= voicecolorNotif.TrackNo) {
                    // Verify whether remapping is required when the voice color lineup changes
                    ValidateTracksVoiceColor();
                } else {
                    UTrack track = DocManager.Inst.Project.tracks[voicecolorNotif.TrackNo];
                    if (!voicecolorNotif.Validate) {
                        // When the user intentionally invokes remapping
                        if (track.VoiceColorExp.options.Length == 0) {
                            MessageBox.Show(this, ThemeManager.GetString("dialogs.voicecolorremapping.error"), ThemeManager.GetString("errors.caption"), MessageBox.MessageBoxButtons.Ok);
                        } else {
                            VoiceColorRemapping(track, track.VoiceColorNames, track.VoiceColorExp.options, true);
                        }
                    } else if (track.ValidateVoiceColor(out var oldColors, out var newColors)) { // Verify whether remapping is required when the singer is changed
                        VoiceColorRemapping(track, oldColors, newColors);
                    }
                    _ = RemapImportedVocalModesAsync(track);
                }
            } else if (cmd is PhraseRenderStateNotification phraseRenderNotif) {
                if (phraseRenderNotif.Phrase != null) {
                    partsCanvas.HandlePhraseRenderStateEvent(
                        phraseRenderNotif.Part,
                        phraseRenderNotif.Phrase,
                        phraseRenderNotif.Rendered);
                } else {
                    partsCanvas.HandlePhraseRenderStateEvent(
                        phraseRenderNotif.Part,
                        phraseRenderNotif.StartTick,
                        phraseRenderNotif.EndTick,
                        phraseRenderNotif.Rendered);
                }
            } else if (cmd is RebuildPhraseBlocksNotification phraseBlocksNotif) {
                partsCanvas.HandleRebuildPhraseBlocksEvent(phraseBlocksNotif.Part);
            } else if (cmd is TrackChangeSingerCommand changeSingerCommand) {
                partsCanvas.SetAllRenderPhrases(changeSingerCommand.track, false);
            } else if (cmd is MovePartCommand movePartCommand) {
                if (movePartCommand.part is UVoicePart voicePart) {
                    partsCanvas.SetAllRenderPhrases(voicePart, false);
                }
            }
        }
    }
}
