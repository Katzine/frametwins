using System;
using System.Collections.Generic;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            private static bool RecognizedZoom(IList<byte[]> sourceFrames, IList<byte[]> clipFrames,
                string decoder, VideoItem source, double sourceStart, VideoItem clip, double clipStart, double fps,
                CancellationTokenSource deadline)
            {
                // A centered zoom-through cut shrinks the sampled source rectangle linearly
                // to its center pixel, then expands it into the next shot. Both ends of the
                // event are untransformed matching pictures supplied by the native verifier.
                int count = clipFrames.Count, half = count / 2;
                if (count != sourceFrames.Count || count % 2 == 0 || half < 3 || half > 60 ||
                    count > 2 * fps + 1 || !SamePicture(sourceFrames[0], clipFrames[0]) ||
                    !SamePicture(sourceFrames[count - 1], clipFrames[count - 1]) ||
                    !ZoomCenterIsSolid(clipFrames[half])) return false;
                // A real shot change anchors the collapse. Flat frames in unrelated
                // footage cannot nominate an expensive high-resolution verification.
                int cut = 0;
                for (int i = 0; i < PictureBytes; i++)
                    cut += Math.Abs(sourceFrames[half - 1][i] - sourceFrames[half + 1][i]);
                if (cut < PictureBytes * 15) return false;

                const int scale = 16;
                string filter = "scale=1024:640:flags=area,format=rgb24";
                double seekSource = Math.Max(0, sourceStart - .001), seekClip = Math.Max(0, clipStart - .001);
                using (var original = new FrameReader(decoder, source.Path, seekSource, fps, count, deadline, filter))
                using (var excerpt = new FrameReader(decoder, clip.Path, seekClip, fps, count, deadline,
                    filter + ",scale=64:40:flags=area"))
                {
                    var large = new byte[PictureBytes * scale * scale];
                    var measured = new byte[PictureBytes];
                    var predicted = new byte[PictureBytes];
                    for (int f = 0; f < count; f++)
                    {
                        if (!original.Read(large) || !excerpt.Read(measured)) return false;
                        int distance = Math.Abs(f - half);
                        CropZoom(large, scale, distance, half, predicted);
                        if (!SamePicture(predicted, measured) &&
                            (distance == 0 || distance * 5 >= half || !MagnifiedPicture(predicted, measured)))
                            return false;
                    }
                    return !original.Read(large) && !excerpt.Read(measured) &&
                        original.FirstIrregular == Int32.MaxValue && excerpt.FirstIrregular == Int32.MaxValue &&
                        Math.Abs(seekSource + original.FirstTime - sourceStart) <= Math.Max(.002, .15 / fps) &&
                        Math.Abs(seekClip + excerpt.FirstTime - clipStart) <= Math.Max(.002, .15 / fps);
                }
            }

            private static bool ZoomCenterIsSolid(byte[] picture)
            {
                for (int c = 0; c < 3; c++)
                {
                    long sum = 0, squares = 0;
                    for (int p = c; p < picture.Length; p += 3)
                    {
                        int v = picture[p]; sum += v; squares += v * v;
                    }
                    const int pixels = PictureBytes / 3;
                    if (squares * pixels - sum * sum > (long)pixels * pixels * 9) return false;
                }
                return true;
            }

            private static void CropZoom(byte[] large, int scale, int distance, int half, byte[] picture)
            {
                int width = FineWidth * scale, height = FineHeight * scale;
                if (distance == 0)
                {
                    int center = ((height / 2 - 1) * width + width / 2 - 1) * 3;
                    for (int c = 0; c < 3; c++)
                    {
                        int p = center + c;
                        byte average = (byte)((large[p] + large[p + 3] + large[p + 3 * width] +
                            large[p + 3 * width + 3] + 2) / 4);
                        for (int i = c; i < PictureBytes; i += 3) picture[i] = average;
                    }
                    return;
                }
                // Coordinates use units of 1/half pixel, so a partial source pixel at
                // a crop edge contributes exactly its covered area to the output pixel.
                int step = scale * distance, area = step * step;
                int left = width / 2 * (half - distance), top = height / 2 * (half - distance);
                for (int y = 0; y < FineHeight; y++)
                {
                    int y0 = top + y * step, y1 = y0 + step;
                    for (int x = 0; x < FineWidth; x++)
                    {
                        int x0 = left + x * step, x1 = x0 + step;
                        int r = 0, g = 0, b = 0;
                        for (int sy = y0 / half; sy <= (y1 - 1) / half; sy++)
                        {
                            int heightInPixel = Math.Min(y1, (sy + 1) * half) - Math.Max(y0, sy * half);
                            for (int sx = x0 / half; sx <= (x1 - 1) / half; sx++)
                            {
                                int weight = heightInPixel * (Math.Min(x1, (sx + 1) * half) - Math.Max(x0, sx * half));
                                int pixel = (sy * width + sx) * 3;
                                r += weight * large[pixel]; g += weight * large[pixel + 1]; b += weight * large[pixel + 2];
                            }
                        }
                        int output = (y * FineWidth + x) * 3;
                        picture[output] = (byte)((r + area / 2) / area);
                        picture[output + 1] = (byte)((g + area / 2) / area);
                        picture[output + 2] = (byte)((b + area / 2) / area);
                    }
                }
            }

            private static bool MagnifiedPicture(byte[] expected, byte[] actual)
            {
                // At magnifications above 5x, compression ringing around a single source
                // edge spans several output pixels. Require both small absolute error
                // and a small signed color difference in every local tile.
                int total = 0;
                for (int y = 0; y < FineHeight; y += 4)
                    for (int x = 0; x < FineWidth; x += 4)
                    {
                        int red = 0, green = 0, blue = 0, error = 0;
                        for (int dy = 0; dy < 4; dy++)
                            for (int dx = 0; dx < 4; dx++)
                            {
                                int p = ((y + dy) * FineWidth + x + dx) * 3;
                                int r = expected[p] - actual[p], g = expected[p + 1] - actual[p + 1],
                                    b = expected[p + 2] - actual[p + 2];
                                red += r; green += g; blue += b;
                                error += Math.Abs(r) + Math.Abs(g) + Math.Abs(b);
                            }
                        if (error > 16 * 3 * 15 || Math.Abs(red) + Math.Abs(green) + Math.Abs(blue) > 16 * 3 * 7)
                            return false;
                        total += error;
                    }
                return total <= PictureBytes * 3;
            }
        }
    }
}
