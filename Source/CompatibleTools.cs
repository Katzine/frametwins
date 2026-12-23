#if REUSE_VERIFIED_152_FEATURES
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace FrameTwins
{
    internal sealed partial class ScanCheckpoint
    {
        // The 1.52 module ID names a reviewed feature format. If decoding, metadata
        // or sampling semantics change, rotate it before admitting the new build.
        private static readonly Guid FeatureContract = new Guid("e366acca-7e99-4478-bdc8-d85b252a6b5e");

        // Retain the first installation's key for byte-identical portable updates.
        // Only a new set of NTFS stamps needs a read of the tool binaries. Media
        // identity, timeline proofs and report validation remain independent.
        private static string CompatibleTools(string app, string probe, string decoder,
            Dictionary<string, string> versions, string installed, CancellationToken cancel)
        {
            string root = DataPaths.Folder;
            if (root == null) return installed;
            string folder = Path.Combine(root, "DecodeTools-v1");
            string stamp = Path.Combine(folder, "stamp-" + installed);
            string cached = ReadBinding(stamp);
            if (cached != null) return cached;

            var digests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var buffer = new byte[256 * 1024];
            foreach (var pair in versions)
            {
                cancel.ThrowIfCancellationRequested();
                if (pair.Value.Length == 0) { digests.Add(pair.Key, ""); continue; }
                using (var file = File.Open(pair.Key, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (MediaVersions.StreamVersion(file) != pair.Value) throw new InvalidDataException();
                    digests.Add(pair.Key, MediaVersions.FullDigest(file, cancel, buffer));
                }
            }
            string content = Hash(w =>
            {
                w.Write(FeatureContract.ToByteArray());
                w.Write(digests[Path.Combine(app, "FrameTwins.Metadata.exe")]);
                w.Write(digests[Path.Combine(app, "FrameTwins.Simd.dll")]);
                w.Write(MetadataReader.CanUseHelper(app, probe));
                // Preserve executable roles, filenames and the complete DLL set for
                // each program, even when probe and decoder live in different folders.
                foreach (string tool in new[] { probe, decoder })
                {
                    w.Write(tool != null);
                    if (tool == null) continue;
                    string path = Path.GetFullPath(tool);
                    w.Write(Path.GetFileName(path).ToUpperInvariant());
                    w.Write(digests[path]);
                    var dlls = digests.Keys.Where(p => String.Equals(Path.GetDirectoryName(p),
                        Path.GetDirectoryName(path), StringComparison.OrdinalIgnoreCase) &&
                        String.Equals(Path.GetExtension(p), ".dll", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
                    w.Write(dlls.Length);
                    foreach (string dll in dlls)
                    {
                        w.Write(Path.GetFileName(dll).ToUpperInvariant());
                        w.Write(digests[dll]);
                    }
                }
            });
            cancel.ThrowIfCancellationRequested();
            string binary = Path.Combine(folder, "binary-" + content);
            string key = ReadBinding(binary) ?? SaveBinding(binary, installed);
            if (key == null) return installed;
            SaveBinding(stamp, key);
            return key;
        }

        private static byte[] BindingEntropy(string path)
        {
            return Encoding.UTF8.GetBytes("FrameTwins/DecodeTools/1/" + Path.GetFileName(path));
        }

        private static string ReadBinding(string path)
        {
            try
            {
                using (var f = File.OpenRead(path))
                using (var reader = new BinaryReader(f))
                {
                    if (f.Length < 64 || f.Length > 4096) return null;
                    byte[] plain = ProtectedData.Unprotect(reader.ReadBytes((int)f.Length),
                        BindingEntropy(path), DataProtectionScope.CurrentUser);
                    string key = Encoding.ASCII.GetString(plain);
                    return key.Length == 64 && key.All(c => (c >= '0' && c <= '9') ||
                        (c >= 'A' && c <= 'F')) ? key : null;
                }
            }
            catch (Exception ex) { if (!CacheError(ex)) throw; return null; }
        }

        private static string SaveBinding(string path, string key)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                byte[] data = ProtectedData.Protect(Encoding.ASCII.GetBytes(key),
                    BindingEntropy(path), DataProtectionScope.CurrentUser);
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    file.Write(data, 0, data.Length);
                File.Move(temp, path);
                return key;
            }
            catch (Exception ex)
            {
                if (!CacheError(ex)) throw;
                // Concurrent first launches must agree on the binding that won.
                return ReadBinding(path);
            }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception ex) { if (!CacheError(ex)) throw; }
            }
        }
    }
}
#endif
