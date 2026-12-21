using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // A short, internally consistent shot can disappear into a 20-second
        // average. A one-sided cut in the 4 Hz samples is only a reason to
        // look closer. It can also be an ordinary pan or a shared transition.
        // Both signs use the shorter copy's clock. Negative means the longer
        // copy appears to cut, positive means the shorter one does.
        internal static int[] FindBodyCuts(byte[] longer, byte[] shorter, int shift, int start, int end,
            CancellationToken cancel)
        {
            var cuts = new List<int>();
            var a = ShotChanges(longer, shift, start, end, cancel);
            var b = ShotChanges(shorter, 0, start, end, cancel);
            for (int i = start + 3; i < end - 2; i++)
            {
                if ((i & 63) == 0) cancel.ThrowIfCancellationRequested();
                if (SuspectCut(longer, shift, shorter, 0, a, b, i, start, end)) cuts.Add(-i);
                if (SuspectCut(shorter, 0, longer, shift, b, a, i, start, end)) cuts.Add(i);
            }
            return cuts.ToArray();
        }

        private static double[] ShotChanges(byte[] frames, int offset, int start, int end, CancellationToken cancel)
        {
            var score = new double[end];
            for (int i = start + 1; i < end; i++)
            {
                if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                score[i] = BodyCorrelation(frames, i + offset, frames, i + offset - 1, 0);
            }
            return score;
        }

        private static bool SuspectCut(byte[] cut, int x, byte[] other, int y, double[] a, double[] b,
            int i, int start, int end)
        {
            if (a[i] >= .40) return false;
            for (int j = i - 2; j <= i + 2; j++)
                if (b[j] <= .60) return false;
            if (BodyDetail(cut, i + x) <= 12 || BodyDetail(cut, i + x - 1) <= 12) return false;
            double change, unused;
            BodyCorrelation(cut, i + x, other, i + y, 1, out change, out unused);
            if (change <= 14) return false;

            // One second immediately before or after the cut must hold
            // together, yet fail to align at every nearby timing offset.
            for (int first = i - Rate; first <= i; first += Rate)
            {
                if (first - 2 < start || first + Rate + 2 > end) continue;
                bool stable = true;
                for (int j = first + 1; j < first + Rate; j++)
                    if (a[j] <= .80) { stable = false; break; }
                if (!stable) continue;
                bool aligned = false;
                for (int delta = -2; delta <= 2; delta++)
                {
                    double sum = 0;
                    for (int j = first; j < first + Rate; j++)
                        sum += BodyCorrelation(cut, j + x, other, j + y + delta, 0);
                    if (sum >= .55 * Rate) { aligned = true; break; }
                }
                if (!aligned) return true;
            }
            return false;
        }

        private const int CutPixels = 64 * 48;

        // Correlation across one native frame boundary. Near-blank pictures
        // cannot establish stable footage on either side.
        private static double AcrossCut(byte[] data, int frame, int minDetail)
        {
            int sumA = 0, sumB = 0, aa = 0, bb = 0, ab = 0;
            for (int p = frame * CutPixels, end = p + CutPixels; p < end; p++)
            {
                int a = data[p - CutPixels], b = data[p];
                sumA += a; sumB += b; aa += a * a; bb += b * b; ab += a * b;
            }
            double va = aa - (double)sumA * sumA / CutPixels;
            double vb = bb - (double)sumB * sumB / CutPixels;
            if (Math.Min(va, vb) <= minDetail * minDetail * CutPixels) return Double.NaN;
            return (ab - (double)sumA * sumB / CutPixels) / Math.Sqrt(va * vb);
        }

        internal static bool ConfirmBodyCut(byte[] cut, int cutCenter, double cutFps,
            byte[] other, int otherCenter, double otherFps)
        {
            if (!(cutFps >= 12 && cutFps <= 120 && otherFps >= 12 && otherFps <= 120)) return false;
            int radius = (int)Math.Round(cutFps / 6);
            if (cutCenter - radius < 3 || cutCenter + radius + 2 >= cut.Length / CutPixels) return false;
            int at = -1;
            double lowest = .35;
            for (int i = cutCenter - radius; i <= cutCenter + radius; i++)
            {
                double score = AcrossCut(cut, i, 12);
                if (score < lowest) { lowest = score; at = i; }
            }
            if (at < 0) return false;
            for (int i = at - 2; i <= at + 2; i++)
                if (i != at && !(AcrossCut(cut, i, 4) > .60)) return false;

            // Project by time, not by frame number. A similar cut within
            // three quarters of a second can be the same edit on a different
            // cadence. Continuous pictures throughout that span are required.
            int center = otherCenter + (int)Math.Round((at - cutCenter) * otherFps / cutFps);
            int span = (int)Math.Ceiling(.75 * otherFps);
            if (center - span < 1 || center + span >= other.Length / CutPixels) return false;
            for (int i = center - span; i <= center + span; i++)
                if (!(AcrossCut(other, i, 4) > .65)) return false;
            return true;
        }

        private sealed partial class ClipTimingChecks
        {
            private const double CutPadding = 1.25;

            private bool CheckBodyCuts(VideoItem longer, VideoItem shorter, double shift, int[] samples,
                CancellationTokenSource limit)
            {
                double a = (double)longer.Width / longer.Height, b = (double)shorter.Width / shorter.Height;
                foreach (int sample in samples)
                {
                    double time = Math.Abs(sample) / (double)Rate;
                    // A partial window at an outer edge cannot be evidence of
                    // an interior shot. Leave it to the existing edge checks.
                    if (time < CutPadding || time + CutPadding > shorter.Duration ||
                        time + shift + CutPadding > longer.Duration) continue;
                    int first, second;
                    var left = ReadCut(longer, time + shift, b / a, limit, out first);
                    if (left == null) return false;
                    var right = ReadCut(shorter, time, a / b, limit, out second);
                    if (right == null) return false;
                    bool different = sample < 0
                        ? ConfirmBodyCut(left, first, longer.FrameRate, right, second, shorter.FrameRate)
                        : ConfirmBodyCut(right, second, shorter.FrameRate, left, first, longer.FrameRate);
                    if (different) return false;
                }
                return true;
            }

            private byte[] ReadCut(VideoItem video, double time, double fraction, CancellationTokenSource limit,
                out int center)
            {
                center = 0;
                double fps = video.FrameRate;
                if (!(fps >= 12 && fps <= 120)) return null;
                // Use the same fixed central crop as the coarse comparison.
                string crop = fraction < .98
                    ? "crop=iw*" + fraction.ToString("0.########", CultureInfo.InvariantCulture) + ":ih," : "";
                int count = (int)Math.Ceiling(2 * CutPadding * fps);
                var gray = new byte[CutPixels];
                var data = new byte[count * CutPixels];
                // The deadline is for stalled decoding, not cumulative time
                // spent on separate successful seeks.
                if (limit.IsCancellationRequested) throw new IOException("The frame timing check was interrupted.");
                limit.CancelAfter(IdleMilliseconds);
                using (var reader = new FrameReader(decoder, video.Path, time - CutPadding, fps, count, limit,
                    crop + "scale=64:48:flags=area,format=gray", true))
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (!reader.Read(gray)) return null;
                        Buffer.BlockCopy(gray, 0, data, i * CutPixels, CutPixels);
                    }
                    if (reader.Read(gray) || reader.FirstIrregular != Int32.MaxValue ||
                        Math.Abs(reader.FirstTime) > 1.0 / fps + .003) return null;
                    center = (int)Math.Round((CutPadding - reader.FirstTime) * fps);
                }
                return data;
            }
        }
    }
}
