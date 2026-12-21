using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace FrameTwins
{
    internal static class TimelineProof
    {
        internal static string Verify(string raw, int frameBytes, int maxFrames, out int frames)
        {
            frames = 0;
            if (raw == null || !File.Exists(raw)) return null;
            try
            {
                using (var input = File.Open(raw, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var proof = new BinaryReader(File.OpenRead(Path.ChangeExtension(raw, ".proof"))))
                {
                    long length = input.Length;
                    if (proof.BaseStream.Length != 32 || length <= 0 || length > (long)maxFrames * frameBytes ||
                        length % frameBytes != 0) return null;
                    string version = MediaVersions.StreamVersion(input);
                    if (version == null || !Binding(raw, version).SequenceEqual(proof.ReadBytes(32))) return null;
                    frames = (int)(length / frameBytes);
                    return version;
                }
            }
            catch (Exception ex) { if (!Unavailable(ex)) throw; return null; }
        }

        internal static string Publish(string raw, byte[] decoded)
        {
            string path = Path.ChangeExtension(raw, ".proof");
            string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var input = File.Open(raw, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var sha = SHA256.Create())
                {
                    string version = MediaVersions.StreamVersion(input);
                    // Confirm even a competing writer's atomic replacement contains exactly the decoded RGB.
                    if (version == null || input.Length != decoded.Length ||
                        !sha.ComputeHash(decoded).SequenceEqual(sha.ComputeHash(input))) return null;
                    File.WriteAllBytes(staging, Binding(raw, version));
                    if (File.Exists(path)) File.Replace(staging, path, null);
                    else File.Move(staging, path);
                    return version;
                }
            }
            catch (Exception ex) { if (!Unavailable(ex)) throw; return null; }
            finally
            {
                try { File.Delete(staging); }
                catch (Exception ex) { if (!Unavailable(ex)) throw; }
            }
        }

        private static byte[] Binding(string raw, string version)
        {
            using (var sha = SHA256.Create())
                return sha.ComputeHash(Encoding.UTF8.GetBytes("raw-timeline-1\n" + Path.GetFileName(raw) + "\n" + version));
        }

        private static bool Unavailable(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException ||
                ex is System.Security.SecurityException;
        }
    }
}
