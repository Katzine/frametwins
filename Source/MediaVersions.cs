using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace FrameTwins
{
    internal static class MediaVersions
    {
        private const uint ReadFileUsn = 0x900EB;
        private const uint QueryUsnJournal = 0x900F4;
        [ThreadStatic] private static byte[] journalData;
        [ThreadStatic] private static byte[] usnData;
        [ThreadStatic] private static string verifiedNtfsVolume;
        private static readonly ConditionalWeakTable<VideoItem, FallbackReaders> readers =
            new ConditionalWeakTable<VideoItem, FallbackReaders>();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize,
            [Out] byte[] output, int outputSize, out int used, IntPtr overlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path,
            uint capacity, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, IntPtr name, int nameLength,
            out uint serial, out uint component, out uint flags, StringBuilder system, int systemLength);

        internal static bool Capture(IList<VideoItem> files, CancellationToken cancel, Action<int> completed = null)
        {
            bool complete = true;
            int count = 0;
            foreach (var item in files)
            {
                cancel.ThrowIfCancellationRequested();
                FileStamp stamp;
                item.MediaVersion = ReadPath(item, out stamp);
                item.NeedsContentProof = item.MediaVersion == null;
                item.ReviewDigest = null;
                if (item.MediaVersion == null) complete = false;
                item.ReviewStamp = stamp;
                if (completed != null) completed(++count);
            }
            cancel.ThrowIfCancellationRequested();
            return complete;
        }

        internal static string Current(VideoItem item)
        {
            FileStamp ignored;
            return ReadPath(item, out ignored);
        }

        private static string ReadPath(VideoItem item, out FileStamp stamp)
        {
            stamp = null;
            try
            {
                using (var input = File.Open(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    return Version(input.SafeFileHandle, item, out stamp);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Security.SecurityException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        internal static string Current(VideoItem item, FileStream input)
        {
            FileStamp ignored;
            return Version(input.SafeFileHandle, item, out ignored);
        }

        internal static bool FallbackCurrent(VideoItem item, CancellationToken cancel)
        {
            if (!item.NeedsContentProof) return true;
            if (item.ReviewDigest == null) return false;
            using (var input = File.Open(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                return item.ReviewDigest == FullDigest(input, cancel);
        }

        internal static FileStream HoldFallback(VideoItem item, CancellationToken cancel, bool establish = false)
        {
            if (!item.NeedsContentProof) return null;
            return readers.GetValue(item, key => new FallbackReaders()).Open(item, cancel, establish);
        }

        private sealed class FallbackReaders
        {
            private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
            private readonly List<SafeFileHandle> verified = new List<SafeFileHandle>();

            internal FileStream Open(VideoItem item, CancellationToken cancel, bool establish)
            {
                gate.Wait(cancel);
                try
                {
                    var input = File.Open(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    try
                    {
                        Verify(item, input, cancel, establish);
                        return input;
                    }
                    catch { input.Dispose(); throw; }
                }
                finally { gate.Release(); }
            }

            private void Verify(VideoItem item, FileStream input, CancellationToken cancel, bool establish)
            {
                if (input.Length != item.Size || File.GetLastWriteTimeUtc(item.Path).Ticks != item.ModifiedUtcTicks ||
                    (item.ReviewStamp != null && !item.ReviewStamp.Matches(input.SafeFileHandle)) ||
                    (!establish && item.ReviewDigest == null)) throw new IOException("File changed during scan.");

                // This reader already denies writes and renames. Another verified handle on
                // the same file still open at this point proves no intervening write was possible.
                verified.RemoveAll(handle => handle.IsClosed);
                if (verified.Count == 0 || item.ReviewStamp == null || item.ReviewDigest == null)
                {
                    string digest = FullDigest(input, cancel);
                    if (item.ReviewDigest != null && digest != item.ReviewDigest) throw new IOException("File changed during scan.");
                    if (item.ReviewDigest == null)
                    {
                        item.ReviewDigest = digest;
                        item.ReviewStamp = FileStamp.Capture(input.SafeFileHandle);
                    }
                }
                if (item.ReviewStamp != null) verified.Add(input.SafeFileHandle);
            }
        }

        internal static string FullDigest(FileStream input, CancellationToken cancel, byte[] buffer = null)
        {
            using (var sha = SHA256.Create())
            {
                if (buffer == null) buffer = new byte[256 * 1024];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    sha.TransformBlock(buffer, 0, read, buffer, 0);
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "");
            }
        }

        internal static string StreamVersion(FileStream input)
        {
            FileStamp ignored;
            return Version(input.SafeFileHandle, null, out ignored);
        }

        private static string Version(SafeFileHandle handle, VideoItem expected, out FileStamp stamp)
        {
            stamp = null;
            try
            {
                string identity = FileStamp.MediaIdentity(handle, expected, out stamp);
                if (identity == null) return null;
                // A GUID volume path excludes network redirections and identifies the mounted volume.
                // FILE_NAME_OPENED avoids walking parent directories to normalize the filename.
                const uint volumeGuidAndOpenedName = 1 | 8;
                var path = new StringBuilder(512);
                uint length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, volumeGuidAndOpenedName);
                if (length >= path.Capacity && length < 32768)
                {
                    path.EnsureCapacity((int)length + 1);
                    length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, volumeGuidAndOpenedName);
                }
                if (length < 49 || length >= path.Capacity) return null;
                string prefix = path.ToString(0, 49);
                if (!prefix.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ||
                    !prefix.EndsWith(@"}\", StringComparison.Ordinal)) return null;
                if (!String.Equals(verifiedNtfsVolume, prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var system = new StringBuilder(32);
                    uint serial, component, flags;
                    if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, out serial, out component, out flags,
                        system, system.Capacity) || !String.Equals(system.ToString(), "NTFS", StringComparison.OrdinalIgnoreCase))
                        return null;
                    verifiedNtfsVolume = prefix;
                }
                // Read both the journal generation and the file's V2 USN through the same open file.
                // Do not accept archive timestamps, file IDs, or the NTFS change time by themselves.
                byte[] journal = journalData ?? (journalData = new byte[128]);
                byte[] record = usnData ?? (usnData = new byte[2048]);
                int used;
                if (!DeviceIoControl(handle, QueryUsnJournal, IntPtr.Zero, 0, journal, journal.Length, out used, IntPtr.Zero) ||
                    used < 56) return null;
                long epoch = BitConverter.ToInt64(journal, 0);
                if (epoch == 0 || BitConverter.ToInt64(journal, 16) <= 0 ||
                    !DeviceIoControl(handle, ReadFileUsn, IntPtr.Zero, 0, record, record.Length, out used,
                    IntPtr.Zero) || used < 60 || BitConverter.ToUInt16(record, 4) != 2 || BitConverter.ToUInt16(record, 6) != 0 ||
                    BitConverter.ToUInt32(record, 0) < 60 || BitConverter.ToUInt32(record, 0) > used) return null;
                long sequence = BitConverter.ToInt64(record, 24);
                // A file that predates an active journal can have no change record yet.
                // Its first journaled modification replaces zero with a positive USN.
                if (sequence < 0 || !DeviceIoControl(handle, QueryUsnJournal, IntPtr.Zero, 0, journal,
                    journal.Length, out used, IntPtr.Zero) || used < 56 || BitConverter.ToInt64(journal, 0) != epoch ||
                    BitConverter.ToInt64(journal, 16) <= sequence)
                    return null;
                return String.Format(CultureInfo.InvariantCulture, "{0}{1}{2:X16}{3:X16}", prefix, identity, epoch, sequence);
            }
            catch (EntryPointNotFoundException) { return null; }
            catch (DllNotFoundException) { return null; }
        }

        internal static string FeatureKey(VideoItem item)
        {
            if (item.MediaVersion == null || item.ToolVersion == null) return null;
            return Hash("media-feature-1\n" + item.Path.ToUpperInvariant() + "\n" + item.MediaVersion + "\n" + item.ToolVersion);
        }

        internal static string Hash(string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "");
        }
    }
}
