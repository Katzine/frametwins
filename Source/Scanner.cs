using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FrameTwins
{
    public enum ScanMode { Exact, Visual, Partial, Combined }

    public class VideoItem
    {
        public string Path { get; set; }
        public long Size { get; set; }
        public long ModifiedUtcTicks { get; set; }
        public double Duration { get; set; }
        // Only keeper ranking discounts repeated pictures. Matching, playback,
        // evidence and exported timestamps always use the actual media clock.
        internal int RepeatCount = 1;
        internal LoopIssue LoopIssue;
        internal double RankingDuration { get { return Duration / RepeatCount; } }
        public int Width { get; set; }
        public int Height { get; set; }
        public long BitRate { get; set; }
        public long VideoBitRate { get; set; }
        public double FrameRate { get; set; }
        public string Codec { get; set; }
        public string Digest { get; set; }
        internal bool NeedsReportDigest;
        internal string MediaVersion;
        internal string ReviewDigest;
        internal bool NeedsContentProof;
        internal bool ExternalMediaDependencies;
        internal string ToolVersion;
        internal FileStamp ReviewStamp;
        // Direction matters. Evidence that this video covers a shorter edit does
        // not imply that the edit can replace this video, or any third file.
        internal HashSet<VideoItem> CoveredFiles;
        // A review link can combine rows. Only native verification records coverage.
        internal List<ReviewScenes.Link> ReviewLinks;
        internal bool Covers(VideoItem target) { return CoveredFiles != null && CoveredFiles.Contains(target); }
        internal void RecordCoverage(VideoItem target)
        {
            if (CoveredFiles == null) CoveredFiles = new HashSet<VideoItem>();
            CoveredFiles.Add(target);
        }
    }

    internal sealed class FileStamp
    {
        public readonly string Key;
        private readonly long changed;

        private FileStamp(string key, long changed)
        {
            Key = key;
            this.changed = changed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HandleInfo
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInfo
        {
            public long Created, Accessed, Written, Changed;
            public uint Attributes;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
            out BasicInfo info, int size);

        internal static string ReadKey(SafeFileHandle handle, out uint links)
        {
            HandleInfo info;
            links = 0;
            if (!GetFileInformationByHandle(handle, out info) || (info.IndexHigh == 0 && info.IndexLow == 0)) return null;
            links = info.Links;
            return Identity(info);
        }

        private static string Identity(HandleInfo info)
        {
            return String.Format(CultureInfo.InvariantCulture, "{0:X8}{1:X8}{2:X8}{3:X8}{4:X8}", info.Volume,
                info.IndexHigh, info.IndexLow, info.Created.dwHighDateTime, info.Created.dwLowDateTime);
        }

        internal static string MediaIdentity(SafeFileHandle handle, VideoItem expected, out FileStamp stamp)
        {
            stamp = null;
            HandleInfo info;
            BasicInfo basic;
            if (!GetFileInformationByHandle(handle, out info) || (info.IndexHigh == 0 && info.IndexLow == 0) ||
                (info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                !GetFileInformationByHandleEx(handle, 0, out basic, Marshal.SizeOf(typeof(BasicInfo))) ||
                basic.Changed <= 0 || basic.Written <= 0) return null;
            long size = ((long)info.SizeHigh << 32) | info.SizeLow;
            if (expected != null && (expected.Size != size ||
                expected.ModifiedUtcTicks - DateTime.FromFileTimeUtc(0).Ticks != basic.Written)) return null;
            stamp = new FileStamp(Identity(info), basic.Changed);
            return String.Format(CultureInfo.InvariantCulture, "{0}{1:X16}{2:X16}{3:X16}",
                stamp.Key, basic.Changed, basic.Written, size);
        }

        internal static FileStamp Capture(string path)
        {
            try
            {
                using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    return Capture(stream.SafeFileHandle);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Security.SecurityException) { return null; }
        }

        internal static FileStamp Capture(SafeFileHandle handle)
        {
            uint links;
            string key = ReadKey(handle, out links);
            if (key == null) return null;
            BasicInfo info;
            const int fileBasicInfo = 0;
            long changed = GetFileInformationByHandleEx(handle, fileBasicInfo, out info, Marshal.SizeOf(typeof(BasicInfo))) ? info.Changed : 0;
            return new FileStamp(key, changed);
        }

        internal static string CacheVersion(SafeFileHandle handle)
        {
            // A path and timestamp alone cannot distinguish a replacement with preserved times.
            try
            {
                var stamp = Capture(handle);
                return stamp == null || stamp.changed == 0 ? null : stamp.Key + stamp.changed.ToString("X16", CultureInfo.InvariantCulture);
            }
            catch (DllNotFoundException) { return null; }
            catch (EntryPointNotFoundException) { return null; }
            catch (System.Security.SecurityException) { return null; }
        }

        internal bool Matches(SafeFileHandle handle)
        {
            var current = Capture(handle);
            return current != null && current.Key == Key && (changed == 0 || current.changed == changed);
        }
    }

    public class MatchGroup
    {
        public string Kind { get; set; }
        public List<VideoItem> Files { get; set; }
        public double OverlapSeconds { get; set; }
        public double PreviewOffset { get; set; }
        public Dictionary<string, double> MatchStarts { get; set; }
        internal List<MatchGroup> PreviousPartialGroups;
        internal MatchGroup CompanionRange;
        internal BodyMatch MainContent;
        internal BodyMatch MatchedBody { get { return MainContent != null && MainContent.Fits(this) ? MainContent : null; } }
        internal string TransitionNotes;
        internal bool RequiresFootageReview;
        internal bool ProtectTransitionSource;
        internal HashSet<VideoItem> TransitionClips;
        // A scene with several members can have different transitions for each pair.
        internal List<MatchGroup> TransitionPairs;
        internal bool HasReviewDetails { get { return RequiresFootageReview || ProtectTransitionSource || !String.IsNullOrEmpty(TransitionNotes); } }
        internal string ReviewDetails { get { return TransitionNotes ?? (RequiresFootageReview ? "Unmatched footage requires review." : null); } }
        internal bool HasIndirectVariantMembers;
    }

    internal enum SampleFailure : byte { None, IncompleteFrame, Vp9Packet }

    public class ScanResult
    {
        public List<MatchGroup> Groups = new List<MatchGroup>();
        internal List<MatchGroup> ReviewSources;
        public List<string> Warnings = new List<string>();
        public int FilesSeen;
        internal readonly HashSet<VideoItem> MissingSamples = new HashSet<VideoItem>();
        internal readonly Dictionary<VideoItem, SampleFailure> RetrySamples = new Dictionary<VideoItem, SampleFailure>();
    }

    public class ScanProgress
    {
        public string Stage;
        public int Done, Total;
        internal int FoldersChecked;

        internal string StatusText
        {
            get
            {
                if (Total > 0) return String.Format("{0} · {1:N0} / {2:N0}", Stage, Done, Total);
                if (FoldersChecked > 0) return String.Format("{0} · {1:N0} found · {2:N0} {3}", Stage, Done,
                    FoldersChecked, FoldersChecked == 1 ? "folder" : "folders");
                return Stage;
            }
        }
    }

    public static class MediaTools
    {
        public static string Find(string name)
        {
            string plain = Path.GetFileNameWithoutExtension(name);
            if (!String.Equals(plain, "ffmpeg", StringComparison.OrdinalIgnoreCase) &&
                !String.Equals(plain, "ffprobe", StringComparison.OrdinalIgnoreCase)) return null;
            string app = AppDomain.CurrentDomain.BaseDirectory;
            var folders = new List<string> { Path.Combine(app, "tools"), Path.Combine(app, "bin"), app };
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (programFiles.Length > 0) folders.Add(Path.Combine(programFiles, "FFmpeg", "bin"));
            folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
            foreach (string raw in folders)
            {
                string folder = raw.Trim().Trim('"');
                if (folder.Length == 0 || !Path.IsPathRooted(folder)) continue;
                string candidate = Path.Combine(folder, plain + ".exe");
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }
    }

    internal static class VideoDecodeErrors
    {
        internal static bool IsVp8PacketFailure(string codec, string diagnostic)
        {
            if (!String.Equals(codec, "vp8", StringComparison.OrdinalIgnoreCase) || String.IsNullOrEmpty(diagnostic)) return false;
            return diagnostic.IndexOf("Error submitting packet to decoder", StringComparison.OrdinalIgnoreCase) >= 0
                || diagnostic.IndexOf("Decoding error: Invalid data", StringComparison.OrdinalIgnoreCase) >= 0
                || (diagnostic.IndexOf("Decode error rate ", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    diagnostic.IndexOf("exceeds maximum", StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }

    public static class Scanner
    {
        private static readonly HashSet<string> Extensions = new HashSet<string>(
            (".mp4 .m4v .mkv .mov .avi .webm .mpg .mpeg .mpe .m1v .m2v .vob .wmv .asf " +
             ".flv .f4v .ogv .3gp .3g2 .3gpp .3gpp2 .mts .m2ts .m2t .ts .mxf .dv .divx " +
             ".qt .rm .rmvb .wtv .mod .tod .y4m .hevc .h264 .h265 .mjpg .mjpeg .ivf").Split(' '),
            StringComparer.OrdinalIgnoreCase);
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly double[] Positions = { 0.08, 0.29, 0.50, 0.71, 0.92 };
        private const int SampleWidth = 16, SampleHeight = 12;
        private const int FrameBytes = SampleWidth * SampleHeight * 3;
        private const int SignatureBytes = FrameBytes * 5;

        private sealed class Unit
        {
            public readonly List<VideoItem> Copies = new List<VideoItem>();
            public VideoItem First { get { return Copies[0]; } }
            public double Duration, FrameInterval;
            public int Width, Height;
            public double FrameRate;
            public long BitRate, VideoBitRate;
            public string Codec;
            public byte[] Signature;
            public bool MissingSample;
            public int[] ColorSums;
            public bool CheckDetail;
            public DetailProfile Detail;
            public string CachePath;
            public string PathDependentFormat;
        }

        private sealed class Reporting : IProgress<ScanProgress>
        {
            private readonly IProgress<ScanProgress> target;
            private readonly Stopwatch clock = Stopwatch.StartNew();
            private readonly object gate = new object();
            private string previousStage;
            private int lastDone;
            public Reporting(IProgress<ScanProgress> target) { this.target = target; }
            public void Report(ScanProgress update)
            {
                if (target != null) lock (gate) target.Report(update);
            }
            public void Send(string stage, int done, int total, int foldersChecked = 0, bool force = false)
            {
                if (target == null) return;
                lock (gate)
                {
                    if (!force && previousStage == stage && (done < lastDone ||
                        ((total <= 0 || done != total) && clock.ElapsedMilliseconds < 120))) return;
                    previousStage = stage;
                    lastDone = done;
                    clock.Restart();
                    target.Report(new ScanProgress { Stage = stage, Done = done, Total = total, FoldersChecked = foldersChecked });
                }
            }
        }

        public static ScanResult Run(IEnumerable<string> roots, ScanMode mode, bool recursive,
            IProgress<ScanProgress> progress, CancellationToken cancel)
        {
            if (roots == null) throw new ArgumentNullException("roots");
            return RunOnce(roots.ToArray(), mode, recursive, progress, cancel, true);
        }

        private static ScanResult RunOnce(string[] scope, ScanMode mode, bool recursive,
            IProgress<ScanProgress> progress, CancellationToken cancel, bool retryChanges, bool allowHashScreen = true)
        {
            var result = new ScanResult();
            var reporting = new Reporting(progress);
            List<VideoItem> files = Discover(scope, recursive, result, reporting, cancel);
            result.FilesSeen = files.Count;
            if (mode == ScanMode.Exact && files.Count == new HashSet<long>(files.Select(f => f.Size)).Count)
            {
                reporting.Send("Checking exact copies", 0, 0);
                result.Warnings.Sort(Paths);
                cancel.ThrowIfCancellationRequested();
                return result;
            }
            reporting.Send("Checking file versions", 0, files.Count);
            cancel.ThrowIfCancellationRequested();
            string probe = MediaTools.Find("ffprobe");
            string configuredDecoder = MediaTools.Find("ffmpeg");
            string decoder = mode == ScanMode.Exact ? null : configuredDecoder;
            string tools = ScanCheckpoint.ToolVersion(probe, configuredDecoder, cancel);
            bool versioned = MediaVersions.Capture(files, cancel,
                done => reporting.Send("Checking file versions", done, files.Count));
            foreach (var file in files) file.ToolVersion = tools;
            var checkpoint = versioned && result.Warnings.Count == 0 ?
                ScanCheckpoint.For(scope, mode, recursive, files, tools, cancel) : null;
            ScanResult saved;
            if (checkpoint != null && checkpoint.TryLoad(files, cancel, out saved) &&
                ConfirmSampleFailures(saved, decoder, reporting, cancel))
            {
                // The decoder retries can outlive the initial inventory. Recheck the entire
                // scope and toolchain before returning any groups built from that inventory.
                if (saved.RetrySamples.Count != 0)
                {
                    ScanResult changed = CheckInventory(checkpoint, scope, mode, recursive, files.Count, progress,
                        cancel, retryChanges, allowHashScreen);
                    if (changed != null) return changed;
                }
                reporting.Send("Restoring verified scan results", files.Count, files.Count);
                cancel.ThrowIfCancellationRequested();
                return saved;
            }
            List<Unit> units = ExactUnits(files, result, reporting, cancel, allowHashScreen);
            bool comparePictures = mode != ScanMode.Exact && probe != null && decoder != null;
            if (mode != ScanMode.Exact && units.Count > 0 && !comparePictures)
                Warn(result, "Picture matching needs ffmpeg.exe and ffprobe.exe. Only exact copies were compared.");
            var toProbe = comparePictures ? units : units.Where(u => u.Copies.Count > 1).ToList();
            if (mode == ScanMode.Exact && probe == null && toProbe.Count > 0)
                Warn(result, "ffprobe.exe is unavailable. Exact copies are verified; video details could not be read.");
            FingerprintCache cache = null;
            if (probe != null && toProbe.Count > 0)
            {
                cache = new FingerprintCache();
                ReadMediaDetails(toProbe, probe, cache, result, reporting, cancel);
                if (toProbe.Any(u => u.PathDependentFormat != null && u.Copies.Count > 1))
                    units = ReadOtherContexts(units, comparePictures, probe, cache, result, reporting, cancel);
            }
            List<List<Unit>> sets;
            // A retry after a version change gets a new cache with no stale readers.
            var frames = new PartialMatcher.VerifiedFrameCache();
            var pairs = new List<PartialPair>();
            var fullPairs = mode == ScanMode.Combined ? new List<PartialPair>() : null;
            // Size buckets are an exact-copy optimization. Their first member can change
            // when an unrelated same-size file disappears. Keep timeline order independent.
            var representatives = comparePictures && (mode == ScanMode.Partial || mode == ScanMode.Combined)
                ? units.Where(u => u.Duration > 0).Select(u => u.First).OrderBy(v => v.Path, Paths).ToList() : null;
            if (representatives != null && representatives.Count > 1)
            {
                pairs = CompareWhileSampling(representatives, units, decoder, cache, result, reporting, cancel, fullPairs, out sets, frames);
            }
            else sets = comparePictures && units.Count > 0 ? VisualSets(units, decoder, cache, result, reporting, cancel) :
                units.Select(u => new List<Unit> { u }).ToList();
            if (cache != null) cache.Trim();
            if (comparePictures && mode == ScanMode.Visual && (sets.Count > 1 || sets.Any(NeedsTimelineCheck)))
            {
                var candidates = FullSceneCandidates(sets, cancel);
                PartialMatcher.ReviewTimelines review = null;
                if (sets.Any(NeedsTimelineCheck))
                {
                    candidates = candidates.Concat(sets.Where(NeedsTimelineCheck).SelectMany(set => set.Select(u => u.First)))
                        .Distinct().ToList();
                    review = read =>
                    {
                        VerifyVisualSets(sets, read, reporting, cancel);
                        return FullSceneCandidates(sets, cancel);
                    };
                }
                if (candidates.Count > 1)
                    pairs = PartialMatcher.FindFullScenes(candidates, progress, cancel, message => Warn(result, message), review);
            }

            // A full visual group can contain different edits between its sampled frames.
            // Only a directly compared encoding and its byte-identical copies inherit a clip offset.
            var partialMembers = new HashSet<VideoItem>(pairs.Select(p => p.A).Concat(pairs.Select(p => p.B)));
            if (fullPairs != null)
                foreach (var p in fullPairs) { partialMembers.Add(p.A); partialMembers.Add(p.B); }
            var fullSet = new Dictionary<VideoItem, List<Unit>>();
            var verifiedCopies = new Dictionary<VideoItem, List<VideoItem>>();
            foreach (List<Unit> set in sets)
            {
                cancel.ThrowIfCancellationRequested();
                if (set.Count == 1 && set[0].Copies.Count < 2 && !partialMembers.Contains(set[0].First)) continue;
                var members = new List<VideoItem>();
                int distinct = 0;
                foreach (Unit unit in set)
                {
                    var available = new List<VideoItem>();
                    foreach (VideoItem item in unit.Copies)
                    {
                        if (Stable(item, cancel))
                        {
                            item.RepeatCount = unit.First.RepeatCount;
                            item.LoopIssue = unit.First.LoopIssue;
                            available.Add(item);
                        }
                        else Warn(result, "File changed or disappeared during scan: " + item.Path);
                    }
                    members.AddRange(available);
                    if (available.Count > 0) distinct++;
                    if (partialMembers.Contains(unit.First))
                    {
                        fullSet[unit.First] = set;
                        verifiedCopies[unit.First] = available;
                    }
                }
                if (members.Count > 1)
                {
                    members.Sort((a, b) => Paths.Compare(a.Path, b.Path));
                    result.Groups.Add(new MatchGroup { Kind = distinct == 1 ? "Exact" : "Visual", Files = members });
                }
            }
            var strictPairs = pairs.Where(p => !p.IsSceneVariant).ToList();
            result.Groups.AddRange(SceneGroups.Build(strictPairs, verifiedCopies, (a, b) => fullSet[a] == fullSet[b], cancel));
            result.Groups.AddRange(VariantGroups.Build(pairs, verifiedCopies, cancel, mode == ScanMode.Visual));
            if (fullPairs != null) result.Groups.AddRange(VariantGroups.Build(fullPairs, verifiedCopies, cancel, true));
            SceneGroups.AttachTransitionPairs(result.Groups, pairs, verifiedCopies, cancel);
            // Extra verification governs the review actions only. It never
            // contributes a candidate, changes the score, or moves a scene.
            if (comparePictures)
                PartialMatcher.CheckReviewCoverage(result.Groups, decoder, reporting, cancel, message => Warn(result, message), frames);
            result.Groups = result.Groups.OrderBy(g => g.Kind == "Partial" ? 1 : 0)
                .ThenBy(g => g.Files[0].Path, Paths).ThenBy(g => g.Files[g.Files.Count - 1].Path, Paths).ToList();
            var reportedFiles = result.Groups.SelectMany(g => g.Files).Distinct().ToList();
            if (!FinishReportDigests(reportedFiles, reporting, cancel))
                return RunOnce(scope, mode, recursive, progress, cancel, retryChanges, false);
            foreach (VideoItem item in reportedFiles)
            {
                cancel.ThrowIfCancellationRequested();
                if (item.ReviewStamp == null) item.ReviewStamp = FileStamp.Capture(item.Path);
            }
            if (result.Groups.Any(g => g.Kind == "Variant"))
            {
                result.ReviewSources = result.Groups;
                result.Groups = VariantGroups.Fold(result.ReviewSources, null);
            }
            result.Warnings.Sort(Paths);
            cancel.ThrowIfCancellationRequested();
            if (checkpoint != null && result.Warnings.Count == result.MissingSamples.Count + result.RetrySamples.Count &&
                files.All(f => f.ToolVersion != null))
            {
                ScanResult changed = CheckInventory(checkpoint, scope, mode, recursive, files.Count, progress,
                    cancel, retryChanges, allowHashScreen);
                if (changed != null) return changed;
                checkpoint.Save(result, files, cancel);
            }
            cancel.ThrowIfCancellationRequested();
            return result;
        }

        // A null result confirms the original inventory. Otherwise return the replacement
        // scan or its warning, never the stale groups.
        private static ScanResult CheckInventory(ScanCheckpoint checkpoint, string[] scope, ScanMode mode, bool recursive,
            int count, IProgress<ScanProgress> progress, CancellationToken cancel, bool retryChanges, bool allowHashScreen)
        {
            var reporting = new Reporting(progress);
            reporting.Send("Verifying completed scan", 0, count);
            var verification = new ScanResult();
            var current = Discover(scope, recursive, verification, new Reporting(null), cancel);
            if (verification.Warnings.Count == 0 && MediaVersions.Capture(current, cancel,
                done => reporting.Send("Verifying completed scan", done, current.Count)) &&
                checkpoint.Matches(scope, mode, recursive, current, ScanCheckpoint.ToolVersion(
                    MediaTools.Find("ffprobe"), MediaTools.Find("ffmpeg"), cancel), cancel))
                return null;
            if (retryChanges)
            {
                reporting.Send("Rescanning changed files", 0, 0);
                return RunOnce(scope, mode, recursive, progress, cancel, false, allowHashScreen);
            }
            verification.FilesSeen = current.Count;
            Warn(verification, "The videos, scan folders or media tools kept changing. Run the scan again when they are ready.");
            verification.Warnings.Sort(Paths);
            return verification;
        }

        private static void Warn(ScanResult result, string message)
        {
            lock (result.Warnings) result.Warnings.Add(message);
        }

        private static List<PartialPair> CompareWhileSampling(List<VideoItem> representatives, List<Unit> units, string decoder,
            FingerprintCache cache, ScanResult result, Reporting reporting, CancellationToken cancel,
            List<PartialPair> fullPairs, out List<List<Unit>> sets, PartialMatcher.VerifiedFrameCache frames)
        {
            // Timeline descriptors and visual signatures are independent after metadata is loaded.
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                var sampled = new TaskCompletionSource<List<List<Unit>>>();
                var timelines = Task.Run(() =>
                {
                    try
                    {
                        return PartialMatcher.Find(representatives, reporting, stop.Token, message => Warn(result, message), read =>
                        {
                            var visualSets = sampled.Task.GetAwaiter().GetResult();
                            VerifyVisualSets(visualSets, read, reporting, stop.Token);
                            return fullPairs == null ? null : FullSceneCandidates(visualSets, stop.Token);
                        }, fullPairs, frames);
                    }
                    catch { stop.Cancel(); throw; }
                }, stop.Token);
                try
                {
                    sets = VisualSets(units, decoder, cache, result, reporting, stop.Token);
                    sampled.SetResult(sets);
                }
                catch (Exception visualError)
                {
                    sampled.TrySetCanceled();
                    stop.Cancel();
                    // Join before returning, and keep the failing branch's exception if it canceled its sibling.
                    try { timelines.GetAwaiter().GetResult(); }
                    catch (Exception timelineError)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (visualError is OperationCanceledException && !(timelineError is OperationCanceledException)) throw;
                    }
                    cancel.ThrowIfCancellationRequested();
                    throw;
                }
                try { return timelines.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { cancel.ThrowIfCancellationRequested(); throw; }
            }
        }

        private static bool FileError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                ex is NotSupportedException || ex is System.Security.SecurityException ||
                ex is System.ComponentModel.Win32Exception;
        }

        private static string Normalize(string input)
        {
            string full = Path.GetFullPath(input);
            return full.Length == Path.GetPathRoot(full).Length ? full : full.TrimEnd('\\', '/');
        }

        private static bool Stable(VideoItem item, CancellationToken cancel = default(CancellationToken))
        {
            try
            {
                if (item.MediaVersion != null) return item.MediaVersion == MediaVersions.Current(item);
                var info = new FileInfo(item.Path);
                return info.Exists && info.Length == item.Size && info.LastWriteTimeUtc.Ticks == item.ModifiedUtcTicks
                    && MediaVersions.FallbackCurrent(item, cancel);
            }
            catch (Exception ex) { if (!FileError(ex)) throw; return false; }
        }

        private static List<VideoItem> Discover(IEnumerable<string> roots, bool recursive, ScanResult result,
            Reporting reporting, CancellationToken cancel)
        {
            var files = new List<VideoItem>();
            var directories = new Stack<string>();
            var seenDirectories = new HashSet<string>(Paths);
            var seenFiles = new HashSet<string>(Paths);
            reporting.Send("Finding videos", 0, 0);
            foreach (string input in roots)
            {
                cancel.ThrowIfCancellationRequested();
                if (String.IsNullOrWhiteSpace(input)) continue;
                try { directories.Push(Normalize(input)); }
                catch (Exception ex) { if (!FileError(ex)) throw; Warn(result, input + ": " + ex.Message); }
            }
            int linked = 0;
            while (directories.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                string directory = directories.Pop();
                if (!seenDirectories.Add(directory)) continue;
                reporting.Send("Finding videos", files.Count, 0, seenDirectories.Count, seenDirectories.Count == 1);
                try
                {
                    var folder = new DirectoryInfo(directory);
                    if ((folder.Attributes & FileAttributes.ReparsePoint) != 0 && folder.Exists) { linked++; continue; }
                    foreach (FileSystemInfo entry in folder.EnumerateFileSystemInfos())
                    {
                        cancel.ThrowIfCancellationRequested();
                        try
                        {
                            bool isDir = (entry.Attributes & FileAttributes.Directory) != 0;
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                if ((isDir && recursive) || Extensions.Contains(entry.Extension)) linked++;
                                continue;
                            }
                            if (isDir)
                            {
                                if (recursive) directories.Push(entry.FullName);
                                continue;
                            }
                            if (!Extensions.Contains(entry.Extension) || !seenFiles.Add(entry.FullName)) continue;
                            var file = (FileInfo)entry;
                            files.Add(new VideoItem { Path = file.FullName, Size = file.Length, ModifiedUtcTicks = file.LastWriteTimeUtc.Ticks });
                            reporting.Send("Finding videos", files.Count, 0, seenDirectories.Count);
                        }
                        catch (Exception ex) { if (!FileError(ex)) throw; Warn(result, entry.FullName + ": " + ex.Message); }
                    }
                }
                catch (Exception ex) { if (!FileError(ex)) throw; Warn(result, directory + ": " + ex.Message); }
            }
            if (linked > 0) Warn(result, String.Format(Invariant, "Skipped {0} linked or reparse-point entries.", linked));
            reporting.Send("Finding videos", files.Count, 0, seenDirectories.Count, true);
            files.Sort((a, b) => Paths.Compare(a.Path, b.Path));
            return files;
        }

        private static List<Unit> ExactUnits(List<VideoItem> files, ScanResult result, Reporting reporting,
            CancellationToken cancel, bool allowHashScreen)
        {
            var bySize = files.GroupBy(f => f.Size).Select(bucket => bucket.ToArray()).ToArray();
            var candidates = Enumerable.Range(0, bySize.Length).Where(i => bySize[i].Length > 1).ToArray();
            int total = candidates.Sum(i => bySize[i].Length);
            int done = 0;
            reporting.Send("Checking exact copies", 0, total);
            var matches = new List<Unit>[bySize.Length];
            var ledger = candidates.Length == 0 ? null : new ExactHashCache();
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancel };
            using (var buffers = new ThreadLocal<byte[]>(() => new byte[256 * 1024]))
                Parallel.ForEach(candidates, options, i =>
                {
                    matches[i] = HashSizeGroup(bySize[i], buffers.Value, result, cancel, ledger, allowHashScreen,
                        () => reporting.Send("Checking exact copies", Interlocked.Increment(ref done), total));
                });
            if (ledger != null) ledger.Commit();
            // Keep the original discovery order and the first path to each hard-linked file.
            var units = new List<Unit>(files.Count);
            for (int i = 0; i < bySize.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                if (matches[i] == null)
                {
                    var alone = new Unit();
                    alone.Copies.Add(bySize[i][0]);
                    units.Add(alone);
                }
                else units.AddRange(matches[i]);
            }
            return units;
        }

        private static HashSet<VideoItem> ScreenDifferentBytes(VideoItem[] bucket, byte[] buffer,
            ExactHashCache ledger, CancellationToken cancel)
        {
            const int window = 4096;
            const long minimumSize = 8L * 1024 * 1024;
            if (bucket[0].Size < minimumSize) return null;
            int cached = 0;
            foreach (var item in bucket)
            {
                cancel.ThrowIfCancellationRequested();
                if (item.MediaVersion == null) return null;
                // A mostly cached bucket is cheaper to finish directly. When new files dominate,
                // sample every member so collisions with previously hashed copies still get checked.
                if (ledger.Get(MediaVersions.Hash(item.MediaVersion)) != null && ++cached >= (bucket.Length + 1) / 2)
                    return null;
            }
            var samples = new Dictionary<string, VideoItem>(StringComparer.Ordinal);
            try
            {
                using (var sha = SHA256.Create())
                foreach (var item in bucket)
                {
                    cancel.ThrowIfCancellationRequested();
                    using (var input = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                        window, FileOptions.RandomAccess))
                    {
                        uint links;
                        if (FileStamp.ReadKey(input.SafeFileHandle, out links) == null || links != 1) return null;
                        for (int i = 0; i < 3; i++)
                        {
                            input.Position = i == 0 ? 0 : i == 1 ? item.Size / 2 : item.Size - window;
                            int read = 0;
                            while (read < window)
                            {
                                int n = input.Read(buffer, i * window + read, window - read);
                                if (n == 0) return null;
                                read += n;
                            }
                        }
                        if (item.MediaVersion != MediaVersions.Current(item, input)) return null;
                    }
                    string sample = BitConverter.ToString(sha.ComputeHash(buffer, 0, 3 * window));
                    if (samples.ContainsKey(sample)) samples[sample] = null;
                    else samples.Add(sample, item);
                }
            }
            catch (Exception ex) { if (!FileError(ex)) throw; return null; }
            // An unequal sample proves inequality. An equal sample never establishes equality.
            return new HashSet<VideoItem>(samples.Values.Where(item => item != null));
        }

        private static bool FinishReportDigests(List<VideoItem> files, Reporting reporting, CancellationToken cancel)
        {
            var needed = files.Where(f => f.NeedsReportDigest).ToList();
            if (needed.Count == 0) return true;
            var ledger = new ExactHashCache();
            var buffer = new byte[256 * 1024];
            reporting.Send("Verifying matched files", 0, needed.Count);
            try
            {
                int done = 0;
                foreach (var item in needed)
                {
                    cancel.ThrowIfCancellationRequested();
                    using (var input = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                        buffer.Length, FileOptions.SequentialScan))
                    {
                        if (item.MediaVersion != MediaVersions.Current(item, input)) return false;
                        string key = MediaVersions.Hash(item.MediaVersion);
                        string digest = ledger.Get(key);
                        if (digest == null)
                        {
                            digest = MediaVersions.FullDigest(input, cancel, buffer);
                            if (item.MediaVersion != MediaVersions.Current(item, input)) return false;
                            ledger.Add(key, digest);
                        }
                        item.Digest = digest;
                        item.NeedsReportDigest = false;
                    }
                    reporting.Send("Verifying matched files", ++done, needed.Count);
                }
            }
            // Rerun without the screen so ordinary file-error handling also rebuilds group membership.
            catch (Exception ex) { if (!FileError(ex)) throw; return false; }
            ledger.Commit();
            return true;
        }

        private static List<Unit> HashSizeGroup(VideoItem[] bucket, byte[] buffer, ScanResult result,
            CancellationToken cancel, ExactHashCache ledger, bool allowHashScreen, Action completed)
        {
            var units = new List<Unit>();
            var hashed = new Dictionary<string, Unit>(StringComparer.Ordinal);
            var linkedFiles = new HashSet<string>(StringComparer.Ordinal);
            var different = allowHashScreen ? ScreenDifferentBytes(bucket, buffer, ledger, cancel) : null;
            foreach (VideoItem item in bucket)
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    using (var input = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                        buffer.Length, FileOptions.SequentialScan))
                    {
                        uint links;
                        string linkKey = FileStamp.ReadKey(input.SafeFileHandle, out links);
                        if (links > 1 && linkedFiles.Contains(linkKey))
                        {
                            Warn(result, "Skipped another hard link to the same file: " + item.Path);
                            continue;
                        }
                        string version = item.MediaVersion;
                        if (version != null && version != MediaVersions.Current(item, input))
                            throw new IOException("File changed during scan.");
                        if (different != null && different.Contains(item))
                        {
                            var single = new Unit();
                            single.Copies.Add(item);
                            units.Add(single);
                            item.NeedsReportDigest = true;
                            continue;
                        }
                        string key = version == null ? null : MediaVersions.Hash(version);
                        string digest = ledger.Get(key);
                        bool cached = digest != null;
                        if (!cached) digest = MediaVersions.FullDigest(input, cancel, buffer);
                        if (version != null ? version != MediaVersions.Current(item, input) :
                            (item.ReviewDigest != null && item.ReviewDigest != digest) ||
                            input.Length != item.Size || File.GetLastWriteTimeUtc(item.Path).Ticks != item.ModifiedUtcTicks)
                            throw new IOException("File changed during scan.");
                        if (!cached) ledger.Add(key, digest);
                        if (item.NeedsContentProof && item.ReviewDigest == null)
                        {
                            item.ReviewStamp = FileStamp.Capture(input.SafeFileHandle);
                            item.ReviewDigest = digest;
                        }
                        item.Digest = digest;
                        if (links > 1) linkedFiles.Add(linkKey);
                    }
                    Unit unit;
                    if (!hashed.TryGetValue(item.Digest, out unit))
                    {
                        unit = new Unit();
                        hashed.Add(item.Digest, unit);
                        units.Add(unit);
                    }
                    unit.Copies.Add(item);
                }
                catch (Exception ex) { if (!FileError(ex)) throw; Warn(result, item.Path + ": " + ex.Message); }
                finally { completed(); }
            }
            return units;
        }

        private static string InputContext(Unit unit, VideoItem item)
        {
            // These manifests resolve relative URLs against their own folder. The extension can also
            // affect FFmpeg's format detection. Unknown demuxers and scripts are probed per path.
            string format = unit.PathDependentFormat;
            if (format == "concat" || format == "dash" || format == "hls")
                return Path.Combine(Path.GetDirectoryName(item.Path), Path.GetExtension(item.Path));
            return item.Path;
        }

        private static List<Unit> ReadOtherContexts(List<Unit> units, bool comparePictures, string probe, FingerprintCache cache,
            ScanResult result, Reporting reporting, CancellationToken cancel)
        {
            var expanded = new List<Unit>(units.Count);
            var pending = new List<Unit>();
            var separated = new List<List<Unit>>();
            foreach (var unit in units)
            {
                cancel.ThrowIfCancellationRequested();
                expanded.Add(unit);
                if (unit.PathDependentFormat == null || unit.Copies.Count < 2) continue;
                var contexts = unit.Copies.GroupBy(f => InputContext(unit, f), Paths).ToList();
                if (contexts.Count < 2) continue;
                var siblings = new List<Unit> { unit };
                if (comparePictures)
                {
                    // Only paths which resolve to the same media may inherit a representative's frames or offsets.
                    unit.Copies.Clear();
                    unit.Copies.AddRange(contexts[0]);
                    separated.Add(siblings);
                }
                foreach (var context in contexts.Skip(1))
                {
                    var extra = new Unit();
                    extra.Copies.AddRange(context);
                    pending.Add(extra);
                    if (comparePictures) expanded.Add(extra);
                    siblings.Add(extra);
                }
            }
            // Exact mode keeps its original byte-equality groups, with the metadata of each resolved input.
            if (pending.Count > 0) ReadMediaDetails(pending, probe, cache, result, reporting, cancel);
            // Undecodable copies still have direct byte-equality evidence. They can form an Exact group
            // with each other without inheriting any resolved video's visual match.
            var combined = new HashSet<Unit>();
            foreach (var siblings in separated)
            {
                Unit firstFailure = null;
                foreach (var sibling in siblings.Where(s => s.Duration <= 0))
                {
                    if (firstFailure == null) firstFailure = sibling;
                    else { firstFailure.Copies.AddRange(sibling.Copies); combined.Add(sibling); }
                }
            }
            if (combined.Count > 0) expanded.RemoveAll(combined.Contains);
            return expanded;
        }

        private static void ReadMediaDetails(List<Unit> units, string probe, FingerprintCache cache, ScanResult result,
            Reporting reporting, CancellationToken cancel)
        {
            var options = new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Min(3, Environment.ProcessorCount) };
            int done = 0;
            reporting.Send("Reading video details", 0, units.Count);
            var handshake = new Lazy<string>(() => MetadataReader.Identify(probe, args => RunTool(probe, args, 4096, 3, cancel)));
            Parallel.ForEach(units, options, () => new MetadataReader(probe, handshake), (unit, loop, reader) =>
            {
                try
                {
                    if (!cache.TryRead(unit))
                    {
                        using (var held = MediaVersions.HoldFallback(unit.First, cancel, true))
                        {
                            string metadata = reader.Read(unit.First.Path, cancel);
                            if (metadata == null) Probe(unit, probe, cancel);
                            // The native reader checks the actual MOV or Matroska demuxer before returning details.
                            else ApplyMediaDetails(unit, metadata);
                            if (held == null && !Stable(unit.First, cancel)) throw new IOException("File changed while reading video details.");
                        }
                        cache.Write(unit);
                    }
                    string firstContext = unit.PathDependentFormat == null ? null : InputContext(unit, unit.First);
                    foreach (VideoItem item in unit.Copies)
                    {
                        if (firstContext != null && !Paths.Equals(firstContext, InputContext(unit, item))) continue;
                        item.Duration = unit.Duration;
                        item.Width = unit.Width;
                        item.Height = unit.Height;
                        item.BitRate = unit.BitRate;
                        item.VideoBitRate = unit.VideoBitRate;
                        item.FrameRate = unit.FrameRate;
                        item.Codec = unit.Codec;
                    }
                }
                catch (Exception ex)
                {
                    if (!FileError(ex)) throw;
                    // A relative segment can be missing next to the first manifest but available next to its copy.
                    unit.PathDependentFormat = "";
                    unit.Duration = 0;
                    unit.Signature = null;
                    Warn(result, unit.First.Path + ": " + ex.Message);
                }
                reporting.Send("Reading video details", Interlocked.Increment(ref done), units.Count);
                return reader;
            }, reader => reader.Dispose());
        }

        private sealed class SignatureComparer : IEqualityComparer<byte[]>
        {
            internal static readonly SignatureComparer Instance = new SignatureComparer();
            public int GetHashCode(byte[] bytes)
            {
                unchecked
                {
                    int hash = 17;
                    foreach (byte value in bytes) hash = hash * 31 + value;
                    return hash;
                }
            }
            public bool Equals(byte[] left, byte[] right)
            {
                if (ReferenceEquals(left, right)) return true;
                if (left.Length != right.Length) return false;
                for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
                return true;
            }
        }

        private sealed class VisualSet
        {
            internal readonly List<Unit> Members = new List<Unit>();
            private List<Unit> distinct;
            private HashSet<byte[]> signatures;
            internal List<Unit> Representatives { get { return distinct ?? Members; } }

            internal void Add(Unit unit)
            {
                // Distance depends only on the sampled bytes. Keep every file in the result,
                // but compare each distinct set of bytes just once within this group.
                if (Members.Count > 0)
                {
                    if (signatures == null)
                        signatures = new HashSet<byte[]>(SignatureComparer.Instance) { Members[0].Signature };
                    if (signatures.Add(unit.Signature))
                    {
                        if (distinct != null) distinct.Add(unit);
                    }
                    else if (distinct == null) distinct = new List<Unit>(Members);
                }
                Members.Add(unit);
            }
        }

        private static SampleFailure RetryableSampleFailure(Unit unit, Exception error)
        {
            if (!(error is IOException) || error is CleanSampleEof || unit.MissingSample ||
                unit.CachePath == null || unit.PathDependentFormat != null) return SampleFailure.None;
            if (error.Message == MissingFrameMessage) return SampleFailure.IncompleteFrame;
            if (String.Equals(unit.Codec, "vp9", StringComparison.OrdinalIgnoreCase) &&
                error.Message.IndexOf("Error submitting packet to decoder: Invalid data found when processing input",
                    StringComparison.OrdinalIgnoreCase) >= 0) return SampleFailure.Vp9Packet;
            return SampleFailure.None;
        }

        private static bool ConfirmSampleFailures(ScanResult saved, string decoder, Reporting reporting, CancellationToken cancel)
        {
            if (saved.RetrySamples.Count == 0) return true;
            if (decoder == null) return false;
            var cache = new FingerprintCache();
            int done = 0;
            const string stage = "Rechecking incomplete video samples";
            reporting.Send(stage, 0, saved.RetrySamples.Count);
            var options = new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Min(3, Environment.ProcessorCount) };
            var retries = Parallel.ForEach(saved.RetrySamples, options, (sample, loop) =>
            {
                var unit = new Unit();
                unit.Copies.Add(sample.Key);
                // A current, metadata-only fingerprint is required. A new signature or a
                // clean EOF from a subsequent scan must go through normal matching.
                if (!cache.TryRead(unit) || unit.Signature != null || unit.MissingSample) { loop.Stop(); return; }
                try
                {
                    Sample(unit, decoder, cancel);
                    // Recovered a signature. Discard the staged groups and compare afresh.
                    loop.Stop();
                    return;
                }
                catch (Exception ex)
                {
                    if (!FileError(ex)) throw;
                    if (RetryableSampleFailure(unit, ex) != sample.Value) { loop.Stop(); return; }
                    // The absence of a signature is unchanged. Report today's diagnostics,
                    // including the current decoder's message rather than replaying old text.
                    Warn(saved, sample.Key.Path + ": " + ex.Message);
                }
                reporting.Send(stage, Interlocked.Increment(ref done), saved.RetrySamples.Count);
            });
            if (!retries.IsCompleted) return false;
            saved.Warnings.Sort(Paths);
            return true;
        }

        private static List<List<Unit>> VisualSets(List<Unit> units, string decoder, FingerprintCache cache,
            ScanResult result, Reporting reporting, CancellationToken cancel)
        {
            var options = new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Min(3, Environment.ProcessorCount) };
            var ordered = units.Where(u => u.Duration > 0).OrderBy(u => u.Duration).ThenBy(u => u.First.Path, Paths).ToList();
            var candidates = new List<Unit>();
            for (int i = 0; i < ordered.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                // A duration candidate can only exist if one of the adjacent sorted items qualifies.
                if ((i > 0 && NearDuration(ordered[i - 1], ordered[i])) ||
                    (i + 1 < ordered.Count && NearDuration(ordered[i], ordered[i + 1])))
                    candidates.Add(ordered[i]);
            }
            int done = 0;
            reporting.Send("Sampling video frames", 0, candidates.Count);
            Parallel.For(0, candidates.Count, options, index =>
            {
                Unit unit = candidates[index];
                try
                {
                    if (unit.MissingSample)
                    {
                        if (!Stable(unit.First, cancel)) throw new IOException("File changed during scan.");
                        throw new IOException(MissingFrameMessage);
                    }
                    if (unit.Signature == null)
                    {
                        using (var held = MediaVersions.HoldFallback(unit.First, cancel))
                        {
                            unit.Signature = Sample(unit, decoder, cancel);
                            if (held == null && !Stable(unit.First, cancel)) throw new IOException("File changed during scan.");
                        }
                        cache.Write(unit);
                    }
                    unit.CheckDetail = NeedsDetailCheck(unit.Signature);
                    if (unit.CheckDetail) unit.Detail = new DetailProfile(unit.Signature);
                    // Summaries pay off when a file has many nearby durations to compare.
                    const int nearbyFiles = 16;
                    if ((index >= nearbyFiles && NearDuration(candidates[index - nearbyFiles], unit)) ||
                        (index + nearbyFiles < candidates.Count && NearDuration(unit, candidates[index + nearbyFiles])))
                        unit.ColorSums = FrameColorSums(unit.Signature);
                }
                catch (Exception ex)
                {
                    if (!FileError(ex)) throw;
                    unit.Signature = null;
                    if (ex is CleanSampleEof && unit.CachePath != null)
                    {
                        // Only a completed decode with empty output is reusable. Write rechecks
                        // the source version. Process failures and diagnostics stay retryable.
                        cancel.ThrowIfCancellationRequested();
                        unit.MissingSample = true;
                        cache.Write(unit);
                    }
                    Warn(result, unit.First.Path + ": " + ex.Message);
                    // Only clean EOF is reusable without a retry. For specific incomplete
                    // samples store a retry obligation, never a negative fingerprint.
                    if (unit.MissingSample && ex.Message == MissingFrameMessage && unit.CachePath != null)
                        lock (result.MissingSamples) result.MissingSamples.Add(unit.First);
                    else
                    {
                        var failure = RetryableSampleFailure(unit, ex);
                        if (failure != SampleFailure.None)
                            lock (result.RetrySamples) result.RetrySamples.Add(unit.First, failure);
                    }
                }
                reporting.Send("Sampling video frames", Interlocked.Increment(ref done), candidates.Count);
            });
            // Every distinct encoding in a set must match every other encoding. A weak A-B-C chain
            // cannot put two dissimilar endpoints into the same review group.
            var sets = new List<List<Unit>>();
            var active = new List<VisualSet>();
            var assigned = new HashSet<Unit>();
            reporting.Send("Comparing frames", 0, candidates.Count);
            for (int i = 0; i < candidates.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                Unit candidate = candidates[i];
                if (candidate.Signature != null && (!candidate.CheckDetail || candidate.Detail.Usable))
                {
                    active.RemoveAll(group => !NearDuration(group.Members[0], candidate));
                    VisualSet best = null;
                    double bestError = Double.MaxValue;
                    foreach (VisualSet group in active)
                    {
                        double worst = 0;
                        foreach (Unit prior in group.Representatives)
                        {
                            cancel.ThrowIfCancellationRequested();
                            worst = Math.Max(worst, Distance(prior, candidate));
                            if (worst >= bestError) break;
                        }
                        if (worst < bestError)
                        {
                            best = group;
                            bestError = worst;
                            if (bestError == 0) break; // No later group can improve on a perfect score.
                        }
                    }
                    if (best == null)
                    {
                        best = new VisualSet();
                        sets.Add(best.Members);
                        active.Add(best);
                    }
                    best.Add(candidate);
                    assigned.Add(candidate);
                }
                reporting.Send("Comparing frames", i + 1, candidates.Count);
            }
            foreach (Unit unit in units)
                if (!assigned.Contains(unit)) sets.Add(new List<Unit> { unit });
            return sets;
        }

        private static bool NeedsTimelineCheck(List<Unit> set)
        {
            // A shared opening can cover all five samples at any runtime. Units in a set
            // are duration ordered. Byte-identical copies already share a single unit.
            return set.Count > 1 && set[0].Duration >= 3 && set[set.Count - 1].Duration <= 24 * 3600;
        }

        private sealed class VerifiedVisualGroup
        {
            internal readonly List<Unit> Members = new List<Unit>(), Representatives = new List<Unit>();
        }

        private static void VerifyVisualSets(List<List<Unit>> sets, Func<VideoItem, byte[]> read,
            Reporting reporting, CancellationToken cancel)
        {
            if (!sets.Any(NeedsTimelineCheck)) return;
            var verified = new List<List<Unit>>();
            int total = sets.Where(NeedsTimelineCheck).Sum(set => set.Count), done = 0;
            reporting.Send("Verifying visual matches", 0, total);
            foreach (var set in sets)
            {
                cancel.ThrowIfCancellationRequested();
                if (!NeedsTimelineCheck(set)) { verified.Add(set); continue; }
                var partitions = new List<VerifiedVisualGroup>();
                var repeated = new Dictionary<string, VerifiedVisualGroup>();
                var recent = new Dictionary<Unit, PartialMatcher.VisualTimeline>();
                const int budget = 8 * 1024 * 1024;
                int resident = 0;
                Func<Unit, PartialMatcher.VisualTimeline> timeline = unit =>
                {
                    PartialMatcher.VisualTimeline value;
                    if (recent.TryGetValue(unit, out value)) return value;
                    byte[] raw = read(unit.First);
                    if (raw == null) return null;
                    value = new PartialMatcher.VisualTimeline(raw, cancel);
                    // Allow for both low-resolution pixels and their dark-frame contours.
                    int size = raw.Length + raw.Length / 4;
                    if (size > budget) return value;
                    if (recent.Count >= 64 || resident > budget - size) { recent.Clear(); resident = 0; }
                    resident += size;
                    return recent[unit] = value;
                };
                using (var digest = SHA256.Create())
                foreach (var unit in set)
                {
                    cancel.ThrowIfCancellationRequested();
                    var raw = timeline(unit);
                    string key = raw != null && set.Count > 16 ? Convert.ToBase64String(digest.ComputeHash(raw.Pixels)) : null;
                    VerifiedVisualGroup group = null;
                    if (key == null || !repeated.TryGetValue(key, out group))
                    {
                        if (raw != null) group = partitions.FirstOrDefault(part => part.Representatives.Count > 0 && part.Representatives.All(prior =>
                        {
                            cancel.ThrowIfCancellationRequested();
                            var other = timeline(prior);
                            return other != null && PartialMatcher.ConsistentVisualTimelines(raw, other, cancel);
                        }));
                        if (group == null)
                        {
                            group = new VerifiedVisualGroup();
                            partitions.Add(group);
                        }
                        if (raw != null) group.Representatives.Add(unit);
                        if (key != null) repeated.Add(key, group);
                    }
                    group.Members.Add(unit);
                    reporting.Send("Verifying visual matches", ++done, total);
                }
                verified.AddRange(partitions.Select(group => group.Members));
            }
            sets.Clear();
            sets.AddRange(verified);
        }

        private static List<VideoItem> FullSceneCandidates(List<List<Unit>> sets, CancellationToken cancel)
        {
            var ordered = sets.SelectMany(set => set.Select(u => new { Video = u.First, Set = set }))
                .Where(v => PartialMatcher.SupportsFullScene(v.Video.Duration))
                .OrderBy(v => v.Video.Duration).ThenBy(v => v.Video.Path, Paths).ToList();
            var candidates = new List<VideoItem>();
            // For a run belonging to the same existing result, only its two outside
            // neighbors can be the nearest-duration video from a different result.
            for (int first = 0; first < ordered.Count; )
            {
                cancel.ThrowIfCancellationRequested();
                int end = first + 1;
                while (end < ordered.Count && ordered[end].Set == ordered[first].Set) end++;
                for (int i = first; i < end; i++)
                {
                    var video = ordered[i].Video;
                    if ((first > 0 && NearDuration(video.Duration, ordered[first - 1].Video.Duration)) ||
                        (end < ordered.Count && NearDuration(video.Duration, ordered[end].Video.Duration))) candidates.Add(video);
                }
                first = end;
            }
            return candidates;
        }

        private static bool NearDuration(Unit left, Unit right) { return NearDuration(left.Duration, right.Duration); }

        internal static bool NearDuration(double left, double right)
        {
            double shorter = Math.Min(left, right);
            double tolerance = Math.Min(1.25, Math.Max(0.12, shorter * 0.005));
            // Avoid calling a 0.10 second clip and a 0.20 second clip the same.
            return Math.Abs(left - right) <= Math.Min(tolerance, shorter * 0.1);
        }

        private static double Number(string text)
        {
            double value;
            return Double.TryParse(text, NumberStyles.Float, Invariant, out value) &&
                value > 0 && !Double.IsInfinity(value) ? value : 0;
        }

        private static long Rate(string text)
        {
            long value;
            return Int64.TryParse(text, NumberStyles.Integer, Invariant, out value) && value > 0 ? value : 0;
        }

        private static void Probe(Unit unit, string tool, CancellationToken cancel)
        {
            string args = "-v error -protocol_whitelist file,pipe -select_streams V:0 " +
                "-show_entries stream=width,height,duration,avg_frame_rate,codec_name,bit_rate:format=format_name,duration,bit_rate -of default " + Quote(unit.First.Path);
            string demuxer = ApplyMediaDetails(unit, Encoding.UTF8.GetString(RunTool(tool, args, 8192, 30, cancel)));
            if (!SelfContainedFormats.Contains(demuxer))
            {
                // A playlist can have a video extension. Its NTFS revision says nothing about its segments.
                unit.CachePath = null;
                unit.PathDependentFormat = demuxer ?? "";
                string firstContext = InputContext(unit, unit.First);
                foreach (VideoItem item in unit.Copies)
                {
                    if (!Paths.Equals(firstContext, InputContext(unit, item))) continue;
                    item.ToolVersion = null;
                    item.ExternalMediaDependencies = ExternalFormats.Contains(demuxer);
                }
            }
        }

        // FFmpeg's default MOV options disable external track references. For unfamiliar demuxers
        // keep normal matching, and read the actual metadata, frames and timelines again next scan.
        private static readonly HashSet<string> SelfContainedFormats = new HashSet<string>(StringComparer.Ordinal)
        {
            "mov,mp4,m4a,3gp,3g2,mj2", "matroska,webm", "avi", "asf", "mpeg", "mpegts", "mpegtsraw",
            "flv", "live_flv", "ogg", "dv", "yuv4mpegpipe", "h264", "hevc", "mjpeg", "ivf", "mpegvideo", "m4v", "nut"
        };
        private static readonly HashSet<string> ExternalFormats = new HashSet<string>(StringComparer.Ordinal)
        {
            "concat", "hls", "dash", "avisynth", "vapoursynth"
        };

        private static string ApplyMediaDetails(Unit unit, string response)
        {
            string section = "", demuxer = null;
            double streamDuration = 0, formatDuration = 0;
            foreach (string raw in response.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("[")) { section = line; continue; }
                int separator = line.IndexOf('=');
                if (separator <= 0) continue;
                string key = line.Substring(0, separator);
                string value = line.Substring(separator + 1);
                if (section == "[STREAM]")
                {
                    if (key == "width") Int32.TryParse(value, out unit.Width);
                    if (key == "height") Int32.TryParse(value, out unit.Height);
                    if (key == "codec_name") unit.Codec = value == "unknown" ? null : value;
                    if (key == "bit_rate") unit.VideoBitRate = Rate(value);
                    if (key == "duration") streamDuration = Number(value);
                    if (key == "avg_frame_rate")
                    {
                        string[] fraction = value.Split('/');
                        if (fraction.Length == 2 && Number(fraction[1]) > 0)
                            unit.FrameRate = Number(fraction[0]) / Number(fraction[1]);
                    }
                }
                if (section == "[FORMAT]" && key == "duration") formatDuration = Number(value);
                if (section == "[FORMAT]" && key == "bit_rate") unit.BitRate = Rate(value);
                if (section == "[FORMAT]" && key == "format_name") demuxer = value;
            }
            if (unit.Width <= 0 || unit.Height <= 0) throw new IOException("No decodable video stream.");
            unit.Duration = streamDuration > 0 ? streamDuration : formatDuration;
            if (unit.Duration <= 0) throw new IOException("Video duration is unavailable.");
            unit.FrameInterval = unit.FrameRate > 0 ? 1.0 / unit.FrameRate : 1.0 / 25;
            if (unit.BitRate == 0)
            {
                double estimated = unit.First.Size * 8.0 / (formatDuration > 0 ? formatDuration : unit.Duration);
                if (estimated > 0 && estimated < Int64.MaxValue) unit.BitRate = (long)Math.Round(estimated);
            }
            return demuxer;
        }

        private const string SampleOptions = "-hide_banner -nostdin -loglevel error ";
        private const string SampleInputOptions = "-protocol_whitelist file,pipe -threads 1 ";
        private const string SampleScale = "scale=16:12:flags=area";
        // Five independent decoders can occupy over 750 MiB per worker at 4K.
        private const long MaxFiveSeekPixels = 1920L * 1080;
        internal const string MissingFrameMessage = "A sample position contained no complete video frame.";

        private sealed class CleanSampleEof : IOException
        {
            public CleanSampleEof() : base(MissingFrameMessage) {}
        }

        private sealed class SampleAttempt
        {
            public bool Clean = true;
            public void MarkUncertain() { Clean = false; }
        }

        private static byte[] Sample(Unit unit, string tool, CancellationToken cancel)
        {
            double latest = Math.Max(0, unit.Duration - unit.FrameInterval * 1.1);
            var times = new List<double>(Positions.Length);
            foreach (double position in Positions)
            {
                double at = Math.Min(unit.Duration * position, latest);
                if (times.Count == 0 || at != times[times.Count - 1]) times.Add(at);
            }
            if (times.Count == Positions.Length && unit.PathDependentFormat == null &&
                unit.Width > 0 && unit.Height > 0 && (long)unit.Width * unit.Height <= MaxFiveSeekPixels)
            {
                // Use the identical seeks and RGB filters. A failed speculative run
                // must not affect the fallback's clean-EOF decision or recovery budget.
                try
                {
                    byte[] all = TrySampleBatch(unit, times, 0, times.Count, tool, cancel, new SampleAttempt());
                    if (all != null) return all;
                }
                catch (System.ComponentModel.Win32Exception) { cancel.ThrowIfCancellationRequested(); }
            }
            var bytes = new byte[SignatureBytes];
            var recoveryTime = new Stopwatch();
            var attempt = new SampleAttempt();
            for (int first = 0; first < times.Count; )
            {
                int count = Math.Min(first == 0 ? 2 : 3, times.Count - first);
                byte[] batch = count > 1 ? TrySampleBatch(unit, times, first, count, tool, cancel, attempt) : null;
                if (batch != null)
                    Buffer.BlockCopy(batch, 0, bytes, first * FrameBytes, batch.Length);
                else
                {
                    for (int i = first; i < first + count; i++)
                    {
                        byte[] frame = SampleAt(unit, times[i], tool, recoveryTime, cancel, attempt);
                        Buffer.BlockCopy(frame, 0, bytes, i * FrameBytes, FrameBytes);
                    }
                }
                first += count;
            }
            // Clamping the increasing positions can repeat the final timestamp on very short files.
            for (int i = times.Count; i < Positions.Length; i++)
                Buffer.BlockCopy(bytes, (times.Count - 1) * FrameBytes, bytes, i * FrameBytes, FrameBytes);
            return bytes;
        }

        private static byte[] TrySampleBatch(Unit unit, List<double> times, int first, int count, string tool, CancellationToken cancel,
            SampleAttempt attempt)
        {
            var args = new StringBuilder(SampleOptions);
            var filters = new StringBuilder();
            var frames = new StringBuilder();
            bool vp8 = String.Equals(unit.Codec, "vp8", StringComparison.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                double at = times[first + i];
                args.Append(SampleInputOptions);
                if (at != 0 || !vp8) args.Append("-ss ").Append(at.ToString("0.######", Invariant)).Append(' ');
                args.Append("-i ").Append(Quote(unit.First.Path)).Append(' ');
                filters.Append('[').Append(i).Append(":V:0]trim=end_frame=1,setpts=PTS-STARTPTS,")
                    .Append(SampleScale).Append(",format=rgb24[x").Append(i).Append("];");
                frames.Append("[x").Append(i).Append(']');
            }
            // Stack one RGB frame from each independent seek in input order. An empty branch
            // ends the stack; it cannot shift a later frame into the missing sample's slot.
            filters.Append(frames).Append("vstack=inputs=").Append(count).Append(":shortest=1[out]");
            args.Append("-filter_complex_threads 1 -filter_complex ").Append(Quote(filters.ToString()))
                .Append(" -map \"[out]\" -frames:v 1 -threads 1 -pix_fmt rgb24 -f rawvideo pipe:1");
            if (args.Length + tool.Length + 4 >= 32767) { attempt.MarkUncertain(); return null; } // Windows command-line limit
            int expected = count * FrameBytes;
            try
            {
                byte[] batch = RunTool(tool, args.ToString(), expected + 1, 45, cancel, true);
                if (batch.Length != 0 && batch.Length != expected) attempt.MarkUncertain();
                return batch.Length == expected ? batch : null;
            }
            catch (IOException) { attempt.MarkUncertain(); return null; } // Retry single seeks, without recording an EOF.
        }

        private static byte[] SampleAt(Unit unit, double at, string tool, Stopwatch recoveryTime, CancellationToken cancel,
            SampleAttempt attempt)
        {
            byte[] frame = Frame(unit, at, tool, recoveryTime, cancel, attempt);
            // A VFR tail may run for seconds after its final frame.
            if (frame.Length == 0 && at > 0)
                frame = Frame(unit, Math.Max(0, at - Math.Max(unit.FrameInterval * 2, unit.Duration * 0.06)), tool, recoveryTime, cancel, attempt);
            if (frame.Length == FrameBytes) return frame;
            if (String.Equals(unit.Codec, "vp8", StringComparison.OrdinalIgnoreCase))
                throw new IOException("No complete VP8 frame was available for the sample at " + at.ToString("0.######", Invariant) + " s.");
            if (frame.Length == 0 && attempt.Clean) throw new CleanSampleEof();
            throw new IOException(MissingFrameMessage);
        }

        private static string Quote(string file) { return "\"" + file + "\""; }

        private static byte[] Frame(Unit unit, double time, string tool, Stopwatch recoveryTime, CancellationToken cancel,
            SampleAttempt attempt)
        {
            const string options = SampleOptions + SampleInputOptions;
            const string output = "-map 0:V:0 -an -sn -dn -filter_threads 1 -vf " + SampleScale + " -frames:v 1 -threads 1 -pix_fmt rgb24 -f rawvideo pipe:1";
            string stamp = time.ToString("0.######", Invariant);
            string seek = "-ss " + stamp + " ";
            string input = "-i " + Quote(unit.First.Path) + " ";
            bool vp8 = String.Equals(unit.Codec, "vp8", StringComparison.OrdinalIgnoreCase);
            bool emptySeek = false;
            try
            {
                byte[] frame = RunTool(tool, options + (time == 0 && vp8 ? "" : seek) + input + output, FrameBytes + 1,
                    45, cancel, false, attempt.MarkUncertain);
                if (frame.Length != 0 || !vp8 || time == 0) return frame;
                emptySeek = true;
            }
            catch (IOException ex)
            {
                if (!VideoDecodeErrors.IsVp8PacketFailure(unit.Codec, ex.Message)) throw;
            }

            string note = "Could not read the VP8 video frame at " + stamp + " s for visual comparison.";
            if (time <= 0) throw new IOException(note);
            // A bad seek index can land on an interframe without its reference. Decode
            // from the start to the same timestamp and share one retry budget across this file.
            int remainingSeconds = 15 - (int)recoveryTime.Elapsed.TotalSeconds;
            if (remainingSeconds <= 0) throw new IOException(note + " The recovery time limit was reached.");
            recoveryTime.Start();
            try
            {
                byte[] recovered = RunTool(tool, options + "-xerror " + input + seek + output, FrameBytes + 1, remainingSeconds, cancel);
                // Both reads can legitimately reach the end of a variable-frame-rate video.
                if (recovered.Length == FrameBytes || (emptySeek && recovered.Length == 0)) return recovered;
            }
            catch (IOException ex)
            {
                if (!VideoDecodeErrors.IsVp8PacketFailure(unit.Codec, ex.Message))
                    throw new IOException(note + " " + ex.Message, ex);
            }
            finally { recoveryTime.Stop(); }
            throw new IOException(note);
        }

        // Color and layout are compared together. A few frames can move at a new frame rate,
        // but a single drastically different scene is evidence against calling the clips copies.
        private const int FrameCap = 35 * FrameBytes, LooseFrameCap = 18 * FrameBytes, TotalCap = 12 * SignatureBytes;

        private static int[] FrameColorSums(byte[] signature)
        {
            // Each frame is partitioned into four quadrants and three color channels.
            var sums = new int[Positions.Length * 12];
            int i = 0;
            for (int frame = 0; frame < Positions.Length; frame++)
                for (int y = 0; y < SampleHeight; y++)
                    for (int x = 0; x < SampleWidth; x++, i += 3)
                    {
                        int block = frame * 12 + (y >= SampleHeight / 2 ? 6 : 0) + (x >= SampleWidth / 2 ? 3 : 0);
                        sums[block] += signature[i];
                        sums[block + 1] += signature[i + 1];
                        sums[block + 2] += signature[i + 2];
                    }
            return sums;
        }

        private static bool ExceedsColorBounds(int[] left, int[] right)
        {
            // The difference of two sums is at most the sum of the absolute pixel
            // differences. Only reject when these lower bounds already exceed a cap.
            int total = 0, looseFrames = 0;
            for (int start = 0; start < left.Length; start += 12)
            {
                int frame = 0;
                for (int i = start; i < start + 12; i++) frame += PixelMath.AbsDifference(left[i] - right[i]);
                total += frame;
                if (frame > FrameCap || (frame > LooseFrameCap && ++looseFrames > 1) || total > TotalCap) return true;
            }
            return false;
        }

        private static double Distance(Unit a, Unit b)
        {
            if (a.ColorSums != null && b.ColorSums != null && ExceedsColorBounds(a.ColorSums, b.ColorSums)) return Double.MaxValue;
            byte[] left = a.Signature, right = b.Signature;
            int sum = VectorScores.Color == null ? ColorError(left, right) :
                VectorScores.Color(left, right, FrameBytes, Positions.Length, FrameCap, LooseFrameCap, TotalCap);
            if (sum < 0) return Double.MaxValue;
            if (a.CheckDetail || b.CheckDetail)
            {
                var x = a.Detail ?? (a.Detail = new DetailProfile(left));
                var y = b.Detail ?? (b.Detail = new DetailProfile(right));
                if (!x.Matches(y)) return Double.MaxValue;
            }
            return (double)sum / SignatureBytes;
        }

        private static int ColorError(byte[] left, byte[] right)
        {
            int sum = 0, looseFrames = 0;
            for (int frame = 0; frame < Positions.Length; frame++)
            {
                int start = frame * FrameBytes, end = start + FrameBytes;
                int frameError = 0;
                for (int i = start; i < end; i += 3)
                {
                    frameError += PixelMath.AbsDifference(left[i] - right[i]) + PixelMath.AbsDifference(left[i + 1] - right[i + 1])
                        + PixelMath.AbsDifference(left[i + 2] - right[i + 2]);
                    if (frameError > FrameCap) return -1;
                }
                if (frameError > LooseFrameCap && ++looseFrames > 1) return -1;
                sum += frameError;
                if (sum > TotalCap) return -1;
            }
            return sum;
        }

        private static bool NeedsDetailCheck(byte[] signature)
        {
            int dark = 0, darkFrames = 0, difference = 0;
            for (int start = 0; start < signature.Length; start += FrameBytes)
            {
                int frameDark = 0;
                for (int i = start; i < start + FrameBytes; i += 3)
                {
                    int luminance = (signature[i] + 2 * signature[i + 1] + signature[i + 2]) / 4;
                    if (luminance < 48) frameDark++;
                    for (int c = 0; c < 3; c++) difference += Math.Abs(signature[i + c] - signature[c]);
                }
                // Bright shared credits must not obscure two dark main-footage samples.
                if (frameDark >= SampleWidth * SampleHeight / 2 && ++darkFrames >= 2) return true;
                dark += frameDark;
            }
            return dark >= SampleWidth * SampleHeight * Positions.Length / 2 || difference <= signature.Length * 5;
        }

        private sealed class DetailProfile
        {
            private readonly sbyte[] edges = new sbyte[2 * SignatureBytes];
            private readonly sbyte[] motion = new sbyte[SignatureBytes - FrameBytes];
            private readonly int[] energy = new int[Positions.Length];
            private readonly int motionEnergy;
            private readonly bool hasMotion, broadDetail;
            internal readonly bool Usable;

            // A two-level dead band reduces codec noise. Clipping also limits the influence of
            // one bright logo relative to fainter detail in the rest of a dark picture.
            private static sbyte Feature(int value)
            {
                return (sbyte)(Math.Sign(value) * Math.Min(96, Math.Max(0, Math.Abs(value) - 2)));
            }

            internal DetailProfile(byte[] signature)
            {
                const int pixels = SampleWidth * SampleHeight;
                int supportedFrames = 0, broadFrames = 0, movingTransitions = 0;
                var previousMeans = new int[3];
                for (int frame = 0; frame < Positions.Length; frame++)
                {
                    int start = frame * FrameBytes, strongPixels = 0, transitionEnergy = 0;
                    var mean = new int[3];
                    for (int j = 0; j < FrameBytes; j++) mean[j % 3] += signature[start + j];
                    for (int c = 0; c < 3; c++) mean[c] = (mean[c] + pixels / 2) / pixels;
                    for (int p = 0; p < pixels; p++)
                    {
                        int strongest = 0;
                        for (int c = 0; c < 3; c++)
                        {
                            int i = start + 3 * p + c, value = signature[i];
                            int dx = p % SampleWidth == 0 ? 0 : Feature(value - signature[i - 3]);
                            int dy = p < SampleWidth ? 0 : Feature(value - signature[i - 3 * SampleWidth]);
                            edges[2 * i] = (sbyte)dx;
                            edges[2 * i + 1] = (sbyte)dy;
                            energy[frame] += dx * dx + dy * dy;
                            strongest = Math.Max(strongest, Math.Max(Math.Abs(dx), Math.Abs(dy)));
                            if (frame == 0) continue;
                            // Remove a scene-wide exposure change before comparing local motion.
                            int change = Feature(value - signature[i - FrameBytes] - (mean[c] - previousMeans[c]));
                            motion[i - FrameBytes] = (sbyte)change;
                            transitionEnergy += change * change;
                        }
                        if (strongest >= 3) strongPixels++;
                    }
                    if (energy[frame] >= FrameBytes / 3) supportedFrames++;
                    if (strongPixels >= pixels / 4) broadFrames++;
                    if (transitionEnergy >= FrameBytes / 3) movingTransitions++;
                    motionEnergy += transitionEnergy;
                    previousMeans = mean;
                }
                hasMotion = movingTransitions >= 2;
                broadDetail = broadFrames >= 3;
                Usable = supportedFrames >= 2 && (hasMotion || broadDetail);
            }

            internal bool Matches(DetailProfile other)
            {
                if (!Usable || !other.Usable) return false;
                int agreeing = 0, disagreeing = 0;
                for (int frame = 0; frame < Positions.Length; frame++)
                {
                    int total = energy[frame] + other.energy[frame];
                    if (Math.Max(energy[frame], other.energy[frame]) < FrameBytes / 3) continue;
                    if (SquaredError(edges, other.edges, frame * 2 * FrameBytes, 2 * FrameBytes) <= total * .45)
                        agreeing++;
                    else if (++disagreeing > 1) return false;
                }
                if (agreeing < 2) return false;
                if (!hasMotion && !other.hasMotion) return broadDetail && other.broadDetail;
                return SquaredError(motion, other.motion, 0, motion.Length) <= .45 * (motionEnergy + other.motionEnergy);
            }

            private static int SquaredError(sbyte[] a, sbyte[] b, int offset, int length)
            {
                if (VectorScores.Squared != null) return VectorScores.Squared(a, b, offset, length);
                int sum = 0;
                for (int i = offset; i < offset + length; i++)
                {
                    int d = a[i] - b[i];
                    sum += d * d;
                }
                return sum;
            }
        }

        private static byte[] Drain(Stream input, int limit)
        {
            var buffer = new byte[4096];
            using (var saved = new MemoryStream())
            {
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    int keep = Math.Min(count, limit - (int)saved.Length);
                    if (keep > 0) saved.Write(buffer, 0, keep);
                }
                return saved.ToArray();
            }
        }

        internal static byte[] RunTool(string exe, string arguments, int maxBytes, int timeoutSeconds, CancellationToken cancel,
            bool rejectDiagnostics = false, Action onDiagnostic = null)
        {
            cancel.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var process = Process.Start(start))
            {
                Task<byte[]> output = Task.Run(() => Drain(process.StandardOutput.BaseStream, maxBytes));
                Task<byte[]> errors = Task.Run(() => Drain(process.StandardError.BaseStream, 1200));
                try
                {
                    var timer = Stopwatch.StartNew();
                    while (!process.WaitForExit(100))
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (timer.Elapsed.TotalSeconds >= timeoutSeconds)
                            throw new IOException(Path.GetFileName(exe) + " exceeded the time limit.");
                    }
                    cancel.ThrowIfCancellationRequested();
                    Task.WaitAll(output, errors);
                    if (errors.Result.Length > 0 && onDiagnostic != null) onDiagnostic();
                    if (process.ExitCode != 0 || (rejectDiagnostics && errors.Result.Length > 0))
                    {
                        string reason = Encoding.UTF8.GetString(errors.Result).Trim().Replace("\r", " ").Replace("\n", " ");
                        throw new IOException(reason.Length > 0 ? reason : Path.GetFileName(exe) + " could not read this video.");
                    }
                    return output.Result;
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        try { process.Kill(); } catch (InvalidOperationException) { }
                        process.WaitForExit();
                    }
                    Task.WaitAll(output, errors);
                }
            }
        }

        private sealed class FingerprintCache
        {
            private const int Limit = 32768;
            private const int RecordVersion = 0x33464456;
            // Older versions safely treat this metadata-only outcome as an unknown record.
            private const int MissingSampleRecordVersion = 0x45464456;
            private const int HeaderBytes = 46;
            private const int MaxCodecBytes = 128;
            private string folder;
            private int writes;

            public FingerprintCache()
            {
                try
                {
                    string local = DataPaths.Folder;
                    if (String.IsNullOrEmpty(local)) return;
                    // The folder version describes the frame fingerprint. Its metadata record is separately versioned.
                    string path = Path.Combine(local, "Fingerprints-v1");
                    Directory.CreateDirectory(path);
                    folder = path;
                }
                catch (Exception ex) { if (!FileError(ex)) throw; }
            }

            public bool TryRead(Unit unit)
            {
                if (folder == null) return false;
                try
                {
                    string key = MediaVersions.FeatureKey(unit.First);
                    if (key == null || !Stable(unit.First)) return false;
                    unit.CachePath = Path.Combine(folder, key + ".sig");
                    if (!File.Exists(unit.CachePath)) return false;
                    using (var stored = new BinaryReader(File.OpenRead(unit.CachePath)))
                    {
                        long length = stored.BaseStream.Length - 32;
                        if (length < HeaderBytes || length > HeaderBytes + MaxCodecBytes + SignatureBytes) return false;
                        byte[] data = stored.ReadBytes((int)length);
                        if (data.Length != length || !Checksum(unit.CachePath, data, data.Length)
                            .SequenceEqual(stored.ReadBytes(32))) return false;
                        using (var input = new BinaryReader(new MemoryStream(data, false)))
                        {
                            int version = input.ReadInt32();
                            if (version != RecordVersion && version != MissingSampleRecordVersion) return false;
                            double duration = input.ReadDouble(), rate = input.ReadDouble();
                            int width = input.ReadInt32(), height = input.ReadInt32();
                            long bitRate = input.ReadInt64(), videoBitRate = input.ReadInt64();
                            int codecBytes = input.ReadUInt16();
                            long remaining = length - HeaderBytes - codecBytes;
                            if (!(duration > 0) || Double.IsInfinity(duration) || !(rate >= 0) ||
                                Double.IsInfinity(rate) || width <= 0 || height <= 0 || bitRate < 0 || videoBitRate < 0 ||
                                codecBytes > MaxCodecBytes || (remaining != 0 && remaining != SignatureBytes) ||
                                (version == MissingSampleRecordVersion && remaining != 0)) return false;
                            unit.Codec = Encoding.UTF8.GetString(input.ReadBytes(codecBytes));
                            unit.Duration = duration;
                            unit.FrameRate = rate;
                            unit.FrameInterval = rate > 0 ? 1.0 / rate : 1.0 / 25;
                            unit.Width = width;
                            unit.Height = height;
                            unit.BitRate = bitRate;
                            unit.VideoBitRate = videoBitRate;
                            unit.Signature = remaining == 0 ? null : input.ReadBytes(SignatureBytes);
                            unit.MissingSample = version == MissingSampleRecordVersion;
                            return true;
                        }
                    }
                }
                catch (Exception ex) { if (!FileError(ex)) throw; return false; }
            }

            public void Write(Unit unit)
            {
                if (unit.CachePath == null || !Stable(unit.First)) return;
                byte[] codec = Encoding.UTF8.GetBytes(unit.Codec ?? "");
                if (codec.Length > MaxCodecBytes) return;
                string temp = unit.CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var body = new MemoryStream())
                    using (var output = new BinaryWriter(body))
                    {
                        output.Write(unit.MissingSample ? MissingSampleRecordVersion : RecordVersion);
                        output.Write(unit.Duration);
                        output.Write(unit.FrameRate);
                        output.Write(unit.Width);
                        output.Write(unit.Height);
                        output.Write(unit.BitRate);
                        output.Write(unit.VideoBitRate);
                        output.Write((ushort)codec.Length);
                        output.Write(codec);
                        if (unit.Signature != null) output.Write(unit.Signature);
                        output.Flush();
                        byte[] data = body.GetBuffer();
                        int length = (int)body.Length;
                        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            file.Write(data, 0, length);
                            file.Write(Checksum(unit.CachePath, data, length), 0, 32);
                        }
                    }
                    if (File.Exists(unit.CachePath)) File.Replace(temp, unit.CachePath, null);
                    else File.Move(temp, unit.CachePath);
                    if (Interlocked.Increment(ref writes) % 2048 == 0) Trim();
                }
                catch (Exception ex) { if (!FileError(ex)) throw; }
                finally
                {
                    try { File.Delete(temp); }
                    catch (Exception ex) { if (!FileError(ex)) throw; }
                }
            }

            private static byte[] Checksum(string path, byte[] data, int length)
            {
                byte[] key = Encoding.ASCII.GetBytes(Path.GetFileNameWithoutExtension(path));
                using (var sha = SHA256.Create())
                {
                    sha.TransformBlock(key, 0, key.Length, key, 0);
                    sha.TransformFinalBlock(data, 0, length);
                    return sha.Hash;
                }
            }

            public void Trim()
            {
                if (folder == null || writes == 0) return;
                try
                {
                    var all = new DirectoryInfo(folder).GetFiles("*.sig");
                    if (all.Length <= Limit) return;
                    foreach (var old in all.OrderBy(f => f.LastWriteTimeUtc).Take(all.Length - Limit)) old.Delete();
                }
                catch (Exception ex) { if (!FileError(ex)) throw; }
            }
        }
    }
}
