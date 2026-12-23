using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        private const int TimelineWorkers = 6;

        // Times are measured from process startup. Late output cannot revive an
        // expired job. Hardware and the four-frame CPU cross-check keep their caps.
        private sealed class DecodeDeadline
        {
            private readonly double maximum, grace;
            internal double Due { get; private set; }

            internal DecodeDeadline(double budget, bool hardware, bool full, double duration)
            {
                // Extra pixel work buys time only once the decoder produces
                // samples. Keep the previous startup limit even above 4K60.
                Due = Math.Min(budget, hardware ? 45 : Math.Max(75, 45 + duration));
                maximum = !hardware && full ? Math.Min(7200, 2 * budget) : budget;
                grace = hardware ? 45 : 75;
            }

            internal bool OnSample(double elapsed)
            {
                if (elapsed >= Due) throw new IOException("Timed out while reading the video timeline.");
                double next = Math.Min(maximum, elapsed + grace);
                if (next <= Due) return false;
                Due = next;
                return true;
            }
        }

        private sealed partial class TimelineAcceleration
        {
            private readonly object gate = new object();
            private bool busy;
            private VideoItem waiting;
            private int boosted;
            private readonly Dictionary<VideoItem, int> ranks = new Dictionary<VideoItem, int>();
            private bool[] admitted;
            private int first;

            // Cache proofs finish out of order even though the work list is
            // sorted. Preserve that priority until each heavy job is assigned,
            // including CPU-only jobs which compete for extra threads.
            internal void Plan(IEnumerable<VideoItem> order)
            {
                foreach (var video in order)
                    if (HeavyWork(video) > 0 && !ranks.ContainsKey(video)) ranks.Add(video, ranks.Count);
                admitted = new bool[ranks.Count];
            }

            // The first miss gets its turn immediately. A slow cache lookup
            // must not hold up unrelated decodes or exhaust parallel workers.
            private void WaitForTurn(VideoItem video, Stopwatch clock, CancellationToken cancel)
            {
                int rank;
                if (!ranks.TryGetValue(video, out rank) || admitted[rank]) return;
                while (first < rank)
                {
                    cancel.ThrowIfCancellationRequested();
                    int left = 200 - (int)clock.ElapsedMilliseconds;
                    if (left <= 0) break;
                    Monitor.Wait(gate, Math.Min(50, left));
                }
                cancel.ThrowIfCancellationRequested();
            }

            // Cache hits, errors and cancellations also release their turn.
            internal void FinishAdmission(VideoItem video)
            {
                int rank;
                if (!ranks.TryGetValue(video, out rank)) return;
                lock (gate)
                {
                    if (admitted[rank]) return;
                    admitted[rank] = true;
                    if (rank != first) return;
                    while (first < admitted.Length && admitted[first]) ++first;
                    Monitor.PulseAll(gate);
                }
            }

            // Reserve two threads for each timeline worker. At most two extra
            // pairs per scan, even on large machines. Never block to get a pair.
            private readonly int boostLimit = Math.Min(2, Math.Max(0,
                Environment.ProcessorCount - 2 * TimelineWorkers) / 2);

            private static double HeavyWork(VideoItem video)
            {
                if ((video.Codec != "hevc" && video.Codec != "h264") ||
                    video.ExternalMediaDependencies || video.NeedsContentProof ||
                    video.Width <= 0 || video.Height <= 0 ||
                    !(video.FrameRate > 0 && video.FrameRate <= 240) ||
                    !(video.Duration >= 3 && video.Duration * Rate <= MaxFrames)) return 0;
                double rate = (double)video.Width * video.Height * video.FrameRate;
                double work = rate * video.Duration / 1e9;
                // Exclude tiny tasks and routine HD clips. Include sustained
                // high pixel rates as well as long, computationally costly jobs.
                return work >= 8 && (rate >= 1920 * 1080 * 90 || work >= 32) ? work : 0;
            }

            // Called only after checking the timeline caches. At most one worker
            // waits. A more expensive clip can displace it, while all other workers
            // keep decoding. New arrivals cannot steal a released slot.
            private bool AcquireGpu(VideoItem video, CancellationToken cancel)
            {
                var clock = Stopwatch.StartNew();
                lock (gate)
                {
                    if (admitted != null && first < admitted.Length && HeavyWork(video) == 0) return false;
                    WaitForTurn(video, clock, cancel);
                    if (!busy && waiting == null)
                    {
                        busy = true;
                        FinishAdmission(video);
                        return true;
                    }

                    double work = HeavyWork(video);
                    if (work == 0 || (waiting != null && (!busy || work <= HeavyWork(waiting)))) return false;

                    int waitMs = (int)Math.Min(2000, work * 15);
                    waiting = video;
                    FinishAdmission(video);
                    Monitor.PulseAll(gate);
                    try
                    {
                        while (busy && ReferenceEquals(waiting, video))
                        {
                            cancel.ThrowIfCancellationRequested();
                            int remaining = waitMs - (int)clock.ElapsedMilliseconds;
                            if (remaining <= 0) return false;
                            Monitor.Wait(gate, Math.Min(100, remaining));
                        }
                        if (!ReferenceEquals(waiting, video)) return false;
                        cancel.ThrowIfCancellationRequested();
                        busy = true;
                        return true;
                    }
                    finally
                    {
                        if (ReferenceEquals(waiting, video)) waiting = null;
                    }
                }
            }

            private void ReleaseGpu()
            {
                lock (gate)
                {
                    busy = false;
                    Monitor.PulseAll(gate);
                }
            }

            private bool TryBoost(VideoItem video, CancellationToken cancel)
            {
                double work = HeavyWork(video);
                if (work == 0) return false;
                lock (gate)
                {
                    WaitForTurn(video, Stopwatch.StartNew(), cancel);
                    FinishAdmission(video);
                    // Keep a pair available for a larger pending job in case
                    // it reaches the end of its GPU wait.
                    int reserved = waiting != null && HeavyWork(waiting) >= work ? 1 : 0;
                    if (boosted + reserved >= boostLimit) return false;
                    ++boosted;
                    return true;
                }
            }

            internal byte[] DecodeSoftware(VideoItem video, string decoder, CancellationToken cancel,
                out bool cleanDecode)
            {
                cancel.ThrowIfCancellationRequested();
                if (TryBoost(video, cancel))
                {
                    try
                    {
                        int limit = (int)Math.Min(MaxFrames, Math.Ceiling(video.Duration * Rate) + 4);
                        byte[] bytes = DecodeFrames(video, decoder, limit, "", "", cancel, out cleanDecode, 4);
                        cancel.ThrowIfCancellationRequested();
                        if (cleanDecode && bytes.Length >= 3 * Rate * FrameBytes &&
                            Math.Abs(video.Duration * Rate - bytes.Length / FrameBytes) < 2) return bytes;
                    }
                    catch (Exception ex)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (!Recoverable(ex)) throw;
                    }
                    finally { lock (gate) --boosted; }
                }
                // Never splice or publish partial, suspect or failed output.
                cancel.ThrowIfCancellationRequested();
                return Decode(video, decoder, cancel, out cleanDecode);
            }
        }
    }
}
