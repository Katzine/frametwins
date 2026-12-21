using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FrameTwins
{
    internal static class SceneGroups
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        // PartialMatcher samples at 4 Hz. Two independently aligned edges can differ by two ticks.
        private const double OffsetTolerance = .5;

        private static VideoItem First(PartialPair p) { return Paths.Compare(p.A.Path, p.B.Path) <= 0 ? p.A : p.B; }
        private static VideoItem Other(PartialPair p, VideoItem v) { return v == p.A ? p.B : p.A; }
        private static double Start(PartialPair p, VideoItem v) { return v == p.A ? p.StartA : p.StartB; }
        private static MotionSamples Motion(PartialPair p, VideoItem v) { return v == p.A ? p.MotionA : p.MotionB; }
        private static double Minimum(double shortestDuration) { return shortestDuration <= 30 ? 3 : 6; }

        internal sealed class Scene
        {
            public readonly List<VideoItem> Members = new List<VideoItem>();
            public readonly Dictionary<VideoItem, double> Offsets = new Dictionary<VideoItem, double>();
            public double Begin, End;
            private double shortest;
            private readonly PartialPair seed;
            private MotionSamples sharedMotion;
            private int firstMotionFrame;

            public Scene(PartialPair pair)
            {
                seed = pair;
                VideoItem a = First(pair), b = Other(pair, a);
                Members.Add(a);
                Members.Add(b);
                Begin = Start(pair, a);
                End = Begin + pair.Seconds;
                Offsets.Add(a, 0);
                Offsets.Add(b, Start(pair, b) - Begin);
                shortest = Math.Min(a.Duration, b.Duration);
            }

            public bool TryAdd(VideoItem candidate, Dictionary<VideoItem, PartialPair> neighbors, bool requireAll = true, bool fullLength = false)
            {
                // Each member predicts where the candidate's timeline begins relative to the seed.
                double minOffset = Double.PositiveInfinity, maxOffset = Double.NegativeInfinity;
                double begin = Begin, end = End;
                double candidateBegin = 0, candidateEnd = Double.PositiveInfinity;
                PartialPair witness = null;
                foreach (var member in Members)
                {
                    PartialPair edge;
                    if (!neighbors.TryGetValue(member, out edge))
                    {
                        if (requireAll) return false;
                        continue;
                    }
                    witness = edge;
                    double memberStart = Start(edge, member) - Offsets[member];
                    double candidateStart = Start(edge, candidate);
                    double offset = candidateStart - memberStart;
                    minOffset = Math.Min(minOffset, offset);
                    maxOffset = Math.Max(maxOffset, offset);
                    if (maxOffset - minOffset > OffsetTolerance) return false;
                    begin = Math.Max(begin, memberStart);
                    end = Math.Min(end, memberStart + edge.Seconds);
                    candidateBegin = Math.Max(candidateBegin, candidateStart);
                    candidateEnd = Math.Min(candidateEnd, candidateStart + edge.Seconds);
                }
                if (witness == null) return false;
                double shift = (minOffset + maxOffset) / 2;
                begin = Math.Max(begin, candidateBegin - shift);
                end = Math.Min(end, candidateEnd - shift);
                double minDuration = Math.Min(shortest, candidate.Duration);
                if (end - begin < Minimum(minDuration) - .04) return false;
                if (fullLength && (!SceneVariantMatcher.CoversWholeVideo(candidate.Duration, begin + shift, end - begin) ||
                    Members.Any(m => !SceneVariantMatcher.CoversWholeVideo(m.Duration, begin + Offsets[m], end - begin)))) return false;
                if (!ExtendMotion(begin, end, shift, Motion(witness, candidate))) return false;
                Members.Add(candidate);
                Offsets.Add(candidate, shift);
                shortest = minDuration;
                Begin = begin;
                End = end;
                return true;
            }

            private bool ExtendMotion(double begin, double end, double shift, MotionSamples candidate)
            {
                // A motion sample compares a frame to the one a second earlier. Keep
                // both frames and the rounding allowance strictly inside the intersection.
                const int rate = PartialMatcher.Rate;
                int first = (int)Math.Ceiling(begin * rate) + rate + 1;
                int last = (int)Math.Ceiling(end * rate) - 2;
                if (last <= first || candidate == null) return false;
                int frames = last - first + 1, candidateShift = (int)Math.Round(shift * rate);
                int secondShift = (int)Math.Round(Offsets[Members[1]] * rate);
                var anchor = Motion(seed, Members[0]);
                var second = Motion(seed, Members[1]);
                if (anchor == null || second == null) return false;
                var found = new MotionSamples(frames);
                int hits = 0;
                for (int w = 0; w < found.Words.Length; w++)
                {
                    int frame = first + w * 64;
                    ulong common = sharedMotion == null ? anchor.Read(frame) & second.ReadNearby(frame + secondShift)
                        : sharedMotion.Read(frame - firstMotionFrame);
                    ulong bits = common & candidate.ReadNearby(frame + candidateShift);
                    int remaining = last - frame + 1;
                    if (remaining < 64) bits &= (1UL << remaining) - 1;
                    found.Words[w] = bits;
                    if (hits < 2 && bits != 0) hits += (bits & (bits - 1)) == 0 ? 1 : 2;
                }
                if (hits < 2) return false;
                sharedMotion = found;
                firstMotionFrame = first;
                return true;
            }

            public MatchGroup ToGroup(IDictionary<VideoItem, List<VideoItem>> copies,
                Dictionary<VideoItem, Dictionary<VideoItem, PartialPair>> graph, string kind = "Partial")
            {
                double length = End - Begin, middle = length / 2;
                double preview = seed.PreviewOffset, closest = Double.PositiveInfinity;
                if (Members.Count > 2)
                {
                    preview = middle;
                    for (int i = 0; graph != null && i < Members.Count; i++)
                        for (int j = 0; j < i; j++)
                        {
                            var edge = graph[Members[i]][Members[j]];
                            double position = Start(edge, Members[i]) + edge.PreviewOffset - Offsets[Members[i]] - Begin;
                            if (position < 0 || position > length - .01 || Math.Abs(position - middle) >= closest) continue;
                            preview = position;
                            closest = Math.Abs(position - middle);
                        }
                    // Use the closest frame that actually carries shared moving detail.
                    int target = (int)Math.Round((Begin + preview) * PartialMatcher.Rate) - firstMotionFrame;
                    int limit = sharedMotion.Words.Length * 64;
                    target = Math.Max(0, Math.Min(target, limit - 1));
                    for (int distance = 0; distance < limit; distance++)
                    {
                        int lo = target - distance, hi = target + distance;
                        int tick = (sharedMotion.Read(lo) & 1) != 0 ? lo : (sharedMotion.Read(hi) & 1) != 0 ? hi : -1;
                        if (tick < 0) continue;
                        preview = (firstMotionFrame + tick + .43) / PartialMatcher.Rate - Begin;
                        break;
                    }
                }
                var starts = new Dictionary<string, double>(Paths);
                var files = new List<VideoItem>();
                foreach (var member in Members)
                    foreach (var file in copies[member])
                    {
                        files.Add(file);
                        starts[file.Path] = Math.Max(0, Begin + Offsets[member]);
                    }
                return new MatchGroup { Kind = kind, Files = files.OrderBy(v => v.Path, Paths).ToList(),
                    MatchStarts = starts, OverlapSeconds = length, PreviewOffset = preview,
                    MainContent = Members.Count == 2 && files.Count == 2 ? seed.MainContent : null,
                    TransitionNotes = Members.Count == 2 ? seed.TransitionNotes : null,
                    RequiresFootageReview = Members.Count == 2 && seed.RequiresFootageReview,
                    ProtectTransitionSource = Members.Count == 2 && seed.ProtectTransitionSource,
                    TransitionClips = Members.Count == 2 && seed.TransitionClip != null ?
                        new HashSet<VideoItem>(copies[seed.TransitionClip]) : null };
            }
        }

        // A pair hidden by a full-video group still owns its transition timestamps.
        // Keep the evidence on the existing row without changing its membership or rank.
        internal static void AttachTransitionPairs(List<MatchGroup> groups, IList<PartialPair> pairs,
            IDictionary<VideoItem, List<VideoItem>> copies, CancellationToken cancel)
        {
            var recorded = pairs.Where(p => p.TransitionClip != null).ToList();
            if (recorded.Count == 0) return;
            var byFile = groups.Where(g => g.Kind == "Visual" || g.Kind == "Variant" || g.Kind == "Partial")
                .SelectMany(g => g.Files.Select(f => new { File = f, Group = g })).ToLookup(e => e.File, e => e.Group);
            foreach (var pair in recorded)
            {
                cancel.ThrowIfCancellationRequested();
                List<VideoItem> a, b;
                if (!copies.TryGetValue(pair.A, out a) || !a.Contains(pair.A) ||
                    !copies.TryGetValue(pair.B, out b) || !b.Contains(pair.B)) continue;
                MatchGroup direct = null;
                foreach (var group in byFile[pair.A].Intersect(byFile[pair.B]))
                {
                    // Deleting a file discards the whole edit, even if a parallel
                    // variant row was built from a different stretch of this pair.
                    if (!pair.RequiresFootageReview && !pair.ProtectTransitionSource && group.MatchStarts != null)
                    {
                        double startA = group.MatchStarts[pair.A.Path], startB = group.MatchStarts[pair.B.Path];
                        if (Math.Abs(startA - startB - (pair.StartA - pair.StartB)) > OffsetTolerance ||
                            Math.Min(startA + group.OverlapSeconds, pair.StartA + pair.Seconds) <= Math.Max(startA, pair.StartA)) continue;
                    }
                    if (group.HasReviewDetails && group.TransitionNotes == pair.TransitionNotes &&
                        group.RequiresFootageReview == pair.RequiresFootageReview && group.ProtectTransitionSource == pair.ProtectTransitionSource &&
                        group.TransitionClips != null &&
                        group.TransitionClips.Contains(pair.TransitionClip)) continue;
                    if (direct == null) direct = new Scene(pair).ToGroup(copies, null, pair.IsSceneVariant ? "Variant" : "Partial");
                    if (group.TransitionPairs == null) group.TransitionPairs = new List<MatchGroup>();
                    group.TransitionPairs.Add(direct);
                }
            }
        }

        internal static List<MatchGroup> Build(IList<PartialPair> pairs, IDictionary<VideoItem, List<VideoItem>> verifiedCopies,
            Func<VideoItem, VideoItem, bool> sameFullGroup, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            var eligible = new HashSet<VideoItem>(verifiedCopies.Where(kv => kv.Value.Contains(kv.Key)).Select(kv => kv.Key));
            var graph = new Dictionary<VideoItem, Dictionary<VideoItem, PartialPair>>();
            foreach (var member in eligible) graph.Add(member, new Dictionary<VideoItem, PartialPair>());
            var seeds = new List<PartialPair>();
            foreach (var p in pairs)
            {
                cancel.ThrowIfCancellationRequested();
                if (!eligible.Contains(p.A) || !eligible.Contains(p.B)) continue;
                graph[p.A].Add(p.B, p);
                graph[p.B].Add(p.A, p);
                if (!sameFullGroup(p.A, p.B)) seeds.Add(p);
            }

            var output = new List<MatchGroup>();
            var covered = new HashSet<PartialPair>();
            var absorbedBy = new Dictionary<MatchGroup, List<PartialPair>>();
            // Start with narrow matches so that broad overlaps can support several different scenes.
            var ordered = seeds.OrderBy(p => p.Seconds).ThenBy(p => First(p).Path, Paths)
                .ThenBy(p => Other(p, First(p)).Path, Paths).ToList();
            foreach (var seed in ordered)
            {
                cancel.ThrowIfCancellationRequested();
                if (covered.Contains(seed)) continue;
                var a = graph[seed.A];
                var b = graph[seed.B];
                var smaller = a.Count <= b.Count ? a : b;
                var larger = a.Count <= b.Count ? b : a;
                var scene = new Scene(seed);
                foreach (var v in smaller.Keys.Where(larger.ContainsKey).OrderBy(v => v.Path, Paths))
                {
                    cancel.ThrowIfCancellationRequested();
                    scene.TryAdd(v, graph[v]);
                }
                if (scene.Members.Count == 2) continue;
                var group = scene.ToGroup(verifiedCopies, graph);
                output.Add(group);
                var absorbed = new List<PartialPair>();
                absorbedBy.Add(group, absorbed);
                for (int i = 0; i < scene.Members.Count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    for (int j = 0; j < i; j++)
                    {
                        var p = graph[scene.Members[i]][scene.Members[j]];
                        if (sameFullGroup(p.A, p.B)) continue;
                        covered.Add(p);
                        absorbed.Add(p);
                    }
                }
            }

            var directMatches = new Dictionary<PartialPair, MatchGroup>();
            foreach (var p in ordered)
            {
                cancel.ThrowIfCancellationRequested();
                // Two overlapping excerpts can narrow a three-file scene to their intersection.
                // Retain each original alignment so review can show both full clips against the source.
                var direct = new Scene(p).ToGroup(verifiedCopies, graph);
                if (!covered.Contains(p)) output.Add(direct);
                else directMatches.Add(p, direct);
            }
            foreach (var entry in absorbedBy)
            {
                cancel.ThrowIfCancellationRequested();
                entry.Key.PreviousPartialGroups = entry.Value.Select(p => directMatches[p]).ToList();
            }
            return output;
        }

    }
}
