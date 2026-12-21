using System;
using System.Collections.Generic;
using System.Linq;

namespace FrameTwins
{
    // Saved on the original items, separately from native coverage and match ranges.
    // Each projection must still contain both original rows and any common witness.
    internal static class ReviewScenes
    {
        internal sealed class Link
        {
            public VideoItem Other, Witness;
            public bool Clip;
            public double First, Second, Seconds;
        }

        internal static void Record(VideoItem a, VideoItem b, VideoItem witness, bool clip,
            double x, double y, double length)
        {
            if (a.ReviewLinks == null) a.ReviewLinks = new List<Link>();
            a.ReviewLinks.Add(new Link { Other = b, Witness = witness, Clip = clip,
                First = x, Second = y, Seconds = length });
        }

        internal static bool Extends(VideoItem source, VideoItem clip, double shift)
        {
            return source.ReviewLinks != null && source.ReviewLinks.Any(link => link.Clip && link.Other == clip &&
                Math.Abs(link.First - link.Second - shift) <= .5);
        }

        private sealed class Joined : MatchGroup
        {
            internal readonly List<MatchGroup> Evidence = new List<MatchGroup>();
        }

        internal static bool IsJoined(MatchGroup group) { return group is Joined; }

        internal static IEnumerable<MatchGroup> Ranges(MatchGroup group)
        {
            var joined = group as Joined;
            return joined == null ? Enumerable.Empty<MatchGroup>() : joined.Evidence;
        }

        internal static MatchGroup Evidence(MatchGroup group, VideoItem item, VideoItem preferred)
        {
            return Ranges(group).Where(m => m.Files.Contains(item))
                .OrderByDescending(m => preferred != null && m.Files.Contains(preferred))
                .ThenByDescending(m => m.OverlapSeconds).FirstOrDefault();
        }

        internal static bool Conflict(IList<VideoItem> files, List<IgnoredPair> ignored)
        {
            if (ignored == null || ignored.Count == 0) return false;
            foreach (var pair in ignored)
            {
                var a = files.FirstOrDefault(v => StringComparer.OrdinalIgnoreCase.Equals(v.Path, pair.FirstPath));
                if (a == null) continue;
                var b = files.FirstOrDefault(v => StringComparer.OrdinalIgnoreCase.Equals(v.Path, pair.SecondPath));
                if (b != null && pair.Matches(a, b)) return true;
            }
            return false;
        }

        private static IEnumerable<MatchGroup> Direct(MatchGroup row)
        {
            var source = ExcerptGroups.Source(row);
            if (source != null)
                return row.Files.Where(f => f != source).SelectMany(f => ExcerptGroups.Ranges(row, source, f));
            if (row.Files.Count == 2 && row.MatchStarts != null)
                return ExcerptGroups.DisplayRanges(row, row.Files[0], row.Files[1]);
            return Enumerable.Empty<MatchGroup>();
        }

        // Do not form connected components. A bridge joins exactly two collections,
        // or a single triangle with an independently corroborated common interval.
        internal static List<MatchGroup> Fold(List<MatchGroup> groups,
            Dictionary<MatchGroup, List<MatchGroup>> covered, List<IgnoredPair> ignored)
        {
            var links = groups.SelectMany(g => g.Files).Distinct().Where(f => f.ReviewLinks != null)
                .SelectMany(f => f.ReviewLinks.Where(l => !l.Clip), (f, l) => new { A = f, Link = l })
                .OrderByDescending(x => x.Link.Seconds).ThenBy(x => x.A.Path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Link.Other.Path, StringComparer.OrdinalIgnoreCase).ToList();
            if (links.Count == 0) return groups;
            var byFile = groups.SelectMany(g => g.Files.Select(f => new { File = f, Row = g })).ToLookup(x => x.File, x => x.Row);
            var joined = new Dictionary<MatchGroup, Joined>();
            foreach (var entry in links)
            {
                var a = entry.A; var link = entry.Link; var b = link.Other; var w = link.Witness;
                var rows = new List<MatchGroup>();
                if (w == null)
                {
                    var left = byFile[a].Where(g => ExcerptGroups.Source(g) == a && g.Files.Count == 2).ToList();
                    var right = byFile[b].Where(g => ExcerptGroups.Source(g) == b && g.Files.Count == 2).ToList();
                    if (left.Count != 1 || right.Count != 1 || left[0].Files.Intersect(right[0].Files).Any()) continue;
                    rows.Add(left[0]); rows.Add(right[0]);
                }
                else
                {
                    var left = byFile[w].Where(g => g.Files.Contains(a)).ToList();
                    var right = byFile[w].Where(g => g.Files.Contains(b)).ToList();
                    if (left.Count != 1 || right.Count != 1 || left[0] == right[0]) continue;
                    rows.Add(left[0]); rows.Add(right[0]);
                    rows.AddRange(byFile[a].Where(g => g.Files.Count == 2 && g.Files.Contains(b)));
                }
                if (rows.Any(joined.ContainsKey)) continue;
                var files = rows.SelectMany(row => row.Files).Distinct().ToList();
                if (Conflict(files, ignored)) continue;
                var result = new Joined { Kind = "Variant", Files = files, HasIndirectVariantMembers = true };
                foreach (var row in rows)
                {
                    foreach (var range in Direct(row))
                        if (range.Files.Count == 2 && range.Files.All(row.Files.Contains) && range.MatchStarts != null)
                            result.Evidence.Add(range);
                }
                if (files.Any(f => !result.Evidence.Any(m => m.Files.Contains(f)))) continue;
                if (!result.Evidence.Any(m => m.Files.Contains(a) && m.Files.Contains(b) &&
                    Math.Abs(m.MatchStarts[a.Path] - m.MatchStarts[b.Path] - link.First + link.Second) <= .5))
                {
                    // This is a measured interval on the two peers. Never copy transition
                    // or full-coverage flags from the witness to this row.
                    result.Evidence.Add(new MatchGroup {
                        Kind = "Variant", Files = new List<VideoItem> { a, b },
                        OverlapSeconds = link.Seconds, PreviewOffset = link.Seconds / 2,
                        MatchStarts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) {
                            { a.Path, link.First }, { b.Path, link.Second } }
                    });
                }
                var children = new List<MatchGroup>();
                foreach (var row in rows)
                {
                    joined.Add(row, result);
                    if (covered == null) continue;
                    children.Add(row);
                    List<MatchGroup> previous;
                    if (covered.TryGetValue(row, out previous)) { children.AddRange(previous); covered.Remove(row); }
                }
                if (covered != null) covered[result] = children.Distinct().ToList();
            }
            if (joined.Count == 0) return groups;
            return groups.Select(g => joined.ContainsKey(g) ? joined[g] : g).Distinct().ToList();
        }
    }
}
