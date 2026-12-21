using System;

namespace FrameTwins
{
    internal static partial class SceneVariantMatcher
    {
        private const double TimingMargin = .083;

        // A dark cut in one video can depress the shifted scores enough to
        // make two busy, unrelated scenes appear synchronized. Use only active
        // controls, and preserve independent evidence in either direction.
        internal static bool NeedsVariantPictures(PartialPair pair, Frame[] a, Frame[] b)
        {
            if (!pair.IsSceneVariant || pair.CompanionRange != null || pair.PendingCompanion != null ||
                pair.Seconds < 4 || pair.Seconds > 12 ||
                CoversWholeVideo(pair.A.Duration, pair.StartA, pair.Seconds) ||
                CoversWholeVideo(pair.B.Duration, pair.StartB, pair.Seconds)) return false;
            int x = (int)Math.Round(pair.StartA * Rate), y = (int)Math.Round(pair.StartB * Rate);
            int n = (int)Math.Round(pair.Seconds * Rate);
            if (x < 0 || y < 0 || x > a.Length - n || y > b.Length - n) return false;
            int samples = 0, forward = 0, reverse = 0;
            double surplus = 0, ahead = 0, back = 0;
            for (int i = Rate; i < n; i++)
            {
                Frame u = a[x + i], v = b[y + i];
                if (!u.Active || !v.Active) continue;
                double motion = Motion(ref u, ref v);
                // With independent masks of sizes m and k on the same grid,
                // m*k/Cells cells overlap on average, even at random.
                surplus += motion - Chance(u.FastCount, v.FastCount) - Chance(u.SlowCount, v.SlowCount);
                samples++;
                double score = .75 * motion + .25 * Layout(ref u, ref v);
                CompareActive(ref u, b, y, i, n, score, ref ahead, ref forward);
                CompareActive(ref v, a, x, i, n, score, ref back, ref reverse);
            }
            return samples > 0 && surplus < .10 * samples &&
                (forward == 0 || ahead < TimingMargin * forward) &&
                (reverse == 0 || back < TimingMargin * reverse);
        }

        private static double Chance(int m, int k)
        {
            return (double)m * k / (Cells * (m + k));
        }

        private static void CompareActive(ref Frame anchor, Frame[] other, int start, int i, int n,
            double score, ref double total, ref int samples)
        {
            double sum = 0;
            int count = 0;
            for (int shift = -9; shift <= 9; shift += 6)
            {
                int p = i + shift;
                if (p < Rate || p >= n || !other[start + p].Active) continue;
                sum += .75 * Motion(ref anchor, ref other[start + p]) + .25 * Layout(ref anchor, ref other[start + p]);
                count++;
            }
            if (count == 0) return;
            total += score - sum / count;
            samples++;
        }
    }
}
