using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {

    public class PathManager : SingletonBase<PathManager> {
        public const string AppDataFolderName = "OpenUtau-Lunai";
        public const string LegacyDataFolderName = "OpenUtau";

        public PathManager() {
            RootPath = Path.GetDirectoryName(Assembly.GetEntryAssembly().Location);
            if (OS.IsMacOS()) {
                string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                DataPath = Path.Combine(userHome, "Library", AppDataFolderName);
                LegacyDataPath = Path.Combine(userHome, "Library", LegacyDataFolderName);
                CachePath = Path.Combine(userHome, "Library", "Caches", AppDataFolderName);
                ShareLegacySingers = true;
                HomePathIsAscii = true;
                try {
                    // Deletes old cache nested under data path.
                    string oldCache = Path.Combine(DataPath, "Cache");
                    if (Directory.Exists(oldCache)) {
                        Directory.Delete(oldCache, true);
                    }
                } catch { }
            } else if (OS.IsLinux()) {
                string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
                if (string.IsNullOrEmpty(dataHome)) {
                    dataHome = Path.Combine(userHome, ".local", "share");
                }
                DataPath = Path.Combine(dataHome, AppDataFolderName);
                LegacyDataPath = Path.Combine(dataHome, LegacyDataFolderName);
                string cacheHome = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
                if (string.IsNullOrEmpty(cacheHome)) {
                    cacheHome = Path.Combine(userHome, ".cache");
                }
                CachePath = Path.Combine(cacheHome, AppDataFolderName);
                ShareLegacySingers = true;
                HomePathIsAscii = true;
            } else {
                // AppContext.BaseDirectory resolves to the app output dir in normal runs and
                // during dotnet test; Process.MainModule points at testhost.exe under xunit.
                string exePath = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
                string dataHome = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                LegacyDataPath = Path.Combine(dataHome, LegacyDataFolderName);
                // Velopack Portable ZIP also ships Update.exe + current\, but has a `.portable`
                // marker. That must NOT be treated as an installed app: prefs would jump to
                // Documents and feel "wiped", and anything under current\ is replaced on update.
                bool velopackPortable = IsVelopackPortableLayout(exePath);
                IsInstalled = IsWindowsInstalledLayout(exePath) && !velopackPortable;
                if (velopackPortable && TryGetVelopackPortableRoot(exePath, out var portableRoot)) {
                    // Stable folder next to Update.exe / .portable — outside current\.
                    DataPath = Path.Combine(portableRoot, PortableDataFolderName);
                    ShareLegacySingers = true;
                } else if (!IsInstalled) {
                    // Keep prefs out of TFM output folders (net8.0-windows → net10.0-windows would reset them).
                    DataPath = ResolveWindowsPortableDataPath(exePath);
                    ShareLegacySingers = false;
                } else {
                    // Setup / non-portable Velopack: never store prefs under current\ (replaced on update).
                    DataPath = Path.Combine(dataHome, AppDataFolderName);
                    ShareLegacySingers = true;
                }
                CachePath = Path.Combine(DataPath, "Cache");
                HomePathIsAscii = true;
                var etor = StringInfo.GetTextElementEnumerator(DataPath);
                while (etor.MoveNext()) {
                    string s = etor.GetTextElement();
                    if (s.Length != 1 || s[0] >= 128) {
                        HomePathIsAscii = false;
                        break;
                    }
                }
            }
        }

        public string RootPath { get; private set; }
        public string DataPath { get; private set; }
        /// <summary>Stock OpenUtau data folder used for shared singers (and one-time prefs migration).</summary>
        public string LegacyDataPath { get; private set; }
        public string CachePath { get; private set; }
        public bool HomePathIsAscii { get; private set; }
        public bool IsInstalled { get; private set; }
        /// <summary>When true, singers load from LegacyDataPath instead of Lunai DataPath.</summary>
        public bool ShareLegacySingers { get; private set; }

        /// <summary>
        /// True for NSIS installs (installed.txt) and Velopack Setup installs (Update.exe next to
        /// current\, without a <c>.portable</c> marker).
        /// </summary>
        public static bool IsWindowsInstalledLayout(string? exePath) {
            if (string.IsNullOrEmpty(exePath)) {
                return false;
            }
            if (IsVelopackPortableLayout(exePath)) {
                return false;
            }
            if (File.Exists(Path.Combine(exePath, "installed.txt"))) {
                return true;
            }
            if (File.Exists(Path.Combine(exePath, "Update.exe"))) {
                return true;
            }
            var parent = Directory.GetParent(exePath)?.FullName;
            return parent != null && File.Exists(Path.Combine(parent, "Update.exe"));
        }

        /// <summary>
        /// Velopack Portable ZIP root contains a zero-byte <c>.portable</c> marker (and usually
        /// Update.exe + current\). Prefs must live outside <c>current\</c>.
        /// </summary>
        public static bool IsVelopackPortableLayout(string? exePath) {
            return TryGetVelopackPortableRoot(exePath, out _);
        }

        /// <summary>
        /// Finds the portable root that owns <c>.portable</c> (exe dir or its parent when exe is
        /// under <c>current\</c>).
        /// </summary>
        public static bool TryGetVelopackPortableRoot(string? exePath, out string portableRoot) {
            portableRoot = string.Empty;
            if (string.IsNullOrEmpty(exePath)) {
                return false;
            }
            if (File.Exists(Path.Combine(exePath, ".portable"))) {
                portableRoot = exePath;
                return true;
            }
            var parent = Directory.GetParent(exePath)?.FullName;
            if (parent != null && File.Exists(Path.Combine(parent, ".portable"))) {
                portableRoot = parent;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Portable / local SDK output: keep user data beside the configuration folder, not inside
        /// <c>netX.Y-windows</c>, so TFM bumps do not create a fresh empty prefs.json.
        /// Plain publish folders keep prefs next to the exe.
        /// Velopack Portable uses <see cref="TryGetVelopackPortableRoot"/> +
        /// <see cref="PortableDataFolderName"/> (outside <c>current\</c>).
        /// Setup installs use <c>Documents\OpenUtau-Lunai</c>.
        /// </summary>
        public static string ResolveWindowsPortableDataPath(string? exePath) {
            if (string.IsNullOrEmpty(exePath)) {
                return exePath ?? string.Empty;
            }
            if (TryGetVelopackPortableRoot(exePath, out var portableRoot)) {
                return Path.Combine(portableRoot, PortableDataFolderName);
            }
            if (TryGetDotnetTfmOutputParent(exePath, out var configDir)) {
                return Path.Combine(configDir, PortableDataFolderName);
            }
            return exePath;
        }

        public const string PortableDataFolderName = AppDataFolderName + "-Data";

        /// <summary>net8.0 / net8.0-windows / net10.0-windows under bin/Debug|Release.</summary>
        public static bool IsDotnetTfmOutputFolderName(string? folderName) {
            if (string.IsNullOrEmpty(folderName)) {
                return false;
            }
            return Regex.IsMatch(folderName, @"^net\d+(\.\d+)*(-[A-Za-z0-9]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        static bool TryGetDotnetTfmOutputParent(string exePath, out string configDir) {
            configDir = string.Empty;
            var folderName = Path.GetFileName(exePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!IsDotnetTfmOutputFolderName(folderName)) {
                return false;
            }
            var parent = Directory.GetParent(exePath);
            if (parent == null) {
                return false;
            }
            configDir = parent.FullName;
            return true;
        }

        string SingersRoot => ShareLegacySingers ? LegacyDataPath : DataPath;
        public string SingersPathOld => Path.Combine(SingersRoot, "Content", "Singers");
        public string SingersPath => Path.Combine(SingersRoot, "Singers");
        public string AdditionalSingersPath => Preferences.Default.AdditionalSingerPath;
        public string SingersInstallPath => Preferences.Default.InstallToAdditionalSingersPath
            && !string.IsNullOrEmpty(Preferences.Default.AdditionalSingerPath)
                ? AdditionalSingersPath
                : SingersPath;
        public string ResamplersPath => Path.Combine(DataPath, "Resamplers");
        public string WavtoolsPath => Path.Combine(DataPath, "Wavtools");
        public string DependencyPath => Path.Combine(DataPath, "Dependencies");
        public string PluginsPath => Path.Combine(DataPath, "Plugins");
        public string DictionariesPath => Path.Combine(DataPath, "Dictionaries");
        public string TemplatesPath => Path.Combine(DataPath, "Templates");
        public string LogsPath => Path.Combine(DataPath, "Logs");
        public string LogFilePath => Path.Combine(DataPath, "Logs", "log.txt");
        public string CrashReportsPath => Path.Combine(DataPath, "CrashReports");
        public string PrefsFilePath => Path.Combine(DataPath, "prefs.json");
        public string ThemesPath => Path.Combine(DataPath, "Themes");
        public string TrackColorsPath => Path.Combine(DataPath, "TrackColors");
        public string ExpressionStylesPath => Path.Combine(DataPath, "ExpressionStyles");
        public string NotePresetsFilePath => Path.Combine(DataPath, "notepresets.json");
        public string BackupsPath => Path.Combine(DataPath, "Backups");

        public List<string> SingersPaths {
            get {
                var list = new List<string> { SingersPath };
                if (Directory.Exists(SingersPathOld)) {
                    list.Add(SingersPathOld);
                }
                if (Directory.Exists(AdditionalSingersPath)) {
                    list.Add(AdditionalSingersPath);
                }
                return list.Distinct().ToList();
            }
        }

        /// <summary>
        /// One-time copy of prefs/themes from stock OpenUtau into the Lunai data folder.
        /// Does not move singers. Skips files that already exist in the destination.
        /// </summary>
        public void TryMigrateFromLegacyOpenUtau() {
            try {
                if (string.IsNullOrEmpty(LegacyDataPath) || !Directory.Exists(LegacyDataPath)) {
                    return;
                }
                if (string.Equals(DataPath, LegacyDataPath, StringComparison.OrdinalIgnoreCase)) {
                    return;
                }
                if (File.Exists(PrefsFilePath)) {
                    return;
                }
                string legacyPrefs = Path.Combine(LegacyDataPath, "prefs.json");
                if (!File.Exists(legacyPrefs)) {
                    return;
                }

                Directory.CreateDirectory(DataPath);
                CopyFileIfMissing(legacyPrefs, PrefsFilePath);
                CopyFileIfMissing(
                    Path.Combine(LegacyDataPath, "notepresets.json"),
                    NotePresetsFilePath);
                CopyDirectoryContentsIfMissing(
                    Path.Combine(LegacyDataPath, "Themes"),
                    ThemesPath);
                CopyDirectoryContentsIfMissing(
                    Path.Combine(LegacyDataPath, "TrackColors"),
                    TrackColorsPath);
                Log.Information($"Migrated prefs/themes from {LegacyDataPath} to {DataPath}");
            } catch (Exception e) {
                Log.Error(e, "Failed to migrate prefs from legacy OpenUtau data folder.");
            }
        }

        /// <summary>
        /// Velopack Portable used to be mis-detected as installed and wrote prefs to
        /// <c>Documents\OpenUtau-Lunai</c>. When the stable portable data folder is empty, adopt
        /// those Documents prefs once so an update / path fix does not look like a settings wipe.
        /// </summary>
        public void TryMigrateVelopackPortableFromDocuments() {
            try {
                string exePath = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
                if (!IsVelopackPortableLayout(exePath)) {
                    return;
                }
                if (File.Exists(PrefsFilePath)) {
                    return;
                }
                string dataHome = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                string documentsLunai = Path.Combine(dataHome, AppDataFolderName);
                if (string.Equals(DataPath, documentsLunai, StringComparison.OrdinalIgnoreCase)) {
                    return;
                }
                string docsPrefs = Path.Combine(documentsLunai, "prefs.json");
                if (!File.Exists(docsPrefs)) {
                    return;
                }

                Directory.CreateDirectory(DataPath);
                CopyFileIfMissing(docsPrefs, PrefsFilePath);
                CopyFileIfMissing(
                    Path.Combine(documentsLunai, "notepresets.json"),
                    NotePresetsFilePath);
                CopyDirectoryContentsIfMissing(
                    Path.Combine(documentsLunai, "Themes"),
                    ThemesPath);
                CopyDirectoryContentsIfMissing(
                    Path.Combine(documentsLunai, "TrackColors"),
                    TrackColorsPath);
                CopyDirectoryContentsIfMissing(
                    Path.Combine(documentsLunai, "ExpressionStyles"),
                    ExpressionStylesPath);
                Log.Information(
                    $"Adopted Documents Lunai prefs into Velopack portable data folder: {documentsLunai} → {DataPath}");
            } catch (Exception e) {
                Log.Error(e, "Failed to migrate Velopack portable prefs from Documents.");
            }
        }

        /// <summary>
        /// Debug/Release SDK output only: adopt prefs from sibling <c>net*-windows</c> folders
        /// into <see cref="PortableDataFolderName"/>. No-op for:
        /// <list type="bullet">
        /// <item>Installed / Velopack builds (<c>Documents\OpenUtau-Lunai</c>)</item>
        /// <item>Shipped portable ZIP (exe not under a TFM folder — prefs stay next to exe)</item>
        /// </list>
        /// </summary>
        public void TryMigratePortableFromTfmOutputFolders() {
            try {
                if (IsInstalled || OS.IsMacOS() || OS.IsLinux()) {
                    return;
                }
                // Extra guard: never touch Documents\OpenUtau-Lunai or a flat portable ZIP folder.
                if (!IsPortableTfmSiblingDataPath(DataPath)) {
                    return;
                }
                string? exePath = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
                if (string.IsNullOrEmpty(exePath) || !TryGetDotnetTfmOutputParent(exePath, out var configDir)) {
                    return;
                }

                var sources = Directory.GetDirectories(configDir)
                    .Where(d => IsDotnetTfmOutputFolderName(Path.GetFileName(d)))
                    .Where(d => File.Exists(Path.Combine(d, "prefs.json")))
                    .Select(d => (
                        Dir: d,
                        Prefs: Path.Combine(d, "prefs.json"),
                        Info: new FileInfo(Path.Combine(d, "prefs.json"))))
                    .Where(x => x.Info.Exists)
                    .OrderByDescending(x => x.Info.Length)
                    .ThenByDescending(x => x.Info.LastWriteTimeUtc)
                    .ToList();
                if (sources.Count == 0) {
                    return;
                }

                var best = sources[0];
                Directory.CreateDirectory(DataPath);

                bool destMissing = !File.Exists(PrefsFilePath);
                bool destThinner = !destMissing
                    && new FileInfo(PrefsFilePath).Length + 1024 < best.Info.Length;
                if (destMissing || destThinner) {
                    File.Copy(best.Prefs, PrefsFilePath, overwrite: true);
                    Log.Information(
                        $"Adopted portable prefs from {best.Dir} → {DataPath} (tfm-folder migration)");
                }

                CopyFileIfMissing(Path.Combine(best.Dir, "notepresets.json"), NotePresetsFilePath);
                CopyDirectoryContentsIfMissing(Path.Combine(best.Dir, "Themes"), ThemesPath);
                CopyDirectoryContentsIfMissing(Path.Combine(best.Dir, "TrackColors"), TrackColorsPath);
                CopyDirectoryContentsIfMissing(Path.Combine(best.Dir, "ExpressionStyles"), ExpressionStylesPath);
                // Portable layout keeps singers/tools next to prefs; bring them along on TFM moves.
                CopyDirectoryContentsIfMissing(Path.Combine(best.Dir, "Singers"), SingersPath);
                CopyDirectoryContentsIfMissing(Path.Combine(best.Dir, "Plugins"), PluginsPath);
                CopyDirectoryContentsIfMissing(Path.Combine(best.Dir, "Resamplers"), ResamplersPath);
                CopyDirectoryContentsIfMissing(Path.Combine(best.Dir, "Wavtools"), WavtoolsPath);
                CopyDirectoryContentsIfMissing(Path.Combine(best.Dir, "Dictionaries"), DictionariesPath);
                CopyDirectoryContentsIfMissing(Path.Combine(best.Dir, "Templates"), TemplatesPath);
                CopyDirectoryContentsIfMissing(Path.Combine(best.Dir, "Dependencies"), DependencyPath);
            } catch (Exception e) {
                Log.Error(e, "Failed to migrate portable prefs from TFM output folders.");
            }
        }

        /// <summary>
        /// True only for <c>.../Debug|Release/OpenUtau-Lunai-Data</c> used by local SDK builds.
        /// </summary>
        public static bool IsPortableTfmSiblingDataPath(string? dataPath) {
            if (string.IsNullOrEmpty(dataPath)) {
                return false;
            }
            var name = Path.GetFileName(dataPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.Equals(name, PortableDataFolderName, StringComparison.OrdinalIgnoreCase);
        }

        static void CopyFileIfMissing(string source, string dest) {
            if (!File.Exists(source) || File.Exists(dest)) {
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(source, dest);
        }

        static void CopyDirectoryContentsIfMissing(string sourceDir, string destDir) {
            if (!Directory.Exists(sourceDir)) {
                return;
            }
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories)) {
                var relative = Path.GetRelativePath(sourceDir, file);
                var dest = Path.Combine(destDir, relative);
                if (File.Exists(dest)) {
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
            }
        }

        Regex invalid = new Regex("[\\x00-\\x1f<>:\"/\\\\|?*]|^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9]|CLOCK\\$)(\\.|$)|[\\.]$", RegexOptions.IgnoreCase);

        public string GetPartSavePath(string exportPath, string partName, int partNo) {
            var dir = Path.GetDirectoryName(exportPath);
            Directory.CreateDirectory(dir);
            var filename = Path.GetFileNameWithoutExtension(exportPath);
            var name = invalid.Replace(partName, "_");
            if (DocManager.Inst.Project.parts.FindAll(p => p is UVoicePart).Count(p => p.DisplayName == partName) > 1) {
                name += $"_{partNo:D2}";
            }
            return Path.Combine(dir, $"{filename}_{name}.ust");
        }

        public string GetExportPath(string exportPath, UTrack track) {
            var dir = Path.GetDirectoryName(exportPath);
            Directory.CreateDirectory(dir);
            var filename = Path.GetFileNameWithoutExtension(exportPath);
            var trackName = invalid.Replace(track.TrackName, "_");
            if (DocManager.Inst.Project.tracks.Count(t => t.TrackName == track.TrackName) > 1) {
                trackName += $"_{track.TrackNo:D2}";
            }
            return Path.Combine(dir, $"{filename}_{trackName}.wav");
        }

        public void ClearCache() {
            var files = Directory.GetFiles(CachePath);
            foreach (var file in files) {
                try {
                    File.Delete(file);
                } catch (Exception e) {
                    Log.Error(e, $"Failed to delete file {file}");
                }
            }
            var dirs = Directory.GetDirectories(CachePath);
            foreach (var dir in dirs) {
                try {
                    Directory.Delete(dir, true);
                } catch (Exception e) {
                    Log.Error(e, $"Failed to delete dir {dir}");
                }
            }
            // Drop the slot registry's cache and session: everything below is re-rendered.
            OpenUtau.Core.PlaybackManager.Inst.MixPlanner.Clear();
        }

        readonly static string[] sizes = { "B", "KB", "MB", "GB", "TB", "PB", "EB" };
        public string GetCacheSize() {
            if (!Directory.Exists(CachePath)) {
                return "0B";
            }
            var dir = new DirectoryInfo(CachePath);
            double size = dir.GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            int order = 0;
            while (size >= 1024 && order < sizes.Length - 1) {
                order++;
                size = size / 1024;
            }
            return $"{size:0.##}{sizes[order]}";
        }
    }
}
