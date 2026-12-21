using System;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            // A mild grade can exceed the literal RGB limits everywhere. Only
            // accept a single brightness offset and a single saturation factor
            // for two complete, synchronized streams. No local or per-shot fits.
            private sealed class GradeVerification
            {
                private const int Training = 12;
                internal const int MinimumFrames = 2 * Training;
                private byte[][] sources = new byte[Training][], clips = new byte[Training][];
                private readonly int[] correction = new int[511];
                private readonly sbyte[] prior = new sbyte[PictureBytes];
                private int received, checkedFrames;
                private long before, after;

                internal bool Add(byte[] source, byte[] clip)
                {
                    if (received >= Training) return Verify(source, clip);
                    sources[received] = (byte[])source.Clone();
                    clips[received] = (byte[])clip.Clone();
                    if (++received < Training) return true;
                    if (!Fit()) return false;
                    // The calibration pictures must pass every test as well.
                    for (int i = 0; i < Training; i++)
                        if (!Verify(sources[i], clips[i])) return false;
                    sources = clips = null;
                    return true;
                }

                private static int Luma(byte[] rgb, int p)
                {
                    return (77 * rgb[p] + 150 * rgb[p + 1] + 29 * rgb[p + 2] + 128) >> 8;
                }

                private bool Fit()
                {
                    // Least squares on (clip - source) = bias + slope * (channel - luma).
                    double x = 0, y = 0, xx = 0, xy = 0, light = 0, light2 = 0;
                    for (int n = 0; n < Training; n++)
                    {
                        byte[] a = sources[n], b = clips[n];
                        for (int p = 0; p < PictureBytes; p += 3)
                        {
                            int luma = Luma(a, p);
                            light += luma; light2 += luma * luma;
                            for (int c = p; c < p + 3; c++)
                            {
                                int chroma = a[c] - luma, change = b[c] - a[c];
                                x += chroma; y += change;
                                xx += chroma * chroma; xy += chroma * change;
                            }
                        }
                    }
                    const int samples = Training * PictureBytes, pixels = samples / 3;
                    double variance = xx - x * x / samples;
                    // Avoid fitting uniform, dark or nearly monochrome title cards.
                    if (variance < 8 * 8 * samples || light2 - light * light / pixels < 16 * 16 * pixels)
                        return false;
                    double slope = (xy - x * y / samples) / variance;
                    double bias = (y - slope * x) / samples;
                    if (Math.Abs(slope) > .15 || Math.Abs(bias) > 12) return false;
                    for (int c = -255; c <= 255; c++)
                        correction[c + 255] = (int)Math.Round(bias + c * slope);
                    return true;
                }

                private bool Verify(byte[] a, byte[] b)
                {
                    if (MatchScores.Enabled && a.Length == PictureBytes && b.Length == PictureBytes &&
                        correction.Length == 511 && prior.Length == PictureBytes)
                    {
                        if (MatchScores.Grade(ref a[0], ref b[0], ref correction[0], ref prior[0],
                            ref before, ref after) == 0) return false;
                        checkedFrames++;
                        return true;
                    }
                    // Keep tighter limits than SamePicture and check the change
                    // between consecutive frames. Do not clamp away lost detail.
                    int total = 0, motion = 0, original = 0;
                    for (int y = 0; y < FineHeight; y += 4)
                        for (int x = 0; x < FineWidth; x += 4)
                        {
                            int tile = 0, delta = 0;
                            for (int row = 0; row < 4; row++)
                            {
                                int p = ((y + row) * FineWidth + x) * 3;
                                for (int end = p + 12; p < end; p += 3)
                                {
                                    int luma = Luma(a, p);
                                    for (int c = p; c < p + 3; c++)
                                    {
                                        int raw = a[c] - b[c];
                                        int residual = raw + correction[255 + a[c] - luma];
                                        if (Math.Abs(residual) > 32) return false;
                                        original += Math.Abs(raw);
                                        tile += Math.Abs(residual);
                                        delta += Math.Abs(residual - prior[c]);
                                        prior[c] = (sbyte)residual;
                                    }
                                }
                            }
                            if (tile > 7 * 48 || delta > 8 * 48) return false;
                            total += tile; motion += delta;
                        }
                    if (total > 3 * PictureBytes || motion > 3 * PictureBytes) return false;
                    before += original; after += total; checkedFrames++;
                    return true;
                }

                internal bool Complete(int count, int sourceCount, FrameReader clip, FrameReader source,
                    double fps, double sourceDuration, double clipDuration)
                {
                    return count >= MinimumFrames && count == checkedFrames && sourceCount == count &&
                        after * 4 < before * 3 && source.RegularWithinTwoMs && clip.RegularWithinTwoMs &&
                        Math.Abs(source.FirstTime) <= .002 && Math.Abs(clip.FirstTime) <= .002 &&
                        Math.Abs(source.FirstTime - clip.FirstTime) <= .002 &&
                        Math.Abs(source.LastTime - clip.LastTime) <= .002 &&
                        Math.Abs(source.LastTime + 1 / fps - sourceDuration) <= .003 &&
                        Math.Abs(clip.LastTime + 1 / fps - clipDuration) <= .003;
                }
            }
        }
    }
}
