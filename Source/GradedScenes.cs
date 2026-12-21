using System;
using System.Collections.Generic;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // Relative lightness survives tint and exposure changes. Query at every sample
        // against a once-per-second index so excerpts can start off the second boundary.
        private static readonly int[] orderCells = MakeOrderCells();
        private static int[] MakeOrderCells()
        {
            var random = new Random(31817);
            var cells = new int[64];
            for (int i = 0; i < cells.Length; i += 2)
            {
                cells[i] = random.Next(60);
                do { cells[i + 1] = random.Next(60); } while (cells[i] == cells[i + 1]);
            }
            for (int i=0; i<cells.Length; i++) cells[i] = ((1+cells[i]/10)*Width + 1+cells[i]%10)*3+1;
            return cells;
        }

        private static uint GradedPictureOrder(int[] luma, int[] before, byte[] rgb, int pos)
        {
            int low = 0, high = 0;
            for (int i = 0; i < luma.Length; i++)
            {
                int change = luma[i] - before[i];
                low = Math.Min(low, change); high = Math.Max(high, change);
                if (high - low < 4) continue;
                uint order = 0;
                for (int bit = 0; bit < 32; bit++)
                    if (rgb[pos+orderCells[bit * 2]] > rgb[pos+orderCells[bit * 2 + 1]]) order |= 1u << bit;
                return order;
            }
            return 0;
        }

        private static uint GradedKey(uint order, int band)
        {
            return band == 0 ? 0x80000000u | (order & 0xffffu) : 0x90000000u | (order >> 16);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static bool SameGradedLayout(byte[] a, int f, byte[] b, int g)
        {
            if (MatchScores.Enabled && (uint)f < (uint)(a.Length / FrameBytes) &&
                (uint)g < (uint)(b.Length / FrameBytes))
                return MatchScores.Layout(ref a[f * FrameBytes], ref b[g * FrameBytes]) != 0;
            return ManagedGradedLayout(a, f, b, g);
        }

        private static bool ManagedGradedLayout(byte[] a, int f, byte[] b, int g)
        {
            // Require the same distribution of light and dark in each textured
            // channel. Ignore letterbox edges and normalize each channel separately.
            int textured = 0;
            for (int ch = 0; ch < 3; ch++)
            {
                int sumA = 0, sumB = 0, aa = 0, bb = 0, ab = 0;
                for (int y = 1; y < Height - 1; y++)
                {
                    int i = (y * Width + 1) * 3 + ch;
                    int x = f * FrameBytes + i, z = g * FrameBytes + i;
                    for (int col = 1; col < Width - 1; col++, x += 3, z += 3)
                    {
                        int left = a[x], right = b[z];
                        sumA += left; sumB += right; aa += left*left; bb += right*right; ab += left*right;
                    }
                }
                const int n = (Width - 2) * (Height - 2);
                double varA = n*aa - sumA*sumA, varB = n*bb - sumB*sumB;
                if (Math.Min(varA,varB) < n*n*25) continue;
                double cov = n*ab - sumA*sumB;
                if (cov <= 0 || cov*cov < .955 * varA*varB) return false;
                textured++;
            }
            return textured >= 2;
        }

        private sealed class GradedMotion
        {
            internal readonly double[] Values = new double[(Width - 2) * (Height - 2)];
            internal double Energy;

            internal void Read(byte[] data, int frame)
            {
                int sum = 0, delta = 0, sumSq = 0, product = 0, cell = 0;
                int start = frame * FrameBytes, history = start - Rate * FrameBytes;
                for (int y = 1; y < Height - 1; y++)
                    for (int col = 1; col < Width - 1; col++)
                    {
                        int p = (y * Width + col) * 3;
                        int before = Luma(data, history+p), change = Luma(data, start+p) - before;
                        sum += before; delta += change; sumSq += before*before; product += before*change;
                        Values[cell++] = change;
                    }
                int n = Values.Length;
                double slope = (double)(n*product-sum*delta) / Math.Max(1,n*sumSq-sum*sum);
                double mean = (delta - slope*sum) / n;
                Energy = 0; cell = 0;
                double peak = 0;
                for (int y = 1; y < Height - 1; y++)
                    for (int col = 1; col < Width - 1; col++)
                    {
                        // Remove a scene-wide gain and offset. Only changes in
                        // individual shapes can distinguish a gesture from a fade.
                        double v = Values[cell] - mean - slope*Luma(data, history+(y*Width+col)*3);
                        peak = Math.Max(peak, Math.Abs(v));
                        Values[cell++] = Math.Abs(v) < 1.5 ? 0 : v;
                        if (Math.Abs(v) >= 1.5) Energy += v*v;
                    }
                if (peak < 4 || Energy < 30) Energy = 0;
            }

            private static int Luma(byte[] data, int p)
            {
                return (data[p] + 2*data[p+1] + data[p+2]) >> 2;
            }

            internal double Agreement(GradedMotion other)
            {
                if (Energy == 0 || other.Energy == 0) return 0;
                double dot = 0;
                for (int i = 0; i < Values.Length; i++) dot += Values[i] * other.Values[i];
                return dot / Math.Sqrt(Energy*other.Energy);
            }
        }

        private static bool IndependentGradedSide(byte[] a, int x, byte[] b, int y, int direction, int available)
        {
            // Static padding and a fade to a different end card cannot vouch for
            // independent content. Look for several differing pictures that change.
            int samples = 0, max = Math.Min(available - Rate, 8*Rate);
            for (int gap = Rate; gap <= max; gap += Rate)
            {
                int f = x + direction*gap, g = y + direction*gap;
                int f2 = f+direction*Rate, g2 = g+direction*Rate;
                if (!SameGradedPicture(a,f,b,g) && !SameGradedPicture(a,f2,b,g2) &&
                    !SameGradedLayout(a,f,a,f2) && !SameGradedLayout(b,g,b,g2) &&
                    Difference(a,f,a,f+direction*Rate,FrameBytes) > FrameBytes &&
                    Difference(b,g,b,g+direction*Rate,FrameBytes) > FrameBytes)
                {
                    if (++samples >= 2) return true;
                }
                else samples = 0;
            }
            return false;
        }

        private static PartialPair VerifyGraded(Timeline prior, Timeline query, byte[] b, DarkFrame[] darkB,
            int seed, int offset, GradedMotion left, GradedMotion right, GradedMotion control, CancellationToken cancel,
            out int through)
        {
            byte[] a = prior.Data;
            int start = seed, end = seed + 1;
            int lo = Math.Max(0,-offset), hi = Math.Min(query.Frames,prior.Frames-offset);
            through = seed;
            if (!SameGradedLayout(a,seed+offset,b,seed)) return null;
            left.Read(a,seed+offset); right.Read(b,seed);
            if (left.Agreement(right) < .75) return null;
            while (start > lo && SameGradedLayout(a,start-1+offset,b,start-1))
            {
                if ((start & 127) == 0) cancel.ThrowIfCancellationRequested();
                start--;
            }
            while (end < hi && SameGradedLayout(a,end+offset,b,end))
            {
                if ((end & 127) == 0) cancel.ThrowIfCancellationRequested();
                end++;
            }
            through = end - 1;
            int length = end-start;
            if (length < 4*Rate || length > 30*Rate) return null;
            int firstHalf = 0, secondHalf = 0, informative = 0, firstStrong = -1, lastStrong = -1;
            double score = 0, displaced = 0;
            for (int t = start+Rate; t < end; t++)
            {
                left.Read(a,t+offset); right.Read(b,t);
                if (left.Energy == 0 && right.Energy == 0) continue;
                informative++;
                double same = left.Agreement(right);
                score += same;
                if (same >= .75)
                {
                    if (firstStrong < 0) firstStrong = t;
                    lastStrong = t;
                    if (2*t < start+Rate+end) firstHalf++; else secondHalf++;
                }
                int shifted = t+Rate < end ? t+Rate : t-Rate;
                control.Read(b,shifted);
                displaced += Math.Max(0,left.Agreement(control));
            }
            int needed = Math.Max(2,(length - Rate) / 8);
            if (firstHalf < needed || secondHalf < needed || lastStrong - firstStrong < .40*(length-Rate) || score < informative*.74 ||
                score - displaced < informative*.16) return null;
            double seconds = Math.Min(length/(double)Rate, Math.Min(prior.Video.Duration-(start+offset)/(double)Rate,
                query.Video.Duration-start/(double)Rate));
            var found = new PartialPair { A=prior.Video, B=query.Video, StartA=(start+offset)/(double)Rate,
                StartB=start/(double)Rate, Seconds=seconds, PreviewOffset=seconds/2,
                MeanError=1-score/informative, MotionA=MovingDetail(prior,a,prior.Dark,cancel),
                MotionB=MovingDetail(query,b,darkB,cancel) };
            if (!SceneVariantMatcher.CoversWholeVideo(found.A.Duration,found.StartA,seconds) &&
                !SceneVariantMatcher.CoversWholeVideo(found.B.Duration,found.StartB,seconds))
            {
                if (!IndependentGradedSide(a,start+offset,b,start,-1,start-lo) ||
                    !IndependentGradedSide(a,end-1+offset,b,end-1,1,hi-end)) return null;
                if (PartialEdgeMatches.MayBeClosing(found,prior.Frames,query.Frames))
                    CheckClosingPictures(found,a,b);
                if (found.VerifiedClosing) return null;
            }
            return found;
        }

        private static void FindGradedScenes(Dictionary<uint,Bucket> index, List<Timeline> lines, int file,
            byte[] b, DarkFrame[] darkB, Dictionary<int,PartialEdgeMatches> edges, Dictionary<int,PartialPair> best,
            CancellationToken cancel)
        {
            var covered = new Dictionary<long,int>();
            var winners = new Dictionary<int,PartialPair>();
            var left = new GradedMotion(); var right = new GradedMotion(); var control = new GradedMotion();
            Timeline query = lines[file];
            for (int q = Rate; q < query.Frames; q++)
            {
                if ((q & 127) == 0) cancel.ThrowIfCancellationRequested();
                uint order = darkB[q].PictureOrder;
                if (order == 0) continue;
                for (int band = 0; band < 2; band++)
                {
                    Bucket bucket;
                    if (!index.TryGetValue(GradedKey(order,band),out bucket) ||
                        (bucket.Repeated != null && bucket.Repeated.Seen > 192)) continue;
                    int count = bucket.Repeated == null ? 1 : bucket.Repeated.Hits.Count;
                    for (int k = 0; k < count; k++)
                    {
                        Hit hit = bucket.Repeated == null ? bucket.First : bucket.Repeated.Hits[k];
                        if (hit.Video >= file || best.ContainsKey(hit.Video)) continue;
                        int offset = hit.Frame-q, until;
                        long id = ((long)hit.Video << 32) | (uint)offset;
                        if (covered.TryGetValue(id,out until) && until >= q) continue;
                        Timeline prior = lines[hit.Video];
                        var found = VerifyGraded(prior,query,b,darkB,q,offset,left,right,control,cancel,out until);
                        if (covered.Count > 96000) covered.Clear();
                        covered[id] = until;
                        if (found == null) continue;
                        PartialEdgeMatches edge;
                        if (edges.TryGetValue(hit.Video,out edge) && edge.Suppresses(found)) continue;
                        KeepBest(winners,hit.Video,found);
                    }
                }
            }
            foreach (var entry in winners) best.Add(entry.Key,entry.Value);
        }
    }
}
