using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DynamicData.Binding;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    /// <summary>
    /// Remembers how often each alias was chosen, per singer.
    /// Saved to %AppData%\OpenUtau\lyric_usage.json
    /// </summary>
    static class LyricUsage {
        static readonly object sync = new object();
        static Dictionary<string, Dictionary<string, int>>? data;

        static string FilePath => System.IO.Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
            "OpenUtau", "lyric_usage.json");

        static Dictionary<string, Dictionary<string, int>> Load() {
            if (data != null) {
                return data;
            }
            try {
                if (System.IO.File.Exists(FilePath)) {
                    data = System.Text.Json.JsonSerializer
                        .Deserialize<Dictionary<string, Dictionary<string, int>>>(System.IO.File.ReadAllText(FilePath));
                }
            } catch (System.Exception e) {
                Serilog.Log.Error(e, "Failed to load lyric usage.");
            }
            if (data == null) {
                data = new Dictionary<string, Dictionary<string, int>>();
            }
            return data;
        }

        public static Dictionary<string, int> Snapshot(string singerId) {
            lock (sync) {
                var all = Load();
                return all.TryGetValue(singerId, out var d)
                    ? new Dictionary<string, int>(d)
                    : new Dictionary<string, int>();
            }
        }

        public static void Increment(string singerId, string alias) {
            if (string.IsNullOrEmpty(singerId) || string.IsNullOrEmpty(alias)) {
                return;
            }
            lock (sync) {
                var all = Load();
                if (!all.TryGetValue(singerId, out var d)) {
                    d = new Dictionary<string, int>();
                    all[singerId] = d;
                }
                d[alias] = d.TryGetValue(alias, out var c) ? c + 1 : 1;
                try {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
                    System.IO.File.WriteAllText(FilePath, System.Text.Json.JsonSerializer.Serialize(all));
                } catch (System.Exception e) {
                    Serilog.Log.Error(e, "Failed to save lyric usage.");
                }
            }
        }
    }

    partial class LyricBoxViewModel : ViewModelBase {
        public class SuggestionItem {
            public string Alias { get; set; } = string.Empty;
            public string Source { get; set; } = string.Empty;
        }

        const int MaxSuggestions = 1000;
        static readonly System.Text.RegularExpressions.Regex pitchRegex =
            new System.Text.RegularExpressions.Regex(@"_([A-G])(#?)(-?\d)");

        // Pitch written in the alias, like "_C#4" or "_D3S". Aliases without a pitch go last.
        static int PitchKey(string alias) {
            var m = pitchRegex.Match(alias);
            if (!m.Success) {
                return int.MaxValue;
            }
            int semitone = "C.D.EF.G.A.B".IndexOf(m.Groups[1].Value[0]);
            if (m.Groups[2].Value == "#") {
                semitone++;
            }
            if (!int.TryParse(m.Groups[3].Value, out int octave)) {
                return int.MaxValue;
            }
            return octave * 12 + semitone;
        }

        // "ら_F3" -> "ら", "ら2_F3S" -> "ら", "a ら_F3S溜" -> "ら", "- あ_E3S" -> "あ".
        // Used so that a note that already has a pitch suffix (or a VCV prefix)
        // still lists all the variants of its lyric.
        static string BaseLyric(string lyric) {
            int i = lyric.IndexOf('_');
            string s = i > 0 ? lyric.Substring(0, i) : lyric;
            int sp = s.LastIndexOf(' ');
            if (sp >= 0 && sp < s.Length - 1) {
                s = s.Substring(sp + 1);
            }
            s = s.TrimEnd("0123456789".ToCharArray());
            return s.Length > 0 ? s : lyric;
        }

        // Same syllable as the base lyric: "き", "き2", "a き_C4" match "き",
        // but "きゃ", "きゅ", "ひき" do not.
        static bool MatchesBase(string alias, string baseText) {
            string core = BaseLyric(alias);
            if (!core.StartsWith(baseText, System.StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            int end = baseText.Length;
            return end >= core.Length || "ゃゅょぁぃぅぇぉャュョァィゥェォ".IndexOf(core[end]) < 0;
        }

        [Reactive] public partial UVoicePart? Part { get; set; }
        [Reactive] public partial LyricBoxNoteOrPhoneme? NoteOrPhoneme { get; set; }
        [Reactive] public partial bool IsVisible { get; set; }
        [Reactive] public partial string? Text { get; set; }
        [Reactive] public partial SuggestionItem? SelectedSuggestion { get; set; }
        [Reactive] public partial ObservableCollectionExtended<SuggestionItem> Suggestions { get; set; }

        public bool IsAliasBox => isAliasBox.Value;
        private readonly ObservableAsPropertyHelper<bool> isAliasBox;

        public LyricBoxViewModel() {
            Text = string.Empty;
            Suggestions = new ObservableCollectionExtended<SuggestionItem>();

            this.WhenAnyValue(x => x.Text, x => x.IsVisible)
                .Subscribe(_ => UpdateSuggestion());
            this.WhenAnyValue(x => x.SelectedSuggestion)
                .OfType<SuggestionItem>()
                .Subscribe(ss => Serilog.Log.Information(ss.Alias));

            isAliasBox = this.WhenAnyValue(x => x.NoteOrPhoneme)
                .Select(v => v is LyricBoxPhoneme)
                .ToProperty(this, x => x.IsAliasBox);
        }

        private void UpdateSuggestion() {
            if (Part == null || NoteOrPhoneme == null) {
                Suggestions.Clear();
                return;
            }
            var singer = DocManager.Inst.Project.tracks[Part.trackNo].Singer;
            if (singer == null || !singer.Found || !singer.Loaded) {
                Suggestions.Clear();
                Suggestions.Add(new SuggestionItem() {
                    Alias = "No Singer",
                });
                return;
            }
            // While the box still shows the note's own lyric (just opened), search by its base
            // lyric without the pitch suffix. Once the person types, search what they typed.
            string original = string.Empty;
            if (NoteOrPhoneme is LyricBoxNote lyricNote) {
                original = lyricNote.Unwrap().lyric;
            } else if (NoteOrPhoneme is LyricBoxPhoneme lyricPhoneme) {
                original = lyricPhoneme.Unwrap().phoneme;
            }
            string query = Text ?? string.Empty;
            bool strictBase = false;
            if (query == original) {
                query = BaseLyric(query);
                // Only for kana/kanji lyrics; romaji lyrics keep the normal partial match.
                strictBase = query.Any(ch => ch > 127);
            }
            var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
            Task.Run(() => {
                var usage = LyricUsage.Snapshot(singer.Id);
                return singer.GetSuggestions(query, IsAliasBox).Select(oto => new SuggestionItem() {
                    Alias = oto.Key,
                    Source = string.IsNullOrEmpty(oto.Value.Set)
                        ? singer.Id
                        : oto.Key == oto.Value.Alias
                            ? $"{oto.Value.Set}"
                            : ThemeManager.GetString("oto.phonetic"),
                })
                .Where(s => !strictBase || MatchesBase(s.Alias, query))
                // Often used first, then by pitch (C4 and C4S sit next to each other).
                .OrderByDescending(s => usage.TryGetValue(s.Alias, out var c) ? c : 0)
                .ThenBy(s => PitchKey(s.Alias))
                .ThenBy(s => s.Alias, System.StringComparer.Ordinal)
                .Take(MaxSuggestions)
                .ToList();
            }).ContinueWith(task => {
                Suggestions.Clear();
                if (!string.IsNullOrEmpty(Text) && Core.Util.ActiveLyricsHelper.Inst.Current != null) {
                    string text = Core.Util.ActiveLyricsHelper.Inst.Current.Convert(Text);
                    Suggestions.Add(new SuggestionItem() {
                        Alias = text,
                        Source = Core.Util.ActiveLyricsHelper.Inst.Current.Source,
                    });
                    if (Core.Util.Preferences.Default.LyricsHelperBrackets) {
                        text = $"[{text}]";
                        Suggestions.Add(new SuggestionItem() {
                            Alias = text,
                            Source = Core.Util.ActiveLyricsHelper.Inst.Current.Source,
                        });
                    }
                }
                if (!task.IsFaulted) {
                    var seenAliases = Suggestions
                        .Select(s => s.Alias)
                        .ToHashSet();
                    var uniqueResults = ((Task<List<SuggestionItem>>)task).Result
                        .Where(s => !string.IsNullOrEmpty(s.Alias) && seenAliases.Add(s.Alias));
                    Suggestions.AddRange(uniqueResults);
                }
            }, scheduler);
        }

        public void Commit() {
            if (Part == null || NoteOrPhoneme == null || Text == null) {
                return;
            }
            if (!IsAliasBox) {
                var note = NoteOrPhoneme as LyricBoxNote;
                if (Text == note!.Unwrap().lyric) {
                    return;
                }
            } else {
                var phoneme = NoteOrPhoneme as LyricBoxPhoneme;
                if (Text == phoneme!.Unwrap().phoneme) {
                    return;
                }
            }
            var usageSinger = DocManager.Inst.Project.tracks[Part.trackNo].Singer;
            if (usageSinger != null && !string.IsNullOrEmpty(Text)) {
                LyricUsage.Increment(usageSinger.Id, Text);
            }
            if (IsAliasBox) {
                DocManager.Inst.StartUndoGroup("command.phoneme.edit");
                var phoneme = (NoteOrPhoneme as LyricBoxPhoneme)!.Unwrap();
                var note = phoneme.Parent;
                int index = phoneme.index;
                DocManager.Inst.ExecuteCmd(new ChangePhonemeAliasCommand(Part, note.Extends ?? note, index, Text));
            } else {
                DocManager.Inst.StartUndoGroup("command.note.lyric");
                DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(Part, (NoteOrPhoneme as LyricBoxNote)!.Unwrap(), Text));
            }
            DocManager.Inst.EndUndoGroup();
        }
    }

    public abstract class LyricBoxNoteOrPhoneme { }
    public class LyricBoxNote : LyricBoxNoteOrPhoneme {
        public UNote note;
        public LyricBoxNote(UNote note) { this.note = note; }
        public UNote Unwrap() => note;
    }
    public class LyricBoxPhoneme : LyricBoxNoteOrPhoneme {
        public UPhoneme phoneme;
        public LyricBoxPhoneme(UPhoneme phoneme) { this.phoneme = phoneme; }
        public UPhoneme Unwrap() => phoneme;
    }
}
