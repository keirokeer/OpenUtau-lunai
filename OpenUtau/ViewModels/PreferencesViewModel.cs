using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text.RegularExpressions;
using OpenUtau.App;
using OpenUtau.App.Helpers;
using OpenUtau.Audio;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Colors;
using ReactiveUI;
using RxVoid = ReactiveUI.Primitives.RxVoid;
using ReactiveUI.Avalonia;
using ReactiveUI.SourceGenerators;
using OpenUtau.Core.Render;
using Serilog;
using Avalonia.Input;
using System.Collections.ObjectModel;
using System.Reactive;
using OpenUtau.Core.Editing;
using Avalonia.Media;

namespace OpenUtau.App.ViewModels {
    public partial class LyricsHelperOption {
        public readonly Type klass;
        public LyricsHelperOption(Type klass) {
            this.klass = klass;
        }
        public override string ToString() {
            return klass.Name;
        }
    }
    public partial class ShortcutsRefreshEvent { }
    public partial class ShortcutItemViewModel : ViewModelBase {
        public string ActionName { get; set; } = string.Empty;
        public string ActionId { get; set; } = string.Empty;
        
        [Reactive] public partial Key Key { get; set; }
        [Reactive] public partial KeyModifiers Modifiers { get; set; }
        [Reactive] public partial bool IsListening { get; set; }

        public string DisplayString {
            get {
                if (IsListening) return ThemeManager.GetString("prefs.shortcuts.listening") ?? "Press keys...";
                string mods = KeyTranslator.GetFriendlyModifiersName(Modifiers);
                string friendlyKey = KeyTranslator.GetFriendlyName(Key.ToString());
                if (!string.IsNullOrEmpty(mods)) {
                    return KeyTranslator.IsMac ? $"{mods}{friendlyKey}" : $"{mods} + {friendlyKey}";
                }
                
                return friendlyKey;
            }
        }

        public void RefreshDisplay() {
            this.RaisePropertyChanged(nameof(DisplayString));
        }
    }
    public partial class PreferencesViewModel : ViewModelBase {
        // General
        private CultureInfo? language;
        private CultureInfo? sortingOrder;

        public List<CultureInfo>? Languages { get; }
        public CultureInfo? Language {
            get => language;
            set => this.RaiseAndSetIfChanged(ref language, value);
        }
        public List<CultureInfo>? SortingOrders { get; }
        public CultureInfo? SortingOrder {
            get => sortingOrder;
            set => this.RaiseAndSetIfChanged(ref sortingOrder, value);
        }
        [Reactive] public partial bool Beta { get; set; }
        [Reactive] public partial bool PlaySineWhenNoSinger { get; set; }

        public List<string> AutosaveModeOptions { get; } = new() {
            ThemeManager.GetString("prefs.advanced.autosave.mode.backupfile"),
            ThemeManager.GetString("prefs.advanced.autosave.mode.saveexists"),
            ThemeManager.GetString("prefs.advanced.autosave.mode.off"),
        };
        [Reactive] public partial int AutosaveMode { get; set; }
        public bool IsAutosaveEnabled => AutosaveMode != 2;

        public List<string> AutosaveIntervals { get; } = new() {
            "10", "15", "30", "60", "120", "300", "600", "900", "1800"
        };
        [Reactive] public partial int AutosaveIntervalIndex { get; set; }
        [Reactive] public partial bool DeleteAutoSaveOnClose { get; set; }

        // DiffSinger voice color
        [Reactive] public partial string VoiceColorCurveMaxText { get; set; } = "100";

        // Playback
        private List<AudioOutputDevice>? audioOutputDevices;
        private AudioOutputDevice? audioOutputDevice;

        public List<AudioOutputDevice>? AudioOutputDevices {
            get => audioOutputDevices;
            set => this.RaiseAndSetIfChanged(ref audioOutputDevices, value);
        }
        public AudioOutputDevice? AudioOutputDevice {
            get => audioOutputDevice;
            set => this.RaiseAndSetIfChanged(ref audioOutputDevice, value);
        }
        [Reactive] public partial bool UseSystemDefaultDevice { get; set; }
        [Reactive] public partial uint AudioBackEnd { get; set; }
        [Reactive] public partial int LockStartTime { get; set; }
        [Reactive] public partial int PlaybackAutoScroll { get; set; }
        [Reactive] public partial double PlayPosMarkerMargin { get; set; }
        [Reactive] public partial bool UseModernPlayhead { get; set; }
        [Reactive] public partial bool PlaybackPitchFollowEnabled { get; set; }
        [Reactive] public partial int PlaybackPitchFollowSemitoneThreshold { get; set; }
        [Reactive] public partial double PlaybackPitchFollowVerticalPosition { get; set; }
        [Reactive] public partial double PlaybackPitchFollowFrameSmoothing { get; set; }
        [Reactive] public partial bool PlaybackPitchFollowShowPath { get; set; }
        [Reactive] public partial bool ExperimentalInvalidatePlaybackOnEdit { get; set; }

        // Paths
        public string SingerPath => PathManager.Inst.SingersPath;
        public string AdditionalSingersPath => PathManager.Inst.AdditionalSingersPath;
        [Reactive] public partial bool InstallToAdditionalSingersPath { get; set; }
        [Reactive] public partial bool LoadDeepFolders { get; set; }

        // Editing
        public List<LyricsHelperOption> LyricsHelpers { get; } =
            ActiveLyricsHelper.Inst.Available
                .Select(klass => new LyricsHelperOption(klass))
                .ToList();
        [Reactive] public partial LyricsHelperOption? LyricsHelper { get; set; }
        [Reactive] public partial bool LyricsHelperBrackets { get; set; }
        [Reactive] public partial bool PenPlusDefault { get; set; }
        [Reactive] public partial bool RenderStatusInTrackBar { get; set; }

        // Render (per-engine pre-render; no master toggle)
        [Reactive] public partial bool PreRenderPlushie { get; set; }
        [Reactive] public partial bool PreRenderClassic { get; set; }
        [Reactive] public partial bool PreRenderDiffSinger { get; set; }
        [Reactive] public partial bool PreRenderEnunu { get; set; }
        [Reactive] public partial bool PreRenderVogen { get; set; }
        [Reactive] public partial bool PreRenderVoicevox { get; set; }
        [Reactive] public partial int NumRenderThreads { get; set; }
        public int LogicalCoreCount {
            get => Environment.ProcessorCount;
        }
        [Reactive] public partial bool HighThreads { get; set; }
        public int SafeMaxThreadCount {
            get => Math.Min(8, LogicalCoreCount / 2);
        }
        [Reactive] public partial bool SkipRenderingMutedTracks { get; set; }
        [Reactive] public partial bool ClearCacheOnQuit { get; set; }
        public List<string> OnnxRunnerOptions { get; set; }
        [Reactive] public partial string OnnxRunner { get; set; }
        public List<GpuInfo> OnnxGpuOptions { get; set; }
        [Reactive] public partial GpuInfo OnnxGpu { get; set; }
        [Reactive] public partial bool ShowOnnxGpu { get; set; }

        // GAME backend (onnx / ggml)
        public List<string> GameBackendOptions { get; } = new() { "ONNX", "GGML" };
        [Reactive] public partial string GameBackend { get; set; }

        // Appearance
        [Reactive] public partial string ThemeName { get; set; }
        [Reactive] public partial double UiScale { get; set; }
        [Reactive] public partial string UiFontPath { get; set; }
        [Reactive] public partial string UiFontFamily { get; set; }
        [Reactive] public partial bool UseUiFontForNotes { get; set; }
        public List<string> UiFontFamilies { get; private set; } = new();
        /// <summary>-100 cold … 0 … +100 warm. Stored as Preferences.ThemeTemperature.</summary>
        [Reactive] public partial int ThemeColorTemperature { get; set; }
        /// <summary>0…100 blend toward ThemeTintColor.</summary>
        [Reactive] public partial int ThemeTintAmount { get; set; }
        [Reactive] public partial Color ThemeTintColor { get; set; }
        [Reactive] public partial int DegreeStyle { get; set; }
        [Reactive] public partial bool UseTrackColor { get; set; }
        [Reactive] public partial bool TintPianoRollBackgroundWithTrackColor { get; set; }
        [Reactive] public partial TrackColor DefaultTrackColor { get; set; }
        [Reactive] public partial bool ShowPortrait { get; set; }
        [Reactive] public partial bool ShowIcon { get; set; }
        [Reactive] public partial bool ShowGhostNotes { get; set; }
        [Reactive] public partial bool NoteHoverGlow { get; set; }
        [Reactive] public partial bool ReduceAnimations { get; set; }
        [Reactive] public partial bool ShowPlaybackNoteHighlight { get; set; }
        [Reactive] public partial bool ShowPlaybackNoteBounce { get; set; }
        [Reactive] public partial bool DetachPianoRoll { get; set; }
        [Reactive] public partial bool ShowNoteBorder { get; set; }
        [Reactive] public partial double NoteBorderThickness { get; set; }
        [Reactive] public partial bool SolidTickGridLines { get; set; }
        [Reactive] public partial bool SolidExpPanelGridLines { get; set; }
        [Reactive] public partial double NoteOpacity { get; set; }
        [Reactive] public partial double NoteCornerRadius { get; set; }
        [Reactive] public partial bool ThemeEditable { get; set; }
        public List<string> ThemeItems => ThemeManager.GetAvailableThemes();
        public ObservableCollection<ThemePickerItemViewModel> BuiltInThemePickerItems { get; } = new();
        public ObservableCollection<ThemePickerItemViewModel> BuiltInCustomThemePickerItems { get; } = new();
        public ObservableCollection<ThemePickerItemViewModel> HubThemePickerItems { get; } = new();
        public ObservableCollection<ThemePickerItemViewModel> CustomThemePickerItems { get; } = new();
        public bool IsThemeEditorOpen => Views.ThemeEditorWindow.IsOpen || ThemeEditorDockState.IsOpen;

        // UTAU
        public List<string> DefaultRendererOptions { get; set; }
        [Reactive] public partial string DefaultRenderer { get; set; }
        [Reactive] public partial int OtoEditor { get; set; }
        public string VLabelerPath => Preferences.Default.VLabelerPath;
        public string SetParamPath => Preferences.Default.SetParamPath;

        // Diffsinger
        public static readonly List<int> DiffSingerStepsChoices = new List<int> {
            1, 2, 5, 10, 20, 30, 40, 50, 100, 200, 500, 1000,
        };
        public List<int> DiffSingerStepsOptions { get; } = DiffSingerStepsChoices;
        public List<int> DiffSingerStepsVarianceOptions { get; } = DiffSingerStepsChoices;
        public List<int> DiffSingerStepsPitchOptions { get; } = DiffSingerStepsChoices;
        [Reactive] public partial int DiffSingerSteps { get; set; }
        [Reactive] public partial int DiffSingerStepsVariance { get; set; }
        [Reactive] public partial int DiffSingerStepsPitch { get; set; }
        [Reactive] public partial double DiffSingerDepth { get; set; }
        [Reactive] public partial bool DiffSingerTensorCache { get; set; }
        [Reactive] public partial bool DiffSingerVarianceLocalPitchPatch { get; set; }
        [Reactive] public partial bool DiffSingerAcousticLocalRetake { get; set; }
        [Reactive] public partial bool DiffSingerUnvoicedConsonantAcousticF0Interpolate { get; set; }
        [Reactive] public partial bool DiffSingerShowAcousticF0PatchPreview { get; set; }
        [Reactive] public partial bool DiffSingerAcousticFlatPitch { get; set; }
        [Reactive] public partial bool DiffSingerAcousticF0ZeroEnabled { get; set; }
        [Reactive] public partial bool DiffSingerPhonemeVarianceRemap { get; set; }
        [Reactive] public partial bool DiffSingerLangCodeHide { get; set; }
        [Reactive] public partial bool DiffSingerPhonemePanelMode { get; set; }
        [Reactive] public partial bool DiffSingerPhonemePanelAuto { get; set; }
        [Reactive] public partial bool DiffSingerShowRenderPhraseBoundaries { get; set; }
        [Reactive] public partial bool DiffSingerSmartMerge { get; set; }
        [Reactive] public partial bool DiffSingerSmartMergeBoundaries { get; set; }
        [Reactive] public partial bool DiffSingerMergeOverlappingPhrases { get; set; }
        /// <summary>Manual merge controls are locked while Smart merge is on.</summary>
        public bool DiffSingerManualMergeControlsEnabled =>
            !DiffSingerSmartMerge && DiffSingerMergeOverlappingPhrases;
        public bool DiffSingerManualMergeToggleEnabled => !DiffSingerSmartMerge;
        public static readonly float[] MergePhrasesSecValues = { 0f, 2.5f, 5f, 7.5f, 10f };
        public List<string> MergePhrasesSecs { get; private set; } = new();
        [Reactive] public partial int MergePhrasesSecIndex { get; set; }
        /// <summary>Extra rest beyond SP overlap that still merges phrases (seconds).</summary>
        public static readonly float[] DiffSingerMergeGapExtraSecValues = { 0f, 0.5f, 1f, 1.5f };
        public List<string> DiffSingerMergeGapExtraLabels { get; private set; } = new();
        [Reactive] public partial int DiffSingerMergeGapExtraIndex { get; set; }
        [Reactive] public partial bool DiffSingerShowPhonemeVarianceRemapPreview { get; set; }
        public List<OpenUtau.Core.DiffSinger.PitchSourceSingerOption> DiffSingerPitchSourceOptions { get; private set; } = new();
        [Reactive] public partial OpenUtau.Core.DiffSinger.PitchSourceSingerOption? DiffSingerPitchSourceSinger { get; set; }

        // Advanced
        [Reactive] public partial bool RememberMid { get; set; }
        [Reactive] public partial bool RememberUst { get; set; }
        [Reactive] public partial bool RememberVsqx { get; set; }
        [Reactive] public partial bool Wayland { get; set; }
        public bool CanWayland { get; set; }
        [Reactive] public partial bool DefaultSnapCurve { get; set; }
        public string WinePath => Preferences.Default.WinePath;

        // Shortcuts
        [Reactive] public partial ShortcutItemViewModel? ActiveShortcut { get; set; }
        public void ListenForShortcut(ShortcutItemViewModel item) {
            // Cancel any existing listening item
            if (ActiveShortcut != null) {
                ActiveShortcut.IsListening = false;
                ActiveShortcut.RefreshDisplay();
            }

            ActiveShortcut = item;
            ActiveShortcut.IsListening = true;
            ActiveShortcut.RefreshDisplay();
        }

        private void SaveShortcuts() {
            Preferences.Default.Shortcuts.Clear();
            foreach (var sc in allShortcuts) { 
                Preferences.Default.Shortcuts.Add(new Preferences.ShortcutBinding {
                    ActionId = sc.ActionId,
                    KeyName = sc.Key.ToString(),
                    ModifiersName = sc.Modifiers.ToString()
                });
            }
            Preferences.Save();
            MessageBus.Current.SendMessage(new ShortcutsRefreshEvent());
        }

        public void AssignShortcut(Key key, KeyModifiers modifiers) {
            if (ActiveShortcut == null) return;
            if (key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftShift || key == Key.RightShift || key == Key.LeftAlt || key == Key.RightAlt || key == Key.LWin || key == Key.RWin) {
                return;
            }

            var duplicate = allShortcuts.FirstOrDefault(s => s != ActiveShortcut && s.Key == key && s.Modifiers == modifiers);
            
            if (duplicate != null) {
                ActiveShortcut.IsListening = false;
                ActiveShortcut.RefreshDisplay();
                ActiveShortcut = null;
                string formatString = ThemeManager.GetString("prefs.shortcuts.duplicate") ?? "The shortcut '{0}' is already assigned to '{1}'.";
                string message = string.Format(formatString, duplicate.DisplayString, duplicate.ActionName);
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(message));
                return; 
            }
            ActiveShortcut.Key = key;
            ActiveShortcut.Modifiers = modifiers;
            ActiveShortcut.IsListening = false;
            ActiveShortcut.RefreshDisplay();
            ActiveShortcut = null;
            SaveShortcuts();
        }

        public void ResetShortcut(ShortcutItemViewModel item) {
            var defaults = new Preferences.SerializablePreferences().Shortcuts;
            var defaultBinding = defaults.FirstOrDefault(s => s.ActionId == item.ActionId);
            
            if (defaultBinding != null && 
                Enum.TryParse<Key>(defaultBinding.KeyName, out var defKey) && 
                Enum.TryParse<KeyModifiers>(defaultBinding.ModifiersName, out var defMods)) {
                
                item.Key = defKey;
                item.Modifiers = defMods;
            } else {
                item.Key = Key.None;
                item.Modifiers = KeyModifiers.None;
            }
            item.IsListening = false;
            item.RefreshDisplay();
            SaveShortcuts();
        }

        public void ResetAllShortcuts() {
            var defaults = new Preferences.SerializablePreferences().Shortcuts;

            Preferences.Default.Shortcuts = defaults.ToList(); 
            Preferences.Save(); 
            foreach (var item in allShortcuts) {
                var defaultBinding = defaults.FirstOrDefault(s => s.ActionId == item.ActionId);
                
                if (defaultBinding != null && 
                    Enum.TryParse<Key>(defaultBinding.KeyName, out var defKey) && 
                    Enum.TryParse<KeyModifiers>(defaultBinding.ModifiersName, out var defMods)) {
                    
                    item.Key = defKey;
                    item.Modifiers = defMods;
                } else {
                    item.Key = Key.None;
                    item.Modifiers = KeyModifiers.None;
                }
                
                item.IsListening = false;
                item.RefreshDisplay();
            }
            SaveShortcuts(); 
        }
        private List<ShortcutItemViewModel> allShortcuts = new List<ShortcutItemViewModel>();
        public ObservableCollection<ShortcutItemViewModel> FilteredShortcuts { get; } = new ObservableCollection<ShortcutItemViewModel>();
        [Reactive] public partial string ShortcutSearchText { get; set; } = string.Empty;
        public ReactiveCommand<ShortcutItemViewModel, RxVoid> ListenForShortcutCommand { get; }
        bool uiScaleGestureActive;

        public PreferencesViewModel() {
            ListenForShortcutCommand = ReactiveCommand.Create<ShortcutItemViewModel>(ListenForShortcut);

            var validActionIds = new HashSet<string>();
            
            var defaultShortcuts = new Preferences.SerializablePreferences().Shortcuts;
            foreach (var sc in defaultShortcuts) {
                validActionIds.Add(sc.ActionId);
            }
            foreach (var type in DocManager.Inst.ExternalBatchEditTypes) {
                try { if (Activator.CreateInstance(type) is BatchEdit edit) validActionIds.Add(edit.Name); } catch { }
            }
            if (DocManager.Inst.Plugins != null) {
                foreach (var plugin in DocManager.Inst.Plugins) {
                    validActionIds.Add(plugin.Name);
                }
            }
            if (Preferences.Default.Shortcuts != null) {
                var orderedShortcuts = new List<Preferences.ShortcutBinding>();
                bool requiresSave = false;

                foreach (var defaultBinding in defaultShortcuts) {
                    var userBinding = Preferences.Default.Shortcuts.FirstOrDefault(s => s.ActionId == defaultBinding.ActionId);

                    if (userBinding != null) {
                        orderedShortcuts.Add(userBinding);
                    } else {
                        orderedShortcuts.Add(new Preferences.ShortcutBinding {
                            ActionId = defaultBinding.ActionId,
                            KeyName = defaultBinding.KeyName,
                            ModifiersName = defaultBinding.ModifiersName
                        });
                        requiresSave = true;
                    }
                }

                foreach (var userBinding in Preferences.Default.Shortcuts) {
                    bool isDefault = defaultShortcuts.Any(d => d.ActionId == userBinding.ActionId);
                    bool isValidPlugin = validActionIds.Contains(userBinding.ActionId);

                    if (!isDefault && isValidPlugin) {
                        orderedShortcuts.Add(userBinding);
                    }
                }

                if (Preferences.Default.Shortcuts.Count != orderedShortcuts.Count) {
                    requiresSave = true;
                } else {
                    for (int i = 0; i < orderedShortcuts.Count; i++) {
                        if (Preferences.Default.Shortcuts[i].ActionId != orderedShortcuts[i].ActionId) {
                            requiresSave = true;
                            break;
                        }
                    }
                }

                if (requiresSave) {
                    Preferences.Default.Shortcuts = orderedShortcuts;
                    Preferences.Save();
                }
            }

            if (Preferences.Default.Shortcuts != null) {
                foreach (var binding in Preferences.Default.Shortcuts) {
                    
                    Key parsedKey = Key.None;
                    KeyModifiers parsedMods = KeyModifiers.None;
                    
                    if (!string.IsNullOrEmpty(binding.KeyName)) {
                        Enum.TryParse(binding.KeyName, out parsedKey);
                    }
                    if (!string.IsNullOrEmpty(binding.ModifiersName)) {
                        Enum.TryParse(binding.ModifiersName, out parsedMods);
                    }

                    string lookupKey = "shortcut." + binding.ActionId;
                    string displayName = ThemeManager.GetString(lookupKey);
                    
                    if (string.IsNullOrEmpty(displayName) || displayName == lookupKey) {
                        displayName = ThemeManager.GetString(binding.ActionId);
                    }

                    if (string.IsNullOrEmpty(displayName) || displayName == binding.ActionId) {
                        displayName = binding.ActionId;
                    }

                    if (displayName.StartsWith("shortcut.")) {
                        displayName = displayName.Substring(9);
                    }

                    allShortcuts.Add(new ShortcutItemViewModel {
                        ActionId = binding.ActionId,
                        ActionName = displayName,
                        Key = parsedKey,
                        Modifiers = parsedMods
                    });
                }
            }
            
            // external batch edits
            foreach (var type in DocManager.Inst.ExternalBatchEditTypes) {
                try {
                    if (Activator.CreateInstance(type) is BatchEdit edit) {
                        
                        var savedSc = Preferences.Default.Shortcuts?.FirstOrDefault(s => s.ActionId == edit.Name);
                        Key savedKey = Key.None;
                        KeyModifiers savedMods = KeyModifiers.None;
                        
                        if (savedSc != null) {
                            Enum.TryParse(savedSc.KeyName, out savedKey);
                            Enum.TryParse(savedSc.ModifiersName, out savedMods);
                        }

                        string pluginName = edit.Name;
                        if (allShortcuts.Any(s => s.ActionId == pluginName)) {
                            continue; 
                        }
                        
                        string lookupKey = "shortcut." + pluginName;
                        string displayName = ThemeManager.GetString(lookupKey);
                        
                        if (string.IsNullOrEmpty(displayName) || displayName == lookupKey) {
                            displayName = pluginName;
                        }
                        if (displayName.StartsWith("shortcut.")) {
                            displayName = displayName.Substring(9);
                        }

                        allShortcuts.Add(new ShortcutItemViewModel {
                            ActionId = pluginName, 
                            ActionName = displayName,
                            Key = savedKey,
                            Modifiers = savedMods
                        });
                    }
                } catch { 
                }
            }
            
            // legacy plugins
            if (DocManager.Inst.Plugins != null) {
                foreach (var plugin in DocManager.Inst.Plugins) {
                    try {
                        var savedSc = Preferences.Default.Shortcuts?.FirstOrDefault(s => s.ActionId == plugin.Name);
                        
                        Key savedKey = Key.None;
                        KeyModifiers savedMods = KeyModifiers.None;
                        
                        if (savedSc != null) {
                            Enum.TryParse(savedSc.KeyName, out savedKey);
                            Enum.TryParse(savedSc.ModifiersName, out savedMods);
                        }

                        string pluginName = plugin.Name;
                        string lookupKey = "shortcut." + pluginName;
                        string displayName = ThemeManager.GetString(lookupKey);
                        
                        if (string.IsNullOrEmpty(displayName) || displayName == lookupKey) {
                            displayName = pluginName;
                        }

                        if (displayName.StartsWith("shortcut.")) {
                            displayName = displayName.Substring(9);
                        }

                        string legacyTag = ThemeManager.GetString("pianoroll.menu.part.legacypluginexp.shortcuts");
                        if (string.IsNullOrEmpty(legacyTag) || legacyTag == "pianoroll.menu.part.legacypluginexp.shortcuts") {
                            legacyTag = "(legacy)";
                        }

                        var existingItem = allShortcuts.FirstOrDefault(s => s.ActionId == pluginName);
                        if (existingItem != null) {
                            if (!existingItem.ActionName.EndsWith(legacyTag)) {
                                existingItem.ActionName = $"{existingItem.ActionName} {legacyTag}";
                            }
                            continue;
                        }

                        allShortcuts.Add(new ShortcutItemViewModel {
                            ActionId = pluginName, 
                            ActionName = $"{displayName} {legacyTag}",
                            Key = savedKey,
                            Modifiers = savedMods
                        });
                    } catch {
                        
                    }
                }
            }

            var uniqueShortcuts = allShortcuts
                .GroupBy(sc => sc.ActionId)
                .Select(group => group.First())
                .ToList();

            allShortcuts.Clear();
            foreach (var sc in uniqueShortcuts) {
                allShortcuts.Add(sc);
            }

            this.WhenAnyValue(vm => vm.ShortcutSearchText)
            .Subscribe(text => {
                FilteredShortcuts.Clear();
                var lowerText = text?.ToLowerInvariant() ?? string.Empty;
                foreach (var sc in allShortcuts) {
                    if (string.IsNullOrEmpty(lowerText) || 
                        sc.ActionName.ToLowerInvariant().Contains(lowerText) || 
                        sc.DisplayString.ToLowerInvariant().Contains(lowerText)) {
                        FilteredShortcuts.Add(sc);
                    }
                }
            });

            var audioOutput = PlaybackManager.Inst.AudioOutput;
            if (audioOutput != null) {
                AudioOutputDevices = audioOutput.GetOutputDevices();
                int deviceNumber = audioOutput.DeviceNumber;
                var device = AudioOutputDevices.FirstOrDefault(d => d.deviceNumber == deviceNumber);
                if (device != null) {
                    AudioOutputDevice = device;
                }
            }
            UseSystemDefaultDevice = Preferences.Default.UseSystemDefaultAudioDevice;
            AudioBackEnd = Preferences.Default.AudioBackEnd;
            PlaybackAutoScroll = Preferences.Default.PlaybackAutoScroll;
            PlayPosMarkerMargin = Preferences.Default.PlayPosMarkerMargin;
            UseModernPlayhead = Preferences.Default.UseModernPlayhead;
            PlaybackPitchFollowEnabled = Preferences.Default.PlaybackPitchFollowEnabled;
            PlaybackPitchFollowSemitoneThreshold = Preferences.Default.PlaybackPitchFollowSemitoneThreshold;
            PlaybackPitchFollowVerticalPosition = Preferences.Default.PlaybackPitchFollowVerticalPosition;
            PlaybackPitchFollowFrameSmoothing = Preferences.Default.PlaybackPitchFollowFrameSmoothing;
            PlaybackPitchFollowShowPath = Preferences.Default.PlaybackPitchFollowShowPath;
            ExperimentalInvalidatePlaybackOnEdit = Preferences.Default.ExperimentalInvalidatePlaybackOnEdit;
            LockStartTime = Preferences.Default.LockStartTime;
            InstallToAdditionalSingersPath = Preferences.Default.InstallToAdditionalSingersPath;
            LoadDeepFolders = Preferences.Default.LoadDeepFolderSinger;
            ToolsManager.Inst.Initialize();
            var pattern = new Regex(@"Strings\.([\w-]+)\.axaml");
            Languages = App.GetLanguages().Keys
                .Select(lang => CultureInfo.GetCultureInfo(lang))
                .ToList();
            Language = string.IsNullOrEmpty(Preferences.Default.Language)
                ? null
                : CultureInfo.GetCultureInfo(Preferences.Default.Language);
            SortingOrders = Languages.ToList();
            SortingOrders.Insert(0, CultureInfo.InvariantCulture);
            SortingOrder = Preferences.Default.SortingOrder == null ? Language
                : string.IsNullOrEmpty(Preferences.Default.SortingOrder) ? CultureInfo.InvariantCulture
                : CultureInfo.GetCultureInfo(Preferences.Default.SortingOrder);
            PreRenderPlushie = Preferences.Default.PreRenderPlushie;
            PreRenderClassic = Preferences.Default.PreRenderClassic;
            PreRenderDiffSinger = Preferences.Default.PreRenderDiffSinger;
            PreRenderEnunu = Preferences.Default.PreRenderEnunu;
            PreRenderVogen = Preferences.Default.PreRenderVogen;
            PreRenderVoicevox = Preferences.Default.PreRenderVoicevox;
            DefaultRendererOptions = Renderers.getRendererOptions();
            DefaultRenderer = String.IsNullOrEmpty(Preferences.Default.DefaultRenderer) ?
               DefaultRendererOptions[0] : Preferences.Default.DefaultRenderer;
            NumRenderThreads = Preferences.Default.NumRenderThreads;
            OnnxRunnerOptions = Onnx.getRunnerOptions();
            OnnxRunner = String.IsNullOrEmpty(Preferences.Default.OnnxRunner) ?
               OnnxRunnerOptions[0] : Preferences.Default.OnnxRunner;
            // Saved runner may be DirectML on a CUDA build (or vice versa).
            if (!OnnxRunnerOptions.Contains(OnnxRunner)) {
                OnnxRunner = OnnxRunnerOptions[0];
            }
            OnnxGpuOptions = Onnx.getGpuInfo();
            OnnxGpu = OnnxGpuOptions.Count > 0
                ? OnnxGpuOptions.FirstOrDefault(x => x.deviceId == Preferences.Default.OnnxGpu, OnnxGpuOptions[0])
                : new GpuInfo();
            // FirstOrDefault fallback only fixes the combo display; prefs may still hold a stale
            // index (e.g. 1) that crashes DirectML session create — persist the resolved device.
            if (OnnxGpuOptions.Count > 0 && Preferences.Default.OnnxGpu != OnnxGpu.deviceId) {
                Preferences.Default.OnnxGpu = OnnxGpu.deviceId;
                Preferences.Save();
            }
            ShowOnnxGpu = OnnxRunner == "DirectML" || OnnxRunner == "CUDA" || OnnxRunner == "WebGPU";
            // GAME backend: ONNX is the default, GGML is available when installed.
            GameBackend = Preferences.Default.GameBackend switch {
                "ggml" => "GGML",
                _ => "ONNX",
            };
            DiffSingerDepth = Preferences.Default.DiffSingerDepth * 100;
            DiffSingerSteps = Preferences.Default.DiffSingerSteps;
            DiffSingerStepsVariance = Preferences.Default.DiffSingerStepsVariance;
            DiffSingerStepsPitch = Preferences.Default.DiffSingerStepsPitch;
            DiffSingerTensorCache = Preferences.Default.DiffSingerTensorCache;
            DiffSingerVarianceLocalPitchPatch = Preferences.Default.DiffSingerVarianceLocalPitchPatch;
            DiffSingerAcousticLocalRetake = Preferences.Default.DiffSingerAcousticLocalRetake;
            DiffSingerUnvoicedConsonantAcousticF0Interpolate = Preferences.Default.DiffSingerUnvoicedConsonantAcousticF0Interpolate;
            DiffSingerShowAcousticF0PatchPreview = Preferences.Default.DiffSingerShowAcousticF0PatchPreview;
            DiffSingerAcousticFlatPitch = Preferences.Default.DiffSingerAcousticFlatPitch;
            DiffSingerAcousticF0ZeroEnabled = Preferences.Default.DiffSingerAcousticF0ZeroEnabled;
            DiffSingerPhonemeVarianceRemap = Preferences.Default.DiffSingerPhonemeVarianceRemap;
            DiffSingerLangCodeHide = Preferences.Default.DiffSingerLangCodeHide;
            DiffSingerPhonemePanelMode = Preferences.Default.DiffSingerPhonemePanelMode;
            DiffSingerPhonemePanelAuto = Preferences.Default.DiffSingerPhonemePanelAuto;
            DiffSingerShowRenderPhraseBoundaries = Preferences.Default.DiffSingerShowRenderPhraseBoundaries;
            DiffSingerSmartMerge = Preferences.Default.DiffSingerSmartMerge;
            DiffSingerSmartMergeBoundaries = Preferences.Default.DiffSingerSmartMergeBoundaries;
            DiffSingerMergeOverlappingPhrases = Preferences.Default.DiffSingerMergeOverlappingPhrases;
            RefreshMergePhrasesSecLabels();
            MergePhrasesSecIndex = IndexOfMergePhrasesSec(Preferences.Default.MergePhrasesSec);
            RefreshDiffSingerMergeGapExtraLabels();
            DiffSingerMergeGapExtraIndex = IndexOfMergeGapExtra(Preferences.Default.DiffSingerMergeGapExtraSec);
            DiffSingerShowPhonemeVarianceRemapPreview = Preferences.Default.DiffSingerShowPhonemeVarianceRemapPreview;
            RefreshDiffSingerPitchSourceOptions();
            SkipRenderingMutedTracks = Preferences.Default.SkipRenderingMutedTracks;
            ThemeName = Preferences.Default.ThemeName;
            UiScale = SnapUiScale(Preferences.Default.UiScale);
            UiFontPath = Preferences.Default.UiFontPath;
            UiFontFamily = Preferences.Default.UiFontFamily;
            UseUiFontForNotes = Preferences.Default.UseUiFontForNotes;
            RefreshUiFontFamilies();
            ThemeColorTemperature = Preferences.Default.ThemeTemperature;
            ThemeTintAmount = Preferences.Default.ThemeTintAmount;
            ThemeTintColor = ThemeTint.ParseOrDefault(Preferences.Default.ThemeTintColor);
            ThemeEditable = !BuiltInThemeLoader.IsBuiltInTheme(ThemeName)
                && !CustomTheme.IsPackageTheme(ThemeName)
                && !CustomTheme.IsHubTheme(ThemeName);
            RefreshThemePickerItems();
            MessageBus.Current.Listen<ThemeHubSyncedEvent>()
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(_ => RefreshThemes());
            PenPlusDefault = Preferences.Default.PenPlusDefault;
            DegreeStyle = Preferences.Default.DegreeStyle;
            UseTrackColor = Preferences.Default.UseTrackColor;
            TintPianoRollBackgroundWithTrackColor = Preferences.Default.TintPianoRollBackgroundWithTrackColor;
            DefaultTrackColor = ThemeManager.GetTrackColor(Preferences.Default.DefaultTrackColor);
            ShowPortrait = Preferences.Default.ShowPortrait;
            ShowIcon = Preferences.Default.ShowIcon;
            ShowGhostNotes = Preferences.Default.ShowGhostNotes;
            NoteHoverGlow = Preferences.Default.NoteHoverGlow;
            ReduceAnimations = Preferences.Default.ReduceAnimations;
            ShowPlaybackNoteHighlight = Preferences.Default.ShowPlaybackNoteHighlight;
            ShowPlaybackNoteBounce = Preferences.Default.ShowPlaybackNoteBounce;
            DetachPianoRoll = Preferences.Default.DetachPianoRoll;
            ShowNoteBorder = Preferences.Default.ShowNoteBorder;
            NoteBorderThickness = Math.Clamp(Preferences.Default.NoteBorderThickness, 0.5, 4);
            SolidTickGridLines = Preferences.Default.SolidTickGridLines;
            SolidExpPanelGridLines = Preferences.Default.SolidExpPanelGridLines;
            NoteOpacity = Math.Clamp(Preferences.Default.NoteOpacity, 0.05, 1);
            NoteCornerRadius = Math.Clamp(Preferences.Default.NoteCornerRadius, 0, 12);
            Beta = Preferences.Default.Beta;
            PlaySineWhenNoSinger = Preferences.Default.PlaySineWhenNoSinger;
            if (Preferences.Default.AutosaveEnabled) {
                AutosaveMode = Preferences.Default.AutosaveInPlace ? 1 : 0;
            } else {
                AutosaveMode = 2;
            }
            AutosaveIntervalIndex = Math.Max(0, AutosaveIntervals.IndexOf(
                Preferences.Default.AutosaveIntervalSec.ToString()));
            DeleteAutoSaveOnClose = Preferences.Default.DeleteAutoSaveOnClose;
            VoiceColorCurveMaxText = Preferences.GetVoiceColorCurveMax().ToString();
            this.WhenAnyValue(vm => vm.VoiceColorCurveMaxText)
                .Subscribe(text => {
                    if (!int.TryParse(text, out var n)) {
                        return;
                    }
                    n = Math.Clamp(n, Preferences.VoiceColorCurveMaxMin, Preferences.VoiceColorCurveMaxMax);
                    if (n != Preferences.GetVoiceColorCurveMax()) {
                        Preferences.SetVoiceColorCurveMax(n);
                    }
                });
            LyricsHelper = LyricsHelpers.FirstOrDefault(option => option.klass.Equals(ActiveLyricsHelper.Inst.GetPreferred()));
            LyricsHelperBrackets = Preferences.Default.LyricsHelperBrackets;
            RenderStatusInTrackBar = Preferences.Default.RenderStatusInTrackBar;
            OtoEditor = Preferences.Default.OtoEditor;
            RememberMid = Preferences.Default.RememberMid;
            RememberUst = Preferences.Default.RememberUst;
            RememberVsqx = Preferences.Default.RememberVsqx;
            Wayland = Preferences.Default.UseWayland;
            CanWayland = Preferences.CheckForWayland();
            DefaultSnapCurve = Preferences.Default.DefaultSnapCurve;
            ClearCacheOnQuit = Preferences.Default.ClearCacheOnQuit;

            MessageBus.Current.Listen<ThemeEditorStateChangedEvent>()
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(_ => this.RaisePropertyChanged(nameof(IsThemeEditorOpen)));

            MessageBus.Current.Listen<ThemeEditorSavedEvent>()
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(_ => RefreshThemes());

            MessageBus.Current.Listen<NotesRefreshEvent>()
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(_ => {
                    if (DiffSingerPhonemePanelMode != Preferences.Default.DiffSingerPhonemePanelMode) {
                        DiffSingerPhonemePanelMode = Preferences.Default.DiffSingerPhonemePanelMode;
                    }
                });
            
            this.WhenAnyValue(vm => vm.UseSystemDefaultDevice)
                .Skip(1)
                .Subscribe(useDefault => {
                    Preferences.Default.UseSystemDefaultAudioDevice = useDefault;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.AudioOutputDevice)
                .Skip(1)
                .WhereNotNull()
                .SubscribeOn(AvaloniaUiScheduler.Instance)
                .Subscribe(device => {
                    if (UseSystemDefaultDevice) {
                        return;
                    }
                    if (PlaybackManager.Inst.AudioOutput != null) {
                        try {
                            PlaybackManager.Inst.AudioOutput.SelectDevice(device.guid, device.deviceNumber);
                        } catch (Exception e) {
                            DocManager.Inst.ExecuteCmd(new ErrorMessageNotification($"Failed to select device {device.name}", e));
                        }
                    }
                });
            this.WhenAnyValue(vm => vm.AudioBackEnd)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.AudioBackEnd = index;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.PlaybackAutoScroll)
                .Skip(1)
                .Subscribe(autoScroll => {
                    Preferences.Default.PlaybackAutoScroll = autoScroll;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.PlayPosMarkerMargin)
                .Skip(1)
                .Subscribe(playPosMarkerMargin => {
                    Preferences.Default.PlayPosMarkerMargin = playPosMarkerMargin;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.PlaybackPitchFollowEnabled)
                .Skip(1)
                .Subscribe(enabled => {
                    Preferences.Default.PlaybackPitchFollowEnabled = enabled;
                    if (!enabled) {
                        PlaybackPitchFollowShowPath = false;
                        Preferences.Default.PlaybackPitchFollowShowPath = false;
                    }
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PlaybackPitchFollowSettingsChangedEvent());
                });
            this.WhenAnyValue(vm => vm.PlaybackPitchFollowSemitoneThreshold)
                .Skip(1)
                .Subscribe(threshold => {
                    Preferences.Default.PlaybackPitchFollowSemitoneThreshold = Math.Clamp(threshold, 0, 24);
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PlaybackPitchFollowSettingsChangedEvent());
                });
            this.WhenAnyValue(vm => vm.PlaybackPitchFollowVerticalPosition)
                .Skip(1)
                .Subscribe(position => {
                    Preferences.Default.PlaybackPitchFollowVerticalPosition = Math.Clamp(position, 0.15, 0.85);
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PlaybackPitchFollowSettingsChangedEvent());
                });
            this.WhenAnyValue(vm => vm.PlaybackPitchFollowFrameSmoothing)
                .Skip(1)
                .Subscribe(smoothing => {
                    Preferences.Default.PlaybackPitchFollowFrameSmoothing = Math.Clamp(smoothing, 0.05, 1);
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PlaybackPitchFollowSettingsChangedEvent());
                });
            this.WhenAnyValue(vm => vm.PlaybackPitchFollowShowPath)
                .Skip(1)
                .Subscribe(showPath => {
                    if (!Preferences.Default.PlaybackPitchFollowEnabled) {
                        return;
                    }
                    Preferences.Default.PlaybackPitchFollowShowPath = showPath;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PlaybackPitchFollowSettingsChangedEvent());
                });
            this.WhenAnyValue(vm => vm.UseModernPlayhead)
                .Skip(1)
                .Subscribe(useModernPlayhead => {
                    Preferences.Default.UseModernPlayhead = useModernPlayhead;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new NotesViewModel.PlayheadModeChangedEvent(useModernPlayhead));
                });
            this.WhenAnyValue(vm => vm.ExperimentalInvalidatePlaybackOnEdit)
                .Skip(1)
                .Subscribe(experimentalInvalidatePlaybackOnEdit => {
                    Preferences.Default.ExperimentalInvalidatePlaybackOnEdit = experimentalInvalidatePlaybackOnEdit;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.LockStartTime)
                .Skip(1)
                .Subscribe(lockStartTime => {
                    Preferences.Default.LockStartTime = lockStartTime;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.InstallToAdditionalSingersPath)
                .Skip(1)
                .Subscribe(additionalSingersPath => {
                    Preferences.Default.InstallToAdditionalSingersPath = additionalSingersPath;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.LoadDeepFolders)
                .Skip(1)
                .Subscribe(loadDeepFolders => {
                    Preferences.Default.LoadDeepFolderSinger = loadDeepFolders;
                    Preferences.Save();
                });
            void SavePreRenderEngine(Action apply) {
                apply();
                Preferences.SyncLegacyPreRenderFlag();
                Preferences.Save();
                DocManager.Inst.ExecuteCmd(new PreRenderNotification());
            }
            this.WhenAnyValue(vm => vm.PreRenderPlushie)
                .Skip(1)
                .Subscribe(v => SavePreRenderEngine(() => Preferences.Default.PreRenderPlushie = v));
            this.WhenAnyValue(vm => vm.PreRenderClassic)
                .Skip(1)
                .Subscribe(v => SavePreRenderEngine(() => Preferences.Default.PreRenderClassic = v));
            this.WhenAnyValue(vm => vm.PreRenderDiffSinger)
                .Skip(1)
                .Subscribe(v => SavePreRenderEngine(() => Preferences.Default.PreRenderDiffSinger = v));
            this.WhenAnyValue(vm => vm.PreRenderEnunu)
                .Skip(1)
                .Subscribe(v => SavePreRenderEngine(() => Preferences.Default.PreRenderEnunu = v));
            this.WhenAnyValue(vm => vm.PreRenderVogen)
                .Skip(1)
                .Subscribe(v => SavePreRenderEngine(() => Preferences.Default.PreRenderVogen = v));
            this.WhenAnyValue(vm => vm.PreRenderVoicevox)
                .Skip(1)
                .Subscribe(v => SavePreRenderEngine(() => Preferences.Default.PreRenderVoicevox = v));
            this.WhenAnyValue(vm => vm.Language)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(lang => {
                    Preferences.Default.Language = lang?.Name ?? string.Empty;
                    Preferences.Save();
                    App.SetLanguage(Preferences.Default.Language);
                });
            this.WhenAnyValue(vm => vm.SortingOrder)
                .Skip(1)
                .Subscribe(so => {
                    Preferences.Default.SortingOrder = so?.Name ?? null;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.ThemeName)
                .Subscribe(_ => SyncThemePickerSelection());
            this.WhenAnyValue(vm => vm.ThemeName)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(themeName => {
                    ThemeEditable = !BuiltInThemeLoader.IsBuiltInTheme(themeName)
                        && !CustomTheme.IsPackageTheme(themeName)
                        && !CustomTheme.IsHubTheme(themeName);
                    if (!IsThemeEditorOpen) {
                        Preferences.Default.ThemeName = themeName;
                        Preferences.Save();
                        App.SetTheme();
                    }
                });
            this.WhenAnyValue(vm => vm.UiScale)
                .Skip(1)
                .Subscribe(scale => {
                    scale = SnapUiScale(scale);
                    if (Math.Abs(UiScale - scale) > 0.0001) {
                        UiScale = scale;
                        return;
                    }
                    // While the slider is dragged, only update the label — apply on release.
                    if (uiScaleGestureActive) {
                        return;
                    }
                    CommitUiScale(scale);
                });
            this.WhenAnyValue(vm => vm.UiFontPath)
                .Skip(1)
                .Subscribe(path => {
                    Preferences.Default.UiFontPath = UiFontManager.IsSupportedFontPath(path) ? path : string.Empty;
                    Preferences.Save();
                    UiFontManager.Apply();
                    RefreshUiFontFamilies();
                });
            this.WhenAnyValue(vm => vm.UiFontFamily)
                .Skip(1)
                .Subscribe(family => {
                    Preferences.Default.UiFontFamily = family?.Trim() ?? string.Empty;
                    Preferences.Save();
                    UiFontManager.Apply();
                });
            this.WhenAnyValue(vm => vm.UseUiFontForNotes)
                .Skip(1)
                .Subscribe(useUiFont => {
                    Preferences.Default.UseUiFontForNotes = useUiFont;
                    Preferences.Save();
                    OpenUtau.App.Controls.TextLayoutCache.Clear();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.ThemeColorTemperature)
                .Skip(1)
                .Throttle(TimeSpan.FromMilliseconds(25))
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(temp => {
                    var clamped = ThemeTemperature.Clamp(temp);
                    if (clamped != ThemeColorTemperature) {
                        ThemeColorTemperature = clamped;
                        return;
                    }
                    Preferences.Default.ThemeTemperature = clamped;
                    Preferences.Save();
                    if (!IsThemeEditorOpen) {
                        App.SetTheme();
                        RefreshThemePickerItems();
                    }
                });
            this.WhenAnyValue(vm => vm.ThemeTintAmount)
                .Skip(1)
                .Throttle(TimeSpan.FromMilliseconds(25))
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(amount => {
                    var clamped = ThemeTint.ClampAmount(amount);
                    if (clamped != ThemeTintAmount) {
                        ThemeTintAmount = clamped;
                        return;
                    }
                    Preferences.Default.ThemeTintAmount = clamped;
                    Preferences.Save();
                    if (!IsThemeEditorOpen) {
                        App.SetTheme();
                        RefreshThemePickerItems();
                    }
                });
            this.WhenAnyValue(vm => vm.ThemeTintColor)
                .Skip(1)
                .Throttle(TimeSpan.FromMilliseconds(25))
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(color => {
                    Preferences.Default.ThemeTintColor = ThemeColorStorage.ToStorageString(
                        Color.FromArgb(255, color.R, color.G, color.B));
                    Preferences.Save();
                    if (!IsThemeEditorOpen && Preferences.Default.ThemeTintAmount > 0) {
                        App.SetTheme();
                        RefreshThemePickerItems();
                    }
                });
            this.WhenAnyValue(vm => vm.DegreeStyle)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(degreeStyle => {
                    Preferences.Default.DegreeStyle = degreeStyle;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));
                });
            this.WhenAnyValue(vm => vm.UseTrackColor)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(trackColor => {
                    Preferences.Default.UseTrackColor = trackColor;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("TrackColor"));
                });
            this.WhenAnyValue(vm => vm.TintPianoRollBackgroundWithTrackColor)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(tint => {
                    Preferences.Default.TintPianoRollBackgroundWithTrackColor = tint;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("TrackColor"));
                });
            this.WhenAnyValue(vm => vm.DefaultTrackColor)
                .Skip(1)
                .WhereNotNull()
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(trackColor => {
                    Preferences.Default.DefaultTrackColor = trackColor.Name;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.ShowPortrait)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(showPortrait => {
                    Preferences.Default.ShowPortrait = showPortrait;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Portrait"));
                });
            this.WhenAnyValue(vm => vm.ShowIcon)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(showIcon => {
                    Preferences.Default.ShowIcon = showIcon;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Portrait"));
                });
            this.WhenAnyValue(vm => vm.ShowGhostNotes)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(showGhostNotes => {
                    Preferences.Default.ShowGhostNotes = showGhostNotes;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));
                });
            this.WhenAnyValue(vm => vm.NoteHoverGlow)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(noteHoverGlow => {
                    Preferences.Default.NoteHoverGlow = noteHoverGlow;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.ReduceAnimations)
                .Skip(1)
                .Subscribe(reduceAnimations => {
                    Preferences.Default.ReduceAnimations = reduceAnimations;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.ShowPlaybackNoteHighlight)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(showPlaybackNoteHighlight => {
                    Preferences.Default.ShowPlaybackNoteHighlight = showPlaybackNoteHighlight;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("PlaybackNoteHighlight"));
                });
            this.WhenAnyValue(vm => vm.ShowPlaybackNoteBounce)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(showPlaybackNoteBounce => {
                    Preferences.Default.ShowPlaybackNoteBounce = showPlaybackNoteBounce;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("PlaybackNoteBounce"));
                });
            this.WhenAnyValue(vm => vm.DetachPianoRoll)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(detachPianoRoll => {
                    if (Preferences.Default.DetachPianoRoll == detachPianoRoll) {
                        return;
                    }
                    Preferences.Default.DetachPianoRoll = detachPianoRoll;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("Attachment"));
                });
            this.WhenAnyValue(vm => vm.ShowNoteBorder)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(showNoteBorder => {
                    Preferences.Default.ShowNoteBorder = showNoteBorder;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.NoteBorderThickness)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(thickness => {
                    var c = Math.Clamp(thickness, 0.5, 4);
                    Preferences.Default.NoteBorderThickness = c;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("TrackColor"));
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.NoteOpacity)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(opacity => {
                    var c = Math.Clamp(opacity, 0.05, 1);
                    Preferences.Default.NoteOpacity = c;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new PianorollRefreshEvent("TrackColor"));
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.SolidTickGridLines)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(solid => {
                    Preferences.Default.SolidTickGridLines = solid;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new TickGridLinesStyleChangedEvent());
                });
            this.WhenAnyValue(vm => vm.SolidExpPanelGridLines)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(solid => {
                    Preferences.Default.SolidExpPanelGridLines = solid;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new ExpressionCurveStyleChangedEvent());
                });
            this.WhenAnyValue(vm => vm.NoteCornerRadius)
                .Skip(1)
                .ObserveOn(AvaloniaUiScheduler.Instance)
                .Subscribe(r => {
                    var c = Math.Clamp(r, 0, 12);
                    Preferences.Default.NoteCornerRadius = c;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.Beta)
                .Skip(1)
                .Subscribe(beta => {
                    Preferences.Default.Beta = beta;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.PlaySineWhenNoSinger)
                .Skip(1)
                .Subscribe(playSine => {
                    Preferences.Default.PlaySineWhenNoSinger = playSine;
                    Preferences.Save();
                    DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
                    DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
                    MessageBus.Current.SendMessage(new TracksRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.AutosaveMode)
                .Skip(1)
                .Subscribe(mode => {
                    switch (mode) {
                        case 0:
                            Preferences.Default.AutosaveEnabled = true;
                            Preferences.Default.AutosaveInPlace = false;
                            break;
                        case 1:
                            Preferences.Default.AutosaveEnabled = true;
                            Preferences.Default.AutosaveInPlace = true;
                            break;
                        default:
                            Preferences.Default.AutosaveEnabled = false;
                            break;
                    }
                    this.RaisePropertyChanged(nameof(IsAutosaveEnabled));
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.AutosaveIntervalIndex)
                .Skip(1)
                .Subscribe(index => {
                    if (index < 0 || index >= AutosaveIntervals.Count) {
                        return;
                    }
                    Preferences.Default.AutosaveIntervalSec = int.Parse(AutosaveIntervals[index]);
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DeleteAutoSaveOnClose)
                .Skip(1)
                .Subscribe(deleteAutoSaveOnClose => {
                    Preferences.Default.DeleteAutoSaveOnClose = deleteAutoSaveOnClose;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.LyricsHelper)
                .Skip(1)
                .Subscribe(option => {
                    ActiveLyricsHelper.Inst.Set(option?.klass);
                    Preferences.Default.LyricHelper = option?.klass?.Name ?? string.Empty;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.LyricsHelperBrackets)
                .Skip(1)
                .Subscribe(brackets => {
                    Preferences.Default.LyricsHelperBrackets = brackets;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.RenderStatusInTrackBar)
                .Skip(1)
                .Subscribe(renderStatus => {
                    Preferences.Default.RenderStatusInTrackBar = renderStatus;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new TracksRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.OtoEditor)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.OtoEditor = index;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.NumRenderThreads)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.NumRenderThreads = index;
                    HighThreads = index > SafeMaxThreadCount ? true : false;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DefaultRenderer)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.DefaultRenderer = index;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.OnnxRunner)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.OnnxRunner = index;
                    Preferences.Save();
                    ToggleOnnxGpuDisplay(index == "DirectML" || index == "CUDA" || index == "WebGPU");
                });
            this.WhenAnyValue(vm => vm.OnnxGpu)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.OnnxGpu = index.deviceId;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.GameBackend)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.GameBackend = index == "GGML" ? "ggml" : "onnx";
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.RememberMid)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.RememberMid = index;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.RememberUst)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.RememberUst = index;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.RememberVsqx)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.RememberVsqx = index;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.Wayland)
                .Skip(1)
                .Subscribe(wayland => {
                    Preferences.Default.UseWayland = wayland;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DefaultSnapCurve)
                .Skip(1)
                .Subscribe(value => {
                    Preferences.Default.DefaultSnapCurve = value;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.ClearCacheOnQuit)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.ClearCacheOnQuit = index;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerSteps)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.DiffSingerSteps = index;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerStepsVariance)
                 .Skip(1)
                 .Subscribe(index => {
                     Preferences.Default.DiffSingerStepsVariance = index;
                     Preferences.Save();
                 });
            this.WhenAnyValue(vm => vm.DiffSingerStepsPitch)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.DiffSingerStepsPitch = index;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerDepth)
                .Skip(1)
                .Subscribe(index => {
                    Preferences.Default.DiffSingerDepth = index / 100;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerTensorCache)
                .Skip(1)
                .Subscribe(useCache => {
                    Preferences.Default.DiffSingerTensorCache = useCache;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerPhonemePanelMode)
                .Skip(1)
                .Subscribe(mode => {
                    Preferences.Default.DiffSingerPhonemePanelMode = mode;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.DiffSingerPhonemePanelAuto)
                .Skip(1)
                .Subscribe(auto => {
                    Preferences.Default.DiffSingerPhonemePanelAuto = auto;
                    Preferences.Save();
                    if (auto) {
                        MessageBus.Current.SendMessage(new DiffSingerPhonemePanelAutoApplyEvent());
                        DiffSingerPhonemePanelMode = Preferences.Default.DiffSingerPhonemePanelMode;
                    }
                });
            this.WhenAnyValue(vm => vm.DiffSingerVarianceLocalPitchPatch)
                .Skip(1)
                .Subscribe(useLocalPatch => {
                    Preferences.Default.DiffSingerVarianceLocalPitchPatch = useLocalPatch;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerAcousticLocalRetake)
                .Skip(1)
                .Subscribe(useLocalRetake => {
                    Preferences.Default.DiffSingerAcousticLocalRetake = useLocalRetake;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerUnvoicedConsonantAcousticF0Interpolate)
                .Skip(1)
                .Subscribe(enabled => {
                    Preferences.Default.DiffSingerUnvoicedConsonantAcousticF0Interpolate = enabled;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerShowAcousticF0PatchPreview)
                .Skip(1)
                .Subscribe(show => {
                    Preferences.Default.DiffSingerShowAcousticF0PatchPreview = show;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerAcousticFlatPitch)
                .Skip(1)
                .Subscribe(enabled => {
                    Preferences.Default.DiffSingerAcousticFlatPitch = enabled;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerAcousticF0ZeroEnabled)
                .Skip(1)
                .Subscribe(enabled => {
                    Preferences.Default.DiffSingerAcousticF0ZeroEnabled = enabled;
                    Preferences.Save();
                    // Only refresh expression picker visibility — do not force project re-render.
                    DocManager.Inst.ExecuteCmd(new ExpressionsSuggestedNotification());
                });
            this.WhenAnyValue(vm => vm.DiffSingerPhonemeVarianceRemap)
                .Skip(1)
                .Subscribe(enabled => {
                    Preferences.Default.DiffSingerPhonemeVarianceRemap = enabled;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerPitchSourceSinger)
                .Skip(1)
                .Subscribe(option => {
                    Preferences.Default.DiffSingerPitchSourceSingerId = option?.Id ?? string.Empty;
                    Preferences.Save();
                });
            this.WhenAnyValue(vm => vm.DiffSingerLangCodeHide)
                .Skip(1)
                .Subscribe(useCache => {
                    Preferences.Default.DiffSingerLangCodeHide = useCache;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.DiffSingerShowRenderPhraseBoundaries)
                .Skip(1)
                .Subscribe(showBoundaries => {
                    Preferences.Default.DiffSingerShowRenderPhraseBoundaries = showBoundaries;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.DiffSingerSmartMerge)
                .Skip(1)
                .Subscribe(smart => {
                    Preferences.Default.DiffSingerSmartMerge = smart;
                    Preferences.Save();
                    this.RaisePropertyChanged(nameof(DiffSingerManualMergeToggleEnabled));
                    this.RaisePropertyChanged(nameof(DiffSingerManualMergeControlsEnabled));
                    DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
                    DocManager.Inst.ExecuteCmd(new PreRenderNotification());
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.DiffSingerSmartMergeBoundaries)
                .Skip(1)
                .Subscribe(show => {
                    Preferences.Default.DiffSingerSmartMergeBoundaries = show;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.DiffSingerMergeOverlappingPhrases)
                .Skip(1)
                .Subscribe(merge => {
                    Preferences.Default.DiffSingerMergeOverlappingPhrases = merge;
                    Preferences.Save();
                    this.RaisePropertyChanged(nameof(DiffSingerManualMergeControlsEnabled));
                    DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.MergePhrasesSecIndex)
                .Skip(1)
                .Subscribe(index => {
                    if (index < 0 || index >= MergePhrasesSecValues.Length) {
                        return;
                    }
                    Preferences.Default.MergePhrasesSec = MergePhrasesSecValues[index];
                    Preferences.Save();
                    DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
                    DocManager.Inst.ExecuteCmd(new PreRenderNotification());
                });
            this.WhenAnyValue(vm => vm.DiffSingerMergeGapExtraIndex)
                .Skip(1)
                .Subscribe(index => {
                    if (index < 0 || index >= DiffSingerMergeGapExtraSecValues.Length) {
                        return;
                    }
                    Preferences.Default.DiffSingerMergeGapExtraSec = DiffSingerMergeGapExtraSecValues[index];
                    Preferences.Save();
                    DocManager.Inst.ExecuteCmd(new ValidateProjectNotification());
                    DocManager.Inst.ExecuteCmd(new PreRenderNotification());
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.DiffSingerShowPhonemeVarianceRemapPreview)
                .Skip(1)
                .Subscribe(showPreview => {
                    Preferences.Default.DiffSingerShowPhonemeVarianceRemapPreview = showPreview;
                    Preferences.Save();
                    MessageBus.Current.SendMessage(new NotesRefreshEvent());
                });
            this.WhenAnyValue(vm => vm.SkipRenderingMutedTracks)
                .Skip(1)
                .Subscribe(skipRenderingMutedTracks => {
                    Preferences.Default.SkipRenderingMutedTracks = skipRenderingMutedTracks;
                    Preferences.Save();
                });
        }

        public void TestAudioOutputDevice() {
            try {
                PlaybackManager.Inst.PlayTestSound();
            } catch (Exception e) {
                Log.Error(e, "Failed to play test sound.");
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification("Failed to play test sound.", e));
            }
        }

        public void OpenResamplerLocation() {
            try {
                string path = PathManager.Inst.ResamplersPath;
                Directory.CreateDirectory(path);
                OS.OpenFolder(path);
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        public void SetAddlSingersPath(string path) {
            Preferences.Default.AdditionalSingerPath = path;
            Preferences.Save();
            this.RaisePropertyChanged(nameof(AdditionalSingersPath));
        }

        public void SetVLabelerPath(string path) {
            Preferences.Default.VLabelerPath = path;
            Preferences.Save();
            this.RaisePropertyChanged(nameof(VLabelerPath));
        }

        public void SetSetParamPath(string path) {
            Preferences.Default.SetParamPath = path;
            Preferences.Save();
            this.RaisePropertyChanged(nameof(SetParamPath));
        }

        public void ResetUiScale() {
            uiScaleGestureActive = false;
            UiScale = 1.0;
            CommitUiScale(1.0);
        }

        /// <summary>Defer applying UI scale until the slider thumb is released.</summary>
        public void BeginUiScaleGesture() {
            uiScaleGestureActive = true;
        }

        public void EndUiScaleGesture() {
            if (!uiScaleGestureActive) {
                return;
            }
            uiScaleGestureActive = false;
            CommitUiScale(SnapUiScale(UiScale));
        }

        void CommitUiScale(double scale) {
            scale = SnapUiScale(scale);
            if (Math.Abs(UiScale - scale) > 0.0001) {
                UiScale = scale;
            }
            bool prefsChanged = Math.Abs(Preferences.Default.UiScale - scale) > 0.0001;
            Preferences.Default.UiScale = scale;
            if (prefsChanged) {
                Preferences.Save();
            }
            App.SetUiScale(scale);
        }

        /// <summary>Snap UI scale to 5% steps in [0.75, 2.0] (75% … 200%).</summary>
        public static double SnapUiScale(double scale) {
            scale = Math.Clamp(scale, 0.75, 2.0);
            return Math.Round(scale / 0.05) * 0.05;
        }

        public void SetUiFontPath(string path) {
            UiFontPath = path;
            UiFontFamily = UiFontManager.GetSuggestedFamilyName(path);
        }

        public void ResetUiFont() {
            UiFontPath = string.Empty;
            UiFontFamily = string.Empty;
        }

        private void RefreshUiFontFamilies() {
            UiFontFamilies = UiFontManager.GetAvailableFontFamilies();
            if (!string.IsNullOrWhiteSpace(UiFontFamily)
                && !UiFontFamilies.Contains(UiFontFamily, StringComparer.OrdinalIgnoreCase)) {
                UiFontFamilies.Insert(0, UiFontFamily);
            }
            this.RaisePropertyChanged(nameof(UiFontFamilies));
        }

        public void SetWinePath(string path) {
            Preferences.Default.WinePath = path;
            Preferences.Save();
            ToolsManager.Inst.Initialize();
            this.RaisePropertyChanged(nameof(WinePath));
        }

        public void RefreshDiffSingerPitchSourceOptions() {
            var noneLabel = ThemeManager.GetString("prefs.diffsinger.pitchsourcesinger.none") ?? "(None)";
            DiffSingerPitchSourceOptions = OpenUtau.Core.DiffSinger.DiffSingerPitchSource.ListOptions()
                .Select(o => string.IsNullOrEmpty(o.Id)
                    ? new OpenUtau.Core.DiffSinger.PitchSourceSingerOption(string.Empty, noneLabel)
                    : o)
                .ToList();
            string id = Preferences.Default.DiffSingerPitchSourceSingerId ?? string.Empty;
            int idx = DiffSingerPitchSourceOptions.FindIndex(o => o.Id == id);
            DiffSingerPitchSourceSinger = DiffSingerPitchSourceOptions[idx >= 0 ? idx : 0];
            this.RaisePropertyChanged(nameof(DiffSingerPitchSourceOptions));
        }

        void RefreshMergePhrasesSecLabels() {
            MergePhrasesSecs = new List<string> {
                ThemeManager.GetString("prefs.rendering.mergephrases.nolimit") ?? "No limit",
                "2.5",
                "5",
                "7.5",
                "10",
            };
            this.RaisePropertyChanged(nameof(MergePhrasesSecs));
        }

        void RefreshDiffSingerMergeGapExtraLabels() {
            DiffSingerMergeGapExtraLabels = new List<string> {
                ThemeManager.GetString("prefs.diffsinger.mergegapextra.sponly") ?? "SP only",
                "0.5",
                "1",
                "1.5",
            };
            this.RaisePropertyChanged(nameof(DiffSingerMergeGapExtraLabels));
        }

        static int IndexOfMergePhrasesSec(float sec) {
            var values = MergePhrasesSecValues;
            int best = 0;
            float bestDiff = Math.Abs(values[0] - sec);
            for (int i = 1; i < values.Length; i++) {
                float d = Math.Abs(values[i] - sec);
                if (d < bestDiff) {
                    best = i;
                    bestDiff = d;
                }
            }
            return best;
        }

        static int IndexOfMergeGapExtra(float sec) {
            var values = DiffSingerMergeGapExtraSecValues;
            int best = 0;
            float bestDiff = Math.Abs(values[0] - sec);
            for (int i = 1; i < values.Length; i++) {
                float d = Math.Abs(values[i] - sec);
                if (d < bestDiff) {
                    best = i;
                    bestDiff = d;
                }
            }
            return best;
        }

        public void RefreshThemes() {
            Colors.CustomTheme.ListThemes();
            _ = OudepLoaderRegistry.LoadAllAsync();
            this.RaisePropertyChanged(nameof(ThemeItems));
            RefreshThemePickerItems();
        }

        void RefreshThemePickerItems() {
            BuiltInThemePickerItems.Clear();
            foreach (var name in BuiltInThemeLoader.BaseThemeNames) {
                BuiltInThemePickerItems.Add(ThemePickerItemViewModel.FromThemeName(name));
            }

            BuiltInCustomThemePickerItems.Clear();
            foreach (var name in BuiltInThemeLoader.BuiltInCustomThemeNames) {
                BuiltInCustomThemePickerItems.Add(ThemePickerItemViewModel.FromThemeName(name));
            }

            Colors.CustomTheme.ListThemes();

            HubThemePickerItems.Clear();
            foreach (var name in Colors.CustomTheme.HubThemeNames) {
                HubThemePickerItems.Add(ThemePickerItemViewModel.FromThemeName(name));
            }

            CustomThemePickerItems.Clear();
            foreach (var name in Colors.CustomTheme.LocalThemeNames) {
                CustomThemePickerItems.Add(ThemePickerItemViewModel.FromThemeName(name));
            }
            CustomThemePickerItems.Add(ThemePickerItemViewModel.CreateAddTile());
            CustomThemePickerItems.Add(ThemePickerItemViewModel.CreateImportTile());
            SyncThemePickerSelection();
        }

        void SyncThemePickerSelection() {
            foreach (var item in BuiltInThemePickerItems) {
                item.IsSelected = item.Name == ThemeName;
            }
            foreach (var item in BuiltInCustomThemePickerItems) {
                item.IsSelected = item.Name == ThemeName;
            }
            foreach (var item in HubThemePickerItems) {
                item.IsSelected = item.Name == ThemeName;
            }
            foreach (var item in CustomThemePickerItems) {
                item.IsSelected = !item.IsActionTile && item.Name == ThemeName;
            }
        }

        public void ToggleOnnxGpuDisplay(bool show) {
            ShowOnnxGpu = show;
        }
    }
}
