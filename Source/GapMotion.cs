using System;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            private const int GapPixels = 96 * 54;

            // The two candidate ranges have already survived the scene and edge
            // filters. Decode only the uncertain interval and two short anchors.
            internal bool CheckSceneGap(VideoItem source, VideoItem clip, PartialPair seed, double shift,
                CancellationToken cancel, Action<string> warn)
            {
                var other = seed.PendingCompanion;
                if (source.ExternalMediaDependencies || clip.ExternalMediaDependencies ||
                    source.ToolVersion == null || clip.ToolVersion == null ||
                    !seed.IsSceneVariant || other == null || seed.CompanionRange != null ||
                    Math.Abs(SourceClipShift(other, source) - shift) > .001) return false;
                double a = seed.A == clip ? seed.StartA : seed.StartB;
                double b = other.A == clip ? other.StartA : other.StartB;
                double from = a < b ? a + seed.Seconds : b + other.Seconds;
                double until = Math.Max(a, b);
                const double padding = .75;
                double seek = from - padding, span = until - from + 2 * padding;
                double fps = clip.FrameRate;
                // Only compare steady, matching cadences. Never retime a cut
                // independently or interpolate a picture to rescue disagreement.
                if (!(until - from >= 1 && until - from <= 5 && fps >= 12 && fps <= 120 &&
                    Math.Abs(source.FrameRate - fps) * span < .1 && seek >= 0 && seek + shift >= 0 &&
                    seek + span <= clip.Duration && seek + shift + span <= source.Duration)) return false;
                int count = (int)Math.Ceiling(span * fps);
                try
                {
                    using (var clipFile = Hold(clip, cancel))
                    using (var sourceFile = Hold(source, cancel))
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                    {
                        deadline.CancelAfter(IdleMilliseconds);
                        double first;
                        var target = ReadGap(clip, seek, count, deadline, out first);
                        if (target == null) return false;
                        double sourceFirst;
                        var original = ReadGap(source, seek + shift, count, deadline, out sourceFirst);
                        if (original == null || Math.Abs(sourceFirst - first) > 1.0 / fps + .003) return false;
                        int begin = (int)Math.Round((padding - first) * fps);
                        int end = (int)Math.Round((padding + until - from - first) * fps);
                        return GapMotionMatches(original, target, fps, begin, end, cancel);
                    }
                }
                catch (Exception ex)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!Recoverable(ex)) throw;
                    warnings.Report(source, clip, (int)Math.Round(shift * Rate), ex, warn);
                    return false;
                }
            }

            private byte[][] ReadGap(VideoItem video, double seek, int count, CancellationTokenSource deadline,
                out double first)
            {
                first = 0;
                var pictures = new byte[count][];
                var rgb = new byte[GapPixels * 3];
                using (var reader = new FrameReader(decoder, video.Path, seek, video.FrameRate, count,
                    deadline, "scale=96:54:flags=area"))
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (!reader.Read(rgb)) return null;
                        var row = pictures[i] = new byte[GapPixels];
                        for (int p = 0, j = 0; p < GapPixels; p++, j += 3)
                            row[p] = (byte)((77 * rgb[j] + 150 * rgb[j + 1] + 29 * rgb[j + 2] + 128) >> 8);
                    }
                    // Read to EOF to validate the decoder, timestamps and frame count.
                    if (reader.Read(rgb) || reader.FirstIrregular != Int32.MaxValue ||
                        Math.Abs(reader.FirstTime) > 1.0 / video.FrameRate + .003) return null;
                    first = reader.FirstTime;
                    return pictures;
                }
            }

            // Normalized correlation of luma or signed frame differences. Remove
            // exposure shifts, and reject near-constant images and weak motion.
            private static double GapScore(byte[][] source, int x, byte[][] clip, int y, int step)
            {
                var left = source[x];
                var right = clip[y];
                var laterLeft = source[x + step];
                var laterRight = clip[y + step];
                int sx = 0, sy = 0, xx = 0, yy = 0, xy = 0;
                for (int i = 0; i < GapPixels; i++)
                {
                    int u = step == 0 ? left[i] : laterLeft[i] - left[i];
                    int v = step == 0 ? right[i] : laterRight[i] - right[i];
                    sx += u; sy += v; xx += u * u; yy += v * v; xy += u * v;
                }
                double vx = xx - (double)sx * sx / GapPixels, vy = yy - (double)sy * sy / GapPixels;
                double floor = step == 0 ? 16 : step == 1 ? .25 : 2.25;
                if (Math.Min(vx, vy) < floor * GapPixels) return 0;
                return (xy - (double)sx * sy / GapPixels) / Math.Sqrt(vx * vy);
            }

            internal static bool GapMotionMatches(byte[][] source, byte[][] clip, double fps, int from, int until,
                CancellationToken cancel)
            {
                if (!(fps >= 12 && fps <= 120) || from < 0 || until > clip.Length || from >= until) return false;
                int pad = (int)Math.Round(.20 * fps), lag = (int)Math.Round(.10 * fps);
                int radius = (int)Math.Ceiling(.15 * fps), control = (int)Math.Round(.35 * fps);
                int window = (int)Math.Round(fps * .25);
                int first = from - pad, end = until + pad;
                if (first < Math.Max(radius, control) || end + lag + radius > source.Length ||
                    end + lag + control > clip.Length) return false;
                // Fit one fixed sub-sample correction across the gap and both anchors.
                int best = 0, stride = Math.Max(1, (int)Math.Round(fps / 15));
                double peak = Double.NegativeInfinity;
                for (int shift = -radius; shift <= radius; shift++)
                {
                    cancel.ThrowIfCancellationRequested();
                    double score = 0;
                    for (int i = first; i < end; i += stride)
                        score += GapScore(source, i + shift, clip, i, lag);
                    if (score > peak) { best = shift; peak = score; }
                }
                // Every quarter second must independently agree, including motion
                // relative to the same scene played early and late. Check adjacent
                // frames too so a brief replacement cannot hide in the average.
                // An optimum at the search boundary may indicate a larger
                // timing change. Do not extrapolate a match outside the search.
                if (Math.Abs(best) == radius) return false;
                var scores = new double[window];
                var gains = new double[window];
                double sum = 0, gain = 0;
                for (int i = first; i < end; i++)
                {
                    if ((i & 15) == 0) cancel.ThrowIfCancellationRequested();
                    int x = i + best, slot = (i - first) % window;
                    double motion = GapScore(source, x, clip, i, lag);
                    if (motion < .30 || GapScore(source, x, clip, i, 0) < .70 ||
                        GapScore(source, x, clip, i, 1) < .15) return false;
                    // Use two distances on each side. A single mistimed sample
                    // can coincide with the next cycle of a periodic movement.
                    double shifted = .25 * (GapScore(source, x, clip, i - control, lag) +
                        GapScore(source, x, clip, i + control, lag) +
                        GapScore(source, x, clip, i - window, lag) +
                        GapScore(source, x, clip, i + window, lag));
                    sum += motion - scores[slot];
                    gain += motion - shifted - gains[slot];
                    scores[slot] = motion;
                    gains[slot] = motion - shifted;
                    if (i - first + 1 >= window && (sum < .45 * window || gain < .12 * window)) return false;
                }
                return true;
            }
        }
    }
}
