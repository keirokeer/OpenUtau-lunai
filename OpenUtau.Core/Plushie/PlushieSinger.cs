using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Plushie {
    public class PlushieSinger : USinger {
        public override string Id => voicebank.Id;
        public override string Name => voicebank.Name;
        public override Dictionary<string, string> LocalizedNames => voicebank.LocalizedNames;
        public override IList<string> SearchTerms => voicebank.SearchTerms;
        public override USingerType SingerType => USingerType.Plushie;
        public override string BasePath => voicebank.BasePath;
        public override string Author => voicebank.Author;
        public override string Voice => voicebank.Voice;
        public override string Location => Path.GetDirectoryName(voicebank.File);
        public override string Web => voicebank.Web;
        public override string Version => voicebank.Version;
        public override string OtherInfo => voicebank.OtherInfo;
        public override IList<string> Errors => errors;
        public override string Avatar => voicebank.Image == null ? null : Path.Combine(Location, voicebank.Image);
        public override byte[] AvatarData => avatarData;
        public override string Portrait => voicebank.Portrait == null ? null : Path.Combine(Location, voicebank.Portrait);
        public override float PortraitOpacity => voicebank.PortraitOpacity;
        public override int PortraitHeight => voicebank.PortraitHeight;
        public override string Sample => voicebank.Sample == null ? null : Path.Combine(Location, voicebank.Sample);
        public override string DefaultPhonemizer => voicebank.DefaultPhonemizer;
        public override string DsdurConfigured => voicebank.Dsdur;
        public override string NhvConfigured => voicebank.Nhv;
        public override Encoding TextFileEncoding => voicebank.TextFileEncoding;
        public override IList<USubbank> Subbanks => subbanks;
        public override IList<UOto> Otos => otos;

        /// <summary>
        /// Full bank (phoneme matrices index). Loaded lazily on first access —
        /// singer discovery only needs character.yaml + phonemes.txt.
        /// </summary>
        public PlushieBank Bank {
            get {
                EnsureBankLoaded();
                return bank;
            }
            private set => bank = value;
        }

        readonly Voicebank voicebank;
        readonly List<string> errors = new List<string>();
        readonly List<USubbank> subbanks = new List<USubbank>();
        readonly List<UOto> otos = new List<UOto>();
        readonly object bankLock = new object();
        PlushieBank bank;
        byte[] avatarData;

        public PlushieSinger(Voicebank voicebank) {
            this.voicebank = voicebank;
            found = true;
            try {
                LoadSubbanks();
                LoadLightOtos();
                if (Avatar != null && File.Exists(Avatar)) {
                    avatarData = File.ReadAllBytes(Avatar);
                }
                // Ready for track attach / singer list. Heavy PlushieBank.Load waits
                // until Bank is accessed (render / suggestions / phonemizer).
                loaded = true;
            } catch (Exception e) {
                errors.Add(e.Message);
                Log.Error(e, "Failed to load Plushie singer {Id}", Id);
                bank = new PlushieBank();
                loaded = false;
            }
        }

        public override void EnsureLoaded() {
            if (!Loaded) {
                Reload();
                return;
            }
            EnsureBankLoaded();
        }

        public override void Reload() {
            try {
                voicebank.Reload();
                lock (bankLock) {
                    bank = PlushieBank.Load(Location);
                }
                LoadSubbanks();
                RebuildOtosFromBank();
                errors.Clear();
                loaded = true;
            } catch (Exception e) {
                errors.Clear();
                errors.Add(e.Message);
                Log.Error(e, "Failed to reload Plushie singer {Id}", Id);
                loaded = false;
            }
        }

        void EnsureBankLoaded() {
            if (bank != null) {
                return;
            }
            lock (bankLock) {
                if (bank != null) {
                    return;
                }
                try {
                    bank = PlushieBank.Load(Location);
                    RebuildOtosFromBank();
                } catch (Exception e) {
                    errors.Add(e.Message);
                    Log.Error(e, "Failed to load Plushie bank {Id}", Id);
                    bank = new PlushieBank();
                }
            }
        }

        /// <summary>
        /// Cheap phone list for singer discovery — phonemes.txt only, no meta/bin I/O.
        /// </summary>
        void LoadLightOtos() {
            otos.Clear();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string txt = Path.Combine(Location, "phonemes.txt");
            if (File.Exists(txt)) {
                foreach (var raw in File.ReadAllLines(txt)) {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) {
                        continue;
                    }
                    int sep = line.IndexOfAny(new[] { '\t', ' ', ',' });
                    string phone = sep > 0 ? line.Substring(0, sep).Trim() : line;
                    if (phone.Length == 0 || !seen.Add(phone)) {
                        continue;
                    }
                    otos.Add(UOto.OfDummy(phone));
                }
                return;
            }
            // Fallback when phonemes.txt is missing: read phoneme keys from meta only.
            string dir = Path.Combine(Location, "phonemes");
            if (!Directory.Exists(dir)) {
                return;
            }
            foreach (var meta in Directory.EnumerateFiles(dir, "*.meta.json")) {
                string name = Path.GetFileName(meta);
                if (name.Contains("__p", StringComparison.Ordinal)
                    || name.Contains("__e", StringComparison.Ordinal)) {
                    continue;
                }
                string phone = null;
                try {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(meta));
                    if (doc.RootElement.TryGetProperty("phoneme", out var pe)) {
                        phone = pe.GetString();
                    }
                } catch {
                    // ignore broken meta
                }
                if (!string.IsNullOrEmpty(phone) && seen.Add(phone)) {
                    otos.Add(UOto.OfDummy(phone));
                }
            }
        }

        void RebuildOtosFromBank() {
            if (bank?.Phonemes == null) {
                return;
            }
            otos.Clear();
            foreach (var phone in bank.Phonemes.Keys.OrderBy(x => x, StringComparer.Ordinal)) {
                otos.Add(UOto.OfDummy(phone));
            }
        }

        void LoadSubbanks() {
            subbanks.Clear();
            if (voicebank.Subbanks != null) {
                foreach (var sb in voicebank.Subbanks) {
                    // VoicebankLoader injects a blank placeholder when character.yaml has no subbanks.
                    bool blank = string.IsNullOrEmpty(sb.Color)
                        && string.IsNullOrEmpty(sb.Suffix)
                        && (sb.ToneRanges == null || sb.ToneRanges.Length == 0);
                    if (blank) {
                        continue;
                    }
                    subbanks.Add(new USubbank(sb));
                }
            }
            // At least one subbank so CLR / phonemizer have a default voice color.
            if (subbanks.Count == 0) {
                subbanks.Add(new USubbank(new Subbank {
                    Color = "01: standard",
                    Suffix = "standard",
                    ToneRanges = Array.Empty<string>(),
                }));
            }
        }

        public override bool TryGetOto(string phoneme, out UOto oto) {
            oto = UOto.OfDummy(phoneme);
            return true;
        }

        public override Dictionary<string, UOto> GetSuggestions(string text, bool isAlias) {
            EnsureBankLoaded();
            bool all = string.IsNullOrEmpty(text);
            string q = text?.ToLowerInvariant() ?? string.Empty;
            return bank.Phonemes.Keys
                .Where(k => all || k.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(k => k, k => UOto.OfDummy(k));
        }
    }
}
