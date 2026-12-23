using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace FrameTwins
{
    // Match spatial motion and shot layout across different renderings of a scene.
    // RGB is used to locate changes and contours, never compared between costumes.
    internal static partial class SceneVariantMatcher
    {
        private const int Width = 12, Height = 8, Bytes = Width * Height * 3, Cells = 60, Rate = PartialMatcher.Rate;
        private const int BatchFrames = 64000, BucketLimit = 40, Bands = 8;
        private const int ShortMinimum = 4 * Rate, LongMinimum = 6 * Rate;
        private const double ActiveFraction = .55, StrongFraction = .73, StrongMotion = .66, StrongLayout = .56;
        private static readonly ulong[,] masks = MakeMasks();

        internal sealed class Source
        {
            internal readonly VideoItem Video;
            internal string Path;
            internal string DescriptorPath;
            internal string RawVersion;
            internal readonly int Count;
            internal MotionSamples Motion;
            internal bool HasShortWindow, HasLongWindow;
            internal DescriptorPlan Plan;
            internal bool KeepDescriptors;
            internal Frame[] Descriptors;
            internal Source(VideoItem video, string path, int frames) { Video = video; Path = path; Count = frames; }

            internal void SetMotion(MotionSamples motion)
            {
                if (Motion != null && Motion.Words.SequenceEqual(motion.Words)) return;
                Motion = motion;
                HasShortWindow = HasLongWindow = false;
                // A shared window cannot have more jointly active samples than either video has on its own.
                const int shortWindow = ShortMinimum - Rate, longWindow = LongMinimum - Rate;
                const uint shortMask = (1u << shortWindow) - 1, longMask = (1u << longWindow) - 1;
                uint recent = 0;
                for (int i = Rate; i < Count; i++)
                {
                    recent = (recent << 1) | (uint)(motion.Words[i >> 6] >> (i & 63) & 1UL);
                    int length = i - Rate + 1;
                    if (!HasShortWindow && length >= shortWindow && SceneVariantMatcher.Count(recent & shortMask) >= shortWindow * ActiveFraction)
                        HasShortWindow = true;
                    if (!HasLongWindow && length >= longWindow && SceneVariantMatcher.Count(recent & longMask) >= longWindow * ActiveFraction)
                        HasLongWindow = true;
                    if (HasShortWindow && HasLongWindow) break;
                }
            }
        }

        internal struct Frame
        {
            internal ulong Fast, Slow, X, Y;
            internal byte FastCount, SlowCount, Edges, Red, Green, Blue;
            internal bool Active { get { return SlowCount >= 3 && SlowCount < 54 && FastCount >= 2 && Edges >= 6; } }
        }

        // The full-length pass can use a reordered subset of the same sources.
        // Share one allowance with that pass, including arrays outside its subset.
        internal sealed class DescriptorPlan
        {
            private const long Fallback = 32L << 20, Maximum = 576L << 20;
            private readonly IList<Source> all;
            private long budget;

            [StructLayout(LayoutKind.Sequential)]
            private struct MemoryStatus
            {
                internal uint Size, Load;
                internal long TotalPhysical, FreePhysical, TotalCommit, FreeCommit;
                internal long TotalVirtual, FreeVirtual, FreeExtended;
            }

            [DllImport("kernel32.dll")]
            private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

            private static long Budget(long totalPhysical, long freePhysical, long freeCommit)
            {
                // Leave 2 GiB for the OS, query buffers and other scan work. Use at
                // most one eighth of the remaining headroom and 1/32 of physical RAM.
                long spare = Math.Min(freePhysical, freeCommit) - (2L << 30);
                long bytes = Math.Min(Maximum, Math.Min(totalPhysical / 32, spare / 8));
                return Math.Max(Fallback, bytes / (16L << 20) * (16L << 20));
            }

            internal DescriptorPlan(IList<Source> sources) { all = sources; }

            internal void Adjust(CancellationToken cancel)
            {
                cancel.ThrowIfCancellationRequested();
                var status = new MemoryStatus { Size = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
                Apply(GlobalMemoryStatusEx(ref status) ?
                    Budget(status.TotalPhysical, status.FreePhysical, status.FreeCommit) : Fallback, cancel);
            }

            private void Apply(long left, CancellationToken cancel)
            {
                // Check between batches. Under pressure only release references,
                // never promote or reread an evicted source to refill the allowance.
                if (budget != 0 && left >= budget) return;
                bool initial = budget == 0;
                budget = left;
                // Later sources get queried by the most batches. Each Frame uses
                // 40 bytes with padding; allow extra space for each array header.
                for (int i = all.Count - 1; i >= 0; i--)
                {
                    cancel.ThrowIfCancellationRequested();
                    Source source = all[i];
                    if (initial) source.Plan = this;
                    else if (!source.KeepDescriptors) continue;
                    long size = 64L + 40L * source.Count;
                    source.KeepDescriptors = source.RawVersion != null && source.Path != null && size <= left;
                    if (source.KeepDescriptors) left -= size;
                    else source.Descriptors = null;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Count(ulong v)
        {
            v -= (v >> 1) & 0x5555555555555555UL;
            v = (v & 0x3333333333333333UL) + ((v >> 2) & 0x3333333333333333UL);
            return (int)((((v + (v >> 4)) & 0x0F0F0F0F0F0F0F0FUL) * 0x0101010101010101UL) >> 56);
        }

        private static ulong[,] MakeMasks()
        {
            var result = new ulong[Bands, 4];
            var rng = new Random(12277);
            for (int band = 0; band < Bands; band++)
            {
                var positions = Enumerable.Range(0, Cells).OrderBy(n => rng.Next()).Take(16).ToList();
                for (int i = 0; i < positions.Count; i++)
                    result[band, i < 5 ? 0 : i < 11 ? 1 : i < 14 ? 2 : 3] |= 1UL << positions[i];
            }
            return result;
        }

        private static ulong Key(Frame f, int band)
        {
            ulong selected = (f.Fast & masks[band, 0]) | (f.Slow & masks[band, 1]) |
                (f.X & masks[band, 2]) | (f.Y & masks[band, 3]);
            return (selected & (selected - 1)) == 0 ? 0 : selected | ((ulong)(band + 1) << 60);
        }

        private static int ColorDifference(byte[] a, int p, byte[] b, int q, int r, int g, int blue)
        {
            return Math.Max(PixelMath.AbsDifference(a[p] - b[q] - r),
                Math.Max(PixelMath.AbsDifference(a[p + 1] - b[q + 1] - g), PixelMath.AbsDifference(a[p + 2] - b[q + 2] - blue)));
        }

        private sealed class Sample
        {
            internal readonly byte[] Pixels = new byte[Bytes];
            internal int RedTotal, GreenTotal, BlueTotal;
        }

        private static Frame Describe(Sample sample, Sample last, Sample earlier, int[][] measurements, int[] maxima)
        {
            Array.Clear(maxima, 0, maxima.Length);
            byte[] now = sample.Pixels;
            int red = 0, green = 0, blue = 0;
            for (int y = 1; y < Height - 1; y++)
                for (int x = 1; x < Width - 1; x++)
                {
                    int p = 3 * (y * Width + x);
                    red += now[p]; green += now[p + 1]; blue += now[p + 2];
                }
            // A difference of channel totals gives the same scene-wide exposure change.
            // Store before comparing because the first sample also serves as its own history.
            sample.RedTotal = red; sample.GreenTotal = green; sample.BlueTotal = blue;
            int fastRed = (red - last.RedTotal) / Cells, fastGreen = (green - last.GreenTotal) / Cells, fastBlue = (blue - last.BlueTotal) / Cells;
            int slowRed = (red - earlier.RedTotal) / Cells, slowGreen = (green - earlier.GreenTotal) / Cells, slowBlue = (blue - earlier.BlueTotal) / Cells;
            int cell = 0;
            for (int y = 1; y < Height - 1; y++)
                for (int x = 1; x < Width - 1; x++, cell++)
                {
                    int p = 3 * (y * Width + x);
                    measurements[0][cell] = ColorDifference(now, p, last.Pixels, p, fastRed, fastGreen, fastBlue);
                    measurements[1][cell] = ColorDifference(now, p, earlier.Pixels, p, slowRed, slowGreen, slowBlue);
                    measurements[2][cell] = ColorDifference(now, p, now, p - 3, 0,0,0);
                    measurements[3][cell] = ColorDifference(now, p, now, p - Width * 3, 0,0,0);
                    for (int i = 0; i < 4; i++) maxima[i] = Math.Max(maxima[i], measurements[i][cell]);
                }
            var f = new Frame { Red = (byte)(red / Cells), Green = (byte)(green / Cells), Blue = (byte)(blue / Cells) };
            for (int i = 0; i < 4; i++)
            {
                int threshold = Math.Max(i < 2 ? 5 : 7, maxima[i] / 5);
                ulong mask = 0;
                for (int j = 0; j < Cells; j++) if (measurements[i][j] >= threshold) mask |= 1UL << j;
                if (i == 0) f.Fast = mask;
                else if (i == 1) f.Slow = mask;
                else if (i == 2) f.X = mask;
                else f.Y = mask;
            }
            f.FastCount = (byte)Count(f.Fast); f.SlowCount = (byte)Count(f.Slow);
            f.Edges = (byte)(Count(f.X) + Count(f.Y));
            return f;
        }

        private static Frame[] Read(Source source, CancellationToken cancel, Action<string> warn)
        {
            return ReadTimeline(source, cancel, warn, null);
        }

        private static Frame[] ReadTimeline(Source source, CancellationToken cancel, Action<string> warn, double[] luma)
        {
            cancel.ThrowIfCancellationRequested();
            if (source.Path == null) return null;
            try
            {
                using (var input = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    65536, FileOptions.SequentialScan))
                {
                    if (input.Length != (long)source.Count * Bytes) throw new IOException("The timeline changed during the scan.");
                    // This handle denies writes and continues to identify this generation if the cache file is replaced.
                    string version = source.RawVersion;
                    if (version != null && MediaVersions.StreamVersion(input) != version)
                        throw new IOException("The timeline changed during the scan.");
                    if (luma == null && source.Descriptors != null) return source.Descriptors;
                    if (luma == null && version == null && source.DescriptorPath != null)
                        version = FileStamp.CacheVersion(input.SafeFileHandle);
                    if (luma == null && version != null)
                    {
                        Frame[] saved = ReadDescriptors(source, version, cancel);
                        if (saved != null)
                        {
                            if (source.KeepDescriptors) source.Descriptors = saved;
                            return saved;
                        }
                    }
                    var result = new Frame[source.Count];
                    var history = Enumerable.Range(0, Rate + 1).Select(i => new Sample()).ToArray();
                    var measurements = Enumerable.Range(0, 4).Select(i => new int[Cells]).ToArray();
                    var maxima = new int[4];
                    var motion = new MotionSamples(source.Count);
                    for (int i = 0; i < result.Length; i++)
                    {
                        if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                        var now = history[i % history.Length];
                        int read = 0;
                        while (read < Bytes)
                        {
                            int count = input.Read(now.Pixels, read, Bytes - read);
                            if (count == 0) throw new EndOfStreamException("Incomplete scene timeline.");
                            read += count;
                        }
                        result[i] = Describe(now, history[Math.Max(0, i - 1) % history.Length],
                            history[Math.Max(0, i - Rate) % history.Length], measurements, maxima);
                        if (luma != null)
                            for (int j = 0; j < Bytes; j += 3)
                                luma[(i * Bytes + j) / 3] = .299 * now.Pixels[j] + .587 * now.Pixels[j + 1] + .114 * now.Pixels[j + 2];
                        if (i >= Rate && result[i].Active) motion.Words[i >> 6] |= 1UL << (i & 63);
                    }
                    if (luma != null && source.Motion != null && !source.Motion.Words.SequenceEqual(motion.Words)) return null;
                    source.SetMotion(motion);
                    if (luma != null) return result;
                    if (version != null) SaveDescriptors(source.DescriptorPath, version, result, cancel);
                    if (source.KeepDescriptors) source.Descriptors = result;
                    return result;
                }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)) throw;
                if (luma == null) source.Path = null;
                warn(source.Video.Path + " (similar scenes): " + ex.Message);
                return null;
            }
        }

        // Keep the index shared, but count and sample each video's occurrences
        // independently. A common key in a third video must never evict a hit,
        // change a weight, or push this pair past the repeated-key cutoff.
        private sealed class Bucket
        {
            internal int File, KeyId, Seen, First;
            internal Bucket Previous;
            internal List<int> More;

            internal void Record(int time, Random random)
            {
                if (++Seen == 1) First = time;
                else if (Seen <= BucketLimit)
                {
                    if (More == null) More = new List<int>(1);
                    More.Add(time);
                }
                else if (Seen <= 256)
                {
                    int slot = random.Next(Seen);
                    if (slot == 0) First = time;
                    else if (slot < BucketLimit) More[slot - 1] = time;
                }
                else More = null;
            }
        }

        private static void Index(Dictionary<ulong, Bucket> index, Frame[] frames, int file, CancellationToken cancel)
        {
            // Restart the same sequence for each file, regardless of scan order.
            var random = new Random(371);
            int step = Math.Max(2, (frames.Length + 16383) / 16384);
            for (int f = Rate; f < frames.Length; f += step)
            {
                if ((f % 128) < step) cancel.ThrowIfCancellationRequested();
                if (!frames[f].Active) continue;
                for (int band = 0; band < Bands; band++)
                {
                    ulong key = Key(frames[f], band);
                    if (key == 0) continue;
                    Bucket bucket;
                    if (!index.TryGetValue(key, out bucket) || bucket.File != file)
                    {
                        bucket = new Bucket { File = file, KeyId = bucket == null ? index.Count : bucket.KeyId, Previous = bucket };
                        index[key] = bucket;
                    }
                    bucket.Record(f, random);
                }
            }
        }

        // One scratch space per worker. Link query positions by key and tally
        // one peer at a time. Memory depends on the index and longest query,
        // never the product of the number of peers and the number of offsets.
        private sealed class OffsetVotes
        {
            private readonly int[] heads;
            private readonly List<Bucket>[] shared;
            private int[] next = new int[0], scores = new int[0], touched = new int[0];
            private readonly int[] best = new int[6];
            private int step, length;

            internal OffsetVotes(int keys, int files)
            {
                heads = new int[keys];
                shared = new List<Bucket>[files];
            }

            internal void Prepare(Dictionary<ulong, Bucket> index, Frame[] query, int begin, int file, CancellationToken cancel)
            {
                Array.Clear(heads, 0, heads.Length);
                for (int i = 0; i < shared.Length; i++) if (shared[i] != null) shared[i].Clear();
                length = query.Length;
                step = Math.Max(1, (length + 31999) / 32000);
                int entries = ((length + step - 1) / step) * Bands;
                if (next.Length < entries) next = new int[Math.Max(entries, next.Length * 2)];
                int row = 0;
                for (int q = Rate; q < length; q += step, row += Bands)
                {
                    if ((q % 128) < step) cancel.ThrowIfCancellationRequested();
                    if (!query[q].Active) continue;
                    for (int band = 0; band < Bands; band++)
                    {
                        Bucket bucket;
                        if (!index.TryGetValue(Key(query[q], band), out bucket)) continue;
                        int key = bucket.KeyId;
                        if (heads[key] == 0)
                            for (var peer = bucket; peer != null; peer = peer.Previous)
                            {
                                if (peer.File >= file || peer.Seen > 256) continue;
                                int i = peer.File - begin;
                                if (shared[i] == null) shared[i] = new List<Bucket>();
                                shared[i].Add(peer);
                            }
                        next[row + band] = heads[key];
                        heads[key] = row + band + 1;
                    }
                }
            }

            // Preserve the original top six, breaking ties by absolute offset
            // and then signed offset, before trying the neighboring frames.
            internal List<int> Alignments(int peer, int frames, CancellationToken cancel)
            {
                var keys = shared[peer];
                if ((keys == null || keys.Count == 0) && Math.Abs(frames - length) > Rate) return null;
                if (scores.Length < length + frames)
                {
                    scores = new int[Math.Max(length + frames, scores.Length * 2)];
                    touched = new int[scores.Length];
                }
                int count = 0, positions = 0;
                if (keys != null)
                    foreach (var key in keys)
                    {
                        int weight = key.Seen <= 6 ? 3 : key.Seen <= 32 ? 2 : 1;
                        for (int n = heads[key.KeyId] - 1; n >= 0; n = next[n] - 1)
                        {
                            if ((positions++ & 1023) == 0) cancel.ThrowIfCancellationRequested();
                            int shift = length - (Rate + n / Bands * step);
                            int slot = key.First + shift;
                            if (scores[slot] == 0) touched[count++] = slot;
                            scores[slot] += weight;
                            if (key.More == null) continue;
                            foreach (int time in key.More)
                            {
                                slot = time + shift;
                                if (scores[slot] == 0) touched[count++] = slot;
                                scores[slot] += weight;
                            }
                        }
                    }
                int used = 0;
                for (int i = 0; i < count; i++)
                {
                    int slot = touched[i];
                    if (scores[slot] < 4) continue;
                    int j = used;
                    while (j > 0 && Before(slot, best[j - 1]))
                    {
                        if (j < best.Length) best[j] = best[j - 1];
                        j--;
                    }
                    if (j < best.Length) best[j] = slot;
                    if (used < best.Length) used++;
                }
                for (int i = 0; i < count; i++) scores[touched[i]] = 0;
                var offsets = new List<int>(2 + 3 * used) { 0, frames - length };
                for (int i = 0; i < used; i++)
                {
                    int offset = best[i] - length;
                    offsets.Add(offset); offsets.Add(offset - 1); offsets.Add(offset + 1);
                }
                return offsets;
            }

            private bool Before(int a, int b)
            {
                if (scores[a] != scores[b]) return scores[a] > scores[b];
                int x = Math.Abs(a - length), y = Math.Abs(b - length);
                return x == y ? a < b : x < y;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double Motion(ref Frame a, ref Frame b)
        {
            return (double)Count(a.Fast & b.Fast) / Math.Max(1, a.FastCount + b.FastCount) +
                (double)Count(a.Slow & b.Slow) / Math.Max(1, a.SlowCount + b.SlowCount);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double Layout(ref Frame a, ref Frame b)
        {
            return 2.0 * (Count(a.X & b.X) + Count(a.Y & b.Y)) / Math.Max(1, a.Edges + b.Edges);
        }

        private struct Evidence
        {
            internal double Motion, Layout, Advantage;
            internal int Samples, Strong;
            internal void Add(Evidence e, int sign)
            {
                Motion += sign * e.Motion; Layout += sign * e.Layout; Advantage += sign * e.Advantage;
                Samples += sign * e.Samples; Strong += sign * e.Strong;
            }
        }

        private static Evidence Measure(Frame[] a, Frame[] b, int x, int y, int first, int last)
        {
            var e = new Evidence();
            if (!a[x].Active || !b[y].Active) return e;
            e.Motion = Motion(ref a[x], ref b[y]);
            e.Layout = Layout(ref a[x], ref b[y]);
            // The right pose at the right time should score better than this same
            // actor/background at other times. A stationary overlay cannot supply this evidence.
            // Keep discovery permissive through fades. Recheck the selected
            // short alignment against active controls in both directions.
            double control = 0; int count = 0;
            for (int shift = -9; shift <= 9; shift += 6)
            {
                int p = y + shift;
                if (p < first || p >= last) continue;
                control += .75 * Motion(ref a[x], ref b[p]) + .25 * Layout(ref a[x], ref b[p]);
                count++;
            }
            e.Samples = 1;
            e.Advantage = .75 * e.Motion + .25 * e.Layout - control / Math.Max(1, count);
            e.Strong = e.Motion >= StrongMotion && e.Layout >= StrongLayout ? 1 : 0;
            return e;
        }

        private static bool Accept(Evidence e, int window)
        {
            return e.Samples >= window * ActiveFraction && e.Strong >= e.Samples * StrongFraction && e.Motion >= e.Samples * .725 &&
                e.Layout >= e.Samples * .62 && e.Advantage >= e.Samples * TimingMargin;
        }

        private static bool GoodBoundary(Frame a, Frame b)
        {
            return Layout(ref a, ref b) >= .58 && a.FastCount > 1 && b.FastCount > 1 &&
                2.0 * Count(a.Fast & b.Fast) >= .62 * (a.FastCount + b.FastCount);
        }

        private struct FrameRun
        {
            internal int First, End;
            internal int Length { get { return End - First; } }
        }

        private static int MinimumFrames(VideoItem left, VideoItem right)
        {
            return Math.Min(left.Duration, right.Duration) <= 30 ? ShortMinimum : LongMinimum;
        }

        private static bool CanVerifyScene(Source left, Source right)
        {
            return MinimumFrames(left.Video, right.Video) == ShortMinimum
                ? left.HasShortWindow && right.HasShortWindow : left.HasLongWindow && right.HasLongWindow;
        }

        private static IEnumerable<FrameRun> MatchingRuns(Frame[] a, Frame[] b, int offset, int minimum, CancellationToken cancel)
        {
            int start = Math.Max(0, -offset), end = Math.Min(b.Length, a.Length - offset);
            if (end - start < minimum) yield break;
            // The first second is the time history of the first motion observations.
            int first = start + Rate, window = minimum - Rate;
            if (!HasPossibleWindow(a, b, offset, first, end, window, cancel)) yield break;
            var buffer = new Evidence[window]; var total = new Evidence();
            int run = -1, previous = -1;
            for (int q = first; q < end; q++)
            {
                if ((q & 255) == 0) cancel.ThrowIfCancellationRequested();
                int slot = (q - first) % window;
                total.Add(buffer[slot], -1);
                buffer[slot] = Measure(a, b, q + offset, q, first, end);
                total.Add(buffer[slot], 1);
                if (q - first + 1 < window || !Accept(total, window)) continue;
                if (run < 0 || q - previous > Rate)
                {
                    if (run >= 0) yield return new FrameRun { First = run, End = previous + 1 };
                    run = q - window + 1;
                }
                previous = q;
            }
            if (run >= 0) yield return new FrameRun { First = run, End = previous + 1 };
        }

        private static bool HasPossibleWindow(Frame[] a, Frame[] b, int offset, int first, int end,
            int window, CancellationToken cancel)
        {
            // Accept requires at least this many strong, jointly active samples in one window.
            // Check that necessary condition before scoring motion against time-shifted controls.
            int needed = (int)Math.Ceiling(Math.Ceiling(window * ActiveFraction) * StrongFraction);
            uint recent = 0;
            int strong = 0;
            for (int q = first; q < end; q++)
            {
                if ((q & 255) == 0) cancel.ThrowIfCancellationRequested();
                strong -= (int)((recent >> (window - 1)) & 1);
                recent <<= 1;
                int x = q + offset;
                if (!a[x].Active || !b[q].Active ||
                    Motion(ref a[x], ref b[q]) < StrongMotion || Layout(ref a[x], ref b[q]) < StrongLayout) continue;
                recent |= 1;
                if (++strong >= needed) return true;
            }
            return false;
        }

        private static PartialPair VerifyRun(Source left, Frame[] a, Source right, Frame[] b, int offset,
            FrameRun run, int minimum, CancellationToken cancel)
        {
            int start = Math.Max(0, -offset), from = run.First, until = run.End;
            // A sliding window can straddle the edit between a splash and the main video.
            while (from < until && !GoodBoundary(a[from + offset], b[from])) from++;
            while (until > from && !GoodBoundary(a[until - 1 + offset], b[until - 1])) until--;
            int history = Math.Max(start, from - Rate);
            while (from > history && GoodBoundary(a[from - 1 + offset], b[from - 1])) from--;
            if (from == start + 1 && Layout(ref a[start + offset], ref b[start]) >= .62) from = start;
            double tA = (from + offset) / (double)Rate, tB = from / (double)Rate;
            double length = Math.Min((until - from) / (double)Rate, Math.Min(left.Video.Duration - tA, right.Video.Duration - tB));
            if (length < minimum / (double)Rate - .04) return null;
            var combined = new Evidence();
            for (int q = from + Rate; q < until; q++)
            {
                if ((q & 255) == 0) cancel.ThrowIfCancellationRequested();
                combined.Add(Measure(a, b, q + offset, q, from + Rate, until), 1);
            }
            if (!Accept(combined, until - from - Rate)) return null;
            var pair = new PartialPair { A = left.Video, B = right.Video, StartA = tA, StartB = tB, Seconds = length,
                PreviewOffset = length * .5, MeanError = 1 - combined.Motion / combined.Samples,
                MotionA = left.Motion, MotionB = right.Motion, IsSceneVariant = true };
            CheckShortBody(pair, a, b);
            return pair;
        }

        private static PartialPair Compare(Source left, Frame[] a, Source right, Frame[] b, List<int> offsets,
            PartialPair previous, CancellationToken cancel)
        {
            var edges = new PartialEdgeMatches();
            var primary = new Dictionary<int, PartialPair>();
            var alternatives = new List<PartialPair>();
            var titleSections = new List<PartialPair>();
            int minimum = MinimumFrames(left.Video, right.Video);
            var alignments = offsets.Distinct().ToList();
            foreach (int offset in alignments)
            {
                int longest = 0;
                int checkedThrough = -1;
                int previousSeed = 0;
                foreach (var run in MatchingRuns(a, b, offset, minimum, cancel))
                {
                    var found = VerifyRun(left, a, right, b, offset, run, minimum, cancel);
                    // Discard only this animation. A shorter independent run
                    // at the same offset must still be able to win.
                    if (found != null && found.OpeningRangeOnly) continue;
                    if (found != null && found.AfterSharedSlate)
                        found = SceneAfterTitleCut(found, a, b, offset) ?? found;
                    if (run.Length > longest) { longest = run.Length; primary[offset] = found; }
                    if (found != null)
                    {
                        RefineClosing(edges, found, a, b, offset, minimum, cancel);
                        if (run.End > checkedThrough)
                        {
                            int sectionEnd;
                            var section = OpeningSection(found, a, b, offset, previousSeed, cancel, out sectionEnd);
                            checkedThrough = Math.Max(checkedThrough, sectionEnd);
                            previousSeed = Math.Max(previousSeed, (int)Math.Round(found.StartB * Rate));
                            if (section != null)
                            {
                                edges.RecordCorroborated(true, section);
                                titleSections.Add(section);
                            }
                        }
                        if (edges.Consider(found)) alternatives.Add(found);
                    }
                }
            }
            if (edges.HasNearEdges)
            {
                foreach (int offset in alignments)
                {
                    CorroborateBoundary(edges, left, a, right, b, offset, true, cancel);
                    CorroborateBoundary(edges, left, a, right, b, offset, false, cancel);
                }
            }
            edges.CompleteOpenings(titleSections.Concat(alternatives), p => p.DifferentAfter ||
                FollowingDiverges(p, a, b));
            // A longer opening can be recognized at a later offset, after a loop
            // provisionally won another alignment. Recheck those early candidates
            // before choosing the best remaining passage at each offset.
            var byOffset = new Dictionary<int, PartialPair>();
            foreach (var found in alternatives)
                if (!edges.Suppresses(found)) KeepEligible(byOffset, found, previous, a, b, cancel);
            foreach (var found in edges.EligibleNearEdges()) KeepEligible(byOffset, found, previous, a, b, cancel);
            PartialPair best = null;
            foreach (int offset in alignments)
            {
                PartialPair found;
                if (!primary.TryGetValue(offset, out found)) continue;
                // A longer raw window can fail verification while a shorter scene
                // passes. Once the pair's outro is confirmed, retain that scene.
                if (found == null && !edges.HasVerifiedClosing) continue;
                if (found == null || edges.Suppresses(found))
                {
                    if (!byOffset.TryGetValue(offset, out found)) continue;
                }
                else if (!Additional(found, previous, a, b, cancel)) continue;
                if (best == null || found.Seconds * (1 - found.MeanError) > best.Seconds * (1 - best.MeanError)) best = found;
            }
            if (best != null && best.Seconds < .5 * Math.Min(best.A.Duration, best.B.Duration))
            {
                var source = left.Video.Duration > right.Video.Duration ? left : right;
                var clip = source == left ? right : left;
                if (ExcerptGroups.HasSourceDuration(source.Video, clip.Video))
                    best.CompanionRange = FindCompanion(source, best, previous, alternatives.Concat(edges.EligibleNearEdges()),
                        edges, a, b, cancel);
            }
            if (best != null && previous == null)
                best.CheckVariantPictures = NeedsVariantPictures(best, a, b);
            return best;
        }

        // Only revisit a pair that already survived the regular intro/outro and
        // scene checks. Two independent hits can establish excerpt membership,
        // but the time between them is never included in either reported range.
        private static PartialPair FindCompanion(Source source, PartialPair best, PartialPair strict, IEnumerable<PartialPair> candidates,
            PartialEdgeMatches edges, Frame[] a, Frame[] b, CancellationToken cancel)
        {
            double duration = Math.Min(best.A.Duration, best.B.Duration);
            int offset = (int)Math.Round((best.StartA - best.StartB) * Rate);
            PartialPair picked = null;
            foreach (var other in candidates)
            {
                cancel.ThrowIfCancellationRequested();
                if (other == best || (picked != null && picked.Seconds >= other.Seconds) ||
                    other.Seconds + best.Seconds < .5 * duration ||
                    (int)Math.Round((other.StartA - other.StartB) * Rate) != offset ||
                    edges.Suppresses(other) || !Additional(other, strict, a, b, cancel)) continue;
                var first = best.StartB < other.StartB ? best : other;
                var last = first == best ? other : best;
                int start = (int)Math.Round(first.StartB * Rate);
                int end = (int)Math.Round((last.StartB + last.Seconds) * Rate);
                int from = (int)Math.Round((first.StartB + first.Seconds) * Rate);
                int until = (int)Math.Round(last.StartB * Rate);
                if (from > until || until - from > 5 * Rate || start < Math.Max(0, -offset) ||
                    end > Math.Min(b.Length, a.Length - offset)) continue;
                // Require a nearly complete placement in the body of the longer
                // video. A shared title or credits cannot supply either anchor.
                int shift = source.Video == best.A ? offset : 0;
                if (end - start < .85 * duration * Rate || AtBoundary(source, start + shift, true) ||
                    AtBoundary(source, end - 1 + shift, false)) continue;
                bool gap = GapAgrees(a, b, offset, start, end, from, until);
                if (!gap && (picked != null || until - from < Rate ||
                    (best.PendingCompanion != null && best.PendingCompanion.Seconds >= other.Seconds))) continue;
                if (!CompatibleRange(a, b, offset, start, end, cancel) ||
                    ContradictoryMotion(a, b, offset, start, end, cancel)) continue;
                if (gap) picked = other;
                else best.PendingCompanion = other;
            }
            if (picked != null) best.PendingCompanion = null;
            return picked;
        }

        private static bool GapAgrees(Frame[] a, Frame[] b, int offset, int start, int end, int from, int until)
        {
            // One sample at each boundary can inherit motion from the preceding
            // cut. Require the interior itself to beat time-shifted controls.
            if (until - from >= Rate) { from++; until--; }
            var evidence = new Evidence();
            for (int q = from; q < until; q++)
            {
                if (ClearlyDifferent(a[q + offset], b[q])) return false;
                evidence.Add(Measure(a, b, q + offset, q, start, end), 1);
            }
            return evidence.Samples >= (until - from) * ActiveFraction &&
                evidence.Strong >= evidence.Samples * StrongFraction &&
                evidence.Motion >= evidence.Samples * StrongMotion &&
                evidence.Layout >= evidence.Samples * .62 && evidence.Advantage >= evidence.Samples * .083;
        }

        private static void KeepEligible(Dictionary<int,PartialPair> byOffset, PartialPair found, PartialPair previous,
            Frame[] a, Frame[] b, CancellationToken cancel)
        {
            int offset = (int)Math.Round((found.StartA - found.StartB) * Rate);
            PartialPair current;
            if (byOffset.TryGetValue(offset, out current) && (found.Seconds < current.Seconds ||
                (found.Seconds == current.Seconds && found.StartB >= current.StartB))) return;
            if (Additional(found, previous, a, b, cancel)) byOffset[offset] = found;
        }

        private static bool Additional(PartialPair found, PartialPair strict, Frame[] left, Frame[] right, CancellationToken cancel)
        {
            if (strict == null) return true;
            double a = strict.A == found.A ? strict.StartA : strict.StartB;
            double b = strict.A == found.A ? strict.StartB : strict.StartA;
            if (Math.Abs((found.StartA - found.StartB) - (a - b)) > .5) return true;
            // A sliding window can straddle the edit point of an ordinary literal
            // match. Any claimed extension must supply its own matched motion.
            int offset = (int)Math.Round((found.StartA - found.StartB) * Rate);
            int start = (int)Math.Round(found.StartB * Rate);
            int end = Math.Min(right.Length, Math.Min(left.Length - offset, (int)Math.Round((found.StartB + found.Seconds) * Rate)));
            int minimum = MinimumFrames(found.A, found.B);
            return ExtraRange(left, right, offset, start, Math.Min(end, (int)Math.Round(b * Rate)), minimum, cancel) ||
                ExtraRange(left, right, offset, Math.Max(start,(int)Math.Round((b + strict.Seconds) * Rate)), end, minimum, cancel);
        }

        private static bool ExtraRange(Frame[] a, Frame[] b, int offset, int start, int end, int minimum, CancellationToken cancel)
        {
            if (end - start < minimum) return false;
            int first = start + Rate;
            var score = new Evidence();
            for (int q = first; q < end; q++)
            {
                if ((q & 255) == 0) cancel.ThrowIfCancellationRequested();
                score.Add(Measure(a,b,q + offset,q,first,end),1);
            }
            return Accept(score, end - first);
        }

        internal static bool CoversWholeVideo(double duration, double start, double seconds)
        {
            double slack = Math.Min(1.25, Math.Max(.5, duration * .01));
            return start <= slack && duration - start - seconds <= slack + .04 && seconds >= duration * .9 - .04;
        }

        private static bool CompatibleFrame(Frame a, Frame b)
        {
            if (a.Active || b.Active) return Layout(ref a, ref b) >= .52 && Motion(ref a, ref b) >= .55;
            int color = Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue)));
            // A plain title or fade has no contours. Its color is meaningful only
            // for checking a quiet stretch around action that already matched.
            if (a.Edges < 6 || b.Edges < 6) return a.Edges < 6 && b.Edges < 6 && color <= 24;
            return color <= 72 && Layout(ref a, ref b) >= .62;
        }

        private static bool ClearlyDifferent(Frame a, Frame b)
        {
            if (!CompatibleFrame(a, b)) return true;
            int color = Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue)));
            return color >= 36 && Layout(ref a, ref b) < .78 && Motion(ref a, ref b) < .80;
        }

        private static void CheckShortBody(PartialPair pair, Frame[] a, Frame[] b)
        {
            if (PartialEdgeMatches.MayBeClosing(pair, a.Length, b.Length))
                CheckClosingPictures(pair, a, b);
            if (PartialEdgeMatches.NeedsBodyEvidence(pair))
                PartialEdgeMatches.CheckShortBody(pair, (x,y) => x < a.Length && y < b.Length &&
                    DifferentBodyPicture(a, b, x, y));
            if (!PartialEdgeMatches.FollowsLeadingCards(pair)) return;
            PartialEdgeMatches.CheckSharedSlate(pair, (x,y) => Math.Min(a[x].Edges, b[y].Edges) >= 6 &&
                Layout(ref a[x], ref b[y]) >= .78 && Math.Abs(a[x].Red - b[y].Red) <= 16 &&
                Math.Abs(a[x].Green - b[y].Green) <= 16 && Math.Abs(a[x].Blue - b[y].Blue) <= 16,
                (x,y) => x < a.Length && y < b.Length && ClearlyDifferent(a[x], b[y]));
        }

        private static bool DifferentBodyPicture(Frame[] a, Frame[] b, int x, int y)
        {
            // In a trimmed copy the first second has no full motion history.
            // Do not count that missing history as a different scene before an
            // apparent outro when both detailed pictures already line up.
            if (Math.Min(a.Length, b.Length) <= 30 * Rate && (x < Rate) != (y < Rate))
            {
                Frame u = a[x], v = b[y];
                if (Math.Min(u.Edges, v.Edges) >= 6 && Layout(ref u, ref v) >= .70 &&
                    Math.Abs(u.Red - v.Red) <= 16 && Math.Abs(u.Green - v.Green) <= 16 &&
                    Math.Abs(u.Blue - v.Blue) <= 16) return false;
            }
            return ClearlyDifferent(a[x], b[y]);
        }

        private static void CheckClosingPictures(PartialPair p, Frame[] a, Frame[] b)
        {
            int endA = PictureEnd(p.MotionA, a), endB = PictureEnd(p.MotionB, b);
            PartialEdgeMatches.CheckClosing(p, endA, endB, (x,y) => {
                Frame left = a[x], right = b[y];
                if (Math.Min(left.Edges, right.Edges) < 6) return CompatibleFrame(left, right);
                return Layout(ref left, ref right) >= .80 || BoundaryAgreement(left, right);
            });
        }

        private static int PictureEnd(MotionSamples motion, Frame[] data)
        {
            return motion.EndingHold(f => data[f].Red < 12 && data[f].Green < 12 && data[f].Blue < 12,
                (x,y) => {
                    Frame a = data[x], b = data[y];
                    return Math.Abs(a.Red - b.Red) <= 4 && Math.Abs(a.Green - b.Green) <= 4 &&
                        Math.Abs(a.Blue - b.Blue) <= 4 && !a.Active &&
                        ((a.Edges < 4 && b.Edges < 4) || Layout(ref a, ref b) >= .94);
                });
        }

        private static bool AtBoundary(Source source, int frame, bool opening)
        {
            double position = (frame + (opening ? 0 : 1)) / (double)Rate;
            double gap = opening ? position : source.Video.Duration - position;
            return PartialEdgeMatches.AtEdge(gap, position, 0, source.Motion, opening);
        }

        // Sliding windows can join an opening and the next shot across a
        // short break. Split only at a hard cut in BOTH copies after visibly
        // different pictures. The new shot must pass on its own, without
        // borrowing even the first second of motion from the opening.
        private static PartialPair SceneAfterTitleCut(PartialPair title, Frame[] a, Frame[] b, int offset)
        {
            int first = (int)Math.Round(title.StartB * Rate);
            int end = first + (int)Math.Round(title.Seconds * Rate);
            int lastCut = Math.Min(first + 12 * Rate, end - LongMinimum);
            int gap = 0;
            for (int i = first + LongMinimum; i <= lastCut; i++)
            {
                int x = i + offset;
                Frame u = a[x], v = b[i];
                if (!BoundaryAgreement(u, v) && Math.Max(Math.Abs(u.Red - v.Red),
                    Math.Max(Math.Abs(u.Green - v.Green), Math.Abs(u.Blue - v.Blue))) >= 80)
                { gap++; continue; }
                bool cut = gap >= 3 && Layout(ref a[x - 1], ref u) < .60 &&
                    Layout(ref b[i - 1], ref v) < .60 && Layout(ref u, ref v) >= .90;
                gap = 0;
                if (!cut) continue;
                var score = new Evidence();
                for (int q = i + Rate; q < end; q++)
                    score.Add(Measure(a, b, q + offset, q, i + Rate, end), 1);
                int window = end - i - Rate;
                if (!Accept(score, window) || score.Samples < .75 * window ||
                    score.Motion < .90 * score.Samples || score.Layout < .90 * score.Samples) continue;
                double seconds = (end - i) / (double)Rate;
                var shot = new PartialPair { A = title.A, B = title.B, StartA = x / (double)Rate,
                    StartB = i / (double)Rate, Seconds = seconds, PreviewOffset = seconds * .5,
                    MotionA = title.MotionA, MotionB = title.MotionB, IsSceneVariant = true,
                    MeanError = 1 - score.Motion / score.Samples };
                if (!PartialEdgeMatches.FollowsLeadingCards(shot)) return shot;
            }
            return null;
        }

        private static bool BoundaryAgreement(Frame l, Frame r)
        {
            int color = Math.Max(Math.Abs(l.Red - r.Red), Math.Max(Math.Abs(l.Green - r.Green), Math.Abs(l.Blue - r.Blue)));
            if (l.Edges < 6 || r.Edges < 6) return l.Edges < 6 && r.Edges < 6 && color <= 14;
            double layout = Layout(ref l, ref r);
            return (color <= 24 && layout >= .78) || (layout >= .88 && Motion(ref l, ref r) >= .88);
        }

        private static bool FollowingDiverges(PartialPair p, Frame[] a, Frame[] b)
        {
            int offset = (int)Math.Round((p.StartA - p.StartB) * Rate);
            return PartialEdgeMatches.DifferentFollowingFootage(p,
                (x,y) => x < a.Length && y < b.Length && ClearlyDifferent(a[x], b[y])) ||
                DifferentAfterOpening(a, b, offset, (int)Math.Round((p.StartB + p.Seconds) * Rate),
                    Math.Min(b.Length, a.Length - offset));
        }

        private static int ExtendTitleEdge(Frame[] a, Frame[] b, int offset, int edge, int stop,
            int step, CancellationToken cancel)
        {
            int committed = edge, last = edge, misses = 0, count = 0, agreed = 0;
            for (int q = edge + step; q != stop; q += step)
            {
                if ((q & 127) == 0) cancel.ThrowIfCancellationRequested();
                count++;
                if (BoundaryAgreement(a[q + offset], b[q])) { last = q; misses = 0; agreed++; }
                else if (++misses == 3) break;
                if (count < 2 * Rate) continue;
                if (agreed < .8 * count) return committed;
                committed = last;
                count = agreed = 0;
            }
            // Exclude the terminal cut itself when checking the final partial block.
            return agreed > 0 && agreed >= .8 * (count - misses) ? last : committed;
        }

        private static PartialPair OpeningSection(PartialPair p, Frame[] a, Frame[] b, int offset, int previousSeed,
            CancellationToken cancel, out int end)
        {
            int start = (int)Math.Round(p.StartB * Rate);
            end = (int)Math.Round((p.StartB + p.Seconds) * Rate);
            // Each alignment is visited in playback order. Earlier sections already
            // supply their own evidence, so repeated seeds need only overlap them.
            int first = Math.Max(Math.Min(previousSeed, start), -offset), last = Math.Min(b.Length, a.Length - offset);
            if (CoversWholeVideo(p.A.Duration, p.StartA, p.Seconds) ||
                CoversWholeVideo(p.B.Duration, p.StartB, p.Seconds) || last - end < 3 * Rate) return null;
            // The moving-window matcher can return only the energetic part of an
            // otherwise continuous title. Use aligned contours to find its cuts.
            start = ExtendTitleEdge(a, b, offset, start, first - 1, -1, cancel);
            end = ExtendTitleEdge(a, b, offset, end - 1, last, 1, cancel) + 1;
            var section = new PartialPair { A = p.A, B = p.B, StartA = (start + offset) / (double)Rate,
                StartB = start / (double)Rate, Seconds = (end - start) / (double)Rate,
                MotionA = p.MotionA, MotionB = p.MotionB, IsSceneVariant = true };
            if (!FollowingDiverges(section, a, b)) return null;
            section.DifferentAfter = true;
            return section;
        }

        private static void RefineClosing(PartialEdgeMatches edges, PartialPair p, Frame[] a, Frame[] b, int offset,
            int minimum, CancellationToken cancel)
        {
            // A motion window may start in unrelated action before the shared credits.
            // Require independent evidence for both the different lead and the matching ending
            // before attributing that overhang to the window.
            double limit = Math.Min(PartialEdgeMatches.Limit(p.A), PartialEdgeMatches.Limit(p.B));
            if (p.Seconds <= limit || p.Seconds > limit + minimum / (double)Rate ||
                CoversWholeVideo(p.A.Duration, p.StartA, p.Seconds) || CoversWholeVideo(p.B.Duration, p.StartB, p.Seconds) ||
                !PartialEdgeMatches.AtEdge(p.A.Duration - p.StartA - p.Seconds, p.StartA, p.Seconds, p.MotionA, false) ||
                !PartialEdgeMatches.AtEdge(p.B.Duration - p.StartB - p.Seconds, p.StartB, p.Seconds, p.MotionB, false)) return;
            int start = (int)Math.Round(p.StartB * Rate);
            int end = Math.Min(b.Length, Math.Min(a.Length - offset, (int)Math.Round((p.StartB + p.Seconds) * Rate)));
            int dissimilar = 0;
            var lead = new Evidence();
            for (int q = start; q < Math.Min(start + minimum, end - minimum); q++)
            {
                int x = q + offset;
                var sample = Measure(a, b, x, q, start, end);
                if (sample.Samples == 0) continue;
                lead.Add(sample, 1);
                int color = Math.Max(Math.Abs(a[x].Red - b[q].Red),
                    Math.Max(Math.Abs(a[x].Green - b[q].Green), Math.Abs(a[x].Blue - b[q].Blue)));
                if (sample.Layout < .75 && (color >= 24 || sample.Motion < .62)) dissimilar++;
                int cut = q + 1;
                double seconds = p.Seconds - (cut - start) / (double)Rate;
                if (lead.Samples < Rate || lead.Advantage >= .045 * lead.Samples || dissimilar < .65 * lead.Samples ||
                    !PartialEdgeMatches.WithinLimit(p.A, p.B, seconds) || !ExtraRange(a, b, offset, cut, cut + minimum, minimum, cancel)) continue;
                var closing = new PartialPair { A = p.A, B = p.B, StartA = (cut + offset) / (double)Rate,
                    StartB = cut / (double)Rate, Seconds = seconds, MotionA = p.MotionA, MotionB = p.MotionB, IsSceneVariant = true };
                CheckShortBody(closing, a, b);
                edges.RecordCorroborated(false, closing);
                return;
            }
        }

        private static void CorroborateBoundary(PartialEdgeMatches edges, Source left, Frame[] a,
            Source right, Frame[] b, int offset, bool opening, CancellationToken cancel)
        {
            // A clip can end one loop earlier or have a different amount of padding.
            // Walk inward at the candidate's playback alignment, from the shared edge.
            int firstB = Math.Max(0, -offset), endB = Math.Min(b.Length, a.Length - offset);
            int step = opening ? 1 : -1, first = opening ? firstB : endB - 1;
            int q = first;
            if (opening)
            {
                // Different still slates can have similar contours at frame zero.
                // Start validating their aligned opening once either picture moves.
                int firstMotion = (int)Math.Min(left.Motion.QuietLeadSeconds * Rate - offset,
                    right.Motion.QuietLeadSeconds * Rate);
                q = Math.Max(q, firstMotion);
            }
            while (q >= firstB && q < endB)
            {
                int x = q + offset;
                if (!AtBoundary(left, x, opening) || !AtBoundary(right, q, opening)) return;
                if (a[x].Edges >= 6 && b[q].Edges >= 6 && !ClearlyDifferent(a[x], b[q])) break;
                q += step;
            }
            first = q;
            double limit = Math.Min(PartialEdgeMatches.Limit(left.Video), PartialEdgeMatches.Limit(right.Video));
            int last = first, agreements = 0, misses = 0;
            int maximum = (int)(Math.Max(limit, 25) * Rate) + 3;
            var motion = new Evidence();
            for (int i = 0; q >= firstB && q < endB; i++, q += step)
            {
                // A long opening can produce several short, separated seed runs.
                // Follow a continuously verified prefix to its actual cut.
                if (i == maximum && (!opening || agreements < .8 * maximum ||
                    motion.Samples < Rate || !Accept(motion, motion.Samples))) return;
                if ((i & 63) == 0) cancel.ThrowIfCancellationRequested();
                int x = q + offset;
                Frame l = a[x], r = b[q];
                // A pair of different animations can share broad layout. Require close
                // colors and contours or unusually strong agreement in both motion and layout.
                if (BoundaryAgreement(l, r))
                {
                    last = q; agreements++; misses = 0;
                    motion.Add(Measure(a, b, x, q, firstB, endB), 1);
                    continue;
                }
                if (++misses < 3) continue;
                // Quiet frames can bridge a fade; matched motion must establish the splash.
                int count = Math.Abs(last - first) + 1;
                if (count < 3 * Rate || agreements < .8 * count ||
                    motion.Samples < Rate || !Accept(motion, motion.Samples)) return;
                double startB = Math.Min(first, last) / (double)Rate;
                var pair = new PartialPair { A = left.Video, B = right.Video, StartA = startB + offset / (double)Rate,
                    StartB = startB, Seconds = count / (double)Rate, MotionA = left.Motion, MotionB = right.Motion };
                CheckShortBody(pair, a, b);
                if (opening && !pair.DifferentAfter && PartialEdgeMatches.NeedsBodyEvidence(pair))
                    pair.DifferentAfter = DifferentAfterOpening(a, b, offset, last + 1, endB);
                edges.RecordCorroborated(opening, pair);
                return;
            }
            // An uninterrupted match could extend well into the main scene.
        }

        private static bool DifferentAfterOpening(Frame[] a, Frame[] b, int offset, int start, int end)
        {
            // Broad framing can survive an edit. Check whether visibly different
            // footage still moves in sync at the alignment proved by the opening.
            const int window = 3 * Rate;
            if (end - start < window) return false;
            for (int region = 0; region <= 4; region++)
            {
                int first = start + region * (end - start - window) / 4, until = first + window;
                int colorError = 0;
                var motion = new Evidence();
                for (int q = first; q < until; q++)
                {
                    Frame left = a[q + offset], right = b[q];
                    int color = Math.Max(Math.Abs(left.Red - right.Red),
                        Math.Max(Math.Abs(left.Green - right.Green), Math.Abs(left.Blue - right.Blue)));
                    colorError += Math.Min(color, 32);
                    motion.Add(Measure(a, b, q + offset, q, first, until), 1);
                }
                if (colorError >= 16 * window && motion.Samples >= 3 &&
                    motion.Advantage < .04 * motion.Samples && motion.Layout < .8 * motion.Samples) return true;
            }
            return false;
        }

        private static bool ContradictoryMotion(Frame[] a, Frame[] b, int offset, int start, int end, CancellationToken cancel)
        {
            // Even the strongest sliding window can straddle an edit. Test a
            // visibly different passage against its own motion, across the full claim.
            int length = 0;
            var different = new Evidence();
            for (int q = start; q < end; q++)
            {
                if ((q & 255) == 0) cancel.ThrowIfCancellationRequested();
                if (!ClearlyDifferent(a[q + offset], b[q]))
                {
                    length = 0; different = new Evidence();
                    continue;
                }
                length++;
                different.Add(Measure(a, b, q + offset, q, start, end), 1);
                if (length >= Rate && different.Samples >= 3 && different.Advantage < .04 * different.Samples) return true;
            }
            return false;
        }

        private static bool CompatibleRange(Frame[] a, Frame[] b, int offset, int start, int end, CancellationToken cancel)
        {
            int misses = 0, movingSamples = 0;
            var evidence = new Evidence();
            uint recent = 0;
            for (int q = start; q < end; q++)
            {
                if ((q & 255) == 0) cancel.ThrowIfCancellationRequested();
                if (a[q + offset].Active || b[q].Active)
                {
                    movingSamples++;
                    evidence.Add(Measure(a, b, q + offset, q, start, end), 1);
                }
                bool miss = !CompatibleFrame(a[q + offset], b[q]);
                if (miss) misses++;
                recent = ((recent << 1) | (miss ? 1u : 0u)) & 255u;
                if (Count(recent) >= 5) return false;
            }
            // A short main scene can precede a much longer shared credits sequence.
            // Check its timing independently once two seconds of motion are available.
            return misses <= Math.Max(2, (end - start) * .3) && (movingSamples < 2 * Rate || Accept(evidence, movingSamples));
        }

        private static PartialPair FullAtOffset(Source left, Frame[] a, Source right, Frame[] b, int offset,
            CancellationToken cancel)
        {
            int first = Math.Max(0, -offset), end = Math.Min(b.Length, a.Length - offset);
            double startA = (first + offset) / (double)Rate, startB = first / (double)Rate;
            double seconds = Math.Min((end - first) / (double)Rate,
                Math.Min(left.Video.Duration - startA, right.Video.Duration - startB));
            if (!CoversWholeVideo(left.Video.Duration, startA, seconds) || !CoversWholeVideo(right.Video.Duration, startB, seconds)) return null;
            // Quickly reject clearly different videos before checking every motion window.
            int samples = 0, agree = 0;
            for (int q = first; q < end; q += Math.Max(1, (end - first) / 24))
            {
                samples++;
                if (CompatibleFrame(a[q + offset], b[q])) agree++;
            }
            if (agree * 2 < samples) return null;
            int minimum = MinimumFrames(left.Video, right.Video);
            var longest = new FrameRun();
            foreach (var run in MatchingRuns(a, b, offset, minimum, cancel))
                if (run.Length > longest.Length) longest = run;
            if (longest.Length == 0) return null;
            var pair = VerifyRun(left, a, right, b, offset, longest, minimum, cancel);
            if (pair == null) return null;
            int from = Math.Max(first, (int)Math.Round(pair.StartB * Rate));
            int until = Math.Min(end, (int)Math.Round((pair.StartB + pair.Seconds) * Rate));
            if (!CompatibleRange(a, b, offset, first, from, cancel) || !CompatibleRange(a, b, offset, until, end, cancel) ||
                ContradictoryMotion(a, b, offset, first, end, cancel)) return null;
            pair.PreviewOffset += pair.StartB - startB;
            pair.StartA = startA; pair.StartB = startB; pair.Seconds = seconds;
            return pair;
        }

        internal static void AddFullMatches(IList<Source> sources, List<PartialPair> matches, IProgress<ScanProgress> progress,
            CancellationToken cancel, Action<string> warn)
        {
            var plan = sources.Count > 0 && sources[0].Plan != null ? sources[0].Plan : new DescriptorPlan(sources);
            CompareBatches(sources, matches, plan, null, progress, cancel, warn);
        }

        internal static void AddMatches(IList<Source> sources, List<PartialPair> matches, IProgress<ScanProgress> progress,
            CancellationToken cancel, Action<string> warn)
        {
            var plan = new DescriptorPlan(sources);
            var ids = sources.Select((s, i) => new { s.Video, Id = i }).ToDictionary(e => e.Video, e => e.Id);
            var strict = new Dictionary<long, PartialPair>();
            foreach (var p in matches)
            {
                int a, b;
                if (ids.TryGetValue(p.A, out a) && ids.TryGetValue(p.B, out b))
                    strict[((long)Math.Min(a,b) << 32) | (uint)Math.Max(a,b)] = p;
            }
            CompareBatches(sources, matches, plan, strict, progress, cancel, warn);
            ReconcileShortVariants(sources, matches, cancel, warn);
        }

        private static void CompareBatches(IList<Source> sources, List<PartialPair> matches, DescriptorPlan plan,
            Dictionary<long, PartialPair> strict, IProgress<ScanProgress> progress, CancellationToken cancel, Action<string> warn)
        {
            const int workers = 4, block = 64;
            bool full = strict == null;
            string stage = full ? "Comparing full-length scenes" : "Comparing similar scenes";
            var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancel };
            var frames = new Frame[sources.Count][];
            for (int begin = 0; begin < sources.Count - 1; )
            {
                plan.Adjust(cancel);
                int end = begin, size = 0;
                var index = full ? null : new Dictionary<ulong, Bucket>();
                while (end < sources.Count - 1 && (end == begin || size + sources[end].Count <= BatchFrames))
                {
                    frames[end] = Read(sources[end], cancel, warn);
                    if (!full && frames[end] != null) Index(index, frames[end], end, cancel);
                    size += sources[end++].Count;
                }
                int firstPeer = begin;
                var votes = new OffsetVotes[workers];
                for (int start = begin + 1; start < sources.Count && firstPeer < end; start += block)
                {
                    cancel.ThrowIfCancellationRequested();
                    int count = Math.Min(block, sources.Count - start);
                    var first = new int[count];
                    for (int j = 0; j < count; j++)
                    {
                        // Full-length sources arrive sorted by duration.
                        if (full)
                            while (firstPeer < end && !Scanner.NearDuration(sources[firstPeer].Video.Duration,
                                sources[start + j].Video.Duration)) firstPeer++;
                        if (firstPeer == end) { count = j; break; }
                        first[j] = firstPeer;
                    }
                    if (count == 0) break;
                    if (progress != null) progress.Report(new ScanProgress { Stage = stage, Done = start, Total = sources.Count });
                    var results = new List<PartialPair>[count];
                    var warnings = new string[count];
                    int next = -1;
                    // All indexed descriptors are read-only. Beyond the batch, only
                    // the worker owning a query reads or updates that source.
                    Parallel.For(0, Math.Min(workers, count), options, worker =>
                    {
                        if (!full && votes[worker] == null) votes[worker] = new OffsetVotes(index.Count, end - begin);
                        int j;
                        while ((j = Interlocked.Increment(ref next)) < count)
                        {
                            cancel.ThrowIfCancellationRequested();
                            int q = start + j;
                            if (first[j] >= q) continue;
                            var right = sources[q];
                            var query = q < end ? frames[q] : Read(right, cancel, message => warnings[j] = message);
                            if (query == null || (!right.HasShortWindow && !right.HasLongWindow)) continue;
                            if (!full) votes[worker].Prepare(index, query, begin, q, cancel);
                            for (int i = first[j]; i < Math.Min(q, end); i++)
                            {
                                if ((i & 63) == 0) cancel.ThrowIfCancellationRequested();
                                if (frames[i] == null || !CanVerifyScene(sources[i], right)) continue;
                                PartialPair pair = null;
                                if (full)
                                {
                                    // Up to 1.25 seconds of rounding, synchronized playback first.
                                    for (int step = 0; step <= 10 && pair == null; step++)
                                    {
                                        int offset = (step % 2 == 0) ? step / 2 : -(step + 1) / 2;
                                        pair = FullAtOffset(sources[i], frames[i], right, query, offset, cancel);
                                    }
                                }
                                else
                                {
                                    PartialPair previous;
                                    strict.TryGetValue(((long)i << 32) | (uint)q, out previous);
                                    if (previous != null && Math.Min(sources[i].Video.Duration, right.Video.Duration) - previous.Seconds < .75) continue;
                                    var offsets = votes[worker].Alignments(i - begin, frames[i].Length, cancel);
                                    if (offsets == null) continue;
                                    pair = Compare(sources[i], frames[i], right, query, offsets, previous, cancel);
                                }
                                if (pair == null) continue;
                                if (results[j] == null) results[j] = new List<PartialPair>();
                                results[j].Add(pair);
                            }
                        }
                    });
                    // Preserve query and peer order, independent of scheduling.
                    for (int j = 0; j < count; j++)
                    {
                        if (warnings[j] != null) warn(warnings[j]);
                        if (results[j] != null) matches.AddRange(results[j]);
                    }
                    if (progress != null) progress.Report(new ScanProgress { Stage = stage, Done = start + count, Total = sources.Count });
                }
                for (int i = begin; i < end; i++) frames[i] = null;
                begin = end;
            }
        }
    }
}
