using System;
using System.Collections.Generic;
using System.Linq;

namespace FrameTwins
{
    // A new scan constructs new objects and may move groups up or down.
    // Restore the view from the actual members without creating a keeper pin.
    internal sealed class ReviewPosition
    {
        private readonly HashSet<string> paths;
        private readonly string kind, keeper;
        internal readonly string Anchor;
        internal readonly double Offset;

        internal ReviewPosition(MatchGroup group, int index, string anchor, double offset)
        {
            paths = new HashSet<string>(group.Files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            kind = group.Kind;
            keeper = group.Files[index].Path;
            Anchor = anchor;
            Offset = offset;
        }

        internal MatchGroup Find(IEnumerable<MatchGroup> groups)
        {
            return groups.Select(g => new { Group = g, Shared = g.Files.Count(f => paths.Contains(f.Path)) })
                .Where(m => m.Shared >= 2)
                .OrderByDescending(m => m.Shared == paths.Count && m.Group.Files.Count == paths.Count)
                .ThenByDescending(m => m.Shared)
                .ThenByDescending(m => m.Group.Kind == kind)
                .ThenByDescending(m => m.Group.Files.Any(f => StringComparer.OrdinalIgnoreCase.Equals(f.Path, keeper)))
                .ThenByDescending(m => m.Group.Files.Any(f => StringComparer.OrdinalIgnoreCase.Equals(f.Path, Anchor)))
                .Select(m => m.Group).FirstOrDefault();
        }
    }
}
