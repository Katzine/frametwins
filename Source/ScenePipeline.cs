using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FrameTwins
{
    internal static partial class SceneVariantMatcher
    {
        // Optional producer of the existing versioned .scene records. The
        // normal matcher is still the only consumer: a missing, invalid or
        // stale record always takes the original CPU Describe path.
        internal sealed class ScenePipeline : IDisposable
        {
            private const int Capacity = SceneWorker.Capacity;
            private readonly CancellationToken cancel;
            private readonly BlockingCollection<Job> queue = new BlockingCollection<Job>(16384);
            private Task task;
            private volatile bool disabled;
            private int retained;

            private sealed class Job
            {
                internal string Path, Version, Destination;
                internal int Count;
                internal byte[] Data;
            }

            internal ScenePipeline(CancellationToken token) { cancel = token; }

            // Called by the timeline readers after verifying or publishing an
            // immutable timeline. Never block the decoders waiting on a GPU.
            internal void Offer(string path, string version, int count, byte[] decoded)
            {
                if (disabled || version == null || path == null || count <= 0 || count > 24 * 3600 * Rate ||
                    (decoded != null && decoded.Length != count * Bytes)) return;
                string destination = Path.ChangeExtension(path, ".scene");
                if (File.Exists(destination)) return;
                lock (queue)
                {
                    if (disabled) return;
                    if (task == null)
                    {
                        // Lack of a worker thread must never turn a successfully
                        // decoded video into a skipped file.
                        try
                        {
                            task = Task.Factory.StartNew(Process, CancellationToken.None,
                                TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        }
                        catch (TaskSchedulerException) { disabled = true; return; }
                        catch (System.Security.SecurityException) { disabled = true; return; }
                    }
                    // Reuse decoded bytes where possible. Retain at most one
                    // additional batch. The rest can use the verified disk copy.
                    if (decoded != null)
                    {
                        if (retained + count > Capacity) decoded = null;
                        else Interlocked.Add(ref retained, count);
                    }
                    if (!queue.TryAdd(new Job { Path = path, Version = version, Destination = destination,
                        Count = count, Data = decoded }) && decoded != null) Interlocked.Add(ref retained, -count);
                }
            }

            private void Process()
            {
                try
                {
                    using (var worker = new SceneWorker(0, cancel))
                    {
                        var batch = new Batch(worker, cancel);
                        foreach (var job in queue.GetConsumingEnumerable(cancel))
                        {
                            cancel.ThrowIfCancellationRequested();
                            try { batch.Append(job); }
                            finally
                            {
                                if (job.Data != null)
                                {
                                    job.Data = null;
                                    Interlocked.Add(ref retained, -job.Count);
                                }
                            }
                        }
                        batch.Flush();
                    }
                }
                catch (Exception)
                {
                    // No retry on a failing device in this pass. Nothing from
                    // an unverified batch has been made visible to the matcher.
                    lock (queue)
                    {
                        disabled = true;
                        Job discarded;
                        while (queue.TryTake(out discarded)) { }
                    }
                }
            }

            public void Dispose()
            {
                // All producers have returned before disposal. Finish the last
                // partial batch before either matcher looks up a descriptor.
                queue.CompleteAdding();
                if (task != null) task.GetAwaiter().GetResult();
                queue.Dispose();
            }

            private sealed class Batch
            {
                private readonly SceneWorker worker;
                private readonly CancellationToken cancel;
                private readonly List<Job> jobs = new List<Job>();
                private readonly byte[] pixels = new byte[Capacity * Bytes], age = new byte[Capacity],
                    result = new byte[Capacity * DescriptorBytes];
                private int used;

                internal Batch(SceneWorker device, CancellationToken token)
                {
                    worker = device;
                    cancel = token;
                }

                private static void Read(FileStream file, byte[] buffer, int offset, int length)
                {
                    while (length > 0)
                    {
                        int n = file.Read(buffer, offset, length);
                        if (n == 0) throw new EndOfStreamException();
                        offset += n;
                        length -= n;
                    }
                }

                internal void Append(Job job)
                {
                    if (used + job.Count > Capacity) Flush();
                    if (job.Data != null) Buffer.BlockCopy(job.Data, 0, pixels, used * Bytes, job.Count * Bytes);
                    else
                    {
                        // A failed or replaced timeline belongs to the regular
                        // reader, which performs its own checks and warnings.
                        using (var file = new FileStream(job.Path, FileMode.Open, FileAccess.Read,
                            FileShare.Read | FileShare.Delete, 65536, FileOptions.SequentialScan))
                        {
                            if (file.Length != (long)job.Count * Bytes || MediaVersions.StreamVersion(file) != job.Version) return;
                            if (job.Count > Capacity) { LongTimeline(job, file); return; }
                            Read(file, pixels, used * Bytes, job.Count * Bytes);
                        }
                    }
                    for (int i = 0; i < job.Count; i++) age[used + i] = (byte)Math.Min(i, Rate);
                    used += job.Count;
                    jobs.Add(job);
                    if (used >= Capacity / 2) Flush();
                }

                private void Analyze(int count)
                {
                    worker.Compute(pixels, age, result, count);
                    if (!ValidateBatch(pixels, age, result, count, cancel))
                        throw new InvalidDataException("GPU scene validation failed.");
                }

                internal void Flush()
                {
                    if (used == 0) return;
                    Analyze(used);
                    int offset = 0;
                    foreach (var job in jobs)
                    {
                        cancel.ThrowIfCancellationRequested();
                        PublishDescriptors(job.Destination, job.Version, result, offset, job.Count, cancel);
                        offset += job.Count * DescriptorBytes;
                    }
                    used = 0;
                    jobs.Clear();
                }

                private void LongTimeline(Job job, FileStream file)
                {
                    // Carry the preceding second across dispatches. Its four
                    // warm-up descriptors are validated but never published.
                    var complete = new byte[job.Count * DescriptorBytes];
                    for (int written = 0; written < job.Count; )
                    {
                        cancel.ThrowIfCancellationRequested();
                        int overlap = written == 0 ? 0 : Rate;
                        int count = Math.Min(Capacity, job.Count - written + overlap);
                        if (overlap != 0) Buffer.BlockCopy(pixels, (Capacity - Rate) * Bytes, pixels, 0, Rate * Bytes);
                        Read(file, pixels, overlap * Bytes, (count - overlap) * Bytes);
                        for (int i = 0; i < count; i++) age[i] = (byte)Math.Min(i, Rate);
                        Analyze(count);
                        Buffer.BlockCopy(result, overlap * DescriptorBytes, complete, written * DescriptorBytes,
                            (count - overlap) * DescriptorBytes);
                        written += count - overlap;
                    }
                    PublishDescriptors(job.Destination, job.Version, complete, 0, job.Count, cancel);
                }
            }
        }
    }
}
