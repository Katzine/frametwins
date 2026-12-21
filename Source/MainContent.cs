using System;
using System.Threading;

namespace FrameTwins
{
    // An estimate from sampled pictures for comparing two edits, never proof
    // that one file contains every frame of the other. Times use the short copy.
    internal sealed class BodyMatch
    {
        internal readonly double Start, Seconds;
        // Transient leads, resolved before the group is built. A saved result
        // contains only the final length decision.
        internal readonly int[] CutSamples;

        internal BodyMatch(double start, double seconds) : this(start, seconds, new int[0]) { }

        internal BodyMatch(double start, double seconds, int[] cuts)
        {
            Start = start;
            Seconds = seconds;
            CutSamples = cuts;
        }

        internal double StartIn(MatchGroup group, VideoItem file)
        {
            var a = group.Files[0];
            var b = group.Files[1];
            var shorter = a.Duration < b.Duration ? a : b;
            return Start + (group.MatchStarts[file.Path] - group.MatchStarts[shorter.Path]);
        }

        internal double TrailingSeconds(MatchGroup group)
        {
            var a = group.Files[0];
            var b = group.Files[1];
            return Math.Max(0, Math.Abs(a.Duration - b.Duration) - Math.Abs(StartIn(group, a) - StartIn(group, b)));
        }

        internal string EdgeTimes(MatchGroup group, VideoItem file)
        {
            double start = StartIn(group, file);
            string text = "Intro ≈ 0:00 – " + Comparison.Clock(start);
            double tail = TrailingSeconds(group);
            if (start > Start && tail > .5)
                text += "\nExtra ending ≈ " + Comparison.Clock(file.Duration - tail) + " – " + Comparison.Clock(file.Duration);
            return text;
        }

        internal string Difference(MatchGroup group, VideoItem keeper, VideoItem other)
        {
            double delta = StartIn(group, other) - StartIn(group, keeper);
            double tail = TrailingSeconds(group);
            string text = String.Format("This intro is {0:0.#} s {1}.", Math.Abs(delta), delta > 0 ? "longer" : "shorter");
            if (tail > .5) text += String.Format(" {0} has {1:0.#} s extra at the end.",
                delta > 0 ? "This file" : "The copy to keep", tail);
            return text;
        }

        internal bool Fits(MatchGroup group)
        {
            if (group.Files.Count != 2 || group.MatchStarts == null || group.MatchStarts.Count != 2 ||
                (group.Kind != "Partial" && group.Kind != "Variant") || group.HasIndirectVariantMembers ||
                group.HasReviewDetails || group.TransitionPairs != null || group.CompanionRange != null ||
                group.PreviousPartialGroups != null || !(Start >= 0 && Seconds > 0)) return false;
            var a = group.Files[0];
            var b = group.Files[1];
            if (Math.Abs(a.Duration - b.Duration) <= 1 || Math.Min(a.Duration, b.Duration) < 120 ||
                a.Covers(b) || b.Covers(a)) return false;
            foreach (var file in group.Files)
            {
                if (file.RepeatCount != 1 || file.LoopIssue != LoopIssue.None || file.ExternalMediaDependencies ||
                    !group.MatchStarts.ContainsKey(file.Path)) return false;
            }
            var longer = a.Duration > b.Duration ? a : b;
            if (StartIn(group, longer) - Start < 2 - 1e-6) return false;
            foreach (var file in group.Files)
            {
                double start = StartIn(group, file);
                if (!(start >= 0 && start <= 60 && Seconds >= .90 * file.Duration &&
                    start + Seconds <= file.Duration && file.Duration - start - Seconds <= 9 &&
                    start <= group.MatchStarts[file.Path] + group.OverlapSeconds &&
                    group.MatchStarts[file.Path] < start + Seconds)) return false;
            }
            return true;
        }
    }

    internal static partial class PartialMatcher
    {
        private static void CheckMainContent(PartialPair pair, Timeline longer, Timeline shorter,
            CancellationToken cancel, Action<string> warn)
        {
            var a = longer.Video;
            var b = shorter.Video;
            if (pair.RequiresFootageReview || pair.TransitionClip != null || pair.CompanionRange != null ||
                pair.Seconds < 6 || a.ExternalMediaDependencies || b.ExternalMediaDependencies ||
                a.Width <= 0 || a.Height <= 0 || b.Width <= 0 || b.Height <= 0 ||
                Math.Abs(a.Duration * Rate - longer.Frames) > 1 ||
                Math.Abs(b.Duration * Rate - shorter.Frames) > 1) return;
            double shift = SourceClipShift(pair, a) * Rate;
            int offset = (int)Math.Round(shift);
            if (Math.Abs(shift - offset) > .001 || !BodyCandidate(longer.Frames, shorter.Frames, offset)) return;
            var left = Load(longer, warn);
            if (left == null) return;
            var right = Load(shorter, warn);
            if (right == null) return;
            pair.MainContent = MeasureBody(left, right, offset, (double)a.Width / a.Height, (double)b.Width / b.Height, cancel);
        }

        private static bool BodyCandidate(int longer, int shorter, int offset)
        {
            // Bound scratch space per verification worker. Do not rescan the
            // media, search new offsets, or reinterpret a genuine short excerpt.
            int tail = longer - shorter - offset;
            return shorter >= 120 * Rate && longer <= 3600 * Rate && shorter >= .90 * longer &&
                offset >= 2 * Rate && offset <= 60 * Rate && tail >= 0 && tail <= 8 * Rate;
        }

        internal static BodyMatch MeasureBody(byte[] longer, byte[] shorter, int offset, double longerAspect,
            double shorterAspect, CancellationToken cancel)
        {
            int n = longer.Length / FrameBytes, m = shorter.Length / FrameBytes;
            if (longer.Length % FrameBytes != 0 || shorter.Length % FrameBytes != 0 ||
                !BodyCandidate(n, m, offset)) return null;
            cancel.ThrowIfCancellationRequested();
            var left = BodyLuma(longer);
            var right = BodyLuma(shorter);
            // Find both title-to-action transitions independently. They must
            // predict the same placement as the scene that already matched.
            int a = MainOnset(left, 60 * Rate), b = MainOnset(right, 60 * Rate - offset);
            if (a < 0 || b < 0 || Math.Abs(a - b - offset) > Rate) return null;
            int start = Math.Max(b, a - offset);
            if (m - 1 - start < .90 * n || !QuietEnd(left, offset + m)) return null;

            // Resample one fixed central strip when a wider release reveals
            // more of the same scene. Never choose a different crop per frame.
            double ratio = Math.Min(longerAspect, shorterAspect) / Math.Max(longerAspect, shorterAspect);
            if (!(ratio >= .70 && ratio <= 1)) return null;
            if (ratio < .98) CropBody(longerAspect > shorterAspect ? left : right, ratio);
            if (!BodyAgrees(left, right, offset, start, m, cancel)) return null;
            return new BodyMatch(start / (double)Rate, (m - 1 - start) / (double)Rate,
                FindBodyCuts(left, right, offset, start, m, cancel));
        }

        private const int Cells = Width * Height;

        private static byte[] BodyLuma(byte[] rgb)
        {
            var pixels = new byte[rgb.Length / 3];
            for (int i = 0, p = 0; i < pixels.Length; i++, p += 3)
                pixels[i] = (byte)((77 * rgb[p] + 150 * rgb[p + 1] + 29 * rgb[p + 2] + 128) >> 8);
            return pixels;
        }

        private static double BodyDetail(byte[] data, int frame)
        {
            int sum = 0, squared = 0;
            for (int p = frame * Cells, end = p + Cells; p < end; p++)
            {
                int luma = data[p];
                sum += luma;
                squared += luma * luma;
            }
            double mean = (double)sum / Cells;
            return Math.Sqrt(Math.Max(0, (double)squared / Cells - mean * mean));
        }

        private static int MainOnset(byte[] data, int limit)
        {
            // A title can fade or animate over a low-detail background. Do not
            // skip a preceding scene with sustained, detailed movement.
            var change = new double[limit + 2 * Rate];
            var detail = new double[change.Length];
            for (int f = 1; f < change.Length; f++)
            {
                int sum = 0;
                for (int p = f * Cells, end = p + Cells; p < end; p++) sum += Math.Abs(data[p] - data[p - Cells]);
                change[f] = (double)sum / Cells;
                detail[f] = BodyDetail(data, f);
            }
            int still = 0, moving = 0, recent = 0;
            for (int f = 1; f <= limit; f++)
            {
                if (f > 4 * Rate + 1 && change[f - 4 * Rate - 1] <= 1.5) recent--;
                if (change[f] > 4 && recent >= 2 * Rate && still * 2 >= f - 1)
                {
                    int active = 0, textured = 0;
                    for (int j = f; j < f + 2 * Rate; j++)
                    {
                        if (change[j] > 4) active++;
                        if (detail[j] > 17) textured++;
                    }
                    if (active >= 5 && textured >= 3) return f;
                }
                if (change[f] <= 1.5) { recent++; still++; }
                moving = change[f] > 2 && detail[f] > 17 ? moving + 1 : 0;
                if (moving >= 3) return -1;
            }
            return -1;
        }

        private static bool QuietEnd(byte[] data, int first)
        {
            int end = data.Length / Cells;
            for (int i = first; i < end; i++)
            {
                // A brief low-detail fade at EOF may follow a blank tail.
                if (BodyDetail(data, i) > (i < end - Rate ? 3 : 12)) return false;
            }
            return true;
        }

        private static void CropBody(byte[] data, double fraction)
        {
            var row = new byte[Width];
            var column = new int[Width];
            var weight = new double[Width];
            for (int x = 0; x < Width; x++)
            {
                double from = Width * (1 - fraction) / 2 + fraction * x;
                column[x] = Math.Min((int)from, Width - 2);
                weight[x] = Math.Min(1, Math.Max(0, from + fraction - column[x] - 1) / fraction);
            }
            for (int p = 0; p < data.Length; p += Width)
            {
                Array.Copy(data, p, row, 0, Width);
                for (int x = 0; x < Width; x++)
                {
                    int k = column[x];
                    data[p + x] = (byte)Math.Round(row[k] + weight[x] * (row[k + 1] - row[k]));
                }
            }
        }

        private static double BodyCorrelation(byte[] a, int i, byte[] b, int j, int lag, out double left, out double right)
        {
            int x = i * Cells, y = j * Cells, back = lag * Cells;
            int sx = 0, sy = 0, xx = 0, yy = 0, xy = 0;
            for (int p = 0; p < Cells; p++, x++, y++)
            {
                int u = back == 0 ? a[x] : a[x] - a[x - back];
                int v = back == 0 ? b[y] : b[y] - b[y - back];
                sx += u; sy += v; xx += u * u; yy += v * v; xy += u * v;
            }
            double vx = xx - (double)sx * sx / Cells, vy = yy - (double)sy * sy / Cells;
            left = Math.Sqrt(Math.Max(0, vx) / Cells);
            right = Math.Sqrt(Math.Max(0, vy) / Cells);
            if (Math.Min(vx, vy) < (lag == 0 ? 16 : 9) * Cells) return 0;
            return (xy - (double)sx * sy / Cells) / Math.Sqrt(vx * vy);
        }

        private static double BodyCorrelation(byte[] a, int i, byte[] b, int j, int lag)
        {
            double x, y;
            return BodyCorrelation(a, i, b, j, lag, out x, out y);
        }

        private static bool BodyAgrees(byte[] a, byte[] b, int shift, int start, int end, CancellationToken cancel)
        {
            // The aligned movement must beat the same footage played early
            // and late, including inside every sliding 20-second window.
            const int lag = 2 * Rate, control = 3 * Rate / 2, window = 20 * Rate;
            int first = start + lag + control, last = end - control;
            var picture = new double[window];
            var motion = new double[window];
            var gain = new double[window];
            double p = 0, m = 0, g = 0, totalP = 0, totalM = 0, totalG = 0;
            int conflicts = 0, inconsistent = 0;
            double oldA = 0, oldB = 0, prevA = 0, prevB = 0;
            var mismatch = new double[lag];
            double disagreement = 0;
            for (int i = start; i < end; i++)
            {
                if ((i & 63) == 0) cancel.ThrowIfCancellationRequested();
                double scene = BodyCorrelation(a, i + shift, b, i, 0);
                // Also test for disagreements at the edges, where there are
                // not enough neighbouring samples for the timing controls.
                double left, right;
                double step = BodyCorrelation(a, i + shift, b, i, 1, out left, out right);
                double activity = Math.Max(left, right);
                conflicts = activity >= 14 && (scene < 0 || (scene < .35 && step < .18)) ? conflicts + 1 : 0;
                if (conflicts >= 3) return false;
                // Veto a one-sided cut even in an otherwise very long match.
                // A cut can straddle adjacent quarter-second samples.
                if (i >= start + 2 && (prevA > 7 + 4 * Math.Max(oldB, Math.Max(prevB, right)) ||
                    prevB > 7 + 4 * Math.Max(oldA, Math.Max(prevA, left)))) return false;
                oldA = prevA; oldB = prevB; prevA = left; prevB = right;
                int k = i % lag;
                disagreement -= mismatch[k];
                inconsistent = scene < .55 && step < .18 ? inconsistent + 1 : 0;
                mismatch[k] = Math.Min(20, activity);
                disagreement += mismatch[k];
                if (inconsistent >= lag && disagreement > 14 * lag) return false;
                if (i < first || i >= last) continue;
                double action = BodyCorrelation(a, i + shift, b, i, lag);
                double advantage = action - .5 * (BodyCorrelation(a, i + shift, b, i - control, lag) +
                    BodyCorrelation(a, i + shift, b, i + control, lag));
                int slot = (i - first) % window;
                p += scene - picture[slot]; picture[slot] = scene; totalP += scene;
                m += action - motion[slot]; motion[slot] = action; totalM += action;
                g += advantage - gain[slot]; gain[slot] = advantage; totalG += advantage;
                if (i - first + 1 >= window && (p < .39 * window || m < .24 * window || g < .15 * window)) return false;
            }
            int count = last - first;
            return totalP >= .75 * count && totalM >= .58 * count && totalG >= .45 * count;
        }
    }
}
