using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Duplicate
{
    internal static partial class PartialMatcher
    {
        private sealed partial class ClipTimingChecks
        {
            // A cache entry describes one direct native-picture check. It cannot
            // nominate a pair, carry a group membership, or authorize a file action.
            private const int MaxRecordBytes = 16384, MaxRecords = 16384;
            private static int published;

            private static string EvidencePath(VideoItem source, VideoItem clip, int offset, bool literal, bool grade = false)
            {
                if (source.ExternalMediaDependencies || clip.ExternalMediaDependencies) return null;
                string a = MediaVersions.FeatureKey(source), b = MediaVersions.FeatureKey(clip);
                if (a == null || b == null) return null;
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (String.IsNullOrEmpty(local)) return null;
                string key = String.Format(CultureInfo.InvariantCulture,
                    "native-review-1.31|{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}",
                    a, b, offset, literal, BitConverter.DoubleToInt64Bits(source.Duration),
                    BitConverter.DoubleToInt64Bits(clip.Duration), BitConverter.DoubleToInt64Bits(source.FrameRate),
                    BitConverter.DoubleToInt64Bits(clip.FrameRate));
                if (grade) key = "whole-grade-1.32|" + key;
                return Path.Combine(local, "Duplicate Video Finder", "ClipChecks-v1", MediaVersions.Hash(key) + ".check");
            }

            private static bool CacheFailure(Exception ex)
            {
                return Recoverable(ex) || ex is InvalidDataException || ex is CryptographicException ||
                    ex is ArgumentException || ex is FormatException;
            }

            private static TransitionResult Recall(string path, VideoItem source, VideoItem clip, CancellationToken cancel)
            {
                if (path == null || !File.Exists(path)) return null;
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    byte[] bytes;
                    using (var input = new BinaryReader(File.OpenRead(path)))
                    {
                        if (input.BaseStream.Length > MaxRecordBytes) return null;
                        bytes = input.ReadBytes((int)input.BaseStream.Length);
                    }
                    var bound = Encoding.ASCII.GetBytes(Path.GetFileName(path));
                    byte[] data = ProtectedData.Unprotect(bytes, bound, DataProtectionScope.CurrentUser);
                    using (var r = new BinaryReader(new MemoryStream(data, false)))
                    {
                        var result = new TransitionResult { Start = r.ReadDouble(), Length = r.ReadDouble(),
                            Covered = r.ReadBoolean(), LiteralConflict = r.ReadBoolean(), Recognized = r.ReadInt32(),
                            Notes = r.ReadBoolean() ? r.ReadString() : null };
                        if (r.BaseStream.Position != r.BaseStream.Length ||
                            !(result.Start >= 0 && result.Start <= source.Duration && result.Length >= 0 &&
                              result.Length <= clip.Duration && result.Start + result.Length <= source.Duration + .000001) ||
                            (result.Covered && (result.Length <= 0 ||
                                clip.Duration - result.Length > ExcerptGroups.EdgeTolerance(clip) + .000001))) return null;
                        // Recheck both identities just as the live decoders would.
                        using (Hold(source, cancel))
                        using (Hold(clip, cancel)) return result;
                    }
                }
                catch (Exception ex) { if (!CacheFailure(ex)) throw; return null; }
            }

            private static void Remember(string path, TransitionResult result, CancellationToken cancel)
            {
                if (path == null || result == null) return;
                string temp = null;
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    var dir = Directory.CreateDirectory(Path.GetDirectoryName(path));
                    byte[] bytes;
                    using (var data = new MemoryStream())
                    using (var writer = new BinaryWriter(data))
                    {
                        writer.Write(result.Start); writer.Write(result.Length); writer.Write(result.Covered);
                        writer.Write(result.LiteralConflict); writer.Write(result.Recognized);
                        writer.Write(result.Notes != null);
                        if (result.Notes != null) writer.Write(result.Notes);
                        writer.Flush();
                        bytes = ProtectedData.Protect(data.ToArray(), Encoding.ASCII.GetBytes(Path.GetFileName(path)),
                            DataProtectionScope.CurrentUser);
                    }
                    if (bytes.Length > MaxRecordBytes) return;
                    temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        output.Write(bytes, 0, bytes.Length);
                    cancel.ThrowIfCancellationRequested();
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                    temp = null;
                    if (Interlocked.Increment(ref published) % 512 == 1)
                    {
                        var entries = dir.GetFiles("*.check").Where(f => f.Name.Length == 70 &&
                            f.Name.Take(64).All(Uri.IsHexDigit)).ToList();
                        foreach (var old in entries.OrderBy(f => f.LastWriteTimeUtc).Take(entries.Count - MaxRecords))
                            old.Delete();
                    }
                }
                catch (Exception ex) { if (!CacheFailure(ex)) throw; }
                finally
                {
                    if (temp != null) try { File.Delete(temp); } catch (Exception ex) { if (!CacheFailure(ex)) throw; }
                }
            }
        }
    }
}
