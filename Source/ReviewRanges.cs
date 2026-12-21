using System;
using System.Collections.Generic;
using System.Linq;

namespace FrameTwins
{
    internal static partial class ExcerptGroups
    {
        // Review projections are rebuilt after every ignore, restore and removal.
        // Never overwrite the scanner's original members, offsets or evidence.
        private sealed class CombinedPair : MatchGroup
        {
            internal List<MatchGroup> Rows;
        }

        internal static MatchGroup PrimaryRow(MatchGroup group)
        {
            var combined = group as CombinedPair;
            return combined == null ? group : combined.Rows[0];
        }

        internal static IEnumerable<MatchGroup> DisplayRanges(MatchGroup group, VideoItem a, VideoItem b)
        {
            if (group == null) return Enumerable.Empty<MatchGroup>();
            if (Source(group) != null) return Ranges(group, a, b);
            var combined = group as CombinedPair;
            if (combined == null && group.CompanionRange == null) return group.MatchStarts == null ?
                Enumerable.Empty<MatchGroup>() : Enumerable.Repeat(group, 1);
            var clock = a ?? group.Files[0];
            var rows = combined == null ? Enumerable.Repeat(group, 1) : combined.Rows;
            return rows.SelectMany(m => m.CompanionRange == null ? new[] { m } : new[] { m, m.CompanionRange })
                .OrderBy(m => m.MatchStarts[clock.Path]).ThenByDescending(m => m.OverlapSeconds);
        }

        private static Tuple<VideoItem, VideoItem> PairKey(VideoItem a, VideoItem b)
        {
            return StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path) < 0 ? Tuple.Create(a, b) : Tuple.Create(b, a);
        }

        // Combine only the exact same two files. A third file in a separate
        // scene must never acquire a match with a sibling by transitivity.
        internal static List<MatchGroup> CombinePairs(List<MatchGroup> groups,
            Dictionary<MatchGroup, List<MatchGroup>> collapsed, Dictionary<MatchGroup, List<MatchGroup>> covered)
        {
            var pairs = groups.Where(g => g.Files.Count == 2 && g.MatchStarts != null &&
                (g.Kind == "Partial" || g.Kind == "Variant")).ToLookup(g => PairKey(g.Files[0], g.Files[1]));
            if (pairs.Count == 0) return groups;
            var removed = new HashSet<MatchGroup>();
            var replacements = new Dictionary<MatchGroup, MatchGroup>();
            foreach (var collection in groups.OfType<Collection>())
            {
                var source = collection.SourceFile;
                foreach (var entry in collection.Clips)
                {
                    var clip = entry.Key;
                    foreach (var row in pairs[PairKey(source, clip)])
                    {
                        // The collection already has direct evidence for this pair.
                        // Keep the other intervals as individual matches, never as
                        // a single continuous span that could imply extra coverage.
                        if (!entry.Value.Contains(row)) entry.Value.Add(row);
                        removed.Add(row);
                        if (covered != null)
                        {
                            List<MatchGroup> children;
                            if (!covered.TryGetValue(collection, out children)) covered.Add(collection, children = new List<MatchGroup>());
                            children.Add(row);
                        }
                    }
                }
            }
            foreach (var set in pairs)
            {
                var rows = set.Where(g => !removed.Contains(g)).ToList();
                if (rows.Count < 2) continue;
                var first = rows[0];
                var merged = new CombinedPair {
                    Kind = first.Kind, Files = new List<VideoItem>(first.Files), Rows = rows,
                    MatchStarts = new Dictionary<string, double>(first.MatchStarts, StringComparer.OrdinalIgnoreCase),
                    OverlapSeconds = first.OverlapSeconds, PreviewOffset = first.PreviewOffset
                };
                replacements.Add(first, merged);
                foreach (var other in rows.Skip(1)) removed.Add(other);
                // The first selection keeps its original identity. Retain earlier
                // preferences for every other row through the regular migration.
                TransferRows(collapsed, rows, merged);
                TransferRows(covered, rows, merged);
                if (collapsed != null)
                {
                    List<MatchGroup> children;
                    if (!collapsed.TryGetValue(merged, out children)) collapsed.Add(merged, children = new List<MatchGroup>());
                    children.AddRange(rows.Skip(1));
                }
            }
            if (removed.Count == 0) return groups;
            var result = new List<MatchGroup>(groups.Count - removed.Count);
            foreach (var row in groups)
            {
                MatchGroup replacement;
                if (!removed.Contains(row)) result.Add(replacements.TryGetValue(row, out replacement) ? replacement : row);
            }
            return result;
        }

        private static void TransferRows(Dictionary<MatchGroup, List<MatchGroup>> map,
            List<MatchGroup> rows, MatchGroup merged)
        {
            if (map == null) return;
            foreach (var row in rows)
            {
                List<MatchGroup> prior, children;
                if (!map.TryGetValue(row, out prior)) continue;
                map.Remove(row);
                if (!map.TryGetValue(merged, out children)) map.Add(merged, children = new List<MatchGroup>());
                children.AddRange(prior);
            }
        }
    }
}
