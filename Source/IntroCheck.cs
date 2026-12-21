using System;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            // A sampled match can nominate a length tie, but must not hide a
            // separate shot. Inspect the edges first, then any suspect cuts.
            internal bool CheckTitlePadding(VideoItem video, VideoItem other, BodyMatch body, double shift,
                CancellationToken cancel, Action<string> warn)
            {
                double fps = video.FrameRate;
                double start = body.Start + shift, end = shift + other.Duration;
                if (!(fps >= 12 && fps <= 120 && start <= 60 && end <= video.Duration &&
                    video.Duration - end <= 9) || video.ToolVersion == null || other.ToolVersion == null) return false;
                try
                {
                    using (var file = Hold(video, cancel))
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                    {
                        limit.CancelAfter(IdleMilliseconds);
                        var opening = ReadEdge(video, 0, (int)Math.Ceiling(start * fps), false, limit);
                        if (opening == null) return false;
                        int extra = (int)Math.Round((video.Duration - end) * fps);
                        EdgeFrame[] ending = extra == 0 ? new EdgeFrame[0] : ReadEdge(video, end, extra, true, limit);
                        if (ending == null) return false;
                        if (!OnlyPadding(opening, ending, fps, cancel)) return false;
                        if (body.CutSamples.Length == 0) return true;
                        using (var otherFile = Hold(other, cancel))
                            return CheckBodyCuts(video, other, shift, body.CutSamples, limit);
                    }
                }
                catch (Exception ex)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!Recoverable(ex)) throw;
                    warnings.Report(video, other, (int)Math.Round(shift * Rate), ex, warn);
                    return false;
                }
            }

            private EdgeFrame[] ReadEdge(VideoItem video, double seek, int count, bool toEnd, CancellationTokenSource limit)
            {
                var pictures = new EdgeFrame[count];
                var rgb = new byte[PictureBytes];
                using (var reader = new FrameReader(decoder, video.Path, seek, video.FrameRate, count + (toEnd ? 1 : 0), limit))
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (!reader.Read(rgb)) return null;
                        pictures[i] = new EdgeFrame(rgb);
                    }
                    if (reader.Read(rgb) || reader.FirstIrregular != Int32.MaxValue ||
                        Math.Abs(reader.FirstTime) > 1.0 / video.FrameRate + .003) return null;
                }
                return pictures;
            }

            private sealed class EdgeFrame
            {
                private const int Pixels = FineWidth * FineHeight;
                private readonly byte[] y = new byte[Pixels];
                private readonly double mean, r, g, b;
                internal readonly double Detail, Color, Coherence;

                internal EdgeFrame(byte[] rgb)
                {
                    long sum = 0, square = 0, red = 0, green = 0, blue = 0, color = 0;
                    for (int i = 0, p = 0; i < Pixels; i++, p += 3)
                    {
                        int u = rgb[p], v = rgb[p + 1], w = rgb[p + 2];
                        red += u; green += v; blue += w;
                        color += Math.Max(u, Math.Max(v, w)) - Math.Min(u, Math.Min(v, w));
                        int luma = y[i] = (byte)((77 * u + 150 * v + 29 * w + 128) >> 8);
                        sum += luma; square += luma * luma;
                    }
                    mean = (double)sum / Pixels;
                    r = (double)red / Pixels; g = (double)green / Pixels; b = (double)blue / Pixels;
                    Color = (double)color / Pixels;
                    Detail = Math.Sqrt(Math.Max(0, (double)square / Pixels - mean * mean));
                    if (Detail < 4) return;
                    double neighbors = 0;
                    for (int i = 0; i < Pixels; i++)
                    {
                        if (i % FineWidth != 0) neighbors += (y[i] - mean) * (y[i - 1] - mean);
                        if (i >= FineWidth) neighbors += (y[i] - mean) * (y[i - FineWidth] - mean);
                    }
                    Coherence = neighbors / ((2 * Pixels - FineWidth - FineHeight) * Detail * Detail);
                }

                internal bool SameSlate(EdgeFrame other)
                {
                    return Detail < 4 && other.Detail < 4 && Math.Abs(r - other.r) < 10 &&
                        Math.Abs(g - other.g) < 10 && Math.Abs(b - other.b) < 10;
                }

                internal bool Held(EdgeFrame other)
                {
                    if (other.Detail < 4) return false;
                    int product = 0;
                    for (int i = 0; i < Pixels; i++) product += y[i] * other.y[i];
                    double similarity = ((double)product / Pixels - mean * other.mean) / (Detail * other.Detail);
                    return similarity > (Detail < 12 ? .93 : .98);
                }

                internal bool StaticNoise
                {
                    get { return Color < 7 && (Coherence < .68 || (Detail < 14 && mean < 16)); }
                }
            }

            private static bool OnlyPadding(EdgeFrame[] opening, EdgeFrame[] ending, double fps, CancellationToken cancel)
            {
                int gap = (int)Math.Round(fps / 4);
                // A recording may return to the same solid slate through a burst
                // of monochrome static. Do not allow that exception on ordinary cuts.
                // Matching plain black frames alone are common in unrelated edits.
                bool slate = ending.Length >= gap && opening[0].Color >= 24 &&
                    opening[0].SameSlate(ending[ending.Length - 1]);
                for (int i = 1; slate && i < gap; i++)
                    slate = opening[0].SameSlate(opening[i]) && opening[0].SameSlate(ending[ending.Length - 1 - i]);
                for (int i = 0; i < opening.Length; i++)
                {
                    if ((i & 63) == 0) cancel.ThrowIfCancellationRequested();
                    var current = opening[i];
                    if (current.Detail < 4 || (i >= gap && current.Held(opening[i - gap])) ||
                        (i + gap < opening.Length && current.Held(opening[i + gap]))) continue;
                    if (slate && current.StaticNoise) continue;
                    // The sampled boundary can round up by a quarter second.
                    if (i < opening.Length - gap || !slate) return false;
                }
                for (int i = 0; i < ending.Length; i++)
                {
                    var current = ending[i];
                    if (current.Detail < 4) continue;
                    if (!slate || i < ending.Length - 1.5 * fps) return false;
                    if (current.StaticNoise) continue;
                    // Only an isolated disruption surrounded by noise, or a
                    // single mixed frame cutting from noise back to the slate.
                    if (i == 0 || i + 1 >= ending.Length || !ending[i-1].StaticNoise ||
                        !((current.Color < 7 && ending[i+1].StaticNoise) ||
                          (current.Coherence < .5 && ending[i+1].SameSlate(opening[0])))) return false;
                }
                return true;
            }
        }
    }
}
