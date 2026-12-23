using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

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
            private int boosted, active, hardware;
            private Job primary;
            private bool aborted;
            private readonly SemaphoreSlim verifierSlot = new SemaphoreSlim(1, 1);
            private readonly Queue<int> cpu = new Queue<int>(), gpu = new Queue<int>();
            private readonly Queue<Job> retries = new Queue<Job>();

            internal sealed class Job
            {
                internal int Index;
                internal bool Hardware, Retry, RequireFullCpu, WaitedForVerifier;
            }

            // The queues contain ranks, NOT output indices. Reserve a free GPU
            // for the first eligible file even if the head of the CPU queue is
            // a much longer unsupported video. Workers share all remaining work.
            internal void Run(IList<VideoItem> videos, int[] order, CancellationToken cancel, Action<Job> process)
            {
                for (int rank = 0; rank < order.Length; ++rank)
                {
                    cancel.ThrowIfCancellationRequested();
                    var video = videos[order[rank]];
                    (probe != null && Eligible(video) ? gpu : cpu).Enqueue(rank);
                }
                // Six normal jobs. An extra slot is available ONLY for the next
                // primary while the preceding GPU evidence is being checked.
                int workers = Math.Min(order.Length, TimelineWorkers + (gpu.Count > 1 ? 1 : 0));
                var options = new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = workers };
                Parallel.For(0, workers, options, worker =>
                {
                    Job job;
                    while ((job = Take(order, cancel)) != null)
                    {
                        try { process(job); }
                        catch
                        {
                            // Other workers may be in their own dispatch loops.
                            // Stop new admissions as soon as a fatal error escapes.
                            lock (gate) aborted = true;
                            throw;
                        }
                        finally
                        {
                            lock (gate)
                            {
                                --active;
                                if (job.Hardware)
                                {
                                    --hardware;
                                    if (primary == job) primary = null;
                                    if (job.Retry)
                                    {
                                        // Give up the device before any software
                                        // retry, even on a failed preflight.
                                        job.Hardware = job.Retry = false;
                                        retries.Enqueue(job);
                                    }
                                }
                                Monitor.PulseAll(gate);
                            }
                        }
                    }
                });
            }

            private Job Take(int[] order, CancellationToken cancel)
            {
                lock (gate)
                {
                    while (true)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (aborted || cpu.Count + gpu.Count + retries.Count == 0) return null;
                        if (gpu.Count != 0 && primary == null && hardware < 2 && failures < 3 &&
                            (active < TimelineWorkers || (active == TimelineWorkers && hardware == 1)))
                        {
                            ++hardware;
                            ++active;
                            return primary = new Job { Index = order[gpu.Dequeue()], Hardware = true };
                        }
                        if (active < TimelineWorkers)
                        {
                            ++active;
                            if (retries.Count != 0) return retries.Dequeue();
                            // A busy or disabled GPU never stalls software decoding.
                            var next = gpu.Count == 0 || (cpu.Count != 0 && cpu.Peek() < gpu.Peek()) ? cpu : gpu;
                            return new Job { Index = order[next.Dequeue()] };
                        }
                        Monitor.Wait(gate, 100);
                    }
                }
            }

            private void PrimaryFinished(Job job)
            {
                lock (gate)
                {
                    if (primary == job) primary = null;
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

            private bool TryBoost(VideoItem video, CancellationToken cancel)
            {
                if (HeavyWork(video) == 0) return false;
                lock (gate)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (boosted >= boostLimit) return false;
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
