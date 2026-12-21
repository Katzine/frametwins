using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // Run after verification has removed unrelated scenes and credits. Keep the
        // decoder's original times and directional coverage on every retained pair.
        private static void PrepareReview(List<Timeline> lines, List<PartialPair> pairs,
            CancellationToken cancel, Action<string> warn)
        {
            if (pairs.Count < 2) return;
            var timing = new ReviewTiming(lines, cancel, warn);
            timing.Prepare(pairs);
        }

        private sealed class ReviewTiming
        {
            private const int Cells = FrameBytes / 3, Minimum = 12 * Rate;
            private readonly Dictionary<VideoItem, Timeline> lines;
            private readonly Dictionary<VideoItem, Track> tracks = new Dictionary<VideoItem, Track>();
            private readonly CancellationToken cancel;
            private readonly Action<string> warn;
            private int resident;

            internal ReviewTiming(List<Timeline> lines, CancellationToken cancel, Action<string> warn)
            {
                this.lines = lines.ToDictionary(t => t.Video);
                this.cancel = cancel;
                this.warn = warn;
            }

            // Per-picture normalization discounts exposure. Changes are normalized
            // independently so two static backgrounds cannot agree on movement.
            private sealed class Track
            {
                internal readonly float[] Light, Change;
                internal readonly int Count;
                internal Track(byte[] raw, CancellationToken cancel)
                {
                    Count = raw.Length / FrameBytes;
                    Light = new float[Count * Cells];
                    Change = new float[Light.Length];
                    for (int i = 0; i < Light.Length; i++)
                        Light[i] = .299f * raw[3*i] + .587f * raw[3*i+1] + .114f * raw[3*i+2];
                    for (int i = Count - 1; i >= 0; i--)
                    {
                        if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                        int at = i * Cells;
                        if (i >= Rate)
                        {
                            for (int j = at; j < at + Cells; j++) Change[j] = Light[j] - Light[j - Rate * Cells];
                            Normalize(Change, at, 1.25);
                        }
                        Normalize(Light, at, 3);
                    }
                }

                private static void Normalize(float[] a, int at, double floor)
                {
                    double sum = 0, squares = 0;
                    for (int i = at; i < at + Cells; i++) { sum += a[i]; squares += a[i] * a[i]; }
                    double variance = squares - sum * sum / Cells;
                    double scale = variance < Cells * floor * floor ? 0 : 1 / Math.Sqrt(variance);
                    for (int i = at; i < at + Cells; i++) a[i] = (float)((a[i] - sum / Cells) * scale);
                }
            }

            private Track Read(VideoItem v)
            {
                Track track;
                if (tracks.TryGetValue(v, out track)) return track;
                Timeline line;
                if (!lines.TryGetValue(v, out line) || line.Frames < Minimum || line.Frames > 3600 * Rate) return null;
                cancel.ThrowIfCancellationRequested();
                var raw = Load(line, warn);
                if (raw == null) return tracks[v] = null;
                if (resident + line.Frames > 65536) { tracks.Clear(); resident = 0; }
                resident += line.Frames;
                return tracks[v] = new Track(raw, cancel);
            }

            private static double Dot(float[] a, int x, float[] b, int y)
            {
                double sum = 0;
                int start = x * Cells, offset = (y - x) * Cells;
                for (int i = start; i < start + Cells; i++) sum += a[i] * b[i + offset];
                return sum;
            }

            // Each quarter must contain synchronized action. Also compare against
            // displaced copies to veto a fixed pose, camera drift or a static logo.
            private bool Same(Track a, int x, Track b, int y, int count, bool strong)
            {
                if (a == null || b == null || x < 0 || y < 0 || count < Minimum ||
                    x + count > a.Count || y + count > b.Count) return false;
                double light = 0, movement = 0, gain = 0;
                int samples = 0, active = 0, comparisons = 0, weak = 0;
                for (int quarter = 0; quarter < 4; quarter++)
                {
                    cancel.ThrowIfCancellationRequested();
                    int first = Rate + (count - Rate) * quarter / 4;
                    int end = Rate + (count - Rate) * (quarter + 1) / 4;
                    double p = 0, m = 0;
                    for (int i = first; i < end; i++)
                    {
                        double level = Dot(a.Light, x+i, b.Light, y+i);
                        double delta = Dot(a.Change, x+i, b.Change, y+i);
                        p += level; m += delta;
                        if (delta > .25) active++;
                        weak = level < .45 && delta < .2 ? weak + 1 : 0;
                        if (weak >= 2 * Rate && i < count - Rate) return false;
                        if (i >= Rate * 2 && i + Rate < count)
                        {
                            gain += delta - .5 * (Dot(a.Change, x+i, b.Change, y+i-Rate) +
                                Dot(a.Change, x+i, b.Change, y+i+Rate));
                            comparisons++;
                        }
                    }
                    if (p < (strong ? .79 : .55) * (end - first) || m < (strong ? .38 : .20) * (end - first)) return false;
                    light += p; movement += m; samples += end - first;
                }
                return light >= (strong ? .88 : .79) * samples && movement >= (strong ? .52 : .34) * samples &&
                    active >= (strong ? .7 : .45) * samples && gain >= .14 * comparisons;
            }

            private static int Tick(double seconds) { return (int)Math.Round(seconds * Rate); }
            private static VideoItem Other(PartialPair pair, VideoItem v) { return pair.A == v ? pair.B : pair.A; }
            private static int At(PartialPair pair, VideoItem v) { return Tick(pair.A == v ? pair.StartA : pair.StartB); }

            // A long title can dominate both runtimes. Only discard such a boundary
            // when separate, independently matched clips account for the two bodies
            // and the moving pictures immediately outside the title disagree.
            private static VideoItem BodyClip(IEnumerable<PartialPair> matches, PartialPair title, VideoItem film,
                int first, int last)
            {
                foreach (var pair in matches)
                {
                    var clip = Other(pair, film);
                    if (pair.IsSceneVariant || clip == title.A || clip == title.B ||
                        !ExcerptGroups.HasSourceDuration(film, clip) || pair.Seconds < .9 * clip.Duration) continue;
                    int start = At(pair, film);
                    int inside = Math.Min(last, start + Tick(pair.Seconds)) - Math.Max(first, start);
                    if (inside >= Minimum && inside * 2 >= last - first) return clip;
                }
                return null;
            }

            private bool BoundaryOnly(PartialPair p, ILookup<VideoItem, PartialPair> matches)
            {
                if (p.Seconds < 8 || p.Seconds > 90 || p.CompanionRange != null || p.PendingCompanion != null ||
                    p.MainContent != null || p.ProtectTransitionSource || p.TransitionClip != null ||
                    p.A.Covers(p.B) || p.B.Covers(p.A)) return false;
                int x = Tick(p.StartA), y = Tick(p.StartB), n = Tick(p.Seconds);
                int a = Tick(p.A.Duration), b = Tick(p.B.Duration);
                bool opening = Math.Max(x, y) <= 2 * Rate;
                bool ending = Math.Min(a-x-n, b-y-n) <= 2 * Rate && Math.Max(a-x-n, b-y-n) <= 12 * Rate;
                if (opening == ending || matches[p.A].Count() < 2 || matches[p.B].Count() < 2) return false;
                if (matches[p.A].Any(m => m != p && Other(m, p.A) == p.B)) return false;
                var left = BodyClip(matches[p.A], p, p.A, opening ? x+n : 0, opening ? a : x);
                var right = BodyClip(matches[p.B], p, p.B, opening ? y+n : 0, opening ? b : y);
                if (left == null || right == null || left == right ||
                    matches[left].Any(m => Other(m, left) == right)) return false;
                Track u = Read(p.A), v = Read(p.B);
                int i = opening ? x+n : x-Minimum, j = opening ? y+n : y-Minimum;
                if (u == null || v == null || i < 0 || j < 0 || i+Minimum > u.Count || j+Minimum > v.Count) return false;
                double picture = 0, movement = 0;
                int samples = 0;
                for (int k = Rate; k < Minimum; k++)
                {
                    if (Dot(u.Change, i+k, u.Change, i+k) < .5 || Dot(v.Change, j+k, v.Change, j+k) < .5) continue;
                    picture += Dot(u.Light, i+k, v.Light, j+k);
                    movement += Dot(u.Change, i+k, v.Change, j+k);
                    samples++;
                }
                return samples >= (Minimum-Rate) * .75 && picture < .40 * samples && movement < .15 * samples;
            }

            // A clip taken across the end of an opening can make that opening
            // look interior. Check the two films themselves, including a shifted
            // or repeated copy of the same title and small differences in padding.
            private bool CommonBoundary(Track a, Track b)
            {
                for (int step = 0; step <= 24 * Rate; step++)
                {
                    int d = (step % 2 == 0) ? step / 2 : -(step + 1) / 2;
                    int x = Math.Max(0, d), y = Math.Max(0, -d);
                    if (Same(a, x, b, y, Minimum, false) ||
                        Same(a, a.Count - Minimum - x, b, b.Count - Minimum - y, Minimum, false)) return true;
                }
                return false;
            }

            private void Extend(VideoItem source, VideoItem clip, PartialPair pair)
            {
                int shift = At(pair, source) - At(pair, clip);
                if (shift < -1 || shift + Tick(clip.Duration) > Tick(source.Duration) + 2) return;
                var a = Read(source); var b = Read(clip);
                if (a == null || b == null || Math.Abs(b.Count - Tick(clip.Duration)) > 1) return;
                foreach (int step in new[] { 0, -1, 1 })
                {
                    int x = shift + step;
                    int count = Math.Min(b.Count, a.Count - x);
                    if (count < b.Count - 1 || !Same(a, x, b, 0, count, false)) continue;
                    ReviewScenes.Record(source, clip, null, true, x / (double)Rate, 0,
                        Math.Min(count / (double)Rate, Math.Min(clip.Duration, source.Duration - x / (double)Rate)));
                    return;
                }
            }

            // A common opening or ending never establishes a connection on its own.
            // For different edits require a second long passage on the other side
            // of the cut, leaving at most a short seam in the shorter edit.
            private bool OtherSide(Track a, int x, Track b, int y, int n, bool opening)
            {
                int shorter = Math.Min(a.Count, b.Count);
                if (n < 30 * Rate || n < shorter * .4) return false;
                int length = shorter - n - (opening ? 15 : 6) * Rate;
                if (length < 24 * Rate) return false;
                int first = opening ? x + n + 7 * Rate : 0;
                int second = opening ? y + n + 7 * Rate : 0;
                for (int delay = 0; delay <= 10 * Rate; delay++)
                {
                    if (first + length > (opening ? a.Count : x) || second + length > (opening ? b.Count : y)) break;
                    // A second title on the original clock is still just a title.
                    // Look for the change of offset caused by an inserted section.
                    if (Math.Abs(first - second - delay - x + y) > Rate &&
                        (opening || second + delay + length <= y) &&
                        Same(a, first, b, second + delay, length, false)) return true;
                    if (delay > 0 && Math.Abs(first + delay - second - x + y) > Rate &&
                        (opening || first + delay + length <= x) &&
                        Same(a, first + delay, b, second, length, false)) return true;
                }
                return false;
            }

            private void Triangle(VideoItem witness, PartialPair left, PartialPair right)
            {
                var a = Other(left, witness); var b = Other(right, witness);
                int u = At(left, witness), v = At(right, witness);
                int start = Math.Max(u, v), n = Math.Min(u + Tick(left.Seconds), v + Tick(right.Seconds)) - start;
                if (n < Minimum) return;
                int x = At(left, a) + start - u, y = At(right, b) + start - v;
                bool opening = x <= 3 * Rate && y <= 3 * Rate;
                bool ending = Tick(a.Duration) - x - n <= 3 * Rate && Tick(b.Duration) - y - n <= 3 * Rate;
                if ((opening || ending) && n < 30 * Rate) return;
                if (!opening && !ending && n < .7 * Tick(Math.Min(a.Duration, b.Duration)) &&
                    (Math.Min(x,y) < 6 * Rate || Math.Min(Tick(a.Duration)-x-n, Tick(b.Duration)-y-n) < 6 * Rate)) return;
                var first = Read(a); var second = Read(b);
                if (first == null || second == null) return;
                n = Math.Min(n, Math.Min(first.Count - x, second.Count - y));
                if (!Same(first, x, second, y, n, false)) return;
                if (opening || ending)
                {
                    if (!OtherSide(first, x, second, y, n, opening)) return;
                }
                else if (CommonBoundary(first, second)) return;
                double seconds = Math.Min(n / (double)Rate,
                    Math.Min(a.Duration - x / (double)Rate, b.Duration - y / (double)Rate));
                ReviewScenes.Record(a, b, witness, false, x / (double)Rate, y / (double)Rate, seconds);
            }

            // A pair of independent source collections can contain different cuts
            // of the same performance. Nominate a clock with sparse probes, then
            // require a long, moving scene well inside the longer film. It must
            // include part of the shorter source's own directly matched excerpt.
            private void Bridge(VideoItem a, VideoItem b, PartialPair excerpt)
            {
                int n = Math.Max(40 * Rate, Tick(b.Duration * .45));
                int lead = Rate, guard = 12 * Rate;
                int scene = At(excerpt, b);
                if (scene + 8 * Rate > lead + n || scene + Tick(excerpt.Seconds) < lead + 8 * Rate) return;
                var left = Read(a); var right = Read(b);
                if (left == null || right == null || lead + n > right.Count) return;
                int found = -1, first = -1;
                double best = 0;
                for (int x = guard; x + n <= left.Count - guard; x++)
                {
                    if ((x & 255) == 0) cancel.ThrowIfCancellationRequested();
                    // Test widely separated positions before comparing every frame.
                    int hits = 0;
                    for (int j = 1; j <= 7 && hits + 8 - j >= 5; j++)
                    {
                        int i = n * j / 8;
                        if (Dot(left.Light, x+i, right.Light, lead+i) > .78 &&
                            Dot(left.Change, x+i, right.Change, lead+i) > .28) hits++;
                    }
                    if (hits < 5 || !Same(left, x, right, lead, n, true)) continue;
                    if (first >= 0 && x - first > 2) return; // repeated, ambiguous placement
                    if (first < 0)
                    {
                        // A complete trim can end on the same frame as its source.
                        // Accept that exception only with evidence throughout the trim.
                        if (CommonBoundary(left, right) &&
                            !Same(left, x - lead, right, 0, right.Count, true)) return;
                        first = x;
                    }
                    double score = 0;
                    for (int i = Rate; i < n; i++) score += Dot(left.Change, x+i, right.Change, lead+i);
                    if (score > best) { best = score; found = x; }
                }
                if (found >= 0)
                    ReviewScenes.Record(a, b, null, false, found / (double)Rate, lead / (double)Rate, n / (double)Rate);
            }

            internal void Prepare(List<PartialPair> pairs)
            {
                var edges = pairs.Where(p => !p.RollingCreditsOnly && !p.UnrelatedVariant &&
                    p.A.Duration >= 12 && p.B.Duration >= 12).ToList();
                var byFile = ByFile(edges);
                var titles = new HashSet<PartialPair>(edges.Where(p => BoundaryOnly(p, byFile)));
                if (titles.Count != 0)
                {
                    pairs.RemoveAll(titles.Contains);
                    byFile = ByFile(edges.Where(p => !titles.Contains(p)));
                }
                var singles = new List<PartialPair>();
                foreach (var entry in byFile)
                {
                    cancel.ThrowIfCancellationRequested();
                    var source = entry.Key;
                    var peers = entry.GroupBy(p => Other(p, source))
                        .Select(g => g.OrderByDescending(p => p.Seconds).First())
                        .OrderBy(p => Other(p, source).Path, StringComparer.OrdinalIgnoreCase).ToList();
                    var clips = peers.Where(p => ExcerptGroups.HasSourceDuration(source, Other(p, source))).ToList();
                    if (clips.Count > 1 && clips.Any(p => p.Seconds >= .5 * Other(p, source).Duration))
                        foreach (var p in clips)
                            if (p.Seconds < .5 * Other(p, source).Duration) Extend(source, Other(p, source), p);

                    // Large collections often contain repeated titles and montages.
                    // Never use one of those as a hub for unrelated sources.
                    if (peers.Count >= 2 && peers.Count <= 8)
                        for (int i = 0; i < peers.Count; i++)
                            for (int j = 0; j < i; j++)
                            {
                                var u = Other(peers[i], source); var v = Other(peers[j], source);
                                if (ExcerptGroups.HasSourceDuration(source, u) && ExcerptGroups.HasSourceDuration(source, v)) continue;
                                Triangle(source, peers[i], peers[j]);
                            }

                    if (entry.Count() == 1 && clips.Count == 1 && source.Duration >= 60 &&
                        clips[0].Seconds >= Math.Max(18, .85 * Other(clips[0], source).Duration))
                        singles.Add(clips[0]);
                }

                var anchors = singles.ToDictionary(p => p.A.Duration > p.B.Duration ? p.A : p.B);
                var ordered = anchors.Keys.OrderBy(v => v.Duration).ThenBy(v => v.Path, StringComparer.OrdinalIgnoreCase).ToList();
                for (int i = 0; i < ordered.Count; i++)
                {
                    var a = ordered[i];
                    for (int j = i - 1; j >= 0; j--)
                    {
                        var b = ordered[j];
                        if (a.Duration > 4 * b.Duration) break;
                        if (ExcerptGroups.HasSourceDuration(a, b)) Bridge(a, b, anchors[b]);
                    }
                }
            }

            private static ILookup<VideoItem, PartialPair> ByFile(IEnumerable<PartialPair> edges)
            {
                return edges.SelectMany(p => new[] { p.A, p.B }, (p, f) => new { File = f, Pair = p })
                    .ToLookup(t => t.File, t => t.Pair);
            }
        }
    }
}
