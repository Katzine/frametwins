using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FrameTwins
{
    internal enum Difference { All, Quality, Resolution, Size, Duration, Bitrate, Codec }

    internal static class Comparison
    {
        internal static bool HasVideoRates(MatchGroup group)
        {
            return group.Files.All(f => f.VideoBitRate > 0);
        }

        internal static string DifferenceLabel(MatchGroup group)
        {
            var body = group.MatchedBody;
            if (body != null) return body.TrailingSeconds(group) > .5 ? "Different intros and endings" : "Different intros";
            var files = group.Files;
            bool video = HasVideoRates(group);
            bool time = Differs(files, Difference.Duration, video);
            bool picture = Differs(files, Difference.Resolution, video);
            if (time && picture) return "Duration and resolution differ";
            if (time) return "Different durations";
            if (picture) return "Different resolutions";
            if (Differs(files, Difference.Bitrate, video)) return "Different bitrates";
            if (Differs(files, Difference.Codec, video)) return "Different codecs";
            if (Differs(files, Difference.Quality, video)) return "Different frame rates";
            if (Differs(files, Difference.Size, video)) return "Different file sizes";
            return "Check for differences";
        }

        internal static long Rate(VideoItem item, bool videoOnly)
        {
            return videoOnly ? item.VideoBitRate : item.BitRate;
        }

        internal static void Rank(MatchGroup group)
        {
            RankForLocation(group, null);
        }

        internal static void RankForLocation(MatchGroup group, string preferredLocation)
        {
            RankForReview(group, preferredLocation, KeeperPriority.Default);
        }

        // Keep genuine excerpts in source order. Only compare full-cycle alternatives
        // to a repeated source, using the same one-second tie as the length priority.
        private static List<VideoItem> Contenders(MatchGroup group)
        {
            var source = ExcerptGroups.Source(group);
            if (source == null) return group.Files;
            if (source.RepeatCount == 1) return new List<VideoItem> { source };
            return group.Files.Where(f => f.RankingDuration >= source.RankingDuration ||
                SameLength(source.RankingDuration, f.RankingDuration)).ToList();
        }

        internal static void RankForReview(MatchGroup group, string preferredLocation, KeeperPriority priority)
        {
            var candidates = Contenders(group);
            if (candidates.Count == 1 && group.Files[0] == candidates[0]) return;
            bool videoOnly = HasVideoRates(group);
            // Each priority breaks only the ties left by the preceding priorities.
            IEnumerable<List<VideoItem>> ranked = new[] { candidates };
            foreach (var criterion in (priority ?? KeeperPriority.Default).Order)
                ranked = RankStep(ranked, criterion, preferredLocation, videoOnly, group);
            var ordered = ranked.SelectMany(tie => tie.Count == 1 ? (IEnumerable<VideoItem>)tie :
                tie.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                   .ThenBy(f => f.Path, StringComparer.Ordinal)).ToList();
            var source = ExcerptGroups.Source(group);
            if (source == null) group.Files = ordered;
            else
            {
                var winner = ordered[0];
                group.Files = group.Files.OrderBy(f => f == winner ? 0 : f == source ? 1 : 2)
                    .ThenBy(f => f == source ? 0 : ExcerptGroups.Ranges(group, source, f).First().MatchStarts[source.Path])
                    .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        internal static string DecidingPriority(MatchGroup group, string preferredLocation, KeeperPriority priority)
        {
            bool videoOnly = HasVideoRates(group);
            var leaders = Contenders(group);
            if (leaders.Count == 1 && ExcerptGroups.Source(group) != null) return "source video";
            foreach (var criterion in (priority ?? KeeperPriority.Default).Order)
            {
                leaders = RankStep(new[] { leaders }, criterion, preferredLocation, videoOnly, group).First();
                if (leaders.Count == 1)
                    return criterion == KeeperCriterion.Bitrate ? (videoOnly ? "Video bitrate" : "Total bitrate") :
                        KeeperPriority.Label(criterion);
            }
            return "File path";
        }

        // Record the first criterion that actually eliminated each copy. Computing
        // ties against the current leaders avoids inconsistent pairwise time ties.
        internal static Dictionary<VideoItem, string> RankingReasons(MatchGroup group, VideoItem keeper,
            string preferredLocation, KeeperPriority priority)
        {
            var notes = new Dictionary<VideoItem, string>();
            if (group.Files[0] != keeper)
            {
                foreach (var file in group.Files)
                    if (file != keeper) notes[file] = "You selected another video manually.";
                return notes;
            }
            var leaders = Contenders(group);
            foreach (var f in group.Files.Except(leaders))
                notes[f] = "Shorter excerpt · The source takes priority.";
            bool videoOnly = HasVideoRates(group), tiedLength = false;
            foreach (var criterion in (priority ?? KeeperPriority.Default).Order)
            {
                if (leaders.Count < 2) break;
                var winners = RankStep(new[] { leaders }, criterion, preferredLocation, videoOnly, group).First();
                if (winners.Count != leaders.Count)
                {
                    string why;
                    switch (criterion)
                    {
                        case KeeperCriterion.Duration: why = leaders.Any(f => f.RepeatCount > 1) ?
                            "Shorter video after counting repeats once" : "Shorter video"; break;
                        case KeeperCriterion.Bitrate: why = videoOnly ? "Lower video bitrate" : "Lower total bitrate"; break;
                        case KeeperCriterion.Resolution: why = "Lower resolution"; break;
                        case KeeperCriterion.FrameRate: why = "Lower frame rate"; break;
                        case KeeperCriterion.PreferredLocation: why = "Outside your preferred folder"; break;
                        default: why = "Smaller file size"; break;
                    }
                    string tie = !tiedLength ? "" : group.MatchedBody != null ? "Main content tied · " : "Length tied · ";
                    foreach (var other in leaders.Except(winners)) notes[other] = tie + why;
                }
                if (criterion == KeeperCriterion.Duration) tiedLength = true;
                leaders = winners;
            }
            foreach (var f in leaders)
                if (f != keeper) notes[f] = "All priorities tied · File path broke the tie";
            return notes;
        }

        private static IEnumerable<List<VideoItem>> RankStep(IEnumerable<List<VideoItem>> ranked,
            KeeperCriterion criterion, string preferredLocation, bool videoOnly, MatchGroup group)
        {
            switch (criterion)
            {
                case KeeperCriterion.Bitrate:
                    ranked = ByLargest(ranked, f => Rate(f, videoOnly)); break;
                case KeeperCriterion.PreferredLocation:
                    if (String.IsNullOrWhiteSpace(preferredLocation)) break;
                    char separator = Path.DirectorySeparatorChar;
                    string prefix = preferredLocation.Replace(Path.AltDirectorySeparatorChar, separator).TrimEnd(separator) + separator;
                    ranked = ByLargest(ranked, f => f.Path.Replace(Path.AltDirectorySeparatorChar, separator)
                        .StartsWith(prefix, StringComparison.OrdinalIgnoreCase)); break;
                case KeeperCriterion.Resolution:
                    ranked = ByLargest(ranked, f => (long)f.Width * f.Height); break;
                case KeeperCriterion.FrameRate:
                    ranked = ByLargest(ranked, f => f.FrameRate); break;
                case KeeperCriterion.Duration:
                    // Only this direct pair can tie on its matching main content.
                    if (group.MatchedBody != null) break;
                    ranked = ByLargest(ranked, f => f.RankingDuration, SameLength); break;
                case KeeperCriterion.FileSize:
                    ranked = ByLargest(ranked, f => f.Size); break;
            }
            return ranked;
        }

        private static bool SameLength(double longest, double duration)
        {
            // Allow floating-point noise at exactly one second. Unknown lengths
            // must never outrank a known length, even for sub-second clips.
            return longest == duration || (duration > 0 && longest - duration <= 1.0 + 1e-9);
        }

        private static IEnumerable<List<VideoItem>> ByLargest<T>(IEnumerable<List<VideoItem>> ties,
            Func<VideoItem, T> key, Func<T, T, bool> tied = null)
        {
            if (tied == null) tied = EqualityComparer<T>.Default.Equals;
            foreach (var files in ties)
            {
                if (files.Count < 2) { yield return files; continue; }
                // Sort exactly before forming ties. Comparing to the leader prevents
                // a chain of near-equal lengths from spanning more than one second.
                List<VideoItem> batch = null;
                T leader = default(T);
                foreach (var file in files.OrderByDescending(key))
                {
                    T value = key(file);
                    if (batch == null || !tied(leader, value))
                    {
                        if (batch != null) yield return batch;
                        batch = new List<VideoItem>();
                        leader = value;
                    }
                    batch.Add(file);
                }
                yield return batch;
            }
        }

        internal static bool Differs(IEnumerable<VideoItem> source, Difference filter, bool videoOnly)
        {
            if (filter == Difference.All) return true;
            switch (filter)
            {
                case Difference.Quality:
                    return Differs(source, Difference.Bitrate, videoOnly) || Differs(source, Difference.Resolution, videoOnly)
                        || Differs(source, Difference.Codec, videoOnly) || Multiple(source.Where(f => f.FrameRate > 0).Select(f => Math.Round(f.FrameRate, 3)));
                case Difference.Resolution:
                    return Multiple(source.Where(f => f.Width > 0 && f.Height > 0).Select(f => Tuple.Create(f.Width, f.Height)));
                case Difference.Size:
                    return Multiple(source.Select(f => f.Size));
                case Difference.Duration:
                    var durations = source.Where(f => f.Duration > 0).Select(f => f.Duration).ToList();
                    return durations.Count > 1 && !SameLength(durations.Max(), durations.Min());
                case Difference.Bitrate:
                    return Multiple(source.Select(f => Rate(f, videoOnly)).Where(rate => rate > 0));
                case Difference.Codec:
                    return Multiple(source.Where(f => !String.IsNullOrEmpty(f.Codec)).Select(f => f.Codec.ToUpperInvariant()));
                default:
                    return false;
            }
        }

        private static bool Multiple<T>(IEnumerable<T> values)
        {
            return values.Distinct().Skip(1).Any();
        }

        internal static List<VideoItem> OtherFiles(MatchGroup group, Difference filter, VideoItem keeper, bool videoOnly)
        {
            return group.Files.Where(f => f != keeper)
                .OrderByDescending(f => filter == Difference.All || Differs(new[] { keeper, f }, filter, videoOnly))
                .ThenByDescending(f => String.IsNullOrEmpty(keeper.Digest) || f.Digest != keeper.Digest)
                .ToList();
        }

        internal static string Clock(double seconds)
        {
            if (!(seconds >= 0) || seconds >= TimeSpan.MaxValue.TotalSeconds) return "Unknown";
            var time = TimeSpan.FromSeconds(seconds);
            string clock = (int)time.TotalHours > 0 ? ((int)time.TotalHours) + ":" + time.ToString(@"mm\:ss") : time.ToString(@"m\:ss");
            return time.Milliseconds == 0 ? clock : clock + "." + time.Milliseconds.ToString("000").TrimEnd('0');
        }

        internal static string BitrateText(long rate)
        {
            if (rate <= 0) return "Unknown";
            return rate >= 1000000 ? (rate / 1000000d).ToString("0.###") + " Mb/s" : (rate / 1000d).ToString("0.###") + " kb/s";
        }
    }
}
