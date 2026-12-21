using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace FrameTwins
{
    internal sealed class IgnoredPair
    {
        public string Key { get; private set; }
        public string FirstPath { get { return first.Path; } }
        public string SecondPath { get { return second.Path; } }
        private readonly FileVersion first, second;

        private sealed class FileVersion
        {
            internal string Path, Identity, Digest, Version;
            internal long Size, Modified;

            internal FileVersion(VideoItem file)
            {
                Path = file.Path;
                Size = file.Size;
                Modified = file.ModifiedUtcTicks;
                Identity = file.ReviewStamp == null ? null : file.ReviewStamp.Key;
                Digest = file.Digest ?? file.ReviewDigest;
                Version = file.MediaVersion;
            }

            internal FileVersion(XElement node)
            {
                if (node == null || String.IsNullOrWhiteSpace((string)node.Attribute("path")))
                    throw new InvalidDataException("An ignored pair is missing a file path.");
                Path = (string)node.Attribute("path");
                Size = (long)node.Attribute("size");
                Modified = (long)node.Attribute("modified");
                Identity = (string)node.Attribute("id");
                Digest = (string)node.Attribute("hash");
                Version = (string)node.Attribute("mediaVersion");
            }

            internal bool Matches(VideoItem file)
            {
                string digest = file.Digest ?? file.ReviewDigest;
                return Size == file.Size && Modified == file.ModifiedUtcTicks &&
                    (Version == null || Version == file.MediaVersion) &&
                    String.Equals(Path, file.Path, StringComparison.OrdinalIgnoreCase) &&
                    (Identity == null || (file.ReviewStamp != null && Identity == file.ReviewStamp.Key)) &&
                    (String.IsNullOrEmpty(Digest) || String.IsNullOrEmpty(digest) ||
                        String.Equals(Digest, digest, StringComparison.OrdinalIgnoreCase));
            }

            internal XElement ToXml(string name)
            {
                return new XElement(name, new XAttribute("path", Path), new XAttribute("size", Size),
                    new XAttribute("modified", Modified), Identity == null ? null : new XAttribute("id", Identity),
                    String.IsNullOrEmpty(Digest) ? null : new XAttribute("hash", Digest),
                    Version == null ? null : new XAttribute("mediaVersion", Version));
            }
        }

        internal IgnoredPair(VideoItem firstFile, VideoItem secondFile)
        {
            Key = Guid.NewGuid().ToString("N");
            first = new FileVersion(firstFile);
            second = new FileVersion(secondFile);
        }

        internal IgnoredPair(XElement node)
        {
            Key = (string)node.Attribute("key");
            Guid id;
            if (!Guid.TryParseExact(Key, "N", out id)) throw new InvalidDataException("An ignored pair has an invalid identifier.");
            first = new FileVersion(node.Element("first"));
            second = new FileVersion(node.Element("second"));
            if (StringComparer.OrdinalIgnoreCase.Compare(FirstPath, SecondPath) >= 0)
                throw new InvalidDataException("An ignored pair contains invalid file paths.");
        }

        internal bool Matches(VideoItem a, VideoItem b) { return first.Matches(a) && second.Matches(b); }

        internal XElement ToXml()
        {
            return new XElement("pair", new XAttribute("key", Key), first.ToXml("first"), second.ToXml("second"));
        }
    }

    internal sealed class IgnoredPairs
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private readonly string path, mutexName;
        private List<IgnoredPair> entries = new List<IgnoredPair>();
        public string LoadError { get; private set; }
        public List<IgnoredPair> Entries { get { return entries.OrderBy(p => p.FirstPath, Paths).ThenBy(p => p.SecondPath, Paths).ToList(); } }

        public IgnoredPairs(string path)
        {
            if (String.IsNullOrEmpty(path)) return;
            this.path = Path.GetFullPath(path);
            using (var sha = SHA256.Create())
                mutexName = @"Local\FrameTwins.IgnoredPairs." + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(this.path.ToUpperInvariant()))).Replace("-", "");
            Reload();
        }

        public void Reload()
        {
            if (path == null) return;
            try { entries = Read(); LoadError = null; }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)) throw;
                LoadError = ex.Message;
            }
        }

        private List<IgnoredPair> Read()
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64000000 }))
                {
                    var root = XDocument.Load(reader).Root;
                    if (root == null || root.Name != "ignoredPairs" || (string)root.Attribute("version") != "1")
                        throw new InvalidDataException("The ignored-pairs file has an unrecognized format.");
                    var list = root.Elements("pair").Select(e => new IgnoredPair(e)).ToList();
                    if (list.Select(p => p.Key).Distinct().Count() != list.Count)
                        throw new InvalidDataException("Two saved ignored pairs have the same identifier.");
                    return list;
                }
            }
            catch (FileNotFoundException) { return new List<IgnoredPair>(); }
            catch (DirectoryNotFoundException) { return new List<IgnoredPair>(); }
            catch (Exception ex)
            {
                if (!(ex is XmlException || ex is FormatException || ex is OverflowException || ex is ArgumentException)) throw;
                throw new InvalidDataException("The ignored-pairs file could not be read. " + ex.Message, ex);
            }
        }

        public bool Ignore(VideoItem a, VideoItem b)
        {
            int order = Paths.Compare(a.Path, b.Path);
            if (order == 0) return false;
            VideoItem first = order < 0 ? a : b, second = order < 0 ? b : a;
            return Change(delegate(List<IgnoredPair> saved)
            {
                if (saved.Any(p => p.Matches(first, second))) return false;
                saved.Add(new IgnoredPair(first, second));
                return true;
            });
        }

        public bool Restore(string key)
        {
            return Change(saved => saved.RemoveAll(p => p.Key == key) != 0);
        }

        private bool Change(Func<List<IgnoredPair>, bool> change)
        {
            if (path == null) return change(entries);
            // Merge each edit against the latest file while other app instances wait.
            using (var mutex = new Mutex(false, mutexName))
            {
                try
                {
                    if (!mutex.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException("Another window is updating ignored pairs. Try again.");
                }
                catch (AbandonedMutexException) { }
                try
                {
                    var saved = Read();
                    bool changed = change(saved);
                    if (changed) Write(saved);
                    entries = saved;
                    LoadError = null;
                    return changed;
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private void Write(List<IgnoredPair> saved)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    new XDocument(new XElement("ignoredPairs", new XAttribute("version", 1), saved.Select(p => p.ToXml()))).Save(stream);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private sealed class ProjectedGroup : MatchGroup { internal MatchGroup Source; }

        internal static MatchGroup SourceOf(MatchGroup group)
        {
            group = ExcerptGroups.PrimaryRow(group);
            var projected = group as ProjectedGroup;
            return projected == null ? group : projected.Source;
        }

        public List<MatchGroup> Project(List<MatchGroup> groups)
        {
            return Project(groups, null);
        }

        public List<MatchGroup> Project(List<MatchGroup> groups, Dictionary<MatchGroup, List<MatchGroup>> coveredPartials)
        {
            return Project(groups, coveredPartials, null);
        }

        public List<MatchGroup> Project(List<MatchGroup> groups, Dictionary<MatchGroup, List<MatchGroup>> coveredPartials,
            Dictionary<MatchGroup, List<MatchGroup>> coveredByVariants)
        {
            return Project(groups, coveredPartials, coveredByVariants, null);
        }

        internal List<MatchGroup> Project(List<MatchGroup> groups, Dictionary<MatchGroup, List<MatchGroup>> coveredPartials,
            Dictionary<MatchGroup, List<MatchGroup>> coveredByVariants, VideoItem previousSource)
        {
            return Project(groups, coveredPartials, coveredByVariants, previousSource, null);
        }

        internal List<MatchGroup> Project(List<MatchGroup> groups, Dictionary<MatchGroup, List<MatchGroup>> coveredPartials,
            Dictionary<MatchGroup, List<MatchGroup>> coveredByVariants, VideoItem previousSource, string preferredLocation)
        {
            return Project(groups, coveredPartials, coveredByVariants, previousSource, preferredLocation, KeeperPriority.Default);
        }

        internal List<MatchGroup> Project(List<MatchGroup> groups, Dictionary<MatchGroup, List<MatchGroup>> coveredPartials,
            Dictionary<MatchGroup, List<MatchGroup>> coveredByVariants, VideoItem previousSource, string preferredLocation, KeeperPriority priority)
        {
            // Record the original evidence before ignore splits or review deletions
            // can turn a multi-video variant into an apparent two-file comparison.
            foreach (var group in groups)
                if (group.Kind == "Variant" && group.Files.Count > 2)
                    group.HasIndirectVariantMembers = true;
            if (coveredPartials != null) coveredPartials.Clear();
            if (entries.Count == 0) return FoldForReview(new List<MatchGroup>(groups), coveredPartials, coveredByVariants, previousSource, preferredLocation, priority);
            var byFirstPath = entries.ToLookup(p => p.FirstPath, Paths);
            var visible = new List<MatchGroup>();
            foreach (var group in groups)
            {
                Dictionary<string, VideoItem> members = null;
                var conflicts = new Dictionary<VideoItem, HashSet<VideoItem>>();
                foreach (var first in group.Files)
                {
                    foreach (var pair in byFirstPath[first.Path])
                    {
                        if (members == null) members = group.Files.ToDictionary(f => f.Path, Paths);
                        VideoItem second;
                        if (!members.TryGetValue(pair.SecondPath, out second) || !pair.Matches(first, second)) continue;
                        AddConflict(conflicts, first, second);
                        AddConflict(conflicts, second, first);
                    }
                }
                if (conflicts.Count == 0) { visible.Add(group); continue; }
                foreach (var files in CompatibleSets(group.Files, conflicts))
                {
                    if (files.Count < 2) continue;
                    var projected = new ProjectedGroup { Source = group, Files = files, Kind = group.Kind,
                        OverlapSeconds = group.OverlapSeconds, PreviewOffset = group.PreviewOffset,
                        TransitionNotes = group.TransitionNotes, RequiresFootageReview = group.RequiresFootageReview,
                        ProtectTransitionSource = group.ProtectTransitionSource, TransitionClips = group.TransitionClips };
                    if (group.Kind == "Visual" && !String.IsNullOrEmpty(files[0].Digest) && files.All(f => f.Digest == files[0].Digest))
                        projected.Kind = "Exact";
                    if (group.MatchStarts != null)
                        projected.MatchStarts = files.Where(f => group.MatchStarts.ContainsKey(f.Path))
                            .ToDictionary(f => f.Path, f => group.MatchStarts[f.Path], Paths);
                    visible.Add(projected);
                }
            }
            return FoldForReview(visible, coveredPartials, coveredByVariants, previousSource, preferredLocation, priority);
        }

        private List<MatchGroup> FoldForReview(List<MatchGroup> visible, Dictionary<MatchGroup, List<MatchGroup>> coveredPartials,
            Dictionary<MatchGroup, List<MatchGroup>> coveredByVariants, VideoItem previousSource, string preferredLocation, KeeperPriority priority)
        {
            var direct = RemoveCoveredPartials(visible, coveredPartials);
            visible = VariantGroups.Fold(direct, coveredByVariants, coveredPartials);
            visible = ExcerptGroups.Fold(visible, coveredByVariants, previousSource, preferredLocation, priority, direct, entries);
            visible = ExcerptGroups.CombinePairs(visible, coveredPartials, coveredByVariants);
            return ReviewScenes.Fold(visible, coveredByVariants, entries);
        }

        private static List<MatchGroup> RemoveCoveredPartials(List<MatchGroup> visible, Dictionary<MatchGroup, List<MatchGroup>> coveredPartials)
        {
            // Ignoring a pair or removing a clip can leave just full-length versions
            // in a scene group. Every member must be together in one visible full group.
            var byFirstMember = visible.Where(g => g.Kind == "Partial" && g.Files.Count > 0)
                .ToLookup(g => g.Files[0]);
            if (byFirstMember.Count == 0) return visible;
            var redundant = new HashSet<MatchGroup>();
            foreach (var full in visible.Where(g => g.Kind == "Exact" || g.Kind == "Visual"))
            {
                HashSet<VideoItem> members = null;
                List<MatchGroup> covered = null;
                foreach (var file in full.Files)
                    foreach (var candidate in byFirstMember[file])
                    {
                        if (candidate.Files.Count > full.Files.Count || redundant.Contains(candidate)) continue;
                        if (members == null) members = new HashSet<VideoItem>(full.Files);
                        if (!candidate.Files.All(members.Contains)) continue;
                        redundant.Add(candidate);
                        if (coveredPartials == null) continue;
                        if (covered == null) coveredPartials[full] = covered = new List<MatchGroup>();
                        covered.Add(candidate);
                    }
            }
            visible.RemoveAll(redundant.Contains);
            return visible;
        }

        private static void AddConflict(Dictionary<VideoItem, HashSet<VideoItem>> graph, VideoItem a, VideoItem b)
        {
            HashSet<VideoItem> neighbors;
            if (!graph.TryGetValue(a, out neighbors)) graph[a] = neighbors = new HashSet<VideoItem>();
            neighbors.Add(b);
        }

        private static IEnumerable<List<VideoItem>> CompatibleSets(List<VideoItem> files, Dictionary<VideoItem, HashSet<VideoItem>> conflicts)
        {
            // Color only the files involved in an ignore. Each bucket is internally compatible.
            var common = files.Where(f => !conflicts.ContainsKey(f)).ToList();
            var buckets = new List<List<VideoItem>>();
            var color = new Dictionary<VideoItem, int>();
            foreach (var file in conflicts.Keys.OrderBy(f => f.Path, Paths))
            {
                var excluded = new HashSet<int>(conflicts[file].Where(color.ContainsKey).Select(f => color[f]));
                int index = 0;
                while (excluded.Contains(index)) index++;
                if (index == buckets.Count) buckets.Add(new List<VideoItem>());
                buckets[index].Add(file);
                color.Add(file, index);
            }
            foreach (var bucket in buckets) yield return bucket.Concat(common).ToList();

            // Also cover matches between buckets. Files that exclude the same neighbors
            // can share one group. This avoids enumerating all maximal cliques.
            for (int i = 0; i < buckets.Count; i++)
                for (int j = i + 1; j < buckets.Count; j++)
                {
                    var right = buckets[j];
                    var rows = buckets[i].GroupBy(f => String.Join("\n", right.Where(conflicts[f].Contains).Select(r => r.Path)), Paths);
                    foreach (var same in rows)
                    {
                        var exclude = conflicts[same.First()];
                        var other = right.Where(r => !exclude.Contains(r)).ToList();
                        if (other.Count > 0) yield return same.Concat(other).ToList();
                    }
                }
        }
    }
}
