using System;
using System.Collections.Generic;
using System.Linq;

namespace FrameTwins
{
    // Each clip has its own alignment against the source. Sibling clips may be disjoint.
    internal static partial class ExcerptGroups
    {
        private sealed class Collection : MatchGroup
        {
            internal VideoItem SourceFile;
            internal readonly Dictionary<VideoItem, List<MatchGroup>> Clips = new Dictionary<VideoItem, List<MatchGroup>>();
        }

        internal static VideoItem Source(MatchGroup group)
        {
            var collection = group as Collection;
            return collection == null ? null : collection.SourceFile;
        }

        internal static MatchGroup Evidence(MatchGroup group, VideoItem a, VideoItem b)
        {
            return Ranges(group, a, b).FirstOrDefault();
        }

        internal static IEnumerable<MatchGroup> Ranges(MatchGroup group, VideoItem a, VideoItem b)
        {
            var collection = group as Collection;
            List<MatchGroup> ranges;
            if (collection != null && a != null && b != null && a != b &&
                (a == collection.SourceFile || b == collection.SourceFile) &&
                collection.Clips.TryGetValue(a == collection.SourceFile ? b : a, out ranges)) return ranges;
            return Enumerable.Empty<MatchGroup>();
        }

        // Help the reviewer identify unique footage without changing their selection.
        internal static string CoverageNote(MatchGroup group, VideoItem keeper, VideoItem target)
        {
            if (group == null || keeper == null || target == null || keeper == target)
                return "Choose a different file to keep.";
            bool exact = !String.IsNullOrEmpty(keeper.Digest) &&
                String.Equals(keeper.Digest, target.Digest, StringComparison.OrdinalIgnoreCase);
            if (group.Kind == "Exact")
                return exact ? null : "The two files do not have a matching verified hash.";
            if (keeper.ExternalMediaDependencies || target.ExternalMediaDependencies)
                return "One of these videos depends on other files.";
            if (group.Kind == "Excerpts")
            {
                if (keeper != Source(group))
                {
                    if (Source(group).RepeatCount > 1 && keeper.RankingDuration + 1 >= Source(group).RankingDuration)
                        return target == Source(group) ? null : "This clip may cover a different part of the source.";
                    return target == Source(group) ? "The source contains footage beyond the selected clip."
                        : "This clip may cover a different part of the source.";
                }
                var ranges = Ranges(group, keeper, target);
                // A conflicting verification can be attached to an ordinary
                // scene that joined this collection. Check that evidence too.
                var conflicts = ranges.Concat(ranges.SelectMany(m => RecordedPairs(m, target, keeper)))
                    .Concat(ranges.SelectMany(m => RecordedPairs(m, keeper, target)))
                    .Where(m => m.RequiresFootageReview).Distinct().ToList();
                if (ranges.Any(m => (keeper.Covers(target) || ProvesDirection(m, keeper, target)) &&
                    ContainsClip(m, target) && !conflicts.Any(blocked => ConflictsAt(blocked, m, keeper, target)))) return null;
                return conflicts.Count != 0 ? "The excerpt has an unverified difference." :
                    "The source has not been verified to contain the entire excerpt.";
            }
            if (exact) return null;
            if (ReviewScenes.IsJoined(group))
            {
                var match = ReviewScenes.Evidence(group, target, keeper);
                if (match == null || !match.Files.Contains(keeper))
                    return "This clip matches another member of the group. Check for footage missing from your selection.";
                return CoverageNote(match, keeper, target);
            }
            var body = group.MatchedBody;
            if (body != null) return body.Difference(group, keeper, target);
            if (HasSourceDuration(target, keeper)) return "This video is longer than the selected copy.";
            var direct = RecordedPairs(group, target, keeper);
            var reverse = RecordedPairs(group, keeper, target);
            if (direct.Any(m => m.RequiresFootageReview) || reverse.Any(m => m.RequiresFootageReview))
                return "The comparison contains an unverified difference.";
            if (reverse.Any(m => m.ProtectTransitionSource))
                return "Coverage was verified in the opposite direction only.";
            if (keeper.Covers(target) || direct.Any(m => ProvesDirection(m, keeper, target) && ContainsClip(m, target)))
                return null;
            if (group.Kind == "Variant" || group.Kind == "Partial")
                return UnverifiedTimes(group, target, keeper);
            return "The selected copy has not been verified to contain the entire video.";
        }

        // Complement the union, so a second matched section is never marked
        // as missing. These are places to check, not claims of unique footage.
        private static string UnverifiedTimes(MatchGroup group, VideoItem file, VideoItem keeper)
        {
            double end = 0;
            var gaps = new List<string>();
            foreach (var range in DisplayRanges(group, file, keeper))
            {
                double start;
                if (range.MatchStarts == null || !range.MatchStarts.TryGetValue(file.Path, out start)) continue;
                if (start - end >= .25) gaps.Add(Comparison.Clock(end) + " – " + Comparison.Clock(start));
                end = Math.Max(end, start + range.OverlapSeconds);
            }
            if (file.Duration - end >= .25) gaps.Add(Comparison.Clock(end) + " – " + Comparison.Clock(file.Duration));
            if (gaps.Count != 0) return "Unverified in this file · " + String.Join("  ·  ", gaps);
            return "Check for changes within the matched section before deleting.";
        }

        private static bool ConflictsAt(MatchGroup blocked, MatchGroup placement, VideoItem source, VideoItem clip)
        {
            double startSource, startClip;
            if (blocked.MatchStarts == null || !blocked.MatchStarts.TryGetValue(source.Path, out startSource) ||
                !blocked.MatchStarts.TryGetValue(clip.Path, out startClip)) return true;
            return Math.Abs((startSource - startClip) -
                (placement.MatchStarts[source.Path] - placement.MatchStarts[clip.Path])) <= .5;
        }

        private static bool ProvesDirection(MatchGroup evidence, VideoItem keeper, VideoItem target)
        {
            return evidence.ProtectTransitionSource && evidence.TransitionClips != null &&
                evidence.TransitionClips.Contains(target) && !evidence.TransitionClips.Contains(keeper) &&
                evidence.Files.Contains(keeper) && evidence.Files.Contains(target) &&
                evidence.MatchStarts != null && evidence.MatchStarts.ContainsKey(keeper.Path);
        }

        private static bool ContainsClip(MatchGroup evidence, VideoItem target)
        {
            double start;
            if (target.Duration <= 0 || evidence.RequiresFootageReview || evidence.MatchStarts == null ||
                !evidence.MatchStarts.TryGetValue(target.Path, out start)) return false;
            double uncovered = start + Math.Max(0, target.Duration - start - evidence.OverlapSeconds);
            return start >= 0 && uncovered <= EdgeTolerance(target) + .000001;
        }

        internal static double EdgeTolerance(VideoItem clip) { return Math.Min(.75, clip.Duration * .05); }

        private static bool SameSource(VideoItem source, VideoItem file)
        {
            return file == source || (!String.IsNullOrEmpty(source.Digest) && source.Digest == file.Digest &&
                Math.Abs(file.Duration - source.Duration) <= .25);
        }

        internal static bool HasSourceDuration(VideoItem source, VideoItem clip)
        {
            return clip.Duration > 0 && source.Duration >= clip.Duration * 1.2 && source.Duration >= clip.Duration + 2;
        }

        // The scanner records whose presentation clock it checked, including equal-length
        // encodes. Restrict each annotation to this visible comparison after ignores.
        private static IEnumerable<MatchGroup> RecordedPairs(MatchGroup group, VideoItem clip, VideoItem source)
        {
            var combined = group as CombinedPair;
            if (combined != null)
            {
                foreach (var row in combined.Rows)
                    foreach (var evidence in RecordedPairs(row, clip, source)) yield return evidence;
                yield break;
            }
            var original = IgnoredPairs.SourceOf(group);
            IEnumerable<MatchGroup> pairs = original.TransitionPairs;
            if (original.PreviousPartialGroups != null)
                pairs = pairs == null ? original.PreviousPartialGroups : pairs.Concat(original.PreviousPartialGroups);
            if (group.HasReviewDetails)
                pairs = pairs == null ? Enumerable.Repeat(group, 1) : pairs.Concat(Enumerable.Repeat(group, 1));
            if (pairs == null) yield break;
            foreach (var pair in pairs)
            {
                var clocks = pair.TransitionClips;
                if (clocks == null || !clocks.Contains(clip) || !pair.Files.Contains(clip)) continue;
                if (source != null ? pair.Files.Contains(source) && !clocks.Contains(source) :
                    pair.Files.Any(f => !clocks.Contains(f) && group.Files.Contains(f))) yield return pair;
            }
        }

        internal static string ReviewNotes(MatchGroup group, VideoItem clip, VideoItem source)
        {
            var lines = RecordedPairs(group, clip, source).Select(p =>
            {
                string notes = p.ReviewDetails;
                if (!p.ProtectTransitionSource) return notes;
                var keepers = source == null ? p.Files.Where(f => !p.TransitionClips.Contains(f) && group.Files.Contains(f)) :
                    Enumerable.Repeat(source, 1);
                string names = String.Join(" or ", keepers.Select(f => System.IO.Path.GetFileName(f.Path)).Distinct());
                return (String.IsNullOrEmpty(notes) ? "" : notes + "\n") + "Coverage verified only when " + names + " is kept.";
            });
            return String.Join("\n", lines.Distinct());
        }

        internal static bool HasReviewNotes(MatchGroup group)
        {
            var collection = group as Collection;
            if (collection != null) return collection.Clips.Values.Any(ranges => ranges.Any(HasReviewNotes));
            var combined = group as CombinedPair;
            if (combined != null) return combined.Rows.Any(HasReviewNotes);
            var original = IgnoredPairs.SourceOf(group);
            return (group.HasReviewDetails || original.TransitionPairs != null ||
                (original.PreviousPartialGroups != null && original.PreviousPartialGroups.Any(p => p.HasReviewDetails))) &&
                group.Files.Any(f => RecordedPairs(group, f, null).Any());
        }

        private static VideoItem FindSource(MatchGroup group)
        {
            if (group.MatchStarts == null || group.Files.Count < 2 || !(group.OverlapSeconds > 0) ||
                IgnoredPairs.SourceOf(group).HasIndirectVariantMembers) return null;
            var source = group.Files[0];
            foreach (var file in group.Files)
                if (SameSource(source, file) ? StringComparer.OrdinalIgnoreCase.Compare(file.Path, source.Path) < 0 :
                    file.Duration > source.Duration) source = file;
            double matched = group.OverlapSeconds;
            if (group.CompanionRange != null) matched += group.CompanionRange.OverlapSeconds;
            foreach (var file in group.Files)
            {
                if (!group.MatchStarts.ContainsKey(file.Path)) return null;
                if (SameSource(source, file)) continue;
                // Two edits of comparable length, or a brief shared shot within two
                // otherwise different films, remain ordinary scene comparisons.
                if (!HasSourceDuration(source, file) || (matched < file.Duration * .5 &&
                    !ReviewScenes.Extends(source, file, group.MatchStarts[source.Path] - group.MatchStarts[file.Path]))) return null;
            }
            return source;
        }

        internal static List<MatchGroup> Fold(List<MatchGroup> groups, Dictionary<MatchGroup, List<MatchGroup>> covered,
            VideoItem previousSource, string preferredLocation, KeeperPriority priority, List<MatchGroup> beforeVariants,
            List<IgnoredPair> ignored = null)
        {
            var bySource = new Dictionary<VideoItem, List<MatchGroup>>();
            ILookup<VideoItem, MatchGroup> full = null;
            // A variant can cover just three seconds of a much longer, independently
            // verified match. Retain the original direct range after variant folding.
            var visible = new HashSet<MatchGroup>(groups);
            var hidden = beforeVariants.Where(g => !visible.Contains(g)).SelectMany(DirectGroups).Where(VerifiedExcerpt);
            var attached = beforeVariants.SelectMany(AttachedExcerpts);
            foreach (var group in groups.SelectMany(DirectGroups).Concat(hidden).Concat(attached).Distinct())
            {
                var source = FindSource(group);
                if (source == null) continue;
                var replicas = group.Files.Where(f => f != source && SameSource(source, f)).ToList();
                if (replicas.Count > 0)
                {
                    // The independent full-video group continues to show the other
                    // source copies. Keep this scene intact if that group is absent.
                    if (full == null) full = groups.Where(g => g.Kind == "Exact" || g.Kind == "Visual")
                        .SelectMany(g => g.Files.Select(f => new { File = f, Group = g })).ToLookup(e => e.File, e => e.Group);
                    if (!full[source].Any(g => replicas.All(g.Files.Contains))) continue;
                    replicas.Add(source);
                    var copies = new MatchGroup { Files = replicas };
                    Comparison.RankForReview(copies, preferredLocation, priority);
                    source = copies.Files[0];
                }
                List<MatchGroup> matches;
                if (!bySource.TryGetValue(source, out matches)) bySource.Add(source, matches = new List<MatchGroup>());
                matches.Add(group);
            }

            var collections = new List<Collection>();
            foreach (var entry in bySource.OrderByDescending(e => e.Key.Duration).ThenBy(e => e.Key.Path, StringComparer.OrdinalIgnoreCase))
            {
                var source = entry.Key;
                var group = new Collection { Kind = "Excerpts", SourceFile = source };
                // Put the strongest alignment first for thumbnail and coverage checks.
                foreach (var match in entry.Value.OrderByDescending(m => m.OverlapSeconds).ThenBy(m => m.Kind == "Variant"))
                    foreach (var file in match.Files)
                    {
                        if (SameSource(source, file)) continue;
                        List<MatchGroup> ranges;
                        if (!group.Clips.TryGetValue(file, out ranges)) group.Clips.Add(file, ranges = new List<MatchGroup>());
                        if (!ranges.Any(m => CoversRange(m, match, source, file))) ranges.Add(match);
                        var extra = match.CompanionRange;
                        if (extra != null && !ranges.Any(m => CoversRange(m, extra, source, file))) ranges.Add(extra);
                    }
                if (group.Clips.Count == 0) continue;
                if (entry.Value.Count == 1 || group.Clips.Count == 1)
                {
                    if (group.Clips.Count != 1) continue;
                    var clip = group.Clips.First();
                    if (source != previousSource && !clip.Value.Any(m => m.HasReviewDetails || ContainsClip(m, clip.Key))) continue;
                }
                group.Files = new[] { source }.Concat(group.Clips.Keys.OrderBy(f => group.Clips[f][0].MatchStarts[source.Path])
                    .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)).ToList();
                // Ignore rules can also separate two sibling clips from distinct input rows.
                if (ReviewScenes.Conflict(group.Files, ignored)) continue;
                if (source.RepeatCount > 1) Comparison.RankForReview(group, preferredLocation, priority);
                collections.Add(group);
            }
            if (collections.Count == 0) return groups;
            var byFile = collections.SelectMany(g => g.Files.Select(f => new { File = f, Group = g })).ToLookup(e => e.File, e => e.Group);
            var displayed = new HashSet<Collection>();
            var output = new List<MatchGroup>();
            foreach (var original in groups)
            {
                // Look up a non-source member so identical long copies can keep their
                // independent full-file group while their scene rows are combined.
                var first = original.Files.OrderBy(f => f.Duration).FirstOrDefault();
                var collection = first == null ? null : byFile[first].FirstOrDefault(g => Represents(g, original));
                if (collection == null) { output.Add(original); continue; }
                if (displayed.Add(collection))
                {
                    output.Add(collection);
                    if (covered != null) covered.Add(collection, new List<MatchGroup>());
                }
                if (covered != null) covered[collection].Add(original);
            }
            // Every direct row can be hidden under a separate multi-file scene.
            // Keep those scenes intact and still expose their verified excerpts.
            foreach (var collection in collections)
            {
                if (displayed.Contains(collection)) continue;
                var direct = collection.Clips.Values.SelectMany(r => r).Where(VerifiedExcerpt).Distinct().ToList();
                if (direct.Count == 0) continue;
                output.Add(collection);
                if (covered != null) covered.Add(collection, direct);
            }
            return output;
        }

        private static bool VerifiedExcerpt(MatchGroup pair)
        {
            var source = FindSource(pair);
            return source != null && pair.Files.Any(f => !SameSource(source, f) &&
                ProvesDirection(pair, source, f) && ContainsClip(pair, f));
        }

        private static IEnumerable<MatchGroup> AttachedExcerpts(MatchGroup visible)
        {
            var pairs = IgnoredPairs.SourceOf(visible).TransitionPairs;
            if (pairs == null) yield break;
            foreach (var pair in RestrictPairs(visible, pairs))
                if (VerifiedExcerpt(pair)) yield return pair;
        }

        // A common scene group uses the intersection shared by all its members.
        // Retain the full pairwise ranges, restricted to the visible ignore projection.
        private static IEnumerable<MatchGroup> DirectGroups(MatchGroup visible)
        {
            var original = IgnoredPairs.SourceOf(visible);
            if (original.PreviousPartialGroups == null || !original.PreviousPartialGroups.Any(p => p.MatchStarts != null))
                return Enumerable.Repeat(visible, 1);
            return RestrictPairs(visible, original.PreviousPartialGroups);
        }

        private static IEnumerable<MatchGroup> RestrictPairs(MatchGroup visible, List<MatchGroup> pairs)
        {
            var allowed = new HashSet<VideoItem>(visible.Files);
            foreach (var pair in pairs)
            {
                if (pair.MatchStarts == null) continue;
                if (pair.Files.All(allowed.Contains)) { yield return pair; continue; }
                var members = pair.Files.Where(allowed.Contains).ToList();
                if (members.Count >= 2)
                    yield return new MatchGroup { Kind = pair.Kind, Files = members, MatchStarts = pair.MatchStarts,
                        OverlapSeconds = pair.OverlapSeconds, PreviewOffset = pair.PreviewOffset,
                        TransitionNotes = pair.TransitionNotes, RequiresFootageReview = pair.RequiresFootageReview,
                        ProtectTransitionSource = pair.ProtectTransitionSource, TransitionClips = pair.TransitionClips };
            }
        }

        // For a row shared by several clips, all its alignments must refer to the
        // same moment in the source. A separate scene outside it remains visible.
        private static bool Represents(Collection collection, MatchGroup row)
        {
            var source = collection.SourceFile;
            var clip = row.Files.FirstOrDefault(f => !SameSource(source, f));
            if (clip == null || row.Files.Any(f => !SameSource(source, f) && !collection.Clips.ContainsKey(f))) return false;
            bool whole = row.MatchStarts == null;
            double length = whole ? clip.Duration : row.OverlapSeconds;
            double clipStart = whole ? 0 : row.MatchStarts[clip.Path];
            foreach (var first in collection.Clips[clip])
            {
                double at = first.MatchStarts[source.Path] + clipStart - first.MatchStarts[clip.Path];
                bool aligns = true;
                foreach (var file in row.Files)
                {
                    double start = whole ? 0 : row.MatchStarts[file.Path];
                    if (SameSource(source, file)) aligns = !whole && Math.Abs(start - at) <= .5;
                    else aligns = collection.Clips[file].Any(m =>
                        Math.Abs(m.MatchStarts[source.Path] + start - m.MatchStarts[file.Path] - at) <= .5 &&
                        start >= m.MatchStarts[file.Path] - .5 &&
                        start + length <= m.MatchStarts[file.Path] + m.OverlapSeconds + .5 &&
                        (!whole || ContainsClip(m, file)));
                    if (!aligns) break;
                }
                if (aligns) return true;
            }
            return false;
        }

        private static bool CoversRange(MatchGroup longer, MatchGroup other, VideoItem source, VideoItem clip)
        {
            if (other.HasReviewDetails && (longer.TransitionNotes != other.TransitionNotes ||
                longer.RequiresFootageReview != other.RequiresFootageReview || longer.ProtectTransitionSource != other.ProtectTransitionSource)) return false;
            double shift = other.MatchStarts[source.Path] - longer.MatchStarts[source.Path];
            return Math.Abs(shift - (other.MatchStarts[clip.Path] - longer.MatchStarts[clip.Path])) <= .25 &&
                shift >= -.25 && shift + other.OverlapSeconds <= longer.OverlapSeconds + .25;
        }
    }
}
