using System;
using System.Collections.Generic;

namespace FrameTwins
{
    // A navigation entry, never a MatchGroup. Grouping A/B and A/C here does
    // not create evidence for B/C or allow a file operation on their union.
    internal sealed class KeeperReview
    {
        internal readonly VideoItem Keeper;
        internal readonly List<MatchGroup> Groups = new List<MatchGroup>();
        private readonly HashSet<string> files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal int FileCount { get { return files.Count; } }

        private KeeperReview(VideoItem keeper) { Keeper = keeper; }

        internal static List<KeeperReview> Build(IList<MatchGroup> groups, Func<MatchGroup, VideoItem> keeper)
        {
            var pages = new List<KeeperReview>();
            var byPath = new Dictionary<string, KeeperReview>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups)
            {
                var file = keeper(group);
                KeeperReview page;
                if (!byPath.TryGetValue(file.Path, out page))
                {
                    page = new KeeperReview(file);
                    pages.Add(page);
                    byPath.Add(file.Path, page);
                }
                page.Groups.Add(group);
                foreach (var member in group.Files) page.files.Add(member.Path);
            }
            return pages;
        }

        // A file may occur in more than one match at different offsets. Give
        // each occurrence its own list item, preview, reason and action context.
        internal List<ComparisonEntry> Entries(Func<MatchGroup, VideoItem> keeper, Difference filter,
            string preferredLocation, KeeperPriority priority)
        {
            var result = new List<ComparisonEntry>();
            for (int i = 0; i < Groups.Count; ++i)
            {
                var group = Groups[i];
                var selected = keeper(group);
                bool videoOnly = Comparison.HasVideoRates(group);
                var reasons = Comparison.RankingReasons(group, selected, preferredLocation, priority);
                foreach (var item in Comparison.OtherFiles(group, filter, selected, videoOnly))
                    result.Add(new ComparisonEntry { Group = group, Number = i + 1, Keeper = selected,
                        File = item, VideoOnly = videoOnly, Reason = reasons[item] });
            }
            return result;
        }
    }

    internal sealed class ComparisonEntry
    {
        internal MatchGroup Group;
        internal int Number;
        internal VideoItem Keeper, File;
        internal bool VideoOnly;
        internal string Reason;
    }
}
