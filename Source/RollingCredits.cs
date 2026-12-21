using System;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // Different credit lists can start with the same names, then keep
        // moving for many seconds. Only inspect an isolated, short alignment
        // near BOTH ends. Cached samples can nominate it but cannot remove it.
        private static bool MayBeRollingCredits(PartialPair pair, Timeline left, Timeline right,
            CancellationToken cancel, Action<string> warn)
        {
            if (pair.CompanionRange != null || pair.PendingCompanion != null || pair.RequiresFootageReview ||
                pair.TransitionClip != null || pair.ProtectTransitionSource ||
                pair.A.ExternalMediaDependencies || pair.B.ExternalMediaDependencies) return false;
            double a = pair.A.Duration - pair.StartA, b = pair.B.Duration - pair.StartB;
            if (!(pair.Seconds >= 4 && pair.Seconds <= .25 * Math.Min(pair.A.Duration, pair.B.Duration) &&
                Math.Min(pair.StartA, pair.StartB) >= 12 && Math.Abs(a - b) <= 3 && Math.Max(a, b) <= 45 &&
                Math.Max(a, b) - pair.Seconds <= 22 && Math.Min(a, b) >= pair.Seconds)) return false;
            cancel.ThrowIfCancellationRequested();
            int count = (int)Math.Floor(pair.Seconds * Rate);
            return DarkClosingWindow(left, pair.StartA, count, warn) && DarkClosingWindow(right, pair.StartB, count, warn);
        }

        private static bool DarkClosingWindow(Timeline line, double start, int count, Action<string> warn)
        {
            int first = (int)Math.Round(start * Rate);
            if (first < 0 || first + count > line.Frames) return false;
            var samples = Load(line, first, count, warn);
            if (samples == null) return false;
            for (int i = 0; i < samples.Length; i += FrameBytes)
            {
                int sum = 0;
                for (int p = i; p < i + FrameBytes; p++) sum += samples[p];
                if (sum > 55 * FrameBytes) return false;
            }
            return true;
        }

        private sealed partial class ClipTimingChecks
        {
            private const int CreditWidth = 320, CreditHeight = 180;
            private const int CreditPixels = CreditWidth * CreditHeight;

            internal bool OnlyRollingCredits(PartialPair pair, CancellationToken cancel, Action<string> warn)
            {
                if (pair.A.ToolVersion == null || pair.B.ToolVersion == null) return false;
                try
                {
                    using (var a = Hold(pair.A, cancel))
                    using (var b = Hold(pair.B, cancel))
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                    {
                        // Require the scrolling to continue beyond the seed
                        // when the differing portion of the credits is available.
                        double available = Math.Min(pair.A.Duration - pair.StartA, pair.B.Duration - pair.StartB);
                        int count = (int)Math.Floor(Math.Min(available, pair.Seconds + 2) * Rate);
                        return RollingText(pair.A, pair.StartA, count, limit, cancel) &&
                            RollingText(pair.B, pair.StartB, count, limit, cancel);
                    }
                }
                catch (Exception ex)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!Recoverable(ex)) throw;
                    warnings.Report(pair.A, pair.B, (int)Math.Round((pair.StartA - pair.StartB) * Rate), ex, warn);
                    return false;
                }
            }

            private bool RollingText(VideoItem video, double seek, int count,
                CancellationTokenSource limit, CancellationToken cancel)
            {
                limit.CancelAfter(IdleMilliseconds);
                using (var reader = new FrameReader(decoder, video.Path, seek, Rate, count, limit,
                    "fps=4,scale=320:180:flags=area,format=gray", true))
                {
                    return IsCreditRoll(reader.Read, count, cancel) &&
                        reader.FirstIrregular == Int32.MaxValue && Math.Abs(reader.FirstTime) <= 1.0 / Rate;
                }
            }

            private static bool IsCreditRoll(Func<byte[], bool> read, int count, CancellationToken cancel)
            {
                if (count < 4 * Rate) return false;
                var prev = new byte[CreditPixels];
                var next = new byte[CreditPixels];
                int lowest = CreditHeight, highest = 0, multiline = 0;
                for (int i = 0; i < count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!read(next)) return false;
                    int lines = TextLines(next);
                    if (lines < 2) return false;
                    if (lines >= 3) multiline++;
                    if (i > 0)
                    {
                        int rise = ScrollDistance(prev, next);
                        if (rise == 0) return false;
                        lowest = Math.Min(lowest, rise);
                        highest = Math.Max(highest, rise);
                        if (highest - lowest > 2) return false;
                    }
                    var temp = next; next = prev; prev = temp;
                }
                return multiline * 5 >= count * 4 && !read(next);
            }

            // Find separate horizontal bands of thin strokes, rather than
            // silhouettes, a watermark, or one subtitle. Keep the bright
            // strokes for comparing their movement independently of the matte.
            private static int TextLines(byte[] data)
            {
                int dark = 0, ink = 0, rows = 0, lines = 0, height = 0, last = -3;
                for (int y = 0, p = 0; y < CreditHeight; y++)
                {
                    int runs = 0;
                    bool on = false;
                    for (int x = 0; x < CreditWidth; x++, p++)
                    {
                        int v = data[p];
                        if (v < 65) dark++;
                        if (v > 110) { ink++; if (!on) runs++; }
                        on = v > 110;
                        data[p] = (byte)Math.Max(0, v - 105);
                    }
                    if (runs < 6) continue;
                    rows++;
                    if (y - last > 2) height = 0;
                    if (++height == 2) lines++;
                    last = y;
                }
                if (dark < .85 * CreditPixels || ink < .01 * CreditPixels || ink > .12 * CreditPixels ||
                    rows < 10) return 0;
                return lines;
            }

            // Correlate the overlapping region after translating the strokes
            // straight up. Require a strong improvement over a stationary logo.
            private static int ScrollDistance(byte[] prev, byte[] next)
            {
                int rise = 0;
                double best = 0, still = 0;
                for (int dy = 0; dy <= 20; dy++)
                {
                    int offset = dy * CreditWidth;
                    int aa = 0, bb = 0, ab = 0;
                    for (int i = offset; i < CreditPixels; i++)
                    {
                        int a = prev[i], b = next[i - offset];
                        aa += a * a; bb += b * b; ab += a * b;
                    }
                    if (aa == 0 || bb == 0) continue;
                    double score = ab / Math.Sqrt((double)aa * bb);
                    if (dy == 0) still = score;
                    if (score > best) { best = score; rise = dy; }
                }
                return rise >= 2 && best >= .76 && best - still >= .30 ? rise : 0;
            }
        }
    }
}
