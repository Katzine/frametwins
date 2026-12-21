using System;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // Find the timing of the common body first. A seed obtained from movement
        // can be several samples off at a cut. Only original pictures decide whether
        // the differences at this offset are an edit or a transition.
        private static bool TransitionCandidate(Timeline source, Timeline clip, double shift,
            CancellationToken cancel, Action<string> warn, out int offset)
        {
            offset = (int)Math.Round(shift * Rate);
            if (Math.Abs(clip.Frames / (double)Rate - clip.Video.Duration) > 1.0 / Rate) return false;
            int low = Math.Max(0, offset - Rate), high = Math.Min(source.Frames - clip.Frames + 1, offset + Rate);
            if (high < low || clip.Frames < 3 * Rate) return false;

            // Use small windows distributed through the clip for offset selection.
            // A clipped score keeps a brief flash from outweighing the surrounding footage.
            int window = Math.Min(8, clip.Frames / 3);
            int[] scores = new int[high - low + 1];
            const int cap = 20 * FrameBytes;
            for (int w = 0; w < 5; w++)
            {
                cancel.ThrowIfCancellationRequested();
                int at = (clip.Frames - window - 1) * (2 * w + 1) / 10;
                byte[] a = Load(source, at + low, window + high - low, warn);
                byte[] b = Load(clip, at, window, warn);
                if (a == null || b == null) return false;
                for (int k = 0; k < scores.Length; k++)
                    for (int i = 0; i < window; i++)
                        scores[k] += Math.Min(cap, Difference(a, k + i, b, i, cap));
            }
            int best = Math.Max(0, Math.Min(scores.Length - 1, offset - low));
            for (int k = 0; k < scores.Length; k++)
                if (scores[k] < scores[best]) best = k;
            if (scores[best] > 5 * window * FrameBytes * 13) return false;
            offset = low + best;

            // Inspect the cached timeline in bounded sections. Most candidates either
            // agree throughout or differ throughout; neither warrants a transition decode.
            int count = Math.Min(clip.Frames, source.Frames - offset), weak = 0;
            bool discrepancy = false;
            int ordinaryError = scores[best] / (5 * window * FrameBytes);
            int suspect = Math.Max(4, ordinaryError + 3) * FrameBytes;
            int weakError = Math.Max(10, ordinaryError + 5) * FrameBytes;
            for (int begin = 0; begin < count; begin += 512)
            {
                cancel.ThrowIfCancellationRequested();
                int n = Math.Min(512, count - begin);
                int from = Math.Max(0, offset + begin - 1);
                int until = Math.Min(source.Frames, offset + begin + n + 1);
                byte[] a = Load(source, from, until - from, warn);
                byte[] b = Load(clip, begin, n, warn);
                if (a == null || b == null) return false;
                for (int i = 0; i < n; i++)
                {
                    int mid = offset + begin + i - from;
                    int err = Difference(a, mid, b, i, weakError);
                    if (err > suspect && mid > 0)
                        err = Math.Min(err, Difference(a, mid - 1, b, i, weakError));
                    if (err > suspect && mid + 1 < until - from)
                        err = Math.Min(err, Difference(a, mid + 1, b, i, weakError));
                    if (err > suspect) discrepancy = true;
                    if (err > weakError && ++weak > count / 3) return false;
                }
            }
            return discrepancy;
        }
    }
}
