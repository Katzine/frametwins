using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

namespace FrameTwins
{
    public sealed class GroupDeleteResult
    {
        public readonly List<string> DeletedPaths = new List<string>();
        public readonly List<string> Failures = new List<string>();
    }

    public static class Review
    {
        private static readonly CultureInfo Numbers = CultureInfo.InvariantCulture;

        public static BitmapSource Thumbnail(VideoItem file, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string ffmpeg = MediaTools.Find("ffmpeg");
            if (string.IsNullOrEmpty(ffmpeg) || file == null || !File.Exists(file.Path)) return null;
            double seek = file.Duration > 0 ? file.Duration * 0.35 : 1;
            BitmapSource image = Extract(ffmpeg, file.Path, seek, token);
            return image ?? Extract(ffmpeg, file.Path, 0, token);
        }

        public static BitmapSource ThumbnailAt(VideoItem file, double seconds, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string ffmpeg = MediaTools.Find("ffmpeg");
            if (string.IsNullOrEmpty(ffmpeg) || file == null || !File.Exists(file.Path)) return null;
            return Extract(ffmpeg, file.Path, seconds, token);
        }

        private static BitmapSource Extract(string ffmpeg, string path, double seconds, CancellationToken token)
        {
            // Quotes cannot occur in Windows filenames. Pass an absolute path to the decoder.
            string input = Path.GetFullPath(path);
            string arguments = "-hide_banner -nostdin -loglevel error -protocol_whitelist file,pipe -ss "
                + seconds.ToString("0.###", Numbers) + " -threads 1 -i \"" + input + "\" -map 0:V:0 -an -sn -dn "
                + "-vf scale=640:360:force_original_aspect_ratio=decrease -frames:v 1 -threads 1 "
                + "-c:v mjpeg -q:v 4 -f image2pipe pipe:1";
            var start = new ProcessStartInfo(ffmpeg, arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var process = new Process { StartInfo = start })
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    process.Start();
                    using (timeout.Token.Register(delegate { Kill(process); }))
                    using (var data = new MemoryStream())
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(15));
                        process.BeginErrorReadLine();
                        process.StandardOutput.BaseStream.CopyTo(data);
                        process.WaitForExit();
                        token.ThrowIfCancellationRequested();
                        if (process.ExitCode != 0 || data.Length == 0) return null;
                        data.Position = 0;
                        var image = new JpegBitmapDecoder(data, BitmapCreateOptions.PreservePixelFormat,
                            BitmapCacheOption.OnLoad).Frames[0];
                        image.Freeze();
                        return image;
                    }
                }
                catch (IOException) { token.ThrowIfCancellationRequested(); return null; }
                catch (Win32Exception) { token.ThrowIfCancellationRequested(); return null; }
                catch (NotSupportedException) { return null; }
                catch (FormatException) { return null; }
                finally { Kill(process); }
            }
        }

        private static void Kill(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        public static void ExportCsv(string path, IList<MatchGroup> groups)
        {
            string destination = Path.GetFullPath(path);
            if (!string.Equals(Path.GetExtension(destination), ".csv", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a CSV filename for the report.");
            string temp = Path.Combine(Path.GetDirectoryName(destination), Path.GetRandomFileName());
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                try
                {
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(true), 8192, true))
                    {
                        bool exportSources = groups.Any(group => group.Kind == "Excerpts" || ReviewScenes.IsJoined(group));
                        bool exportNotes = groups.Any(group => ReviewScenes.IsJoined(group) ?
                            ReviewScenes.Ranges(group).Any(ExcerptGroups.HasReviewNotes) : ExcerptGroups.HasReviewNotes(group));
                        writer.WriteLine("Group,Match,File path,Bytes,Duration (seconds),Width,Height,Modified (UTC),SHA-256,Video codec,FPS,Video bitrate (bps),Total bitrate (bps),Shared start (seconds),Shared duration (seconds)"
                            + (exportSources ? ",Matched source path,Shared start in source (seconds)" : "")
                            + (exportNotes ? ",Clip differences (clip time)" : ""));
                        for (int i = 0; i < groups.Count; i++)
                        {
                            MatchGroup group = groups[i];
                            // A joined group has a separate clock for each directly matched pair.
                            if (ReviewScenes.IsJoined(group))
                            {
                                foreach (var range in ReviewScenes.Ranges(group))
                                    foreach (var member in range.Files)
                                        WriteCsvRow(writer, i + 1, range.Kind, member, range,
                                            range.Files.First(f => f != member), exportSources, exportNotes);
                                continue;
                            }
                            VideoItem source = ExcerptGroups.Source(group);
                            foreach (VideoItem file in group.Files)
                            {
                                if (source == null && group.MatchStarts != null && group.Files.Count == 2)
                                {
                                    foreach (var range in ExcerptGroups.DisplayRanges(group, group.Files[0], group.Files[1]))
                                        WriteCsvRow(writer, i + 1, range.Kind, file, range, null, exportSources, exportNotes);
                                }
                                else if (source == null || file == source)
                                    WriteCsvRow(writer, i + 1, group.Kind, file, group, null, exportSources, exportNotes);
                                else foreach (MatchGroup evidence in ExcerptGroups.Ranges(group, source, file))
                                    WriteCsvRow(writer, i + 1, group.Kind, file, evidence, source, exportSources, exportNotes);
                            }
                        }
                    }
                    stream.Flush(true);
                }
                catch
                {
                    stream.Close();
                    File.Delete(temp);
                    throw;
                }
            }
            try
            {
                if (File.Exists(destination)) File.Replace(temp, destination, null);
                else File.Move(temp, destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private static void WriteCsvRow(TextWriter writer, int number, string kind, VideoItem file,
            MatchGroup evidence, VideoItem source, bool exportSources, bool exportNotes)
        {
            double offset = 0;
            bool overlap = evidence.MatchStarts != null && evidence.MatchStarts.TryGetValue(file.Path, out offset);
            var cells = new List<string> { number.ToString(Numbers), kind, file.Path,
                file.Size.ToString(Numbers), file.Duration > 0 ? file.Duration.ToString("0.###", Numbers) : "",
                file.Width > 0 ? file.Width.ToString(Numbers) : "", file.Height > 0 ? file.Height.ToString(Numbers) : "",
                new DateTime(file.ModifiedUtcTicks, DateTimeKind.Utc).ToString("o", Numbers), file.Digest,
                file.Codec, file.FrameRate > 0 ? file.FrameRate.ToString("0.###", Numbers) : "",
                file.VideoBitRate > 0 ? file.VideoBitRate.ToString(Numbers) : "", file.BitRate > 0 ? file.BitRate.ToString(Numbers) : "",
                overlap ? offset.ToString("0.###", Numbers) : "", overlap ? evidence.OverlapSeconds.ToString("0.###", Numbers) : "" };
            if (exportSources)
            {
                cells.Add(source == null ? "" : source.Path);
                cells.Add(source == null ? "" : evidence.MatchStarts[source.Path].ToString("0.###", Numbers));
            }
            if (exportNotes) cells.Add(ExcerptGroups.ReviewNotes(evidence, file, source));
            writer.WriteLine(string.Join(",", cells.Select(QuoteCsv)));
        }

        private static string QuoteCsv(string value)
        {
            return "\"" + (value ?? "").Replace("\"", "\"\"") + "\"";
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass,
            ref byte deleteFile, uint bufferSize);

        public static void DeletePermanently(MatchGroup group, VideoItem file)
        {
            Delete(group, file, false);
        }

        public static void Delete(MatchGroup group, VideoItem file, bool recycle)
        {
            ValidateSelection(group, file);
            if (recycle) RecycleBin.Check(file.Path);
            using (var survivor = OpenSurvivor(group, file))
                DeleteChecked(file, recycle);
        }

        public static GroupDeleteResult DeleteOtherCopies(MatchGroup group, VideoItem keeper, IEnumerable<VideoItem> targets, bool recycle = false)
        {
            ValidateSelection(group, keeper);
            if (targets == null) throw new ArgumentNullException("targets");
            if (group.Kind != "Exact" && keeper.ExternalMediaDependencies)
                throw new IOException("Choose a self-contained video under To keep before deleting the other copies.");

            // Materialize and validate the whole plan before the first irreversible operation.
            var members = new HashSet<VideoItem>(group.Files);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(keeper.Path) };
            var plan = new List<VideoItem>();
            foreach (VideoItem target in targets)
            {
                if (target == null || !members.Contains(target) || !paths.Add(Path.GetFullPath(target.Path)))
                    throw new InvalidOperationException("Choose distinct files from this group and preserve the file shown under To keep.");
                // Picture coverage is advisory. File identity, membership and the keeper lock still apply.
                if (group.Kind == "Exact" && !String.Equals(target.Digest, keeper.Digest, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("A file in this group has a different recorded hash. Run a new scan.");
                plan.Add(target);
            }

            var result = new GroupDeleteResult();
            if (recycle && !CanRecyclePlan(plan, result)) return result;
            using (var retained = OpenChecked(keeper, FileShare.Read))
            {
                foreach (VideoItem target in plan)
                {
                    try
                    {
                        DeleteChecked(target, recycle);
                        result.DeletedPaths.Add(target.Path);
                    }
                    catch (Exception ex)
                    {
                        if (!IsFileActionError(ex)) throw;
                        result.Failures.Add(target.Path + Environment.NewLine + ex.Message);
                    }
                }
            }
            return result;
        }

        // Avoid hashing large videos on drives that cannot recycle them. Recheck each
        // file at the time of removal in case the available capacity has changed.
        private static bool CanRecyclePlan(List<VideoItem> plan, GroupDeleteResult result)
        {
            var plannedBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in plan)
            {
                try { RecycleBin.Check(target.Path, plannedBytes); }
                catch (Exception ex)
                {
                    if (!IsFileActionError(ex)) throw;
                    result.Failures.Add(target.Path + Environment.NewLine + ex.Message);
                }
            }
            return result.Failures.Count == 0;
        }

        public static GroupDeleteResult DeleteEntireGroup(MatchGroup group, IEnumerable<VideoItem> confirmedFiles, bool recycle = false)
        {
            if (confirmedFiles == null) throw new ArgumentNullException("confirmedFiles");
            var plan = new List<VideoItem>(confirmedFiles);
            if (group == null || group.Files == null || plan.Count < 2 || plan.Count != group.Files.Count)
                throw new InvalidOperationException("The group changed. Review the current files before deleting them.");

            var remaining = new HashSet<VideoItem>(group.Files);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (VideoItem target in plan)
            {
                if (target == null || !remaining.Remove(target) || !paths.Add(Path.GetFullPath(target.Path)))
                    throw new InvalidOperationException("The confirmed files no longer match the selected group.");
                if (group.Kind == "Exact" && (String.IsNullOrEmpty(target.Digest) ||
                    !String.Equals(target.Digest, plan[0].Digest, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("The group does not have a common verified content hash. Run a new scan.");
            }

            var result = new GroupDeleteResult();
            if (recycle && !CanRecyclePlan(plan, result)) return result;
            var handles = new List<FileStream>(plan.Count);
            try
            {
                // Hold each verified file against writes and renames until every target is ready.
                foreach (VideoItem target in plan)
                {
                    try
                    {
                        handles.Add(OpenChecked(target, FileShare.Read, FileSystemRights.Read | FileSystemRights.Delete));
                        if ((File.GetAttributes(target.Path) & FileAttributes.ReadOnly) != 0)
                            throw new UnauthorizedAccessException("The file is read-only.");
                    }
                    catch (Exception ex)
                    {
                        if (!IsFileActionError(ex)) throw;
                        result.Failures.Add(target.Path + Environment.NewLine + ex.Message);
                    }
                }
                if (result.Failures.Count != 0) return result;

                for (int i = 0; i < handles.Count; i++)
                {
                    try
                    {
                        if (recycle) RecycleChecked(plan[i], handles[i]);
                        else MarkForDeletion(handles[i]);
                        result.DeletedPaths.Add(plan[i].Path);
                    }
                    catch (Exception ex)
                    {
                        if (!IsFileActionError(ex)) throw;
                        result.Failures.Add(plan[i].Path + Environment.NewLine + ex.Message);
                    }
                }
            }
            finally
            {
                foreach (FileStream handle in handles) handle.Dispose();
            }
            return result;
        }

        private static bool IsFileActionError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                ex is CryptographicException || ex is NotSupportedException || ex is ArgumentException;
        }

        private static void DeleteChecked(VideoItem file, bool recycle)
        {
            using (var selected = OpenChecked(file, FileShare.Read, FileSystemRights.Read | FileSystemRights.Delete))
            {
                if (recycle) RecycleChecked(file, selected);
                else MarkForDeletion(selected);
            }
        }

        private static void RecycleChecked(VideoItem file, FileStream selected)
        {
            // The Shell needs delete sharing for the final rename. Hold the original
            // lock through PreDeleteItem and keep writes blocked for the whole operation.
            using (var guard = File.Open(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (!SameFile(selected.SafeFileHandle, guard.SafeFileHandle)) throw Changed(file);
                RecycleBin.Move(file.Path, delegate
                {
                    if (!MatchesSnapshot(file, guard)) throw Changed(file);
                    using (var current = File.Open(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                        if (!SameFile(guard.SafeFileHandle, current.SafeFileHandle)) throw Changed(file);
                    selected.Dispose();
                });
            }
        }

        private static void MarkForDeletion(FileStream selected)
        {
            const int fileDispositionInfo = 4;
            byte deleteFile = 1;
            if (!SetFileInformationByHandle(selected.SafeFileHandle, fileDispositionInfo, ref deleteFile, sizeof(byte)))
                throw new IOException("Windows could not delete the selected video. " +
                    new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileEx(string source, string destination, uint flags);

        public static void MoveToFolder(MatchGroup group, VideoItem file, string destinationDirectory)
        {
            if (string.IsNullOrWhiteSpace(destinationDirectory) || !Directory.Exists(destinationDirectory))
                throw new DirectoryNotFoundException("Choose an existing destination folder.");
            ValidateSelection(group, file);
            using (var selected = OpenChecked(file, FileShare.Read | FileShare.Delete))
            using (var survivor = OpenSurvivor(group, file))
            using (var current = File.Open(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (!MatchesSnapshot(file, current) || !SameFile(selected.SafeFileHandle, current.SafeFileHandle))
                    throw Changed(file);
                string source = file.Path;
                string destination = Path.Combine(Path.GetFullPath(destinationDirectory), Path.GetFileName(source));
                if (string.Equals(Path.GetFullPath(source), destination, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Choose a folder other than the file's current folder.");
                // No REPLACE_EXISTING or COPY_ALLOWED: this is one non-overwriting, same-volume rename.
                if (MoveFileEx(source, destination, 0)) return;
                int error = Marshal.GetLastWin32Error();
                if (error == 17) throw new IOException("Choose a destination on the same volume as the selected file.");
                if (error == 80 || error == 183)
                    throw new IOException("A file with this name already exists in the destination folder.");
                throw new IOException("Windows could not move the file. " + new Win32Exception(error).Message);
            }
        }

        private static void ValidateSelection(MatchGroup group, VideoItem file)
        {
            if (group == null || group.Files == null || file == null || !group.Files.Contains(file))
                throw new InvalidOperationException("Select a file from the current group.");
            if (group.Kind == "Exact" && string.IsNullOrEmpty(file.Digest))
                throw new IOException("The selected file has no verified content hash. Run a new scan.");
        }

        private static bool SameFile(SafeFileHandle original, SafeFileHandle current)
        {
            uint links;
            var a = FileStamp.ReadKey(original, out links);
            var b = FileStamp.ReadKey(current, out links);
            if (a == null || b == null)
                throw new IOException("Windows could not verify the identity of the selected file.");
            return a == b;
        }

        private static FileStream OpenSurvivor(MatchGroup group, VideoItem selected)
        {
            foreach (VideoItem other in group.Files)
            {
                if (group.Kind != "Exact" && other.ExternalMediaDependencies) continue;
                if (string.Equals(Path.GetFullPath(selected.Path), Path.GetFullPath(other.Path),
                    StringComparison.OrdinalIgnoreCase)) continue;
                if (group.Kind == "Excerpts" && ExcerptGroups.Evidence(group, selected, other) == null) continue;
                if (ReviewScenes.IsJoined(group) &&
                    !ReviewScenes.Ranges(group).Any(m => m.Files.Contains(selected) && m.Files.Contains(other))) continue;
                if (group.Kind == "Exact" && !string.Equals(selected.Digest, other.Digest, StringComparison.OrdinalIgnoreCase)) continue;
                try { return OpenChecked(other, FileShare.Read); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw new IOException("Another unchanged file from this group must be available before removing this one.");
        }

        private static FileStream OpenChecked(VideoItem item, FileShare sharing, FileSystemRights rights = FileSystemRights.Read)
        {
            var stream = new FileStream(item.Path, FileMode.Open, rights, sharing, 256 * 1024,
                FileOptions.SequentialScan);
            try
            {
                if (!MatchesSnapshot(item, stream)) throw Changed(item);
                if (item.NeedsContentProof && item.ReviewDigest == null) throw Changed(item);
                if (!string.IsNullOrEmpty(item.Digest) || item.ReviewDigest != null)
                {
                    using (var sha = SHA256.Create())
                    {
                        string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                        if ((!String.IsNullOrEmpty(item.Digest) && !string.Equals(actual, item.Digest, StringComparison.OrdinalIgnoreCase)) ||
                            (item.ReviewDigest != null && actual != item.ReviewDigest)) throw Changed(item);
                    }
                }
                if (!MatchesSnapshot(item, stream)) throw Changed(item);
                return stream;
            }
            catch { stream.Dispose(); throw; }
        }

        private static bool MatchesSnapshot(VideoItem item, FileStream stream)
        {
            var info = new FileInfo(item.Path);
            return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0
                && stream.Length == item.Size && info.Length == item.Size && info.LastWriteTimeUtc.Ticks == item.ModifiedUtcTicks
                && (item.ReviewStamp == null || item.ReviewStamp.Matches(stream.SafeFileHandle))
                && (item.MediaVersion == null || item.MediaVersion == MediaVersions.Current(item, stream));
        }

        private static IOException Changed(VideoItem item)
        {
            return new IOException("The file changed after the scan. Scan again before removing it.\n" + item.Path);
        }
    }
}
