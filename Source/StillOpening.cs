using System;
using System.Collections.Generic;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            // Some edits hold the same two stills for different lengths around a dip to
            // black. Require both actual stills in the source, in the same order. An
            // earlier source anchor is only valid if every picture from there to the
            // aligned clip is also explained by that still fading out.
            private static bool RecognizedStillOpening(TransitionRun run, double fps)
            {
                int count = run.Clips.Count;
                if (run.Begin != 0 || count < 10 || count > fps * 5 || count != run.Sources.Count ||
                    run.PrecedingSources.Count < 3 || run.NextSource == null || run.NextClip == null ||
                    !SamePicture(run.NextSource, run.NextClip)) return false;
                int black = 0;
                for (; black < count; black++)
                    if (BlackPicture(run.Clips[black]) && BlackPicture(run.Sources[black])) break;
                if (black < 5 || count - black < 5) return false;

                var source = new List<byte[]>(run.PrecedingSources);
                source.AddRange(run.Sources);
                source.Add(run.NextSource);
                var clip = new List<byte[]>(run.Clips) { run.NextClip };
                int cut = black + run.PrecedingSources.Count;
                return DistinctStills(source[0], run.NextSource) && DistinctStills(clip[0], run.NextClip) &&
                    SameOpeningStill(source[0], clip[0]) &&
                    StillToBlack(source, 0, cut) && StillToBlack(source, source.Count - 1, cut) &&
                    StillToBlack(clip, 0, black) && StillToBlack(clip, clip.Count - 1, black);
            }

            private static bool DistinctStills(byte[] first, byte[] last)
            {
                double x = 0, y = 0, xx = 0, yy = 0, xy = 0;
                for (int p = 0; p < PictureBytes; p += 3)
                {
                    double a = StillLuma(first, p), b = StillLuma(last, p);
                    x += a; y += b; xx += a * a; yy += b * b; xy += a * b;
                }
                const int n = PictureBytes / 3;
                xx -= x * x / n; yy -= y * y / n; xy -= x * y / n;
                return xx > 225 * n && yy > 225 * n && xy * xy < .81 * xx * yy;
            }

            private static double StillLuma(byte[] rgb, int p)
            {
                return .299 * rgb[p] + .587 * rgb[p + 1] + .114 * rgb[p + 2];
            }

            // One monotone luminance curve and one saturation multiplier for the entire
            // first still. No per-region fitting, hue changes, or geometric adjustment.
            private static bool SameOpeningStill(byte[] source, byte[] clip)
            {
                double dot = 0, energy = 0;
                for (int p = 0; p < PictureBytes; p += 3)
                {
                    double a = StillLuma(source, p), b = StillLuma(clip, p);
                    for (int c = 0; c < 3; c++)
                    {
                        double chroma = source[p + c] - a;
                        dot += chroma * (clip[p + c] - b);
                        energy += chroma * chroma;
                    }
                }
                double saturation = energy > PictureBytes ? dot / energy : 1;
                if (saturation < .8 || saturation > 1.2) return false;
                foreach (double gamma in new[] { 1, .9, 1.1, .8, 1.2, 1.3, 1.4 })
                    if (OpeningToneMatches(source, clip, gamma, saturation)) return true;
                return false;
            }

            private static bool OpeningToneMatches(byte[] source, byte[] clip, double gamma, double saturation)
            {
                double total = 0;
                for (int y = 0; y < FineHeight; y += 4)
                    for (int x = 0; x < FineWidth; x += 4)
                    {
                        double tile = 0;
                        for (int j = 0; j < 4; j++)
                        {
                            int p = ((y + j) * FineWidth + x) * 3;
                            for (int end = p + 12; p < end; p += 3)
                            {
                                double luma = StillLuma(source, p);
                                double tone = 255 * Math.Pow(luma / 255, gamma);
                                for (int c = p; c < p + 3; c++)
                                {
                                    double predicted = tone + saturation * (source[c] - luma);
                                    double error = Math.Abs(Math.Min(255, Math.Max(0, predicted)) - clip[c]);
                                    if (error > 18) return false;
                                    tile += error;
                                }
                            }
                        }
                        if (tile > 6 * 48) return false;
                        total += tile;
                    }
                return total <= 3 * PictureBytes;
            }

            // Traverse both ramps toward black. Each frame must be the same still, under
            // a single decreasing exposure. An inserted shot or moving detail breaks it.
            private static bool StillToBlack(List<byte[]> frames, int start, int black)
            {
                int step = start < black ? 1 : -1, middle = 0;
                double lowest = 1;
                for (int i = start + step; i != black + step; i += step)
                {
                    double gain;
                    if (!EncodedBlackFade(frames[start], frames[i], out gain)) return false;
                    if (gain > lowest + .025 || gain < lowest - .25) return false;
                    if (gain > .15 && gain < .9) middle++;
                    lowest = Math.Min(lowest, gain);
                }
                return middle >= 3 && lowest == 0;
            }
        }
    }
}
