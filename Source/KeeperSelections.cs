using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace FrameTwins
{
    // A path can belong to a full-video group and to several unrelated partial-match pairs.
    // Selection is scoped to a group. Another group may need to confirm a conflicting choice.
    internal sealed class KeeperSelections
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private readonly Dictionary<string, Choice> saved = new Dictionary<string, Choice>(StringComparer.Ordinal);
        private readonly Dictionary<MatchGroup, Choice> active = new Dictionary<MatchGroup, Choice>();
        private readonly HashSet<string> automaticVariants = new HashSet<string>(StringComparer.Ordinal);
        private ILookup<string, Choice> byPath;

        private sealed class Choice
        {
            public string Key, Path, Identity, Digest, Version, OtherFile;
            public long Size, Modified;
            public VideoItem CheckedItem;
            public bool MatchesItem;
            public HashSet<string> ConflictingGroups = new HashSet<string>(StringComparer.Ordinal);

            public Choice ForGroup(string key)
            {
                var copy = (Choice)MemberwiseClone();
                copy.Key = key;
                copy.ConflictingGroups = new HashSet<string>(StringComparer.Ordinal);
                return copy;
            }

            public bool Matches(VideoItem file)
            {
                if (CheckedItem == file) return MatchesItem;
                string digest = file.Digest ?? file.ReviewDigest;
                if (!Paths.Equals(Path, file.Path) || Size != file.Size || Modified != file.ModifiedUtcTicks ||
                    (Version != null && Version != file.MediaVersion) ||
                    (!String.IsNullOrEmpty(Digest) && !String.IsNullOrEmpty(digest) && Digest != digest)) return false;
                CheckedItem = file;
                MatchesItem = !String.IsNullOrEmpty(Identity) ? Identity == FileIdentity(file) :
                    !String.IsNullOrEmpty(Digest) && Digest == digest;
                return MatchesItem;
            }
        }

        public void Load(XElement root)
        {
            foreach (var group in root.Elements("automaticVariant")) automaticVariants.Add(group.Value);
            foreach (var element in root.Elements("keeper"))
            {
                string key = (string)element.Attribute("group");
                string path = (string)element.Attribute("path");
                long size, ticks;
                if (String.IsNullOrEmpty(key) || String.IsNullOrEmpty(path) ||
                    !Int64.TryParse((string)element.Attribute("size"), out size) ||
                    !Int64.TryParse((string)element.Attribute("modified"), out ticks)) continue;
                saved[key] = new Choice { Key = key, Path = path, Size = size, Modified = ticks,
                    Digest = (string)element.Attribute("digest"), Identity = (string)element.Attribute("id"),
                    Version = (string)element.Attribute("mediaVersion"), OtherFile = (string)element.Attribute("otherFile") };
                foreach (var group in element.Elements("conflict")) saved[key].ConflictingGroups.Add(group.Value);
            }
            byPath = null;
        }

        public IEnumerable<XElement> Settings()
        {
            return saved.Values.Where(c => !String.IsNullOrEmpty(c.Identity) || !String.IsNullOrEmpty(c.Digest)).Select(c =>
                new XElement("keeper", new XAttribute("group", c.Key), new XAttribute("path", c.Path),
                    new XAttribute("size", c.Size), new XAttribute("modified", c.Modified),
                    c.Identity == null ? null : new XAttribute("id", c.Identity),
                    c.Version == null ? null : new XAttribute("mediaVersion", c.Version),
                    c.Digest == null ? null : new XAttribute("digest", c.Digest),
                    c.OtherFile == null ? null : new XAttribute("otherFile", c.OtherFile),
                    c.ConflictingGroups.Select(k => new XElement("conflict", k))))
                .Concat(automaticVariants.Select(k => new XElement("automaticVariant", k)));
        }

        private static string GroupKey(MatchGroup group)
        {
            group = ExcerptGroups.PrimaryRow(group);
            var source = IgnoredPairs.SourceOf(group);
            if (source == group && group.Kind == "Exact" && !String.IsNullOrEmpty(group.Files[0].Digest))
                return "Exact:" + group.Files[0].Digest;
            string members = String.Join("\n", group.Files.Select(f => f.Path.ToUpperInvariant()).OrderBy(p => p, StringComparer.Ordinal));
            string prefix = source == group ? group.Kind : "Subset:" + GroupKey(source);
            using (var sha = SHA256.Create())
                return prefix + ":" + Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(members)));
        }

        public void Bind(ScanResult results)
        {
            BindGroups(results.Groups);
        }

        internal void BindGroups(IEnumerable<MatchGroup> groups)
        {
            active.Clear();
            if (saved.Count == 0) return;
            foreach (var group in groups)
            {
                Choice choice;
                if (saved.TryGetValue(GroupKey(group), out choice) && group.Files.Any(choice.Matches))
                    active[group] = choice;
            }
        }

        public void BindVariantChoices(Dictionary<MatchGroup, List<MatchGroup>> covered)
        {
            if (saved.Count == 0) return;
            foreach (var entry in covered)
            {
                string key = GroupKey(entry.Key);
                if (active.ContainsKey(entry.Key) || automaticVariants.Contains(key)) continue;
                var choices = new List<Choice>();
                foreach (var strict in entry.Value)
                {
                    Choice choice;
                    if (saved.TryGetValue(GroupKey(strict), out choice) && strict.Files.Any(choice.Matches)) choices.Add(choice);
                }
                // The original choice and its independent confirmation still belong
                // to the stricter group. Only inherit a keeper when its choices agree.
                if (choices.Count > 0 && choices.All(c => Paths.Equals(c.Path, choices[0].Path)))
                    active[entry.Key] = choices[0].ForGroup(key);
            }
        }

        private List<KeyValuePair<MatchGroup, Choice>> PriorChoices(MatchGroup pair, HashSet<string> savedPaths,
            bool hasSubsets, IgnoredPairs ignored)
        {
            var matches = new List<KeyValuePair<MatchGroup, Choice>>();
            if (!pair.Files.Any(f => savedPaths.Contains(f.Path))) return matches;
            var previous = new List<MatchGroup> { pair };
            if (hasSubsets && IgnoredPairs.SourceOf(pair) == pair)
                previous.AddRange(ignored.Project(previous).Where(g => g != pair));
            foreach (var group in previous)
            {
                Choice choice;
                if (saved.TryGetValue(GroupKey(group), out choice) && group.Files.Any(choice.Matches))
                    matches.Add(new KeyValuePair<MatchGroup, Choice>(group, choice));
            }
            return matches;
        }

        // A shared scene can replace several old pair groups. If a cut is later removed,
        // a whole-video group can also become the only remaining view of the kept file.
        public bool MigratePartialChoices(List<MatchGroup> groups, IgnoredPairs ignored,
            Dictionary<MatchGroup, List<MatchGroup>> coveredPartials = null)
        {
            if (saved.Count == 0 || ((coveredPartials == null || coveredPartials.Count == 0) &&
                !groups.Any(g => IgnoredPairs.SourceOf(g).PreviousPartialGroups != null))) return false;
            var partialPaths = new HashSet<string>(saved.Values.Where(c => c.Key.StartsWith("Partial:", StringComparison.Ordinal) ||
                c.Key.StartsWith("Subset:Partial:", StringComparison.Ordinal) || c.Key.StartsWith("Variant:", StringComparison.Ordinal) ||
                c.Key.StartsWith("Subset:Variant:", StringComparison.Ordinal)).Select(c => c.Path), Paths);
            if (partialPaths.Count == 0) return false;
            bool hasSubsets = saved.Keys.Any(k => k.StartsWith("Subset:Partial:", StringComparison.Ordinal) || k.StartsWith("Subset:Variant:", StringComparison.Ordinal));
            var prior = new Dictionary<MatchGroup, List<KeyValuePair<MatchGroup, Choice>>>();
            var replacements = new Dictionary<string, Choice>(StringComparer.Ordinal);
            var retire = new HashSet<Choice>();
            var liveKeys = new HashSet<string>(StringComparer.Ordinal);
            bool changed = false;
            foreach (var group in groups)
            {
                var pairs = IgnoredPairs.SourceOf(group).PreviousPartialGroups;
                List<MatchGroup> collapsed;
                if (coveredPartials != null && coveredPartials.TryGetValue(group, out collapsed))
                    pairs = pairs == null ? collapsed : pairs.Concat(collapsed).ToList();
                if (pairs == null && group.Kind != "Partial" && group.Kind != "Variant") continue;
                string key = GroupKey(group);
                liveKeys.Add(key);
                if (pairs == null) continue;
                var members = new HashSet<VideoItem>(group.Files);
                var choices = new HashSet<Choice>();
                foreach (var pair in pairs)
                {
                    List<KeyValuePair<MatchGroup, Choice>> matches;
                    if (!prior.TryGetValue(pair, out matches))
                    {
                        matches = PriorChoices(pair, partialPaths, hasSubsets, ignored);
                        prior.Add(pair, matches);
                    }
                    foreach (var match in matches)
                        if (match.Value.Key != key && match.Key.Files.All(members.Contains)) choices.Add(match.Value);
                }
                if (choices.Count == 0) continue;
                Choice selected;
                if (!saved.TryGetValue(key, out selected) || !group.Files.Any(selected.Matches)) selected = choices.First();
                if (choices.Any(c => !Paths.Equals(c.Path, selected.Path)))
                {
                    foreach (var choice in choices) changed |= choice.ConflictingGroups.Add(key);
                    continue;
                }
                foreach (var choice in choices) changed |= choice.ConflictingGroups.Remove(key);
                if (selected.Key != key) replacements[key] = selected.ForGroup(key);
                retire.UnionWith(choices);
            }
            // A pair can contribute to two scenes. Copy its choice to both before retiring it.
            retire.RemoveWhere(c => liveKeys.Contains(c.Key) || c.ConflictingGroups.Count > 0);
            foreach (var choice in retire) saved.Remove(choice.Key);
            foreach (var entry in replacements) saved[entry.Key] = entry.Value;
            if (!changed && retire.Count == 0 && replacements.Count == 0) return false;
            byPath = null;
            return true;
        }

        public int ManualIndex(MatchGroup group)
        {
            Choice choice;
            return active.TryGetValue(group, out choice) ? group.Files.FindIndex(choice.Matches) : -1;
        }

        private IEnumerable<Choice> ChoicesFor(VideoItem file)
        {
            if (byPath == null) byPath = saved.Values.ToLookup(c => c.Path, Paths);
            return byPath[file.Path].Where(c => c.Matches(file));
        }

        public bool IsKept(VideoItem file) { return ChoicesFor(file).Any(); }

        internal string SavedChoiceNote(VideoItem file)
        {
            int count = ChoicesFor(file).Count();
            if (count == 0) return null;
            return count == 1 ? "Previously marked to keep in another group." :
                String.Format("Previously marked to keep in {0:N0} other groups.", count);
        }

        // Retain one label, never used for identity or eligibility, so a choice
        // still has context after its original group disappears.
        private static string OtherName(MatchGroup group, string path)
        {
            var other = group.Files.FirstOrDefault(f => !Paths.Equals(f.Path, path));
            return other == null ? null : System.IO.Path.GetFileName(other.Path);
        }

        internal sealed class SavedChoice
        {
            internal object Token;
            internal string Key;
            internal int Order;
            public string Path { get; internal set; }
            public string Context { get; internal set; }
            public string Label { get { return Path + " · " + Context; } }
        }

        private static string GroupLabel(string key)
        {
            var kind = key.StartsWith("Subset:", StringComparison.Ordinal) ? key.Substring(7) : key;
            switch (kind.Split(':')[0])
            {
                case "Exact": return "Exact copies";
                case "Visual": return "Visual matches";
                case "Variant": return "Scene comparison";
                case "Partial": return "Shared footage";
                case "Excerpts": return "Excerpts";
                default: return "Match group";
            }
        }

        internal List<SavedChoice> SavedChoices(VideoItem focus, MatchGroup current)
        {
            IEnumerable<Choice> choices = focus == null ? saved.Values.AsEnumerable() : ChoicesFor(focus);
            var groups = active.ToLookup(p => p.Value, p => p.Key);
            var rows = new List<SavedChoice>();
            foreach (var choice in choices)
            {
                var group = groups[choice].FirstOrDefault(g => g == current) ?? groups[choice].FirstOrDefault();
                int order = group == null ? 2 : group == current ? 0 : 1;
                string context = (order == 0 ? "Current group" : order == 1 ? "In this scan" : "Saved group") +
                    " · " + (group != null && group.Kind == "Variant" ? Comparison.DifferenceLabel(group) : GroupLabel(choice.Key));
                string other = group == null ? choice.OtherFile : OtherName(group, choice.Path);
                if (!String.IsNullOrEmpty(other)) context += " · Matched with " + other;
                rows.Add(new SavedChoice { Key = choice.Key, Token = choice, Path = choice.Path, Order = order, Context = context });
            }
            return rows.OrderBy(r => r.Order).ThenBy(r => r.Path, Paths).ThenBy(r => r.Context, Paths).ToList();
        }

        // Release only the confirmed record. Other groups' choices for this file survive.
        internal bool Release(SavedChoice row, Func<bool> save)
        {
            Choice choice;
            if (row == null || !saved.TryGetValue(row.Key, out choice) || choice != row.Token)
                throw new InvalidOperationException("This choice changed. Review the saved choices again.");
            saved.Remove(row.Key);
            byPath = null;
            bool committed = false;
            try { committed = save(); }
            finally
            {
                if (!committed) saved[row.Key] = choice;
                byPath = null;
            }
            if (!committed) return false;
            // Drop temporary inherited choices before the controller captures
            // its old manual selection. Rebinding will restore any other pins.
            foreach (var entry in active.Where(p => p.Value == choice ||
                (!saved.ContainsKey(p.Value.Key) && Paths.Equals(p.Value.Path, choice.Path))).ToList())
                active.Remove(entry.Key);
            return true;
        }

        public void Select(MatchGroup group, VideoItem file)
        {
            Clear(group);
            var choice = new Choice { Key = GroupKey(group), Path = file.Path, Size = file.Size, Modified = file.ModifiedUtcTicks,
                Digest = file.Digest ?? file.ReviewDigest, Identity = FileIdentity(file), Version = file.MediaVersion,
                CheckedItem = file, MatchesItem = true, OtherFile = OtherName(group, file.Path) };
            automaticVariants.Remove(choice.Key);
            saved[choice.Key] = choice;
            active[group] = choice;
            byPath = null;
        }

        public void Clear(MatchGroup group)
        {
            // An explicit selection resolves prior, conflicting picks in this group, even
            // after a restart when deletion has removed the scene that created the conflict.
            string key = GroupKey(group);
            if (group.Kind == "Variant" || group.Kind == "Excerpts") automaticVariants.Add(key);
            foreach (var old in saved.Values.Where(c => c.ConflictingGroups.Contains(key)).ToList())
                if (group.Files.Any(old.Matches) && old.ConflictingGroups.Remove(key) &&
                    old.ConflictingGroups.Count == 0 && !active.ContainsValue(old)) saved.Remove(old.Key);
            Choice choice;
            if (active.TryGetValue(group, out choice)) saved.Remove(choice.Key);
            active.Remove(group);
            byPath = null;
        }

        public void ForgetRemoved(ISet<string> removed, List<MatchGroup> remainingGroups)
        {
            var live = new HashSet<MatchGroup>(remainingGroups);
            foreach (var key in saved.Where(p => removed.Contains(p.Value.Path)).Select(p => p.Key).ToList()) saved.Remove(key);
            foreach (var entry in active.ToList())
            {
                var choice = entry.Value;
                if (!live.Contains(entry.Key) || removed.Contains(choice.Path)) { active.Remove(entry.Key); continue; }
                string key = GroupKey(entry.Key);
                if (key == choice.Key) continue;
                saved.Remove(choice.Key);
                choice.Key = key;
                saved[key] = choice;
            }
            byPath = null;
        }

        private static string FileIdentity(VideoItem file)
        {
            var stamp = file.ReviewStamp ?? FileStamp.Capture(file.Path);
            return stamp == null ? null : stamp.Key;
        }
    }
}
