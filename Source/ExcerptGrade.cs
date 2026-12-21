using System;
using System.Collections.Generic;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            // Only extend a strong, literal, partial match. A review request,
            // a variant or a previously observed conflict cannot use this proof.
            private bool CanGradeExcerpt(VideoItem source, VideoItem clip)
            {
                if (reviewOnly || Current == null || Current.Source != source || Current.Clip != clip ||
                    !ExcerptGroups.HasSourceDuration(source, clip) || clip.Duration < 8 ||
                    !(clip.FrameRate >= 12 && clip.FrameRate <= 120 &&
                      Math.Abs(source.FrameRate - clip.FrameRate) * clip.Duration < .1)) return false;
                var seed = Current.Seed;
                return seed != null && !seed.IsSceneVariant && !seed.RequiresFootageReview &&
                    seed.TransitionClip == null && seed.Seconds >= clip.Duration * .5 &&
                    seed.Seconds < clip.Duration - ExcerptGroups.EdgeTolerance(clip);
            }

            // Only reached when no ordinary placement was found. Reuse the
            // already decoded head and the same two timestamp-checked streams.
            private TransitionResult ReadGradedExcerpt(VideoItem source, VideoItem clip, double shift,
                double seek, int low, int high, double fps, List<byte[]> head, SourceWindow window,
                FrameReader shorter, FrameReader longer, int clipLimit, int sourceLimit, CancellationToken cancel)
            {
                var samples = new List<byte[]>(head.Count);
                ExcerptGrade grade = null;
                int offset = 0;
                for (int candidate = low; candidate <= high; candidate++)
                {
                    cancel.ThrowIfCancellationRequested();
                    samples.Clear();
                    for (int i = 0; i < head.Count; i++)
                    {
                        byte[] a = window.Get(candidate + i, 0);
                        if (a == null) return null;
                        samples.Add(a);
                    }
                    var fit = ExcerptGrade.Fit(samples, head);
                    if (fit == null) continue;
                    if (grade != null) return null; // Ambiguous native placement.
                    grade = fit;
                    offset = candidate;
                }
                if (grade == null) return null;
                var picture = new byte[PictureBytes];
                int count = 0;
                while (count < head.Count || shorter.Read(picture))
                {
                    if ((count & 31) == 0) cancel.ThrowIfCancellationRequested();
                    if (count + 1 >= clipLimit) return null;
                    int index = offset + count;
                    window.Through(index);
                    byte[] a = window.Get(index, 0);
                    if (a == null || !grade.Add(a, count < head.Count ? head[count] : picture)) return null;
                    count++;
                }
                if (!grade.Complete(count) || grade.FadeFrames > fps * 2) return null;
                window.Through(sourceLimit); // Clean EOF and PTS for every picture.
                if (!shorter.RegularWithinTwoMs || !longer.RegularWithinTwoMs ||
                    Math.Abs(longer.FirstTime) > 1 / fps + .003) return null;
                double end = CheckPictureSpan(clip, shorter, count, clipLimit, fps, cancel);
                double start = seek + longer.FirstTime + offset / fps - shorter.FirstTime;
                if (start < 0 || Math.Abs(start - shift) > .253 || start + end > source.Duration + .003) return null;
                double length = Math.Min(Math.Min(end, clip.Duration), source.Duration - start);
                if (clip.Duration - length > ExcerptGroups.EdgeTolerance(clip)) return null;
                string notes = grade.Difference;
                if (grade.FadeFrames != 0)
                    notes += " Fade to black " + TransitionTime(shorter.FirstTime + (count - grade.FadeFrames) / fps) +
                        "–" + TransitionTime(length);
                return new TransitionResult { Covered = true, Start = start, Length = length,
                    GradedExcerpt = true, Notes = notes, Recognized = grade.FadeFrames == 0 ? 0 : 1 };
            }

            private sealed class ExcerptGrade
            {
                private readonly int[] map = new int[256];
                private readonly byte[] previous = new byte[PictureBytes];
                private readonly sbyte[] priorError = new sbyte[PictureBytes];
                private readonly List<double> fade = new List<double>();
                private int frames, moving;
                private bool black;
                internal int FadeFrames { get { return fade.Count; } }
                internal string Difference { get; private set; }

                // One gain and black level for all three channels, all tiles
                // and all frames. Never learn a local recoloring or warp.
                internal static ExcerptGrade Fit(List<byte[]> source, List<byte[]> clip)
                {
                    const int probes = 13, n = probes * PictureBytes;
                    if (clip.Count < probes || source.Count != clip.Count) return null;
                    long x = 0, y = 0, xx = 0, xy = 0;
                    int detailed = 0;
                    for (int j = 0; j < probes; j++)
                    {
                        int at = j * (clip.Count - 1) / (probes - 1);
                        byte[] a = source[at], b = clip[at];
                        int sum = 0, squares = 0;
                        for (int p = 0; p < PictureBytes; p++)
                        {
                            int u = a[p], v = b[p];
                            sum += u; squares += u * u;
                            y += v; xy += u * v;
                        }
                        x += sum; xx += squares;
                        if (squares - (double)sum * sum / PictureBytes > 16 * 16 * PictureBytes) detailed++;
                    }
                    if (detailed < 6) return null;
                    double gain = (xy - (double)x * y / n) / (xx - (double)x * x / n);
                    double bias = (y - gain * x) / n;
                    if (gain < .35 || gain > 1.5 || Math.Abs(bias) > 20) return null;
                    var fit = new ExcerptGrade();
                    fit.Difference = gain < .95 ? "The clip has lower contrast than the source." :
                        gain > 1.05 ? "The clip has higher contrast than the source." :
                        y > x ? "The clip is brighter than the source." : "The clip is darker than the source.";
                    for (int value = 0; value < fit.map.Length; value++)
                        fit.map[value] = (int)Math.Round(gain * value + bias);
                    int error = 0, original = 0;
                    for (int j = 0; j < probes; j++)
                    {
                        int at = j * (clip.Count - 1) / (probes - 1);
                        byte[] a = source[at], b = clip[at];
                        for (int p = 0; p < PictureBytes; p++)
                        {
                            error += Math.Abs(fit.map[a[p]] - b[p]);
                            original += Math.Abs(a[p] - b[p]);
                        }
                    }
                    return error < 1.5 * n && error * 3 < original ? fit : null;
                }

                internal bool Add(byte[] source, byte[] clip)
                {
                    if (black) return false;
                    long energy = 0, dot = 0;
                    int peak = 0;
                    for (int p = 0; p < PictureBytes; p++)
                    {
                        int predicted = map[source[p]];
                        energy += predicted * predicted;
                        dot += predicted * clip[p];
                        peak = Math.Max(peak, clip[p]);
                    }
                    // An optional fade must progress to a single terminal
                    // black picture. Every preceding picture still has to
                    // match at the same original time through that fade.
                    double opacity = 1;
                    if (fade.Count != 0 || (energy > PictureBytes * 64 && dot < .975 * energy))
                    {
                        if (energy <= PictureBytes * 64 || fade.Count >= 240) return false;
                        opacity = (double)dot / energy;
                        if (opacity < 0 || opacity >= (fade.Count == 0 ? 1 : fade[fade.Count - 1])) return false;
                        fade.Add(opacity);
                        black = peak <= 2;
                    }

                    int total = 0, change = 0;
                    long motionA = 0, motionB = 0, motionAB = 0;
                    for (int y = 0; y < FineHeight; y += 4)
                        for (int x = 0; x < FineWidth; x += 4)
                        {
                            int tile = 0, delta = 0;
                            for (int row = 0; row < 4; row++)
                            {
                                int p = ((y + row) * FineWidth + x) * 3;
                                for (int end = p + 12; p < end; p++)
                                {
                                    int predicted = map[source[p]];
                                    if (fade.Count != 0) predicted = (int)Math.Round(opacity * predicted);
                                    int error = predicted - clip[p];
                                    int difference = error - priorError[p];
                                    if (Math.Abs(error) > 11 || Math.Abs(difference) > 13) return false;
                                    tile += Math.Abs(error); delta += Math.Abs(difference);
                                    int b = clip[p] - previous[p], a = b + difference;
                                    motionA += a * a; motionB += b * b; motionAB += a * b;
                                    priorError[p] = (sbyte)error;
                                    previous[p] = clip[p];
                                }
                            }
                            if (tile > 3 * 48 || delta > 3 * 48) return false;
                            total += tile; change += delta;
                        }
                    if (total > 1.35 * PictureBytes || change > 1.35 * PictureBytes) return false;
                    if (frames != 0 && Math.Max(motionA, motionB) >= 4 * PictureBytes)
                    {
                        if (motionAB <= 0 || motionAB < .8 * Math.Sqrt((double)motionA * motionB)) return false;
                        moving++;
                    }
                    frames++;
                    return true;
                }

                internal bool Complete(int count)
                {
                    if (frames != count || moving < Math.Max(12, count / 20)) return false;
                    if (fade.Count == 0) return true;
                    if (!black || fade.Count < 8 || fade[fade.Count - 1] > .01) return false;
                    for (int i = 0; i < fade.Count; i++)
                        if (Math.Abs(fade[i] - (1 - (i + 1.0) / fade.Count)) > .035) return false;
                    return true;
                }
            }
        }
    }
}
