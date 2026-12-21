using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FrameTwins
{
    internal static class VariantGroups
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private const double Tolerance = .5;

        private static double Start(PartialPair p, VideoItem file) { return p.A == file ? p.StartA : p.StartB; }
        private static bool FullCopy(PartialPair p)
        {
            return !p.IsSceneVariant && p.Seconds >= Math.Max(p.A.Duration, p.B.Duration) - .75;
        }
        private static double Shift(PartialPair p, VideoItem member, VideoItem candidate, SceneGroups.Scene scene)
        {
            return Start(p, candidate) - Start(p, member) + scene.Offsets[member];
        }

        // A pair may have both a literal match (e.g. an opening shot) and a longer
        // performance match. Retain both offsets and choose evidence for this scene.
        private sealed class Links : Dictionary<VideoItem, List<PartialPair>>
        {
            public void AddMatch(VideoItem other, PartialPair pair)
            {
                List<PartialPair> matches;
                if (!TryGetValue(other, out matches)) Add(other, matches = new List<PartialPair>(2));
                matches.Add(pair);
            }
        }

        internal static List<MatchGroup> Build(IList<PartialPair> pairs,
            IDictionary<VideoItem, List<VideoItem>> copies, CancellationToken cancel, bool fullLength = false)
        {
            var result = BuildScenes(pairs, copies, cancel, fullLength);
            if (fullLength || !pairs.Any(p => p.Alignment != null)) return result;
            var retained = new HashSet<PartialPair>(pairs);
            foreach (var seed in pairs)
            {
                var alignment = seed.Alignment;
                if (alignment == null || !alignment.Seeds.All(p => retained.Contains(p) && VariantAlignment.Eligible(p)))
                    continue;
                // Verification can remove an edge, and files can change mid-scan.
                // Keep the original rows for ignored pairs and saved choices.
                if (alignment.Ranges.Any(p => !copies.ContainsKey(p.A) || !copies[p.A].Contains(p.A) ||
                    !copies.ContainsKey(p.B) || !copies[p.B].Contains(p.B))) continue;
                var joined = BuildScenes(alignment.Ranges, copies, cancel, false);
                if (joined.Count == 1) result.Add(joined[0]);
            }
            return result;
        }

        private static List<MatchGroup> BuildScenes(IList<PartialPair> pairs,
            IDictionary<VideoItem, List<VideoItem>> copies, CancellationToken cancel, bool fullLength)
        {
            var result = new List<MatchGroup>();
            if (!pairs.Any(p => p.IsSceneVariant)) return result;
            var graph = copies.Where(e => e.Value.Contains(e.Key)).ToDictionary(e => e.Key, e => new Links());
            var variants = new List<PartialPair>();
            foreach (var pair in pairs)
            {
                cancel.ThrowIfCancellationRequested();
                if (!graph.ContainsKey(pair.A) || !graph.ContainsKey(pair.B)) continue;
                graph[pair.A].AddMatch(pair.B, pair);
                graph[pair.B].AddMatch(pair.A, pair);
                if (pair.IsSceneVariant) variants.Add(pair);
            }

            var covered = new HashSet<PartialPair>();
            foreach (var seed in variants.OrderByDescending(p => p.Seconds)
                .ThenBy(p => p.A.Path, Paths).ThenBy(p => p.B.Path, Paths))
            {
                cancel.ThrowIfCancellationRequested();
                if (covered.Contains(seed)) continue;
                var scene = new SceneGroups.Scene(seed);
                // Literal copies of either anchor can inherit its scene relationship.
                // Other variants must independently line up with both anchors and
                // with every other added variant that lacks a literal link to an anchor.
                var anchors = new[] { seed.A, seed.B };
                var independent = new List<VideoItem>();
                var candidates = graph[seed.A].Keys.Union(graph[seed.B].Keys).Where(v => v != seed.A && v != seed.B)
                    .OrderByDescending(v => anchors.Any(a => graph[v].ContainsKey(a) && graph[v][a].Any(FullCopy)))
                    .ThenBy(v => v.Path, Paths);
                foreach (var candidate in candidates)
                {
                    cancel.ThrowIfCancellationRequested();
                    bool literal;
                    if (AddCandidate(scene, anchors, independent, candidate, graph[candidate], fullLength, out literal) && !literal)
                        independent.Add(candidate);
                }
                var group = scene.ToGroup(copies, null, "Variant");
                // Keep the second range local to the original two files. It must
                // never add a scene member or stand in for a native verification.
                if (group.Files.Count == 2 && seed.CompanionRange != null && !seed.ProtectTransitionSource)
                    group.CompanionRange = new SceneGroups.Scene(seed.CompanionRange).ToGroup(copies, null, "Variant");
                result.Add(group);
                foreach (var a in scene.Members)
                {
                    cancel.ThrowIfCancellationRequested();
                    foreach (var link in graph[a])
                    {
                        if (!scene.Offsets.ContainsKey(link.Key)) continue;
                        foreach (var p in link.Value)
                        {
                            if (!p.IsSceneVariant || a != p.A) continue;
                            double begin = p.StartA - scene.Offsets[p.A];
                            double other = p.StartB - scene.Offsets[p.B];
                            if (Math.Abs(begin - other) <= Tolerance && Math.Min(scene.End, begin + p.Seconds)
                                - Math.Max(scene.Begin, begin) >= Math.Min(3, scene.End - scene.Begin) - .04) covered.Add(p);
                        }
                    }
                }
            }
            return result;
        }

        private static bool AddCandidate(SceneGroups.Scene scene, VideoItem[] anchors, List<VideoItem> independent,
            VideoItem candidate, Links links, bool fullLength, out bool literal)
        {
            literal = false;
            var proposals = new List<KeyValuePair<double, Dictionary<VideoItem, PartialPair>>>();
            foreach (var anchor in anchors)
            {
                List<PartialPair> edges;
                if (!links.TryGetValue(anchor, out edges)) continue;
                foreach (var edge in edges)
                {
                    double start = Start(edge, anchor) - scene.Offsets[anchor];
                    double begin = Math.Max(scene.Begin, start), end = Math.Min(scene.End, start + edge.Seconds);
                    double shift = Shift(edge, anchor, candidate, scene);
                    var evidence = new Dictionary<VideoItem, PartialPair> { { anchor, edge } };
                    bool hasLiteral = FullCopy(edge);
                    if (hasLiteral && end - begin >= 3.96)
                        proposals.Add(new KeyValuePair<double, Dictionary<VideoItem, PartialPair>>(end - begin,
                            new Dictionary<VideoItem, PartialPair> { { anchor, edge } }));
                    foreach (var member in anchors.Concat(independent))
                    {
                        if (member == anchor) continue;
                        // A directly verified copy can stand in for its anchor.
                        if (hasLiteral && member != anchors[0] && member != anchors[1]) break;
                        List<PartialPair> possible;
                        PartialPair best = null;
                        double bestLength = 0, bestBegin = 0, bestEnd = 0;
                        if (links.TryGetValue(member, out possible))
                            foreach (var p in possible)
                            {
                                if (Math.Abs(Shift(p, member, candidate, scene) - shift) > Tolerance) continue;
                                double from = Start(p, member) - scene.Offsets[member];
                                double lo = Math.Max(begin, from), hi = Math.Min(end, from + p.Seconds);
                                if (hi - lo <= bestLength) continue;
                                best = p; bestLength = hi - lo; bestBegin = lo; bestEnd = hi;
                            }
                        if (best == null) continue;
                        evidence.Add(member, best);
                        begin = bestBegin; end = bestEnd;
                        if (FullCopy(best) && (member == anchors[0] || member == anchors[1])) hasLiteral = true;
                    }
                    if (!hasLiteral && evidence.Count < 2 + independent.Count) continue;
                    if (end - begin < 3.96) continue;
                    proposals.Add(new KeyValuePair<double, Dictionary<VideoItem, PartialPair>>(end - begin, evidence));
                }
            }
            foreach (var proposal in proposals.OrderByDescending(p => p.Key))
            {
                if (!scene.TryAdd(candidate, proposal.Value, false, fullLength)) continue;
                literal = anchors.Any(a => proposal.Value.ContainsKey(a) && FullCopy(proposal.Value[a]));
                return true;
            }
            return false;
        }

        // For review, put all the costumes in one row. Keep the underlying stronger
        // results available so ignoring a pair or deleting a file can reveal them again.
        internal static List<MatchGroup> Fold(List<MatchGroup> groups, Dictionary<MatchGroup, List<MatchGroup>> covered,
            Dictionary<MatchGroup, List<MatchGroup>> collapsed = null)
        {
            if (covered != null) covered.Clear();
            var variants = groups.Where(g => g.Kind == "Variant").OrderByDescending(g => g.Files.Count)
                .ThenByDescending(g => g.OverlapSeconds).ToList();
            if (variants.Count == 0) return groups;
            var strict = groups.Where(g => g.Kind != "Variant").ToList();
            var strictByFile = strict.SelectMany(g => g.Files.Select(f => new { File = f, Group = g })).ToLookup(e => e.File, e => e.Group);
            var sets = new Dictionary<MatchGroup, HashSet<VideoItem>>();
            var visible = new List<MatchGroup>();
            var byFile = new Dictionary<VideoItem, List<MatchGroup>>();
            foreach (var group in variants)
            {
                if (group.Files.Count < 2) continue;
                var stronger = strictByFile[group.Files[0]].FirstOrDefault(s => Covers(s, group, sets));
                if (stronger != null)
                {
                    Record(collapsed, stronger, group);
                    continue;
                }
                List<MatchGroup> possible;
                if (byFile.TryGetValue(group.Files[0], out possible))
                {
                    var parent = possible.FirstOrDefault(g => Covers(g, group, sets));
                    if (parent != null) { Record(covered, parent, group); continue; }
                }
                visible.Add(group);
                foreach (var file in group.Files)
                {
                    if (!byFile.TryGetValue(file, out possible)) byFile.Add(file, possible = new List<MatchGroup>());
                    possible.Add(group);
                }
            }
            foreach (var group in strict)
            {
                List<MatchGroup> possible;
                var parents = group.Files.Count > 0 && byFile.TryGetValue(group.Files[0], out possible)
                    ? possible.Where(g => Covers(g, group, sets)).ToList() : new List<MatchGroup>();
                if (parents.Count == 0) visible.Add(group);
                else foreach (var parent in parents) Record(covered, parent, group);
            }
            return visible;
        }

        private static void Record(Dictionary<MatchGroup, List<MatchGroup>> map, MatchGroup parent, MatchGroup child)
        {
            if (map == null) return;
            List<MatchGroup> children;
            if (!map.TryGetValue(parent, out children)) map.Add(parent, children = new List<MatchGroup>());
            children.Add(child);
        }

        private static bool Covers(MatchGroup parent, MatchGroup child, Dictionary<MatchGroup, HashSet<VideoItem>> sets)
        {
            if (parent.Files.Count < child.Files.Count) return false;
            HashSet<VideoItem> members;
            if (!sets.TryGetValue(parent, out members)) sets.Add(parent, members = new HashSet<VideoItem>(parent.Files));
            if (!child.Files.All(members.Contains)) return false;
            if (child.MatchStarts == null || parent.MatchStarts == null) return true;
            double lo = Double.PositiveInfinity, hi = Double.NegativeInfinity;
            foreach (var file in child.Files)
            {
                double difference = child.MatchStarts[file.Path] - parent.MatchStarts[file.Path];
                lo = Math.Min(lo, difference); hi = Math.Max(hi, difference);
            }
            if (hi - lo > Tolerance) return false;
            if (child.Kind == "Variant") return lo >= -Tolerance && hi + child.OverlapSeconds <= parent.OverlapSeconds + Tolerance;
            return Math.Min(parent.OverlapSeconds, lo + child.OverlapSeconds) - Math.Max(0, hi) >= Math.Min(3, child.OverlapSeconds) - .04;
        }
    }
}
