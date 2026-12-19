using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace OpenUtau.Core.Plushie {
    /// <summary>
    /// Plushie pack v2: catalog JSON + blob per layer (see chimera-synth
    /// scripts/plushie_pack_v2/FORMAT.md). Indexes without touching thousands
    /// of loose .bin files; matrix bytes stay lazy via blob seeks.
    /// </summary>
    static class PlushiePack {
        public const string ManifestName = "manifest.json";
        public const string FormatName = "plushie.pack";
        public const int MinVersion = 2;

        public static bool TryGetPackDir(string singerLocation, out string packDir) {
            packDir = null;
            if (string.IsNullOrEmpty(singerLocation)) {
                return false;
            }
            string candidate = Path.Combine(singerLocation, "pack");
            string manifest = Path.Combine(candidate, ManifestName);
            if (!File.Exists(manifest)) {
                return false;
            }
            packDir = candidate;
            return true;
        }

        public static bool TryLoad(PlushieBank bank, string singerLocation) {
            if (!TryGetPackDir(singerLocation, out var packDir)) {
                return false;
            }
            string manifestPath = Path.Combine(packDir, ManifestName);
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("format", out var fmt)
                    || fmt.GetString() != FormatName) {
                return false;
            }
            int version = root.TryGetProperty("version", out var ver) ? ver.GetInt32() : 0;
            if (version < MinVersion) {
                return false;
            }
            if (!root.TryGetProperty("layers", out var layers)
                    || layers.ValueKind != JsonValueKind.Object) {
                return false;
            }

            if (layers.TryGetProperty("phonemes", out var phonLayer)) {
                LoadPhonemeLayer(bank, packDir, phonLayer, bank.PhonemesMutable, colorId: null);
            }
            if (layers.TryGetProperty("transitions", out var transLayer)) {
                LoadTransitionsLayer(bank, packDir, transLayer);
            }

            // Register colors for lazy catalog load (same idea as deferred dirs).
            if (root.TryGetProperty("colors_order", out var order)
                    && order.ValueKind == JsonValueKind.Array
                    && root.TryGetProperty("colors", out var colors)
                    && colors.ValueKind == JsonValueKind.Object) {
                foreach (var el in order.EnumerateArray()) {
                    string id = el.GetString();
                    if (string.IsNullOrWhiteSpace(id) || !colors.TryGetProperty(id, out var layer)) {
                        continue;
                    }
                    string catalogRel = layer.TryGetProperty("catalog", out var c)
                        ? c.GetString()
                        : null;
                    if (string.IsNullOrEmpty(catalogRel)) {
                        continue;
                    }
                    string catalogPath = Path.Combine(packDir, catalogRel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(catalogPath)) {
                        continue;
                    }
                    bank.RegisterPendingColorPack(id, catalogPath);
                }
            } else if (root.TryGetProperty("colors", out var colorsObj)
                    && colorsObj.ValueKind == JsonValueKind.Object) {
                foreach (var prop in colorsObj.EnumerateObject()) {
                    string catalogRel = prop.Value.TryGetProperty("catalog", out var c)
                        ? c.GetString()
                        : null;
                    if (string.IsNullOrEmpty(catalogRel)) {
                        continue;
                    }
                    string catalogPath = Path.Combine(packDir, catalogRel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(catalogPath)) {
                        continue;
                    }
                    bank.RegisterPendingColorPack(prop.Name, catalogPath);
                }
            }

            Serilog.Log.Information(
                "Plushie pack v{Version} loaded from {Pack}: {Phones} phones, {Colors} colors deferred",
                version, packDir, bank.Phonemes.Count, bank.PendingColorCount);
            return true;
        }

        public static void LoadColorCatalog(PlushieBank bank, string colorId, string catalogPath) {
            if (string.IsNullOrEmpty(catalogPath) || !File.Exists(catalogPath)) {
                return;
            }
            string catalogDir = Path.GetDirectoryName(catalogPath);
            using var doc = JsonDocument.Parse(File.ReadAllText(catalogPath));
            var root = doc.RootElement;
            string dtype = root.TryGetProperty("dtype", out var dt) ? dt.GetString() ?? "f32" : "f32";
            string blobRel = root.TryGetProperty("blob", out var b) ? b.GetString() : null;
            if (string.IsNullOrEmpty(blobRel)) {
                return;
            }
            string blobPath = Path.Combine(catalogDir, blobRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(blobPath)) {
                // catalog may store path relative to pack/
                string packDir = Directory.GetParent(catalogDir)?.FullName;
                if (packDir != null) {
                    blobPath = Path.Combine(packDir, blobRel.Replace('/', Path.DirectorySeparatorChar));
                }
            }
            if (!File.Exists(blobPath)) {
                Serilog.Log.Warning("Plushie pack color blob missing for {Id}: {Blob}", colorId, blobRel);
                return;
            }

            var dict = new Dictionary<string, PlushiePhonemePrototype>(StringComparer.Ordinal);
            FillPhonemesFromCatalog(bank, dict, root, blobPath, dtype);
            ApplyCatalogAliases(dict, root);
            if (dict.Count == 0) {
                return;
            }
            bank.SetColorPhonemes(colorId, dict);

            if (root.TryGetProperty("transitions", out var tr)
                    && tr.ValueKind == JsonValueKind.Object) {
                var table = new Dictionary<string, PlushieTransition>(StringComparer.Ordinal);
                FillTransitionPairs(table, tr, blobPath, dtype,
                    bank.TransitionLeftMs, bank.TransitionRightMs, bank.TransitionsAreResidual);
                if (table.Count > 0) {
                    bank.SetColorTransitions(colorId, table);
                }
            }
        }

        static void LoadPhonemeLayer(
                PlushieBank bank,
                string packDir,
                JsonElement layer,
                Dictionary<string, PlushiePhonemePrototype> target,
                string colorId) {
            string catalogRel = layer.TryGetProperty("catalog", out var c) ? c.GetString() : null;
            if (string.IsNullOrEmpty(catalogRel)) {
                return;
            }
            string catalogPath = Path.Combine(packDir, catalogRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(catalogPath)) {
                return;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(catalogPath));
            var root = doc.RootElement;
            string dtype = root.TryGetProperty("dtype", out var dt) ? dt.GetString() ?? "f32" : "f32";
            if (layer.TryGetProperty("dtype", out var ldt) && ldt.ValueKind == JsonValueKind.String) {
                dtype = ldt.GetString() ?? dtype;
            }
            string blobRel = root.TryGetProperty("blob", out var b) ? b.GetString()
                : (layer.TryGetProperty("blob", out var lb) ? lb.GetString() : null);
            if (string.IsNullOrEmpty(blobRel)) {
                return;
            }
            string blobPath = Path.Combine(Path.GetDirectoryName(catalogPath) ?? packDir,
                blobRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(blobPath)) {
                blobPath = Path.Combine(packDir, blobRel.Replace('/', Path.DirectorySeparatorChar));
            }
            if (!File.Exists(blobPath)) {
                return;
            }
            FillPhonemesFromCatalog(bank, target, root, blobPath, dtype);
            ApplyCatalogAliases(target, root);
            _ = colorId;
        }

        static void FillPhonemesFromCatalog(
                PlushieBank bank,
                Dictionary<string, PlushiePhonemePrototype> target,
                JsonElement root,
                string blobPath,
                string dtype) {
            if (!root.TryGetProperty("entries", out var entries)
                    || entries.ValueKind != JsonValueKind.Array) {
                return;
            }
            foreach (var entry in entries.EnumerateArray()) {
                string phoneme = entry.TryGetProperty("phoneme", out var pe) ? pe.GetString() : null;
                if (string.IsNullOrEmpty(phoneme)) {
                    continue;
                }
                string type = entry.TryGetProperty("type", out var te) ? te.GetString() ?? "vowel" : "vowel";
                bool stretch = true;
                if (entry.TryGetProperty("stretch", out var se)) {
                    stretch = se.ValueKind != JsonValueKind.False;
                }
                double naturalMs = entry.TryGetProperty("natural_duration_ms", out var ne) ? ne.GetDouble() : 80;
                double burstMs = entry.TryGetProperty("burst_duration_ms", out var be) ? be.GetDouble() : 25;
                double releaseFrac = entry.TryGetProperty("release_fraction", out var rf) ? rf.GetDouble() : 0;
                bool unvoiced = entry.TryGetProperty("unvoiced", out var ue) && ue.ValueKind == JsonValueKind.True;
                string variantKind = entry.TryGetProperty("variant_kind", out var vk)
                    ? vk.GetString() ?? "pitch" : "pitch";
                string defaultVariant = entry.TryGetProperty("default_variant", out var dv)
                    ? dv.GetString() ?? "p0" : "p0";

                var loaded = new List<PlushiePhonemePrototype>();
                PlushiePhonemePrototype primary = null;
                if (!entry.TryGetProperty("variants", out var vars)
                        || vars.ValueKind != JsonValueKind.Array) {
                    continue;
                }
                foreach (var v in vars.EnumerateArray()) {
                    string id = v.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "p0" : "p0";
                    double f0 = v.TryGetProperty("f0_center_hz", out var f0El) ? f0El.GetDouble() : 0;
                    int frames = v.TryGetProperty("frames", out var fr) ? fr.GetInt32() : 0;
                    int spBins = v.TryGetProperty("sp_bins", out var sb) ? sb.GetInt32() : 0;
                    int melBins = v.TryGetProperty("mel_bins", out var mb) ? mb.GetInt32() : 0;
                    if (frames < 1) {
                        continue;
                    }
                    if (spBins > 0) {
                        bank.SpBins = spBins;
                    }
                    if (melBins > 0) {
                        bank.MelBins = melBins;
                        bank.FeatureFormat = "mel";
                    }
                    var proto = PlushiePhonemePrototype.FromBlob(
                        phoneme, type, stretch,
                        Math.Max(15.0, naturalMs), Math.Max(10.0, burstMs),
                        Math.Clamp(releaseFrac, 0, 0.95), unvoiced, f0,
                        blobPath, dtype,
                        ReadSlice(v, "sp"), ReadSlice(v, "ap"),
                        ReadSlice(v, "mel"), ReadSlice(v, "hsp"),
                        frames, spBins, melBins);
                    loaded.Add(proto);
                    if (id == defaultVariant || primary == null) {
                        primary = proto;
                    }
                }
                if (primary == null || loaded.Count == 0) {
                    continue;
                }
                var arr = loaded.ToArray();
                foreach (var p in arr) {
                    p.Variants = arr;
                    p.VariantKind = variantKind;
                }
                target[phoneme] = primary;
                var bare = BarePhoneme(phoneme);
                if (phoneme.StartsWith("ru/", StringComparison.Ordinal) && !target.ContainsKey(bare)) {
                    target[bare] = primary;
                }
            }
        }

        static void ApplyCatalogAliases(
                Dictionary<string, PlushiePhonemePrototype> target,
                JsonElement root) {
            if (!root.TryGetProperty("aliases", out var aliases)
                    || aliases.ValueKind != JsonValueKind.Object) {
                return;
            }
            foreach (var prop in aliases.EnumerateObject()) {
                string alias = prop.Name;
                string canonical = prop.Value.GetString();
                if (string.IsNullOrEmpty(alias) || string.IsNullOrEmpty(canonical)
                        || target.ContainsKey(alias)) {
                    continue;
                }
                if (target.TryGetValue(canonical, out var proto) && proto != null) {
                    target[alias] = proto;
                    continue;
                }
                // bare / ru/ fallbacks
                if (target.TryGetValue(BarePhoneme(canonical), out proto) && proto != null) {
                    target[alias] = proto;
                }
            }
        }

        static void LoadTransitionsLayer(PlushieBank bank, string packDir, JsonElement layer) {
            string catalogRel = layer.TryGetProperty("catalog", out var c) ? c.GetString() : null;
            if (string.IsNullOrEmpty(catalogRel)) {
                return;
            }
            string catalogPath = Path.Combine(packDir, catalogRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(catalogPath)) {
                return;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(catalogPath));
            var root = doc.RootElement;
            string dtype = root.TryGetProperty("dtype", out var dt) ? dt.GetString() ?? "f32" : "f32";
            string blobRel = root.TryGetProperty("blob", out var b) ? b.GetString() : null;
            if (string.IsNullOrEmpty(blobRel)) {
                return;
            }
            string blobPath = Path.Combine(Path.GetDirectoryName(catalogPath) ?? packDir,
                blobRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(blobPath)) {
                blobPath = Path.Combine(packDir, blobRel.Replace('/', Path.DirectorySeparatorChar));
            }
            if (!File.Exists(blobPath)) {
                return;
            }

            if (root.TryGetProperty("left_ms", out var lm)) {
                bank.SetTransitionTiming(lm.GetDouble(),
                    root.TryGetProperty("right_ms", out var rm) ? rm.GetDouble() : bank.TransitionRightMs,
                    root.TryGetProperty("frames", out var fr) ? fr.GetInt32() : bank.TransitionFrames);
            } else if (root.TryGetProperty("right_ms", out var rm2)) {
                bank.SetTransitionTiming(bank.TransitionLeftMs, rm2.GetDouble(), bank.TransitionFrames);
            }
            if (root.TryGetProperty("frames", out var fr2) && !root.TryGetProperty("left_ms", out _)) {
                bank.SetTransitionTiming(bank.TransitionLeftMs, bank.TransitionRightMs, fr2.GetInt32());
            }
            bool residual = false;
            if (root.TryGetProperty("format", out var fmt)) {
                var fs = fmt.GetString();
                residual = fs != null
                    && fs.Equals("residual_log", StringComparison.OrdinalIgnoreCase);
            }
            bank.SetTransitionsResidual(residual);
            if (bank.FftSize > 0) {
                bank.SpBins = bank.FftSize / 2 + 1;
            }

            FillTransitionPairs(bank.TransitionsMutable, root, blobPath, dtype,
                bank.TransitionLeftMs, bank.TransitionRightMs, residual);

            if (root.TryGetProperty("classes", out var classes)
                    && classes.ValueKind == JsonValueKind.Array) {
                foreach (var p in classes.EnumerateArray()) {
                    string cls = p.TryGetProperty("class", out var ce) ? ce.GetString() : null;
                    if (string.IsNullOrEmpty(cls)) {
                        continue;
                    }
                    int frames = p.TryGetProperty("frames", out var fr) ? fr.GetInt32() : bank.TransitionFrames;
                    int spBins = p.TryGetProperty("sp_bins", out var sb) ? sb.GetInt32() : bank.SpBins;
                    var sp = ReadSlice(p, "sp");
                    var ap = ReadSlice(p, "ap");
                    if (sp == null || ap == null || frames < 1) {
                        continue;
                    }
                    bank.ClassTransitionsMutable[cls] = PlushieTransition.FromBlob(
                        cls, cls, bank.TransitionLeftMs, bank.TransitionRightMs, residual,
                        blobPath, dtype, sp, ap, frames, spBins);
                }
            }
        }

        static void FillTransitionPairs(
                Dictionary<string, PlushieTransition> target,
                JsonElement root,
                string blobPath,
                string dtype,
                double leftMs,
                double rightMs,
                bool residual) {
            if (!root.TryGetProperty("pairs", out var pairs)
                    || pairs.ValueKind != JsonValueKind.Array) {
                return;
            }
            foreach (var p in pairs.EnumerateArray()) {
                string a = p.TryGetProperty("a", out var ae) ? ae.GetString() : null;
                string b = p.TryGetProperty("b", out var be) ? be.GetString() : null;
                if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) {
                    continue;
                }
                if (PlushieBank.IsSkipSelfTransition(a, b) || a == "ru/ban" || b == "ru/ban") {
                    continue;
                }
                int frames = p.TryGetProperty("frames", out var fr) ? fr.GetInt32() : 16;
                int spBins = p.TryGetProperty("sp_bins", out var sb) ? sb.GetInt32() : 0;
                var sp = ReadSlice(p, "sp");
                var ap = ReadSlice(p, "ap");
                if (sp == null || ap == null || frames < 1) {
                    continue;
                }
                string cls = p.TryGetProperty("class", out var c) ? c.GetString() ?? "" : "";
                string key = PlushieBank.TransitionKey(a, b);
                var traj = PlushieTransition.FromBlob(
                    key, cls, leftMs, rightMs, residual,
                    blobPath, dtype, sp, ap, frames, spBins);
                if (p.TryGetProperty("pitch_bands", out var pbs)
                        && pbs.ValueKind == JsonValueKind.Array) {
                    var bandList = new List<PlushieTransition>();
                    foreach (var pb in pbs.EnumerateArray()) {
                        double f0 = pb.TryGetProperty("f0_center_hz", out var f0El) ? f0El.GetDouble() : 0;
                        int bf = pb.TryGetProperty("frames", out var bfr) ? bfr.GetInt32() : frames;
                        int bb = pb.TryGetProperty("sp_bins", out var bsb) ? bsb.GetInt32() : spBins;
                        var bsp = ReadSlice(pb, "sp");
                        var bap = ReadSlice(pb, "ap");
                        if (bsp == null || bap == null || bf < 1) {
                            continue;
                        }
                        bandList.Add(PlushieTransition.FromBlob(
                            key, cls, leftMs, rightMs, residual,
                            blobPath, dtype, bsp, bap, bf, bb, f0));
                    }
                    if (bandList.Count > 0) {
                        traj.PitchBands = bandList.ToArray();
                    }
                }
                target[key] = traj;
            }
        }

        static (long offset, int nbytes)? ReadSlice(JsonElement parent, string name) {
            if (!parent.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Object) {
                return null;
            }
            if (!el.TryGetProperty("offset", out var off) || !el.TryGetProperty("nbytes", out var nb)) {
                return null;
            }
            long offset = off.GetInt64();
            int nbytes = nb.GetInt32();
            if (offset < 0 || nbytes < 1) {
                return null;
            }
            return (offset, nbytes);
        }

        static string BarePhoneme(string phoneme) {
            if (string.IsNullOrEmpty(phoneme)) {
                return phoneme;
            }
            int slash = phoneme.IndexOf('/');
            return slash >= 0 && slash < phoneme.Length - 1
                ? phoneme.Substring(slash + 1)
                : phoneme;
        }

        internal static double[] ReadBlobMatrix(
                string blobPath, string dtype, long offset, int nbytes, int frames, int bins) {
            if (frames < 1 || bins < 1 || nbytes < 1) {
                return Array.Empty<double>();
            }
            int n = frames * bins;
            bool f32 = !string.Equals(dtype, "f64", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(dtype, "float64", StringComparison.OrdinalIgnoreCase);
            int expect = n * (f32 ? 4 : 8);
            if (nbytes < expect) {
                // tolerate catalog nbytes == padded; only require enough payload
                if (nbytes < n * (f32 ? 4 : 8)) {
                    Serilog.Log.Warning(
                        "Plushie pack slice too small: {Path} off={Off} nbytes={Nb} expect={Exp}",
                        blobPath, offset, nbytes, expect);
                    return Array.Empty<double>();
                }
            }
            var data = new double[n];
            using var fs = new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            fs.Seek(offset, SeekOrigin.Begin);
            using var br = new BinaryReader(fs);
            if (f32) {
                for (int i = 0; i < n; i++) {
                    data[i] = br.ReadSingle();
                }
            } else {
                for (int i = 0; i < n; i++) {
                    data[i] = br.ReadDouble();
                }
            }
            return data;
        }
    }
}
