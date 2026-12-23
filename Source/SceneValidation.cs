using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace FrameTwins
{
    internal static partial class SceneVariantMatcher
    {
        // Check a proposed mask without building a second mask or allocating
        // the four 60-cell measurement arrays. At the true cutoff, the largest
        // omitted value must be below it and every selected value at or above it.
        // Keeping the extrema also checks exact ties and empty/full masks.
        private struct MaskCheck
        {
            private int peak, omitted, inverseMinimum;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void Add(int value, ulong bits)
            {
                int selected = -(int)(bits & 1UL);
                peak = Math.Max(peak, value);
                omitted = Math.Max(omitted, value & ~selected);
                // 510 is the largest possible signed exposure-corrected distance.
                inverseMinimum = Math.Max(inverseMinimum, (511 - value) & selected);
            }

            internal bool Valid(int floor)
            {
                int threshold = Math.Max(floor, peak / 5);
                return omitted < threshold && 511 - inverseMinimum >= threshold;
            }
        }

        private struct ChannelTotals
        {
            internal int R, G, B;
            internal ChannelTotals(byte[] rgb, int start)
            {
                int r = 0, g = 0, b = 0;
                for (int y = 1; y < Height - 1; y++)
                    for (int pos = start + 3 * (y * Width + 1), end = pos + 3 * (Width - 2); pos < end; pos += 3)
                    {
                        r += rgb[pos]; g += rgb[pos + 1]; b += rgb[pos + 2];
                    }
                R = r; G = g; B = b;
            }
        }

        private static bool ValidateFrame(byte[] rgb, int start, int history, ChannelTotals now,
            ChannelTotals last, ChannelTotals earlier, byte[] data, int offset)
        {
            ulong f = BitConverter.ToUInt64(data, offset), s = BitConverter.ToUInt64(data, offset + 8);
            ulong x = BitConverter.ToUInt64(data, offset + 16), y = BitConverter.ToUInt64(data, offset + 24);
            if (((f | s | x | y) >> Cells) != 0 ||
                Count(f) != data[offset + 32] || Count(s) != data[offset + 33] ||
                Count(x) + Count(y) != data[offset + 34] ||
                now.R / Cells != data[offset + 35] || now.G / Cells != data[offset + 36] ||
                now.B / Cells != data[offset + 37]) return false;

            int fr = (now.R - last.R) / Cells, fg = (now.G - last.G) / Cells, fb = (now.B - last.B) / Cells;
            int sr = (now.R - earlier.R) / Cells, sg = (now.G - earlier.G) / Cells, sb = (now.B - earlier.B) / Cells;
            int fastBack = history > 0 ? Bytes : 0, slowBack = history * Bytes;
            MaskCheck fast = new MaskCheck(), slow = new MaskCheck(), horizontal = new MaskCheck(), vertical = new MaskCheck();
            for (int row = 1; row < Height - 1; row++)
                for (int p = start + 3 * (row * Width + 1), end = p + 3 * (Width - 2); p < end; p += 3)
                {
                    fast.Add(ColorDifference(rgb, p, rgb, p - fastBack, fr, fg, fb), f);
                    slow.Add(ColorDifference(rgb, p, rgb, p - slowBack, sr, sg, sb), s);
                    horizontal.Add(ColorDifference(rgb, p, rgb, p - 3, 0, 0, 0), x);
                    vertical.Add(ColorDifference(rgb, p, rgb, p - Width * 3, 0, 0, 0), y);
                    f >>= 1; s >>= 1; x >>= 1; y >>= 1;
                }
            return fast.Valid(5) && slow.Valid(5) && horizontal.Valid(7) && vertical.Valid(7);
        }

        private static bool ValidateBatch(byte[] pixels, byte[] age, byte[] data, int count, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (count < 1 || count > SceneWorker.Capacity || pixels.Length < count * Bytes ||
                age.Length < count || data.Length < count * DescriptorBytes) return false;
            const int block = 1024;
            var options = new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) };
            return Parallel.For(0, (count + block - 1) / block, options, (part, state) =>
            {
                // Include enough history for the first frame of a validation block.
                int first = part * block, end = Math.Min(count, first + block);
                var totals = new ChannelTotals[Rate + 1];
                for (int i = Math.Max(0, first - Rate); i < end; i++)
                {
                    if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                    ChannelTotals now = new ChannelTotals(pixels, i * Bytes);
                    totals[i % totals.Length] = now;
                    if (i < first) continue;
                    int back = age[i];
                    if (back > i || back > Rate || (back != 0 && back != Math.Min(Rate, age[i - 1] + 1)) ||
                        !ValidateFrame(pixels, i * Bytes, back, now, totals[(back == 0 ? i : i - 1) % totals.Length],
                            totals[(i - back) % totals.Length], data, i * DescriptorBytes))
                    {
                        state.Stop();
                        return;
                    }
                }
            }).IsCompleted;
        }
    }
}
