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

        public PlushieBank Bank { get; private set; }

        readonly Voicebank voicebank;
        readonly List<string> errors = new List<string>();
        readonly List<USubbank> subbanks = new List<USubbank>();
        readonly List<UOto> otos = new List<UOto>();
        byte[] avatarData;

        public PlushieSinger(Voicebank voicebank) {
            this.voicebank = voicebank;
            found = true;
            try {
                Bank = PlushieBank.Load(Location);
                LoadSubbanks();
                foreach (var phone in Bank.Phonemes.Keys.OrderBy(x => x, StringComparer.Ordinal)) {
                    otos.Add(UOto.OfDummy(phone));
                }
                if (Avatar != null && File.Exists(Avatar)) {
                    avatarData = File.ReadAllBytes(Avatar);
                }
                loaded = true;
            } catch (Exception e) {
                errors.Add(e.Message);
                Log.Error(e, "Failed to load Plushie singer {Id}", Id);
                Bank = new PlushieBank();
                loaded = false;
            }
        }

        public override void EnsureLoaded() {
            if (Loaded) {
                return;
            }
            Reload();
        }

        public override void Reload() {
            try {
                voicebank.Reload();
                Bank = PlushieBank.Load(Location);
                LoadSubbanks();
                otos.Clear();
                foreach (var phone in Bank.Phonemes.Keys.OrderBy(x => x, StringComparer.Ordinal)) {
                    otos.Add(UOto.OfDummy(phone));
                }
                errors.Clear();
                loaded = true;
            } catch (Exception e) {
                errors.Clear();
                errors.Add(e.Message);
                Log.Error(e, "Failed to reload Plushie singer {Id}", Id);
                loaded = false;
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
            bool all = string.IsNullOrEmpty(text);
            string q = text?.ToLowerInvariant() ?? string.Empty;
            return Bank.Phonemes.Keys
                .Where(k => all || k.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(k => k, k => UOto.OfDummy(k));
        }
    }
}