using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FrameTwins
{
    internal enum LoopIssue : byte { None, Pictures, Timing, Incomplete }

    internal static partial class PartialMatcher
    {
        internal const int MaxRepeatCount = 64;
        // Bound the two live 64 x 40 RGB cycles to 120 MiB in total.
        private const int MaxCycleFrames = 8192;

        private static void CheckRepeatedScenes(Timeline[] timelines, HashSet<VideoItem> compared,
            string decoder, VerifiedFrameCache frames, IProgress<ScanProgress> progress, CancellationToken cancel)
        {
            var candidates = timelines.Where(t => t != null && compared.Contains(t.Video) &&
                t.Video.Duration >= 6 && t.Video.FrameRate >= 4 && t.Video.FrameRate <= 120 &&
                t.Video.ToolVersion != null && !t.Video.ExternalMediaDependencies &&
                Math.Abs(t.Video.Duration * Rate - t.Frames) <= 1).ToList();
            const string stage = "Checking repeated scenes";
            for (int i = 0; i < candidates.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                Report(progress, stage, i, candidates.Count);
                var line = candidates[i];
                // An unavailable timeline cannot justify discounting any running time.
                // The matcher has already finished with these samples.
                byte[] raw = Load(line, delegate { });
                if (raw == null) continue;
                line.Video.RepeatCount = ClipTimingChecks.Repetitions(line.Video, raw, decoder, frames, cancel);
            }
            if (candidates.Count != 0) Report(progress, stage, candidates.Count, candidates.Count);
        }

        // The quarter-second timeline is a cheap rejection test, never proof of a loop.
        // Use fractional positions instead of accumulating a rounded per-cycle offset.
        private static bool PlausibleLoop(byte[] raw, int count)
        {
            int length = raw.Length / FrameBytes;
            double period = length / (double)count;
            int first = (int)Math.Round(period);
            int checks = Math.Min(length - first, 160);
            int moving = 0, large = 0;
            long total = 0;
            for (int i = 0; i < checks; i++)
            {
                int frame = first + (int)((long)i * (length - first) / checks);
                int position = (int)Math.Round(frame % period) % first;
                int best = Difference(raw, frame, raw, position, FrameBytes * 12);
                if (best > FrameBytes)
                {
                    best = Math.Min(best, Difference(raw, frame, raw, (position + first - 1) % first, best));
                    best = Math.Min(best, Difference(raw, frame, raw, (position + 1) % first, best));
                }
                if (best > FrameBytes * 10 && ++large > 2) return false;
                total += best;
                if (Detailed(raw, frame * FrameBytes) &&
                    Difference(raw, frame, raw, frame - Rate, 2 * FrameBytes) >= 2 * FrameBytes) moving++;
            }
            return total <= (long)checks * 3 * FrameBytes && moving * 5 >= checks;
        }

        private sealed partial class ClipTimingChecks
        {
            internal static int Repetitions(VideoItem video, byte[] raw, string decoder, VerifiedFrameCache cache,
                CancellationToken cancel)
            {
                double fps = NativeRate(video.FrameRate);
                int frames = (int)Math.Round(video.Duration * fps);
                video.LoopIssue = LoopIssue.None;
                var counts = new HashSet<int>();
                for (int count = Math.Min(MaxRepeatCount, (int)(video.Duration / 3)); count >= 2; count--)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (frames <= MaxCycleFrames * count && PlausibleLoop(raw, count)) counts.Add(count);
                }
                if (counts.Count == 0) return 1;
                try
                {
                    using (var file = Hold(video, cancel))
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                    {
                        deadline.CancelAfter(IdleMilliseconds);
                        using (var reader = new FrameReader(decoder, video, 0, fps, frames + 1, deadline, cache))
                            video.LoopIssue = VerifyCycles(reader, frames, counts, cancel);
                    }
                }
                catch (Exception ex)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!Recoverable(ex)) throw;
                    video.LoopIssue = LoopIssue.Incomplete;
                }
                // Prefer four verified passes over two pairs of passes.
                return video.LoopIssue == LoopIssue.None ? counts.Max() : 1;
            }

            private static LoopIssue VerifyCycles(FrameReader reader, int frames, HashSet<int> counts,
                CancellationToken cancel)
            {
                // Share one sequential decode across all hypotheses. Preserve the
                // longest first cycle and a rolling window for each subsequent pass.
                var boundaries = (from count in counts
                    from pass in Enumerable.Range(2, count - 1)
                    let end = (int)Math.Round(pass * (double)frames / count)
                    orderby end
                    select new { Count = count, End = end,
                        Start = (int)Math.Round((pass - 1) * (double)frames / count),
                        First = (int)Math.Round((double)frames / count) }).ToList();
                int capacity = (frames + counts.Min() - 1) / counts.Min();
                var reference = new byte[capacity][];
                var recent = new byte[capacity][];
                var next = new byte[capacity][];
                int consumed = 0;
                foreach (var pass in boundaries)
                {
                    if (!counts.Contains(pass.Count)) continue;
                    while (consumed < pass.End)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var pictures = consumed < capacity ? reference : recent;
                        int slot = consumed % capacity;
                        if (pictures[slot] == null) pictures[slot] = new byte[PictureBytes];
                        if (!reader.Read(pictures[slot])) return LoopIssue.Incomplete;
                        consumed++;
                    }
                    int length = pass.End - pass.Start;
                    for (int f = pass.Start; f < pass.End; f++)
                        next[f - pass.Start] = f < capacity ? reference[f] : recent[f % capacity];
                    if (!CycleMatches(reference, pass.First, next, length, cancel) ||
                        !CycleMatches(next, length, reference, pass.First, cancel))
                    {
                        counts.Remove(pass.Count);
                        if (counts.Count == 0) return LoopIssue.Pictures;
                    }
                }
                // Demand an error-free end and a regular presentation clock.
                if (reader.Read(new byte[PictureBytes])) return LoopIssue.Incomplete;
                return reader.FirstIrregular == Int32.MaxValue && Math.Abs(reader.FirstTime) <= .002
                    ? LoopIssue.None : LoopIssue.Timing;
            }

            private static bool CycleMatches(byte[][] a, int n, byte[][] b, int m, CancellationToken cancel)
            {
                int gaps = 0, lastGap = -2;
                for (int i = 0; i < n; i++)
                {
                    if ((i & 63) == 0) cancel.ThrowIfCancellationRequested();
                    byte[] frame = a[i], center = b[i % m];
                    if (SamePicture(frame, center)) continue;
                    byte[] previous = b[(i + m - 1) % m], next = b[(i + 1) % m];
                    if (SamePicture(frame, previous) || SamePicture(frame, next)) continue;
                    // Fractional loop boundaries can drop a picture on just one pass.
                    // Only accept isolated samples explained by nearby movement.
                    if (lastGap + 1 == i || ++gaps * 10 > n ||
                        !WithinMotion(frame, previous, center, next)) return false;
                    lastGap = i;
                }
                return true;
            }

            private static bool WithinMotion(byte[] frame, byte[] previous, byte[] center, byte[] next)
            {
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
                                int low = Math.Min(previous[p], Math.Min(center[p], next[p]));
                                int high = Math.Max(previous[p], Math.Max(center[p], next[p]));
                                tile += Math.Max(0, Math.Max(low - frame[p], frame[p] - high));
                            }
                        }
                        if (tile > 12 * 4 * 4 * 3) return false;
                        total += tile;
                    }
                return total <= PictureBytes;
            }
        }
    }
}
