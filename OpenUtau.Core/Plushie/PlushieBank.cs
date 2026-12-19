using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace OpenUtau.Core.Plushie {
    public sealed class PlushiePhonemePrototype {
        public string Phoneme { get; init; }
        public double BaseF0Hz { get; init; }
        /// <summary>vowel | nasal | liquid | semivowel | fricative | affricate | stop | silence</summary>
        public string Type { get; init; } = "vowel";
        /// <summary>
        /// Continuants time-warp the contour across the whole slot.
        /// Non-continuants pin the release to the end (BurstDurationMs / ReleaseFraction).
        /// </summary>
        public bool Stretch { get; init; } = true;
        public double NaturalDurationMs { get; init; } = 80.0;
        public double BurstDurationMs { get; init; } = 25.0;
        /// <summary>Fraction of contour frames that are release (stops/affricates).</summary>
        public double ReleaseFraction { get; init; } = 0.0;
        public bool Unvoiced { get; init; } = false;
        /// <summary>Pitch-band variants including this one; null = only self.</summary>
        public PlushiePhonemePrototype[] Variants { get; set; }
        /// <summary>"pitch" (default) or "exemplar" — how Variants are selected.</summary>
        public string VariantKind { get; set; } = "pitch";
        /// <summary>Optional best wav unit path (phase-4 unit selection).</summary>
        public string UnitWavPath { get; set; }
        public double UnitStartSec { get; set; }
        public double UnitDurSec { get; set; }

        string spPath;
        string apPath;
        string melPath;
        string harmPath;
        // Pack v2 blob slices (lazy seek); when set, paths above are unused.
        string blobPath;
        string blobDtype = "f32";
        long spOffset = -1;
        int spNBytes;
        long apOffset = -1;
        int apNBytes;
        long melOffset = -1;
        int melNBytes;
        long harmOffset = -1;
        int harmNBytes;
        double[] sp;
        double[] ap;
        double[] harmonicSp;
        double[] mel;
        int frames;
        int framesHint = 1;
        int spBinsHint;
        int melBinsHint;
        readonly object loadLock = new object();

        /// <summary>Row-major Sp[frame * bins + bin]; Frames==1 is a flat steady prototype.</summary>
        public double[] Sp {
            get { EnsureLoaded(); return sp; }
            init { sp = value; }
        }
        public double[] Ap {
            get { EnsureLoaded(); return ap; }
            init { ap = value; }
        }
        /// <summary>Optional harmonic envelope for HN-TRUE (same layout as Sp).</summary>
        public double[] HarmonicSp {
            get { EnsureLoaded(); return harmonicSp; }
            init { harmonicSp = value; }
        }
        /// <summary>ln-mel [frame * melBins + bin] for mel-native banks.</summary>
        public double[] Mel {
            get { EnsureLoaded(); return mel; }
            init { mel = value; }
        }
        public int Frames {
            get => frames > 0 ? frames : framesHint;
            init {
                frames = value;
                framesHint = Math.Max(1, value);
            }
        }
        public int SpBins {
            get {
                if (sp != null) {
                    int f = Frames;
                    return f < 1 ? 0 : sp.Length / f;
                }
                return spBinsHint;
            }
        }
        public int MelBins {
            get {
                if (mel != null) {
                    int f = Frames;
                    return f < 1 ? 0 : mel.Length / f;
                }
                return melBinsHint;
            }
        }

        /// <summary>Lazy stub: matrices read from disk on first Sp/Ap/Mel access.</summary>
        public static PlushiePhonemePrototype FromFiles(
                string phoneme, string type, bool stretch, double naturalMs, double burstMs,
                double releaseFrac, bool unvoiced, double baseF0,
                string spFile, string apFile, string melFile, string harmFile,
                int framesHint, int spBinsHint, int melBinsHint) {
            return new PlushiePhonemePrototype {
                Phoneme = phoneme,
                Type = type,
                Stretch = stretch,
                NaturalDurationMs = naturalMs,
                BurstDurationMs = burstMs,
                ReleaseFraction = releaseFrac,
                Unvoiced = unvoiced,
                BaseF0Hz = baseF0,
                spPath = spFile,
                apPath = apFile,
                melPath = melFile,
                harmPath = harmFile,
                framesHint = Math.Max(1, framesHint),
                spBinsHint = Math.Max(0, spBinsHint),
                melBinsHint = Math.Max(0, melBinsHint),
            };
        }

        /// <summary>Lazy stub backed by a pack v2 blob slice.</summary>
        public static PlushiePhonemePrototype FromBlob(
                string phoneme, string type, bool stretch, double naturalMs, double burstMs,
                double releaseFrac, bool unvoiced, double baseF0,
                string blobFile, string dtype,
                (long offset, int nbytes)? spSlice,
                (long offset, int nbytes)? apSlice,
                (long offset, int nbytes)? melSlice,
                (long offset, int nbytes)? harmSlice,
                int framesHint, int spBinsHint, int melBinsHint) {
            var p = new PlushiePhonemePrototype {
                Phoneme = phoneme,
                Type = type,
                Stretch = stretch,
                NaturalDurationMs = naturalMs,
                BurstDurationMs = burstMs,
                ReleaseFraction = releaseFrac,
                Unvoiced = unvoiced,
                BaseF0Hz = baseF0,
                blobPath = blobFile,
                blobDtype = string.IsNullOrEmpty(dtype) ? "f32" : dtype,
                framesHint = Math.Max(1, framesHint),
                spBinsHint = Math.Max(0, spBinsHint),
                melBinsHint = Math.Max(0, melBinsHint),
            };
            if (spSlice.HasValue) {
                p.spOffset = spSlice.Value.offset;
                p.spNBytes = spSlice.Value.nbytes;
            }
            if (apSlice.HasValue) {
                p.apOffset = apSlice.Value.offset;
                p.apNBytes = apSlice.Value.nbytes;
            }
            if (melSlice.HasValue) {
                p.melOffset = melSlice.Value.offset;
                p.melNBytes = melSlice.Value.nbytes;
            }
            if (harmSlice.HasValue) {
                p.harmOffset = harmSlice.Value.offset;
                p.harmNBytes = harmSlice.Value.nbytes;
            }
            return p;
        }

        void EnsureLoaded() {
            if (sp != null || mel != null) {
                return;
            }
            bool hasBlob = !string.IsNullOrEmpty(blobPath)
                && (spOffset >= 0 || melOffset >= 0);
            bool hasFiles = !string.IsNullOrEmpty(spPath) || !string.IsNullOrEmpty(melPath);
            if (!hasBlob && !hasFiles) {
                return;
            }
            lock (loadLock) {
                if (sp != null || mel != null) {
                    return;
                }
                int loadedFrames = 0;
                if (hasBlob) {
                    int f = Math.Max(1, framesHint);
                    if (spOffset >= 0 && spNBytes > 0 && apOffset >= 0 && apNBytes > 0) {
                        int bins = Math.Max(1, spBinsHint);
                        sp = PlushiePack.ReadBlobMatrix(blobPath, blobDtype, spOffset, spNBytes, f, bins);
                        ap = PlushiePack.ReadBlobMatrix(blobPath, blobDtype, apOffset, apNBytes, f, bins);
                        if (sp != null && sp.Length > 0) {
                            loadedFrames = f;
                        }
                    }
                    if (melOffset >= 0 && melNBytes > 0) {
                        int bins = Math.Max(1, melBinsHint > 0 ? melBinsHint : 128);
                        mel = PlushiePack.ReadBlobMatrix(blobPath, blobDtype, melOffset, melNBytes, f, bins);
                        if (loadedFrames < 1 && mel != null && mel.Length > 0) {
                            loadedFrames = f;
                        }
                    }
                    if (harmOffset >= 0 && harmNBytes > 0) {
                        int bins = Math.Max(1, spBinsHint);
                        harmonicSp = PlushiePack.ReadBlobMatrix(
                            blobPath, blobDtype, harmOffset, harmNBytes, f, bins);
                    }
                } else {
                    if (!string.IsNullOrEmpty(spPath) && File.Exists(spPath)
                            && !string.IsNullOrEmpty(apPath) && File.Exists(apPath)) {
                        sp = PlushieBank.ReadMatrix(spPath, out loadedFrames, out _);
                        ap = PlushieBank.ReadMatrix(apPath, out _, out _);
                    }
                    if (!string.IsNullOrEmpty(melPath) && File.Exists(melPath)) {
                        mel = PlushieBank.ReadMatrix(melPath, out int melFrames, out _);
                        if (loadedFrames < 1) {
                            loadedFrames = melFrames;
                        }
                    }
                    if (!string.IsNullOrEmpty(harmPath) && File.Exists(harmPath)) {
                        harmonicSp = PlushieBank.ReadMatrix(harmPath, out _, out _);
                    }
                }
                if (loadedFrames > 0) {
                    frames = loadedFrames;
                }
            }
        }
    }

    public sealed class PlushieTransition {
        public string Key { get; init; }
        public string Class { get; init; }
        public double LeftMs { get; init; }
        public double RightMs { get; init; }
        /// <summary>True when bins are residual vs endpoint lerp (format=residual_log).</summary>
        public bool IsResidual { get; init; }
        /// <summary>F0 center for pitch-band residual variants (0 = default/all).</summary>
        public double F0CenterHz { get; init; }
        /// <summary>Pitch-band residual variants for frequent pairs; null if none.</summary>
        public PlushieTransition[] PitchBands { get; set; }

        string spPath;
        string apPath;
        string blobPath;
        string blobDtype = "f32";
        long spOffset = -1;
        int spNBytes;
        long apOffset = -1;
        int apNBytes;
        int spBinsHint;
        int framesHint = 16;
        double[] sp;
        double[] ap;
        int frames;
        readonly object loadLock = new object();

        /// <summary>Lazy stub: matrices read from disk on first Sp/Ap/Frames access.</summary>
        public static PlushieTransition FromFiles(
                string key, string cls, double leftMs, double rightMs, bool residual,
                string spFile, string apFile, int framesHint, double f0CenterHz = 0) {
            return new PlushieTransition {
                Key = key,
                Class = cls ?? "",
                LeftMs = leftMs,
                RightMs = rightMs,
                IsResidual = residual,
                F0CenterHz = f0CenterHz,
                spPath = spFile,
                apPath = apFile,
                framesHint = Math.Max(2, framesHint),
            };
        }

        /// <summary>Lazy stub backed by a pack v2 blob slice.</summary>
        public static PlushieTransition FromBlob(
                string key, string cls, double leftMs, double rightMs, bool residual,
                string blobFile, string dtype,
                (long offset, int nbytes)? spSlice,
                (long offset, int nbytes)? apSlice,
                int framesHint, int spBinsHint, double f0CenterHz = 0) {
            var t = new PlushieTransition {
                Key = key,
                Class = cls ?? "",
                LeftMs = leftMs,
                RightMs = rightMs,
                IsResidual = residual,
                F0CenterHz = f0CenterHz,
                blobPath = blobFile,
                blobDtype = string.IsNullOrEmpty(dtype) ? "f32" : dtype,
                framesHint = Math.Max(2, framesHint),
                spBinsHint = Math.Max(0, spBinsHint),
            };
            if (spSlice.HasValue) {
                t.spOffset = spSlice.Value.offset;
                t.spNBytes = spSlice.Value.nbytes;
            }
            if (apSlice.HasValue) {
                t.apOffset = apSlice.Value.offset;
                t.apNBytes = apSlice.Value.nbytes;
            }
            return t;
        }

        /// <summary>In-memory trajectory (e.g. soft-blended pitch bands).</summary>
        public static PlushieTransition FromArrays(
                string key, string cls, double leftMs, double rightMs, bool residual,
                double[] sp, double[] ap, int frames, double f0CenterHz = 0) {
            return new PlushieTransition {
                Key = key,
                Class = cls ?? "",
                LeftMs = leftMs,
                RightMs = rightMs,
                IsResidual = residual,
                F0CenterHz = f0CenterHz,
                sp = sp,
                ap = ap,
                frames = frames,
            };
        }

        void EnsureLoaded() {
            if (sp != null && ap != null) {
                return;
            }
            lock (loadLock) {
                if (sp != null && ap != null) {
                    return;
                }
                if (!string.IsNullOrEmpty(blobPath) && spOffset >= 0 && apOffset >= 0) {
                    int f = Math.Max(2, framesHint);
                    int bins = Math.Max(1, spBinsHint > 0 ? spBinsHint : 1025);
                    sp = PlushiePack.ReadBlobMatrix(blobPath, blobDtype, spOffset, spNBytes, f, bins);
                    ap = PlushiePack.ReadBlobMatrix(blobPath, blobDtype, apOffset, apNBytes, f, bins);
                    if (sp != null && sp.Length > 0) {
                        frames = f;
                    }
                    return;
                }
                if (string.IsNullOrEmpty(spPath) || string.IsNullOrEmpty(apPath)) {
                    return;
                }
                if (!File.Exists(spPath) || !File.Exists(apPath)) {
                    return;
                }
                sp = PlushieBank.ReadFloatMatrix(spPath, out int rows, out _);
                ap = PlushieBank.ReadFloatMatrix(apPath, out _, out _);
                frames = rows;
            }
        }

        /// <summary>
        /// Absolute SP when !IsResidual; residual_log_sp when IsResidual
        /// (add onto lerp(log steadyA, log steadyB) at runtime).
        /// </summary>
        public double[] Sp {
            get { EnsureLoaded(); return sp; }
        }
        /// <summary>Absolute AP, or residual_ap when IsResidual.</summary>
        public double[] Ap {
            get { EnsureLoaded(); return ap; }
        }
        public int Frames {
            get {
                EnsureLoaded();
                return frames > 0 ? frames : framesHint;
            }
        }
        public int SpBins {
            get {
                var s = Sp;
                int f = Frames;
                return s == null || f < 1 ? 0 : s.Length / Math.Max(1, f);
            }
        }
    }

    public sealed class PlushieBank {
        public int SampleRate { get; private set; } = 44100;
        public double FramePeriodMs { get; private set; } = 5.0;
        public int FftSize { get; private set; } = 2048;
        public int SpBins { get; internal set; }
        public int MelBins { get; internal set; } = 128;
        /// <summary>"world" (SP/AP) or "mel" (ln-mel prototypes).</summary>
        public string FeatureFormat { get; internal set; } = "world";
        public bool IsMelFormat =>
            string.Equals(FeatureFormat, "mel", StringComparison.OrdinalIgnoreCase);
        public string Backend { get; private set; } = "worldline";
        public string Mode { get; private set; } = "world";
        public string Vocoder { get; private set; } = "pc_nsf_hifigan_44.1k_hop512_128bin_2025.02";
        /// <summary>NHVSing pack id (v3_3x / v3_2_1x / v3_2x) when backend is nhv.</summary>
        public string NhvModel { get; private set; } = PlushieNhvModel.IdV33;
        /// <summary>Path to units/index.json when present (phase-4).</summary>
        public string UnitsIndexPath { get; private set; }
        /// <summary>Plushie engine generation (v3 = pack + 6-band banks, no postfilter).</summary>
        public int EngineVersion { get; internal set; } = 3;
        public double TransitionLeftMs { get; private set; } = 40.0;
        public double TransitionRightMs { get; private set; } = 40.0;
        public int TransitionFrames { get; private set; } = 16;
        /// <summary>True when transitions/index.json has format=residual_log.</summary>
        public bool TransitionsAreResidual { get; private set; }
        public IReadOnlyDictionary<string, PlushiePhonemePrototype> Phonemes => phonemes;
        public IReadOnlyDictionary<string, PlushieTransition> Transitions => transitions;
        /// <summary>Vocal-color vowel packs keyed by color id (heavy, kawaii, …).</summary>
        public IReadOnlyDictionary<string, Dictionary<string, PlushiePhonemePrototype>> ColorPhonemes
            => colorPhonemes;
        /// <summary>Color ids in load order (matches character.yaml subbanks after standard).</summary>
        public IReadOnlyList<string> ColorIds => colorIds;

        readonly Dictionary<string, PlushiePhonemePrototype> phonemes =
            new Dictionary<string, PlushiePhonemePrototype>(StringComparer.Ordinal);
        readonly Dictionary<string, PlushieTransition> transitions =
            new Dictionary<string, PlushieTransition>(StringComparer.Ordinal);
        readonly Dictionary<string, PlushieTransition> classTransitions =
            new Dictionary<string, PlushieTransition>(StringComparer.Ordinal);
        readonly Dictionary<string, Dictionary<string, PlushiePhonemePrototype>> colorPhonemes =
            new Dictionary<string, Dictionary<string, PlushiePhonemePrototype>>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Optional shade residuals: colorId → (A|B → trajectory).</summary>
        readonly Dictionary<string, Dictionary<string, PlushieTransition>> colorTransitions =
            new Dictionary<string, Dictionary<string, PlushieTransition>>(StringComparer.OrdinalIgnoreCase);
        readonly List<string> colorIds = new List<string>();
        /// <summary>Color packs not yet indexed; loaded on first TryResolveColor.
        /// Value is either a loose color directory or a pack catalog .json path.</summary>
        readonly Dictionary<string, string> pendingColorDirs =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly object colorLoadLock = new object();
        string singerLocation;

        internal Dictionary<string, PlushiePhonemePrototype> PhonemesMutable => phonemes;
        internal Dictionary<string, PlushieTransition> TransitionsMutable => transitions;
        internal Dictionary<string, PlushieTransition> ClassTransitionsMutable => classTransitions;
        internal int PendingColorCount => pendingColorDirs.Count;

        internal void RegisterPendingColorPack(string colorId, string catalogOrDir) {
            if (string.IsNullOrEmpty(colorId) || string.IsNullOrEmpty(catalogOrDir)) {
                return;
            }
            if (colorPhonemes.ContainsKey(colorId) || pendingColorDirs.ContainsKey(colorId)) {
                return;
            }
            pendingColorDirs[colorId] = catalogOrDir;
            if (!colorIds.Exists(id => string.Equals(id, colorId, StringComparison.OrdinalIgnoreCase))) {
                colorIds.Add(colorId);
            }
        }

        internal void SetColorPhonemes(string colorId, Dictionary<string, PlushiePhonemePrototype> dict) {
            colorPhonemes[colorId] = dict;
        }

        internal void SetColorTransitions(string colorId, Dictionary<string, PlushieTransition> dict) {
            colorTransitions[colorId] = dict;
        }

        internal void SetTransitionTiming(double leftMs, double rightMs, int frames) {
            TransitionLeftMs = leftMs;
            TransitionRightMs = rightMs;
            if (frames > 1) {
                TransitionFrames = frames;
            }
        }

        internal void SetTransitionsResidual(bool residual) {
            TransitionsAreResidual = residual;
        }

        public static PlushieBank Load(string singerLocation) {
            var bank = new PlushieBank();
            bank.singerLocation = singerLocation;
            var yamlPath = Path.Combine(singerLocation, "plushie.yaml");
            var metaPath = Path.Combine(singerLocation, "meta.json");
            if (File.Exists(metaPath)) {
                using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                ApplyJson(bank, doc.RootElement);
            }
            if (File.Exists(yamlPath)) {
                foreach (var line in File.ReadAllLines(yamlPath)) {
                    var t = line.Trim();
                    if (t.StartsWith("#") || string.IsNullOrEmpty(t)) {
                        continue;
                    }
                    if (t.StartsWith("sample_rate:")) {
                        bank.SampleRate = int.Parse(t.Substring("sample_rate:".Length).Trim());
                    } else if (t.StartsWith("frame_period_ms:")) {
                        bank.FramePeriodMs = double.Parse(
                            t.Substring("frame_period_ms:".Length).Trim(),
                            System.Globalization.CultureInfo.InvariantCulture);
                    } else if (t.StartsWith("fft_size:")) {
                        bank.FftSize = int.Parse(t.Substring("fft_size:".Length).Trim());
                    } else if (t.StartsWith("backend:")) {
                        bank.Backend = t.Substring("backend:".Length).Trim().Trim('"');
                    } else if (t.StartsWith("mode:")) {
                        bank.Mode = t.Substring("mode:".Length).Trim().Trim('"');
                    } else if (t.StartsWith("vocoder:")) {
                        bank.Vocoder = t.Substring("vocoder:".Length).Trim().Trim('"');
                    } else if (t.StartsWith("nhv_model:")) {
                        bank.NhvModel = t.Substring("nhv_model:".Length).Trim().Trim('"');
                    } else if (t.StartsWith("engine_version:")) {
                        if (int.TryParse(t.Substring("engine_version:".Length).Trim(), out int engVer)) {
                            bank.EngineVersion = engVer;
                        }
                    } else if (t.StartsWith("format:") || t.StartsWith("feature_format:")) {
                        int colon = t.IndexOf(':');
                        bank.FeatureFormat = t.Substring(colon + 1).Trim().Trim('"');
                    } else if (t.StartsWith("mel_bins:")) {
                        bank.MelBins = int.Parse(t.Substring("mel_bins:".Length).Trim());
                    }
                }
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            // Prefer pack v2 (few catalog JSON + blobs) over loose thousands-of-files tree.
            if (PlushiePack.TryLoad(bank, singerLocation)) {
                string unitsIdxPack = Path.Combine(singerLocation, "units", "index.json");
                if (File.Exists(unitsIdxPack)) {
                    bank.UnitsIndexPath = unitsIdxPack;
                }
                Serilog.Log.Information(
                    "Plushie bank load {Loc}: pack v2 total={TotalMs}ms ({PhoneCount} phones, {ColorCount} colors deferred)",
                    singerLocation, sw.ElapsedMilliseconds,
                    bank.phonemes.Count, bank.pendingColorDirs.Count);
                return bank;
            }

            LoadPhonemes(bank, bank.phonemes, Path.Combine(singerLocation, "phonemes"));
            long phonemesMs = sw.ElapsedMilliseconds;
            ApplyPhonemeAliases(bank, bank.phonemes, singerLocation, colorId: null);
            long aliasesMs = sw.ElapsedMilliseconds;
            LoadColorPacks(bank, singerLocation);
            long colorsMs = sw.ElapsedMilliseconds;
            LoadTransitions(bank, singerLocation);
            long transitionsMs = sw.ElapsedMilliseconds;
            string unitsIdx = Path.Combine(singerLocation, "units", "index.json");
            if (File.Exists(unitsIdx)) {
                bank.UnitsIndexPath = unitsIdx;
            }
            // Auto-detect mel banks when meta forgot format but mel.bin files exist.
            // MelBins hint is set at index time — do not touch Mel (would force-load matrices).
            if (!bank.IsMelFormat) {
                foreach (var p in bank.phonemes.Values) {
                    if (p != null && p.MelBins > 0) {
                        bank.FeatureFormat = "mel";
                        bank.MelBins = p.MelBins;
                        break;
                    }
                }
            }
            Serilog.Log.Information(
                "Plushie bank load {Loc}: phonemes={PhonemesMs}ms aliases={AliasesMs}ms colors={ColorsMs}ms transitions={TransMs}ms total={TotalMs}ms ({PhoneCount} phones, {ColorCount} colors deferred)",
                singerLocation,
                phonemesMs,
                aliasesMs - phonemesMs,
                colorsMs - aliasesMs,
                transitionsMs - colorsMs,
                sw.ElapsedMilliseconds,
                bank.phonemes.Count,
                bank.pendingColorDirs.Count);
            return bank;
        }

        static void LoadColorPacks(PlushieBank bank, string singerLocation) {
            var colorsRoot = Path.Combine(singerLocation, "phonemes", "colors");
            if (!Directory.Exists(colorsRoot)) {
                return;
            }
            var ordered = new List<string>();
            var indexPath = Path.Combine(colorsRoot, "index.json");
            if (File.Exists(indexPath)) {
                try {
                    using var doc = JsonDocument.Parse(File.ReadAllText(indexPath));
                    if (doc.RootElement.TryGetProperty("colors", out var arr)
                        && arr.ValueKind == JsonValueKind.Array) {
                        foreach (var el in arr.EnumerateArray()) {
                            string id = el.ValueKind == JsonValueKind.String
                                ? el.GetString()
                                : (el.TryGetProperty("id", out var idEl) ? idEl.GetString() : null);
                            if (!string.IsNullOrWhiteSpace(id)) {
                                ordered.Add(id.Trim());
                            }
                        }
                    }
                } catch {
                    // Fall through to directory scan.
                }
            }
            if (ordered.Count == 0) {
                foreach (var dir in Directory.GetDirectories(colorsRoot)) {
                    ordered.Add(Path.GetFileName(dir));
                }
                ordered.Sort(StringComparer.OrdinalIgnoreCase);
            }
            // Only register color ids + dirs here. Full meta/bin indexing is deferred
            // until the color is first used (TryResolveColor) — avoids ~1–2s × N colors
            // on every singer attach.
            foreach (var id in ordered) {
                var dir = Path.Combine(colorsRoot, id);
                if (!Directory.Exists(dir)
                        || bank.colorPhonemes.ContainsKey(id)
                        || bank.pendingColorDirs.ContainsKey(id)
                        || bank.colorIds.Contains(id)) {
                    continue;
                }
                bool hasMeta = false;
                foreach (var _ in Directory.EnumerateFiles(dir, "*.meta.json")) {
                    hasMeta = true;
                    break;
                }
                if (!hasMeta) {
                    continue;
                }
                bank.pendingColorDirs[id] = dir;
                bank.colorIds.Add(id);
            }
            if (bank.pendingColorDirs.Count > 0) {
                Serilog.Log.Debug(
                    "Plushie colors: deferred load of {Count} packs ({Ids})",
                    bank.pendingColorDirs.Count,
                    string.Join(", ", bank.pendingColorDirs.Keys));
            }
        }

        void EnsureColorLoaded(string colorId) {
            if (string.IsNullOrEmpty(colorId)) {
                return;
            }
            if (colorPhonemes.ContainsKey(colorId)) {
                return;
            }
            string bare = colorId;
            int slash = colorId.LastIndexOf('/');
            if (slash >= 0 && slash < colorId.Length - 1) {
                bare = colorId.Substring(slash + 1);
            }
            if (!string.Equals(bare, colorId, StringComparison.Ordinal)
                    && colorPhonemes.ContainsKey(bare)) {
                return;
            }
            lock (colorLoadLock) {
                if (colorPhonemes.ContainsKey(colorId)
                        || colorPhonemes.ContainsKey(bare)) {
                    return;
                }
                string id = pendingColorDirs.ContainsKey(colorId)
                    ? colorId
                    : (pendingColorDirs.ContainsKey(bare) ? bare : null);
                if (id == null) {
                    return;
                }
                string path = pendingColorDirs[id];
                var sw = System.Diagnostics.Stopwatch.StartNew();
                pendingColorDirs.Remove(id);
                // Pack v2: pending value is a *.catalog.json path.
                if (path.EndsWith(".catalog.json", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                            && path.IndexOf($"{Path.DirectorySeparatorChar}pack{Path.DirectorySeparatorChar}",
                                StringComparison.OrdinalIgnoreCase) >= 0) {
                    PlushiePack.LoadColorCatalog(this, id, path);
                    colorPhonemes.TryGetValue(id, out var packed);
                    Serilog.Log.Debug(
                        "Plushie color {Id}: pack-loaded {Count} phonemes in {Ms}ms",
                        id, packed?.Count ?? 0, sw.ElapsedMilliseconds);
                    return;
                }
                var dict = new Dictionary<string, PlushiePhonemePrototype>(StringComparer.Ordinal);
                LoadPhonemes(this, dict, path);
                ApplyPhonemeAliases(this, dict, singerLocation, colorId: id);
                if (dict.Count == 0) {
                    Serilog.Log.Debug(
                        "Plushie color {Id}: empty after load ({Ms}ms)", id, sw.ElapsedMilliseconds);
                    return;
                }
                colorPhonemes[id] = dict;
                LoadColorTransitions(this, id, path);
                Serilog.Log.Debug(
                    "Plushie color {Id}: loaded {Count} phonemes in {Ms}ms",
                    id, dict.Count, sw.ElapsedMilliseconds);
            }
        }

        /// <summary>
        /// Resolve a phoneme in a vocal-color pack (vowels + shade consonants).
        /// Missing keys return false — caller keeps the standard prototype.
        /// </summary>
        public bool TryResolveColor(string colorId, string phoneme, out PlushiePhonemePrototype proto) {
            proto = null;
            if (string.IsNullOrEmpty(colorId) || string.IsNullOrEmpty(phoneme)) {
                return false;
            }
            EnsureColorLoaded(colorId);
            if (!colorPhonemes.TryGetValue(colorId, out var pack) || pack == null) {
                // Accept bare suffix without path prefixes (embeds/heavy → heavy).
                string bare = colorId;
                int slash = colorId.LastIndexOf('/');
                if (slash >= 0 && slash < colorId.Length - 1) {
                    bare = colorId.Substring(slash + 1);
                }
                if (!string.Equals(bare, colorId, StringComparison.Ordinal)) {
                    EnsureColorLoaded(bare);
                }
                if (!colorPhonemes.TryGetValue(bare, out pack) || pack == null) {
                    return false;
                }
            }
            return TryResolveIn(pack, phoneme, out proto) && proto != null;
        }

        /// <summary>Map CLR / subbank suffix to a color pack id (null = standard).</summary>
        public string ColorIdFromSuffix(string suffix) {
            if (string.IsNullOrWhiteSpace(suffix)) {
                return null;
            }
            string s = suffix.Trim();
            int slash = s.LastIndexOf('/');
            if (slash >= 0 && slash < s.Length - 1) {
                s = s.Substring(slash + 1);
            }
            if (s.Equals("standard", StringComparison.OrdinalIgnoreCase)
                || s.Equals("default", StringComparison.OrdinalIgnoreCase)
                || s.Equals("main", StringComparison.OrdinalIgnoreCase)) {
                return null;
            }
            if (colorPhonemes.ContainsKey(s) || pendingColorDirs.ContainsKey(s)) {
                return s;
            }
            foreach (var id in colorIds) {
                if (s.Equals(id, StringComparison.OrdinalIgnoreCase)
                    || s.EndsWith(id, StringComparison.OrdinalIgnoreCase)) {
                    return id;
                }
            }
            return null;
        }

        static bool TryResolveIn(
                Dictionary<string, PlushiePhonemePrototype> map,
                string phoneme,
                out PlushiePhonemePrototype primary) {
            primary = null;
            if (string.IsNullOrEmpty(phoneme) || map == null) {
                return false;
            }
            if (!map.TryGetValue(phoneme, out primary)) {
                var canonical = ToCanonicalPhoneme(phoneme);
                if (!string.Equals(canonical, phoneme, StringComparison.Ordinal)) {
                    map.TryGetValue(canonical, out primary);
                }
            }
            if (primary == null && phoneme.StartsWith("ru/", StringComparison.OrdinalIgnoreCase)) {
                map.TryGetValue(phoneme.Substring(3), out primary);
            } else if (primary == null && !phoneme.Contains('/')) {
                map.TryGetValue("ru/" + phoneme, out primary);
            }
            return primary != null;
        }

        static void LoadPhonemes(
                PlushieBank bank,
                Dictionary<string, PlushiePhonemePrototype> target,
                string phonemeDir) {
            if (!Directory.Exists(phonemeDir) || target == null) {
                return;
            }
            // One directory listing + HashSet lookups beats hundreds of File.Exists /
            // GetFiles passes (slow under AV on large singer folders).
            var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var metaNames = new List<string>();
            foreach (var path in Directory.EnumerateFiles(phonemeDir)) {
                string name = Path.GetFileName(path);
                fileNames.Add(name);
                if (name.EndsWith(".meta.json", StringComparison.OrdinalIgnoreCase)) {
                    metaNames.Add(name);
                }
            }
            bool HasFile(string name) => fileNames.Contains(name);
            int metasLoaded = 0;

            foreach (var metaName in metaNames) {
                var stem = metaName.Substring(0, metaName.Length - ".meta.json".Length);
                // Skip variant-only meta if any (we only write base stem.meta.json).
                if (stem.Contains("__p") || stem.Contains("__e")) {
                    continue;
                }
                string metaPath = Path.Combine(phonemeDir, metaName);
                string phoneme;
                string type;
                bool stretch;
                double naturalMs;
                double burstMs;
                double releaseFrac = 0;
                bool unvoiced;
                string defaultVariant = null;
                string variantKind = "pitch";
                int metaFrames = 0;
                int metaSpBins = 0;
                int metaMelBins = 0;
                var variantSpecs = new List<(string id, string suffix, double f0)>();

                using (var fs = File.OpenRead(metaPath))
                using (var doc = JsonDocument.Parse(fs)) {
                    var root = doc.RootElement;
                    phoneme = root.TryGetProperty("phoneme", out var pe)
                        ? pe.GetString()
                        : ToCanonicalPhoneme(FromFileStem(stem));
                    type = root.TryGetProperty("type", out var te) ? te.GetString() ?? InferType(phoneme) : InferType(phoneme);
                    stretch = root.TryGetProperty("stretch", out var se) ? se.GetBoolean() : IsContinuant(type);
                    naturalMs = root.TryGetProperty("natural_duration_ms", out var ne) ? ne.GetDouble() : DefaultNaturalMs(type);
                    burstMs = root.TryGetProperty("burst_duration_ms", out var be) ? be.GetDouble() : DefaultBurstMs(phoneme, type);
                    releaseFrac = root.TryGetProperty("release_fraction", out var rf) ? rf.GetDouble() : 0;
                    unvoiced = root.TryGetProperty("unvoiced", out var ue) ? ue.GetBoolean() : IsUnvoiced(phoneme);
                    if (root.TryGetProperty("variant_kind", out var vk)) {
                        variantKind = vk.GetString() ?? "pitch";
                    }
                    if (root.TryGetProperty("fft_size", out var fft)) {
                        bank.FftSize = fft.GetInt32();
                    }
                    if (root.TryGetProperty("frames", out var frEl)) {
                        metaFrames = frEl.GetInt32();
                    }
                    if (root.TryGetProperty("sp_bins", out var bins)) {
                        metaSpBins = bins.GetInt32();
                        bank.SpBins = metaSpBins;
                    }
                    if (root.TryGetProperty("mel_bins", out var mb)) {
                        metaMelBins = mb.GetInt32();
                        bank.MelBins = metaMelBins;
                    }
                    if (root.TryGetProperty("file_stem", out var fsEl)) {
                        stem = fsEl.GetString() ?? stem;
                    }
                    defaultVariant = root.TryGetProperty("default_variant", out var dv) ? dv.GetString() : null;
                    if (root.TryGetProperty("variants", out var vars) && vars.ValueKind == JsonValueKind.Array) {
                        foreach (var v in vars.EnumerateArray()) {
                            string id = v.TryGetProperty("id", out var idEl) ? idEl.GetString() : "p0";
                            string suffix = v.TryGetProperty("stem_suffix", out var su) ? su.GetString() ?? "" : "";
                            double f0 = v.TryGetProperty("f0_center_hz", out var f0El) ? f0El.GetDouble() : 0;
                            variantSpecs.Add((id, suffix ?? "", f0));
                        }
                    }
                }

                if (variantSpecs.Count == 0) {
                    variantSpecs.Add((defaultVariant ?? "p0", "", 0));
                }

                var loaded = new List<PlushiePhonemePrototype>();
                PlushiePhonemePrototype primary = null;
                foreach (var (id, suffix, f0Hint) in variantSpecs) {
                    string spName = stem + suffix + ".sp.bin";
                    string apName = stem + suffix + ".ap.bin";
                    string melName = stem + suffix + ".mel.bin";
                    string harmName = stem + suffix + ".hsp.bin";
                    bool hasWorld = HasFile(spName) && HasFile(apName);
                    bool hasMel = HasFile(melName);
                    if (!hasWorld && !hasMel) {
                        continue;
                    }
                    var spPath = hasWorld ? Path.Combine(phonemeDir, spName) : null;
                    var apPath = hasWorld ? Path.Combine(phonemeDir, apName) : null;
                    var melPath = hasMel ? Path.Combine(phonemeDir, melName) : null;
                    var harmPath = HasFile(harmName) ? Path.Combine(phonemeDir, harmName) : null;
                    int frames = 0, spCols = 0, melCols = 0;
                    // Prefer dimensions from meta.json — avoid opening every .bin header.
                    bool trustMeta = metaFrames > 0
                        && (metaSpBins > 0 || metaMelBins > 0)
                        && string.IsNullOrEmpty(suffix);
                    if (trustMeta) {
                        frames = metaFrames;
                        spCols = hasWorld ? metaSpBins : 0;
                        melCols = hasMel ? (metaMelBins > 0 ? metaMelBins : bank.MelBins) : 0;
                        if (hasWorld && spCols > 0) {
                            bank.SpBins = spCols;
                        }
                        if (hasMel && melCols > 0) {
                            bank.MelBins = melCols;
                            bank.FeatureFormat = "mel";
                        }
                    } else {
                        if (hasWorld) {
                            if (!PeekMatrixHeader(spPath, out frames, out spCols) || frames < 1) {
                                continue;
                            }
                            bank.SpBins = spCols;
                        }
                        if (hasMel) {
                            if (PeekMatrixHeader(melPath, out int melFrames, out melCols) && melFrames > 0) {
                                if (frames < 1) {
                                    frames = melFrames;
                                }
                                bank.MelBins = melCols;
                                bank.FeatureFormat = "mel";
                            } else if (!hasWorld) {
                                continue;
                            }
                        }
                    }
                    if (frames < 1) {
                        continue;
                    }
                    var proto = PlushiePhonemePrototype.FromFiles(
                        phoneme, type, stretch,
                        Math.Max(15.0, naturalMs), Math.Max(10.0, burstMs),
                        Math.Clamp(releaseFrac, 0, 0.95), unvoiced, f0Hint,
                        spPath, apPath, melPath, harmPath,
                        frames, spCols, melCols);
                    loaded.Add(proto);
                    if (string.IsNullOrEmpty(suffix) || id == defaultVariant || primary == null) {
                        primary = proto;
                    }
                }

                // Legacy: no meta variants, just stem.sp.bin
                if (loaded.Count == 0) {
                    string spName = stem + ".sp.bin";
                    string apName = stem + ".ap.bin";
                    if (!HasFile(spName)) {
                        continue;
                    }
                    if (!HasFile(apName)) {
                        apName = FromFileStem(stem) + ".ap.bin";
                        if (!HasFile(apName)) {
                            continue;
                        }
                    }
                    var spPath = Path.Combine(phonemeDir, spName);
                    var apPath = Path.Combine(phonemeDir, apName);
                    int frames;
                    int cols;
                    if (metaFrames > 0 && metaSpBins > 0) {
                        frames = metaFrames;
                        cols = metaSpBins;
                    } else if (!PeekMatrixHeader(spPath, out frames, out cols) || frames < 1) {
                        continue;
                    }
                    bank.SpBins = cols;
                    primary = PlushiePhonemePrototype.FromFiles(
                        phoneme, type, stretch,
                        Math.Max(15.0, naturalMs), Math.Max(10.0, burstMs),
                        Math.Clamp(releaseFrac, 0, 0.95), unvoiced, 220,
                        spPath, apPath, null, null, frames, cols, 0);
                    loaded.Add(primary);
                }

                if (primary == null) {
                    continue;
                }
                var arr = loaded.ToArray();
                foreach (var p in arr) {
                    p.Variants = arr;
                    p.VariantKind = variantKind;
                }
                target[phoneme] = primary;
                metasLoaded++;
                // Also index bare / ru/ aliases for Russian keys.
                var bare = Bare(phoneme);
                if (phoneme.StartsWith("ru/", StringComparison.Ordinal) && !target.ContainsKey(bare)) {
                    target[bare] = primary;
                }
            }

            // Orphan legacy *.sp.bin without meta — only when folder has no metas.
            if (metasLoaded > 0) {
                return;
            }
            foreach (var spName in fileNames) {
                if (!spName.EndsWith(".sp.bin", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }
                var stem = spName.Substring(0, spName.Length - ".sp.bin".Length);
                if (stem.Contains("__p") || stem.Contains("__e")) {
                    continue;
                }
                var phoneme = ToCanonicalPhoneme(FromFileStem(stem));
                if (target.ContainsKey(phoneme)) {
                    continue;
                }
                if (HasFile(stem + ".meta.json")) {
                    continue;
                }
                string apName = stem + ".ap.bin";
                if (!HasFile(apName)) {
                    continue;
                }
                var spPath = Path.Combine(phonemeDir, spName);
                var apPath = Path.Combine(phonemeDir, apName);
                if (!PeekMatrixHeader(spPath, out int frames, out int cols) || frames < 1) {
                    continue;
                }
                bank.SpBins = cols;
                string type = InferType(phoneme);
                var proto = PlushiePhonemePrototype.FromFiles(
                    phoneme, type, IsContinuant(type),
                    DefaultNaturalMs(type), DefaultBurstMs(phoneme, type),
                    0, IsUnvoiced(phoneme), 220,
                    spPath, apPath, null, null, frames, cols, 0);
                proto.Variants = new[] { proto };
                target[phoneme] = proto;
            }
        }

        static void LoadTransitions(PlushieBank bank, string singerLocation) {
            var indexPath = Path.Combine(singerLocation, "transitions", "index.json");
            if (!File.Exists(indexPath)) {
                return;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(indexPath));
            var root = doc.RootElement;
            if (root.TryGetProperty("left_ms", out var lm)) {
                bank.TransitionLeftMs = lm.GetDouble();
            }
            if (root.TryGetProperty("right_ms", out var rm)) {
                bank.TransitionRightMs = rm.GetDouble();
            }
            if (root.TryGetProperty("frames", out var fr)) {
                bank.TransitionFrames = fr.GetInt32();
            }
            bool residual = false;
            if (root.TryGetProperty("format", out var fmt)) {
                var fs = fmt.GetString();
                residual = fs != null
                    && fs.Equals("residual_log", StringComparison.OrdinalIgnoreCase);
            }
            bank.TransitionsAreResidual = residual;
            var transDir = Path.Combine(singerLocation, "transitions");
            int framesHint = bank.TransitionFrames > 1 ? bank.TransitionFrames : 16;
            // Infer sp_bins from fft if known (fft/2+1); else leave until first load.
            if (bank.FftSize > 0) {
                bank.SpBins = bank.FftSize / 2 + 1;
            }
            LoadTransitionPairs(
                bank.transitions, root, transDir,
                bank.TransitionLeftMs, bank.TransitionRightMs, residual, framesHint);
            var classDir = Path.Combine(transDir, "class");
            if (root.TryGetProperty("classes", out var classes) && classes.ValueKind == JsonValueKind.Array
                && Directory.Exists(classDir)) {
                foreach (var p in classes.EnumerateArray()) {
                    var cls = p.GetProperty("class").GetString();
                    var stem = p.TryGetProperty("stem", out var st) ? st.GetString() : cls;
                    if (string.IsNullOrEmpty(cls) || string.IsNullOrEmpty(stem)) {
                        continue;
                    }
                    var spPath = Path.Combine(classDir, stem + ".sp.bin");
                    var apPath = Path.Combine(classDir, stem + ".ap.bin");
                    if (!File.Exists(spPath) || !File.Exists(apPath)) {
                        continue;
                    }
                    bank.classTransitions[cls] = PlushieTransition.FromFiles(
                        cls, cls, bank.TransitionLeftMs, bank.TransitionRightMs, residual,
                        spPath, apPath, framesHint);
                }
            }
        }

        static void LoadColorTransitions(PlushieBank bank, string colorId, string colorDir) {
            var transDir = Path.Combine(colorDir, "transitions");
            var indexPath = Path.Combine(transDir, "index.json");
            if (!File.Exists(indexPath)) {
                return;
            }
            try {
                using var doc = JsonDocument.Parse(File.ReadAllText(indexPath));
                var root = doc.RootElement;
                bool residual = bank.TransitionsAreResidual;
                if (root.TryGetProperty("format", out var fmt)) {
                    var fs = fmt.GetString();
                    residual = fs != null
                        && fs.Equals("residual_log", StringComparison.OrdinalIgnoreCase);
                }
                double leftMs = bank.TransitionLeftMs;
                double rightMs = bank.TransitionRightMs;
                if (root.TryGetProperty("left_ms", out var lm)) {
                    leftMs = lm.GetDouble();
                }
                if (root.TryGetProperty("right_ms", out var rm)) {
                    rightMs = rm.GetDouble();
                }
                int framesHint = bank.TransitionFrames > 1 ? bank.TransitionFrames : 16;
                if (root.TryGetProperty("frames", out var fr)) {
                    int f = fr.GetInt32();
                    if (f > 1) {
                        framesHint = f;
                    }
                }
                var table = new Dictionary<string, PlushieTransition>(StringComparer.Ordinal);
                LoadTransitionPairs(table, root, transDir, leftMs, rightMs, residual, framesHint);
                if (table.Count > 0) {
                    bank.colorTransitions[colorId] = table;
                }
            } catch {
                // Shade transitions are optional; missing/corrupt packs fall back to standard.
            }
        }

        static void LoadTransitionPairs(
                Dictionary<string, PlushieTransition> target,
                JsonElement root,
                string transDir,
                double leftMs,
                double rightMs,
                bool residual,
                int framesHint) {
            if (!root.TryGetProperty("pairs", out var pairs) || pairs.ValueKind != JsonValueKind.Array) {
                return;
            }
            foreach (var p in pairs.EnumerateArray()) {
                var a = p.TryGetProperty("a", out var ae) ? ae.GetString() : null;
                var b = p.TryGetProperty("b", out var be) ? be.GetString() : null;
                var stem = p.TryGetProperty("stem", out var se) ? se.GetString() : null;
                if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) {
                    if (p.TryGetProperty("key", out var ke)) {
                        var keyRaw = ke.GetString();
                        if (!string.IsNullOrEmpty(keyRaw) && keyRaw.Contains('|')) {
                            var parts = keyRaw.Split('|', 2);
                            a = parts[0];
                            b = parts[1];
                        }
                    }
                }
                if (string.IsNullOrEmpty(stem) && !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b)) {
                    stem = TransitionKey(a, b).Replace("/", "$");
                }
                var cls = p.TryGetProperty("class", out var c) ? c.GetString() : "";
                if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || string.IsNullOrEmpty(stem)) {
                    continue;
                }
                if (IsSkipSelfTransition(a, b) || a == "ru/ban" || b == "ru/ban") {
                    continue;
                }
                var spPath = Path.Combine(transDir, stem + ".sp.bin");
                var apPath = Path.Combine(transDir, stem + ".ap.bin");
                if (!File.Exists(spPath) || !File.Exists(apPath)) {
                    continue;
                }
                var key = TransitionKey(a, b);
                var traj = PlushieTransition.FromFiles(
                    key, cls ?? "", leftMs, rightMs, residual,
                    spPath, apPath, framesHint);
                if (p.TryGetProperty("pitch_bands", out var pbs) && pbs.ValueKind == JsonValueKind.Array) {
                    var bandList = new List<PlushieTransition>();
                    foreach (var pb in pbs.EnumerateArray()) {
                        var bstem = pb.TryGetProperty("stem", out var bst) ? bst.GetString() : null;
                        if (string.IsNullOrEmpty(bstem)) {
                            continue;
                        }
                        var bsp = Path.Combine(transDir, bstem + ".sp.bin");
                        var bap = Path.Combine(transDir, bstem + ".ap.bin");
                        if (!File.Exists(bsp) || !File.Exists(bap)) {
                            continue;
                        }
                        double f0c = pb.TryGetProperty("f0_center_hz", out var f0e) ? f0e.GetDouble() : 0;
                        bandList.Add(PlushieTransition.FromFiles(
                            key + "|" + (pb.TryGetProperty("id", out var id) ? id.GetString() : bstem),
                            cls ?? "", leftMs, rightMs, residual,
                            bsp, bap, framesHint, f0c));
                    }
                    if (bandList.Count > 0) {
                        traj.PitchBands = bandList.ToArray();
                    }
                }
                target[key] = traj;
            }
        }

        public static string TransitionKey(string a, string b) {
            return ToCanonicalPhoneme(a) + "|" + ToCanonicalPhoneme(b);
        }

        public bool TryGetTransition(string a, string b, out PlushieTransition transition) {
            return TryGetTransition(a, b, 0, null, out transition);
        }

        /// <summary>
        /// Lookup A→B residual; when f0Hz &gt; 0 and the pair has pitch_bands,
        /// soft-blend the two nearest band residuals by log-F0 (same idea as phone morph).
        /// Missing pairs that touch <c>en/r</c> also try <c>en/er</c>, then <c>ru/a</c>.
        /// </summary>
        public bool TryGetTransition(string a, string b, double f0Hz, out PlushieTransition transition) {
            return TryGetTransition(a, b, f0Hz, null, out transition);
        }

        /// <summary>
        /// Prefer shade-pack residuals when <paramref name="preferredColorId"/> has the pair;
        /// otherwise fall back to the standard transitions table.
        /// </summary>
        public bool TryGetTransition(
                string a, string b, double f0Hz, string preferredColorId,
                out PlushieTransition transition) {
            if (!string.IsNullOrEmpty(preferredColorId)
                && TryResolveColorTransitionDict(preferredColorId, out var colorDict)
                && TryLookupTransitionPair(colorDict, a, b, f0Hz, out transition)) {
                return true;
            }
            // Map ja/en aliases → bank-native key (usually ru/) via merged groups.
            string ra = ResolveBankPhonemeKey(a);
            string rb = ResolveBankPhonemeKey(b);
            foreach (var caCand in TransitionEndpointCandidates(ra, a)) {
                foreach (var cbCand in TransitionEndpointCandidates(rb, b)) {
                    if (TryLookupTransitionPair(transitions, caCand, cbCand, f0Hz, out transition)) {
                        return true;
                    }
                }
            }
            var ca = ToCanonicalPhoneme(ra);
            var cb = ToCanonicalPhoneme(rb);
            if (IsSilenceName(ca) && TryLookupTransitionPair(transitions, "SP", cb, f0Hz, out transition)) {
                return true;
            }
            if (IsSilenceName(cb) && TryLookupTransitionPair(transitions, ca, "SP", f0Hz, out transition)) {
                return true;
            }
            string cls = PairClass(
                TryGet(a, out var pa) ? pa.Type : (IsSilenceName(ca) ? "silence" : "fricative"),
                TryGet(b, out var pb) ? pb.Type : (IsSilenceName(cb) ? "silence" : "fricative"),
                ca, cb);
            if (classTransitions.TryGetValue(cls, out transition)) {
                return true;
            }
            transition = null;
            return false;
        }

        bool TryResolveColorTransitionDict(string colorId, out Dictionary<string, PlushieTransition> dict) {
            EnsureColorLoaded(colorId);
            if (colorTransitions.TryGetValue(colorId, out dict) && dict != null) {
                return true;
            }
            string bare = colorId;
            int slash = colorId.LastIndexOf('/');
            if (slash >= 0 && slash < colorId.Length - 1) {
                bare = colorId.Substring(slash + 1);
            }
            if (!string.Equals(bare, colorId, StringComparison.Ordinal)) {
                EnsureColorLoaded(bare);
            }
            return colorTransitions.TryGetValue(bare, out dict) && dict != null;
        }

        bool TryLookupTransitionPair(
                string a, string b, double f0Hz, out PlushieTransition transition) {
            return TryLookupTransitionPair(transitions, a, b, f0Hz, out transition);
        }

        bool TryLookupTransitionPair(
                Dictionary<string, PlushieTransition> table,
                string a, string b, double f0Hz, out PlushieTransition transition) {
            if (table == null) {
                transition = null;
                return false;
            }
            PlushieTransition baseTraj;
            if (table.TryGetValue(TransitionKey(a, b), out baseTraj)
                || table.TryGetValue(ToCanonicalPhoneme(a) + "|" + ToCanonicalPhoneme(b), out baseTraj)) {
                transition = SelectPitchBandTransition(baseTraj, f0Hz);
                return transition != null;
            }
            // Color tables: also try resolved bank keys.
            string ra = ResolveBankPhonemeKey(a);
            string rb = ResolveBankPhonemeKey(b);
            if (!string.Equals(ra, a, StringComparison.Ordinal)
                || !string.Equals(rb, b, StringComparison.Ordinal)) {
                if (table.TryGetValue(TransitionKey(ra, rb), out baseTraj)) {
                    transition = SelectPitchBandTransition(baseTraj, f0Hz);
                    return transition != null;
                }
            }
            transition = null;
            return false;
        }

        /// <summary>
        /// Identical steady phones (monophthongs + listed continuants): no residual join —
        /// keep the continuum of the same phone.
        /// </summary>
        public static bool IsSkipSelfTransition(string a, string b) {
            if (string.IsNullOrEmpty(a) || !string.Equals(a, b, StringComparison.Ordinal)) {
                return false;
            }
            string key = ToCanonicalPhoneme(a);
            return SteadySelfTransitionKeys.Contains(key);
        }

        static readonly HashSet<string> SteadySelfTransitionKeys = new HashSet<string>(StringComparer.Ordinal) {
            "ru/a", "ru/e", "ru/i", "ru/o", "ru/u", "ru/y",
            "ru/A", "ru/E", "ru/Y", "ru/M", "ru/N",
            "en/aa", "en/ae", "en/ah", "en/ao", "en/ax",
            "en/eh", "en/er", "en/ih", "en/iy", "en/uh", "en/uw",
            "ja/N", "ja/a", "ja/e", "ja/i", "ja/o", "ja/u",
            "ru/l", "ru/lj", "ru/m", "ru/mj", "ru/n", "ru/nj", "ru/hh",
            "en/l", "en/m", "en/n", "en/ng", "en/w", "en/y",
            "ja/m", "ja/my", "ja/n", "ja/ny", "ja/w", "ja/y",
            "SP", "AP",
        };

        /// <summary>
        /// Endpoint keys to try for a transition lookup. For <c>en/r</c>, also
        /// <c>en/er</c> then <c>ru/a</c> (rhotic ≈ schwa-r / open vowel stand-in).
        /// </summary>
        static IEnumerable<string> TransitionEndpointCandidates(string resolved, string original) {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(resolved) && seen.Add(resolved)) {
                yield return resolved;
            }
            if (!string.IsNullOrEmpty(original)
                && !string.Equals(original, resolved, StringComparison.Ordinal)
                && seen.Add(original)) {
                yield return original;
            }
            if (IsEnglishR(resolved) || IsEnglishR(original)) {
                if (seen.Add("en/er")) {
                    yield return "en/er";
                }
                if (seen.Add("ru/a")) {
                    yield return "ru/a";
                }
                if (seen.Add("a")) {
                    yield return "a";
                }
            }
        }

        static bool IsEnglishR(string phone) {
            return !string.IsNullOrEmpty(phone)
                && phone.Equals("en/r", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Pick / soft-blend pitch-band residual variants. Falls back to the default
        /// (all-token) residual when bands are missing or F0 is unvoiced.
        /// </summary>
        public static PlushieTransition SelectPitchBandTransition(PlushieTransition baseTraj, double f0Hz) {
            if (baseTraj == null) {
                return null;
            }
            var bands = baseTraj.PitchBands;
            if (bands == null || bands.Length == 0 || f0Hz <= 0) {
                return baseTraj;
            }
            var list = new List<PlushieTransition>(bands.Length);
            foreach (var b in bands) {
                if (b != null && b.F0CenterHz > 0 && b.Frames > 1) {
                    list.Add(b);
                }
            }
            if (list.Count == 0) {
                return baseTraj;
            }
            list.Sort((x, y) => x.F0CenterHz.CompareTo(y.F0CenterHz));
            if (list.Count == 1 || f0Hz <= list[0].F0CenterHz) {
                return list[0];
            }
            if (f0Hz >= list[list.Count - 1].F0CenterHz) {
                return list[list.Count - 1];
            }
            PlushieTransition lo = list[0], hi = list[list.Count - 1];
            double wHi = 0;
            for (int i = 0; i < list.Count - 1; i++) {
                double f0a = list[i].F0CenterHz;
                double f0b = list[i + 1].F0CenterHz;
                if (f0Hz >= f0a && f0Hz <= f0b) {
                    lo = list[i];
                    hi = list[i + 1];
                    double la = Math.Log(Math.Max(f0a, 1e-3));
                    double lb = Math.Log(Math.Max(f0b, 1e-3));
                    double lx = Math.Log(Math.Max(f0Hz, 1e-3));
                    double t = (lb - la) < 1e-9 ? 0 : (lx - la) / (lb - la);
                    wHi = t * t * (3.0 - 2.0 * t);
                    break;
                }
            }
            if (wHi <= 1e-6) {
                return lo;
            }
            if (wHi >= 1.0 - 1e-6) {
                return hi;
            }
            // Blend residual matrices (linear — residuals are already log-domain for SP).
            int frames = Math.Min(lo.Frames, hi.Frames);
            int bins = Math.Min(lo.SpBins, hi.SpBins);
            if (frames < 2 || bins < 1) {
                return lo;
            }
            var sp = new double[frames * bins];
            var ap = new double[frames * bins];
            double wLo = 1.0 - wHi;
            for (int i = 0; i < frames; i++) {
                for (int c = 0; c < bins; c++) {
                    int o = i * bins + c;
                    sp[o] = wLo * lo.Sp[o] + wHi * hi.Sp[o];
                    ap[o] = wLo * lo.Ap[o] + wHi * hi.Ap[o];
                }
            }
            return PlushieTransition.FromArrays(
                baseTraj.Key, baseTraj.Class, baseTraj.LeftMs, baseTraj.RightMs,
                baseTraj.IsResidual, sp, ap, frames, f0Hz);
        }

        /// <summary>Bank-native phoneme key after merged aliases (proto.Phoneme).</summary>
        string ResolveBankPhonemeKey(string phone) {
            if (string.IsNullOrEmpty(phone)) {
                return phone;
            }
            if (TryResolvePrimary(phone, out var p) && p != null && !string.IsNullOrEmpty(p.Phoneme)) {
                return p.Phoneme;
            }
            return ToCanonicalPhoneme(phone);
        }

        public static string PairClass(string typeA, string typeB, string phoneA, string phoneB) {
            if (IsSilenceName(phoneA) || typeA == "silence") {
                return "S" + (IsVowelish(typeB) ? "V" : "C");
            }
            if (IsSilenceName(phoneB) || typeB == "silence") {
                return (IsVowelish(typeA) ? "V" : "C") + "S";
            }
            char ca = IsVowelish(typeA) ? 'V' : 'C';
            char cb = IsVowelish(typeB) ? 'V' : 'C';
            return new string(new[] { ca, cb });
        }

        public static bool IsSilenceName(string phone) {
            if (string.IsNullOrEmpty(phone)) {
                return true;
            }
            if (phone is "SP" or "AP") {
                return true;
            }
            int slash = phone.LastIndexOf('/');
            if (slash >= 0 && slash < phone.Length - 1) {
                var bare = phone.Substring(slash + 1);
                return bare is "SP" or "AP";
            }
            return false;
        }

        public PlushiePhonemePrototype SilencePrototype() {
            int bins = SpBins > 0 ? SpBins : (FftSize > 0 ? FftSize / 2 + 1 : 1025);
            var sp = new double[bins];
            var ap = new double[bins];
            for (int i = 0; i < bins; i++) {
                sp[i] = 1e-12;
                ap[i] = 1.0;
            }
            var proto = new PlushiePhonemePrototype {
                Phoneme = "SP",
                Sp = sp,
                Ap = ap,
                Frames = 1,
                Type = "silence",
                Stretch = true,
                Unvoiced = true,
            };
            proto.Variants = new[] { proto };
            return proto;
        }

        static bool IsVowelish(string type) => type is "vowel" or "semivowel";

        internal static double[] ReadFloatMatrix(string path, out int rows, out int cols) {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            rows = br.ReadInt32();
            cols = br.ReadInt32();
            int n = rows * cols;
            var data = new double[n];
            for (int i = 0; i < n; i++) {
                data[i] = br.ReadSingle();
            }
            return data;
        }

        /// <summary>float64 matrix; keeps all rows (temporal contour).</summary>
        internal static double[] ReadMatrix(string path, out int rows, out int cols) {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            rows = br.ReadInt32();
            cols = br.ReadInt32();
            var data = new double[rows * cols];
            for (int i = 0; i < data.Length; i++) {
                data[i] = br.ReadDouble();
            }
            return data;
        }

        /// <summary>Read only rows/cols without loading the payload (startup indexing).</summary>
        static bool PeekMatrixHeader(string path, out int rows, out int cols) {
            rows = 0;
            cols = 0;
            try {
                using var fs = File.OpenRead(path);
                if (fs.Length < 8) {
                    return false;
                }
                using var br = new BinaryReader(fs);
                rows = br.ReadInt32();
                cols = br.ReadInt32();
                return rows > 0 && cols > 0;
            } catch {
                return false;
            }
        }

        static bool ParseYamlBool(string raw) {
            if (string.IsNullOrWhiteSpace(raw)) {
                return false;
            }
            raw = raw.Trim().Trim('"');
            return raw.Equals("true", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("1", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("on", StringComparison.OrdinalIgnoreCase);
        }

        static void ApplyJson(PlushieBank bank, JsonElement root) {
            if (root.TryGetProperty("sample_rate", out var sr)) {
                bank.SampleRate = sr.GetInt32();
            }
            if (root.TryGetProperty("frame_period_ms", out var fp)) {
                bank.FramePeriodMs = fp.GetDouble();
            }
            if (root.TryGetProperty("fft_size", out var fft)) {
                bank.FftSize = fft.GetInt32();
            }
            if (root.TryGetProperty("sp_bins", out var bins)) {
                bank.SpBins = bins.GetInt32();
            }
            if (root.TryGetProperty("backend", out var backend)) {
                bank.Backend = backend.GetString() ?? bank.Backend;
            }
            if (root.TryGetProperty("mode", out var mode)) {
                bank.Mode = mode.GetString() ?? bank.Mode;
            }
            if (root.TryGetProperty("vocoder", out var vocoder)) {
                bank.Vocoder = vocoder.GetString() ?? bank.Vocoder;
            }
            if (root.TryGetProperty("nhv_model", out var nhv)) {
                bank.NhvModel = nhv.GetString() ?? bank.NhvModel;
            }
            if (root.TryGetProperty("engine_version", out var engVer)
                    && engVer.TryGetInt32(out int ev)) {
                bank.EngineVersion = ev;
            }
            if (root.TryGetProperty("format", out var fmt)) {
                bank.FeatureFormat = fmt.GetString() ?? bank.FeatureFormat;
            }
            if (root.TryGetProperty("feature_format", out var ff)) {
                bank.FeatureFormat = ff.GetString() ?? bank.FeatureFormat;
            }
            if (root.TryGetProperty("mel_bins", out var mb)) {
                bank.MelBins = mb.GetInt32();
            }
        }

        public bool TryGet(string phoneme, out PlushiePhonemePrototype proto) {
            return TryGet(phoneme, f0Hz: 0, seed: 0, out proto);
        }

        /// <summary>Pick pitch-band / exemplar variant. seed diversifies exemplars per phone.</summary>
        public bool TryGet(string phoneme, double f0Hz, out PlushiePhonemePrototype proto) {
            return TryGet(phoneme, f0Hz, seed: 0, out proto);
        }

        public bool TryGet(string phoneme, double f0Hz, int seed, out PlushiePhonemePrototype proto) {
            if (!TryResolvePrimary(phoneme, out var primary)) {
                proto = null;
                return false;
            }
            proto = SelectVariant(primary, f0Hz, seed);
            return proto != null;
        }

        /// <summary>Bank entry for a phone (with Variants), no pitch/exemplar pick.</summary>
        public bool TryResolvePrimary(string phoneme, out PlushiePhonemePrototype primary) {
            primary = null;
            if (string.IsNullOrEmpty(phoneme)) {
                return false;
            }
            if (TryResolveIn(phonemes, phoneme, out primary)) {
                return true;
            }
            // Last-chance cross-lingual fallback (also applied at load; covers live aliases).
            foreach (var cand in CrossLingualCandidates(phoneme)) {
                if (TryResolveIn(phonemes, cand, out primary)) {
                    return true;
                }
            }
            return false;
        }

        public static PlushiePhonemePrototype SelectVariant(
                PlushiePhonemePrototype primary, double f0Hz, int seed = 0) {
            if (primary == null) {
                return null;
            }
            var variants = primary.Variants;
            if (variants == null || variants.Length <= 1) {
                return primary;
            }
            bool exemplar = string.Equals(primary.VariantKind, "exemplar", StringComparison.OrdinalIgnoreCase);
            if (exemplar) {
                int i = variants.Length;
                int idx = seed == 0
                    ? 0
                    : (seed & int.MaxValue) % i;
                return variants[idx] ?? primary;
            }
            // Pitch bands: nearest only (legacy). Prefer SampleContourBlended for soft morph.
            if (!EnablePitchVariants || f0Hz <= 0) {
                return primary;
            }
            PlushiePhonemePrototype best = primary;
            double bestDist = double.MaxValue;
            foreach (var v in variants) {
                if (v.BaseF0Hz <= 0) {
                    continue;
                }
                double d = Math.Abs(Math.Log(Math.Max(v.BaseF0Hz, 1e-3) / f0Hz));
                if (d < bestDist) {
                    bestDist = d;
                    best = v;
                }
            }
            return best;
        }

        /// <summary>
        /// Soft pitch morph: log-F0 weights between the two bracketing pitch-band
        /// prototypes (or edge clamp). Avoids hard C4↔C5 switches.
        /// </summary>
        public static void GetPitchBlendPair(
                PlushiePhonemePrototype primary, double f0Hz,
                out PlushiePhonemePrototype lo,
                out PlushiePhonemePrototype hi,
                out double wHi) {
            lo = primary;
            hi = null;
            wHi = 0;
            if (primary == null || !EnablePitchVariants || f0Hz <= 0) {
                return;
            }
            if (string.Equals(primary.VariantKind, "exemplar", StringComparison.OrdinalIgnoreCase)) {
                return;
            }
            var variants = primary.Variants;
            if (variants == null || variants.Length <= 1) {
                return;
            }
            // Sort voiced pitch bands by F0.
            var list = new List<PlushiePhonemePrototype>(variants.Length);
            foreach (var v in variants) {
                if (v != null && v.BaseF0Hz > 0) {
                    list.Add(v);
                }
            }
            if (list.Count == 0) {
                return;
            }
            list.Sort((a, b) => a.BaseF0Hz.CompareTo(b.BaseF0Hz));
            if (list.Count == 1 || f0Hz <= list[0].BaseF0Hz) {
                lo = list[0];
                return;
            }
            if (f0Hz >= list[list.Count - 1].BaseF0Hz) {
                lo = list[list.Count - 1];
                return;
            }
            for (int i = 0; i < list.Count - 1; i++) {
                double f0a = list[i].BaseF0Hz;
                double f0b = list[i + 1].BaseF0Hz;
                if (f0Hz >= f0a && f0Hz <= f0b) {
                    lo = list[i];
                    hi = list[i + 1];
                    double la = Math.Log(Math.Max(f0a, 1e-3));
                    double lb = Math.Log(Math.Max(f0b, 1e-3));
                    double lx = Math.Log(Math.Max(f0Hz, 1e-3));
                    double t = (lb - la) < 1e-9 ? 0 : (lx - la) / (lb - la);
                    // Smoothstep: slightly more "home" weight near each center.
                    wHi = t * t * (3.0 - 2.0 * t);
                    return;
                }
            }
            lo = list[list.Count - 1];
        }

        public static void SampleContourBlended(
                PlushiePhonemePrototype primary, double f0Hz, double u, int spBins,
                out double[] spRow, out double[] apRow) {
            GetPitchBlendPair(primary, f0Hz, out var lo, out var hi, out double wHi);
            if (hi == null || wHi <= 1e-6) {
                SampleContour(lo ?? primary, u, spBins, out spRow, out apRow);
                return;
            }
            if (wHi >= 1.0 - 1e-6) {
                SampleContour(hi, u, spBins, out spRow, out apRow);
                return;
            }
            // Unit-selection lite: snap to nearer band instead of soft morph.
            if (!EnablePitchSoftMorph) {
                SampleContour(wHi >= 0.5 ? hi : (lo ?? primary), u, spBins, out spRow, out apRow);
                return;
            }
            SampleContour(lo, u, spBins, out var spA, out var apA);
            SampleContour(hi, u, spBins, out var spB, out var apB);
            spRow = new double[spBins];
            apRow = new double[spBins];
            double wLo = 1.0 - wHi;
            for (int c = 0; c < spBins; c++) {
                spRow[c] = Math.Exp(
                    wLo * Math.Log(Math.Max(spA[c], 1e-12))
                    + wHi * Math.Log(Math.Max(spB[c], 1e-12)));
                apRow[c] = Math.Clamp(wLo * apA[c] + wHi * apB[c], 0.0, 1.0);
            }
        }

        /// <summary>Sample ln-mel contour (mel-native banks).</summary>
        /// <summary>Sample harmonic SP contour when HarmonicSp is present (HN-TRUE).</summary>
        public static void SampleHarmonicContour(
                PlushiePhonemePrototype proto, double u, int spBins, out double[] harmRow) {
            harmRow = new double[spBins];
            if (proto?.HarmonicSp == null || proto.Frames < 1) {
                if (proto?.Sp != null) {
                    SampleContour(proto, u, spBins, out var spRow, out var apRow);
                    for (int c = 0; c < spBins; c++) {
                        harmRow[c] = Math.Max(spRow[c], 1e-12) * Math.Max(0.05, 1.0 - apRow[c]);
                    }
                }
                return;
            }
            int bins = proto.HarmonicSp.Length / Math.Max(1, proto.Frames);
            u = Math.Clamp(u, 0.0, 1.0);
            double pos = u * (proto.Frames - 1);
            int i0 = Math.Clamp((int)Math.Floor(pos), 0, proto.Frames - 1);
            int i1 = Math.Min(proto.Frames - 1, i0 + 1);
            double frac = pos - i0;
            for (int c = 0; c < spBins && c < bins; c++) {
                double a = proto.HarmonicSp[i0 * bins + c];
                double b = proto.HarmonicSp[i1 * bins + c];
                harmRow[c] = Math.Exp(
                    (1.0 - frac) * Math.Log(Math.Max(a, 1e-12))
                    + frac * Math.Log(Math.Max(b, 1e-12)));
            }
        }

        public static void SampleMelContour(
                PlushiePhonemePrototype proto, double u, int melBins, out double[] melRow) {
            const double melFloor = -11.5; // ~ln(1e-5)
            melRow = new double[melBins];
            for (int c = 0; c < melBins; c++) {
                melRow[c] = melFloor;
            }
            if (proto?.Mel == null || proto.Frames < 1 || proto.MelBins < 1) {
                return;
            }
            u = Math.Clamp(u, 0.0, 1.0);
            if (!EnableTemporalContour && proto.Stretch) {
                u = 0.5;
            }
            int frames = proto.Frames;
            int bins = proto.MelBins;
            double pos = u * (frames - 1);
            int i0 = Math.Clamp((int)Math.Floor(pos), 0, frames - 1);
            int i1 = Math.Min(frames - 1, i0 + 1);
            double frac = pos - i0;
            for (int c = 0; c < melBins && c < bins; c++) {
                double v = (1.0 - frac) * proto.Mel[i0 * bins + c]
                    + frac * proto.Mel[i1 * bins + c];
                melRow[c] = double.IsFinite(v) ? v : melFloor;
            }
        }

        public static void SampleMelContourBlended(
                PlushiePhonemePrototype primary, double f0Hz, double u, int melBins,
                out double[] melRow) {
            GetPitchBlendPair(primary, f0Hz, out var lo, out var hi, out double wHi);
            if (hi == null || wHi <= 1e-6 || !EnablePitchSoftMorph) {
                var pick = (!EnablePitchSoftMorph && hi != null && wHi >= 0.5) ? hi : (lo ?? primary);
                SampleMelContour(pick, u, melBins, out melRow);
                return;
            }
            if (wHi >= 1.0 - 1e-6) {
                SampleMelContour(hi, u, melBins, out melRow);
                return;
            }
            SampleMelContour(lo, u, melBins, out var a);
            SampleMelContour(hi, u, melBins, out var b);
            melRow = new double[melBins];
            double wLo = 1.0 - wHi;
            for (int c = 0; c < melBins; c++) {
                melRow[c] = wLo * a[c] + wHi * b[c];
            }
        }

        public static void SampleSteadyBlended(
                PlushiePhonemePrototype primary, double f0Hz, int spBins,
                out double[] spRow, out double[] apRow) {
            double u = 0.5;
            if (EnableStopReleaseTemplates
                && primary != null
                && !primary.Stretch
                && primary.ReleaseFraction > 0) {
                u = Math.Clamp(1.0 - primary.ReleaseFraction * 0.5, 0.5, 0.95);
            }
            SampleContourBlended(primary, f0Hz, u, spBins, out spRow, out apRow);
        }

        /// <summary>
        /// Prefer a baked phoneme_aliases.json (written at pack/build time). Falls
        /// back to runtime merged_phoneme_groups + cross-lingual mapping, then
        /// writes the bake file so the next open skips the work.
        /// </summary>
        static void ApplyPhonemeAliases(
                PlushieBank bank,
                Dictionary<string, PlushiePhonemePrototype> target,
                string singerLocation,
                string colorId) {
            if (target == null || target.Count == 0) {
                return;
            }
            if (TryApplyBakedAliases(target, singerLocation, colorId)) {
                return;
            }
            var primaryKeys = new HashSet<string>(target.Keys, StringComparer.Ordinal);
            ApplyMergedPhonemeAliases(bank, target, singerLocation);
            ApplyCrossLingualFallbacks(target);
            TryWriteBakedAliases(target, primaryKeys, singerLocation, colorId);
        }

        static string AliasesBakePath(string singerLocation, string colorId) {
            if (!string.IsNullOrEmpty(colorId)) {
                return Path.Combine(
                    singerLocation, "phonemes", "colors", colorId, "phoneme_aliases.json");
            }
            return Path.Combine(singerLocation, "phonemes", "phoneme_aliases.json");
        }

        /// <summary>
        /// Baked map: alias phoneme → canonical phoneme already present as a real prototype.
        /// </summary>
        static bool TryApplyBakedAliases(
                Dictionary<string, PlushiePhonemePrototype> target,
                string singerLocation,
                string colorId) {
            string path = AliasesBakePath(singerLocation, colorId);
            if (!File.Exists(path) && string.IsNullOrEmpty(colorId)) {
                // Legacy location next to character.yaml
                path = Path.Combine(singerLocation, "phoneme_aliases.json");
            }
            if (!File.Exists(path)) {
                return false;
            }
            try {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("aliases", out var aliases)
                    || aliases.ValueKind != JsonValueKind.Object) {
                    return false;
                }
                int added = 0;
                foreach (var prop in aliases.EnumerateObject()) {
                    string alias = prop.Name;
                    string canonical = prop.Value.GetString();
                    if (string.IsNullOrEmpty(alias) || string.IsNullOrEmpty(canonical)
                        || target.ContainsKey(alias)) {
                        continue;
                    }
                    if (TryResolveIn(target, canonical, out var proto) && proto != null) {
                        target[alias] = proto;
                        added++;
                    }
                }
                Serilog.Log.Debug(
                    "Plushie baked aliases: applied {Count} from {Path}", added, path);
                return true;
            } catch (Exception e) {
                Serilog.Log.Warning(e, "Failed to read baked aliases {Path}", path);
                return false;
            }
        }

        /// <summary>
        /// Persist alias→canonical map for keys that were added after primary LoadPhonemes.
        /// </summary>
        static void TryWriteBakedAliases(
                Dictionary<string, PlushiePhonemePrototype> target,
                HashSet<string> primaryKeys,
                string singerLocation,
                string colorId) {
            try {
                var protoToCanonical = new Dictionary<PlushiePhonemePrototype, string>();
                foreach (var key in primaryKeys) {
                    if (target.TryGetValue(key, out var proto) && proto != null
                        && !protoToCanonical.ContainsKey(proto)) {
                        protoToCanonical[proto] = key;
                    }
                }
                var aliases = new SortedDictionary<string, string>(StringComparer.Ordinal);
                foreach (var kv in target) {
                    if (primaryKeys.Contains(kv.Key) || kv.Value == null) {
                        continue;
                    }
                    if (protoToCanonical.TryGetValue(kv.Value, out var canon)
                        && !string.Equals(kv.Key, canon, StringComparison.Ordinal)) {
                        aliases[kv.Key] = canon;
                    }
                }
                if (aliases.Count == 0) {
                    return;
                }
                string path = AliasesBakePath(singerLocation, colorId);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using var stream = File.Create(path);
                using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
                writer.WriteStartObject();
                writer.WriteNumber("version", 1);
                writer.WriteStartObject("aliases");
                foreach (var kv in aliases) {
                    writer.WriteString(kv.Key, kv.Value);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
                Serilog.Log.Information(
                    "Plushie baked {Count} aliases → {Path}", aliases.Count, path);
            } catch (Exception e) {
                Serilog.Log.Debug(e, "Could not write baked aliases for {Loc}", singerLocation);
            }
        }

        /// <summary>
        /// DiffSinger-style merged_phoneme_groups: missing ja/en/… keys alias to
        /// whatever member of the same group already exists in the bank (usually ru/).
        /// </summary>
        static void ApplyMergedPhonemeAliases(
                PlushieBank bank,
                Dictionary<string, PlushiePhonemePrototype> target,
                string singerLocation) {
            var groups = LoadMergedPhonemeGroups(singerLocation);
            if (groups == null || groups.Count == 0 || target == null) {
                return;
            }
            int added = 0;
            foreach (var group in groups) {
                PlushiePhonemePrototype found = null;
                foreach (var key in group) {
                    if (target.TryGetValue(key, out found) && found != null) {
                        break;
                    }
                    // Prefer bare→ru for Russian-shared symbols already indexed bare.
                    var bare = Bare(key);
                    if (target.TryGetValue(bare, out found) && found != null) {
                        break;
                    }
                    if (target.TryGetValue("ru/" + bare, out found) && found != null) {
                        break;
                    }
                    found = null;
                }
                if (found == null) {
                    continue;
                }
                foreach (var key in group) {
                    if (string.IsNullOrEmpty(key) || target.ContainsKey(key)) {
                        continue;
                    }
                    target[key] = found;
                    added++;
                }
            }
            if (added > 0) {
                Serilog.Log.Debug(
                    "Plushie merged_phoneme_groups: aliased {Count} missing keys", added);
            }
        }

        static readonly object mergedGroupsCacheLock = new object();
        static readonly Dictionary<string, List<List<string>>> mergedGroupsCache =
            new Dictionary<string, List<List<string>>>(StringComparer.OrdinalIgnoreCase);
        static List<List<string>> builtinMergedGroupsCached;

        static List<List<string>> LoadMergedPhonemeGroups(string singerLocation) {
            string cacheKey = singerLocation ?? "";
            lock (mergedGroupsCacheLock) {
                if (mergedGroupsCache.TryGetValue(cacheKey, out var cached)) {
                    return cached;
                }
            }
            var paths = new[] {
                Path.Combine(singerLocation ?? "", "merged_phoneme_groups.yaml"),
                Path.Combine(singerLocation ?? "", "configs", "merged_phoneme_groups.yaml"),
            };
            string text = null;
            foreach (var p in paths) {
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) {
                    text = File.ReadAllText(p);
                    break;
                }
            }
            List<List<string>> groups;
            if (text == null) {
                // Embedded fallback: ship next to Core is awkward; keep a minimal built-in
                // set covering the common ja/en ↔ ru vowel/glide merges.
                builtinMergedGroupsCached ??= BuiltinMergedPhonemeGroups();
                groups = builtinMergedGroupsCached;
            } else {
                groups = ParseMergedPhonemeGroupsYaml(text);
            }
            lock (mergedGroupsCacheLock) {
                mergedGroupsCache[cacheKey] = groups;
            }
            return groups;
        }

        static List<List<string>> ParseMergedPhonemeGroupsYaml(string text) {
            var groups = new List<List<string>>();
            foreach (var raw in text.Split('\n')) {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || !line.StartsWith("-")) {
                    continue;
                }
                line = line.Substring(1).Trim();
                int lb = line.IndexOf('[');
                int rb = line.LastIndexOf(']');
                if (lb < 0 || rb <= lb) {
                    continue;
                }
                var inner = line.Substring(lb + 1, rb - lb - 1);
                var cur = new List<string>();
                foreach (var part in inner.Split(',')) {
                    var s = part.Trim().Trim('\'', '"');
                    if (s.Length > 0) {
                        cur.Add(s);
                    }
                }
                if (cur.Count > 0) {
                    groups.Add(cur);
                }
            }
            return groups;
        }

        static List<List<string>> BuiltinMergedPhonemeGroups() {
            // Subset of SHMC DiffSinger merged_phoneme_groups for ja/en↔ru.
            return new List<List<string>> {
                new List<string> { "ja/a", "ru/a" },
                new List<string> { "ja/i", "en/iy", "ru/i" },
                new List<string> { "ja/e", "ru/e" },
                new List<string> { "ja/o", "ru/o" },
                new List<string> { "ru/u", "ko/u" },
                new List<string> { "en/w", "ja/w" },
                new List<string> { "en/y", "ja/y", "ru/j" },
                new List<string> { "ru/N", "ja/N" },
                new List<string> { "ja/s", "ru/s" },
                new List<string> { "en/s", "ru/s" },
                new List<string> { "en/f", "ru/f" },
                new List<string> { "en/m", "ru/m" },
                new List<string> { "en/z", "ru/z" },
                new List<string> { "en/zh", "ru/zhj", "ru/zh" },
                new List<string> { "en/th", "ru/s" },
                new List<string> { "en/dh", "ru/z" },
                new List<string> { "en/ae", "ru/a" },
                new List<string> { "en/eh", "ru/e" },
                new List<string> { "en/ih", "ru/i" },
                new List<string> { "en/aa", "ru/a" },
                new List<string> { "en/ao", "ru/o" },
                new List<string> { "en/uw", "ru/u" },
                new List<string> { "en/ow", "ru/o" },
                new List<string> { "en/ey", "ru/e" },
                new List<string> { "en/ay", "ru/a" },
                new List<string> { "en/ax", "ru/a" },
                new List<string> { "en/er", "ru/e" },
                new List<string> { "en/ng", "ru/n" },
                new List<string> { "en/jh", "ru/ch" },
            };
        }

        /// <summary>
        /// Temporary en/ja support: register missing lang-prefixed keys as aliases to
        /// similar phones already in the pack (usually ru/). This is runtime substitution
        /// only — it does not merge/pool spectra at build time.
        /// </summary>
        static void ApplyCrossLingualFallbacks(
                Dictionary<string, PlushiePhonemePrototype> target) {
            if (target == null || target.Count == 0) {
                return;
            }
            int added = 0;
            foreach (var key in CrossLingualWantedKeys()) {
                if (string.IsNullOrEmpty(key) || target.ContainsKey(key)) {
                    continue;
                }
                foreach (var cand in CrossLingualCandidates(key)) {
                    if (TryResolveIn(target, cand, out var proto) && proto != null) {
                        target[key] = proto;
                        added++;
                        break;
                    }
                }
            }
            if (added > 0) {
                Serilog.Log.Debug(
                    "Plushie cross-lingual fallback: aliased {Count} missing en/ja keys → ru-like",
                    added);
            }
        }

        /// <summary>dsdur phonemes.json inventory for en/ + ja/ (plus a few extras).</summary>
        static IEnumerable<string> CrossLingualWantedKeys() {
            // English (ARPAbet-style DiffSinger)
            foreach (var s in new[] {
                "aa", "ae", "ah", "ao", "aw", "ax", "ay",
                "b", "ch", "d", "dh", "dr", "dx",
                "eh", "er", "ey",
                "f", "g", "hh",
                "ih", "iy", "jh",
                "k", "l", "m", "n", "ng",
                "ow", "oy", "p", "r",
                "s", "sh", "t", "th", "tr",
                "uh", "uw", "v", "w", "y", "z", "zh",
            }) {
                yield return "en/" + s;
            }
            // Japanese (DiffSinger ja/*)
            foreach (var s in new[] {
                "a", "i", "u", "e", "o", "N",
                "b", "by", "ch", "d", "dy",
                "f", "fy", "g", "gy",
                "h", "hy", "j", "k", "ky",
                "m", "my", "n", "ny",
                "p", "py", "r", "ry",
                "s", "sh", "t", "ts", "ty",
                "v", "vy", "w", "y", "z",
                "cl", "vf", "hh", "wh",
            }) {
                yield return "ja/" + s;
            }
        }

        /// <summary>
        /// Ordered substitute keys for a missing en/ja phone (similar ru/ — or existing en/).
        /// </summary>
        public static IEnumerable<string> CrossLingualCandidates(string phoneme) {
            if (string.IsNullOrEmpty(phoneme)) {
                yield break;
            }
            int slash = phoneme.IndexOf('/');
            if (slash <= 0 || slash >= phoneme.Length - 1) {
                yield break;
            }
            string lang = phoneme.Substring(0, slash);
            string bare = phoneme.Substring(slash + 1);
            if (!(lang.Equals("en", StringComparison.OrdinalIgnoreCase)
                  || lang.Equals("ja", StringComparison.OrdinalIgnoreCase))) {
                yield break;
            }

            // Explicit similarity chains (first existing candidate wins at apply time).
            foreach (var mapped in MapSimilarCandidates(lang, bare)) {
                yield return mapped;
            }

            // Japanese palatal series: ky→kj, gy→gj, …
            if (lang.Equals("ja", StringComparison.OrdinalIgnoreCase)
                && bare.Length >= 2
                && bare.EndsWith("y", StringComparison.Ordinal)
                && bare != "y") {
                string stem = bare.Substring(0, bare.Length - 1);
                yield return "ru/" + stem + "j";
                yield return stem + "j";
                yield return "ru/" + stem;
                yield return stem;
            }

            // Same bare symbol under ru/ (ja/k→ru/k, en/m→ru/m, …).
            // Skip when an explicit chain already covered the important substitutes
            // (e.g. ja/j→en/jh, ja/sh→en/sh→ru/shj — avoid ru/j / ru/sh stealing).
            if (!string.IsNullOrEmpty(bare) && bare is not ("SP" or "AP")
                && !SkipBareRuFallback(lang, bare)) {
                yield return "ru/" + bare;
                yield return bare;
            }
        }

        static bool SkipBareRuFallback(string lang, string bare) {
            if (!lang.Equals("ja", StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            // These have dedicated non-ru-first chains above.
            return bare is "j" or "sh";
        }

        /// <summary>
        /// Ordered phonetic substitutes for a missing en/ja phone.
        /// Notable chains: ja/j→en/jh, ja/r→ru/r, ja/sh→en/sh→ru/shj, en/l→ru/l.
        /// </summary>
        static IEnumerable<string> MapSimilarCandidates(string lang, string bare) {
            if (lang.Equals("en", StringComparison.OrdinalIgnoreCase)) {
                switch (bare) {
                    case "iy": yield return "ru/i"; yield break;
                    case "ih": yield return "ru/i"; yield break;
                    case "eh": yield return "ru/e"; yield break;
                    case "ae": yield return "ru/a"; yield break;
                    case "aa": yield return "ru/a"; yield break;
                    case "ah": yield return "ru/a"; yield break;
                    case "ax": yield return "ru/a"; yield break;
                    case "ao": yield return "ru/o"; yield break;
                    case "ow": yield return "ru/o"; yield break;
                    case "oy": yield return "ru/o"; yield break;
                    case "uh": yield return "ru/u"; yield break;
                    case "uw": yield return "ru/u"; yield break;
                    case "ey": yield return "ru/e"; yield break;
                    case "ay": yield return "ru/a"; yield break;
                    case "aw": yield return "ru/a"; yield break;
                    case "er": yield return "ru/e"; yield break;
                    case "ng": yield return "ru/n"; yield break;
                    case "hh": yield return "ru/hh"; yield break;
                    case "th": yield return "ru/s"; yield break;
                    case "dh": yield return "ru/z"; yield break;
                    case "jh": yield return "ru/ch"; yield break;
                    case "zh": yield return "ru/zhj"; yield break;
                    case "sh": yield return "ru/sh"; yield break;
                    case "ch": yield return "ru/ch"; yield break;
                    case "y": yield return "ru/j"; yield break;
                    case "l": yield return "ru/l"; yield break;
                    case "tr": yield return "ru/t"; yield break;
                    case "dr": yield return "ru/d"; yield break;
                    case "dx": yield return "ru/d"; yield break;
                }
                yield break;
            }
            if (lang.Equals("ja", StringComparison.OrdinalIgnoreCase)) {
                switch (bare) {
                    case "a": yield return "ru/a"; yield break;
                    case "i": yield return "ru/i"; yield break;
                    case "u": yield return "ru/u"; yield break;
                    case "e": yield return "ru/e"; yield break;
                    case "o": yield return "ru/o"; yield break;
                    case "N": yield return "ru/N"; yield break;
                    case "y": yield return "ru/j"; yield break;
                    // Prefer real en/w when present; CrossLingualCandidates also tries ru/bare.
                    case "w": yield return "en/w"; yield break;
                    case "j": yield return "en/jh"; yield break;
                    case "ch": yield return "ru/ch"; yield break;
                    case "sh":
                        yield return "en/sh";
                        yield return "ru/shj";
                        yield break;
                    case "ts": yield return "ja/ts"; yield break;
                    case "hy": yield return "ja/hy"; yield break;
                    case "f": yield return "ru/f"; yield break;
                    case "h": yield return "ru/h"; yield break;
                    case "z": yield return "ru/z"; yield break;
                    case "v": yield return "ru/v"; yield break;
                    case "r": yield return "ru/r"; yield break;
                    case "cl": yield return "ru/cl"; yield break;
                    case "vf": yield return "ru/vf"; yield break;
                    case "hh": yield return "ru/hh"; yield break;
                    case "wh": yield return "ru/wh"; yield break;
                }
            }
        }

        /// <summary>
        /// When false, always use the default/mid pitch-band prototype (A/B joins).
        /// When true, pick nearest band — preferably once per phone (see renderer lock).
        /// </summary>
        public static bool EnablePitchVariants = true;

        /// <summary>
        /// When true (default), soft log-F0 morph between bracketing pitch bands.
        /// When false, snap to the nearer band (unit-selection lite).
        /// </summary>
        public static bool EnablePitchSoftMorph = true;

        /// <summary>
        /// Temporary A/B: when false, continuants ignore attack→steady→release and
        /// always use the mid contour frame (flat stretch).
        /// </summary>
        public static bool EnableTemporalContour = true;

        /// <summary>
        /// Temporary A/B: when false, stops/affricates ignore closure→release mapping
        /// and use mid-body like the old mean prototype (Stretch-all).
        /// </summary>
        public static bool EnableStopReleaseTemplates = true;

        /// <summary>
        /// Sample SP/AP at normalized time u∈[0,1] inside the phone slot.
        /// Continuants: linear in u. Stops: map so release occupies the end of the slot.
        /// </summary>
        public static void SampleContour(
                PlushiePhonemePrototype proto, double u, int spBins,
                out double[] spRow, out double[] apRow) {
            spRow = new double[spBins];
            apRow = new double[spBins];
            if (proto?.Sp == null || proto.Frames < 1) {
                for (int c = 0; c < spBins; c++) {
                    spRow[c] = 1e-12;
                    apRow[c] = 1.0;
                }
                return;
            }
            u = Math.Clamp(u, 0.0, 1.0);
            // Flat mid-body for vowels/continuants while A/B'ing contour quality.
            if (!EnableTemporalContour && proto.Stretch) {
                u = 0.5;
            }
            // Flat mid-body for stops while A/B'ing closure/release templates.
            bool stopRelease = EnableStopReleaseTemplates
                && !proto.Stretch
                && proto.Frames > 1
                && proto.ReleaseFraction > 0.05;
            if (!EnableStopReleaseTemplates && !proto.Stretch) {
                u = 0.5;
            }
            int frames = proto.Frames;
            int bins = proto.SpBins;
            double pos;
            if (stopRelease) {
                // Pin release to the end: first (1-releaseFrac) of slot → early contour,
                // last releaseFrac of slot → release tail of contour.
                double rel = Math.Clamp(proto.ReleaseFraction, 0.15, 0.6);
                int cloFrames = Math.Max(1, (int)Math.Floor(frames * (1.0 - rel)));
                if (u < 1.0 - rel) {
                    double cu = (1.0 - rel) < 1e-9 ? 0 : u / (1.0 - rel);
                    pos = cu * Math.Max(0, cloFrames - 1);
                } else {
                    double ru = (u - (1.0 - rel)) / rel;
                    pos = cloFrames + ru * Math.Max(0, frames - cloFrames - 1);
                }
            } else {
                pos = u * (frames - 1);
            }
            int i0 = Math.Clamp((int)Math.Floor(pos), 0, frames - 1);
            int i1 = Math.Min(frames - 1, i0 + 1);
            double frac = pos - i0;
            for (int c = 0; c < spBins && c < bins; c++) {
                double s0 = proto.Sp[i0 * bins + c];
                double s1 = proto.Sp[i1 * bins + c];
                double a0 = proto.Ap[i0 * bins + c];
                double a1 = proto.Ap[i1 * bins + c];
                spRow[c] = Math.Exp(
                    (1.0 - frac) * Math.Log(Math.Max(s0, 1e-12))
                    + frac * Math.Log(Math.Max(s1, 1e-12)));
                apRow[c] = Math.Clamp((1.0 - frac) * a0 + frac * a1, 0.0, 1.0);
            }
        }

        /// <summary>Steady mid-body vector for transition endpoint anchoring.</summary>
        public static void SampleSteady(PlushiePhonemePrototype proto, int spBins, out double[] spRow, out double[] apRow) {
            double u = 0.5;
            if (EnableStopReleaseTemplates
                && proto != null
                && !proto.Stretch
                && proto.ReleaseFraction > 0) {
                u = Math.Clamp(1.0 - proto.ReleaseFraction * 0.5, 0.5, 0.95);
            }
            SampleContour(proto, u, spBins, out spRow, out apRow);
        }

        static string FromFileStem(string stem) {
            var sb = new System.Text.StringBuilder(stem.Length);
            for (int i = 0; i < stem.Length; i++) {
                if (stem[i] == '$' && i + 1 < stem.Length) {
                    sb.Append(char.ToUpperInvariant(stem[i + 1]));
                    i++;
                } else {
                    sb.Append(stem[i]);
                }
            }
            return sb.ToString();
        }

        public static string ToCanonicalPhoneme(string phoneme) {
            if (string.IsNullOrEmpty(phoneme)) {
                return phoneme;
            }
            if (phoneme is "SP" or "AP") {
                return phoneme;
            }
            if (phoneme.Contains('/')) {
                return phoneme;
            }
            return "ru/" + phoneme;
        }

        static string Bare(string phoneme) {
            int slash = phoneme.IndexOf('/');
            return slash >= 0 && slash < phoneme.Length - 1 ? phoneme.Substring(slash + 1) : phoneme;
        }

        public static string InferType(string phoneme) {
            var sym = Bare(phoneme);
            // English approximant /ɹ/ — keep distinct from Russian trill ru/r (stop).
            if (phoneme != null
                && phoneme.Equals("en/r", StringComparison.OrdinalIgnoreCase)) {
                return "liquid";
            }
            // ja/y & en/y = /j/ glide; ru/y = Russian Ы vowel (below).
            if (phoneme != null
                && (phoneme.Equals("ja/y", StringComparison.OrdinalIgnoreCase)
                    || phoneme.Equals("en/y", StringComparison.OrdinalIgnoreCase))) {
                return "semivowel";
            }
            if (sym is "SP" or "AP") {
                return "silence";
            }
            if (sym is "a" or "i" or "u" or "e" or "o" or "A" or "E" or "Y" or "y"
                or "aa" or "ae" or "ah" or "ao" or "aw" or "ax" or "ay"
                or "eh" or "er" or "ey" or "ih" or "iy" or "ow" or "oy" or "uh" or "uw") {
                return "vowel";
            }
            if (sym is "m" or "mj" or "n" or "nj" or "ng" or "N") {
                return "nasal";
            }
            if (sym is "l" or "lj") {
                return "liquid";
            }
            if (sym is "j" or "w") {
                return "semivowel";
            }
            if (sym is "c" or "ch" or "ts" or "jh" or "tr") {
                return "affricate";
            }
            if (sym is "b" or "bj" or "p" or "pj" or "t" or "tj" or "d" or "dj"
                or "k" or "kj" or "g" or "gj" or "cl" or "gh" or "r" or "rj" or "dx") {
                return "stop";
            }
            return "fricative";
        }

        public static bool IsContinuant(string type) {
            return type is "vowel" or "nasal" or "liquid" or "semivowel" or "fricative" or "silence";
        }

        public static double DefaultNaturalMs(string type) => type switch {
            "stop" => 80.0,
            "affricate" => 140.0,
            _ => 120.0,
        };

        public static double DefaultBurstMs(string phoneme, string type) {
            var sym = Bare(phoneme);
            if (sym is "r" or "rj" or "dx") {
                return 30.0;
            }
            return type switch {
                "affricate" => 60.0,
                "stop" => 25.0,
                _ => 40.0,
            };
        }

        public static bool IsUnvoiced(string phoneme) {
            var sym = Bare(phoneme);
            return sym is "c" or "ch" or "f" or "fj" or "h" or "hj" or "hy"
                or "k" or "kj" or "p" or "pj" or "s" or "sh" or "shj" or "sj"
                or "t" or "tj" or "cl" or "hh" or "wh" or "vf" or "th" or "ts";
        }
    }
}
