using System;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private const int DetailRate = 12, DetailPixels = 96 * 54;

        private sealed partial class ClipTimingChecks
        {
            internal bool UnrelatedVariant(PartialPair pair, CancellationToken cancel, Action<string> warn)
            {
                if (pair.A.ToolVersion == null || pair.B.ToolVersion == null ||
                    pair.A.ExternalMediaDependencies || pair.B.ExternalMediaDependencies) return false;
                int count = (int)Math.Round(pair.Seconds * DetailRate);
                if (count < 4 * DetailRate || count > 12 * DetailRate) return false;
                try
                {
                    using (var a = Hold(pair.A, cancel))
                    using (var b = Hold(pair.B, cancel))
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                    {
                        var left = VariantSamples(pair.A, pair.StartA, count, limit, cancel);
                        if (left == null) return false;
                        var right = VariantSamples(pair.B, pair.StartB, count, limit, cancel);
                        return RejectUnrelatedVariant(left, right, cancel);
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

            private byte[] VariantSamples(VideoItem video, double start, int count,
                CancellationTokenSource limit, CancellationToken cancel)
            {
                limit.CancelAfter(IdleMilliseconds);
                using (var reader = new FrameReader(decoder, video.Path, start, DetailRate, count, limit,
                    "fps=12,scale=96:54:flags=area,format=gray", true))
                {
                    var result = new byte[count * DetailPixels];
                    var frame = new byte[DetailPixels];
                    for (int i = 0; i < count; i++)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (!reader.Read(frame)) return null;
                        Buffer.BlockCopy(frame, 0, result, i * DetailPixels, DetailPixels);
                    }
                    if (reader.Read(frame) || reader.FirstIrregular != Int32.MaxValue ||
                        Math.Abs(reader.FirstTime) > 1.0 / DetailRate + .003) return null;
                    return result;
                }
            }
        }

        // A veto needs disagreement in both the pictures and the movement.
        // Search a quarter second either way for sampling / frame-rate skew.
        internal static bool RejectUnrelatedVariant(byte[] a, byte[] b, CancellationToken cancel)
        {
            if (a == null || b == null || a.Length != b.Length || a.Length % DetailPixels != 0) return false;
            int count = a.Length / DetailPixels;
            if (count < 4 * DetailRate || count > 12 * DetailRate) return false;
            for (int shift = -DetailRate / 4; shift <= DetailRate / 4; shift++)
            {
                cancel.ThrowIfCancellationRequested();
                if (!Disagree(a, b, count, shift, 0) ||
                    !Disagree(a, b, count, shift, DetailRate / 4) ||
                    !Disagree(a, b, count, shift, DetailRate) ||
                    !Disagree(a, b, count, shift, DetailRate / 4, true)) return false;
            }
            return true;
        }

        // Normalize away brightness and contrast. Signed frame differences
        // at two time scales isolate movement from a changed background.
        // Preserve even a local stretch of agreement, or insufficient detail.
        private static bool Disagree(byte[] a, byte[] b, int count, int shift, int lag, bool magnitude = false)
        {
            int first = Math.Max(0, -shift) + lag, end = Math.Min(count, count - shift);
            int delta = lag * DetailPixels, usable = 0;
            int minimum = (lag == 0 ? 36 : magnitude ? 1 : 4) * DetailPixels;
            double localLimit = lag == 0 ? .50 : magnitude ? .40 : .32;
            double meanLimit = lag == 0 ? .30 : magnitude ? .23 : .135;
            var recent = new double[DetailRate];
            double total = 0, window = 0;
            for (int i = first; i < end; i++)
            {
                int p = i * DetailPixels, q = (i + shift) * DetailPixels;
                int x = 0, y = 0, xx = 0, yy = 0, xy = 0;
                for (int k = 0; k < DetailPixels; k++, p++, q++)
                {
                    int u = a[p], v = b[q];
                    if (delta != 0) { u -= a[p - delta]; v -= b[q - delta]; }
                    // A light costume replaced by a dark one can reverse the
                    // sign of the same moving contour in part of the picture.
                    if (magnitude) { u = Math.Abs(u); v = Math.Abs(v); }
                    x += u; y += v; xx += u * u; yy += v * v; xy += u * v;
                }
                double va = xx - (double)x * x / DetailPixels;
                double vb = yy - (double)y * y / DetailPixels;
                double score = 0;
                if (va >= minimum && vb >= minimum)
                {
                    score = (xy - (double)x * y / DetailPixels) / Math.Sqrt(va * vb);
                    total += score;
                    usable++;
                }
                int slot = i % DetailRate;
                window += score - recent[slot];
                recent[slot] = score;
                if (Math.Abs(window) >= DetailRate * localLimit) return false;
            }
            return usable >= (end - first) * (lag == 0 ? .55 : .40) &&
                Math.Abs(total) < usable * meanLimit;
        }
    }
}
