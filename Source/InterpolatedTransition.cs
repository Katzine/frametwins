using System;
using System.Collections.Generic;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            // A rate conversion may insert an isolated midpoint between two original
            // pictures even when both files report the same nominal frame rate.
            // Consume that midpoint only. The next clip frame must still prove the
            // original source picture, and the new alignment must hold afterwards.
            private sealed class InterpolationCheck
            {
                private readonly List<int> frames = new List<int>();
                private int matched, required;
                private bool failed;
                private byte[] midpoint;

                internal int Count { get { return frames.Count; } }

                internal bool Observe(bool different, byte[] previous, byte[] previousClip,
                    byte[] current, byte[] clip, int index, double fps)
                {
                    if (failed) return false;
                    if (required > 0)
                    {
                        if (different || (midpoint != null && !Between(previousClip, clip, midpoint)))
                            failed = true;
                        midpoint = null;
                        required--;
                    }
                    if (!different) { matched++; return false; }

                    int guard = (int)Math.Ceiling(fps * .5);
                    bool possible = !failed && matched >= guard && previous != null && frames.Count < 8 &&
                        !SamePicture(previous, clip) && Between(previous, current, clip);
                    matched = 0;
                    if (!possible) return false;
                    frames.Add(index);
                    midpoint = (byte[])clip.Clone();
                    required = guard;
                    return true;
                }

                // Check the same blend independently against the two original
                // pictures and against the two neighboring pictures in the clip.
                // Reject abrupt cuts and blends that only match globally.
                private static bool Between(byte[] before, byte[] after, byte[] picture)
                {
                    int energy = 0, dot = 0;
                    var expected = new byte[PictureBytes];
                    for (int p = 0; p < PictureBytes; p++)
                    {
                        int a = before[p], b = after[p], d = b - a;
                        energy += d * d;
                        dot += (picture[p] - a) * d;
                        expected[p] = (byte)((a + b + 1) / 2);
                    }
                    return energy >= 4 * PictureBytes && energy <= 30 * 30 * PictureBytes &&
                        dot >= .4 * energy && dot <= .6 * energy && SamePicture(expected, picture);
                }

                internal bool Finished(int count)
                {
                    return !failed && required == 0 && frames.Count <= count / 100;
                }

                internal void Describe(List<string> notes, double firstTime, double fps)
                {
                    foreach (int i in frames)
                        notes.Add("Interpolated frame " + TransitionTime(firstTime + i / fps) +
                            "–" + TransitionTime(firstTime + (i + 1) / fps));
                }
            }
        }
    }
}
