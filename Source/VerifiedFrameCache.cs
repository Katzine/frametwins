using System;
using System.Collections.Generic;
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
            private readonly int pageLimit;
            private int allocated;
            private readonly Stack<byte[]> free = new Stack<byte[]>();
            private readonly Dictionary<FrameKey, Sequence> ready = new Dictionary<FrameKey, Sequence>();
            private readonly LinkedList<Sequence> idle = new LinkedList<Sequence>();
            // Shared by both verification passes, independent of picture eviction.
            internal readonly VerificationWarnings Warnings = new VerificationWarnings();
            internal int Hits { get; private set; }

            internal VerifiedFrameCache() : this(96 * 1024 * 1024) { }

            internal VerifiedFrameCache(int budgetBytes)
            {
                pageLimit = Math.Max(0, budgetBytes) / PageBytes;
            }

            internal Sequence Open(string decoder, VideoItem video, double seek, double fps, int limit)
            {
                if (pageLimit == 0 || limit <= 0 || video.ExternalMediaDependencies ||
                    String.IsNullOrEmpty(video.ToolVersion)) return null;
                // Hold has already validated the same open file by NTFS identity
                // or by its complete digest on volumes without a usable journal.
                string version = video.NeedsContentProof ? video.ReviewDigest : video.MediaVersion;
                if (String.IsNullOrEmpty(version)) return null;
                var key = Tuple.Create(decoder, video.Path, version, video.ToolVersion, seek, fps);
                lock (ready)
                {
                    Sequence item;
                    if (ready.TryGetValue(key, out item))
                    {
                        // Different caps agree only if neither could have stopped FFmpeg.
                        if (item.Limit != limit && (item.Count >= item.Limit || item.Count >= limit)) return null;
                        if (item.Readers++ == 0) idle.Remove(item.Node);
                        Hits++;
                        return item;
                    }
                }
                // Reserve room for at least a pair. Skip large streams without
                // changing the original decoder's limits or blocking other workers.
                if (limit > pageLimit / 2 * PageFrames) return null;
                return new Sequence(this, key, limit);
            }

            // The same fixed budget covers in-flight writes, pinned readers, idle
            // entries and recycled pages. Eviction never touches an active reader.
            private byte[] Rent()
            {
                lock (ready)
                {
                    if (free.Count == 0)
                    {
                        if (allocated < pageLimit)
                        {
                            allocated++;
                            return new byte[PageBytes];
                        }
                        if (idle.Count == 0) return null;
                        var oldest = idle.First.Value;
                        idle.RemoveFirst();
                        ready.Remove(oldest.Key);
                        Recycle(oldest.Pages);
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
