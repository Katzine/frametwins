using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace FrameTwins
{
    // Compiled only by the test runner. The fixtures are decoded 12 x 8 RGB
    // timelines. They contain no media from the library and need no decoder.
    internal static partial class PartialMatcher
    {
        private static void Expect(bool condition, string detail)
        {
            if (!condition) throw new InvalidOperationException(detail);
        }

        private static byte[] TestFrames(int seed, int count)
        {
            var bytes = new byte[count * FrameBytes];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }

        private static byte[] JoinFrames(params byte[][] parts)
        {
            return parts.SelectMany(part => part).ToArray();
        }

        private static List<MatchGroup> TestScan(string folder, params byte[][] videos)
        {
            var lines = new List<Timeline>();
            var sources = new List<SceneVariantMatcher.Source>();
            var pairs = new List<PartialPair>();
            var copies = new Dictionary<VideoItem, List<VideoItem>>();
            var cancel = CancellationToken.None;
            Action<string> warn = text => { throw new InvalidOperationException(text); };
            try
            {
                foreach (var data in videos)
                {
                    var file = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".timeline");
                    int frames = data.Length / FrameBytes;
                    var video = new VideoItem { Path = "sample" + lines.Count + ".mp4", Duration = (double)frames / Rate };
                    using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
                    {
                        lines.Add(new Timeline { Video = video, File = file, Frames = frames });
                        output.Write(data, 0, data.Length);
                    }
                    copies.Add(video, new List<VideoItem> { video });
                    sources.Add(new SceneVariantMatcher.Source(video, file, frames));
                }
                Compare(lines, pairs, null, cancel, warn);
                SceneVariantMatcher.AddMatches(sources, pairs, null, cancel, warn);
                var groups = SceneGroups.Build(pairs.Where(p => !p.IsSceneVariant).ToList(),
                    copies, (a, b) => false, cancel);
                groups.AddRange(VariantGroups.Build(pairs, copies, cancel));
                var full = new List<PartialPair>();
                SceneVariantMatcher.AddFullMatches(sources.OrderBy(s => s.Video.Duration).ToList(), full, null, cancel, warn);
                groups.AddRange(VariantGroups.Build(full, copies, cancel, true));
                return groups;
            }
            finally
            {
                foreach (var line in lines) if (line.File != null) File.Delete(line.File);
            }
        }

        private static int[] TestPostingList(int unrelated, bool graded)
        {
            var index = new Dictionary<uint, Bucket>();
            uint key = graded ? GradedKey(12345, 0) : 12345u;
            for (int video = 0; video <= unrelated; video++)
            {
                int count = video == unrelated ? 128 : 210;
                for (int frame = 0; frame < count; frame++)
                    AddHit(index, key, video, frame, graded);
            }
            var hits = index[key].Repeated.Hits;
            if (graded) Expect(hits.All(h => h.Video == unrelated), "Overused graded key leaked into another video.");
            return hits.Where(h => h.Video == unrelated).Select(h => h.Frame).ToArray();
        }

        private static int Main(string[] args)
        {
            try { RunTests(args); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }

        private static void RunTests(string[] args)
        {
            foreach (bool graded in new[] { false, true })
            {
                var expected = TestPostingList(0, graded);
                Expect(expected.Length == MaxBucket && expected.SequenceEqual(TestPostingList(5, graded)),
                    "An unrelated source changed retained frames.");
            }

            // One clip ends where the other begins. The overlap is genuine,
            // but neither clip contains the other's remaining footage.
            var shared = TestFrames(31, 65);
            var first = JoinFrames(TestFrames(9, 63), shared);
            var second = JoinFrames(shared, TestFrames(21, 74));
            foreach (int count in new[] { 0, 1, 5 })
            {
                var files = Enumerable.Range(0, count).Select(i => TestFrames(120 + i, 16)).ToList();
                files.Add(first);
                files.Add(second);
                var group = TestScan(args[0], files.ToArray()).Single();
                Expect(group.Kind == "Partial" && group.Files.Count == 2 && group.OverlapSeconds == 16.25 &&
                    group.MatchStarts["sample" + count + ".mp4"] == 15.75 &&
                    group.MatchStarts["sample" + (count + 1) + ".mp4"] == 0,
                    "Expected one stable end-to-start partial match.");
            }

            var intro = TestFrames(43, 28 * Rate);
            var outro = TestFrames(54, 20 * Rate);
            var original = JoinFrames(intro, TestFrames(65, 50 * Rate), outro);
            for (int mask = 0; mask < 4; mask++)
            {
                var other = JoinFrames((mask & 1) != 0 ? intro : TestFrames(74, 28 * Rate),
                    TestFrames(85, 50 * Rate), (mask & 2) != 0 ? outro : TestFrames(96, 20 * Rate));
                Expect(TestScan(args[0], original, other).Count == 0, "Unrelated bodies matched at mask " + mask);
            }
            Console.WriteLine("Passed sampling stability, end-to-start overlap, unrelated content, intro and outro checks.");
        }
    }
}
