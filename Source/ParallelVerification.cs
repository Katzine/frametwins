using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // A transition check and a timing retry can encounter the same problem.
        // Only suppress the repeated notification, never either check or its notes.
        internal sealed class VerificationWarnings
        {
            private readonly HashSet<Tuple<VideoItem, VideoItem, int, Type, int, string>> seen =
                new HashSet<Tuple<VideoItem, VideoItem, int, Type, int, string>>();

            internal void Report(VideoItem source, VideoItem clip, int offset, Exception error, Action<string> warn)
            {
                var read = error as FrameReadException;
                string detail = read == null ? error.Message : read.Describe(clip);
                var key = Tuple.Create(source, clip, offset, error.GetType(), error.HResult, detail);
                lock (seen) if (!seen.Add(key)) return;
                warn(clip.Path + " (checking against " + source.Path + ", offset " +
                    (offset / (double)Rate).ToString("0.##", CultureInfo.InvariantCulture) + " s): " + detail);
            }
        }

        private sealed class FrameReadException : IOException
        {
            private readonly string path;
            internal readonly int ReversedTailCount;
            internal FrameReadException(string path, string message) : base(message) { this.path = path; }
            internal FrameReadException(string path, int count)
                : this(path, "The final two video timestamps are out of order. Review the ending before deleting.")
            {
                ReversedTailCount = count;
            }

            internal bool IsTailOf(VideoItem clip) { return path == clip.Path && ReversedTailCount > 0; }

            internal string Describe(VideoItem clip)
            {
                return (path == clip.Path ? "Clip" : "Source video") + " \u00b7 " + Message;
            }
        }

        // One original visit to a pair. Keep the results in scan order even
        // when the worker handling a later pair finishes first.
        private sealed class VerificationStep
        {
            internal readonly VideoItem Source, Clip;
            internal VerificationStep Next;
            internal PartialPair Seed, Added;
            internal int Offset;
            internal bool Forward, Reverse;
            private List<string> warnings;

            internal VerificationStep(VideoItem source, VideoItem clip)
            {
                Source = source;
                Clip = clip;
            }

            internal void Warn(string message)
            {
                if (warnings == null) warnings = new List<string>();
                warnings.Add(message);
            }

            internal void Apply(Action<string> warn, List<PartialPair> matches)
            {
                if (warnings != null) foreach (string message in warnings) warn(message);
                if (Forward) Source.RecordCoverage(Clip);
                if (Reverse) Clip.RecordCoverage(Source);
                if (Added != null) matches.Add(Added);
            }
        }

        private sealed partial class ClipTimingChecks
        {
            internal VerificationStep Current;

            // Both directions require an independent proof. Only the calling
            // thread writes to the shared VideoItem coverage sets after joining.
            private void RecordCoverage(VideoItem source, VideoItem clip)
            {
                if (Current == null) source.RecordCoverage(clip);
                else if (source == Current.Source && clip == Current.Clip) Current.Forward = true;
                else if (source == Current.Clip && clip == Current.Source) Current.Reverse = true;
                else throw new InvalidOperationException("Coverage does not belong to this video pair.");
            }
        }

        private sealed class VerificationPlan
        {
            private readonly List<VerificationStep> steps = new List<VerificationStep>();
            private readonly List<VerificationStep> jobs = new List<VerificationStep>();
            private readonly Dictionary<Tuple<VideoItem, VideoItem>, VerificationStep> tails =
                new Dictionary<Tuple<VideoItem, VideoItem>, VerificationStep>();

            // Link every offset of the same pair into one job. The source
            // matcher may also consult the reverse placement of equal-length
            // videos. Review-only jobs always check one direction.
            internal void Add(Tuple<VideoItem, VideoItem> pair, VerificationStep step, bool bothDirections)
            {
                VerificationStep tail;
                if (!tails.TryGetValue(pair, out tail) && bothDirections && pair.Item1.Duration == pair.Item2.Duration)
                {
                    var reverse = Tuple.Create(pair.Item2, pair.Item1);
                    if (tails.TryGetValue(reverse, out tail)) pair = reverse;
                }
                if (tail == null) jobs.Add(step);
                else tail.Next = step;
                tails[pair] = step;
                steps.Add(step);
            }

            internal void Run(string stage, IProgress<ScanProgress> progress, CancellationToken cancel,
                Action<VerificationStep, CancellationToken> verify, Action<string> warn, List<PartialPair> matches = null)
            {
                cancel.ThrowIfCancellationRequested();
                if (jobs.Count == 0) return;
                tails.Clear();
                Report(progress, stage, 0, jobs.Count);
                int completed = 0;
                var clock = Stopwatch.StartNew();
                using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    var options = new ParallelOptions { MaxDegreeOfParallelism = 3,
                        CancellationToken = stop.Token, TaskScheduler = TaskScheduler.Default };
                    ExceptionDispatchInfo failure = null;
                    try
                    {
                        // Job costs range from a cache lookup to an entire clip.
                        // Take one at a time so a worker cannot reserve a long tail.
                        Parallel.ForEach(Partitioner.Create(jobs, EnumerablePartitionerOptions.NoBuffering), options, first =>
                        {
                            try
                            {
                                options.CancellationToken.ThrowIfCancellationRequested();
                                verify(first, options.CancellationToken);
                                if (progress != null) lock (clock)
                                {
                                    if (++completed == jobs.Count || clock.ElapsedMilliseconds >= 100)
                                    {
                                        Report(progress, stage, completed, jobs.Count);
                                        clock.Restart();
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                // Stop the other decoders, join them, and surface
                                // the original failure rather than their cancellation.
                                if (Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null) == null)
                                    stop.Cancel();
                                throw;
                            }
                        });
                    }
                    catch
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (failure != null) failure.Throw();
                        throw;
                    }
                }
                foreach (var step in steps)
                {
                    cancel.ThrowIfCancellationRequested();
                    step.Apply(warn, matches);
                }
            }
        }
    }
}
