using System;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // Keep each color conversion fixed for an entire candidate sequence. Apply it to
        // the source so a local change added to the clip is still measured, even at gamut limits.
        private sealed class NativePicture
        {
            // RGB transforms for decoding the same Y'CbCr samples with BT.601 vs BT.709
            // coefficients, plus standard full- and limited-range RGB conversions.
            private static readonly double[][] Profiles = {
                new double[] { .9136, .078478, .007922, 0, -.105040, 1.172167, -.067127, 0, .009578, .032222, .9582, 0 },
                new double[] { 1.0864, -.072349, -.014051, 0, .096546, .845052, .058402, 0, -.014106, -.027694, 1.0418, 0 },
                new double[] { 219.0/255, 0, 0, 16, 0, 219.0/255, 0, 16, 0, 0, 219.0/255, 16 },
                new double[] { 255.0/219, 0, 0, -16*255.0/219, 0, 255.0/219, 0, -16*255.0/219, 0, 0, 255.0/219, -16*255.0/219 }
            };
            internal static readonly int ProfileCount = Profiles.Length + 1;
            private static readonly int[][] Coefficients = BuildCoefficients();
            private readonly byte[][] pictures = new byte[ProfileCount][];
            private readonly bool[] ready = new bool[ProfileCount];

            internal NativePicture(int size) { pictures[0] = new byte[size]; }

            internal byte[] ForReading()
            {
                Array.Clear(ready, 0, ready.Length);
                return pictures[0];
            }

            internal byte[] Color(int profile)
            {
                if (profile == 0 || ready[profile]) return pictures[profile];
                byte[] source = pictures[0];
                byte[] result = pictures[profile] ?? (pictures[profile] = new byte[source.Length]);
                int[] coefficients = Coefficients[profile - 1];
                for (int p = 0; p < source.Length; p += 3)
                {
                    int r = source[p], g = source[p + 1], b = source[p + 2];
                    for (int channel = 0; channel < 3; channel++)
                    {
                        int k = channel * 4;
                        int value = (coefficients[k] * r + coefficients[k + 1] * g +
                            coefficients[k + 2] * b + coefficients[k + 3] + 2048) >> 12;
                        result[p + channel] = (byte)(value < 0 ? 0 : value > 255 ? 255 : value);
                    }
                }
                ready[profile] = true;
                return result;
            }

            private static int[][] BuildCoefficients()
            {
                var result = new int[Profiles.Length][];
                for (int p = 0; p < result.Length; p++)
                    result[p] = Array.ConvertAll(Profiles[p], v => (int)Math.Round(v * 4096));
                return result;
            }
        }
    }
}
