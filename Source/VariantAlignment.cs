using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FrameTwins
{
    // These ranges are for one review row. They do not confer coverage or
    // replace the independent scene matches supplied to the native verifier.
    internal sealed class VariantAlignment
    {
        internal readonly List<PartialPair> Seeds = new List<PartialPair>();
        internal readonly List<PartialPair> Ranges = new List<PartialPair>();

        internal static bool Eligible(PartialPair p)
        {
            return p.IsSceneVariant && p.A.Duration <= 30 && p.B.Duration <= 30 &&
                !p.CheckVariantPictures && !p.UnrelatedVariant && !p.RollingCreditsOnly &&
                p.CompanionRange == null && p.PendingCompanion == null && p.MainContent == null &&
                p.TransitionClip == null && !p.RequiresFootageReview && !p.ProtectTransitionSource;
        }
    }

    internal static partial class SceneVariantMatcher
    {
        // Short variants of one performance can have different best windows.
        // Existing links nominate a common clock. Never infer A-C from A-B
        // and B-C: every pair must independently agree across the whole span.
        internal static void ReconcileShortVariants(IList<Source> sources, List<PartialPair> matches,
            CancellationToken cancel, Action<string> warn)
        {
            var edges = matches.Where(VariantAlignment.Eligible).ToList();
            if (edges.Count < 2) return;
            var links = edges.SelectMany(e => new[] { e.A, e.B }, (e, video) => new { video, e })
                .ToLookup(x => x.video, x => x.e);
            var byVideo = sources.ToDictionary(s => s.Video);
            var visited = new HashSet<VideoItem>();
            foreach (var seed in edges)
            {
                cancel.ThrowIfCancellationRequested();
                if (!visited.Add(seed.A)) continue;
                var alignment = new VariantAlignment();
                var members = new List<VideoItem> { seed.A };
                var clock = new Dictionary<VideoItem, int> { { seed.A, 0 } };
                bool consistent = true;
                for (int i = 0; i < members.Count; i++)
                {
                    var video = members[i];
                    foreach (var pair in links[video])
                    {
                        bool forward = video == pair.A;
                        if (forward) alignment.Seeds.Add(pair);
                        var other = forward ? pair.B : pair.A;
                        int shift = (int)Math.Round((pair.StartB - pair.StartA) * Rate);
                        int position = clock[video] + (forward ? shift : -shift);
                        if (visited.Add(other)) { members.Add(other); clock.Add(other, position); }
                        else if (clock[other] != position) consistent = false;
                    }
                }
                // Bound the quadratic verification cost, particularly for
                // recurring titles that can nominate a very large component.
                if (!consistent || members.Count < 3 || members.Count > 16) continue;
                int origin = clock.Values.Min();
                foreach (var video in members) clock[video] -= origin;
                double seconds = members.Min(v => v.Duration - clock[v] / (double)Rate);
                if (seconds < 12 || members.Any(v => !byVideo.ContainsKey(v) ||
                    seconds + .04 < .90 * v.Duration || byVideo[v].Count > 31 * Rate)) continue;
                // Do not hide evidence outside the proposed intersection.
                if (alignment.Seeds.Any(p => p.StartA < clock[p.A] / (double)Rate - .04 ||
                    p.StartA + p.Seconds > clock[p.A] / (double)Rate + seconds + .04)) continue;
                if (CheckAlignment(members, byVideo, clock, seconds, alignment, cancel, warn))
                    seed.Alignment = alignment;
            }
        }

        private sealed class ShortTrack
        {
            internal Frame[] Frames;
            internal double[] Luma;
            internal int Start;
        }

        private static bool CheckAlignment(List<VideoItem> members, Dictionary<VideoItem, Source> sources,
            Dictionary<VideoItem, int> clock, double seconds, VariantAlignment alignment,
            CancellationToken cancel, Action<string> warn)
        {
            int count = (int)Math.Round(seconds * Rate);
            var tracks = new ShortTrack[members.Count];
            for (int i = 0; i < members.Count; i++)
            {
                var source = sources[members[i]];
                int start = clock[source.Video];
                if (start + count > source.Count) return false;
                var t = new ShortTrack { Start = start, Luma = new double[source.Count * Width * Height] };
                t.Frames = ReadTimeline(source, cancel, warn, t.Luma);
                if (t.Frames == null) return false;
                tracks[i] = t;
                for (int j = 0; j < i; j++)
                {
                    cancel.ThrowIfCancellationRequested();
                    double error;
                    if (!SamePerformance(tracks[j], t, count, out error)) return false;
                    alignment.Ranges.Add(new PartialPair {
                        A = members[j], B = source.Video, StartA = tracks[j].Start / (double)Rate,
                        StartB = start / (double)Rate, Seconds = seconds, PreviewOffset = seconds * .5,
                        MeanError = error, MotionA = sources[members[j]].Motion, MotionB = source.Motion,
                        IsSceneVariant = true });
                }
            }
            return true;
        }

        // Correlate the cached 12x8 pictures after removing brightness and
        // contrast differences. A lag compares changes instead of still images.
        private static double Correlation(ShortTrack a, int i, ShortTrack b, int j, int lag)
        {
            const int pixels = Width * Height;
            int x = (a.Start + i) * pixels, y = (b.Start + j) * pixels, back = lag * pixels;
            double u = 0, v = 0, uu = 0, vv = 0, uv = 0;
            for (int p = 0; p < pixels; p++, x++, y++)
            {
                double l = a.Luma[x], r = b.Luma[y];
                if (back != 0) { l -= a.Luma[x - back]; r -= b.Luma[y - back]; }
                u += l; v += r; uu += l * l; vv += r * r; uv += l * r;
            }
            double left = uu - u * u / pixels, right = vv - v * v / pixels;
            if (Math.Min(left, right) < pixels) return 0;
            return (uv - u * v / pixels) / Math.Sqrt(left * right);
        }

        private static bool UnmatchedCut(ShortTrack a, ShortTrack b, int i, int count)
        {
            if (Correlation(a, i, a, i - 1, 0) >= .80) return false;
            for (int j = Math.Max(1, i - 1); j <= Math.Min(i + 1, count - 1); j++)
                if (Correlation(b, j, b, j - 1, 0) < .875) return false;
            return true;
        }

        private static bool SamePerformance(ShortTrack left, ShortTrack right, int count, out double error)
        {
            error = 1;
            var a = left.Frames; var b = right.Frames;
            int x = left.Start, y = right.Start;
            var pictures = new double[count];
            double recent = 0, recentLayout = 0;
            for (int i = 0; i < count; i++)
            {
                if (i > 0 && (UnmatchedCut(left, right, i, count) || UnmatchedCut(right, left, i, count))) return false;
                // A reversed second can contain all the same poses. Require
                // both the outer and inner changes to oppose one another.
                if (i >= 3 && Correlation(left, i, right, i, 3) < -.60 &&
                    Correlation(left, i - 1, right, i - 1, 1) < -.60) return false;
                pictures[i] = Correlation(left, i, right, i, 0);
                recent += pictures[i];
                recentLayout += Layout(ref a[x + i], ref b[y + i]);
                if (i >= Rate)
                {
                    recent -= pictures[i - Rate];
                    recentLayout -= Layout(ref a[x + i - Rate], ref b[y + i - Rate]);
                }
                if (i >= Rate - 1 && (recent < .45 * Rate || recentLayout < .60 * Rate ||
                    recent + recentLayout < 1.20 * Rate)) return false;
            }

            // Require real synchronized movement in each quarter, even when
            // a common introduction and ending dominate the overall score.
            double ahead = 0, back = 0, totalMotion = 0;
            int forward = 0, reverse = 0, samples = 0;
            for (int part = 0; part < 4; part++)
            {
                int first = Rate + part * (count - Rate) / 4;
                int end = Rate + (part + 1) * (count - Rate) / 4;
                int active = 0;
                double light = 0, change = 0, layout = 0, motion = 0;
                for (int i = first; i < end; i++)
                {
                    light += pictures[i];
                    change += Correlation(left, i, right, i, Rate);
                    Frame u = a[x + i], v = b[y + i];
                    if (!u.Active || !v.Active) continue;
                    double m = Motion(ref u, ref v), l = Layout(ref u, ref v);
                    motion += m; layout += l; active++;
                    double score = .75 * m + .25 * l;
                    CompareActive(ref u, b, y, i, count, score, ref ahead, ref forward);
                    CompareActive(ref v, a, x, i, count, score, ref back, ref reverse);
                }
                if (active < ActiveFraction * (end - first) || light < .60 * (end - first) ||
                    change < .10 * (end - first) || motion < .58 * active || layout < .65 * active) return false;
                totalMotion += motion;
                samples += active;
            }
            error = 1 - totalMotion / samples;
            return forward >= samples / 2 && reverse >= samples / 2 &&
                ahead >= TimingMargin * forward && back >= TimingMargin * reverse &&
                DistinctPeak(a, x, b, y, count) && DistinctPeak(b, y, a, x, count);
        }

        // Offsets come from short seeds. Reject an ambiguous clock instead
        // of extending a placement that is a sample early or late.
        private static bool DistinctPeak(Frame[] a, int x, Frame[] b, int y, int count)
        {
            for (int shift = -1; shift <= 1; shift += 2)
            {
                double gain = 0;
                int samples = 0;
                for (int i = Rate; i < count; i++)
                {
                    int j = i + shift;
                    if (j < Rate || j >= count || !a[x + i].Active || !b[y + i].Active || !b[y + j].Active) continue;
                    Frame u = a[x + i], v = b[y + i], shifted = b[y + j];
                    gain += .75 * (Motion(ref u, ref v) - Motion(ref u, ref shifted)) +
                        .25 * (Layout(ref u, ref v) - Layout(ref u, ref shifted));
                    samples++;
                }
                if (samples < Rate || gain < .02 * samples) return false;
            }
            return true;
        }
    }
}
