using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace FrameTwins
{
    internal static partial class PartialMatcher
    {
        // Reservoirs depend on every indexed file and its absolute position. Reuse a
        // batch only if its complete ordered membership and its old queries still agree.
        private sealed class StrictComparisonReuse : IDisposable
        {
            private const int MaxKeys = 16384;
            private const long KeyBudget = 8L << 20, EvidenceBudget = 16L << 20, IndexBudget = 128L << 20;
            private static int busy;
            private static Snapshot retained;
            private readonly List<Timeline> pins = new List<Timeline>();
            private readonly Snapshot next = new Snapshot();
            private Snapshot previous;
            private int prefix;
            private readonly Dictionary<VideoItem, int> positions = new Dictionary<VideoItem, int>();

            private struct Input
            {
                public string Path, Media, Tool, Raw;
                public long Duration;
                public int Frames;

                public bool Same(Input other)
                {
                    return Path == other.Path && Media == other.Media && Tool == other.Tool && Raw == other.Raw
                        && Frames == other.Frames && Duration == other.Duration;
                }
            }

            private sealed class Snapshot
            {
                public readonly List<Input> Inputs = new List<Input>();
                public readonly Dictionary<int, Batch> Batches = new Dictionary<int, Batch>();
                public long IndexBytes, EvidenceBytes;
            }

            private sealed class Batch
            {
                public int End;
                public PreparedIndex Index;
                public SavedMatch[] Matches;
                public long EvidenceBytes;
            }

            // Store positions rather than retaining VideoItems from a previous scan.
            private struct SavedMatch
            {
                public int A, B;
                public double StartA, StartB, Seconds, PreviewOffset, MeanError;
                public MotionSamples MotionA, MotionB;
                public bool IsSceneVariant;

                public PartialPair Restore(List<Timeline> lines)
                {
                    lines[A].Motion = MotionA;
                    lines[B].Motion = MotionB;
                    return new PartialPair { A = lines[A].Video, B = lines[B].Video, StartA = StartA, StartB = StartB,
                        Seconds = Seconds, PreviewOffset = PreviewOffset, MeanError = MeanError, MotionA = MotionA,
                        MotionB = MotionB, IsSceneVariant = IsSceneVariant };
                }
            }

            public static StrictComparisonReuse Open(List<Timeline> lines, CancellationToken cancel)
            {
                if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return null;
                var run = new StrictComparisonReuse();
                try
                {
                    run.previous = retained;
                    retained = null;
                    run.PinInputs(lines, cancel);
                    return run;
                }
                catch
                {
                    run.Dispose();
                    throw;
                }
            }

            private void PinInputs(List<Timeline> lines, CancellationToken cancel)
            {
                long bytes = 0;
                for (int i = 0; i < Math.Min(lines.Count, MaxKeys); i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    var line = lines[i];
                    var video = line.Video;
                    if (video.MediaVersion == null || video.ToolVersion == null || line.RawVersion == null || line.File == null) break;
                    FileStream stream = null;
                    try
                    {
                        // Block replacement and in-place writes until all reused comparisons
                        // finish. An unavailable or unversioned file ends the reusable prefix.
                        stream = new FileStream(line.File, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (stream.Length != (long)line.Frames * FrameBytes) break;
                        string raw = MediaVersions.StreamVersion(stream);
                        if (raw != line.RawVersion) break;
                        bytes += 512L + 2L * (video.Path.Length + video.MediaVersion.Length + video.ToolVersion.Length + raw.Length);
                        if (bytes > KeyBudget) break;
                        var key = new Input { Path = video.Path, Media = video.MediaVersion, Tool = video.ToolVersion,
                            Raw = raw, Duration = BitConverter.DoubleToInt64Bits(video.Duration), Frames = line.Frames };
                        next.Inputs.Add(key);
                        positions.Add(video, i);
                        pins.Add(line);
                        line.PinnedRaw = stream;
                        stream = null;
                        if (prefix == i && previous != null && i < previous.Inputs.Count && key.Same(previous.Inputs[i])) prefix++;
                    }
                    catch (Exception ex)
                    {
                        if (!Recoverable(ex)) throw;
                        break;
                    }
                    finally { if (stream != null) stream.Dispose(); }
                }
                if (previous != null)
                {
                    // Release mismatched suffixes before retaining any new indexes.
                    previous.Inputs.Clear();
                    foreach (int start in new List<int>(previous.Batches.Keys))
                        if (previous.Batches[start].End > prefix) Take(start);
                }
            }

            private Batch Take(int batch)
            {
                Batch old;
                if (previous == null || !previous.Batches.TryGetValue(batch, out old)) return null;
                previous.Batches.Remove(batch);
                previous.EvidenceBytes -= old.EvidenceBytes;
                if (old.Index != null) previous.IndexBytes -= old.Index.Bytes;
                return old;
            }

            public PreparedIndex Replay(int batch, int end, List<Timeline> lines, List<PartialPair> matches,
                CancellationToken cancel, ref int firstQuery)
            {
                Batch old = Take(batch);
                if (old == null || end != old.End || end > prefix) return null;
                foreach (var match in old.Matches)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (match.B >= prefix) break; // Prior results are in query order.
                    matches.Add(match.Restore(lines));
                }
                firstQuery = prefix;
                return old.Index;
            }

            public void Save(int batch, int end, List<Timeline> lines, Dictionary<uint, Bucket> index,
                PreparedIndex prepared, List<PartialPair> matches, int mark)
            {
                if (end > next.Inputs.Count) return;
                long available = EvidenceBudget - next.EvidenceBytes - (previous == null ? 0 : previous.EvidenceBytes);
                long bytes = 256;
                int limit = mark;
                for (; limit < matches.Count; limit++)
                {
                    var pair = matches[limit];
                    if (!positions.ContainsKey(pair.B)) break;
                    // Overcount shared immutable motion maps to give retained state a hard ceiling.
                    bytes += 192L + MotionBytes(pair.MotionA) + MotionBytes(pair.MotionB);
                    if (bytes > available) return;
                }
                if (bytes > available) return;
                var found = new SavedMatch[limit - mark];
                for (int i = mark; i < limit; i++)
                {
                    var p = matches[i];
                    found[i - mark] = new SavedMatch { A = positions[p.A], B = positions[p.B], StartA = p.StartA,
                        StartB = p.StartB, Seconds = p.Seconds, PreviewOffset = p.PreviewOffset, MeanError = p.MeanError,
                        IsSceneVariant = p.IsSceneVariant, MotionA = p.MotionA, MotionB = p.MotionB };
                }
                // The last batch can grow on append, so its index may be incomplete next time.
                // Keep its small evidence record, but reserve resident RGB/index space for closed batches.
                if (end == lines.Count - 1) prepared = null;
                else if (prepared == null && index != null)
                    prepared = PreparedIndex.Capture(lines, batch, end, index,
                        IndexBudget - next.IndexBytes - (previous == null ? 0 : previous.IndexBytes));
                next.Batches.Add(batch, new Batch { End = end, Index = prepared, Matches = found, EvidenceBytes = bytes });
                next.EvidenceBytes += bytes;
                if (prepared != null) next.IndexBytes += prepared.Bytes;
            }

            private static long MotionBytes(MotionSamples motion)
            {
                return motion == null ? 0 : 64 + 8L * motion.Words.Length;
            }

            public void Commit() { if (next.Batches.Count != 0) retained = next; }
            public void Dispose()
            {
                try
                {
                    foreach (var line in pins)
                    {
                        line.PinnedRaw.Dispose();
                        line.PinnedRaw = null;
                    }
                }
                finally { Interlocked.Exchange(ref busy, 0); }
            }
        }

        private sealed class PreparedIndex
        {
            private Dictionary<uint, Bucket> index;
            private byte[][] data;
            private DarkFrame[][] dark;
            public long Bytes;

            public static PreparedIndex Capture(List<Timeline> lines, int start, int end,
                Dictionary<uint, Bucket> index, long available)
            {
                // Conservative allowances include dictionary spare capacity, list objects and array headers.
                long bytes = 1024L + index.Count * 128L;
                for (int i = start; i < end && bytes <= available; i++)
                {
                    var line = lines[i];
                    if (line.Data == null || line.Dark == null) return null;
                    bytes += 128L + line.Data.Length + 72L * line.Dark.Length;
                }
                if (bytes > available) return null;
                foreach (var bucket in index.Values)
                {
                    if (bucket.Repeated != null) bytes += 136L + 8L * bucket.Repeated.Hits.Capacity;
                    if (bytes > available) return null;
                }
                var result = new PreparedIndex { index = index, Bytes = bytes,
                    data = new byte[end - start][], dark = new DarkFrame[end - start][] };
                for (int i = start; i < end; i++)
                {
                    result.data[i - start] = lines[i].Data;
                    result.dark[i - start] = lines[i].Dark;
                }
                return result;
            }

            public Dictionary<uint, Bucket> Restore(int start, List<Timeline> lines)
            {
                for (int i = 0; i < data.Length; i++)
                {
                    lines[start + i].Data = data[i];
                    lines[start + i].Dark = dark[i];
                }
                return index;
            }
        }
    }
}
