using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace FrameTwins
{
    // Two complete scans share each mode's storage allowance. The inventory and toolchain are part
    // of the authenticated record. File paths in review results come from discovery.
    internal sealed partial class ScanCheckpoint
    {
        private const int MaxBytes = 32 * 1024 * 1024;
        private const int MaxGroups = 100000, MaxReferences = 500000;
        // This identifier is part of the stored report format, independent of the app's name.
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Duplicate/verified report/1");
        private static readonly string[] Kinds = { "Exact", "Visual", "Partial", "Variant" };
        private readonly string path, previousPath, inventory;
        private readonly byte[] inventoryTag;

        private ScanCheckpoint(string path, string inventory)
        {
            this.path = path;
            previousPath = Path.ChangeExtension(path, ".previous.bin");
            this.inventory = inventory;
            inventoryTag = Encoding.ASCII.GetBytes(inventory);
        }

        private static string Hash(Action<BinaryWriter> write)
        {
            using (var sha = SHA256.Create())
            using (var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) write(writer);
                stream.FlushFinalBlock();
                return BitConverter.ToString(sha.Hash).Replace("-", "");
            }
        }

        internal static string ToolVersion(string probe, string decoder, CancellationToken cancel)
        {
            return ToolVersionAt(Path.GetDirectoryName(typeof(Scanner).Assembly.Location), probe, decoder, cancel);
        }

        internal static string ToolVersionAt(string app, string probe, string decoder, CancellationToken cancel)
        {
            try
            {
                var paths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                paths.Add(Path.Combine(app, "FrameTwins.Metadata.exe"));
                paths.Add(Path.Combine(app, "FrameTwins.Simd.dll"));
                foreach (string executable in new[] { probe, decoder }.Where(p => p != null).Distinct())
                {
                    paths.Add(Path.GetFullPath(executable));
                    foreach (var dll in Directory.EnumerateFiles(Path.GetDirectoryName(executable), "*.dll"))
                        paths.Add(dll);
                }
                var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string installed = Hash(w =>
                {
#if REUSE_VERIFIED_152_FEATURES
                    // Preserve the published 1.52 key byte for byte on the first update.
                    w.Write(FeatureContract.ToByteArray());
#else
                    w.Write(typeof(Scanner).Module.ModuleVersionId.ToByteArray());
#endif
                    w.Write(probe ?? ""); w.Write(decoder ?? "");
                    foreach (var p in paths)
                    {
                        cancel.ThrowIfCancellationRequested();
                        w.Write(p);
                        try
                        {
                            using (var file = File.Open(p, FileMode.Open, FileAccess.Read, FileShare.Read))
                            {
                                var version = MediaVersions.StreamVersion(file);
                                if (version == null) throw new InvalidDataException();
                                versions.Add(p, version);
                            }
                        }
                        catch (FileNotFoundException) { versions.Add(p, ""); }
                        w.Write(versions[p]);
                    }
                });
#if REUSE_VERIFIED_152_FEATURES
                return CompatibleTools(app, probe, decoder, versions, installed, cancel);
#else
                return installed;
#endif
            }
            catch (Exception ex) { if (!CacheError(ex)) throw; return null; }
        }

        private static string Fingerprint(string[] roots, ScanMode mode, bool recursive,
            IList<VideoItem> files, string tools, CancellationToken cancel)
        {
            return Hash(w =>
            {
                w.Write((int)mode); w.Write(recursive); w.Write(tools);
                // Version comparison order and report layout independently of reusable
                // per-video fingerprints, timelines and decoded frames.
                w.Write("matching-main-content-1.60");
                w.Write(roots.Length);
                foreach (var root in roots.OrderBy(r => r, StringComparer.Ordinal)) w.Write(root ?? "");
                w.Write(files.Count);
                foreach (var f in files)
                {
                    cancel.ThrowIfCancellationRequested();
                    w.Write(f.Path); w.Write(f.Size); w.Write(f.ModifiedUtcTicks); w.Write(f.MediaVersion);
                }
            });
        }

        internal static ScanCheckpoint For(string[] roots, ScanMode mode, bool recursive,
            IList<VideoItem> files, string tools, CancellationToken cancel)
        {
            if (tools == null || files.Count == 0 || files.Count > MaxReferences) return null;
            string local = DataPaths.Folder;
            if (String.IsNullOrEmpty(local)) return null;
            string path = Path.Combine(local, "Reports-v1", mode + ".bin");
            return new ScanCheckpoint(path, Fingerprint(roots, mode, recursive, files, tools, cancel));
        }

        internal bool Matches(string[] roots, ScanMode mode, bool recursive,
            IList<VideoItem> files, string tools, CancellationToken cancel)
        {
            return tools != null && inventory == Fingerprint(roots, mode, recursive, files, tools, cancel);
        }

        private static bool CacheError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException ||
                ex is CryptographicException || ex is System.Security.SecurityException ||
                ex is NotSupportedException || ex is FormatException || ex is ArgumentException;
        }

        internal bool TryLoad(IList<VideoItem> files, CancellationToken cancel, out ScanResult saved)
        {
            return TryLoadFile(path, files, cancel, out saved) || TryLoadFile(previousPath, files, cancel, out saved);
        }

        private bool TryLoadFile(string candidate, IList<VideoItem> files, CancellationToken cancel, out ScanResult saved)
        {
            saved = null;
            try
            {
                cancel.ThrowIfCancellationRequested();
                byte[] sealedData;
                using (var f = File.Open(candidate, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var r = new BinaryReader(f))
                {
                    if (f.Length <= inventoryTag.Length || f.Length > MaxBytes) return false;
                    // The public tag just avoids reading an irrelevant report. The same inventory
                    // must match again inside the authenticated payload before returning any groups.
                    if (!r.ReadBytes(inventoryTag.Length).SequenceEqual(inventoryTag)) return false;
                    int length = (int)f.Length - inventoryTag.Length;
                    sealedData = r.ReadBytes(length);
                    if (sealedData.Length != length) return false;
                }
                cancel.ThrowIfCancellationRequested();
                byte[] data = ProtectedData.Unprotect(sealedData, Entropy, DataProtectionScope.CurrentUser);
                using (var r = new BinaryReader(new MemoryStream(data)))
                {
                    if (r.ReadString() != inventory) return false;
                    ScanResult restored = ReadResult(r, files, cancel);
                    if (r.BaseStream.Position != r.BaseStream.Length) return false;
                    saved = restored;
                }
                return true;
            }
            catch (Exception ex) { if (!CacheError(ex)) throw; return false; }
        }

        internal void Save(ScanResult result, IList<VideoItem> files, CancellationToken cancel)
        {
            string temp = null;
            try
            {
                byte[] data;
                using (var buffer = new MemoryStream())
                using (var w = new BinaryWriter(buffer))
                {
                    w.Write(inventory);
                    WriteResult(w, result, files, cancel);
                    w.Flush();
                    if (buffer.Length > MaxBytes - 4096) return;
                    data = ProtectedData.Protect(buffer.ToArray(), Entropy, DataProtectionScope.CurrentUser);
                }
                cancel.ThrowIfCancellationRequested();
                int bytes = inventoryTag.Length + data.Length;
                if (bytes > MaxBytes) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    f.Write(inventoryTag, 0, inventoryTag.Length);
                    f.Write(data, 0, data.Length);
                }
                cancel.ThrowIfCancellationRequested();
                using (File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                {
                    // Readers open with delete sharing. A simultaneous scan can finish without
                    // publishing if another writer already holds this mode's lock.
                    var primary = new FileInfo(path);
                    var previous = new FileInfo(previousPath);
                    if (primary.Exists && primary.Length <= MaxBytes - bytes)
                        File.Replace(temp, path, previousPath);
                    else
                    {
                        if (previous.Exists && previous.Length > MaxBytes - bytes) File.Delete(previousPath);
                        if (primary.Exists) File.Replace(temp, path, null);
                        else File.Move(temp, path);
                    }
                }
            }
            catch (Exception ex) { if (!CacheError(ex)) throw; }
            finally
            {
                if (temp != null) try { File.Delete(temp); } catch (Exception ex) { if (!CacheError(ex)) throw; }
            }
        }

        private static void WriteResult(BinaryWriter w, ScanResult result, IList<VideoItem> files, CancellationToken cancel)
        {
            var fileIds = new Dictionary<VideoItem, int>();
            for (int i = 0; i < files.Count; i++) fileIds.Add(files[i], i);
            var groups = new List<MatchGroup>();
            var ids = new Dictionary<MatchGroup, int>();
            var members = new HashSet<VideoItem>();
            Action<MatchGroup> register = g =>
            {
                if (!ids.ContainsKey(g)) { ids.Add(g, groups.Count); groups.Add(g); }
                if (groups.Count > MaxGroups) throw new InvalidDataException();
            };
            result.Groups.ForEach(register);
            if (result.ReviewSources != null) result.ReviewSources.ForEach(register);
            long references = result.Groups.Count + (result.ReviewSources == null ? 0 : result.ReviewSources.Count);
            for (int i = 0; i < groups.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var g = groups[i];
                references += g.Files.Count;
                if (g.CompanionRange != null)
                {
                    references++;
                    register(g.CompanionRange);
                }
                if (g.PreviousPartialGroups != null)
                {
                    references += g.PreviousPartialGroups.Count;
                    g.PreviousPartialGroups.ForEach(register);
                }
                if (g.TransitionPairs != null)
                {
                    references += g.TransitionPairs.Count;
                    g.TransitionPairs.ForEach(register);
                }
                if (references > MaxReferences) throw new InvalidDataException();
                members.UnionWith(g.Files);
            }
            w.Write(members.Count);
            foreach (var f in members)
            {
                cancel.ThrowIfCancellationRequested();
                if (f.ReviewStamp == null || (f.Codec != null && f.Codec.Length > 256)) throw new InvalidDataException();
                w.Write(fileIds[f]); w.Write(f.Duration); w.Write(f.Width); w.Write(f.Height);
                w.Write(f.BitRate); w.Write(f.VideoBitRate); w.Write(f.FrameRate); w.Write(f.RepeatCount);
                w.Write((byte)f.LoopIssue);
                WriteNullable(w, f.Codec); WriteNullable(w, f.Digest);
                if (w.BaseStream.Position > MaxBytes) throw new InvalidDataException();
            }
            w.Write(groups.Count);
            foreach (var g in groups)
            {
                cancel.ThrowIfCancellationRequested();
                w.Write(Array.IndexOf(Kinds, g.Kind)); w.Write(g.OverlapSeconds); w.Write(g.PreviewOffset);
                w.Write(g.Files.Count); w.Write(g.MatchStarts != null);
                foreach (var f in g.Files)
                {
                    w.Write(fileIds[f]);
                    if (g.MatchStarts == null) continue;
                    double start;
                    bool hasStart = g.MatchStarts.TryGetValue(f.Path, out start);
                    w.Write(hasStart);
                    if (hasStart) w.Write(start);
                }
                WriteGroupList(w, g.PreviousPartialGroups, ids);
                if (g.Kind != "Exact")
                {
                    var body = g.MatchedBody;
                    byte flags = (byte)((g.RequiresFootageReview ? 1 : 0) | (!String.IsNullOrEmpty(g.TransitionNotes) ? 2 : 0) |
                        (g.TransitionPairs != null ? 4 : 0) | (g.ProtectTransitionSource ? 8 : 0) |
                        (g.CompanionRange != null ? 16 : 0) | (body != null ? 32 : 0));
                    w.Write(flags);
                    if ((flags & 2) != 0) w.Write(g.TransitionNotes);
                    if (g.HasReviewDetails)
                    {
                        if (g.TransitionClips == null || g.TransitionClips.Count == 0) throw new InvalidDataException();
                        w.Write(g.TransitionClips.Count);
                        foreach (var clip in g.TransitionClips) w.Write(fileIds[clip]);
                    }
                    if (g.TransitionPairs != null) WriteGroupList(w, g.TransitionPairs, ids);
                    if (g.CompanionRange != null) w.Write(ids[g.CompanionRange]);
                    if (body != null) { w.Write(body.Start); w.Write(body.Seconds); }
                }
            }
            WriteGroupList(w, result.Groups, ids);
            WriteGroupList(w, result.ReviewSources, ids);
            w.Write(result.MissingSamples.Count);
            foreach (var file in result.MissingSamples) w.Write(fileIds[file]);
            // No stale FFmpeg text. The caller must reproduce these no-signature
            // outcomes with the current decoder before using the staged groups.
            w.Write(result.RetrySamples.Count);
            foreach (var sample in result.RetrySamples)
            {
                w.Write(fileIds[sample.Key]);
                w.Write((byte)sample.Value);
            }
            foreach (var source in members)
            {
                if (source.CoveredFiles == null) continue;
                foreach (var clip in source.CoveredFiles)
                {
                    if (!members.Contains(clip)) continue;
                    if (++references > MaxReferences) throw new InvalidDataException();
                    w.Write(fileIds[source]); w.Write(fileIds[clip]);
                }
            }
            w.Write(-1);
            foreach (var file in members)
            {
                if (file.ReviewLinks == null) continue;
                foreach (var link in file.ReviewLinks)
                {
                    if (!members.Contains(link.Other) || (link.Witness != null && !members.Contains(link.Witness))) continue;
                    if (++references > MaxReferences) throw new InvalidDataException();
                    w.Write(fileIds[file]); w.Write(fileIds[link.Other]);
                    w.Write(link.Witness == null ? -1 : fileIds[link.Witness]);
                    w.Write(link.Clip); w.Write(link.First); w.Write(link.Second); w.Write(link.Seconds);
                }
            }
            w.Write(-1);
        }

        private static void WriteNullable(BinaryWriter w, string value)
        {
            w.Write(value != null);
            if (value != null) w.Write(value);
        }

        private static void WriteGroupList(BinaryWriter w, List<MatchGroup> list, Dictionary<MatchGroup, int> ids)
        {
            w.Write(list == null ? -1 : list.Count);
            if (list != null) foreach (var g in list) w.Write(ids[g]);
        }

        private static int Bounded(int value, int minimum, int maximum)
        {
            if (value < minimum || value > maximum) throw new InvalidDataException();
            return value;
        }

        private static double Number(double value)
        {
            if (value < 0 || Double.IsNaN(value) || Double.IsInfinity(value)) throw new InvalidDataException();
            return value;
        }

        private static ScanResult ReadResult(BinaryReader r, IList<VideoItem> files, CancellationToken cancel)
        {
            int n = Bounded(r.ReadInt32(), 0, files.Count);
            var members = new VideoItem[files.Count];
            for (int i = 0; i < n; i++)
            {
                cancel.ThrowIfCancellationRequested();
                int index = Bounded(r.ReadInt32(), 0, files.Count - 1);
                var f = files[index];
                if (members[index] != null || f.ReviewStamp == null) throw new InvalidDataException();
                var member = new VideoItem { Path = f.Path, Size = f.Size, ModifiedUtcTicks = f.ModifiedUtcTicks,
                    ReviewStamp = f.ReviewStamp, MediaVersion = f.MediaVersion, ToolVersion = f.ToolVersion,
                    Duration = Number(r.ReadDouble()), Width = Bounded(r.ReadInt32(), 0, Int32.MaxValue),
                    Height = Bounded(r.ReadInt32(), 0, Int32.MaxValue), BitRate = r.ReadInt64(),
                    VideoBitRate = r.ReadInt64(), FrameRate = Number(r.ReadDouble()),
                    RepeatCount = Bounded(r.ReadInt32(), 1, PartialMatcher.MaxRepeatCount),
                    LoopIssue = (LoopIssue)Bounded(r.ReadByte(), 0, (int)LoopIssue.Incomplete),
                    Codec = r.ReadBoolean() ? r.ReadString() : null, Digest = r.ReadBoolean() ? r.ReadString() : null };
                if ((member.Codec != null && member.Codec.Length > 256) || (member.Digest != null &&
                    (member.Digest.Length != 64 || !member.Digest.All(Uri.IsHexDigit)))) throw new InvalidDataException();
                members[index] = member;
            }
            n = Bounded(r.ReadInt32(), 0, MaxGroups);
            var groups = new MatchGroup[n];
            for (int i = 0; i < n; i++) groups[i] = new MatchGroup();
            int remaining = MaxReferences;
            foreach (var g in groups)
            {
                cancel.ThrowIfCancellationRequested();
                g.Kind = Kinds[Bounded(r.ReadInt32(), 0, Kinds.Length - 1)];
                g.OverlapSeconds = Number(r.ReadDouble()); g.PreviewOffset = Number(r.ReadDouble());
                int count = Bounded(r.ReadInt32(), 2, Math.Min(members.Length, remaining));
                remaining -= count;
                g.Files = new List<VideoItem>(count);
                if (r.ReadBoolean()) g.MatchStarts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                var seen = new HashSet<int>();
                for (int j = 0; j < count; j++)
                {
                    int id = Bounded(r.ReadInt32(), 0, members.Length - 1);
                    var member = members[id];
                    if (member == null || !seen.Add(id)) throw new InvalidDataException();
                    g.Files.Add(member);
                    if (g.MatchStarts != null && r.ReadBoolean()) g.MatchStarts.Add(member.Path, Number(r.ReadDouble()));
                }
                g.PreviousPartialGroups = ReadGroupList(r, groups, ref remaining);
                if (g.Kind != "Exact")
                {
                    int flags = Bounded(r.ReadByte(), 0, 63);
                    g.RequiresFootageReview = (flags & 1) != 0;
                    g.ProtectTransitionSource = (flags & 8) != 0;
                    if ((flags & 2) != 0) g.TransitionNotes = r.ReadString();
                    if ((flags & 11) != 0)
                    {
                        int clocks = Bounded(r.ReadInt32(), 1, count);
                        g.TransitionClips = new HashSet<VideoItem>();
                        for (int j = 0; j < clocks; j++)
                        {
                            int id = r.ReadInt32();
                            if (!seen.Contains(id) || !g.TransitionClips.Add(members[id])) throw new InvalidDataException();
                        }
                    }
                    if ((flags & 4) != 0) g.TransitionPairs = ReadGroupList(r, groups, ref remaining);
                    if ((flags & 16) != 0)
                    {
                        if (g.Kind != "Variant" || count != 2 || --remaining < 0) throw new InvalidDataException();
                        g.CompanionRange = groups[Bounded(r.ReadInt32(), 0, groups.Length - 1)];
                    }
                    if ((flags & 32) != 0)
                    {
                        g.MainContent = new BodyMatch(Number(r.ReadDouble()), Number(r.ReadDouble()));
                        if (g.MatchedBody == null) throw new InvalidDataException();
                    }
                }
            }
            var result = new ScanResult { FilesSeen = files.Count, Groups = ReadGroupList(r, groups, ref remaining),
                ReviewSources = ReadGroupList(r, groups, ref remaining) };
            if (result.Groups == null) throw new InvalidDataException();
            int missing = Bounded(r.ReadInt32(), 0, files.Count);
            for (int i = 0; i < missing; i++)
            {
                var file = files[Bounded(r.ReadInt32(), 0, files.Count - 1)];
                if (!result.MissingSamples.Add(file)) throw new InvalidDataException();
                result.Warnings.Add(file.Path + ": " + Scanner.MissingFrameMessage);
            }
            int retries = Bounded(r.ReadInt32(), 0, files.Count - missing);
            for (int i = 0; i < retries; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var file = files[Bounded(r.ReadInt32(), 0, files.Count - 1)];
                var failure = (SampleFailure)Bounded(r.ReadByte(), (int)SampleFailure.IncompleteFrame, (int)SampleFailure.Vp9Packet);
                if (result.MissingSamples.Contains(file) || result.RetrySamples.ContainsKey(file))
                    throw new InvalidDataException();
                result.RetrySamples.Add(file, failure);
            }
            result.Warnings.Sort(StringComparer.OrdinalIgnoreCase);
            for (int source; (source = r.ReadInt32()) != -1; )
            {
                cancel.ThrowIfCancellationRequested();
                int clip = Bounded(r.ReadInt32(), 0, members.Length - 1);
                if (--remaining < 0 || source < 0 || source >= members.Length || source == clip ||
                    members[source] == null || members[clip] == null) throw new InvalidDataException();
                members[source].RecordCoverage(members[clip]);
            }
            for (int a; (a = r.ReadInt32()) != -1; )
            {
                cancel.ThrowIfCancellationRequested();
                int b = Bounded(r.ReadInt32(), 0, members.Length - 1);
                int w = Bounded(r.ReadInt32(), -1, members.Length - 1);
                if (--remaining < 0 || a < 0 || a >= members.Length || a == b || w == a || w == b ||
                    members[a] == null || members[b] == null || (w >= 0 && members[w] == null)) throw new InvalidDataException();
                bool clip = r.ReadBoolean();
                double x = Number(r.ReadDouble()), y = Number(r.ReadDouble()), seconds = Number(r.ReadDouble());
                if (seconds <= 0 || (clip && w >= 0) || x + seconds > members[a].Duration + .25 ||
                    y + seconds > members[b].Duration + .25) throw new InvalidDataException();
                ReviewScenes.Record(members[a], members[b], w < 0 ? null : members[w], clip, x, y, seconds);
            }
            return result;
        }

        private static List<MatchGroup> ReadGroupList(BinaryReader r, MatchGroup[] groups, ref int remaining)
        {
            int count = Bounded(r.ReadInt32(), -1, Math.Min(groups.Length, remaining));
            if (count == -1) return null;
            remaining -= count;
            var list = new List<MatchGroup>(count);
            for (int i = 0; i < count; i++) list.Add(groups[Bounded(r.ReadInt32(), 0, groups.Length - 1)]);
            return list;
        }
    }
}
