using System;
using System.Collections.Generic;
using System.Threading;
using FrameKey = System.Tuple<string, string, string, string, double, double>;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // One pool per scan, shared by the independent native verifiers. It stores
        // pictures and timestamp observations, never a pair's coverage decision.
        internal sealed class VerifiedFrameCache
        {
            private const int PageFrames = 8;
            private const int FrameBytes = ClipTimingChecks.PictureBytes;
            private const int PageBytes = PageFrames * FrameBytes;
            private readonly bool adaptive;
            private int pageLimit, lastCheck, allocated;
            private readonly Stack<byte[]> free = new Stack<byte[]>();
            private readonly Dictionary<FrameKey, Sequence> ready = new Dictionary<FrameKey, Sequence>();
            private readonly HashSet<FrameKey> writing = new HashSet<FrameKey>();
            private readonly LinkedList<Sequence> idle = new LinkedList<Sequence>();
            // Shared by both verification passes, independent of picture eviction.
            internal readonly VerificationWarnings Warnings = new VerificationWarnings();
            internal int Hits { get; private set; }

            internal VerifiedFrameCache() : this(Budget()) { adaptive = true; }

            internal VerifiedFrameCache(int budgetBytes)
            {
                pageLimit = Math.Max(0, budgetBytes) / PageBytes;
                lastCheck = Environment.TickCount;
            }

            private static int Budget()
            {
                // Reuse the query planner's physical/commit headroom estimate.
                // Query buffers are released before verification starts.
                return (int)Math.Max(96L << 20, Math.Min(384L << 20, QueryMemo.Budget() / 2));
            }

            private void Adjust()
            {
                int now = Environment.TickCount;
                if (!adaptive || unchecked((uint)(now - lastCheck)) < 1000) return;
                lastCheck = now;
                pageLimit = Budget() / PageBytes;
                // Discard spare pages first. Pinned readers and active writers
                // retain their pages until their own operation releases them.
                while (allocated > pageLimit)
                {
                    if (free.Count == 0 && !Evict()) break;
                    free.Pop();
                    allocated--;
                }
            }

            private static FrameKey Key(string decoder, VideoItem video, double seek, double fps, int limit)
            {
                if (limit <= 0 || video.ExternalMediaDependencies ||
                    String.IsNullOrEmpty(video.ToolVersion)) return null;
                // Hold has already validated the same open file by NTFS identity
                // or by its complete digest on volumes without a usable journal.
                string version = video.NeedsContentProof ? video.ReviewDigest : video.MediaVersion;
                if (String.IsNullOrEmpty(version)) return null;
                return Tuple.Create(decoder, video.Path, version, video.ToolVersion, seek, fps);
            }

            internal Sequence Open(string decoder, VideoItem video, double seek, double fps, int limit)
            {
                lock (ready)
                {
                    Adjust();
                    return Acquire(Key(decoder, video, seek, fps, limit), limit);
                }
            }

            private Sequence Acquire(FrameKey key, int limit)
            {
                if (key == null || pageLimit == 0) return null;
                Sequence item;
                if (ready.TryGetValue(key, out item))
                {
                    // Different caps agree only if neither could have stopped FFmpeg.
                    if (item.Limit != limit && (item.Count >= item.Limit || item.Count >= limit)) return null;
                    if (item.Readers++ == 0) idle.Remove(item.Node);
                    Hits++;
                    return item;
                }
                // Reserve room for at least a pair. Oversize requests decode normally.
                if (limit > pageLimit / 2 * PageFrames) return null;
                return new Sequence(this, key, limit);
            }

            // Acquire both sequences or neither before starting either FFmpeg
            // process. A -> B and B -> A can never wait for each other. No
            // consumer sees a partial decode, even when the first pair fails.
            internal Pair OpenPair(string decoder, VideoItem clip, double clipFps, int clipLimit,
                VideoItem source, double seek, double sourceFps, int sourceLimit, CancellationToken cancel)
            {
                var a = Key(decoder, clip, 0, clipFps, clipLimit);
                var b = Key(decoder, source, seek, sourceFps, sourceLimit);
                lock (ready)
                {
                    while (true)
                    {
                        cancel.ThrowIfCancellationRequested();
                        Adjust();
                        if (!Busy(a, clipLimit) && !Busy(b, sourceLimit))
                            return new Pair(this, Acquire(a, clipLimit), Acquire(b, sourceLimit));
                        Monitor.Wait(ready, 100);
                    }
                }
            }

            private bool Busy(FrameKey key, int limit)
            {
                return key != null && limit <= pageLimit / 2 * PageFrames && writing.Contains(key);
            }

            internal sealed class Pair : IDisposable
            {
                private readonly VerifiedFrameCache owner;
                private readonly FrameKey first, second;
                private Sequence shorter, longer;
                private bool disposed;

                internal Pair(VerifiedFrameCache owner, Sequence clip, Sequence source)
                {
                    this.owner = owner;
                    shorter = clip; longer = source;
                    if (clip != null && clip.Count == 0) first = clip.Key;
                    if (source != null && source.Count == 0) second = source.Key;
                    if (first != null) owner.writing.Add(first);
                    if (second != null) owner.writing.Add(second);
                }

                // Ownership transfers to the corresponding FrameReader. If a
                // launch fails before the second reader opens, unpin it here.
                internal Sequence TakeClip() { var item = shorter; shorter = null; return item; }
                internal Sequence TakeSource() { var item = longer; longer = null; return item; }

                public void Dispose()
                {
                    lock (owner.ready)
                    {
                        if (disposed) return;
                        disposed = true;
                        if (shorter != null) TakeClip().Release(0, 0, 0, 0, false);
                        if (longer != null) TakeSource().Release(0, 0, 0, 0, false);
                        if (first != null) owner.writing.Remove(first);
                        if (second != null) owner.writing.Remove(second);
                        if (first != null || second != null) Monitor.PulseAll(owner.ready);
                    }
                }
            }

            private bool Evict()
            {
                if (idle.Count == 0) return false;
                var oldest = idle.First.Value;
                idle.RemoveFirst();
                ready.Remove(oldest.Key);
                Recycle(oldest.Pages);
                return true;
            }

            // The same budget covers in-flight writes, pinned readers, idle
            // entries and recycled pages. Eviction never touches an active reader.
            private byte[] Rent()
            {
                lock (ready)
                {
                    Adjust();
                    if (allocated > pageLimit) return null;
                    if (free.Count == 0)
                    {
                        if (allocated < pageLimit)
                        {
                            allocated++;
                            return new byte[PageBytes];
                        }
                        if (!Evict()) return null;
                    }
                    return free.Pop();
                }
            }

            private void Recycle(List<byte[]> pages)
            {
                foreach (byte[] page in pages) free.Push(page);
                pages.Clear();
            }

            // A sequence starts with one private writer. Once published its data
            // is immutable, and each reader copies into its own working buffers.
            internal sealed class Sequence
            {
                private readonly VerifiedFrameCache owner;
                internal readonly FrameKey Key;
                internal readonly int Limit;
                internal readonly LinkedListNode<Sequence> Node;
                internal readonly List<byte[]> Pages = new List<byte[]>();
                internal int Readers, Count, FirstIrregular;
                internal double FirstTime, LastTime;
                internal bool RegularWithinTwoMs;

                internal Sequence(VerifiedFrameCache owner, FrameKey key, int limit)
                {
                    this.owner = owner;
                    Key = key;
                    Limit = limit;
                    Node = new LinkedListNode<Sequence>(this);
                }

                internal bool Append(int index, byte[] picture)
                {
                    if (index % PageFrames == 0)
                    {
                        byte[] page = owner.Rent();
                        if (page == null)
                        {
                            lock (owner.ready) owner.Recycle(Pages);
                            return false;
                        }
                        Pages.Add(page);
                    }
                    Buffer.BlockCopy(picture, 0, Pages[index / PageFrames], (index % PageFrames) * FrameBytes, FrameBytes);
                    return true;
                }

                internal void CopyTo(int index, byte[] picture)
                {
                    Buffer.BlockCopy(Pages[index / PageFrames], (index % PageFrames) * FrameBytes, picture, 0, FrameBytes);
                }

                internal void Release(int count, double first, double last, int irregular, bool regular)
                {
                    lock (owner.ready)
                    {
                        if (Count != 0)
                        {
                            if (--Readers == 0) owner.idle.AddLast(Node);
                            return;
                        }
                        // Another worker may have finished the same read first.
                        if (count == 0 || count > Limit || owner.ready.ContainsKey(Key))
                        {
                            owner.Recycle(Pages);
                            return;
                        }
                        Count = count;
                        FirstTime = first;
                        LastTime = last;
                        FirstIrregular = irregular;
                        RegularWithinTwoMs = regular;
                        owner.ready.Add(Key, this);
                        owner.idle.AddLast(Node);
                    }
                }
            }
        }
    }
}
