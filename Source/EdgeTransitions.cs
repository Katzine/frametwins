using System;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            // A hold must repeat a picture already verified on the inside of the
            // clip. Never consume a changed frame or skip an interior edit.
            private static bool RepeatedBoundary(TransitionRun run, double fps)
            {
                if (run.Clips.Count > Math.Min(6, fps * .125)) return false;
                var anchor = run.Begin == 0 ? run.NextClip : run.PriorClip;
                var original = run.Begin == 0 ? run.NextSource : run.PriorSource;
                if (anchor == null || original == null || NeutralHold(anchor) || !SamePicture(original, anchor)) return false;
                foreach (var frame in run.Clips)
                {
                    if (!SamePicture(original, frame)) return false;
                    int sum = 0;
                    for (int p = 0; p < PictureBytes; p++)
                    {
                        int delta = Math.Abs(frame[p] - anchor[p]);
                        if (delta > 5) return false;
                        sum += delta;
                    }
                    if (sum * 4 > PictureBytes) return false;
                }
                return true;
            }

            // Some encoders fade the stored luma toward zero *before* the limited
            // range black level (16) is removed. Fit one opacity on the unclipped
            // samples, then check the predicted picture, including clipped pixels.
            private static bool EncodedBlackFade(byte[] source, byte[] clip, out double alpha)
            {
                const double lift = 16.0 * 255 / 219;
                alpha = 0;
                double dot = 0, energy = 0;
                for (int p = 0; p < PictureBytes; p++)
                {
                    if (clip[p] <= 3) continue;
                    double x = source[p] + lift;
                    dot += x * (clip[p] + lift);
                    energy += x * x;
                }
                if (energy == 0) return true;
                alpha = dot / energy;
                if (alpha > 1.015) return false;
                int total = 0;
                for (int y = 0; y < FineHeight; y += 4)
                    for (int x = 0; x < FineWidth; x += 4)
                    {
                        int tile = 0;
                        for (int row = 0; row < 4; row++)
                        {
                            int p = ((y + row) * FineWidth + x) * 3;
                            for (int end = p + 12; p < end; p++)
                            {
                                int value = (int)Math.Round((source[p] + lift) * alpha - lift);
                                int error = Math.Abs(Math.Max(0, Math.Min(255, value)) - clip[p]);
                                if (error > 14) return false;
                                tile += error;
                            }
                        }
                        if (tile > 4 * 48) return false;
                        total += tile;
                    }
                return total <= 2 * PictureBytes;
            }

            private static bool BlackPicture(byte[] picture)
            {
                if (picture == null) return false;
                for (int p = 0; p < picture.Length; p++)
                    if (picture[p] > 3) return false;
                return true;
            }

            // Separate a cut to blank padding from a fade. Require a black seam
            // shared by both files, and recheck only the short tail with larger
            // pictures so that a dim end card cannot pass as padding.
            private static bool BlackTail(TransitionRun run, double fps, string decoder, VideoItem clip,
                double firstTime, CancellationTokenSource deadline)
            {
                if (run.Clips.Count > fps * Math.Min(3, clip.Duration / 10) ||
                    !BlackPicture(run.PriorSource) || !BlackPicture(run.PriorClip) ||
                    !run.Clips.TrueForAll(BlackPicture)) return false;
                int count = run.Clips.Count + 1;
                double at = firstTime + (run.Begin - 1) / fps;
                double seek = Math.Max(0, at - .001);
                using (var reader = new FrameReader(decoder, clip.Path, seek, fps, count + 1, deadline,
                    "scale=320:180:flags=area"))
                {
                    var frame = new byte[320 * 180 * 3];
                    for (int i = 0; i < count; i++)
                        if (!reader.Read(frame) || !BlackPicture(frame)) return false;
                    return !reader.Read(frame) && reader.FirstIrregular == Int32.MaxValue &&
                        Math.Abs(seek + reader.FirstTime - at) <= Math.Max(.002, .15 / fps);
                }
            }

            private static string EdgeTransition(TransitionRun run, double fps, string decoder,
                VideoItem clip, double firstTime, CancellationTokenSource deadline)
            {
                bool closing = run.NextClip == null;
                if ((run.Begin == 0) == closing) return null;
                if (RepeatedBoundary(run, fps)) return "Held frame";
                if (closing && BlackTail(run, fps, decoder, clip, firstTime, deadline)) return "Black ending";

                int n = run.Clips.Count;
                if (n < 4 || !BlackPicture(run.Clips[closing ? n - 1 : 0])) return null;
                var weights = new double[n];
                for (int i = 0; i < n; i++)
                    if (!EncodedBlackFade(run.Sources[i], run.Clips[i], out weights[i])) return null;
                if (weights[closing ? 0 : n - 1] < .70 || !SmoothTransition(weights, !closing, closing)) return null;
                return closing ? "Fade out" : "Fade in";
            }
        }
    }
}
