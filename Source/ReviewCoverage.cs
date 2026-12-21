using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // Native checks for likely whole-file copies that did not need an
        // excerpt/transition check. Keep matching independent of this result.
        internal static void CheckReviewCoverage(List<MatchGroup> groups, string decoder,
            IProgress<ScanProgress> progress, CancellationToken cancel, Action<string> warn, VerifiedFrameCache frames)
        {
            var files = groups.SelectMany(g => g.Files).Distinct().ToList();
            var copies = files.Where(v => !v.ExternalMediaDependencies && !String.IsNullOrEmpty(v.Digest))
                .ToLookup(v => v.Digest);
            var representatives = new Dictionary<VideoItem, VideoItem>();
            foreach (var f in files)
                representatives[f] = f.ExternalMediaDependencies || String.IsNullOrEmpty(f.Digest) ? f : copies[f.Digest].First();

            var plan = new VerificationPlan();
            var scheduled = new HashSet<Tuple<VideoItem, VideoItem, int>>();
            for (int n = 0; n < groups.Count; n++)
            {
                cancel.ThrowIfCancellationRequested();
                var group = groups[n];
                if (group.Kind == "Exact") continue;
                var members = group.Files.Where(f => f.Duration > 0 && !f.ExternalMediaDependencies)
                    .GroupBy(f => representatives[f]).Select(g => g.First()).ToList();
                foreach (var a in members)
                foreach (var b in members)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (a == b || a.Covers(b) || b.Duration - a.Duration > 1 / Math.Max(4, Math.Max(a.FrameRate, b.FrameRate)) + .003 ||
                        ExcerptGroups.HasSourceDuration(a, b)) continue;
                    double shift = 0;
                    if (group.MatchStarts != null)
                    {
                        if (b.Duration - group.OverlapSeconds > ExcerptGroups.EdgeTolerance(b)) continue;
                        shift = group.MatchStarts[a.Path] - group.MatchStarts[b.Path];
                    }
                    int offset = (int)Math.Round(shift * Rate);
                    if (scheduled.Add(Tuple.Create(a, b, offset)))
                        plan.Add(Tuple.Create(representatives[a], representatives[b]),
                            new VerificationStep(a, b) { Offset = offset }, false);
                }
            }
            plan.Run("Checking full video coverage", progress, cancel,
                (first, token) => VerifyReviewPair(first, decoder, token, frames), warn);

            // Only a SHA-256 identical copy can inherit another file's direct proof.
            foreach (var file in files.Where(f => f.CoveredFiles != null).ToList())
            {
                cancel.ThrowIfCancellationRequested();
                foreach (var clip in file.CoveredFiles.ToList())
                {
                    if (file.ExternalMediaDependencies || clip.ExternalMediaDependencies) continue;
                    var keepers = String.IsNullOrEmpty(file.Digest) ? new[] { file } : copies[file.Digest];
                    var targets = String.IsNullOrEmpty(clip.Digest) ? new[] { clip } : copies[clip.Digest];
                    foreach (var keeper in keepers)
                    foreach (var target in targets)
                        if (keeper != target) keeper.RecordCoverage(target);
                }
            }
        }

        private static void VerifyReviewPair(VerificationStep first, string decoder, CancellationToken cancel,
            VerifiedFrameCache frames)
        {
            var timing = new ClipTimingChecks(decoder, frames, reviewOnly: true);
            var checkedOffsets = first.Next == null ? null : new HashSet<int>();
            HashSet<Tuple<VideoItem, VideoItem>> covered = null;
            for (var step = first; step != null; step = step.Next)
            {
                cancel.ThrowIfCancellationRequested();
                var a = step.Source;
                var b = step.Clip;
                // Earlier checks may already cover this particular file. Skip
                // that visit before claiming the offset for its identical copies.
                if (covered != null && covered.Contains(Tuple.Create(a, b))) continue;
                if (checkedOffsets != null && !checkedOffsets.Add(step.Offset)) continue;
                timing.Current = step;
                double start, length;
                string notes;
                if (!timing.CheckTransitions(a, b, step.Offset, cancel, step.Warn, out start, out length, out notes)
                    && !timing.ExcludesLiteral(a, b, step.Offset))
                    timing.Check(a, b, step.Offset, cancel, step.Warn, out start, out length);
                if (step.Forward && step.Next != null)
                {
                    if (covered == null) covered = new HashSet<Tuple<VideoItem, VideoItem>>();
                    covered.Add(Tuple.Create(a, b));
                }
            }
        }
    }
}
